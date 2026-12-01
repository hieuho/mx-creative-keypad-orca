namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;

    public sealed class SettingOption
    {
        public String Label { get; init; } = "";
        public String Color { get; init; } = "";
    }

    // Something about a session that can be read and changed from a key - for omp, its model.
    public abstract class SessionSetting
    {
        public abstract String Title { get; }

        public abstract IReadOnlyList<SettingOption> Options { get; }

        // Which option the session is on, or -1 if it is on something not in the list.
        public abstract Int32 CurrentIndex(SessionInfo s);

        // What to show at rest - the real value, which may be richer than the option's label.
        public abstract String CurrentText(SessionInfo s);

        // Under the value: on a home-page key (which shows the project on top, so says what it is)...
        public virtual String Hint(SessionInfo s) => this.Title;

        // ...and on a session's own page (which shows the title on top, so has room for more).
        public virtual String Detail(SessionInfo s) => "tap to change";

        // While stepping, next to the title: what choosing this option would mean.
        public virtual String Preview(SessionInfo s, Int32 option) => "";

        // Why it cannot be changed right now, or null.
        public virtual String Blocked(SessionInfo s) => Deck.Busy(s);

        public abstract Boolean Apply(SessionInfo s, Int32 from, Int32 to);
    }

    // The models the Model key steps through and the Models folder lists.
    //
    // With models in config.json, those - in that order, with their labels and colours. Otherwise
    // every model omp says its sessions can use (ctx.modelRegistry.getAvailable()): the Claude models
    // first, cut down to the newest of each family, then the rest in omp's own order - the Ollama
    // models from ~/.omp/agent/models.yml and whatever else is signed in.
    public static class ModelCatalog
    {
        private static readonly String[] Palette = { "violet", "blue", "coral", "green", "amber", "purple" };

        public static IReadOnlyList<ModelDef> All
        {
            get
            {
                if (DeckConfig.Models.Count > 0)
                {
                    return DeckConfig.Models
                        .Select((m, i) => m.Color.Length > 0 ? m : new ModelDef { Id = m.Id, Label = m.Label, Color = Palette[i % Palette.Length] })
                        .ToList();
                }

                var ids = new List<String>();
                foreach (var s in SessionStore.Instance.All)
                {
                    foreach (var id in s.Models.Append(s.Model))
                    {
                        if (id.Length > 0 && !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                        {
                            ids.Add(id);
                        }
                    }
                }

                // omp offers every Claude model the account reaches, older versions and dated snapshots
                // included: far more than a keypad wants. Keep the newest of each family (Opus, Sonnet,
                // Haiku, ...) per provider, and whichever one a session is on. They go first, being few,
                // so the cut at 16 falls on the long tail of local models instead.
                var inUse = SessionStore.Instance.All.Select(s => s.Model).Where(m => m.Length > 0).ToList();
                var newest = new Dictionary<String, Int32>(StringComparer.OrdinalIgnoreCase);
                foreach (var id in ids)
                {
                    if (ModelLabel.Claude(id) is { } c)
                    {
                        var family = ModelLabel.Provider(id) + "/" + c.Family;
                        newest[family] = Math.Max(c.Rank, newest.TryGetValue(family, out var best) ? best : 0);
                    }
                }

                var claude = new List<String>();
                var rest = new List<String>();
                foreach (var id in ids)
                {
                    if (ModelLabel.Claude(id) is not { } c)
                    {
                        rest.Add(id);
                        continue;
                    }

                    if (c.Rank < newest[ModelLabel.Provider(id) + "/" + c.Family] && !inUse.Any(m => ModelLabel.Same(m, id)))
                    {
                        continue;
                    }

                    // An alias and its snapshot are one key: the first listed, or the one a session is on.
                    var twin = claude.FindIndex(k => ModelLabel.Same(k, id));
                    if (twin < 0)
                    {
                        claude.Add(id);
                    }
                    else if (inUse.Contains(id, StringComparer.OrdinalIgnoreCase))
                    {
                        claude[twin] = id;
                    }
                }

                // The cut never hides the model a session is on.
                var list = claude.Concat(rest).Take(16).ToList();
                foreach (var id in inUse)
                {
                    if (!list.Any(k => ModelLabel.Same(k, id)))
                    {
                        list.Add(id);
                    }
                }

                return list
                    .Select((id, i) => new ModelDef { Id = id, Label = ModelLabel.Name(id), Color = Palette[i % Palette.Length] })
                    .ToList();
            }
        }
    }

    public sealed class ModelSetting : SessionSetting
    {
        public override String Title => "model";

        public override IReadOnlyList<SettingOption> Options =>
            ModelCatalog.All.Select(m => new SettingOption { Label = m.Label, Color = m.Color }).ToList();

        public override Int32 CurrentIndex(SessionInfo s)
        {
            var models = ModelCatalog.All;
            for (var i = 0; i < models.Count; i++)
            {
                if (models[i].Is(s.Model))
                {
                    return i;
                }
            }

            return -1;
        }

        public override String CurrentText(SessionInfo s) => s.ModelName.Length > 0 ? s.ModelName : "?";

        public override String Hint(SessionInfo s) =>
            s.ContextFill >= 0 ? $"model · ctx {(Int32)Math.Round(s.ContextFill * 100)}%" : "model";

        public override String Detail(SessionInfo s) =>
            s.ContextFill >= 0 ? $"ctx {(Int32)Math.Round(s.ContextFill * 100)}% · tap to change" : "tap to change";

        public override Boolean Apply(SessionInfo s, Int32 from, Int32 to)
        {
            var models = ModelCatalog.All;
            return to >= 0 && to < models.Count && Deck.SwitchModel(s, models[to].Id);
        }
    }

    // Tap-to-step, shared by every key that changes a setting.
    //
    // Each tap moves to the next option and nothing is sent until the taps stop. A plain cycle would
    // send a /deck-model for every model passed on the way, each one loading a model in Ollama or
    // starting a fresh prompt cache with Claude.
    // Coming back round to the option already in use sends nothing.
    public sealed class SettingStepper : IDisposable
    {
        private const Int32 CommitMs = 1500;
        private const Int32 NoticeMs = 1500;

        private readonly Timer _commit;
        private readonly Timer _clearNotice;

        // Redraws the key while a change is pending, so its countdown can be seen running down.
        private readonly Timer _countdown;
        private Int64 _commitsAtTicks;

        // Fixed at the first tap, so a change of focus mid-gesture cannot redirect the change.
        private volatile String _sessionKey;
        private volatile Int32 _from = -1;
        private volatile Int32 _pending = -1;
        private volatile String _notice;

        public SettingStepper(SessionSetting setting)
        {
            this.Setting = setting;
            this._commit = new Timer(_ => this.Commit(), null, Timeout.Infinite, Timeout.Infinite);
            this._countdown = new Timer(_ => this.Changed?.Invoke(this, EventArgs.Empty), null, Timeout.Infinite, Timeout.Infinite);
            this._clearNotice = new Timer(_ =>
            {
                this._notice = null;
                this.Changed?.Invoke(this, EventArgs.Empty);
            }, null, Timeout.Infinite, Timeout.Infinite);
        }

        public SessionSetting Setting { get; }

        public event EventHandler Changed;

        private void Notice(String text)
        {
            this._notice = text;
            this._clearNotice.Change(NoticeMs, Timeout.Infinite);
            this.Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Tap(SessionInfo target)
        {
            var session = this._pending >= 0 ? SessionStore.Instance.Find(this._sessionKey) : target;
            var options = this.Setting.Options;
            if (session == null || options.Count == 0)
            {
                this._pending = -1;
                this.Notice("pick a session");
                return;
            }

            var blocked = this.Setting.Blocked(session);
            if (blocked != null)
            {
                this._pending = -1;
                this._commit.Change(Timeout.Infinite, Timeout.Infinite);
                this._countdown.Change(Timeout.Infinite, Timeout.Infinite);
                this.Notice(blocked);
                return;
            }

            if (this._pending < 0)
            {
                this._sessionKey = session.Key;
                this._from = this.Setting.CurrentIndex(session);
                this._pending = this._from;
            }

            this._pending = (this._pending + 1) % options.Count;
            this._commit.Change(CommitMs, Timeout.Infinite);
            Interlocked.Exchange(ref this._commitsAtTicks, DateTime.UtcNow.AddMilliseconds(CommitMs).Ticks);
            this._countdown.Change(TileRenderer.FrameMs, TileRenderer.FrameMs);
            this.Changed?.Invoke(this, EventArgs.Empty);
        }

        private void Commit()
        {
            this._countdown.Change(Timeout.Infinite, Timeout.Infinite);
            var to = this._pending;
            var from = this._from;
            var session = SessionStore.Instance.Find(this._sessionKey);
            this._pending = -1;

            var options = this.Setting.Options;
            if (session == null || to < 0 || to >= options.Count || to == from)
            {
                this.Changed?.Invoke(this, EventArgs.Empty);
                return;
            }

            this.Notice(this.Setting.Apply(session, from, to) ? $"set: {options[to].Label}" : "not sent");
        }

        public BitmapImage Render(SessionInfo target, Boolean showProject, PluginImageSize size)
        {
            var options = this.Setting.Options;
            var pending = this._pending;
            var session = pending >= 0 ? SessionStore.Instance.Find(this._sessionKey) ?? target : target;
            if (pending >= 0 && pending < options.Count)
            {
                // How long until the taps are taken as final, as a bar running down.
                var left = (new DateTime(Interlocked.Read(ref this._commitsAtTicks)) - DateTime.UtcNow).TotalMilliseconds / CommitMs;
                var hint = DeckConfig.Ascii ? TileRenderer.Ascii.Countdown(left) : "tap: next";
                var preview = this.Setting.Preview(session, pending);
                var title = preview.Length > 0 ? $"{this.Setting.Title} {preview}" : this.Setting.Title;
                return TileRenderer.Model(title, options[pending].Label, hint, options[pending].Color, true, false, size);
            }

            if (target == null)
            {
                return TileRenderer.Model(this.Setting.Title, "–", this._notice ?? "no session", "", false, true, size);
            }

            var index = this.Setting.CurrentIndex(target);
            var color = index >= 0 && index < options.Count ? options[index].Color : "";
            var top = showProject ? target.Project : this.Setting.Title;
            var bottom = this._notice ?? (showProject ? this.Setting.Hint(target) : this.Setting.Detail(target));
            return TileRenderer.Model(top, this.Setting.CurrentText(target), bottom, color, false, false, size);
        }

        public void Dispose()
        {
            this.Changed = null;
            this._commit.Dispose();
            this._countdown.Dispose();
            this._clearNotice.Dispose();
        }
    }
}
