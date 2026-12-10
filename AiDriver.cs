using DV.Simulation.Cars;
using LocoSim.Definitions;
using LocoSim.Implementations;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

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

        /// The steam plant, when this is a steam loco: the parts of it the
        /// fireman has to read and work.
        ///
        /// Held as ports rather than as cab controls. BaseControlsOverrider
        /// looks like the way to work these - it has a GetControl that takes a
        /// cylinder cock or an injector - but its map is built from a fixed
        /// list that contains neither, so every one of those calls returned
        /// null and did nothing. That is why the cocks never opened and a
        /// piston blew. The ports behind them are reached instead.
        private Boiler? boiler;
        private ManualOilingPoints? oilingPoints;
        private ReciprocatingSteamEngine? engine;
        private LocoSim.Implementations.Port? cylinderCockPort;
        private LocoSim.Implementations.Port? injectorPort;
        private LocoSim.Implementations.Port? lubricatorRefillPort;

        /// The last values written, so both are moved gradually. A regulator
        /// slammed open or a brake slammed on is how a long train pulls itself
        /// apart: TrainStress derails on coupler force, and force comes from
        /// changing speed quickly rather than from speed itself.
        private float throttle;

        /// Starts full on, matching how a working is left standing when it is
        /// built. Starting this at zero would have the first tick write the
        /// brake nearly off, since these are moved gradually from wherever they
        /// were last put - which on a grade is a train that rolls away.
        private float brake = 1f;

        /// Held still at a call for a while, the way a train stands at a
        /// platform. Also what stops it setting off again the instant the
        /// router advances the road to the next stop.
        private float dwellUntil;
        private int lastStopIndex = -1;

        private float nextFiremanTime;

        // ----------------------------------------------------------------
        // The whistle
        // ----------------------------------------------------------------

        /// Lengths of the blasts and the gaps in the code being sounded, on and
        /// off in turn starting with on, and when it began. Null when quiet.
        private float[]? whistleCode;
        private float whistleStartedAt;

        /// So a departure is announced once rather than on every tick that the
        /// train is still barely moving, and a call is announced once on the run
        /// in rather than all the way down it.
        private bool departureSounded;
        private int approachSoundedForStop = -1;
        private float nextRunningWhistle;

        private const float Short = 0.45f;
        private const float Long = 1.4f;
        private const float Gap = 0.35f;

        /// Two short: about to move off. The code a driver sounds before
        /// starting away, so anyone on or about the track knows to stand clear.
        private static readonly float[] MovingOff = { Short, Gap, Short };

        /// One long: approaching a station.
        private static readonly float[] Approaching = { Long };

        /// Long, long, short, long - the crossing whistle, and the one people
        /// know. Sounded on the run rather than at surveyed crossings: the game
        /// keeps no runtime record of where its level crossings are, so there is
        /// nothing to ask. Spaced out in time so it reads as a train working
        /// through the country rather than a train with a stuck whistle.
        private static readonly float[] Crossing =
            { Long, Gap, Long, Gap, Short, Gap, Long + 0.3f };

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
        internal const float StopMarginMeters = 30f;

        /// Straight-line distance at which the run in to a stop starts being
        /// planned. Beyond this the line distance is a poor measure of the road
        /// - the map curves too much - so line speed is kept instead.
        private const float ApproachRangeMeters = 700f;

        /// Never faster than this, whatever the road allows. These are
        /// scenery, and a heavy train running at line speed is a heavy train
        /// that has to be stopped again.
        private const float MaxSpeedKph = 70f;

        /// Speed treated as stopped, in m/s.
        internal const float StoppedSpeed = 0.5f;

        /// How far each control may move in one tick. At four ticks a second
        /// this is about five seconds from shut to wide open.
        private const float MaxControlStep = 0.05f;

        private const float DwellSeconds = 45f;

        // ----------------------------------------------------------------
        // Driving
        // ----------------------------------------------------------------

        public void Tick(float now)
        {
            if (!Acquire())
                return;

            var route = string.IsNullOrEmpty(train.routeId)
                ? null : Routing.GetRoute(train.routeId);

            // Driven on every path through this method, including the ones that
            // return early. A code started as a train pulled up would otherwise
            // be left half sounded, with the whistle stuck open.
            controls!.Horn?.Set(WhistleValue(now));
            WorkCylinderCocks();

            if (now >= nextFiremanTime)
            {
                nextFiremanTime = now + 1f;
                Fireman();
            }

            if (!train.HasIntactConsist || route == null || route.status == RouteStatus.Failed)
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
                    dwellUntil = 0f;
                lastStopIndex = route.stopIndex;
            }
            if (route.stopIndex > 0 && dwellUntil <= 0f)
            {
                if (train.IsStopped)
                    dwellUntil = now + DwellSeconds;
                Apply(0f, 1f);
                return;
            }
            if (now < dwellUntil)
            {
                Apply(0f, 1f);
                return;
            }

            SetReverser(route);

            var speed = Mathf.Abs(loco!.GetForwardSpeed());
            var distance = DistanceToStop(route);
            var target = TargetSpeed(route, distance);
            Whistle(now, route, speed, target, distance);
            Drive(speed, target);
        }

        /// Hold the cylinder cocks open until the water is actually out of the
        /// cylinders, and shut them once it is.
        ///
        /// Driven from how much water the engine says is in there rather than
        /// from speed, which is what the simulation itself measures. Damage is
        /// taken only while the engine is chuffing with the cocks shut and
        /// water still present, so keeping them open until it reads clear is
        /// exactly enough and no more.
        ///
        /// Speed was the wrong measure: cocks shut at a fixed speed opened them
        /// "briefly", as the cylinders were still full when the loco passed it.
        /// Cutting steam to drain first would have been worse still - water
        /// leaves twenty times faster with the regulator open than shut, so the
        /// draining is meant to happen while it works, which is what a driver
        /// does with the cocks open on the way out of a platform.
        private void WorkCylinderCocks()
        {
            if (cylinderCockPort == null)
                return;

            var water = engine?.waterInCylindersNormalizedReadOut?.Value ?? 0f;
            var standing = Mathf.Abs(loco!.GetForwardSpeed()) < StoppedSpeed;

            // Hysteresis, so they do not chatter open and shut as the reading
            // crosses a single figure.
            if (cocksOpen)
                cocksOpen = standing || water > CocksShutBelowWater;
            else
                cocksOpen = standing || water > CocksOpenAboveWater;

            cylinderCockPort.ExternalValueUpdate(cocksOpen ? 1f : 0f);
        }

        private bool cocksOpen = true;

        /// Water in the cylinders, as the engine reads it, at which the cocks
        /// are opened and at which they may be shut again.
        private const float CocksOpenAboveWater = 0.05f;
        private const float CocksShutBelowWater = 0.01f;

        /// Sound the whistle where a driver would: before starting away, on the
        /// run in to a call, and at intervals while out on the road.
        private void Whistle(float now, TrainRoute route, float speed, float target, float distance)
        {
            var horn = controls!.Horn;
            if (horn == null || !Main.settings.aiTrainsWhistle)
                return;

            if (speed < StoppedSpeed)
            {
                // Standing. Announce the departure once the road ahead is
                // actually clear enough to go, not merely because it is stopped.
                if (!departureSounded && target > StoppedSpeed)
                {
                    departureSounded = true;
                    nextRunningWhistle = now + RunningWhistleSeconds;
                    Sound(now, MovingOff);
                }
            }
            else
            {
                // Away. The next stand gets its own departure.
                departureSounded = false;

                if (distance < ApproachWhistleMeters && approachSoundedForStop != route.stopIndex)
                {
                    approachSoundedForStop = route.stopIndex;
                    Sound(now, Approaching);
                }
                else if (now >= nextRunningWhistle && distance > ApproachWhistleMeters)
                {
                    nextRunningWhistle = now + RunningWhistleSeconds;
                    Sound(now, Crossing);
                }
            }

            horn.Set(WhistleValue(now));
        }

        /// How near a call the run-in is announced.
        private const float ApproachWhistleMeters = 400f;

        /// How often the crossing code is sounded out on the road.
        private const float RunningWhistleSeconds = 110f;

        private void Sound(float now, float[] code)
        {
            if (whistleCode != null)
                return;   // already sounding; do not talk over it
            whistleCode = code;
            whistleStartedAt = now;
        }

        /// Where the code being sounded has got to: open or shut, and finished.
        private float WhistleValue(float now)
        {
            if (whistleCode == null)
                return 0f;
            var elapsed = now - whistleStartedAt;
            var upTo = 0f;
            for (var i = 0; i < whistleCode.Length; i++)
            {
                upTo += whistleCode[i];
                if (elapsed < upTo)
                    return i % 2 == 0 ? 1f : 0f;   // even entries are blasts
            }
            whistleCode = null;
            return 0f;
        }

        /// The fastest this should be going just now, in m/s: the lowest of what
        /// the signals allow, what the road is posted at, what this mod caps
        /// them to, and what still leaves room to stop at the next stand.
        private float TargetSpeed(TrainRoute route, float distance)
        {
            var reading = Signalling.ReadFor(loco!);

            var limit = Mathf.Min(reading.speedLimitKph, MaxSpeedKph) / 3.6f;
            if (reading.speedLimitKph <= 0)
                limit = Signalling.DefaultSpeedLimitKph / 3.6f;

            // A road that is held - waiting on a signal, or short of a crossing
            // another train has - is a road that goes no further just now.
            if (!route.allocationApplied || route.waitingForSignal || route.status == RouteStatus.Conflict)
                limit = 0f;
            if (reading.passToCouple)
                limit = Mathf.Min(limit, BrakingLimit(reading.approachingDistanceMeters));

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

            if (distance < ApproachRangeMeters)
                limit = Mathf.Min(limit, BrakingLimit(distance));
            return Mathf.Max(0f, limit);
        }

        private float DistanceToStop(TrainRoute route)
        {
            var end = Routing.RoadEnd(route);
            if (!end.HasValue)
                return float.PositiveInfinity;
            var displacement = loco!.transform.position - WorldMover.currentMove - end.Value;
            displacement.y = 0f;
            return displacement.magnitude;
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
            brake = Mathf.Clamp01(Mathf.MoveTowards(brake, wantedBrake, MaxControlStep));
            throttle = brake > 0f ? 0f
                : Mathf.Clamp01(Mathf.MoveTowards(throttle, wantedThrottle, MaxControlStep));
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
            if (Mathf.Approximately(reverser.Value, wanted))
                return;

            // Going into back gear means the road now runs against the way the
            // loco faces, so from here it propels its coaches. Worth saying
            // exactly when, because it is not the same fault when it happens on
            // the road a working was built for as when it happens on one it was
            // given later.
            if (wanted < 0.5f)
            {
                Main.DebugLog(() => $"AI driver on {loco.ID}: into back gear on road "
                    + $"{route.id}, call {route.stopIndex + 1} of {route.stops.Count}");
            }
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

            // The auxiliaries, held on rather than set once. Without the air
            // pump the brake pipe never charges, so the train has no brakes at
            // all and the driver's careful braking curve does nothing; without
            // the dynamo there are no electrics to run it. Both are ordinary
            // controls the overrider does know about.
            controls!.AirPump?.Set(1f);
            controls.Dynamo?.Set(1f);

            // Oil to the bearings and the motion. Run dry they squeal, and the
            // simulation does real damage per revolution for it, so the oiling
            // points are topped up well before they are empty rather than being
            // allowed to run down and be caught late.
            if (oilingPoints != null
                && oilingPoints.lowestOilLevelNormalizedReadOut != null
                && oilingPoints.lowestOilLevelNormalizedReadOut.Value < 0.5f)
            {
                oilingPoints.specialRequestExtIn?.ExternalValueUpdate(
                    ManualOilingPoints.SR_INSTANT_REFILL_CODE);
            }
            lubricatorRefillPort?.ExternalValueUpdate(
                MechanicalLubricator.SR_INSTANT_REFILL_CODE);

            // Water into the boiler when it is down, off when it is up. Left on
            // the whole time it drowns the fire; left off the crown drops and
            // the boiler is wrecked.
            if (boiler != null && injectorPort != null)
            {
                var level = boiler.waterLevelReadOut?.Value ?? 1f;
                injectorPort.ExternalValueUpdate(level < 0.7f ? 0.6f : 0f);
            }

            // Coal, water, oil and sand kept from running out, through the
            // game's own containers rather than by writing at ports found by
            // name. The first attempt matched ports by what they carried and
            // picked an injector flow rate for the boiler level and a refill
            // inlet for the oil, so the fireman quietly did nothing at all.
            var resources = sim!.resourceContainerController;
            if (resources != null && !resources.AreResourcesAbovePercentage(0.25f))
                resources.RefillAllResourceContainers();

            // Backstop, and named as one. The damper and the blower are cab
            // controls with no component behind them to write at, so how well
            // the fire draws with nobody in the cab is not something this can
            // set. If pressure sags far enough that the working would stall on
            // the road, the boiler is put back to nominal.
            //
            // How often this fires is the measure of whether the fire is
            // actually drawing, so it says so rather than doing it quietly.
            if (boiler?.pressureReadOut != null
                && boiler.pressureReadOut.Value < MinWorkingPressureBar)
            {
                var was = boiler.pressureReadOut.Value;
                boiler.waterChangeRequestedExtIn?.ExternalValueUpdate(
                    Boiler.BOILER_WATER_AND_PRESSURE_NOMINAL_RANGE_SETUP);
                Main.DebugLog(() =>
                    $"AI driver on {loco!.ID}: pressure had fallen to {was:0.#} bar; restored");
            }
        }

        /// Below this the loco cannot keep a train moving, so the backstop in
        /// Fireman puts the boiler back rather than let the working stall.
        private const float MinWorkingPressureBar = 8f;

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

            FindSteamPlant(sim);
            LightUp();
            var found = loco;
            Main.DebugLog(() => $"AI driver on {found.ID}: boiler "
                + (boiler == null ? "none"
                    : $"{boiler.pressureReadOut?.Value ?? 0f:0.#} bar/water "
                        + $"{boiler.waterLevelReadOut?.Value ?? 0f:0.00}")
                + $", cocks {(cylinderCockPort == null ? "none" : "ok")}"
                + $", injector {(injectorPort == null ? "none" : "ok")}"
                + $", oiling {(oilingPoints == null ? "none" : "ok")}"
                + $", lubricator {(lubricatorRefillPort == null ? "none" : "ok")}"
                + $", reverser {controls!.Reverser?.Value.ToString("0.00") ?? "none"}");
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
            // Set here rather than where the cars were made. A control set
            // before its car has run SimController.Initialize goes nowhere, and
            // the reverser in particular has to stick: the router reads it to
            // decide which end of the road to leave by, and reading a centred
            // one it chooses on cost instead and sends the train out backwards.
            controls!.Reverser?.Set(1f);
            controls.IndependentBrake?.Set(0f);
            controls.Handbrake?.Set(0f);
            controls.Brake?.Set(1f);
            controls.AirPump?.Set(1f);
            controls.Dynamo?.Set(1f);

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

        /// The parts of the steam plant this driver works, found by type rather
        /// than by port name.
        ///
        /// Names were the first attempt and were quietly wrong: matching ports
        /// by what they carried picked the injector's flow rate as the boiler
        /// water level and a refill inlet as the oil, so every reading was zero
        /// and the fireman did nothing at all. Each of these is a component of
        /// the simulation and can simply be asked for.
        /// The boiler on a loco, for anything that wants to report on one
        /// without driving it.
        public static Boiler? BoilerOf(SimController? sim)
        {
            var comps = sim?.simFlow?.OrderedSimComps;
            if (comps == null)
                return null;
            foreach (var comp in comps)
            {
                if (comp is Boiler found)
                    return found;
            }
            return null;
        }

        private void FindSteamPlant(SimController sim)
        {
            boiler = null;
            oilingPoints = null;
            engine = null;
            cylinderCockPort = null;
            injectorPort = null;
            lubricatorRefillPort = null;

            var flow = sim.simFlow;
            var comps = flow?.OrderedSimComps;
            if (flow == null || comps == null)
                return;

            foreach (var comp in comps)
            {
                switch (comp)
                {
                case Boiler found:
                    boiler = found;
                    injectorPort = PortBehind(flow, found.injectorControl)
                        ?? PortNamed(flow, "INJECTOR");
                    break;
                case ReciprocatingSteamEngine found:
                    engine = found;
                    cylinderCockPort = PortBehind(flow, found.cylinderCockControl)
                        // Worth a second way of asking. Admitting steam to a
                        // cold cylinder full of condensed water is what blows a
                        // cylinder end out, and water does not compress, so a
                        // loco whose cocks cannot be worked wrecks itself the
                        // first time it starts away.
                        ?? PortNamed(flow, "CYLINDER_COCK");
                    break;
                case ManualOilingPoints oiling:
                    oilingPoints = oiling;
                    break;
                case MechanicalLubricator lubricator:
                    // Its special-request port is private, unlike the manual
                    // oiling points', so it is picked out of the component's
                    // own port list instead.
                    lubricatorRefillPort = lubricator.GetAllPorts()?.FirstOrDefault(
                        port => port != null && port.id != null
                            && port.id.IndexOf("SPECIAL_REQUEST",
                                System.StringComparison.OrdinalIgnoreCase) >= 0);
                    break;
                }
            }
        }

        /// The port a component's reference is wired to.
        ///
        /// Read off the reference rather than looked up. The ID a PortReference
        /// carries is its own local name - "cylinderCockControl" - not the
        /// "component.port" the flow is keyed by, so asking the flow for it
        /// found nothing and the cocks and injector silently resolved to
        /// null. The connection itself is what is wanted.
        private static LocoSim.Implementations.Port? PortBehind(
            SimulationFlow flow, PortReference? reference) =>
            reference != null && reference.IsConnected ? reference.port : null;

        /// Any writable port in the flow whose ID mentions this, as a fallback
        /// for a loco wired differently from the game's own.
        private static LocoSim.Implementations.Port? PortNamed(SimulationFlow flow, string part)
        {
            var all = flow.AllPorts;
            if (all == null)
                return null;
            foreach (var port in all)
            {
                if (port?.id != null && port.type == PortType.EXTERNAL_IN
                    && port.id.IndexOf(part, System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return port;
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
            oilingPoints = null;
            engine = null;
            cocksOpen = true;
            cylinderCockPort = null;
            injectorPort = null;
            lubricatorRefillPort = null;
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
            foreach (var train in AiTrains.All)
            {
                if (!drivers.TryGetValue(train.id, out var driver))
                    drivers[train.id] = driver = new AiDriver(train);
                driver.Tick(now);
            }
        }

        internal static void Remove(string id) => drivers.Remove(id);

        public static void Reset() => drivers.Clear();
    }
}
