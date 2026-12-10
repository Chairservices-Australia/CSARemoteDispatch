using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DvMod.RemoteDispatch
{
    public static class Sessions
    {
        private static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(5);
        private static readonly object allSessionsLock = new object();
        private static readonly Dictionary<(string username, string id), Session> allSessions =
            new Dictionary<(string, string), Session>();
        private static readonly HashSet<string> AllTags = new HashSet<string>()
            { "cars", "jobs", "junctions", "player", "routes", AiTrains.ControlTag };

        public static event Action<string>? OnSessionStarted;
        public static event Action<string>? OnSessionEnded;

        private class Session
        {
            public readonly string username;
            public readonly AsyncSet<string> pendingTags = new AsyncSet<string>();
            public readonly Stopwatch timeSinceLastFetch = new Stopwatch();

            public Session(string username)
            {
                this.username = username;
                foreach (var tag in AllTags)
                    pendingTags.Add(tag);
            }
        }

        public static HashSet<string> GetUsersWithActiveSessions()
        {
            lock (allSessionsLock)
                return new HashSet<string>(allSessions.Values.Select(s => s.username));
        }

        public static void AddTag(string tag)
        {
            lock (allSessionsLock)
            {
                List<(string username, string id)>? timedOutSessions = null;
                foreach (var kvp in allSessions)
                {
                    var sessionId = kvp.Key;
                    var session = kvp.Value;
                    if (session.timeSinceLastFetch.Elapsed > SessionTimeout)
                        (timedOutSessions ??= new List<(string, string)>()).Add(sessionId);
                    else
                        session.pendingTags.Add(tag);
                }
                if (timedOutSessions == null)
                    return;
                foreach (var sessionId in timedOutSessions)
                {
                    Main.DebugLog(() => $"Session {sessionId} timed out");
                    allSessions.Remove(sessionId);
                    OnSessionEnded?.Invoke(sessionId.id);
                }
            }
        }

        private static async Task<IEnumerable<string>> GetTags(string username, string sessionId)
        {
            Session session;
            lock (allSessionsLock)
            {
                var key = (username, sessionId);
                if (!allSessions.TryGetValue(key, out var existing))
                {
                    Main.DebugLog(() => $"Starting new session {sessionId} for user {username}");
                    session = new Session(username);
                    allSessions.Add(key, session);
                    OnSessionStarted?.Invoke(username);
                }
                else
                {
                    session = existing;
                }
                session.timeSinceLastFetch.Restart();
            }

            var tags = new HashSet<string>(session.pendingTags.TakeAll());
            if (tags.Count > 0)
                return tags;

            // No data available
            var (success, awaitedTag) = await session.pendingTags.TryTakeAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            return success ? new string[1] { awaitedTag } : new string[0];
        }

        private static JObject? GetUpdateForCarGuid(string carGuid)
        {
            return CarData.GetCarGuidDataJson(carGuid);
        }

        private static JObject GetUpdateForTrainset(string trainsetId)
        {
            return JObject.FromObject(CarData.GetTrainsetData(int.Parse(trainsetId)));
        }

        private static JToken? GetUpdateForSplitTag(string tag)
        {
            var index = tag.IndexOf('-');
            var tagType = tag.Substring(0, index);
            var tagId = tag.Substring(index + 1);
            return tagType switch
            {
                "carguid" => GetUpdateForCarGuid(tagId),
                "trainset" => GetUpdateForTrainset(tagId),
                _ => throw new NotImplementedException($"Unexpected update tag {tag}"),
            };
        }

        private static JToken? GetUpdateForTag(string tag, string username)
        {
            return tag switch
            {
                "cars" => JObject.FromObject(CarData.GetAllCarData().ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToJson())),
                "jobs" => JObject.FromObject(JobData.GetAllJobData()),
                "junctions" => new JArray(Junctions.GetAllJunctionStates()),
                "player" => PlayerData.GetPlayerData(),
                "routes" => Routing.AllRoutesToken(),
                AiTrains.ControlTag => AiTrains.ControlState(username),
                _ when tag.Contains('-') => GetUpdateForSplitTag(tag),
                _ => throw new NotImplementedException($"Unexpected update tag {tag}"),
            };
        }

        public static async Task<string> GetUpdates(string username, string sessionId)
        {
            var tags = await GetTags(username, sessionId).ConfigureAwait(false);
            // Unity objects are not thread-safe. Build one coherent snapshot on
            // the game thread instead of mixing values read at different frames
            // from the HTTP worker thread. Nested data helpers are safe because
            // RunOnMainThread executes inline when already on that thread.
            var snapshot = await Updater.RunOnMainThread(() =>
                tags.ToDictionary(tag => tag, tag => GetUpdateForTag(tag, username)))
                .ConfigureAwait(false);
            // JSON encoding can be sizeable on the initial cars/jobs update and
            // does not touch Unity. Keep that work on the HTTP worker thread.
            return JsonConvert.SerializeObject(snapshot);
        }
    }
}
