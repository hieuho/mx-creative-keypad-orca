namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;

    // One key's worth of answer to whatever a session is blocked on.
    public sealed class AnswerKey
    {
        public String Label { get; init; } = "";
        public String Color { get; init; } = "";

        // Bytes for the terminal: Ctrl+Q, Escape, or arrows then Return.
        public String Keys { get; init; } = "";

        // A plan-review choice id; answered through the extension's inbox, not with keys.
        public String Choice { get; init; } = "";
    }

    // What the keys DO, shared by the folder and the home-page keys so that both act on the same
    // notion of "the session I am dealing with".
    public static class Deck
    {
        // Outside Orca, focusing is a window-server round trip; typing before it lands goes to
        // whatever was in front. Inside Orca keys go to the terminal itself and need no focus.
        private const Int32 FocusSettleMs = 350;

        private static volatile String _target;

        public static event EventHandler TargetChanged;

        // The session the keys act on: the one you last brought forward or pressed. (Orca does not
        // say which of its panes has the keyboard, so there is no "the pane you are in".)
        public static SessionInfo Target => SessionStore.Instance.Find(_target);

        // The answers a blocked session will accept, in the order its prompt lists them; empty when
        // it is not blocked on anything the keypad can answer, or when there is no room for them all
        // (offering three of four options would be worse than offering none).
        public static IReadOnlyList<AnswerKey> AnswersFor(SessionInfo s, Int32 room)
        {
            if (s == null || s.State != "attention" || room < 1)
            {
                return Array.Empty<AnswerKey>();
            }

            // omp approves a pending tool with Ctrl+Q and denies it with Escape. "Approve for this
            // session" is a row in its picker with no key of its own, so it stays in the terminal.
            if (s.Kind == "permission")
            {
                var yes = new AnswerKey { Label = "allow", Color = "green", Keys = OrcaTerm.Approve };
                var no = new AnswerKey { Label = "deny", Color = "red", Keys = OrcaTerm.Escape };
                return room >= 2 ? new[] { yes, no } : new[] { yes };
            }

            // A one-question radio form: it opens on its first option, and Return submits it.
            if (s.Kind == "question" && s.Answerable && s.Options.Count > 0 && s.Options.Count <= Math.Min(room, 9))
            {
                return s.Options.Select((label, i) => new AnswerKey
                {
                    Label = $"{i + 1} {label}",
                    Color = "coral",
                    Keys = String.Concat(Enumerable.Repeat(OrcaTerm.Down, i)) + OrcaTerm.Return,
                }).ToList();
            }

            // "refine" needs written feedback, so it stays in the terminal; the rest answer outright.
            var choices = s.Choices.Where(c => c.Id != "refine").ToList();
            if (s.Kind == "plan" && s.Review.Length > 0 && choices.Count > 0 && choices.Count <= room)
            {
                return choices.Select(c => new AnswerKey
                {
                    Label = c.Label,
                    Color = c.Id == "execute" ? "green" : "blue",
                    Choice = c.Id,
                }).ToList();
            }

            return Array.Empty<AnswerKey>();
        }

        public static void Shutdown() => TargetChanged = null;

        // Makes a session the target without bringing it forward.
        public static void Aim(SessionInfo s)
        {
            if (s != null && _target != s.Key)
            {
                _target = s.Key;
                TargetChanged?.Invoke(null, EventArgs.Empty);
            }
        }

        public static Boolean Focus(SessionInfo s)
        {
            if (s == null || !OrcaTerm.Focus(s))
            {
                return false;
            }

            Aim(s);
            return true;
        }

        // Answers whatever a session is blocked on.
        //
        // The state is re-read at the last moment and must still be the prompt the key was drawn
        // for, because a Return that arrives after the prompt has gone is a Return in the composer.
        public static Boolean Respond(SessionInfo s, AnswerKey answer)
        {
            var kind = s?.Kind;
            var review = s?.Review;
            s = SessionStore.Instance.Find(s?.Key);
            if (s == null || answer == null || s.State != "attention" || s.Kind != kind || s.Review != review)
            {
                PluginLog.Info("nothing to answer: that session is no longer waiting on that prompt");
                return false;
            }

            Aim(s);
            PluginLog.Info($"answering \"{answer.Label}\" to {s.Kind} in {s.Project}");
            var sent = answer.Choice.Length > 0 ? AnswerReview(s, answer.Choice) : SendKeys(s, answer.Keys);
            if (sent)
            {
                SessionStore.Instance.Poke();
            }

            return sent;
        }

        // omp answers a plan review exactly when asked by an extension, so the choice is left in the
        // session's inbox for deck/omp-keypad-deck.ts, which hands it to ctx.resolvePlanReview.
        private static Boolean AnswerReview(SessionInfo s, String choice)
        {
            try
            {
                Directory.CreateDirectory(DeckConfig.InboxDir);
                var file = Path.Combine(DeckConfig.InboxDir, s.Key + ".json");
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<String, String> { ["review"] = s.Review, ["choice"] = choice }));
                File.Move(tmp, file, true);
                return true;
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"plan answer not written: {ex.Message}");
                return false;
            }
        }

        // Keys for a session's terminal - straight to it inside Orca, through its app outside.
        private static Boolean SendKeys(SessionInfo s, String keys)
        {
            if (!s.InOrca)
            {
                if (!Focus(s))
                {
                    return false;
                }

                Thread.Sleep(FocusSettleMs);
            }

            return OrcaTerm.Raw(s, keys);
        }

        private static Boolean SendLine(SessionInfo s, String text)
        {
            if (!s.InOrca)
            {
                if (!Focus(s))
                {
                    return false;
                }

                Thread.Sleep(FocusSettleMs);
            }

            return OrcaTerm.Line(s, text);
        }

        // Which session a model switch should go to: the target, or the only one there is.
        public static SessionInfo ModelTarget
        {
            get
            {
                var target = Target;
                if (target != null)
                {
                    return target;
                }

                var all = SessionStore.Instance.All;
                return all.Count == 1 ? all[0] : null;
            }
        }

        // Why a slash command cannot be typed into a session right now, or null if it can. Mid-turn,
        // typed text is queued as a message; at a prompt, it lands in the dialog.
        public static String Busy(SessionInfo s) => s?.State switch
        {
            "busy" => "busy - wait",
            "attention" => "answer it first",
            _ => null,
        };

        // Types a slash command into one specific session and submits it.
        public static Boolean RunSlash(SessionInfo s, String command)
        {
            s = SessionStore.Instance.Find(s?.Key);
            if (s == null || String.IsNullOrWhiteSpace(command) || Busy(s) != null)
            {
                PluginLog.Info($"not sent: {command} ({s?.Project} is {s?.State})");
                return false;
            }

            Aim(s);
            return SendLine(s, command);
        }

        // The extension's /deck-model sets the model through omp itself (pi.setModel).
        public static Boolean SwitchModel(SessionInfo s, String model) =>
            !String.IsNullOrEmpty(model) && IsModelId(model) && RunSlash(s, $"/deck-model {model}");

        // Interrupts one specific session, wherever it is.
        public static Boolean Interrupt(SessionInfo s)
        {
            s = SessionStore.Instance.Find(s?.Key);
            return s != null && SendKeys(s, OrcaTerm.Escape);
        }

        // A configured command key, for the target session. Inside Orca it goes to that session's
        // terminal whatever is in front, so a home-page key is as safe as a page key. Outside Orca the
        // original rule holds: it types only into a terminal already in front, unless bringForward.
        public static Boolean Send(KeyDef key, Boolean bringForward)
        {
            if (key == null)
            {
                return false;
            }

            var target = Target;
            if (target == null)
            {
                PluginLog.Warning("Nothing sent: no session has been selected yet - press a session tile first.");
                return false;
            }

            if (target.InOrca)
            {
                if (bringForward)
                {
                    Focus(target);
                }

                return key.IsEscape ? OrcaTerm.Raw(target, OrcaTerm.Escape)
                    : key.Submit ? (key.Text.Trim().Length > 0 ? OrcaTerm.Line(target, key.Text) : OrcaTerm.Raw(target, OrcaTerm.Return))
                    : OrcaTerm.Raw(target, key.Text);
            }

            var front = AppWatcher.Instance.Front is { Length: > 0 } known ? known : TermInput.Frontmost();
            if (front != target.Bundle)
            {
                if (!bringForward)
                {
                    PluginLog.Warning($"Nothing sent: {target.Project}'s terminal is not in front.");
                    return false;
                }

                Focus(target);
                Thread.Sleep(FocusSettleMs);
            }

            var expected = target.Bundle;
            return key.IsEscape
                ? TermInput.SendEscape(expected)
                : TermInput.TypeText(expected, key.Text, key.Submit);
        }

        // "provider/id": typed into a terminal, so held to what a model id looks like.
        private static Boolean IsModelId(String value) =>
            value.Length <= 120 && System.Text.RegularExpressions.Regex.IsMatch(value, @"^[A-Za-z0-9][A-Za-z0-9._\-]*/[A-Za-z0-9][A-Za-z0-9._:\-\[\]/@]*$");
    }
}
