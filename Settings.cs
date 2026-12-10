using System.Linq;
using UnityModManagerNet;
using UnityEngine;
using System.Collections.Generic;
using System;

namespace DvMod.RemoteDispatch
{
    public class Settings : UnityModManager.ModSettings
    {
        public int serverPort = 7245;
        public string serverPassword = "";
        public Permissions permissions = new Permissions();
        /// In-game speed sign and signal overlay, top right.
        public bool showSignalHud = true;
        public KeyCode signalHudHotkey = KeyCode.F8;

        public bool showUndiscoveredLocomotives = false;
        public bool enableLogging = false;

        /// Ambient passenger workings: steam trains that run between stations to
        /// give the map some life. They never take a job, and they cost roughly
        /// what one more actively-driven train costs, so the count is capped.
        public bool aiTrainsEnabled = false;
        public int aiTrainsMax = 3;

        /// Whistle where a driver would: before starting away, on the run in to
        /// a call, and at intervals out on the road.
        public bool aiTrainsWhistle = true;

        /// Which steam locos may work these trains, as livery IDs separated by
        /// commas. Empty means every steam loco the game has.
        ///
        /// Defaulted to the two big passenger engines. Left open, a rake of ten
        /// coaches gets handed to whatever steam loco happens to be registered,
        /// including the little shunting engines, which is neither the right
        /// look nor enough locomotive to move it.
        public string aiTrainsLocoIds = "LocoS282A, FEF-3";

        /// Tenders for steam locos added by other mods, as
        /// "locoLiveryId=tenderLiveryId" one per line.
        ///
        /// Nothing on a livery records which tender belongs to it - the game
        /// pairs them in authored lists - so a custom loco that needs one has to
        /// be told. The game's own heavy steamer is handled without an entry.
        /// Turn logging on to see the livery IDs the game has registered.
        public string aiTrainsTenderPairs = "";

        /// A picture drawn under the railway on the map, and the world metres
        /// its corners sit at. See MapOverlay for why this is a picture you
        /// supply rather than one the mod can draw for you.
        public bool showMapImage = true;
        public string mapImagePath = "";
        public float mapImageOpacity = 0.75f;
        public float mapImageMinX;
        public float mapImageMinZ;
        public float mapImageMaxX = 16384f;
        public float mapImageMaxZ = 16384f;

        const char EnDash = '\u2013';
        private string uncommittedPort = "initial";
        private string uncommittedMinX = "initial";
        private string uncommittedMaxX = "initial";
        private string uncommittedMinZ = "initial";
        private string uncommittedMaxZ = "initial";
        private string message = "";
        private string aiTrainsMessage = "";
        private bool capturingSignalHudHotkey;

        public bool IsCapturingSignalHudHotkey => capturingSignalHudHotkey;

