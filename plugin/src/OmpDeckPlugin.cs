namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading.Tasks;

    // The plugin itself: it owns the lifetime of the background pieces (config, sessions, the app
    // watcher) and turns session state changes into haptic events and the tone a stopped session
    // sounds. Everything a key does lives in the Actions folder.
    public class OmpDeckPlugin : Plugin
    {
        // name -> (title, description). The names are repeated in package/events/*.yaml, which is
        // where Options+ learns which haptic waveform each one plays.
        private static readonly Dictionary<String, (String Title, String About)> Haptics = new()
        {
            ["needsAttention"] = ("omp needs you", "An omp session is blocked on an approval, a question or a plan review"),
            ["turnDone"] = ("omp finished", "An omp session finished a long turn"),
            ["sessionError"] = ("omp errored", "An omp session stopped on an error"),
        };

        public OmpDeckPlugin() => PluginLog.Init(this.Log);

        // The keypad shows these keys whatever app is in front, so the plugin is attached to none.
        public override Boolean HasNoApplication => true;

        public override Boolean UsesApplicationApiOnly => true;

        public override void Load()
        {
            foreach (var (name, (title, about)) in Haptics)
            {
                this.PluginEvents.AddEvent(name, title, about);
            }

            TermInput.AccessibilityDenied += this.OnAccessibilityDenied;

            // Cheap and needed by the first key that draws: done here.
            DeckConfig.Start();
            AppWatcher.HelperDir = Path.GetDirectoryName(this.AssemblyFilePath);
            AppWatcher.Instance.EnsureStarted();

            // The plugin folder is the DLL's grandparent: bin/OmpDeckPlugin.dll beside actionicons/.
            TileRenderer.IconDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(this.AssemblyFilePath)) ?? "", "actionicons");

            // Not cheap - reading session files - and the host unloads a plugin whose Load() takes
            // too long. So the rest happens behind it.
            Task.Run(this.StartSessions);
        }

        private void StartSessions()
        {
            try
            {
                var sessions = SessionStore.Instance;
                sessions.Transition += this.OnTransition;
                sessions.Gone += (_, session) => Beep.OnGone(session);
                PluginLog.Info($"watching {sessions.All.Count} session(s); the omp extension is {(DeckStatus.Installed ? "installed" : "NOT installed - run ./install.sh")}; orca CLI: {(OrcaTerm.Cli.Length > 0 ? OrcaTerm.Cli : "NOT FOUND")}");
            }
            catch (Exception ex)
            {
                PluginLog.Error(ex, "the session store did not start");
            }
        }

        // The host reloads a plugin into the same process, and static state survives that. Anything
        // with a timer, a watcher or a child process has to be stopped here or it runs twice.
        public override void Unload()
        {
            TermInput.AccessibilityDenied -= this.OnAccessibilityDenied;
            TermInput.Shutdown();
            Deck.Shutdown();
            AppWatcher.Shutdown();
            SessionStore.Shutdown();
            Beep.Shutdown();
            DeckConfig.Shutdown();
        }

        private void OnAccessibilityDenied(Object sender, EventArgs e) =>
            this.OnPluginStatusChanged(
                Loupedeck.PluginStatus.Error,
                "A keystroke to a terminal outside Orca was blocked by macOS. Allow \"Logi Plugin Service\" under System Settings > Privacy & Security > Accessibility, then press the key again.",
                "https://support.apple.com/guide/mac-help/allow-accessibility-apps-to-access-your-mac-mh43185/mac",
                "Show me how");

        // Which haptic event, if any, a change of state deserves.
        private static String HapticFor(TransitionEventArgs change)
        {
            var session = change.Session;
            switch (session.State)
            {
                case "attention":
                    return DeckConfig.HapticAttention ? "needsAttention" : null;

                case "error":
                    return DeckConfig.HapticError ? "sessionError" : null;

                case "done":
                    // Only a turn that ran long enough for you to have looked away is worth a buzz.
                    return DeckConfig.HapticDone && change.FinishedAfter(DeckConfig.HapticMinTurnSeconds)
                        ? "turnDone"
                        : null;

                default:
                    return null;
            }
        }

        private void OnTransition(Object sender, TransitionEventArgs change)
        {
            Beep.On(change);

            try
            {
                var haptic = HapticFor(change);
                if (haptic != null)
                {
                    this.PluginEvents.RaiseEvent(haptic);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"haptic event not raised: {ex.Message}");
            }
        }
    }
}
