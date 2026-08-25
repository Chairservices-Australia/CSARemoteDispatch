using DV.HUD;
using DV.Simulation.Cars;
using LocoSim.Definitions;
using LocoSim.Implementations;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using ControlType = DV.HUD.InteriorControlsManager.ControlType;

namespace DvMod.RemoteDispatch
{
    /// Drives one ambient passenger working: keeps its fire in, watches the
    /// road ahead and works the regulator and brake against what it sees.
    ///
    /// Steam only, which is most of what is complicated here. A diesel is a
    /// throttle and a brake; a steam loco will not move at all unless somebody
    /// has lit the fire, kept coal on it and kept water in the boiler. Nobody is
    /// riding these, so that housekeeping is done for them - see Fireman below
    /// for what that is and is not.
    public class AiDriver
    {
        private readonly AiTrain train;

        /// The loco being worked. Held rather than looked up each tick, and
        /// dropped whenever it goes.
        private TrainCar? loco;
        private SimController? sim;
        private BaseControlsOverrider? controls;

        /// The boiler, when this is a steam loco. Held so the fireman can read
        /// the water level without hunting for it every second.
        private Boiler? boiler;

        /// The last values written, so both are moved gradually. A regulator
        /// slammed open or a brake slammed on is how a long train pulls itself
        /// apart: TrainStress derails on coupler force, and force comes from
        /// changing speed quickly rather than from speed itself.
        private float throttle;
        private float brake;

        /// Held still at a call for a while, the way a train stands at a
        /// platform. Also what stops it setting off again the instant the
        /// router advances the road to the next stop.
        private float dwellUntil;
        private int lastStopIndex = -1;

        private float nextFiremanTime;

        public AiDriver(AiTrain train)
        {
            this.train = train;
        }

        // ----------------------------------------------------------------
        // Tuning
        // ----------------------------------------------------------------

        /// How hard this is willing to brake, in m/s^2, when working out how
        /// early to start. Deliberately well under what the train can actually
        /// do: braking that starts early is a train that stops short, and
        /// braking that starts late is a train that runs past a red.
        private const float BrakingRate = 0.25f;

        /// Distance kept in hand at whatever is being stopped for.
        private const float StopMarginMeters = 30f;

        /// Straight-line distance at which the run in to a stop starts being
        /// planned. Beyond this the line distance is a poor measure of the road
        /// - the map curves too much - so line speed is kept instead.
        private const float ApproachRangeMeters = 700f;

        /// Never faster than this, whatever the road allows. These are
        /// scenery, and a heavy train running at line speed is a heavy train
        /// that has to be stopped again.
        private const float MaxSpeedKph = 70f;

        /// Speed treated as stopped, in m/s.
        private const float StoppedSpeed = 0.5f;

        /// How far each control may move in one tick. At four ticks a second
        /// this is about five seconds from shut to wide open.
        private const float MaxControlStep = 0.05f;

        private const float DwellSeconds = 45f;

        /// Below this, in m/s, the cylinder cocks are held open to drain any
        /// water that has condensed in the cylinders. About 7 km/h.
        private const float CylinderCockSpeed = 2f;

        // ----------------------------------------------------------------
        // Driving
        // ----------------------------------------------------------------

        public void Tick(float now)
        {
            if (!Acquire())
                return;

            var route = string.IsNullOrEmpty(train.routeId)
                ? null : Routing.GetRoute(train.routeId);

            if (now >= nextFiremanTime)
            {
                nextFiremanTime = now + 1f;
                Fireman();
            }

            if (route == null)
            {
                // No road: stand still rather than coast on whatever was last
                // asked for. The supervisor decides whether this is a working
                // that has arrived or one waiting to be given a road.
                Apply(0f, 1f);
                return;
            }

            // A call has been made and the router has moved on to the next.
            // Stand for a while before setting off again.
            if (route.stopIndex != lastStopIndex)
            {
                if (lastStopIndex >= 0)
                    dwellUntil = now + DwellSeconds;
                lastStopIndex = route.stopIndex;
            }
            if (now < dwellUntil)
            {
                Apply(0f, 1f);
                return;
            }

            SetReverser(route);

            var speed = Mathf.Abs(loco!.GetForwardSpeed());
            var target = TargetSpeed(route);
            Drive(speed, target);
        }

