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

        /// How far along the run a call has to be from the one before it to be
        /// worth making. Two platforms almost side by side are one stop as far
        /// as a working is concerned, and calling at both means stopping twice
        /// in the same place.
        private const float MinLegMeters = 800f;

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
            // Shuffled and taken in turn, rather than drawn by index from a list
            // that is always in the same order. A station whose roads happen to
            // be occupied no longer costs the whole attempt either: the next one
            // is tried instead, so a busy yard does not keep the map empty.
            var origin = (PassengerStation?)null;
            var startId = "";
            foreach (var station in Shuffled(all.Where(CanStartHere), random))
            {
                var road = PickRoad(station, preferSiding: true, random);
                if (string.IsNullOrEmpty(road))
                    continue;
                origin = station;
                startId = road;
                break;
            }
            if (origin == null)
                return null;

            // Somewhere genuinely else to head for, so the working has a
            // direction before the calls between are chosen. Chosen from the
            // places a train may be left standing, because that is where it
            // finishes; picking anywhere and correcting it afterwards narrowed
            // the choice to whatever the correction happened to land on.
            var others = all.Where(station => station != origin).ToList();
            var final = Shuffled(others.Where(CanStartHere), random).FirstOrDefault();
            if (final == null)
                return null;

            var itinerary = new Itinerary
            {
                originTrackId = startId,
                originYardId = origin.yardId,
            };
            itinerary.yardIds.Add(origin.yardId);

            var intermediates = random.Next(MinCalls, MaxCalls + 1) - 1;
            if (intermediates > 0)
            {
                // Calls are taken along the line from the start to the finish
                // and kept in that order, rather than picked from anywhere and
                // sorted afterwards.
                //
                // This is what stops a working propelling. A train that calls
                // somewhere it has already gone past has to come back for it,
                // and coming back means running with the loco behind the
                // coaches - there is nowhere on this railway for it to run
                // round them. Only calls that keep it moving the same way are
                // offered, so every leg is a continuation of the last.
                var axis = final.position - origin.position;
                axis.y = 0f;
                var reach = axis.magnitude;
                if (reach > 1f)
                {
                    axis /= reach;
                    var onTheWay = Shuffled(others.Where(station => station != final), random)
                        .Select(station => new
                        {
                            station,
                            along = Vector3.Dot(station.position - origin.position, axis),
                        })
                        .Where(entry => entry.along > MinLegMeters
                            && entry.along < reach - MinLegMeters)
                        .OrderBy(entry => entry.along)
                        .ToList();

                    foreach (var entry in onTheWay)
                    {
                        if (intermediates == 0)
                            break;
                        var road = PickRoad(entry.station, preferSiding: false, random);
                        if (string.IsNullOrEmpty(road))
                            continue;
                        itinerary.stops.Add(road);
                        itinerary.yardIds.Add(entry.station.yardId);
                        intermediates--;
                    }
                }
            }

            // A working finishes clear of the platforms where it can, so the
            // last thing it does is not to stand in a job's way until it is
            // deleted.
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
            var departureStations = Stations.Where(CanStartHere).ToList();
            var origin = departureStations.FirstOrDefault(station =>
                station.platforms.Contains(originStopId) || station.sidings.Contains(originStopId));

            // A track ID has a long form and a short one - "HB-F-04-SP" and
            // "HB-F4SP" name the same rails - and which one is to hand depends
            // on where it was read. Anything naming the same rails is accepted.
            if (origin == null)
            {
                var wantedGoals = RouteDestination.Goals(originStopId);
                if (wantedGoals.Count > 0)
                {
                    foreach (var station in departureStations)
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

            // A destination to head for, then calls along the way to it, in the
            // order they are passed. Taking them in a random order meant a
            // working doubling back for one it had gone past, which it can only
            // do by propelling its coaches.
            var wanted = random.Next(MinCalls, MaxCalls + 1);
            var terminus = Shuffled(others.Where(CanStartHere), random).FirstOrDefault();
            if (terminus == null)
                return null;

            var axis = terminus.position - origin.position;
            axis.y = 0f;
            var reach = axis.magnitude;
            if (reach > 1f)
            {
                axis /= reach;
                var onTheWay = Shuffled(others.Where(station => station != terminus), random)
                    .Select(station => new
                    {
                        station,
                        along = Vector3.Dot(station.position - origin.position, axis),
                    })
                    .Where(entry => entry.along > MinLegMeters
                        && entry.along < reach - MinLegMeters)
                    .OrderBy(entry => entry.along)
                    .ToList();

                foreach (var entry in onTheWay)
                {
                    if (itinerary.stops.Count >= wanted - 1)
                        break;
                    var road = PickRoad(entry.station, preferSiding: false, random);
                    if (string.IsNullOrEmpty(road))
                        continue;
                    itinerary.stops.Add(road);
                    itinerary.yardIds.Add(entry.station.yardId);
                }
            }

            var terminusRoad = PickRoad(terminus, preferSiding: true, random);
            if (string.IsNullOrEmpty(terminusRoad))
                return null;
            itinerary.stops.Add(terminusRoad);
            itinerary.yardIds.Add(terminus.yardId);

            if (itinerary.stops.Count < MinCalls)
            {
                Main.DebugLog(() => $"AI timetable: only {itinerary.stops.Count} clear call(s)"
                    + $" from {originStopId}; wanted {MinCalls}");
                return null;
            }
            // Not reordered: the calls were taken in the order they are passed
            // and the terminus was added last, which is the order wanted.
            return itinerary;
        }

        /// The same items in a random order, so a choice is never biased by the
        /// order the railway happened to be walked in. Drawing repeatedly by
        /// index from an ordered list is not the same thing: it favours whatever
        /// survives the filters, which on this map is a small handful of places.
        private static List<PassengerStation> Shuffled(
            IEnumerable<PassengerStation> items, System.Random random)
        {
            var list = items.ToList();
            for (var i = list.Count - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                var swap = list[i];
                list[i] = list[j];
                list[j] = swap;
            }
            return list;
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
        internal const double MaxStationRoadMeters = 900.0;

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