        /// A number the user can type freely into - emptying it, or leaving a
        /// lone minus sign part way through - without the value jumping about
        /// underneath them. Only a reading that parses is taken.
        private static float NumberField(string label, float value, ref string uncommitted)
        {
            if (uncommitted == "initial")
                uncommitted = value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            GUILayout.BeginHorizontal(GUILayout.ExpandWidth(false));
            GUILayout.Label(label, GUILayout.Width(130f));
            uncommitted = GUILayout.TextField(uncommitted, maxLength: 12, GUILayout.Width(100f));
            GUILayout.EndHorizontal();

            return float.TryParse(uncommitted, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed : value;
        }

        public void Draw()
        {
            GUILayout.BeginVertical(GUILayout.ExpandWidth(false));

            if (uncommittedPort == "initial")
                uncommittedPort = serverPort.ToString();

            GUILayout.Label($"Network port (1024{EnDash}65535)");
            uncommittedPort = GUILayout.TextField(uncommittedPort, maxLength: 5);
            uncommittedPort = new string(uncommittedPort.Where(c => char.IsDigit(c)).ToArray());
            bool isValidPort = int.TryParse(uncommittedPort, out var parsed) && parsed >= 1024 && parsed <= 65535;

            GUILayout.BeginHorizontal();
            GUILayout.Label(message);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Password (blank for none)");
            serverPassword = GUILayout.TextField(serverPassword);
            GUILayout.EndHorizontal();

            permissions.Draw();

            var newShowUndiscoveredLocomotives = GUILayout.Toggle(
                showUndiscoveredLocomotives,
                "Show undiscovered locomotives");
            if (newShowUndiscoveredLocomotives != showUndiscoveredLocomotives)
            {
                showUndiscoveredLocomotives = newShowUndiscoveredLocomotives;
                CarUpdater.ForceCarRefresh();
            }

            GUILayout.Space(6f);
            GUILayout.Label("Signal HUD:");
            showSignalHud = GUILayout.Toggle(showSignalHud,
                "Show in-game speed sign and signal HUD");

            GUILayout.BeginHorizontal(GUILayout.ExpandWidth(false));
            GUILayout.Label("Toggle HUD hotkey", GUILayout.Width(130f));
            var hotkeyLabel = capturingSignalHudHotkey
                ? "Press a key..."
                : signalHudHotkey == KeyCode.None ? "Not bound" : signalHudHotkey.ToString();
            if (GUILayout.Button(hotkeyLabel, GUILayout.Width(150f)))
                capturingSignalHudHotkey = true;
            GUILayout.EndHorizontal();
            GUILayout.Label("Click the button and press a key. Backspace/Delete clears the binding.");

            if (capturingSignalHudHotkey && Event.current.type == EventType.KeyDown)
            {
                var pressed = Event.current.keyCode;
                if (pressed == KeyCode.Escape)
                {
                    capturingSignalHudHotkey = false;
                }
                else if (pressed == KeyCode.Backspace || pressed == KeyCode.Delete)
                {
                    signalHudHotkey = KeyCode.None;
                    capturingSignalHudHotkey = false;
                }
                else if (pressed != KeyCode.None)
                {
                    signalHudHotkey = pressed;
                    capturingSignalHudHotkey = false;
                }
                Event.current.Use();
            }

            GUILayout.Space(6f);
            GUILayout.Label("Map picture:");
            GUILayout.Label("An image drawn under the railway - a community map or a render."
                + " Derail Valley is not a real place, so there is no aerial photography of it"
                + " to fetch, and the terrain the game does have cannot be read from here.");
            showMapImage = GUILayout.Toggle(showMapImage, "Show the picture behind the map");

            GUILayout.BeginHorizontal(GUILayout.ExpandWidth(false));
            GUILayout.Label("Image file", GUILayout.Width(130f));
            mapImagePath = GUILayout.TextField(mapImagePath ?? "", GUILayout.Width(360f));
            GUILayout.EndHorizontal();
            GUILayout.Label("Full path to a .png, .jpg or .webp file.");

            GUILayout.BeginHorizontal(GUILayout.ExpandWidth(false));
            GUILayout.Label("Opacity", GUILayout.Width(130f));
            mapImageOpacity = GUILayout.HorizontalSlider(
                mapImageOpacity, 0f, 1f, GUILayout.Width(200f));
            GUILayout.Label(Mathf.RoundToInt(mapImageOpacity * 100f) + "%", GUILayout.Width(50f));
            GUILayout.EndHorizontal();

            // The corners are in the same absolute world metres the track
            // geometry is drawn in, so a picture lined up once stays lined up
            // however far the player travels.
            GUILayout.Label("Corners, in world metres:");
            mapImageMinX = NumberField("West (min X)", mapImageMinX, ref uncommittedMinX);
            mapImageMaxX = NumberField("East (max X)", mapImageMaxX, ref uncommittedMaxX);
            mapImageMinZ = NumberField("South (min Z)", mapImageMinZ, ref uncommittedMinZ);
            mapImageMaxZ = NumberField("North (max Z)", mapImageMaxZ, ref uncommittedMaxZ);
            GUILayout.Label("The map page reports where the rails actually are, so the corners"
                + " can be lined up against something rather than guessed at.");

            GUILayout.Space(6f);
            GUILayout.Label("Ambient passenger trains:");
            GUILayout.Label("Steam-hauled passenger workings that run between stations and are"
                + " removed when they finish. They never take a job or a job track. Each one"
                + " costs about what another driven train costs, in a session as well as here.");
            AiTrains.SetEnabled(GUILayout.Toggle(aiTrainsEnabled, "Run ambient passenger trains"));
            aiTrainsWhistle = GUILayout.Toggle(aiTrainsWhistle,
                "Sound the whistle leaving a station and along the road");

            GUILayout.BeginHorizontal(GUILayout.ExpandWidth(false));
            GUILayout.Label("How many at once", GUILayout.Width(130f));
            aiTrainsMax = Mathf.RoundToInt(GUILayout.HorizontalSlider(
                aiTrainsMax, 1f, 8f, GUILayout.Width(200f)));
            GUILayout.Label(aiTrainsMax.ToString(), GUILayout.Width(50f));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal(GUILayout.ExpandWidth(false));
            if (GUILayout.Button("Spawn one now", GUILayout.Width(150f)))
            {
                if (!AiTrains.Enabled)
                    aiTrainsMessage = "Enable ambient trains in a loaded world you are hosting.";
                else if (AiTrains.Count >= AiTrains.Capacity)
                    aiTrainsMessage = "The ambient train limit has been reached.";
                else
                {
                    var spawned = AiTrains.Spawn(new System.Random());
                    aiTrainsMessage = spawned == null
                        ? "No ambient train could spawn. Enable logging for details."
                        : $"Spawned {spawned.id} ({spawned.cars.Count} cars).";
                }
            }
            if (GUILayout.Button("Remove all", GUILayout.Width(150f)))
            {
                var removed = AiTrains.Count;
                AiTrains.DespawnAll();
                aiTrainsMessage = $"Removed {removed} working(s).";
            }
            GUILayout.EndHorizontal();
            GUILayout.Label(aiTrainsMessage.Length > 0
                ? aiTrainsMessage
                : $"{AiTrains.Count} on the map.");

            GUILayout.Label("Steam locos allowed to work them (livery IDs, comma separated):");
            var locoIds = GUILayout.TextField(aiTrainsLocoIds ?? "", GUILayout.Width(360f));
            GUILayout.Label("Blank allows every steam loco, shunting engines included. Enable"
                + " logging to see the IDs the game has registered.");

            GUILayout.Label("Tenders for steam locos from other mods, one \"loco=tender\" per line:");
            var tenderPairs = GUILayout.TextArea(
                aiTrainsTenderPairs ?? "", GUILayout.Width(360f), GUILayout.Height(48f));
            if (locoIds != aiTrainsLocoIds || tenderPairs != aiTrainsTenderPairs)
            {
                aiTrainsLocoIds = locoIds;
                aiTrainsTenderPairs = tenderPairs;
                AiTrains.ResetRoster();
            }
            GUILayout.Label("Only needed for a loco that hauls a separate tender. Enable logging"
                + " and reload the world to list the livery IDs the game has registered.");

            GUILayout.Space(6f);
            enableLogging = GUILayout.Toggle(enableLogging, "Enable logging");

            GUILayout.EndVertical();
        }

        override public void Save(UnityModManager.ModEntry entry)
        {
            lock (permissions.SyncRoot)
                Save<Settings>(this, entry);
        }

        /// Whether a steam loco of this livery may work an ambient train. An
        /// empty list allows every one the game has.
        public bool AllowsAiLoco(string locoLiveryId)
        {
            if (string.IsNullOrWhiteSpace(aiTrainsLocoIds))
                return true;
            foreach (var part in aiTrainsLocoIds.Split(',', '\n'))
            {
                if (part.Trim() == locoLiveryId)
                    return true;
            }
            return false;
        }

        /// The tender named against a loco's livery ID, or empty when none was.
        /// Parsed on each ask rather than kept: the roster is built once per
        /// world load, so this runs a handful of times in a session.
        public string TenderLiveryIdFor(string locoLiveryId)
        {
            if (string.IsNullOrEmpty(aiTrainsTenderPairs) || string.IsNullOrEmpty(locoLiveryId))
                return "";
            foreach (var line in aiTrainsTenderPairs.Split('\n'))
            {
                var parts = line.Split('=');
                if (parts.Length != 2)
                    continue;
                if (parts[0].Trim() == locoLiveryId)
                    return parts[1].Trim();
            }
            return "";
        }
    }