        /// The fastest this should be going just now, in m/s: the lowest of what
        /// the signals allow, what the road is posted at, what this mod caps
        /// them to, and what still leaves room to stop at the next stand.
        private float TargetSpeed(TrainRoute route)
        {
            var reading = Signalling.ReadFor(loco!);

            var limit = Mathf.Min(reading.speedLimitKph, MaxSpeedKph) / 3.6f;
            if (reading.speedLimitKph <= 0)
                limit = Signalling.DefaultSpeedLimitKph / 3.6f;

            // A road that is held - waiting on a signal, or short of a crossing
            // another train has - is a road that goes no further just now.
            if (route.waitingForSignal || route.status == RouteStatus.Conflict)
                limit = 0f;

            switch (reading.aspect)
            {
            case Aspect.Stop:
                // Not the permissive case: a block holding only loose cars is a
                // coupling move, which is not something these ever do.
                limit = Mathf.Min(limit, BrakingLimit(reading.approachingDistanceMeters));
                break;
            case Aspect.Caution:
                // Able to stand at the signal after next.
                limit = Mathf.Min(limit, 25f / 3.6f);
                break;
            case Aspect.PreliminaryCaution:
                limit = Mathf.Min(limit, 45f / 3.6f);
                break;
            }

            var end = Routing.RoadEnd(route);
            if (end != null)
            {
                var distance = Vector3.Distance(loco!.transform.position - WorldMover.currentMove,
                    end.Value);
                if (distance < ApproachRangeMeters)
                    limit = Mathf.Min(limit, BrakingLimit(distance));
            }

            return Mathf.Max(0f, limit);
        }

        /// The fastest a train can be going and still stand in the distance
        /// given, at the rate this is willing to brake at.
        private static float BrakingLimit(float distanceMeters)
        {
            if (distanceMeters < 0f)
                return float.MaxValue;   // nothing measured: no constraint
            var usable = Mathf.Max(0f, distanceMeters - StopMarginMeters);
            return Mathf.Sqrt(2f * BrakingRate * usable);
        }

        /// Work the regulator and the brake towards a speed. Only ever one of
        /// them: steam brakes are not something to be driven against.
        private void Drive(float speed, float target)
        {
            if (target <= StoppedSpeed)
            {
                Apply(0f, speed > StoppedSpeed ? 0.9f : 1f);
                return;
            }

            var error = target - speed;
            if (error > 1f)
                Apply(throttle + MaxControlStep, 0f);
            else if (error > 0.2f)
                Apply(throttle, 0f);
            else if (error > -0.5f)
                Apply(throttle - MaxControlStep * 0.5f, 0f);
            else
                Apply(Mathf.Max(0f, throttle - MaxControlStep * 2f),
                    brake + MaxControlStep);
        }

        private void Apply(float wantedThrottle, float wantedBrake)
        {
            throttle = Mathf.Clamp01(Mathf.MoveTowards(throttle, wantedThrottle, MaxControlStep));
            brake = Mathf.Clamp01(Mathf.MoveTowards(brake, wantedBrake, MaxControlStep));
            controls!.Throttle?.Set(throttle);
            controls.Brake?.Set(brake);
        }

