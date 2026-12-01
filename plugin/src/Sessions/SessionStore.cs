namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using System.Threading;

    // One plan-review choice: the stable id omp answers to, and the label its picker shows.
    public sealed class PlanChoice
    {
        public String Id { get; init; } = "";
        public String Label { get; init; } = "";
    }

    // One omp session, as its extension (deck/omp-keypad-deck.ts) last wrote it.
    public sealed class SessionInfo
    {
        public String Key { get; init; } = "";

        // "orca" when omp runs in an Orca terminal, else "other".
        public String Term { get; init; } = "";

        // The Orca terminal handle (term_…) keystrokes and focus go to; empty outside Orca.
        public String OrcaTerminal { get; init; } = "";

        // The terminal app the session runs under, for app-level focus outside Orca.
        public String Bundle { get; init; } = "";
        public Int32 Pid { get; init; }
        public String Cwd { get; init; } = "";
        public String Project { get; init; } = "";
        public String Branch { get; init; } = "";
        public String Prompt { get; init; } = "";
        public Int64 Started { get; init; }

        // idle | busy | attention | done | error
        public String State { get; init; } = "idle";

        // For attention: permission | question | plan
        public String Kind { get; init; } = "";
        public Int64 Since { get; init; }
        public Int64 TurnSince { get; init; }
        public String Tool { get; init; } = "";
        public String Detail { get; init; } = "";

        // omp's active session modes, e.g. "plan"; empty when none.
        public String Mode { get; init; } = "";
        public Int64 Ts { get; init; }
        public Int32 Turns { get; init; }

        // An ask form's wording and its radio options; Answerable when the keypad can submit one.
        public String Question { get; init; } = "";
        public IReadOnlyList<String> Options { get; init; } = Array.Empty<String>();
        public Boolean Answerable { get; init; }

        // A plan review waiting on you.
        public String Review { get; init; } = "";
        public IReadOnlyList<PlanChoice> Choices { get; init; } = Array.Empty<PlanChoice>();

        // "provider/id" of the model in use, and every model this session can switch to.
        public String Model { get; init; } = "";
        public IReadOnlyList<String> Models { get; init; } = Array.Empty<String>();

        public Int64 ContextTokens { get; init; }
        public Int64 ContextWindow { get; init; }

        public Boolean InOrca => this.OrcaTerminal.Length > 0;

        public Boolean NeedsPermission => this.State == "attention" && this.Kind == "permission";

        // How the model reads on a key: "ollama/qwen3.8:27b" -> "qwen3.8:27b", "anthropic/claude-opus-4-5" -> "Opus 4.5".
        public String ModelName => ModelLabel.Name(this.Model);

        // 0..1, or -1 when unknown.
        public Double ContextFill =>
            this.ContextTokens > 0 && this.ContextWindow > 0
                ? Math.Min(1.0, this.ContextTokens / (Double)this.ContextWindow)
                : -1;
    }

    // How a "provider/id" model reads on a key. An Ollama id reads as it is, without its provider. A
    // Claude id reads the way Anthropic names the model, whichever provider serves it:
    // "anthropic/claude-opus-4-5-20251101", "amazon-bedrock/us.anthropic.claude-opus-4-5-20251101-v1:0"
    // and "openrouter/anthropic/claude-opus-4.5" all read "Opus 4.5".
    public static class ModelLabel
    {
        // A Claude model: its family ("Opus") and version (4.5; a minor of 0 is left off).
        public readonly record struct ClaudeId(String Family, Int32 Major, Int32 Minor)
        {
            public Int32 Rank => this.Major * 100 + this.Minor;

            public override String ToString() => this.Minor > 0 ? $"{this.Family} {this.Major}.{this.Minor}" : $"{this.Family} {this.Major}";
        }

        // claude-<family>-<version> (Claude 4 on) or claude-<version>-<family> (Claude 3), after a
        // Bedrock-style "us.anthropic." prefix and before a "-latest", "-20251101" or "@20251101"
        // snapshot and a Bedrock "-v1:0".
        private static readonly Regex ClaudePattern = new(
            @"^(?:[a-z0-9-]+\.)*claude-(?:(?<f>[a-z]+)-(?<maj>\d{1,2})(?:[-.](?<min>\d{1,2}))?|(?<maj>\d{1,2})(?:[-.](?<min>\d{1,2}))?-(?<f>[a-z]+))(?:-latest|-\d{8}|@\d{8})?(?:-v\d+(?::\d+)?)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static String Name(String model)
        {
            if (String.IsNullOrEmpty(model))
            {
                return "";
            }

            if (Claude(model) is { } claude)
            {
                return claude.ToString();
            }

            var slash = model.IndexOf('/');
            return slash >= 0 && slash + 1 < model.Length ? model.Substring(slash + 1) : model;
        }

        // Short enough for the end of a status line: "qwen3.8:27b" -> "qwen3.8", "glm-4.6:cloud" -> "glm-4.6",
        // "anthropic/claude-sonnet-4-5" -> "Sonnet 4.5".
        public static String Short(String model)
        {
            var name = Name(model);
            var colon = name.IndexOf(':');
            var core = colon > 0 ? name.Substring(0, colon) : name;
            return core.Length > 10 ? core.Substring(0, 9) + "…" : core;
        }

        // The Claude model an id names, read from the part after its last slash; null for anything else.
        public static ClaudeId? Claude(String model)
        {
            if (String.IsNullOrEmpty(model))
            {
                return null;
            }

            var m = ClaudePattern.Match(model.Substring(model.LastIndexOf('/') + 1));
            if (!m.Success)
            {
                return null;
            }

            var family = m.Groups["f"].Value.ToLowerInvariant();
            return new ClaudeId(
                Char.ToUpperInvariant(family[0]) + family.Substring(1),
                Int32.Parse(m.Groups["maj"].Value),
                m.Groups["min"].Success ? Int32.Parse(m.Groups["min"].Value) : 0);
        }

        // "ollama" of "ollama/qwen3.8:27b"; empty without a provider.
        public static String Provider(String model)
        {
            var slash = model?.IndexOf('/') ?? -1;
            return slash > 0 ? model.Substring(0, slash) : "";
        }

        // Whether two ids are one model: the same id, or a Claude alias and its snapshot from the same
        // provider ("anthropic/claude-haiku-4-5" and "anthropic/claude-haiku-4-5-20251001").
        public static Boolean Same(String a, String b)
        {
            if (String.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return Claude(a) is { } x && Claude(b) is { } y && x == y
                && String.Equals(Provider(a), Provider(b), StringComparison.OrdinalIgnoreCase);
        }
    }

    // Raised instead of plain EventArgs when WHICH sessions exist has changed, as opposed to what
    // one of them is doing.
    public sealed class LayoutChangedEventArgs : EventArgs
    {
    }

    public sealed class TransitionEventArgs : EventArgs
    {
        public SessionInfo Session { get; init; }
        public String From { get; init; } = "";
        public Int64 PreviousSince { get; init; }

        // Whether this is a turn finishing that had been running for at least so many seconds.
        public Boolean FinishedAfter(Int32 seconds)
        {
            var ran = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - this.Session.TurnSince;
            var wasRunning = this.From is "busy" or "attention";
            return this.Session.State == "done" && wasRunning && this.Session.TurnSince > 0 && ran >= seconds;
        }
    }

    // The single source of truth about sessions: the extension's files. Watches the directory, and
    // also polls, because an omp process that dies without a session_shutdown leaves a file only a
    // liveness check can clear.
    public sealed class SessionStore : IDisposable
    {
        private const Int32 SettleMs = 120;
        private const Int32 PollMs = 2000;
        private const Int64 OrphanSeconds = 12 * 3600;

        private static readonly Object InstanceGate = new();
        private static SessionStore _instance;

        public static SessionStore Instance
        {
            get
            {
                lock (InstanceGate)
                {
                    return _instance ??= new SessionStore();
                }
            }
        }

        public static void Shutdown()
        {
            lock (InstanceGate)
            {
                _instance?.Dispose();
                _instance = null;
            }
        }

        private readonly Object _gate = new();
        private readonly FolderWatch _watch;

        private volatile List<SessionInfo> _all = new();
        private Dictionary<String, SessionInfo> _previous = new(StringComparer.Ordinal);
        private String _layoutSignature = "";
        private String _contentSignature = "";
        private Boolean _primed;
        private volatile Boolean _disposed;

        public event EventHandler Changed;

        public event EventHandler<TransitionEventArgs> Transition;

        // A session whose omp process went away with its turn still running. It is off the deck by
        // the time this is raised.
        public event EventHandler<SessionInfo> Gone;

        private SessionStore()
        {
            this._watch = new FolderWatch(DeckConfig.SessionsDir, "*.json", SettleMs, PollMs, this.Reload);
            this.Reload();
        }

        // Oldest session first. Session ids are time-ordered, so a session keeps its place - and its
        // slot - for as long as it lives, and a new one joins at the end.
        public List<SessionInfo> All => this._all.ToList();

        public SessionInfo Find(String key) =>
            String.IsNullOrEmpty(key) ? null : this._all.FirstOrDefault(s => s.Key == key);

        // For callers that know something relevant just changed.
        public void Poke() => this._watch.Nudge();

        private void Reload()
        {
            if (this._disposed || !Monitor.TryEnter(this._gate))
            {
                return;
            }

            try
            {
                var sessions = this.ReadSessions(out var gone)
                    .OrderBy(s => s.Key, StringComparer.Ordinal)
                    .ToList();

                var layout = String.Join(",", sessions.Select(s => s.Key));
                var content = Signature(sessions);
                var transitions = this.Transitions(sessions);

                this._all = sessions;
                this._previous = sessions.ToDictionary(s => s.Key, s => s, StringComparer.Ordinal);

                var layoutChanged = layout != this._layoutSignature;
                var contentChanged = content != this._contentSignature;
                this._layoutSignature = layout;
                this._contentSignature = content;
                this._primed = true;

                if (this._disposed)
                {
                    return;
                }

                foreach (var t in transitions)
                {
                    this.Transition?.Invoke(this, t);
                }

                foreach (var s in gone)
                {
                    this.Gone?.Invoke(this, s);
                }

                if (layoutChanged)
                {
                    this.Changed?.Invoke(this, new LayoutChangedEventArgs());
                }
                else if (contentChanged)
                {
                    this.Changed?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"session reload failed: {ex.Message}");
            }
            finally
            {
                Monitor.Exit(this._gate);
            }
        }

        private List<SessionInfo> ReadSessions(out List<SessionInfo> gone)
        {
            var list = new List<SessionInfo>();
            gone = new List<SessionInfo>();
            var dir = DeckConfig.SessionsDir;
            if (!Directory.Exists(dir))
            {
                return list;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                SessionInfo s;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    s = Parse(doc.RootElement, Path.GetFileNameWithoutExtension(file));
                    if (s == null)
                    {
                        continue;
                    }
                }
                catch (Exception)
                {
                    // Caught half-written, or not a session file at all. Either way: skip it this time.
                    continue;
                }

                var dead = s.Pid > 0 ? !IsAlive(s.Pid) : now - s.Ts > OrphanSeconds;
                if (dead)
                {
                    PluginLog.Info($"reaping {s.Key} ({s.Project}): its omp process is gone");
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                    }

                    // Lost in the middle of a turn - and while this was watching, not merely found
                    // dead when the plugin started, which is old news.
                    if (this._primed && s.Pid > 0 && s.State is "busy" or "attention")
                    {
                        gone.Add(s);
                    }

                    continue;
                }

                list.Add(s);
            }

            return list;
        }

        // A session file, schema 3. Null for anything that is not one.
        public static SessionInfo Parse(JsonElement r, String key)
        {
            if (r.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var context = r.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            return new SessionInfo
            {
                Key = key,
                Term = Str(r, "term"),
                OrcaTerminal = Str(r, "orca_terminal"),
                Bundle = Str(r, "bundle"),
                Pid = (Int32)Num(r, "pid"),
                Cwd = Str(r, "cwd"),
                Project = Str(r, "project"),
                Branch = Str(r, "branch"),
                Prompt = Str(r, "prompt"),
                Started = Num(r, "started"),
                State = Str(r, "state") is { Length: > 0 } st ? st : "idle",
                Kind = Str(r, "kind"),
                Since = Num(r, "since"),
                TurnSince = Num(r, "turn_since"),
                Tool = Str(r, "tool"),
                Detail = Str(r, "detail"),
                Mode = Str(r, "mode"),
                Ts = Num(r, "ts"),
                Turns = (Int32)Num(r, "turns"),
                Question = Str(r, "question"),
                Options = Strings(r, "options"),
                Answerable = r.TryGetProperty("answerable", out var a) && a.ValueKind == JsonValueKind.True,
                Review = Str(r, "review"),
                Choices = r.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array
                    ? ch.EnumerateArray()
                        .Where(o => o.ValueKind == JsonValueKind.Object && Str(o, "id").Length > 0)
                        .Select(o => new PlanChoice { Id = Str(o, "id"), Label = Str(o, "label") is { Length: > 0 } l ? l : Str(o, "id") })
                        .ToList()
                    : new List<PlanChoice>(),
                Model = Str(r, "model"),
                Models = Strings(r, "models"),
                ContextTokens = context.ValueKind == JsonValueKind.Object ? Num(context, "tokens") : 0,
                ContextWindow = context.ValueKind == JsonValueKind.Object ? Num(context, "window") : 0,
            };
        }

        private List<TransitionEventArgs> Transitions(List<SessionInfo> sessions)
        {
            var list = new List<TransitionEventArgs>();

            // Whatever state the sessions are in when the plugin starts is not something that just
            // happened, so the first reading sets the baseline and announces nothing.
            if (!this._primed)
            {
                return list;
            }

            foreach (var s in sessions)
            {
                this._previous.TryGetValue(s.Key, out var before);
                var from = before?.State ?? "";
                if (from != s.State)
                {
                    list.Add(new TransitionEventArgs
                    {
                        Session = s,
                        From = from,
                        PreviousSince = before?.TurnSince ?? 0,
                    });
                }
            }

            return list;
        }

        private static String Signature(List<SessionInfo> sessions)
        {
            var sb = new StringBuilder();
            foreach (var s in sessions)
            {
                sb.Append(s.Key).Append('\u001f')
                    .Append(s.State).Append('\u001f')
                    .Append(s.Kind).Append('\u001f')
                    .Append(s.Since).Append('\u001f')
                    .Append(s.Tool).Append('\u001f')
                    .Append(s.Detail).Append('\u001f')
                    .Append(s.Project).Append('\u001f')
                    .Append(s.Prompt).Append('\u001f')
                    .Append(s.Model).Append('\u001f')
                    .Append(s.Mode).Append('\u001f').Append(s.Turns).Append('\u001f')
                    .Append(s.Question).Append('\u001f')
                    .Append(String.Join(",", s.Options)).Append('\u001f')
                    .Append(String.Join(",", s.Choices.Select(x => x.Id))).Append('\u001f')
                    .Append(String.Join(",", s.Models)).Append('\u001f')
                    .Append((Int32)(s.ContextFill * 100)).Append('\u001e');
            }

            return sb.ToString();
        }

        private static Boolean IsAlive(Int32 pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (Exception)
            {
                // Being refused information about a process does not make it dead.
                return true;
            }
        }

        private static String Str(JsonElement e, String name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static Int64 Num(JsonElement e, String name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? (v.TryGetInt64(out var n) ? n : (Int64)v.GetDouble())
                : 0;

        private static List<String> Strings(JsonElement e, String name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.String).Select(o => o.GetString() ?? "").ToList()
                : new List<String>();

        public void Dispose()
        {
            if (this._disposed)
            {
                return;
            }

            this._disposed = true;
            this.Changed = null;
            this.Transition = null;
            this.Gone = null;
            this._watch.Dispose();
        }
    }
}