    public class Permissions
    {
        public class PlayerPermissions
        {
            public string name;
            public bool canToggleJunctions;
            public bool canControlLocomotives;

            public PlayerPermissions()
            {
                name = "";
            }

            public PlayerPermissions(string name)
            {
                this.name = name;
            }
        }

        public readonly List<PlayerPermissions> permissions = new List<PlayerPermissions>();
        internal readonly object SyncRoot = new object();

        public bool HasJunctionPermission(string username)
        {
            lock (SyncRoot)
                return permissions.Find(p => p.name == username)?.canToggleJunctions ?? false;
        }

        public bool HasLocoControlPermission(string username)
        {
            lock (SyncRoot)
                return permissions.Find(p => p.name == username)?.canControlLocomotives ?? false;
        }

        internal void AddUser(string username)
        {
            lock (SyncRoot)
            {
                if (!permissions.Any(p => p.name == username))
                {
                    permissions.Add(new PlayerPermissions(username));
                    permissions.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.name, b.name));
                }
            }
        }

        public void Draw()
        {
            var connectedUsers = Sessions.GetUsersWithActiveSessions();
            bool junctionPermissionsChanged;
            lock (SyncRoot)
            {
                GUILayout.Label("Dispatcher permissions:");
                GUILayout.BeginHorizontal("box", GUILayout.ExpandWidth(false));
                DrawNamesColumn();
                DrawColumn("Connected", p => GUILayout.Toggle(connectedUsers.Contains(p.name), ""));
                junctionPermissionsChanged = DrawJunctionsColumn();
                DrawLocoControlColumn();
                GUILayout.EndHorizontal();
            }
            if (junctionPermissionsChanged)
                Sessions.AddTag(AiTrains.ControlTag);
        }

        private void DrawColumn(string label, Action<PlayerPermissions> action)
        {
            GUILayout.BeginVertical();
            GUILayout.Label(label);
            foreach (var p in permissions)
                action(p);
            GUILayout.EndVertical();
        }

        private void DrawNamesColumn()
        {
            DrawColumn("Name", p => GUILayout.Label(p.name));
        }

        private bool DrawJunctionsColumn()
        {
            var changed = false;
            DrawColumn("Junctions", p =>
            {
                var allowed = GUILayout.Toggle(p.canToggleJunctions, "");
                changed |= allowed != p.canToggleJunctions;
                p.canToggleJunctions = allowed;
            });
            return changed;
        }

        private void DrawLocoControlColumn()
        {
            DrawColumn("Locomotive Control", p => p.canControlLocomotives = GUILayout.Toggle(p.canControlLocomotives, ""));
        }
    }
}