        /// Set the reverser to whichever way the road runs under the front of
        /// the train. Never changed while moving: a steam loco thrown into back
        /// gear at speed is a steam loco with its motion torn out.
        private void SetReverser(TrainRoute route)
        {
            var reverser = controls!.Reverser;
            if (reverser == null)
                return;
            var along = Routing.RoadHeading(route);
            if (along == null)
                return;
            if (Mathf.Abs(loco!.GetForwardSpeed()) > StoppedSpeed)
                return;

            var facing = loco.transform.forward;
            facing.y = 0f;
            var wanted = Vector3.Dot(facing.normalized, along.Value) >= 0f ? 1f : 0f;
            if (!Mathf.Approximately(reverser.Value, wanted))
                reverser.Set(wanted);
        }

        // ----------------------------------------------------------------
        // The fireman
        // ----------------------------------------------------------------

        /// Keep the loco in a state where it can pull.
        ///
        /// This is a cheat, and deliberately a small and invisible one: the fire
        /// is lit and fed and the tender is kept from running dry. Nobody is
        /// aboard to do it, these are deleted at the end of their cycle, and a
        /// working that dies of a cold fire halfway up a bank is worse for
        /// everyone than one that quietly never does.
        ///
        /// What it does not do is touch the physics: no free tractive effort, no
        /// suspended braking, nothing that makes these behave unlike a train.
        private void Fireman()
        {
            var firebox = sim!.firebox;
            if (firebox != null)
            {
                if (!firebox.IsFireOn)
                    firebox.Ignite();
                if (firebox.NormalizedFireboxContents < 0.55f)
                    firebox.AddCoal();
            }

            // Damper and blower open enough to keep the fire working; the
            // firedoor shut so it is not being cooled.
            Set(ControlType.Damper, 1f);
            Set(ControlType.Blower, 0.2f);
            Set(ControlType.Firedoor, 0f);
            Set(ControlType.Blowdown, 0f);

            // The lubricator feeds the cylinders and the motion. Left shut, a
            // steam loco runs dry and grinds itself apart.
            Set(ControlType.Lubricator, 1f);

            // Cylinder cocks open when standing or barely moving, shut once
            // away. Steam condenses to water in a cold cylinder, and water does
            // not compress: shut cocks on a loco starting off is how a cylinder
            // end gets blown out. They have to be shut at speed or the loco
            // vents its boiler through them and makes no power at all.
            var speed = Mathf.Abs(loco!.GetForwardSpeed());
            Set(ControlType.CylCock, speed < CylinderCockSpeed ? 1f : 0f);

            // Water into the boiler when it is down, off when it is up. Left on
            // the whole time it drowns the fire; left off the crown drops and
            // the boiler is wrecked.
            if (boiler != null)
            {
                var level = boiler.waterLevelReadOut?.Value ?? 1f;
                Set(ControlType.Injector, level < 0.7f ? 0.6f : 0f);
            }

            // Coal, water, oil and sand kept from running out, through the
            // game's own containers rather than by writing at ports found by
            // name. The first attempt matched ports by what they carried and
            // picked an injector flow rate for the boiler level and a refill
            // inlet for the oil, so the fireman quietly did nothing at all.
            var resources = sim!.resourceContainerController;
            if (resources != null && !resources.AreResourcesAbovePercentage(0.25f))
                resources.RefillAllResourceContainers();
        }

        private void Set(ControlType type, float value)
        {
            var control = controls!.GetControl(type);
            control?.Set(value);
        }

        // ----------------------------------------------------------------
        // Finding the loco and its readings
        // ----------------------------------------------------------------

