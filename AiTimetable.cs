using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DvMod.RemoteDispatch
{
    /// Where ambient passenger workings call, and the itineraries they run.
    ///
    /// A working is a full cycle: it starts somewhere, calls at a few places in
    /// turn and finishes, at which point it is taken off the map. Nothing here
    /// creates a job, claims a job track or touches JobData - a working only
    /// ever stands at a platform for a minute and moves on.
    public static class AiTimetable
    {
        /// Track type suffixes as the game writes them in a track ID.
        /// "GF-D5LP" is loading-passenger: the platform road that passenger
        /// work is booked to, and the only place a passenger train belongs.
        private const string LoadingPassenger = "LP";
        private const string StoragePassenger = "SP";

        /// Calls in one working, not counting where it starts.
        ///
        /// At least three, so a working is a journey rather than a hop between
        /// two stations that then ends. Not many more: every call is another
        /// leg to plan and another stand, and a road that calls everywhere
        /// spends its life stopping.
        private const int MinCalls = 3;
        private const int MaxCalls = 5;

        /// Somewhere a passenger working can call.
        public sealed class PassengerStation
        {
            public string yardId = "";

            /// Platform roads, as route stop IDs. More than one is normal at a
            /// large station and lets a working take whichever is clear.
            public List<string> platforms = new List<string>();

            /// Where a working may be put out of the way: the passenger storage
            /// roads, or the platforms again when a station has none. Used for
            /// starting and finishing, so a working is not born or deleted
            /// standing in the way of somebody's job.
            public List<string> sidings = new List<string>();

            /// Roughly where this is, for choosing calls that lie along the way
            /// rather than doubling back across the map.
            public Vector3 position;
        }

        private static List<PassengerStation>? stations;

        /// Every station a passenger working can call at. Built once: the
        /// railway does not change while the world is loaded, and walking every
        /// track in the world is not something to repeat on a timer.
        public static IReadOnlyList<PassengerStation> Stations
        {
            get
            {
                if (stations == null)
                    stations = BuildStations();
                return stations;
            }
        }

        public static void Reset() => stations = null;

        private static List<PassengerStation> BuildStations()
        {
            var byYard = new Dictionary<string, PassengerStation>();

            foreach (var track in TrackCatalog.All)
            {
                if (track == null)
                    continue;
                var logic = track.LogicTrack();
                var id = logic?.ID;
                if (id == null || string.IsNullOrEmpty(id.yardId))
                    continue;

                var type = TrackTypeOf(id.SignIDTrackPart);
                if (type != LoadingPassenger && type != StoragePassenger)
                    continue;

                if (!byYard.TryGetValue(id.yardId, out var station))
                {
                    byYard[id.yardId] = station = new PassengerStation { yardId = id.yardId };
                }
                var stopId = id.FullDisplayID;
                if (type == LoadingPassenger)
                {
                    if (!station.platforms.Contains(stopId))
                        station.platforms.Add(stopId);
                }
                else if (!station.sidings.Contains(stopId))
                {
                    station.sidings.Add(stopId);
                }
                station.position = track.transform.position - WorldMover.currentMove;
            }

            // Passenger Jobs' rural platforms are stations in their own right.
            // They carry no TrackID of their own, so they are addressed by the
            // regional prefix the router already understands.
            foreach (var id in Stations_RegionalIds())
            {
                if (byYard.ContainsKey(id))
                    continue;
                if (!DvMod.RemoteDispatch.Stations.TryRegionalStation(id, out var tracks, out var center)
                    || tracks.Count == 0)
                    continue;
                var stopId = RouteDestination.RegionalPrefix + id;
                byYard[id] = new PassengerStation
                {
                    yardId = id,
                    platforms = new List<string> { stopId },
                    sidings = new List<string>(),
                    position = new Vector3((float)center.x, 0f, (float)center.z),
                };
            }

            var result = byYard.Values.Where(station => station.platforms.Count > 0).ToList();
            Main.DebugLog(() => "AI trains: " + result.Count
                + " passenger station(s): " + string.Join(", ",
                    result.Select(station => station.yardId).ToArray()));
            return result;
        }

        private static List<string> Stations_RegionalIds()
        {
            try
            {
                return DvMod.RemoteDispatch.Stations.RegionalStationIds();
            }
            catch
            {
                return new List<string>();
            }
        }

        /// The type letters at the end of a track ID's track part - "5LP" is
        /// LP. Read from the public display form rather than the private field
        /// behind it, so this does not depend on how the ID is stored.
        private static string TrackTypeOf(string signIdTrackPart)
        {
            if (string.IsNullOrEmpty(signIdTrackPart))
                return "";
            var start = signIdTrackPart.Length;
            while (start > 0 && char.IsLetter(signIdTrackPart[start - 1]))
                start--;
            return signIdTrackPart.Substring(start);
        }

        /// One working's itinerary: where it starts, and every call after that.
        public sealed class Itinerary
        {
            /// The road the train is put on, which is not a call - it is
            /// already there.
            public string originTrackId = "";
            public string originYardId = "";

            /// Everything it then runs to, in order. The last is where it
            /// finishes and is taken off the map.
            public List<string> stops = new List<string>();

            public List<string> yardIds = new List<string>();
        }

        /// Make up a working: a start, a few calls along the way, and an end.
        ///
        /// Calls after the first are chosen for lying further along than the one
        /// before, measured from the start, so a working reads as going
        /// somewhere rather than wandering between neighbours.
        public static Itinerary? Compose(System.Random random) => Compose(random, null);

        /// As Compose, but starting from a named station road. Used to put a
        /// working somewhere in particular to watch what it does, rather than
        /// waiting for one to be scheduled there.
        public static Itinerary? Compose(System.Random random, string? originStopId)
        {
            var all = Stations;
            if (all.Count < 2)
                return null;

            if (!string.IsNullOrEmpty(originStopId))
                return ComposeFrom(random, originStopId!);

            // A working is only ever started at a real station road. Passenger
            // Jobs' rural platforms are sections of open main line: putting a
            // train on one means putting it on a running line, among whatever
            // else is using it, which is both wrong to look at and the reason
            // the router then refuses to plan past the cars sharing the track.
            // They stay perfectly good as calls along the way.
            var startCandidates = all.Where(CanStartHere).ToList();
            if (startCandidates.Count == 0)
                return null;
            var origin = startCandidates[random.Next(startCandidates.Count)];
            var startId = PickRoad(origin, preferSiding: true, random);
            if (string.IsNullOrEmpty(startId))
                return null;

            // Somewhere genuinely else to head for, so the working has a
            // direction before the calls between are chosen.
            var others = all.Where(station => station != origin).ToList();
            if (others.Count == 0)
                return null;
            var final = others[random.Next(others.Count)];

            var itinerary = new Itinerary
            {
                originTrackId = startId,
                originYardId = origin.yardId,
            };
            itinerary.yardIds.Add(origin.yardId);

            var calls = random.Next(MinCalls, MaxCalls + 1);
            var intermediates = calls - 1;
            if (intermediates > 0)
            {
                var wanted = Vector3.Distance(origin.position, final.position);
                var between = others
                    .Where(station => station != final)
                    .Where(station => Vector3.Distance(origin.position, station.position) < wanted)
                    .OrderBy(station => Vector3.Distance(origin.position, station.position))
                    .ToList();
                // Spread the picks across what lies between rather than taking
                // the nearest few, which would stop three times in one valley.
                while (intermediates > 0 && between.Count > 0)
                {
                    var index = random.Next(between.Count);
                    var station = between[index];
                    between.RemoveAt(index);
                    var road = PickRoad(station, preferSiding: false, random);
                    if (string.IsNullOrEmpty(road))
                        continue;
                    itinerary.stops.Add(road);
                    itinerary.yardIds.Add(station.yardId);
                    intermediates--;
                }

                // Nothing suitable lay between - a working starting at the end
                // of a branch has nowhere on the way to its destination - so
                // the shortfall is made up from anywhere else. A call that is
                // slightly out of the way still beats running light between two
                // stations and stopping.
                if (intermediates > 0)
                {
                    var elsewhere = others
                        .Where(station => station != final)
                        .Where(station => !itinerary.yardIds.Contains(station.yardId))
                        .ToList();
                    while (intermediates > 0 && elsewhere.Count > 0)
                    {
                        var index = random.Next(elsewhere.Count);
                        var station = elsewhere[index];
                        elsewhere.RemoveAt(index);
                        var road = PickRoad(station, preferSiding: false, random);
                        if (string.IsNullOrEmpty(road))
                            continue;
                        itinerary.stops.Add(road);
                        itinerary.yardIds.Add(station.yardId);
                        intermediates--;
                    }
                }

                // Chosen at random from what lay between, so put them back in
                // the order they are actually passed.
                Reorder(itinerary, origin.position);
            }

            // A working finishes clear of the platforms where it can, so the
            // last thing it does is not to stand in a job's way until it is
            // deleted. It finishes at a real station road for the same reason
            // it starts at one: it stands there until it is taken away.
            if (!CanStartHere(final))
            {
                var settled = others.Where(CanStartHere).ToList();
                if (settled.Count == 0)
                    return null;
                final = settled[random.Next(settled.Count)];
            }
            var endId = PickRoad(final, preferSiding: true, random);
            if (string.IsNullOrEmpty(endId))
                return null;
            itinerary.stops.Add(endId);
            itinerary.yardIds.Add(final.yardId);

            // Short of the minimum means the railway could not offer enough
            // clear platforms just now. Refused rather than run as a two-stop
            // hop: the next attempt is only seconds away, and by then a
            // platform somewhere will have cleared.
            if (itinerary.stops.Count < MinCalls)
            {
                Main.DebugLog(() => $"AI timetable: only {itinerary.stops.Count} clear call(s)"
                    + $" from {origin.yardId}; wanted {MinCalls}");
                return null;
            }
            return itinerary;
        }

        /// A working starting from one named road, whatever the scheduler would
        /// have picked. The calls after it are chosen exactly as usual.
        private static Itinerary? ComposeFrom(System.Random random, string originStopId)
        {
            var origin = Stations.FirstOrDefault(station =>
                station.platforms.Contains(originStopId) || station.sidings.Contains(originStopId));

            // A track ID has a long form and a short one - "HB-F-04-SP" and
            // "HB-F4SP" name the same rails - and which one is to hand depends
            // on where it was read. Anything naming the same rails is accepted.
            if (origin == null)
            {
                var wantedGoals = RouteDestination.Goals(originStopId);
                if (wantedGoals.Count > 0)
                {
                    foreach (var station in Stations)
                    {
                        var match = station.sidings.Concat(station.platforms).FirstOrDefault(
                            stop => RouteDestination.Goals(stop).Overlaps(wantedGoals));
                        if (match == null)
                            continue;
                        originStopId = match;
                        origin = station;
                        break;
                    }
                }
            }

            if (origin == null)
            {
                Main.DebugLog(() =>
                    $"AI timetable: '{originStopId}' is not a passenger road this knows");
                return null;
            }
            if (!IsClear(originStopId))
            {
                Main.DebugLog(() => $"AI timetable: '{originStopId}' is occupied");
                return null;
            }

            var others = Stations.Where(station => station != origin).ToList();
            if (others.Count == 0)
                return null;

            var itinerary = new Itinerary
            {
                originTrackId = originStopId,
                originYardId = origin.yardId,
            };
            itinerary.yardIds.Add(origin.yardId);

            var wanted = random.Next(MinCalls, MaxCalls + 1);
            var pool = others.ToList();
            while (itinerary.stops.Count < wanted && pool.Count > 0)
            {
                var index = random.Next(pool.Count);
                var station = pool[index];
                pool.RemoveAt(index);
                var preferSiding = itinerary.stops.Count == wanted - 1;
                if (preferSiding && !CanStartHere(station))
                    continue;   // it stands here until it is taken away
                var road = PickRoad(station, preferSiding, random);
                if (string.IsNullOrEmpty(road))
                    continue;
                itinerary.stops.Add(road);
                itinerary.yardIds.Add(station.yardId);
            }

            if (itinerary.stops.Count < MinCalls)
            {
                Main.DebugLog(() => $"AI timetable: only {itinerary.stops.Count} clear call(s)"
                    + $" from {originStopId}; wanted {MinCalls}");
                return null;
            }
            Reorder(itinerary, origin.position);
            return itinerary;
        }

        /// Put the intermediate calls in the order they are reached.
        ///
        /// Only the calls are sorted; the final stop is added afterwards and the
        /// origin is not a stop at all.
        private static void Reorder(Itinerary itinerary, Vector3 from)
        {
            if (itinerary.stops.Count < 2)
                return;
            var paired = itinerary.stops
                .Select((stop, index) => new { stop, yard = itinerary.yardIds[index + 1] })
                .OrderBy(entry => DistanceToYard(entry.yard, from))
                .ToList();
            itinerary.stops = paired.Select(entry => entry.stop).ToList();
            var yards = new List<string> { itinerary.yardIds[0] };
            yards.AddRange(paired.Select(entry => entry.yard));
            itinerary.yardIds = yards;
        }

        private static float DistanceToYard(string yardId, Vector3 from)
        {
            var station = Stations.FirstOrDefault(item => item.yardId == yardId);
            return station == null ? float.MaxValue : Vector3.Distance(from, station.position);
        }

        /// A road at this station that is currently clear, preferring the
        /// sidings when asked - a working starting or finishing should not take
        /// a platform it is going to sit on.
        private static string PickRoad(
            PassengerStation station, bool preferSiding, System.Random random)
        {
            if (preferSiding)
            {
                var siding = PickClear(station.sidings, random);
                if (!string.IsNullOrEmpty(siding))
                    return siding;
            }
            return PickClear(station.platforms, random);
        }

        private static string PickClear(List<string> stopIds, System.Random random)
        {
            if (stopIds.Count == 0)
                return "";
            var clear = stopIds.Where(IsClear).ToList();
            if (clear.Count == 0)
                return "";
            return clear[random.Next(clear.Count)];
        }

        /// Whether a working may be stood at this station rather than merely
        /// call there: it needs a road of its own, not a stretch of main line.
        ///
        /// A regional platform has no track ID of its own, and the rail behind
        /// it is a main-line component that can run for kilometres and carry
        /// anything. Length is the test that catches the same thing at an
        /// ordinary yard whose ID happens to sit on a very long component.
        private static bool CanStartHere(PassengerStation station)
        {
            foreach (var stopId in station.sidings.Concat(station.platforms))
            {
                if (RouteDestination.IsRegional(stopId))
                    continue;
                foreach (var track in RouteDestination.Goals(stopId))
                {
                    var logic = track == null ? null : track.LogicTrack();
                    if (logic == null || logic.ID == null || logic.ID.IsGeneric())
                        continue;
                    if (logic.length <= MaxStationRoadMeters)
                        return true;
                }
            }
            return false;
        }

        /// Longer than this and it is a running line, not a station road.
        private const double MaxStationRoadMeters = 900.0;

        /// Nothing standing on any of the rails this stop names. A regional
        /// platform is a section of main line, so it is judged by the tracks the
        /// router would accept as arrival rather than by a logic track of its
        /// own.
        public static bool IsClear(string stopId)
        {
            var goals = RouteDestination.Goals(stopId);
            if (goals.Count == 0)
                return false;
            foreach (var track in goals)
            {
                var logic = track == null ? null : track.LogicTrack();
                if (logic != null && !logic.IsFree())
                    return false;
            }
            return true;
        }
    }
}
