using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO.Compression;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System;
using UnityEngine;

namespace DvMod.RemoteDispatch
{
    public class HttpServer : MonoBehaviour
    {
        private static GameObject? rootObject;
        private readonly HttpListener listener = new HttpListener();

        public async void Start()
        {
            if (!listener.IsListening)
            {
                listener.Prefixes.Add($"http://*:{Main.settings.serverPort}/");
                listener.AuthenticationSchemes = AuthenticationSchemes.Anonymous | AuthenticationSchemes.Basic;
                listener.Realm = "DV Remote Dispatch";
                Main.DebugLog(() => $"Starting HTTP server on port {Main.settings.serverPort}");
                try
                {
                    listener.Start();
                }
                catch (Exception e)
                {
                    Main.mod?.Logger.Error(
                        $"Could not start HTTP server on port {Main.settings.serverPort}: {e.Message}");
                    return;
                }
            }

            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(true);
                    if (CheckAuthentication(context))
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await HandleRequest(context).ConfigureAwait(false);
                            }
                            catch (Exception e)
                            {
                                Main.DebugLog(() => $"Exception while handling HTTP request ({context.Request.Url}): {e}");
                                try
                                {
                                    if (e is OperationCanceledException)
                                        RenderError(context, 503, "The dispatch world is shutting down.");
                                    else
                                        RenderError(context, 500, "The dispatch request failed.");
                                }
                                catch (ObjectDisposedException)
                                {
                                }
                                catch (InvalidOperationException)
                                {
                                    context.Response.Abort();
                                }
                                catch (HttpListenerException)
                                {
                                    context.Response.Abort();
                                }
                            }
                        });
                    }
                    else
                    {
                        context.Response.Headers.Add("WWW-Authenticate", "Basic");
                        RenderEmpty(context, 401);
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (HttpListenerException) when (!listener.IsListening)
                {
                    // Stop() interrupts a pending GetContextAsync call.
                }
                catch (Exception e)
                {
                    Main.mod?.Logger.Error($"HTTP listener stopped unexpectedly: {e}");
                    break;
                }
            }
        }

        public void OnDestroy()
        {
            listener.Close();
        }

        private static bool CheckAuthentication(HttpListenerContext context)
        {
            string serverPassword = Main.settings.serverPassword;
            return context.User?.Identity is HttpListenerBasicIdentity identity && (string.IsNullOrEmpty(serverPassword) || identity.Password == serverPassword);
        }

        private static async Task HandleRequest(HttpListenerContext context)
        {
            var request = context.Request;
            if (request.Url.Segments.Length < 2)
            {
                context.Response.ContentType = ContentTypes.Html;
                RenderResource(context, "index.html");
                return;
            }

            switch (request.Url.Segments[1].TrimEnd('/'))
            {
            case "car":
                await HandleCarRequest(context).ConfigureAwait(false);
                break;
            case "job":
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    JobData.GetAllJobDataJson).ConfigureAwait(false));
                break;
            case "junction":
                await HandleJunctionRequest(context).ConfigureAwait(false);
                break;
            case "junctionState":
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    Junctions.GetJunctionStateJSON).ConfigureAwait(false));
                break;
            case "player":
                var playerJson = await Updater.RunOnMainThread(
                    PlayerData.GetPlayerDataJson).ConfigureAwait(false);
                if (playerJson != null)
                    Render200(context, ContentTypes.Json, playerJson);
                else
                    RenderError(context, 500, "Player position is not available yet.");
                break;
            case "res":
                RenderResource(context);
                break;
            case "signs":
            {
                var radiusText = request.QueryString.Get("radius");
                var radius = float.TryParse(radiusText, out var parsed) ? parsed : SignDiscovery.DefaultRadius;
                var json = await Updater.RunOnMainThread(
                    () => SignDiscovery.GetNearbySignsJson(radius)).ConfigureAwait(false);
                Render200(context, ContentTypes.Json, json);
                break;
            }
            case "currentTrain":
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(() =>
                    CurrentTrain.GetCurrentTrainJson().ToString(Formatting.None)).ConfigureAwait(false));
                break;
            case "route":
                await HandleRouteRequest(context).ConfigureAwait(false);
                break;
            case "mapOverlay":
                await HandleMapOverlayRequest(context).ConfigureAwait(false);
                break;
            case "aiTrain":
                await HandleAiTrainRequest(context).ConfigureAwait(false);
                break;
            case "station":
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    Stations.GetStationJSON).ConfigureAwait(false));
                break;
            case "track":
            {
                // Started on the game thread, awaited on this one: the geometry
                // is built across frames, so blocking the game thread until it
                // finished would deadlock as well as freeze.
                var geometry = await Updater.RunOnMainThread(
                    RailTracks.GetTrackPointJSON).ConfigureAwait(false);
                Render200(context, ContentTypes.Json, await geometry.ConfigureAwait(false));
                break;
            }
            case "trainset":
                HandleTrainsetRequest(context);
                break;
            case "updates":
                await HandleUpdatesRequest(context).ConfigureAwait(false);
                break;
            default:
                RenderEmpty(context, 404);
                break;
            }
        }

        private static async Task HandleCarRequest(HttpListenerContext context)
        {
            var segments = context.Request.Url.Segments;
            if (segments.Length == 2 && context.Request.HttpMethod == "GET")
            {
                var allCarDataJson = CarData.GetAllCarDataJson();
                Render200(context, allCarDataJson);
                return;
            }

            if (segments.Length == 3 && context.Request.HttpMethod == "GET")
            {
                var carGuid = segments[2].TrimEnd('/');
                var carDataJson = CarData.GetCarGuidDataJson(carGuid);
                if (carDataJson == null)
                    RenderError(context, 404, "No car with GUID \"" + carGuid + "\".");
                else
                    Render200(context, carDataJson);
                return;
            }

            if (segments.Length == 4 && segments[3] == "control" && context.Request.HttpMethod == "POST")
            {
                var carGuid = segments[2].TrimEnd('/');
                if (!Main.settings.permissions.HasLocoControlPermission(context.User.Identity.Name))
                {
                    RenderEmpty(context, 403);
                    return;
                }
                var query = context.Request.QueryString;
                var status = await Updater.RunOnMainThread(() =>
                {
                    var controller = LocoControl.GetLocoController(carGuid);
                    if (controller == null)
                        return 404;
                    return LocoControl.RunCommand(controller, query) ? 204 : 400;
                }).ConfigureAwait(false);
                RenderEmpty(context, status);
                return;
            }
            RenderEmpty(context, 404);
        }

        private static async Task HandleUpdatesRequest(HttpListenerContext context)
        {
            if (context.Request.Url.Segments.Length < 3)
            {
                RenderEmpty(context, 404);
                return;
            }

            var username = context.User?.Identity?.Name ?? "";
            var sessionId = context.Request.Url.Segments[2];
            Render200(context, ContentTypes.Json, await Sessions.GetUpdates(username, sessionId).ConfigureAwait(false));
        }

        private static bool IsValidJunctionId(int junctionId)
        {
            return junctionId >= 0 && junctionId < RailTrackRegistry.Instance.OrderedJunctions.Length;
        }

        /// Ambient workings: what is running, and putting one somewhere on
        /// purpose.
        ///
        /// The scheduler decides where these start, which is no help when you
        /// want to stand at a particular platform and watch one work. A spawn
        /// can be asked for at a named road instead:
        ///
        ///     GET  /aiTrain                      what is running now
        ///     POST /aiTrain/enabled?value=true   start or stop the scheduler
        ///     POST /aiTrain/spawn?origin=HB-F4SP put one there
        ///     POST /aiTrain/{id}/remove          take one away
        private static async Task HandleAiTrainRequest(HttpListenerContext context)
        {
            var segments = context.Request.Url.Segments;
            var post = context.Request.HttpMethod == "POST";

            if (segments.Length == 2 && context.Request.HttpMethod == "GET")
            {
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    () => AiTrains.StatusJson().ToString(Formatting.None)).ConfigureAwait(false));
                return;
            }

            if (post && !Main.settings.permissions.HasJunctionPermission(context.User.Identity.Name))
            {
                RenderError(context, 403, "Junction permission is required to manage ambient trains.");
                return;
            }

            if (segments.Length == 3 && post && segments[2].TrimEnd('/') == "enabled")
            {
                if (!bool.TryParse(context.Request.QueryString.Get("value"), out var enabled))
                {
                    RenderError(context, 400, "Choose whether to turn AI trains on or off.");
                    return;
                }
                var username = context.User.Identity.Name;
                var status = await Updater.RunOnMainThread(() =>
                {
                    if (!Main.settings.permissions.HasJunctionPermission(username))
                        return 403;
                    if (!AiTrains.CanRunInWorld)
                        return 409;
                    if (AiTrains.SetEnabled(enabled) && Main.mod != null)
                        Main.settings.Save(Main.mod);
                    return 200;
                }).ConfigureAwait(false);
                if (status == 403)
                    RenderError(context, 403, "Junction permission is required to manage ambient trains.");
                else if (status == 409)
                    RenderError(context, 409, "AI trains can be controlled from the host’s map.");
                else
                    Render200(context, new JValue(enabled));
                return;
            }

            if (segments.Length == 3 && post && segments[2].TrimEnd('/') == "spawn")
            {
                var origin = context.Request.QueryString.Get("origin");
                var result = await Updater.RunOnMainThread(() =>
                {
                    if (!AiTrains.Enabled)
                        return "Ambient trains are turned off.";
                    if (AiTrains.Count >= AiTrains.Capacity)
                        return "The ambient train limit has been reached.";
                    var train = AiTrains.Spawn(new System.Random(), origin);
                    return train == null
                        ? "Nothing spawned. The road may be occupied, too short, or not a"
                            + " passenger road. Turn on logging for the reason."
                        : $"Spawned {train.id}: {train.cars.Count} cars, calling at "
                            + string.Join(", ", train.stops.ToArray());
                }).ConfigureAwait(false);
                Render200(context, ContentTypes.Json,
                    new JObject(new JProperty("result", result)).ToString(Formatting.None));
                return;
            }

            if (segments.Length == 4 && post && segments[3].TrimEnd('/') == "remove")
            {
                var id = segments[2].TrimEnd('/');
                var removed = await Updater.RunOnMainThread(() =>
                {
                    var train = AiTrains.All.FirstOrDefault(item => item.id == id);
                    if (train == null)
                        return false;
                    AiTrains.Despawn(train);
                    return true;
                }).ConfigureAwait(false);
                if (removed)
                    Render200(context, ContentTypes.Json,
                        new JObject(new JProperty("result", "Removed " + id)).ToString(Formatting.None));
                else
                    RenderError(context, 404, "No ambient working \"" + id + "\".");
                return;
            }

            RenderEmpty(context, 404);
        }

        /// GET /route lists routes; POST /route/{train}/{stops} sets a route.
        /// POST /route/{routeId}/clear releases a dispatcher's route.
        private static async Task HandleRouteRequest(HttpListenerContext context)
        {
            var url = context.Request.Url;
            var segments = url.Segments;

            if (segments.Length == 2 && context.Request.HttpMethod == "GET")
            {
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    Routing.AllRoutesJson).ConfigureAwait(false));
                return;
            }

            // Setting a route throws switches, so it needs the same permission
            // as toggling junctions by hand.
            if (!Main.settings.permissions.HasJunctionPermission(context.User.Identity.Name))
            {
                RenderError(context, 403, "No junction permission. Enable it for your user "
                    + "in the CSA Remote Dispatch settings in Unity Mod Manager.");
                return;
            }

            if (segments.Length == 4 && context.Request.HttpMethod == "POST")
            {
                var first = segments[2].TrimEnd('/');
                var second = Uri.UnescapeDataString(segments[3].TrimEnd('/'));

                if (second == "clear")
                {
                    var routesJson = await Updater.RunOnMainThread(() =>
                    {
                        return Routing.ClearDispatchedRoute(first) ? Routing.AllRoutesJson() : null;
                    }).ConfigureAwait(false);
                    if (routesJson == null)
                        RenderError(context, 409, "Ambient trains manage their own roads.");
                    else
                        Render200(context, ContentTypes.Json, routesJson);
                    return;
                }

                string? failure = null;
                var json = await Updater.RunOnMainThread(() =>
                {
                    Trainset? trainset = null;
                    if (int.TryParse(first, out var trainsetId))
                        trainset = Trainset.allSets.Find(set => set.id == trainsetId);
                    else
                        trainset = TrainCarRegistry.Instance
                            .GetTrainCarByCarGuid(first)?.trainset;
                    if (trainset == null)
                    {
                        failure = "The selected train is no longer available.";
                        return null;
                    }
                    // One segment carries the whole itinerary, bar-separated,
                    // so a road calling at several places needs no second shape
                    // of request. Each stop is a track ID or a junction.
                    var stops = RouteDestination.SplitStops(second);
                    if (stops.Count == 0)
                    {
                        failure = "No destination was given.";
                        return null;
                    }
                    var missing = RouteDestination.FirstMissing(stops);
                    if (missing != null)
                    {
                        failure = "No track or junction called \"" + missing + "\".";
                        return null;
                    }
                    var route = Routing.SetRoute(trainset, stops);
                    // Whoever signed in to the page, or failing that the name
                    // the Multiplayer mod knows this player by - so a road shows
                    // who set it rather than only that it was set here.
                    var who = context.User.Identity.Name ?? "";
                    route.requestedBy = who.Length > 0 ? who : RouteNetwork.LocalPlayerName();
                    return Routing.ToJson(route);
                }).ConfigureAwait(false);

                if (json == null)
                {
                    RenderError(context, 404, failure ?? "Could not set a route.");
                    return;
                }
                Render200(context, ContentTypes.Json, json.ToString(Formatting.None));
                return;
            }

            RenderError(context, 404, "Unknown route request.");
        }

        /// GET /mapOverlay        where the picture sits and how to draw it
        /// GET /mapOverlay/image  the picture itself
        private static async Task HandleMapOverlayRequest(HttpListenerContext context)
        {
            var segments = context.Request.Url.Segments;
            if (segments.Length == 2)
            {
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    MapOverlay.InfoJson).ConfigureAwait(false));
                return;
            }

            if (segments.Length == 3 && segments[2].TrimEnd('/') == "image")
            {
                var read = await Updater.RunOnMainThread(() =>
                {
                    var ok = MapOverlay.TryRead(out var bytes, out var type);
                    return (ok, bytes, type);
                }).ConfigureAwait(false);
                if (!read.ok)
                {
                    RenderEmpty(context, 404);
                    return;
                }
                context.Response.ContentType = read.type;
                context.Response.ContentLength64 = read.bytes.Length;
                context.Response.OutputStream.Write(read.bytes, 0, read.bytes.Length);
                context.Response.Close();
                return;
            }

            RenderEmpty(context, 404);
        }

        private static async Task HandleJunctionRequest(HttpListenerContext context)
        {
            var url = context.Request.Url;
            switch (url.Segments.Length)
            {
            case 2:
                Render200(context, ContentTypes.Json, await Updater.RunOnMainThread(
                    Junctions.GetJunctionPointJSON).ConfigureAwait(false));
                break;
            case 4:
                var junctionIdString = url.Segments[2].TrimEnd('/');
                if (context.Request.HttpMethod == "POST" && url.Segments[3] == "toggle"
                    && int.TryParse(junctionIdString, out var junctionId))
                {
                    if (!Main.settings.permissions.HasJunctionPermission(context.User.Identity.Name))
                    {
                        RenderError(context, 403, "No junction permission. Enable it for your user "
                            + "in the CSA Remote Dispatch settings in Unity Mod Manager.");
                        return;
                    }
                    var result = await Updater.RunOnMainThread(() =>
                    {
                        if (!IsValidJunctionId(junctionId))
                            return (status: 404, branch: (byte)0);
                        var junction = RailTrackRegistry.Instance.OrderedJunctions[junctionId];
                        if (!Occupancy.IsJunctionClear(junction))
                        {
                            Main.DebugLog(() => $"Refusing to toggle occupied J-{junctionId}.");
                            return (status: 409, branch: junction.selectedBranch);
                        }
                        Main.DebugLog(() => $"Toggling J-{junctionId}.");
                        junction.Switch(Junction.SwitchMode.REGULAR);
                        return (status: 200, branch: junction.selectedBranch);
                    }).ConfigureAwait(false);
                    if (result.status == 409)
                        RenderError(context, 409, "Junction is occupied and cannot be switched until it is clear.");
                    else if (result.status == 200)
                        Render200(context, new JValue(result.branch));
                    else
                        RenderEmpty(context, result.status);
                    return;
                }
                RenderEmpty(context, 404);
                break;
            default:
                RenderEmpty(context, 404);
                break;
            }
        }

        public static void HandleTrainsetRequest(HttpListenerContext context)
        {
            var request = context.Request;
            if (request.Url.Segments.Length < 3)
            {
                RenderEmpty(context, 404);
                return;
            }
            var trainsetIdText = request.Url.Segments[2].TrimEnd('/');
            if (!int.TryParse(trainsetIdText, out var trainsetId))
            {
                RenderEmpty(context, 404);
                return;
            }
            Render200(context, CarData.GetTrainsetDataJson(trainsetId));
        }

        public static void Create()
        {
            if (rootObject == null)
            {
                rootObject = new GameObject();
                GameObject.DontDestroyOnLoad(rootObject);
                rootObject.AddComponent<HttpServer>();
            }
        }

        public static void Destroy()
        {
            if (rootObject == null)
                return;
            // ensure server shuts down immediately, not at the end of the frame
            DestroyImmediate(rootObject);
            rootObject = null;
        }

        private static void RenderResource(HttpListenerContext context)
        {
            if (context.Request.Url.Segments.Length < 3)
            {
                RenderEmpty(context, 404);
                return;
            }
            var resourceName = context.Request.Url.Segments[2];
            var extension = Path.GetExtension(resourceName);
            context.Response.ContentType = ContentTypes.ForExtension(extension);
            RenderResource(context, resourceName);
        }

        private static void RenderResource(HttpListenerContext context, string resourceName)
        {
            var assembly = typeof(HttpServer).Assembly;
            using var stream = assembly.GetManifestResourceStream(typeof(HttpServer), resourceName);
            if (stream == null)
            {
                RenderEmpty(context, 404);
            }
            else
            {
                stream.CopyTo(context.Response.OutputStream);
                context.Response.Close();
            }
        }

        private static class ContentTypes
        {
            public const string Css = "text/css";
            public const string Html = "text/html; charset=UTF-8";
            public const string Json = "application/json";
            public const string Javascript = "application/javascript";
            public const string Png = "image/png";
            public const string Svg = "image/svg+xml";

            public static string ForExtension(string extension)
            {
                return extension switch
                {
                    ".css" => Css,
                    ".js" => Javascript,
                    ".json" => Json,
                    ".png" => Png,
                    ".svg" => Svg,
                    _ => "",
                };
            }
        }

        private static void Render200(HttpListenerContext context, JToken json)
        {
            Render200(context, ContentTypes.Json, JsonConvert.SerializeObject(json));
        }

        /// A failure carrying a JSON body, so the page has something to show the
        /// user. An empty error response is indistinguishable from a truncated
        /// one once the browser tries to parse it, and reads back as
        /// "unexpected end of data" rather than as whatever actually went wrong.
        private static void RenderError(HttpListenerContext context, int statusCode, string message)
        {
            context.Response.StatusCode = statusCode;
            Render200(context, ContentTypes.Json,
                new JObject(new JProperty("error", message)).ToString(Formatting.None));
        }

        private static void Render200(HttpListenerContext context, string contentType, string s)
        {
            context.Response.ContentType = contentType;
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length > 128 && (context.Request.Headers.GetValues("Accept-Encoding")?.Contains("gzip") ?? false))
            {
                context.Response.Headers.Add("Content-Encoding", "gzip");
                var mem = new MemoryStream(bytes);
                using var gzip = new GZipStream(context.Response.OutputStream, CompressionMode.Compress);
                mem.CopyTo(gzip);
            }
            else
            {
                context.Response.Close(bytes, false);
            }
        }

        private static void RenderEmpty(HttpListenerContext context, int statusCode)
        {
            context.Response.StatusCode = statusCode;
            context.Response.Close();
        }
    }
}