        /// Find the loco and everything read off it, once. Returns false while
        /// there is nothing to drive, which is not an error: a working is
        /// spawned a moment before its cars have finished coupling up.
        private bool Acquire()
        {
            if (loco != null && sim != null && controls != null)
                return true;

            loco = train.cars.FirstOrDefault(car =>
                car != null && car.GetComponent<SimController>()?.controlsOverrider != null
                && car.GetComponent<SimController>()?.firebox != null);
            if (loco == null)
            {
                // A working whose loco has no firebox is not one of ours to
                // drive; leave it alone rather than half-drive it.
                loco = train.cars.FirstOrDefault(car =>
                    car != null && car.GetComponent<SimController>()?.controlsOverrider != null);
                if (loco == null)
                    return false;
            }

            sim = loco.GetComponent<SimController>();
            controls = sim == null ? null : sim.controlsOverrider;
            if (sim == null || controls == null)
                return false;

            boiler = FindBoiler(sim);
            LightUp();
            var found = loco;
            Main.DebugLog(() => $"AI driver on {found.ID}: boiler "
                + (boiler == null ? "not found"
                    : $"{boiler.pressureReadOut?.Value ?? 0f:0.#} bar, water "
                        + $"{boiler.waterLevelReadOut?.Value ?? 0f:0.00}")
                + ", resources "
                + (sim.resourceContainerController == null ? "not found" : "found"));
            return true;
        }

        /// Put the loco into steam, once, as the working takes it over.
        ///
        /// A steam loco is spawned cold. Left to the fireman it would sit at
        /// its platform for the best part of an hour raising pressure from a
        /// freshly lit fire, which is not a working - it is a stationary object
        /// that eventually times out. A real one would have been prepared in
        /// the shed hours before it was due, and this is that preparation: the
        /// boiler set to its nominal working pressure and water, the fire in,
        /// and full coal, water and oil aboard.
        private void LightUp()
        {
            var resources = sim!.resourceContainerController;
            resources?.RefillAllResourceContainers();

            var firebox = sim.firebox;
            if (firebox != null)
            {
                if (!firebox.IsFireOn)
                    firebox.Ignite();
                // Enough of a fire to hold pressure against the regulator being
                // opened, rather than one shovelful that burns straight out.
                for (var i = 0; i < 12 && firebox.NormalizedFireboxContents < 0.7f; i++)
                    firebox.AddCoal();
            }

            // The boiler's own hook for "water and pressure at nominal", which
            // is what the game uses rather than a figure invented here.
            boiler?.waterChangeRequestedExtIn?.ExternalValueUpdate(
                Boiler.BOILER_WATER_AND_PRESSURE_NOMINAL_RANGE_SETUP);
        }

        /// The boiler this loco runs on, found by type rather than by port name.
        ///
        /// Names were the first attempt and were quietly wrong: matching ports
        /// by what they carried picked the injector's flow rate as the boiler
        /// water level and a refill inlet as the oil, so every reading was zero
        /// and the fireman did nothing at all. The boiler is a component of the
        /// simulation and can simply be asked for.
        private static Boiler? FindBoiler(SimController sim)
        {
            var comps = sim.simFlow?.OrderedSimComps;
            if (comps == null)
                return null;
            foreach (var comp in comps)
            {
                if (comp is Boiler found)
                    return found;
            }
            return null;
        }

        /// Let go of the loco, so a working whose cars were taken apart is
        /// looked up afresh rather than driving a car that is no longer there.
        public void Invalidate()
        {
            loco = null;
            sim = null;
            controls = null;
            boiler = null;
        }
    }

    /// Every working's driver, ticked together.
    public static class AiDrivers
    {
        private static readonly Dictionary<string, AiDriver> drivers =
            new Dictionary<string, AiDriver>();

        public static void Tick()
        {
            if (!AiTrains.Enabled)
            {
                if (drivers.Count > 0)
                    drivers.Clear();
                return;
            }

            var now = Time.time;
            var live = new HashSet<string>();
            foreach (var train in AiTrains.All)
            {
                live.Add(train.id);
                if (!drivers.TryGetValue(train.id, out var driver))
                    drivers[train.id] = driver = new AiDriver(train);
                driver.Tick(now);
            }

            if (drivers.Count == live.Count)
                return;
            foreach (var id in drivers.Keys.Where(id => !live.Contains(id)).ToList())
                drivers.Remove(id);
        }

        public static void Reset() => drivers.Clear();
    }
}
