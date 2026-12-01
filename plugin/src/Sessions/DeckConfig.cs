namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;

    public sealed class KeyDef
    {
        // Optional and yours to choose: a stable name for this key, so that Options+ keeps a placed
        // copy of it bound even if you later change what it types.
        public String Id { get; init; } = "";

        public String Label { get; init; } = "";
        public String Text { get; init; } = "";
        public Boolean Submit { get; init; }

        // "escape" interrupts instead of typing.
        public String Key { get; init; } = "";

        // Optional tile colour: "green", "amber", "red", or empty for neutral.
        public String Color { get; init; } = "";

        // Optional icon: a name from the plugin's actionicons folder, "none" for a bare label, or
        // empty to get one for what the key does (see TileRenderer.IconFor).
        public String Icon { get; init; } = "";

        // "key": "escape" (or "esc") sends the Escape key instead of typing anything.
        public Boolean IsEscape => this.Key.Trim().ToLowerInvariant() is "escape" or "esc";
    }

    // A model the Model key steps through and the Models folder lists.
    public sealed class ModelDef
    {
        // "provider/id", as omp names it: ollama/qwen3.8:27b, anthropic/claude-sonnet-4-5.
        public String Id { get; init; } = "";

        // What the key shows (defaults to ModelLabel.Name: "qwen3.8:27b", "Sonnet 4.5").
        public String Label { get; init; } = "";

        public String Color { get; init; } = "";

        // A Claude alias and its dated snapshot count as one model.
        public Boolean Is(String model) => ModelLabel.Same(this.Id, model);
    }

    // ~/.omp/deck/config.json, re-read within a second of being saved. A file that fails to parse
    // keeps the previous settings rather than resetting the deck mid-edit.
    public static class DeckConfig
    {
        // A session's page flows onto further pages, so this is a sanity limit rather than a layout one.
        public const Int32 MaxKeys = 12;

        private static readonly Object Gate = new();
        private static Timer _poll;
        private static DateTime _stamp = DateTime.MinValue;
        private static Snapshot _current = Snapshot.Default();

        public static event EventHandler Changed;

        public static String Root =>
            Environment.GetEnvironmentVariable("OMP_DECK_ROOT") is { Length: > 0 } custom
                ? custom
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".omp", "deck");

        public static String SessionsDir => Path.Combine(Root, "sessions");

        // Where a plan-review answer is left for the session's extension to pick up.
        public static String InboxDir => Path.Combine(Root, "inbox");

        public static String ConfigPath => Path.Combine(Root, "config.json");

        // The extension omp loads; the deck is "set up" once it is there.
        public static String ExtensionPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".omp", "agent", "extensions", "omp-keypad-deck.ts");

        public static IReadOnlyList<KeyDef> Keys => _current.Keys;

        public static Boolean ShowContext => _current.ShowContext;

        // "ascii": character-frame animation and a little ASCII art. "plain": neither.
        public static Boolean Ascii => _current.Style != "plain";

        public static Boolean HapticAttention => _current.HapticAttention;

        public static Boolean HapticDone => _current.HapticDone;

        public static Boolean HapticError => _current.HapticError;

        // A turn shorter than this finishing is not worth a buzz: you are still looking at it.
        public static Int32 HapticMinTurnSeconds => _current.HapticMinTurnSeconds;

        // Which stops sound the tone: blocked on you, the turn finished, the turn died, the omp
        // process went away mid-turn.
        public static Boolean BeepAttention => _current.BeepAttention;

        public static Boolean BeepDone => _current.BeepDone;

        public static Boolean BeepError => _current.BeepError;

        public static Boolean BeepGone => _current.BeepGone;

        // A turn shorter than this finishing is silent. 0, the default: every turn is heard.
        public static Int32 BeepMinTurnSeconds => _current.BeepMinTurnSeconds;

        // How many tones a stop gets, and how far apart they start.
        public static Int32 BeepTimes => _current.BeepTimes;

        public static Int32 BeepEveryMs => _current.BeepEveryMs;

        // The audio file that is the tone, already found on disk.
        public static String BeepSound => _current.BeepSound;

        // 1 is the file as recorded.
        public static Double BeepVolume => _current.BeepVolume;

        // App switcher: bundle ids that always come first, in this order, so they never move.
        public static IReadOnlyList<String> PinnedApps => _current.PinnedApps;

        public static IReadOnlyList<String> HiddenApps => _current.HiddenApps;

        // "recent" (like Cmd-Tab), "launch" or "name" - for everything that is not pinned.
        public static String AppOrder => _current.AppOrder;

        // A switcher is a picker: once you have picked, it gets out of the way.
        public static Boolean CloseOnSwitch => _current.CloseOnSwitch;

        // Opening a session's page also brings its pane to the front.
        public static Boolean FocusOnOpen => _current.FocusOnOpen;

        // Models from config.json - their order, labels and colours. Empty: every model the
        // sessions report, in omp's own order (see ModelCatalog).
        public static IReadOnlyList<ModelDef> Models => _current.Models;

        public static void Start()
        {
            lock (Gate)
            {
                Load();
                _poll ??= new Timer(_ => Poll(), null, 1000, 1000);
            }
        }

        public static void Shutdown()
        {
            lock (Gate)
            {
                _poll?.Dispose();
                _poll = null;
                Changed = null;
            }
        }

        private static void Poll()
        {
            try
            {
                var stamp = File.Exists(ConfigPath) ? File.GetLastWriteTimeUtc(ConfigPath) : DateTime.MinValue;
                if (stamp == _stamp)
                {
                    return;
                }

                lock (Gate)
                {
                    Load();
                }

                Changed?.Invoke(null, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"config poll failed: {ex.Message}");
            }
        }

        private static void Load()
        {
            var path = ConfigPath;
            if (!File.Exists(path))
            {
                _stamp = DateTime.MinValue;
                _current = Snapshot.Default();
                return;
            }

            _stamp = File.GetLastWriteTimeUtc(path);
            try
            {
                var options = new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                using var doc = JsonDocument.Parse(File.ReadAllText(path), options);
                _current = Snapshot.From(doc.RootElement);
                PluginLog.Info($"config loaded: {_current.Keys.Count} command key(s), {_current.Models.Count} configured model(s)");
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"config.json did not parse, keeping previous settings: {ex.Message}");
            }
        }

        private sealed class Snapshot
        {
            public IReadOnlyList<KeyDef> Keys { get; private set; } = DefaultKeys();
            public Boolean ShowContext { get; private set; } = true;
            public String Style { get; private set; } = "ascii";
            public Boolean HapticAttention { get; private set; } = true;
            public Boolean HapticDone { get; private set; } = true;
            public Boolean HapticError { get; private set; } = true;
            public Int32 HapticMinTurnSeconds { get; private set; } = 20;
            public Boolean BeepAttention { get; private set; } = true;
            public Boolean BeepDone { get; private set; } = true;
            public Boolean BeepError { get; private set; } = true;
            public Boolean BeepGone { get; private set; } = true;
            public Int32 BeepMinTurnSeconds { get; private set; }
            public Int32 BeepTimes { get; private set; } = 2;
            public Int32 BeepEveryMs { get; private set; } = 700;
            public String BeepSound { get; private set; } = "/System/Library/Sounds/Glass.aiff";
            public Double BeepVolume { get; private set; } = 1;
            public IReadOnlyList<String> PinnedApps { get; private set; } = new[] { "com.stablyai.orca" };
            public IReadOnlyList<String> HiddenApps { get; private set; } = Array.Empty<String>();
            public String AppOrder { get; private set; } = "recent";
            public Boolean CloseOnSwitch { get; private set; } = true;
            public Boolean FocusOnOpen { get; private set; } = true;
            public IReadOnlyList<ModelDef> Models { get; private set; } = Array.Empty<ModelDef>();

            public static Snapshot Default() => new();

            private static List<KeyDef> DefaultKeys() => new()
            {
                new KeyDef { Label = "esc", Key = "escape" },
                new KeyDef { Label = "/compact", Text = "/compact", Submit = true },
                new KeyDef { Label = "/todo", Text = "/todo", Submit = true },
            };

            public static Snapshot From(JsonElement root)
            {
                var s = new Snapshot();
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return s;
                }

                if (Str(root, "style").ToLowerInvariant() is "ascii" or "plain")
                {
                    s.Style = Str(root, "style").ToLowerInvariant();
                }

                if (root.TryGetProperty("showContext", out var ctx) && ctx.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    s.ShowContext = ctx.GetBoolean();
                }

                if (root.TryGetProperty("haptics", out var h) && h.ValueKind == JsonValueKind.Object)
                {
                    s.HapticAttention = Bool(h, "attention", true);
                    s.HapticDone = Bool(h, "done", true);
                    s.HapticError = Bool(h, "error", true);
                    if (h.TryGetProperty("minTurnSeconds", out var m) && m.TryGetInt32(out var secs) && secs >= 0)
                    {
                        s.HapticMinTurnSeconds = secs;
                    }
                }

                if (root.TryGetProperty("beep", out var beep) && beep.ValueKind == JsonValueKind.Object)
                {
                    s.BeepAttention = Bool(beep, "attention", true);
                    s.BeepDone = Bool(beep, "done", true);
                    s.BeepError = Bool(beep, "error", true);
                    s.BeepGone = Bool(beep, "gone", true);
                    if (Number(beep, "minTurnSeconds") is { } shortest && shortest >= 0)
                    {
                        s.BeepMinTurnSeconds = (Int32)Math.Min(shortest, 86400);
                    }

                    // Held to what a tap on the shoulder is: a handful of tones, close together.
                    if (Number(beep, "times") is { } times && times >= 0)
                    {
                        s.BeepTimes = (Int32)Math.Min(times, 20);
                    }

                    if (Number(beep, "every") is { } every && every > 0)
                    {
                        s.BeepEveryMs = (Int32)(Math.Clamp(every, 0.2, 10) * 1000);
                    }

                    if (Number(beep, "volume") is { } volume && volume >= 0)
                    {
                        s.BeepVolume = Math.Min(volume, 4);
                    }

                    // A name that is not there keeps the tone there was: a typo should not mean silence.
                    if (Str(beep, "sound") is { Length: > 0 } sound)
                    {
                        if (SoundFile(sound) is { } file)
                        {
                            s.BeepSound = file;
                        }
                        else
                        {
                            PluginLog.Warning($"beep.sound \"{sound}\" was not found; using {s.BeepSound}");
                        }
                    }
                }

                if (root.TryGetProperty("apps", out var apps) && apps.ValueKind == JsonValueKind.Object)
                {
                    s.CloseOnSwitch = Bool(apps, "closeOnSwitch", true);
                    if (Str(apps, "order").ToLowerInvariant() is "recent" or "launch" or "name")
                    {
                        s.AppOrder = Str(apps, "order").ToLowerInvariant();
                    }

                    if (apps.TryGetProperty("pinned", out var pinned) && pinned.ValueKind == JsonValueKind.Array)
                    {
                        s.PinnedApps = Strings(pinned);
                    }

                    if (apps.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.Array)
                    {
                        s.HiddenApps = Strings(hidden);
                    }
                }

                if (root.TryGetProperty("sessions", out var sess) && sess.ValueKind == JsonValueKind.Object)
                {
                    s.FocusOnOpen = Bool(sess, "focusOnOpen", true);
                }

                if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<ModelDef>();
                    foreach (var m in models.EnumerateArray())
                    {
                        // Typed into a terminal, so an id is held to what "provider/model" looks like.
                        var id = m.ValueKind == JsonValueKind.Object ? Str(m, "id") : m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                        if (id.Length == 0 || id.Length > 120
                            || !System.Text.RegularExpressions.Regex.IsMatch(id, @"^[A-Za-z0-9][A-Za-z0-9._\-]*/[A-Za-z0-9][A-Za-z0-9._:\-\[\]/@]*$"))
                        {
                            continue;
                        }

                        list.Add(new ModelDef
                        {
                            Id = id,
                            Label = m.ValueKind == JsonValueKind.Object && Str(m, "label") is { Length: > 0 } l ? l : ModelLabel.Name(id),
                            Color = m.ValueKind == JsonValueKind.Object ? Str(m, "color") : "",
                        });
                    }

                    if (list.Count > 0)
                    {
                        s.Models = list.Take(16).ToList();
                    }
                }

                // Absent keeps the built-in row; an empty array means "no command row at all".
                if (root.TryGetProperty("keys", out var keys) && keys.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<KeyDef>();
                    foreach (var k in keys.EnumerateArray())
                    {
                        if (k.ValueKind != JsonValueKind.Object || list.Count >= MaxKeys)
                        {
                            continue;
                        }

                        var text = Str(k, "text");
                        var key = Str(k, "key");
                        var submit = Bool(k, "submit", false);
                        if (text.Length == 0 && key.Length == 0 && !submit)
                        {
                            continue;
                        }

                        var lbl = Str(k, "label");
                        if (lbl.Length == 0)
                        {
                            lbl = text.Trim().Length > 0 ? text.Trim() : (key.Length > 0 ? key : "return");
                        }

                        list.Add(new KeyDef { Id = Str(k, "id"), Label = lbl, Text = text, Key = key, Submit = submit, Color = Str(k, "color"), Icon = Str(k, "icon").Trim() });
                    }

                    s.Keys = list;
                }

                return s;
            }

            private static List<String> Strings(JsonElement array)
            {
                var list = new List<String>();
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } v)
                    {
                        list.Add(v);
                    }
                }

                return list;
            }

            private static String Str(JsonElement e, String name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            private static Boolean Bool(JsonElement e, String name, Boolean fallback) =>
                e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? v.GetBoolean()
                    : fallback;

            private static Double? Number(JsonElement e, String name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : null;

            // A bare name is one of the alert sounds macOS keeps - yours first, then the system's,
            // which is the order it looks in itself. A path, "~/" allowed, is a file of your own.
            private static String SoundFile(String sound)
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (sound.StartsWith("~/", StringComparison.Ordinal))
                {
                    sound = Path.Combine(home, sound.Substring(2));
                }

                var candidates = sound.StartsWith('/')
                    ? new[] { sound }
                    : new[] { Path.Combine(home, "Library", "Sounds"), "/Library/Sounds", "/System/Library/Sounds" }
                        .Select(folder => Path.Combine(folder, sound + ".aiff"));
                return candidates.FirstOrDefault(File.Exists);
            }
        }
    }
}
