namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;

    // The deck, in two layers.
    //
    // LIST   every session as a live tile, eight to a page. Press a session to open it; hold one to
    //        interrupt it without going in.
    //
    // PAGE   one session: a way back (which also reports on everyone else - see below), its live tile
    //        (press = jump to its Orca terminal), its facts (context, branch, turns, age), its model
    //        (tap to step), then your command keys. While it is blocked on a prompt the keypad can
    //        answer - an approval, a one-question form, a plan review - the answers are the bottom
    //        row, the decision row; four to six of them take the middle row too.
    //
    // The folder lays out all nine keys itself (navigation None). The list puts the host's go-up key
    // - which leaves the folder - top-left on every page; a session's page has no use for it and
    // puts its own "‹ sessions" there instead, which goes up one level and reports on everyone else.
    public class SessionsFolder : PluginDynamicFolder
    {
        // A page of the list, not counting the go-up key in its corner.
        private const Int32 KeysPerPage = 8;
        private const Int32 Keys = 9;
        private const String GoUp = "nav:up";
        private const Int32 FlashFrames = 2;
        private const String Notice = "notice";

        private readonly Timer _tick;
        private readonly SettingStepper _model = new(new ModelSetting());

        private volatile Boolean _open;
        private volatile Int32 _frame;

        // The session whose page is showing; null for the list.
        private volatile String _page;

        // What the page was last laid out with, so it is rebuilt when it changes.
        private volatile String _answerShape = "";

        private volatile String _held;
        private volatile String _flash;
        private volatile Int32 _flashUntil;

        private readonly Timer _keyRepaint;
        private Boolean _keyDrawn;

        public SessionsFolder()
        {
            // Short, because the host prints it on the folder's key under the icon.
            this.DisplayName = "Sessions";
            this.GroupName = "omp";
            this._tick = new Timer(_ => this.OnTick(), null, Timeout.Infinite, Timeout.Infinite);
            this._keyRepaint = new Timer(_ => this.RepaintKey(), null, Timeout.Infinite, Timeout.Infinite);
            this._model.Changed += (_, _) => this.Repaint("p:model");
        }

        private static SessionStore Store => SessionStore.Instance;

        private SessionInfo Page => Store.Find(this._page);

        private List<SessionInfo> Others => Store.All.Where(s => s.Key != this._page).ToList();

        // Whoever, other than the session on the page, most deserves you next.
        private SessionInfo Neediest() => Urgency.Queue().FirstOrDefault(s => s.Key != this._page);

        public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType deviceType) =>
            PluginDynamicFolderNavigation.None;

        // Every page's copy of the way back is the same key.
        private static String Canon(String p) =>
            p != null && p.StartsWith("p:back:", StringComparison.Ordinal) ? "p:back" : p;

        // The folder's own key, on whatever page it sits. The host draws it from actionicons/ (see
        // the csproj) unless it asks here; and it is told the key changed whenever the sessions do,
        // so a host that asks keeps asking.
        public override BitmapImage GetButtonImage(PluginImageSize imageSize)
        {
            if (!this._keyDrawn)
            {
                this._keyDrawn = true;
                PluginLog.Info("the host draws the Sessions key through the plugin");
            }

            return TileRenderer.FolderKey("Sessions", "Sessions", imageSize);
        }

        public override Boolean Load()
        {
            Store.Changed += this.OnKeyChanged;
            this.OnKeyChanged(this, EventArgs.Empty);
            return base.Load();
        }

        public override Boolean Unload()
        {
            Store.Changed -= this.OnKeyChanged;
            this._keyRepaint.Change(Timeout.Infinite, Timeout.Infinite);
            return base.Unload();
        }

        private void OnKeyChanged(Object sender, EventArgs e) => this._keyRepaint.Change(500, Timeout.Infinite);

        private void RepaintKey()
        {
            try
            {
                this.Plugin?.OnActionImageChanged(this.Name, null, true);
                this.Plugin?.OnActionImageChanged(this.CommandName, null, true);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"could not ask for the Sessions key to be redrawn: {ex.Message}");
            }
        }

        public override String GetButtonDisplayName(PluginImageSize imageSize) => "";

        public override Boolean Activate()
        {
            this._open = true;

            // Reopening the folder starts at the list - unless something is waiting on you and it is
            // the only thing that is, in which case its page is where you were going anyway.
            var waiting = Store.All.Where(s => s.State == "attention").ToList();
            this._page = waiting.Count == 1 ? waiting[0].Key : null;

            Store.Changed += this.OnChanged;
            DeckConfig.Changed += this.OnLayoutChanged;
            Deck.TargetChanged += this.OnRepaint;
            AppWatcher.Instance.Changed += this.OnRepaint;
            this._tick.Change(TileRenderer.FrameMs, TileRenderer.FrameMs);
            return base.Activate();
        }

        public override Boolean Deactivate()
        {
            this._open = false;
            Store.Changed -= this.OnChanged;
            DeckConfig.Changed -= this.OnLayoutChanged;
            Deck.TargetChanged -= this.OnRepaint;
            AppWatcher.Instance.Changed -= this.OnRepaint;
            this._tick.Change(Timeout.Infinite, Timeout.Infinite);
            return base.Deactivate();
        }

        // ---- layout -------------------------------------------------------------------------

        private List<String> BuildParameters() => this._page != null ? this.BuildPage() : WithGoUp(BuildList());

        // The list is laid out eight to a page; each page gets the go-up key in its corner.
        private static List<String> WithGoUp(List<String> keys)
        {
            var paged = new List<String>();
            for (var i = 0; i < Math.Max(1, keys.Count); i += KeysPerPage)
            {
                paged.Add(GoUp);
                paged.AddRange(keys.Skip(i).Take(KeysPerPage));
            }

            return paged;
        }

        private static List<String> BuildList()
        {
            var all = Store.All;
            return all.Count == 0 ? new List<String> { Notice } : all.Select(s => $"s:{s.Key}").ToList();
        }

        // Up to two rows of answers: a form can have six options, a plan review five choices.
        private IReadOnlyList<AnswerKey> PageAnswers() => Deck.AnswersFor(this.Page, 6);

        private static String Shape(IReadOnlyList<AnswerKey> answers) => String.Join("|", answers.Select(a => a.Label));

        // A session's page, nine keys at a time:
        //
        //   ‹ sessions   tile     info
        //   model        command 4  command 5
        //   the decision row: the answers to what it is blocked on, or your first three command keys
        //
        // Four to six answers take the middle row too, and the model moves to the next page, which
        // starts with the way back.
        private List<String> BuildPage()
        {
            var answers = this.PageAnswers();
            this._answerShape = Shape(answers);

            var pad = 0;
            String Blank() => $"x:page:{pad++}";
            List<String> Row(IEnumerable<String> keys, Int32 width) =>
                keys.Concat(Enumerable.Range(0, width).Select(_ => Blank())).Take(width).ToList();

            var commands = DeckConfig.Keys.Select((_, i) => $"p:k:{i}").ToList();

            var list = new List<String> { "p:back", "p:tile", "p:info" };
            var rest = new List<String>();
            var decisions = answers.Select((_, i) => $"p:ans:{i}").ToList();
            if (decisions.Count > 3)
            {
                list.AddRange(Row(decisions, 6));
                rest.Add("p:model");
                rest.AddRange(commands);
            }
            else if (decisions.Count > 0)
            {
                list.AddRange(Row(new[] { "p:model" }.Concat(commands.Take(2)), 3));
                list.AddRange(Row(decisions, 3));
                rest.AddRange(commands.Skip(2));
            }
            else
            {
                list.AddRange(Row(new[] { "p:model" }.Concat(commands.Skip(3).Take(2)), 3));
                list.AddRange(Row(commands.Take(3), 3));
                rest.AddRange(commands.Skip(5));
            }

            // Later pages: the way back, then the rest.
            var page = 2;
            while (rest.Count > 0)
            {
                list.Add($"p:back:{page++}");
                list.AddRange(Row(rest.Take(8), 8));
                rest = rest.Skip(8).ToList();
            }

            return list;
        }

        public override IEnumerable<String> GetButtonPressActionNames(DeviceType deviceType) =>
            this.BuildParameters().Select(p => p == GoUp ? PluginDynamicFolder.NavigateUpActionName : this.CreateCommandName(p)).ToList();

        private void Show(String sessionKey)
        {
            this._page = sessionKey;
            this.ButtonActionNamesChanged();
            this.RepaintAll();
        }

        // ---- change handling ----------------------------------------------------------------

        private void OnChanged(Object sender, EventArgs e)
        {
            if (this._page != null)
            {
                // The session ended: there is no page to show any more.
                if (this.Page == null)
                {
                    this.Show(null);
                    return;
                }

                // Answers arriving or leaving change which keys exist, not just what they say.
                if (Shape(this.PageAnswers()) != this._answerShape)
                {
                    this.ButtonActionNamesChanged();
                }
            }
            else if (e is LayoutChangedEventArgs)
            {
                this.ButtonActionNamesChanged();
            }

            this.RepaintAll();
        }

        private void OnLayoutChanged(Object sender, EventArgs e)
        {
            this.ButtonActionNamesChanged();
            this.RepaintAll();
        }

        private void OnRepaint(Object sender, EventArgs e) => this.RepaintAll();

        private void Repaint(String parameter)
        {
            if (this._open)
            {
                this.CommandImageChanged(parameter);
            }
        }

        private void RepaintAll()
        {
            if (!this._open)
            {
                return;
            }

            foreach (var name in this.BuildParameters().Where(n => n != GoUp))
            {
                this.CommandImageChanged(name);
            }
        }

        // Only what is actually moving is repainted each tick; everything else gets a slow refresh
        // so "done 4:59" still becomes "done 5:00".
        private void OnTick()
        {
            if (!this._open)
            {
                return;
            }

            var frame = ++this._frame;
            var flashed = this._flash;
            if (flashed != null && frame >= this._flashUntil)
            {
                this._flash = null;
                this.CommandImageChanged(flashed);
            }

            if (frame % 20 == 0)
            {
                this.RepaintAll();
                return;
            }

            if (this._page != null)
            {
                var s = this.Page;
                if (s != null && TileRenderer.Animates(s))
                {
                    this.CommandImageChanged("p:tile");
                }

                // Somebody else is blocked: the way back blinks until they are not.
                if (this.Others.Any(o => o.State == "attention"))
                {
                    foreach (var back in this.BuildParameters().Where(n => Canon(n) == "p:back"))
                    {
                        this.CommandImageChanged(back);
                    }
                }

                return;
            }

            foreach (var s in Store.All)
            {
                if (TileRenderer.Animates(s))
                {
                    this.CommandImageChanged($"s:{s.Key}");
                }
            }
        }

        private void Flash(String actionParameter)
        {
            this._flash = actionParameter;
            this._flashUntil = this._frame + FlashFrames;
            this.CommandImageChanged(actionParameter);
        }

        // ---- presses ------------------------------------------------------------------------

        // Holding a session - its tile in the list, or the tile on its page - interrupts it.
        public override Boolean ProcessButtonEvent2(String actionParameter, DeviceButtonEvent2 buttonEvent)
        {
            actionParameter = Canon(actionParameter);
            // Holding the way back skips the list and goes straight to whoever needs you most.
            if (actionParameter == "p:back")
            {
                switch (buttonEvent.EventType)
                {
                    case DeviceButtonEventType.LongPress:
                        this._held = actionParameter;
                        var next = this.Neediest();
                        if (next != null)
                        {
                            if (DeckConfig.FocusOnOpen)
                            {
                                Deck.Focus(next);
                            }

                            this.Show(next.Key);
                        }

                        return true;
                    case DeviceButtonEventType.RepeatPress:
                        return true;
                    case DeviceButtonEventType.Release when this._held == actionParameter:
                        this._held = null;
                        return true;
                    default:
                        return false;
                }
            }

            var session = this.SessionFor(actionParameter);
            if (session == null)
            {
                return false;
            }

            switch (buttonEvent.EventType)
            {
                case DeviceButtonEventType.LongPress:
                    this._held = actionParameter;
                    this.Flash(actionParameter);
                    if (Deck.Interrupt(session))
                    {
                        PluginLog.Info($"long press interrupted {session.Project}");
                    }

                    return true;

                case DeviceButtonEventType.RepeatPress:
                    return true;

                case DeviceButtonEventType.Release when this._held == actionParameter:
                    this._held = null;
                    return true;

                default:
                    return false;
            }
        }

        private SessionInfo SessionFor(String actionParameter)
        {
            if (actionParameter == null)
            {
                return null;
            }

            if (actionParameter == "p:tile")
            {
                return this.Page;
            }

            return actionParameter.StartsWith("s:", StringComparison.Ordinal)
                ? Store.Find(actionParameter.Substring(2))
                : null;
        }

        public override void RunCommand(String actionParameter)
        {
            actionParameter = Canon(actionParameter);
            if (actionParameter == null)
            {
                return;
            }

            // List: open the session's page.
            if (actionParameter.StartsWith("s:", StringComparison.Ordinal))
            {
                var s = Store.Find(actionParameter.Substring(2));
                if (s == null)
                {
                    return;
                }

                if (DeckConfig.FocusOnOpen)
                {
                    Deck.Focus(s);
                }

                this.Show(s.Key);
                return;
            }

            if (!actionParameter.StartsWith("p:", StringComparison.Ordinal))
            {
                return;
            }

            var page = this.Page;
            this.Flash(actionParameter);
            switch (actionParameter)
            {
                case "p:back":
                    this.Show(null);
                    return;
                case "p:tile":
                case "p:info":
                    Deck.Focus(page);
                    return;
                case "p:model":
                    this._model.Tap(page);
                    return;
            }

            if (Index(actionParameter, "p:ans:") is { } a)
            {
                var answers = this.PageAnswers();
                if (a < answers.Count)
                {
                    Deck.Respond(page, answers[a]);
                }

                return;
            }

            if (Index(actionParameter, "p:k:") is { } k && k < DeckConfig.Keys.Count && page != null)
            {
                // A page's keys are about THAT session, so they go to it whatever is in front.
                Deck.Aim(page);
                Deck.Send(DeckConfig.Keys[k], bringForward: true);
            }
        }

        private static Int32? Index(String actionParameter, String prefix) =>
            actionParameter.StartsWith(prefix, StringComparison.Ordinal)
            && Int32.TryParse(actionParameter.Substring(prefix.Length), out var i) && i >= 0
                ? i
                : null;

        // ---- drawing ------------------------------------------------------------------------

        public override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize)
        {
            actionParameter = Canon(actionParameter);
            if (actionParameter == null)
            {
                return TileRenderer.Dark(imageSize);
            }

            var flash = this._flash == actionParameter;

            if (actionParameter.StartsWith("s:", StringComparison.Ordinal))
            {
                var s = Store.Find(actionParameter.Substring(2));
                return s != null
                    ? TileRenderer.Session(s, Deck.Target?.Key == s.Key, flash, imageSize, this._frame)
                    : TileRenderer.Dark(imageSize);
            }

            if (actionParameter == Notice)
            {
                return DeckStatus.Installed
                    ? TileRenderer.Message(DeckConfig.Ascii ? TileRenderer.Ascii.Asleep : "No sessions", "no sessions - start omp in Orca", imageSize)
                    : TileRenderer.Message("Not set up", "run ./install.sh", imageSize);
            }

            if (!actionParameter.StartsWith("p:", StringComparison.Ordinal))
            {
                return TileRenderer.Dark(imageSize);
            }

            var page = this.Page;
            if (actionParameter == "p:back")
            {
                return TileRenderer.Back(this.Others, flash, imageSize, this._frame);
            }

            if (page == null)
            {
                return TileRenderer.Dark(imageSize);
            }

            switch (actionParameter)
            {
                case "p:tile":
                    return TileRenderer.Session(page, Deck.Target?.Key == page.Key, flash, imageSize, this._frame);
                case "p:info":
                    return TileRenderer.Info(page, imageSize);
                case "p:model":
                    return this._model.Render(page, false, imageSize);
            }

            if (Index(actionParameter, "p:ans:") is { } a)
            {
                var answers = this.PageAnswers();
                return a < answers.Count
                    ? TileRenderer.Command(answers[a].Label, answers[a].Color, flash, imageSize)
                    : TileRenderer.Dark(imageSize);
            }

            if (Index(actionParameter, "p:k:") is { } k && k < DeckConfig.Keys.Count)
            {
                var key = DeckConfig.Keys[k];
                return TileRenderer.Command(key.Label, key.Color, flash, imageSize, TileRenderer.IconFor(key));
            }

            return TileRenderer.Dark(imageSize);
        }

        public override String GetCommandDisplayName(String actionParameter, PluginImageSize imageSize) => "";
    }
}
