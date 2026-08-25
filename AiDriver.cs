using DV.HUD;
using DV.Simulation.Cars;
using LocoSim.Definitions;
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

        /// Boiler and tender readings, found once per loco by what the port
        /// carries rather than by name, so this does not depend on how any one
        /// loco spells its ports.
        private Ports ports;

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
            // steam loco runs dry and grinds itself apart, so it is opened and
            // its oil is kept in the same way the tender is.
            Set(ControlType.Lubricator, 1f);
            Refill(ports.oil, ports.oilMax);

            // Cylinder cocks open when standing or barely moving, shut once
            // away. Steam condenses to water in a cold cylinder, and water does
            // not compress: shut cocks on a loco starting off is how a cylinder
            // end gets blown out. They have to be shut at speed or the loco
            // vents its boiler through them and makes no power at all.
            var speed = Mathf.Abs(loco!.GetForwardSpeed());
            Set(ControlType.CylCock, speed < CylinderCockSpeed ? 1f : 0f);

            // Water into the boiler when it is down, off when it is up. Left on
            // the whole time it drowns the fire; left off the crown drops.
            if (ports.boilerWater != null && ports.boilerWaterMax > 0f)
            {
                var level = ports.boilerWater.Value / ports.boilerWaterMax;
                Set(ControlType.Injector, level < 0.7f ? 0.6f : 0f);
            }

            // The tender kept from running dry. Topped up rather than made
            // bottomless, so anything reading these sees an ordinary loco.
            Refill(ports.tenderWater, ports.tenderWaterMax);
            Refill(ports.tenderCoal, ports.tenderCoalMax);
        }

        private static void Refill(LocoSim.Implementations.Port? port, float capacity)
        {
            if (port == null || capacity <= 0f)
                return;
            if (port.Value < capacity * 0.25f)
                port.ExternalValueUpdate(capacity);
        }

        private void Set(ControlType type, float value)
        {
            var control = controls!.GetControl(type);
            control?.Set(value);
        }

        // ----------------------------------------------------------------
        // Finding the loco and its readings
        // ----------------------------------------------------------------

        private readonly struct Ports
        {
            public readonly LocoSim.Implementations.Port? boilerWater;
            public readonly float boilerWaterMax;
            public readonly LocoSim.Implementations.Port? tenderWater;
            public readonly float tenderWaterMax;
            public readonly LocoSim.Implementations.Port? tenderCoal;
            public readonly float tenderCoalMax;
            public readonly LocoSim.Implementations.Port? oil;
            public readonly float oilMax;

            public Ports(
                LocoSim.Implementations.Port? boilerWater, float boilerWaterMax,
                LocoSim.Implementations.Port? tenderWater, float tenderWaterMax,
                LocoSim.Implementations.Port? tenderCoal, float tenderCoalMax,
                LocoSim.Implementations.Port? oil, float oilMax)
            {
                this.boilerWater = boilerWater;
                this.boilerWaterMax = boilerWaterMax;
                this.tenderWater = tenderWater;
                this.tenderWaterMax = tenderWaterMax;
                this.tenderCoal = tenderCoal;
                this.tenderCoalMax = tenderCoalMax;
                this.oil = oil;
                this.oilMax = oilMax;
            }
        }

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

            ports = FindPorts(sim);
            return true;
        }

        /// Boiler and tender readings, found by what each port carries rather
        /// than by its name. Port IDs are "component.port" and differ between
        /// locos, so a list of names would work for the game's steamer and
        /// silently do nothing for anyone else's.
        private static Ports FindPorts(SimController sim)
        {
            LocoSim.Implementations.Port? boilerWater = null;
            LocoSim.Implementations.Port? tenderWater = null;
            LocoSim.Implementations.Port? tenderCoal = null;
            LocoSim.Implementations.Port? oil = null;

            var all = sim.simFlow?.AllPorts;
            if (all != null)
            {
                foreach (var port in all)
                {
                    if (port == null || port.id == null)
                        continue;
                    var id = port.id.ToLowerInvariant();
                    if (port.valueType == PortValueType.WATER)
                    {
                        if (id.Contains("boiler"))
                            boilerWater = boilerWater ?? port;
                        else
                            tenderWater = tenderWater ?? port;
                    }
                    else if (port.valueType == PortValueType.COAL && !id.Contains("firebox"))
                    {
                        tenderCoal = tenderCoal ?? port;
                    }
                    else if (port.valueType == PortValueType.OIL)
                    {
                        oil = oil ?? port;
                    }
                }
            }

            Main.DebugLog(() => "AI driver ports: "
                + $"boiler water {Describe(boilerWater)}, tender water {Describe(tenderWater)}, "
                + $"coal {Describe(tenderCoal)}, oil {Describe(oil)}");

            // Capacities come from what the loco was spawned with: these start
            // full, so the first reading is the full mark. Cheaper and more
            // portable than hunting for a matching capacity port.
            return new Ports(
                boilerWater, boilerWater?.Value ?? 0f,
                tenderWater, tenderWater?.Value ?? 0f,
                tenderCoal, tenderCoal?.Value ?? 0f,
                oil, oil?.Value ?? 0f);
        }

        private static string Describe(LocoSim.Implementations.Port? port) =>
            port == null ? "none" : $"{port.id}={port.Value:0.#}";

        /// Let go of the loco, so a working whose cars were taken apart is
        /// looked up afresh rather than driving a car that is no longer there.
        public void Invalidate()
        {
            loco = null;
            sim = null;
            controls = null;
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
