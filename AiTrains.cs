using DV.Logic.Job;
using DV.Simulation.Cars;
using DV.ThingTypes;
using DV.ThingTypes.TransitionHelpers;
using DV.Utils;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DvMod.RemoteDispatch
{
    /// One ambient passenger working: a steam loco, its tender and a few
    /// coaches, spawned to run a timetable and deleted once it has finished.
    ///
    /// These take nothing away from the player. They are never given a job,
    /// never claim a job track and never touch JobData; they only call at
    /// platforms and then go away again.
    public class AiTrain
    {
        public readonly string id;
        public readonly List<TrainCar> cars;
        public readonly List<string> carGuids;

        /// The road laid for this working, so it can be given back before the
        /// cars are deleted. Releasing an allocation reads the trainset, so
        /// deleting first would leak every junction and signal it holds.
        public string routeId = "";

        /// Where this working calls, in order, and how far down that list it
        /// has got. The last entry is where it finishes and is deleted.
        public readonly List<string> stops;
        public int stopIndex;
        public bool completed;

        /// When it was spawned, so a working that gets stuck behind something
        /// it cannot pass is eventually cleaned up rather than sitting on the
        /// map for ever holding crossings.
        public readonly float spawnedAt;

        /// How this consist was laid out and where, so a working that turns out
        /// to have been built the wrong way round can be built again correctly.
        public string originTrackId = "";
        public bool spawnFlipped;
        public bool orientationChecked;

        /// Supervisor passes in a row on which this has held no road. A working
        /// is only retired once this has run up, because a road is refused all
        /// the time for reasons that clear on their own.
        public int roadlessPasses;

        public AiTrain(string id, List<TrainCar> cars, List<string> stops)
        {
            this.id = id;
            this.cars = cars;
            carGuids = cars.Select(car => car.CarGUID).ToList();
            this.stops = stops;
            spawnedAt = Time.time;
        }

        /// The consist as the rest of the mod sees it. Read rather than stored
        /// because coupling and uncoupling rebuild trainsets, and a player is
        /// perfectly able to walk up and uncouple one of these.
        public Trainset? Trainset =>
            cars.Count == 0 || cars[0] == null ? null : cars[0].trainset;

        public bool Alive => cars.Count > 0 && cars.Any(car => car != null);

        public bool HasIntactConsist
        {
            get
            {
                var set = Trainset;
                return set != null && set.cars.Count == cars.Count
                    && cars.All(car => car != null && car.trainset == set);
            }
        }

        public bool IsStopped => cars.All(car =>
            car == null || Mathf.Abs(car.GetForwardSpeed()) <= AiDriver.StoppedSpeed);
    }

    /// Ambient passenger workings: what they are made of, where they start, and
    /// how they are cleaned up.
    ///
    /// Everything here is host-only. In a session the world belongs to the
    /// host - it alone may spawn a car with authority or lay a road - so a
    /// client neither creates these nor drives them; DV's own car sync carries
    /// them to every client the same way it carries anyone else's train.
    public static class AiTrains
    {
        /// Coaches per working.
        ///
        /// Worth knowing what a long rake costs: both the network cost of a
        /// moving trainset and its physics cost scale per car, and a moving
        /// trainset is sent to every client on every network tick where a
        /// parked one is skipped entirely. A ten-coach working is roughly twice
        /// the traffic of a five-coach one, so the count of workings running at
        /// once is the dial to turn if a session starts to feel it.
        private const int MinCoaches = 4;
        private const int MaxCoaches = 10;

        /// Clearance wanted beyond the length of the consist itself, so a
        /// working is never spawned into a track it only just fits.
        private const float SpawnMarginMeters = 20f;
        internal const float StopClearanceMeters = AiDriver.StopMarginMeters + 15f;

        private static readonly Dictionary<string, AiTrain> active =
            new Dictionary<string, AiTrain>();
        private static int nextId = 1;

        public static IEnumerable<AiTrain> All => active.Values;
        public static int Count => active.Count;

        /// What every working is doing, in enough detail to tell a train that is
        /// held at a signal from one whose fire has gone out.
        public static JArray StatusJson()
        {
            var result = new JArray();
            foreach (var train in active.Values)
            {
                var route = string.IsNullOrEmpty(train.routeId)
                    ? null : Routing.GetRoute(train.routeId);
                var loco = train.cars.FirstOrDefault(car =>
                    car != null && car.GetComponent<SimController>() != null);
                var sim = loco == null ? null : loco.GetComponent<SimController>();
                var boiler = AiDriver.BoilerOf(sim);

                result.Add(new JObject(
                    new JProperty("id", train.id),
                    new JProperty("cars", train.cars.Count),
                    new JProperty("loco", loco == null ? "none" : loco.ID),
                    new JProperty("livery", loco == null ? "" : loco.carLivery.id),
                    new JProperty("aliveSeconds", Mathf.RoundToInt(Time.time - train.spawnedAt)),
                    new JProperty("speedKph", loco == null ? 0f
                        : Mathf.Round(Mathf.Abs(loco.GetForwardSpeed()) * 3.6f * 10f) / 10f),
                    new JProperty("boilerBar", boiler?.pressureReadOut == null ? -1f
                        : Mathf.Round(boiler.pressureReadOut.Value * 10f) / 10f),
                    new JProperty("boilerWater", boiler?.waterLevelReadOut == null ? -1f
                        : Mathf.Round(boiler.waterLevelReadOut.Value * 100f) / 100f),
                    new JProperty("throttle", sim?.controlsOverrider?.Throttle?.Value ?? -1f),
                    new JProperty("brake", sim?.controlsOverrider?.Brake?.Value ?? -1f),
                    new JProperty("reverser", sim?.controlsOverrider?.Reverser?.Value ?? -1f),
                    new JProperty("stops", new JArray(train.stops.ToArray())),
                    new JProperty("routeId", train.routeId),
                    new JProperty("routeStatus", route == null ? "none" : route.status.ToString()),
                    new JProperty("routeMessage", route?.message ?? ""),
                    new JProperty("destination", route?.destinationTrackId ?? ""),
                    new JProperty("stopIndex", train.stopIndex)));
            }
            return result;
        }

        /// Ambient trains require a loaded world owned by this instance.
        public static bool CanRunInWorld =>
            WorldStreamingInit.IsLoaded
            && !UnloadWatcher.isUnloading && !UnloadWatcher.isQuitting && RouteNetwork.IsAuthority;

        public static bool Enabled => Main.settings.aiTrainsEnabled && CanRunInWorld;

        internal const string ControlTag = "aiTrains";

        internal static JObject ControlState(string username)
        {
            var available = CanRunInWorld;
            return new JObject(
                new JProperty("enabled", available && Main.settings.aiTrainsEnabled),
                new JProperty("available", available),
                new JProperty("canToggle", available && Main.settings.permissions.HasJunctionPermission(username)));
        }

        internal static bool SetEnabled(bool enabled)
        {
            if (Main.settings.aiTrainsEnabled == enabled)
                return false;
            Main.settings.aiTrainsEnabled = enabled;
            nextSpawnTime = 0f;
            Sessions.AddTag(ControlTag);
            if (!enabled)
            {
                pendingRebuild = null;
                if (Count > 0 && CanRunInWorld)
                {
                    DespawnAll();
                    Routing.PublishRoutes();
                }
            }
            return true;
        }

        public static int Capacity => Mathf.Clamp(Main.settings.aiTrainsMax, 1, 8);

        /// Every car belonging to an ambient working, by GUID. Used to keep them
        /// out of the save and to flag them on the map.
        private static readonly HashSet<string> aiCarGuids = new HashSet<string>();

        public static bool IsAiCar(TrainCar car) =>
            car != null && aiCarGuids.Contains(car.CarGUID);

        /// Whether a consist is one of ours. Asked by the router so a road knows
        /// it belongs to an ambient working however many times it is re-laid.
        public static bool IsAiTrainset(int trainsetId)
        {
            if (trainsetId < 0 || active.Count == 0)
                return false;
            foreach (var train in active.Values)
            {
                var trainset = train.Trainset;
                if (trainset != null && trainset.id == trainsetId)
                    return true;
            }
            return false;
        }

        // ----------------------------------------------------------------
        // What a working is made of
        // ----------------------------------------------------------------

        /// A motive power group: a steam loco and, where it needs one, its
        /// tender, in the order they coupled.
        ///
        /// Kept as an authored group rather than worked out from the loco alone
        /// because that is how the game itself does it - StationLocoSpawner
        /// carries a list of liveries per group - and because nothing on a
        /// livery says which tender belongs to it. A custom loco added by
        /// another mod is therefore listed here only once its tender is known.
        public readonly struct LocoGroup
        {
            public readonly string name;
            public readonly List<TrainCarLivery> liveries;

            public LocoGroup(string name, List<TrainCarLivery> liveries)
            {
                this.name = name;
                this.liveries = liveries;
            }
        }

        private static List<LocoGroup>? locoGroups;

        /// Steam only, by request. CarTypes.IsSteamLocomotive covers the game's
        /// own locos, and Custom Car Loader patches it to answer for the steam
        /// locos it adds, so a custom loco such as the FEF-3 is recognised
        /// without this mod depending on CCL.
        public static IReadOnlyList<LocoGroup> LocoGroups
        {
            get
            {
                if (locoGroups == null)
                    locoGroups = BuildLocoGroups();
                return locoGroups;
            }
        }

        public static void ResetRoster() => locoGroups = null;

        private static List<LocoGroup> BuildLocoGroups()
        {
            var groups = new List<LocoGroup>();
            var model = DVObjectModel.current;
            if (model == null)
                return groups;

            var steamLocos = model.Liveries
                .Where(livery => livery != null && livery.prefab != null)
                .Where(CarTypes.IsSteamLocomotive)
                .ToList();

            foreach (var loco in steamLocos)
            {
                if (!Main.settings.AllowsAiLoco(loco.id))
                {
                    Main.DebugLog(() => $"AI trains: steam loco '{loco.id}' not in the allowed list");
                    continue;
                }
                var liveries = ConsistFor(loco, model);
                groups.Add(new LocoGroup(loco.id, liveries));
                Main.DebugLog(() => $"AI trains: steam loco group '{loco.id}' = "
                    + string.Join(" + ", liveries.Select(item => item.id).ToArray()));
            }

            if (groups.Count == 0)
            {
                Main.DebugLog(() => "AI trains: no steam locomotives allowed. Found: "
                    + string.Join(", ", steamLocos.Select(item => item.id).ToArray()));
            }
            return groups;
        }

        /// A steam loco and whatever runs coupled to it, in order.
        ///
        /// The game's heavy steamer is answered exactly, from the enum. A loco
        /// from Custom Car Loader is asked of CCL itself, which records the set
        /// a car belongs to - that is how the FEF-3 arrives with its tender
        /// without this mod knowing anything about that pack. Settings are the
        /// last resort, for a loco neither route can answer for.
        private static List<TrainCarLivery> ConsistFor(TrainCarLivery loco, DVObjectModel model)
        {
            if (loco.v1 == TrainCarType.LocoSteamHeavy)
            {
                var vanillaTender = TrainCarType.Tender.ToV2();
                return vanillaTender == null
                    ? new List<TrainCarLivery> { loco }
                    : new List<TrainCarLivery> { loco, vanillaTender };
            }

            var trainset = CustomCars.TrainsetFor(loco);
            if (trainset != null && trainset.Count > 1)
            {
                // CCL records the set, not the order it is driven in. The loco
                // leads: everything else in the set follows it.
                var ordered = new List<TrainCarLivery> { loco };
                ordered.AddRange(trainset.Where(item => item != null && item != loco));
                return ordered;
            }

            var configured = Main.settings.TenderLiveryIdFor(loco.id);
            if (!string.IsNullOrEmpty(configured) && model.TryGetLivery(configured, out var tender))
                return new List<TrainCarLivery> { loco, tender };

            return new List<TrainCarLivery> { loco };
        }

        private static List<TrainCarLivery>? coachLiveries;

        /// The coaches a working can be made up of.
        ///
        /// Asked of Passenger Jobs where it is installed, because it already
        /// knows what counts as a passenger car - its own list is what its jobs
        /// are built from, and it includes any coaches another mod has added.
        /// Falling back to the three the game ships keeps this working alone.
        private static List<TrainCarLivery> CoachLiveries
        {
            get
            {
                if (coachLiveries != null)
                    return coachLiveries;

                var fromMod = PassengerCars.All()
                    .Where(livery => livery != null && livery.prefab != null)
                    .Where(livery => !CarTypes.IsAnyLocoSlugTender(livery))
                    .ToList();
                if (fromMod.Count > 0)
                {
                    Main.DebugLog(() => "AI trains: coaches from Passenger Jobs: "
                        + string.Join(", ", fromMod.Select(item => item.id).ToArray()));
                    return coachLiveries = fromMod;
                }

                var vanilla = new[]
                    {
                        TrainCarType.PassengerRed,
                        TrainCarType.PassengerGreen,
                        TrainCarType.PassengerBlue,
                    }
                    .Select(type => type.ToV2())
                    .Where(livery => livery != null)
                    .ToList();
                Main.DebugLog(() => "AI trains: coaches from the base game: "
                    + string.Join(", ", vanilla.Select(item => item.id).ToArray()));
                return coachLiveries = vanilla;
            }
        }

        /// A random working: one steam loco group and a rake of coaches all of
        /// one livery, the way a real set is kept together.
        /// The motive power and the coach a working will be made of, before it
        /// is known how many of that coach will fit.
        private readonly struct ConsistPlan
        {
            public readonly LocoGroup group;
            public readonly TrainCarLivery coach;
            public readonly int wantedCoaches;

            public ConsistPlan(LocoGroup group, TrainCarLivery coach, int wantedCoaches)
            {
                this.group = group;
                this.coach = coach;
                this.wantedCoaches = wantedCoaches;
            }
        }

        private static ConsistPlan? PlanConsist(System.Random random)
        {
            var groups = LocoGroups;
            if (groups.Count == 0)
                return null;
            var available = CoachLiveries;
            if (available.Count == 0)
                return null;

            return new ConsistPlan(
                groups[random.Next(groups.Count)],
                available[random.Next(available.Count)],
                random.Next(MinCoaches, MaxCoaches + 1));
        }

        /// A rake of the wanted length, or the longest that will stand in the
        /// road it is to start from.
        ///
        /// Sized to the road rather than fixed, because a ten-coach working is
        /// longer than a good many station roads. Insisting on the full length
        /// would mean most attempts finding nowhere to go and the map staying
        /// empty; a shorter train at that platform is what a railway would do.
        private static List<TrainCarLivery> BuildConsist(ConsistPlan plan, int coaches)
        {
            var consist = new List<TrainCarLivery>(plan.group.liveries);
            for (var i = 0; i < coaches; i++)
                consist.Add(plan.coach);
            return consist;
        }

        // ----------------------------------------------------------------
        // Spawning
        // ----------------------------------------------------------------

        /// Put a working on the map. Returns null when there was nowhere to put
        /// it, which is not an error: the yards are busy and it will be tried
        /// again later.
        public static AiTrain? Spawn(System.Random random, string? originStopId = null) =>
            Spawn(random, originStopId, null);

        private static AiTrain? Spawn(System.Random random, string? originStopId, Rebuild? rebuild)
        {
            if (!Enabled || Count >= Capacity)
                return null;
            var carSpawner = SingletonBehaviour<CarSpawner>.Instance;
            if (carSpawner == null)
                return null;

            var plan = PlanConsist(random);
            if (plan == null)
                return null;

            var itinerary = rebuild == null ? AiTimetable.Compose(random, originStopId)
                : new AiTimetable.Itinerary { originTrackId = rebuild.origin, stops = rebuild.stops };
            if (itinerary == null)
                return null;

            // The shortest acceptable train decides whether there is anywhere to
            // start at all; the road then decides how much longer than that it
            // may be.
            var shortest = BuildConsist(plan.Value, MinCoaches);
            var shortestLength = carSpawner.GetTotalCarLiveriesLength(
                shortest, includeSeparationBetweenCars: true) + SpawnMarginMeters;
            var track = FindSpawnTrack(itinerary.originTrackId, shortestLength);
            if (track == null)
                return null;

            var maximumLength = track.LogicTrack().length - SpawnMarginMeters;
            foreach (var stop in itinerary.stops.Where(stop => !RouteDestination.IsRegional(stop)))
            {
                var longest = RouteDestination.Goals(stop)
                    .Where(goal => goal != null && goal.LogicTrack()?.IsFree() == true)
                    .Select(goal => TrackGraph.TrackLength(goal))
                    .DefaultIfEmpty(0f).Max();
                maximumLength = System.Math.Min(maximumLength, longest - StopClearanceMeters);
            }
            if (shortestLength - SpawnMarginMeters > maximumLength)
                return null;
            var coaches = plan.Value.wantedCoaches;
            var consist = BuildConsist(plan.Value, coaches);
            while (coaches > MinCoaches && carSpawner.GetTotalCarLiveriesLength(
                consist, includeSeparationBetweenCars: true) > maximumLength)
                consist = BuildConsist(plan.Value, --coaches);

            // Which way the road out of here runs, before there is a train to
            // ask. Everything about how the consist is laid out follows from
            // this one vector.
            var travel = TravelDirectionFrom(track, itinerary.stops[0]);
            if (travel == null)
                return null;   // no road out of here to the first call

            var locoPrefab = plan.Value.group.liveries[0].prefab;
            var layout = ChooseLayout(consist, track, travel.Value, locoPrefab, rebuild?.flip);
            if (layout == null)
                return null;

            // playerSpawnedCars: true is not cosmetic. A loco spawned any other
            // way registers a debt tracker with LocoDebtController, and the
            // player is then billed for the fuel and damage of a train they
            // never asked for. Player-spawned cars get a dummy tracker instead.
            var spawnData = layout.Value.data;
            var cars = carSpawner.SpawnCars(
                spawnData,
                preventAutoCoupleOnLastCars: false,
                applyHandbrakeOnLastCars: false,
                playerSpawnedCars: true);

            if (cars == null || cars.Count == 0)
                return null;
            if (cars.Count != consist.Count || cars.Any(car => car == null))
            {
                carSpawner.DeleteTrainCars(cars.Where(car => car != null).ToList(), forceInstantDestroy: true);
                return null;
            }
            var last = cars.Count - 1;
            (spawnData.carData[0].orientationReversed ? cars[0].rearCoupler : cars[0].frontCoupler)
                .preventAutoCouple = true;
            (spawnData.carData[last].orientationReversed ? cars[last].frontCoupler : cars[last].rearCoupler)
                .preventAutoCouple = true;
            var flip = layout.Value.flipped;

            var id = "ai" + nextId++;
            var train = new AiTrain(id, cars, itinerary.stops)
            {
                originTrackId = itinerary.originTrackId,
                spawnFlipped = flip,
                orientationChecked = rebuild != null,
            };
            active[id] = train;
            aiCarGuids.UnionWith(train.carGuids);
            PrepareForService(cars);

            Main.DebugLog(() =>
                $"AI train {id} spawned on {TrackName(track)}: {cars.Count} cars, "
                + $"calling at {string.Join(", ", itinerary.stops.ToArray())}");
            CarUpdater.ForceCarRefresh();
            return train;
        }

        /// The rail behind a stop ID that this working will actually fit on.
        ///
        /// One ID can name several RailTrack objects - modded layouts routinely
        /// duplicate an ID across the physical segments of one road - so the
        /// shortest free segment that fits is selected.
        private static RailTrack? FindSpawnTrack(string stopId, float wantedLength)
        {
            RailTrack? best = null;
            var bestLength = double.MaxValue;
            foreach (var track in RouteDestination.Goals(stopId))
            {
                if (track == null)
                    continue;
                var logic = track.LogicTrack();
                if (logic == null || logic.ID == null || logic.ID.IsGeneric())
                    continue;
                if (logic.length < wantedLength || logic.length > AiTimetable.MaxStationRoadMeters
                    || !logic.IsFree())
                    continue;
                // The shortest road the train fits in, not the longest. A long
                // component is a running line more often than it is a siding,
                // and a train wants the road that was meant for it.
                if (logic.length < bestLength)
                {
                    best = track;
                    bestLength = logic.length;
                }
            }
            return best;
        }

        /// Everything that has to be true before a train will move, done once
        /// as it is spawned.
        ///
        /// A consist arrives the way any spawned consist does: handbrakes
        /// wherever the spawner felt like putting them, and the reverser
        /// centred. A centred reverser is not just a train that will not pull -
        /// it is a train that cannot be given a road at all, because the router
        /// asks which way it means to go before planning past anything standing
        /// on the same track.
        private static void PrepareForService(List<TrainCar> cars)
        {
            foreach (var car in cars)
            {
                if (car == null)
                    continue;

                // These are ours to delete, and only ours. Without this the
                // game's own tidy-up of unused cars can take one mid-journey,
                // leaving a working that ends without arriving anywhere.
                car.preventDelete = true;

                var brakes = car.brakeSystem;
                if (brakes != null && brakes.hasHandbrake)
                    brakes.SetHandbrakePosition(0f);

                // Best effort only. A car spawned a moment ago may not have run
                // SimController.Initialize yet, and a control set before its
                // port exists is simply lost - which is why the driver sets
                // these again once it has the loco, and why no road is laid
                // until the reverser can be read back.
                var overrider = car.GetComponent<SimController>()?.controlsOverrider;
                if (overrider == null)
                    continue;
                overrider.Reverser?.Set(1f);            // forward: the loco leads
                overrider.IndependentBrake?.Set(0f);
                overrider.Handbrake?.Set(0f);
                // Held on the train brake until the driver picks it up, so a
                // train spawned on a grade does not set off on its own.
                overrider.Brake?.Set(1f);
            }
        }

        /// Whether the loco's reverser has actually taken a direction.
        ///
        /// The router asks which way a train means to go before it chooses
        /// which end to leave by, and reads that from the reverser. With the
        /// reverser still centred it has nothing to read, so it picks whichever
        /// road is cheaper - and a working built facing the other way then
        /// spends its whole journey propelling. Waiting for this is what makes
        /// laying the consist to face the road worth doing at all.
        public static bool ReverserSet(AiTrain train)
        {
            foreach (var car in train.cars)
            {
                var reverser = car == null ? null
                    : car.GetComponent<SimController>()?.controlsOverrider?.Reverser;
                if (reverser != null && Mathf.Abs(reverser.Value - 0.5f) > 0.1f)
                    return true;
            }
            return false;
        }

        /// Whether the loco is at the end of the consist the road runs towards.
        ///
        /// Measured from the cars themselves rather than from what was intended:
        /// the loco's position along the train, compared against the direction
        /// the booked road actually goes. A loco at the wrong end propels its
        /// coaches instead of pulling them.
        private static bool LocoLeads(AiTrain train, TrainRoute route)
        {
            var along = Routing.RoadHeading(route);
            if (along == null)
                return true;   // nothing to judge against; leave it alone

            var loco = train.cars.FirstOrDefault(car => car != null && car.IsLoco);
            var rear = train.cars.LastOrDefault(car => car != null && !car.IsLoco);
            if (loco == null || rear == null)
                return true;

            var alongTrain = loco.transform.position - rear.transform.position;
            alongTrain.y = 0f;
            if (alongTrain.sqrMagnitude < 1f)
                return true;
            return Vector3.Dot(alongTrain.normalized, along.Value) > 0f;
        }

        /// The direction a train standing on this road will travel when it
        /// leaves for its first call, as a world vector, or null when no road
        /// runs from here to there.
        private static Vector3? TravelDirectionFrom(RailTrack origin, string firstStopId)
        {
            var leavesByOut = Routing.PreviewDeparture(origin, firstStopId, out var cost);
            if (leavesByOut == null)
                return null;

            // A road wildly longer than the distance between its ends is a
            // working sent the wrong way round the map. It is refused here
            // rather than run, because once the consist is built facing that
            // road it is committed to it: a road out of the end the loco faces
            // beats a shorter one outright, so nothing later will reconsider.
            var direct = StraightLineTo(origin, firstStopId);
            if (direct > 1f && cost > Mathf.Max(direct * MaxRoadToDirectRatio, MinReasonableRoad))
            {
                Main.DebugLog(() => $"AI trains: {Mathf.RoundToInt(cost)}m of road to cover "
                    + $"{Mathf.RoundToInt(direct)}m to {firstStopId}; looking elsewhere");
                return null;
            }

            // Entering by the in end is leaving by the out end; see TrackGraph.
            var step = new TrackGraph.Step(origin, leavesByOut.Value);
            var travel = TrackGraph.EndPosition(step)
                - TrackGraph.EndPosition(TrackGraph.Flip(step));
            travel.y = 0f;
            return travel.sqrMagnitude < 0.01f ? (Vector3?)null : travel.normalized;
        }

        /// How much further than the crow flies a road may be before the
        /// journey is declined, and the length below which no road is worth
        /// questioning - a short hop between neighbouring platforms is several
        /// times its straight line simply because the rails curve.
        private const float MaxRoadToDirectRatio = 2.5f;
        private const float MinReasonableRoad = 3000f;

        /// Distance as the crow flies from a road to a destination, or zero
        /// when either cannot be placed.
        private static float StraightLineTo(RailTrack origin, string stopId)
        {
            if (origin == null || origin.curve == null || origin.curve.pointCount == 0)
                return 0f;
            var from = origin.curve[0].position;
            var best = 0f;
            foreach (var track in RouteDestination.Goals(stopId))
            {
                if (track == null || track.curve == null || track.curve.pointCount == 0)
                    continue;
                var distance = Vector3.Distance(from, track.curve[0].position);
                if (best == 0f || distance < best)
                    best = distance;
            }
            return best;
        }

        /// One way of laying the consist out, and which way up it is.
        private readonly struct Layout
        {
            public readonly CarSpawner.SpawnData data;
            public readonly bool flipped;

            public Layout(CarSpawner.SpawnData data, bool flipped)
            {
                this.data = data;
                this.flipped = flipped;
            }
        }

        /// Lay the consist out both ways up and take the one that actually puts
        /// the loco at the front, facing the way the train is going.
        ///
        /// Measured from the spawner's own answer rather than reasoned about.
        /// Every previous attempt at this worked out which way up the consist
        /// ought to go by following what the spawner does to the list - it
        /// reverses it unless told to flip, and negates every car's facing when
        /// it is - and every one of them got a train that pushed its coaches.
        /// The spawner will say exactly where each car lands and which way it
        /// points if it is simply asked twice, so it is asked.
        private static Layout? ChooseLayout(
            List<TrainCarLivery> consist, RailTrack track, Vector3 travel,
            GameObject locoPrefab, bool? forceFlip)
        {
            Layout? fallback = null;
            foreach (var flip in forceFlip.HasValue
                ? new[] { forceFlip.Value } : new[] { false, true })
            {
                var data = CarSpawner.GetTrackMiddleBasedSpawnData(
                    consist, null, track, 0.0, flip);
                if (data.result != CarSpawner.SpawnDataResult.OK
                    || data.carData == null || data.carData.Length == 0)
                    continue;

                var candidate = new Layout(data, flip);
                fallback = fallback ?? candidate;

                var loco = -1;
                for (var i = 0; i < data.carData.Length; i++)
                {
                    if (data.carData[i].prefab == locoPrefab)
                    {
                        loco = i;
                        break;
                    }
                }
                if (loco < 0)
                    continue;

                // Ahead of the middle of the train in the direction of travel,
                // and pointing that way itself. Both, because a loco can sit at
                // the leading end and still face backwards.
                var centre = Vector3.zero;
                foreach (var car in data.carData)
                    centre += car.position;
                centre /= data.carData.Length;

                var ahead = data.carData[loco].position - centre;
                ahead.y = 0f;
                var facing = data.carData[loco].forward;
                facing.y = 0f;

                var leads = Vector3.Dot(ahead, travel) > 0f;
                var faces = Vector3.Dot(facing, travel) > 0f;
                Main.DebugLog(() => $"AI trains: layout flip={flip} puts the loco "
                    + (leads ? "in front" : "at the back") + " facing "
                    + (faces ? "forward" : "backward"));
                if (leads && faces)
                    return candidate;
            }

            // Neither way up satisfies both - a single-car working has no
            // "ahead of the middle" to speak of - so take whichever laid out.
            return fallback;
        }

        private static string TrackName(RailTrack track)
        {
            var logic = track == null ? null : track.LogicTrack();
            return logic?.ID?.FullDisplayID ?? "unknown track";
        }

        // ----------------------------------------------------------------
        // Keeping the roster
        // ----------------------------------------------------------------

        /// How long a working may exist before it is taken off the map whatever
        /// it is doing. A working that cannot get past something - a player
        /// parked across its road, a platform that never clears - would
        /// otherwise sit there holding crossings for the rest of the session.
        private const float MaxLifetimeSeconds = 45f * 60f;

        /// Gap between spawns, so turning this on does not put every working on
        /// the map in the same second.
        private const float SpawnIntervalSeconds = 90f;
        private const float RetrySpawnSeconds = 15f;

        /// Passes with no road before a working is judged finished. At a pass
        /// every five seconds this is a minute of trying, which is long enough
        /// to outlast a platform being occupied or a crossing held.
        private const int RoadlessPassesBeforeRetiring = 12;

        /// A working to build again the other way up, once the road it was
        /// standing on is clear of the consist that has just been removed.
        private sealed class Rebuild
        {
            public readonly string origin;
            public readonly List<string> stops;
            public readonly bool flip;
            public int attemptsLeft;

            public Rebuild(AiTrain train)
            {
                origin = train.originTrackId;
                stops = train.stops;
                flip = !train.spawnFlipped;
                attemptsLeft = RebuildAttempts;
            }
        }

        private static Rebuild? pendingRebuild;

        /// Passes to keep trying the rebuild for. The road usually reads clear
        /// on the next one; a few in hand covers a slow removal.
        private const int RebuildAttempts = 4;

        private static float nextSpawnTime;
        private static bool? lastCanRun;
        private static readonly System.Random random = new System.Random();

        /// One pass over the roster: retire what has finished, lay roads for
        /// what has not got one, and top up to the wanted count.
        ///
        /// Called on a timer rather than every frame. Nothing here is urgent -
        /// a working takes minutes to run - and the route table it reads is
        /// itself only advanced once a second.
        public static void Supervise()
        {
            var canRun = CanRunInWorld;
            if (canRun != lastCanRun)
            {
                lastCanRun = canRun;
                Sessions.AddTag(ControlTag);
            }
            if (!canRun || !Main.settings.aiTrainsEnabled)
            {
                pendingRebuild = null;
                if (Count > 0 && RouteNetwork.IsAuthority
                    && !UnloadWatcher.isUnloading && !UnloadWatcher.isQuitting)
                    DespawnAll();
                return;
            }

            foreach (var train in active.Values.ToList())
            {
                if (!train.Alive)
                {
                    // The cars went without us: deleted by the game, or taken
                    // apart by a player. Drop the entry rather than keep a
                    // working made of nothing.
                    Main.DebugLog(() =>
                        $"AI train {train.id} lost its cars to something else; removing");
                    Despawn(train);
                    continue;
                }
                if (Time.time - train.spawnedAt > MaxLifetimeSeconds)
                {
                    Main.DebugLog(() => $"AI train {train.id} timed out; removing");
                    Despawn(train);
                    continue;
                }

                if (train.completed)
                {
                    if (train.IsStopped)
                        Despawn(train);
                    continue;
                }

                // Coupling completes after spawning. Give it time, then release
                // the road and retire a working that has split or joined other cars.
                if (!train.HasIntactConsist)
                {
                    if (!string.IsNullOrEmpty(train.routeId) || Time.time - train.spawnedAt >= 15f)
                        Despawn(train);
                    continue;
                }

                var road = Routing.GetRoute(train.routeId);
                if (road != null && road.status != RouteStatus.Failed)
                {
                    train.roadlessPasses = 0;
                    continue;
                }

                if (!train.orientationChecked && pendingRebuild != null)
                    continue;

                // No road, or one that would not plan. Either way the thing to
                // do is ask for another; a road is refused all the time for
                // reasons that clear on their own - a platform occupied, a
                // crossing held by somebody else.
                if (TryLayRoad(train))
                {
                    train.roadlessPasses = 0;
                    continue;
                }

                if (!active.ContainsKey(train.id))
                    continue;   // an orientation rebuild already retired this consist
                if (++train.roadlessPasses < RoadlessPassesBeforeRetiring)
                    continue;

                Main.DebugLog(() => $"AI train {train.id} could not get a road; removing");
                Despawn(train);
            }

            // A working that came out backwards, put back the other way up.
            // Ahead of any new one: it has a platform standing empty waiting
            // for it, and something else taking that road would strand it.
            if (pendingRebuild != null)
            {
                if (Count >= Capacity)
                    return;
                var rebuilt = Spawn(random, null, pendingRebuild);
                if (rebuilt != null)
                {
                    Main.DebugLog(() =>
                        $"AI train {rebuilt.id} rebuilt at {pendingRebuild!.origin}");
                    pendingRebuild = null;
                }
                else if (--pendingRebuild.attemptsLeft <= 0)
                {
                    Main.DebugLog(() => "AI trains: gave up rebuilding at "
                        + pendingRebuild!.origin);
                    pendingRebuild = null;
                }
                return;
            }

            if (Count >= Capacity)
                return;
            if (Time.time < nextSpawnTime)
                return;
            // A spawn that found nowhere to go is retried sooner than one that
            // worked. Platforms come free constantly, and waiting the full gap
            // on a railway that happened to be busy for a moment would leave
            // the map empty for far longer than intended.
            nextSpawnTime = Time.time
                + (Spawn(random) == null ? RetrySpawnSeconds : SpawnIntervalSeconds);
        }

        /// Lay the road a working runs. Failure is not fatal: the trainset may
        /// not have finished forming, or the way may be blocked just now, and
        /// the next pass tries again.
        private static bool TryLayRoad(AiTrain train)
        {
            var trainset = train.Trainset;
            if (trainset == null || train.stops.Count == 0)
            {
                Main.DebugLog(() => $"AI train {train.id} has no consist to route yet "
                    + $"(trainset {(trainset == null ? "null" : "ok")}, "
                    + $"{train.stops.Count} stop(s))");
                return false;
            }

            // Nothing is laid until the loco has stated a direction, because the
            // router reads that before it picks which end to leave by. Asking
            // too early got a road chosen on cost alone, against the way the
            // consist had deliberately been built to face.
            if (!ReverserSet(train))
            {
                Main.DebugLog(() =>
                    $"AI train {train.id} is not in gear yet; waiting before laying a road");
                return false;
            }

            var route = Routing.SetRoute(trainset, train.stops, startStop: train.stopIndex,
                aiTrain: train);
            if (route.status == RouteStatus.Failed)
            {
                Main.DebugLog(() =>
                    $"AI train {train.id} could not be given a road: {route.message}");
                return false;
            }
            Routing.PublishRoutes();
            Main.DebugLog(() => $"AI train {train.id} took road {route.id}");

            // Whether the loco actually ended up leading. Reported rather than
            // corrected: rebuilding the train here deleted it and then failed
            // to put another back, because the road it had just left was still
            // occupied by its own cars going away, so a working vanished the
            // moment it was given a road.
            //
            // It should also now be rare. The router asks which way a train
            // means to go before it picks an end, and until recently it could
            // not see a steam loco's reverser at all, so it chose freely and
            // disagreed with the guess made at spawn about half the time.
            if (!train.orientationChecked)
            {
                train.orientationChecked = true;
                if (!LocoLeads(train, route))
                {
                    // Built the wrong way round. It cannot be turned, so it is
                    // built again the other way - but not here. Deleting a
                    // consist and immediately spawning another on the road it
                    // was standing on fails every time, because its own cars are
                    // still being removed and the road still reads as occupied.
                    // The rebuild is left for a later pass, by which time they
                    // have actually gone.
                    Main.DebugLog(() => $"AI train {train.id} is propelling; "
                        + "will be built the other way round");
                    pendingRebuild = new Rebuild(train);
                    Despawn(train);
                    return false;
                }
            }
            return true;
        }

        // ----------------------------------------------------------------
        // Despawning
        // ----------------------------------------------------------------

        /// Take a working off the map.
        ///
        /// The road goes first. ReleaseAllocation reads the trainset to work out
        /// what to hand back, so deleting the cars before clearing the route
        /// strands every junction reservation and the reserved signal with it.
        public static void Despawn(AiTrain train)
        {
            if (train == null)
                return;

            if (!string.IsNullOrEmpty(train.routeId))
            {
                Routing.ClearRoute(train.routeId);
                train.routeId = "";
            }

            var carSpawner = SingletonBehaviour<CarSpawner>.Instance;
            var toDelete = train.cars.Where(car => car != null).ToList();
            if (carSpawner != null && toDelete.Count > 0)
                carSpawner.DeleteTrainCars(toDelete, forceInstantDestroy: true);
            aiCarGuids.ExceptWith(train.carGuids);

            train.cars.Clear();
            active.Remove(train.id);
            AiDrivers.Remove(train.id);
            Main.DebugLog(() => $"AI train {train.id} despawned");
            CarUpdater.ForceCarRefresh();
        }

        public static void DespawnAll()
        {
            pendingRebuild = null;
            foreach (var train in active.Values.ToList())
                Despawn(train);
            active.Clear();
            aiCarGuids.Clear();
        }

        /// Drop everything without touching the world. Used on world unload,
        /// where the cars are already being destroyed and asking the spawner to
        /// delete them would be reaching into a scene that is going away.
        public static void Reset()
        {
            active.Clear();
            aiCarGuids.Clear();
            locoGroups = null;
            nextId = 1;
            nextSpawnTime = 0f;
            lastCanRun = null;
            coachLiveries = null;
            pendingRebuild = null;
            AiTimetable.Reset();
            AiDrivers.Reset();
        }

        // ----------------------------------------------------------------
        // Keeping them out of the save
        // ----------------------------------------------------------------

        /// Ambient workings are scenery, not part of the world's state. Left
        /// alone they would be written into the save like any other spawned car
        /// and come back on load as a stray consist parked across a running
        /// line, once per save, for ever.
        ///
        /// They are taken out of the save data rather than taken off the map.
        /// Deleting them here looked tidier - what the save records and what the
        /// world holds could never disagree - but this is not called only when
        /// the game is saved to disk. A hosted session builds car data far more
        /// often than that, and every one of those wiped every working seconds
        /// after it had set off. A working that is running is not something a
        /// save is entitled to end.
        [HarmonyPatch(typeof(CarsSaveManager), nameof(CarsSaveManager.GetCarsSaveData))]
        public static class CarsSaveManagerGetCarsSaveDataPatch
        {
            private const string CarsDataKey = "carsData";
            private const string CarGuidKey = "carGuid";

            public static void Postfix(JObject __result)
            {
                if (__result == null || aiCarGuids.Count == 0)
                    return;
                if (!(__result[CarsDataKey] is JArray cars))
                    return;

                var removed = 0;
                for (var i = cars.Count - 1; i >= 0; i--)
                {
                    var guid = cars[i]?[CarGuidKey]?.Value<string>();
                    if (guid != null && aiCarGuids.Contains(guid))
                    {
                        cars.RemoveAt(i);
                        removed++;
                    }
                }
                if (removed > 0)
                    Main.DebugLog(() => $"AI trains: kept {removed} car(s) out of the save");
            }
        }
    }
}
