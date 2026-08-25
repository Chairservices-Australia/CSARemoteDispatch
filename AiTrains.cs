using DV.Logic.Job;
using DV.ThingTypes;
using DV.ThingTypes.TransitionHelpers;
using DV.Utils;
using HarmonyLib;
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

        /// The road laid for this working, so it can be given back before the
        /// cars are deleted. Releasing an allocation reads the trainset, so
        /// deleting first would leak every junction and signal it holds.
        public string routeId = "";

        /// Where this working calls, in order, and how far down that list it
        /// has got. The last entry is where it finishes and is deleted.
        public readonly List<string> stops;
        public int stopIndex;

        /// When it was spawned, so a working that gets stuck behind something
        /// it cannot pass is eventually cleaned up rather than sitting on the
        /// map for ever holding crossings.
        public readonly float spawnedAt;

        public AiTrain(string id, List<TrainCar> cars, List<string> stops)
        {
            this.id = id;
            this.cars = cars;
            this.stops = stops;
            spawnedAt = Time.time;
        }

        /// The consist as the rest of the mod sees it. Read rather than stored
        /// because coupling and uncoupling rebuild trainsets, and a player is
        /// perfectly able to walk up and uncouple one of these.
        public Trainset? Trainset =>
            cars.Count == 0 || cars[0] == null ? null : cars[0].trainset;

        public bool Alive => cars.Count > 0 && cars.Any(car => car != null);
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
        /// Coaches per working. Short consists are deliberate: both the network
        /// cost of a moving trainset and its physics cost scale per car, and a
        /// moving trainset is sent to every client on every network tick where
        /// a parked one is skipped entirely.
        private const int MinCoaches = 2;
        private const int MaxCoaches = 5;

        /// Clearance wanted beyond the length of the consist itself, so a
        /// working is never spawned into a track it only just fits.
        private const float SpawnMarginMeters = 20f;

        private static readonly Dictionary<string, AiTrain> active =
            new Dictionary<string, AiTrain>();
        private static int nextId = 1;

        public static IEnumerable<AiTrain> All => active.Values;
        public static int Count => active.Count;

        /// True when ambient workings should exist at all: turned on, world
        /// loaded, and this instance is the one that owns the world.
        public static bool Enabled =>
            Main.settings.aiTrainsEnabled && !RouteNetwork.IsRemoteClient;

        /// Every car belonging to an ambient working, by GUID. Used to keep them
        /// out of the save and to flag them on the map.
        private static readonly HashSet<string> aiCarGuids = new HashSet<string>();

        public static bool IsAiCar(TrainCar car) =>
            car != null && aiCarGuids.Contains(car.CarGUID);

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
                var tender = TenderFor(loco, model);
                var liveries = new List<TrainCarLivery> { loco };
                if (tender != null)
                    liveries.Add(tender);
                groups.Add(new LocoGroup(loco.id, liveries));
                Main.DebugLog(() => tender == null
                    ? $"AI trains: steam loco '{loco.id}' (no tender)"
                    : $"AI trains: steam loco '{loco.id}' + tender '{tender.id}'");
            }

            if (groups.Count == 0)
                Main.DebugLog(() => "AI trains: no steam locomotives found.");
            return groups;
        }

        /// The tender that belongs to a steam loco, where it needs one.
        ///
        /// The game's heavy steamer is the one case that can be answered
        /// exactly, from the enum. For anything else the pairing is not
        /// recorded anywhere this mod can read, so the loco is treated as
        /// self-contained and the tender - if it wants one - is named in
        /// settings against the loco's livery ID.
        private static TrainCarLivery? TenderFor(TrainCarLivery loco, DVObjectModel model)
        {
            if (loco.v1 == TrainCarType.LocoSteamHeavy)
                return TrainCarType.Tender.ToV2();

            var configured = Main.settings.TenderLiveryIdFor(loco.id);
            if (string.IsNullOrEmpty(configured))
                return null;
            return model.TryGetLivery(configured, out var tender) ? tender : null;
        }

        /// The coaches available to make a working up from.
        private static readonly TrainCarType[] CoachTypes =
        {
            TrainCarType.PassengerRed,
            TrainCarType.PassengerGreen,
            TrainCarType.PassengerBlue,
        };

        /// A random working: one steam loco group and a rake of coaches all of
        /// one livery, the way a real set is kept together.
        private static List<TrainCarLivery>? ComposeConsist(System.Random random)
        {
            var groups = LocoGroups;
            if (groups.Count == 0)
                return null;

            var group = groups[random.Next(groups.Count)];
            var coachLivery = CoachTypes[random.Next(CoachTypes.Length)].ToV2();
            if (coachLivery == null)
                return null;

            var consist = new List<TrainCarLivery>(group.liveries);
            var coaches = random.Next(MinCoaches, MaxCoaches + 1);
            for (var i = 0; i < coaches; i++)
                consist.Add(coachLivery);
            return consist;
        }

        // ----------------------------------------------------------------
        // Spawning
        // ----------------------------------------------------------------

        /// Put a working on the map. Returns null when there was nowhere to put
        /// it, which is not an error: the yards are busy and it will be tried
        /// again later.
        public static AiTrain? Spawn(System.Random random)
        {
            if (!Enabled)
                return null;
            var carSpawner = SingletonBehaviour<CarSpawner>.Instance;
            if (carSpawner == null)
                return null;

            var consist = ComposeConsist(random);
            if (consist == null || consist.Count == 0)
                return null;

            var wanted = carSpawner.GetTotalCarLiveriesLength(consist, includeSeparationBetweenCars: true)
                + SpawnMarginMeters;
            var track = FindSpawnTrack(wanted, random);
            if (track == null)
                return null;

            // playerSpawnedCars: true is not cosmetic. A loco spawned any other
            // way registers a debt tracker with LocoDebtController, and the
            // player is then billed for the fuel and damage of a train they
            // never asked for. Player-spawned cars get a dummy tracker instead.
            var cars = carSpawner.SpawnCarTypesOnTrack(
                consist,
                carsOrientationReversed: null,
                railTrack: track,
                preventAutoCoupleOnLastCars: true,
                applyHandbrakeOnLastCars: false,
                startSpan: 0.0,
                flipTrainConsist: random.Next(2) == 0,
                playerSpawnedCars: true);

            if (cars == null || cars.Count == 0)
                return null;

            var id = "ai" + nextId++;
            var train = new AiTrain(id, cars, new List<string>());
            active[id] = train;
            foreach (var car in cars.Where(car => car != null))
                aiCarGuids.Add(car.CarGUID);

            Main.DebugLog(() =>
                $"AI train {id} spawned on {TrackName(track)}: {cars.Count} cars");
            CarUpdater.ForceCarRefresh();
            return train;
        }

        /// A track long enough and empty enough to put a working on.
        ///
        /// Any free track in the world, for now, which is enough to spawn
        /// against but not where a passenger train belongs. Choosing platforms
        /// is the timetable's job and comes with it. It should also lean away
        /// from busy yards when it does: a train moving through one wakes every
        /// car on the chain of occupied tracks connected to it, which is the
        /// largest avoidable cost these workings carry.
        private static RailTrack? FindSpawnTrack(float wantedLength, System.Random random)
        {
            var candidates = new List<RailTrack>();
            foreach (var track in TrackCatalog.All)
            {
                if (track == null)
                    continue;
                var logic = track.LogicTrack();
                if (logic == null || logic.length < wantedLength)
                    continue;
                if (!logic.IsFree())
                    continue;
                candidates.Add(track);
            }
            if (candidates.Count == 0)
                return null;
            return candidates[random.Next(candidates.Count)];
        }

        private static string TrackName(RailTrack track)
        {
            var logic = track == null ? null : track.LogicTrack();
            return logic?.ID?.FullDisplayID ?? "unknown track";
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

            foreach (var car in train.cars.Where(car => car != null))
                aiCarGuids.Remove(car.CarGUID);

            var carSpawner = SingletonBehaviour<CarSpawner>.Instance;
            var toDelete = train.cars.Where(car => car != null).ToList();
            if (carSpawner != null && toDelete.Count > 0)
                carSpawner.DeleteTrainCars(toDelete);

            train.cars.Clear();
            active.Remove(train.id);
            Main.DebugLog(() => $"AI train {train.id} despawned");
            CarUpdater.ForceCarRefresh();
        }

        public static void DespawnAll()
        {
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
        }

        // ----------------------------------------------------------------
        // Keeping them out of the save
        // ----------------------------------------------------------------

        /// Ambient workings are scenery, not part of the world's state. Left
        /// alone they would be written into the save like any other spawned car
        /// and come back on load as a stray consist parked across a running
        /// line, once per save, for ever.
        ///
        /// They are removed before the save is built rather than filtered out of
        /// it, so what the save records and what the world holds never disagree.
        [HarmonyPatch(typeof(CarsSaveManager), nameof(CarsSaveManager.GetCarsSaveData))]
        public static class CarsSaveManagerGetCarsSaveDataPatch
        {
            public static void Prefix()
            {
                if (Count == 0)
                    return;
                Main.DebugLog(() => $"AI trains: clearing {Count} working(s) before save");
                DespawnAll();
            }
        }
    }
}
