namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    // A session's terminal: bringing it forward and sending it keys.
    //
    // A session running in an Orca terminal carries that terminal's handle, so both go to exactly
    // that terminal through the orca CLI - whatever app is in front, and with no Accessibility
    // permission involved. Keys are written to its PTY byte for byte, so control bytes (Ctrl+Q,
    // Escape, arrows) reach omp as they would from the keyboard. Arguments travel as a list, never
    // through a shell, so nothing a session wrote can run as code.
    //
    // A session outside Orca gets what the original plugin offered other terminals: its app is
    // brought forward by bundle id, and keys are typed through System Events into that app only.
    public static class OrcaTerm
    {
        // omp's keys (docs/keybindings.md): Ctrl+Q approves a pending tool, Escape denies it or
        // interrupts a turn, arrows move through a form or picker, Return submits.
        public const String Approve = "\u0011";
        public const String Escape = "\u001b";
        public const String Down = "\u001b[B";
        public const String Return = "\r";

        private const Int32 TimeoutMs = 8000;

        private static String _cli;

        // Where the orca CLI is: $ORCA_CLI_COMMAND, the app bundle, or the PATH.
        public static String Cli
        {
            get
            {
                if (_cli != null)
                {
                    return _cli;
                }

                var candidates = new[]
                {
                    Environment.GetEnvironmentVariable("ORCA_CLI_COMMAND") ?? "",
                    "/Applications/Orca.app/Contents/Resources/bin/orca",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "Orca.app", "Contents", "Resources", "bin", "orca"),
                    "/opt/homebrew/bin/orca",
                    "/usr/local/bin/orca",
                };
                _cli = candidates.FirstOrDefault(p => p.Length > 0 && File.Exists(p)) ?? "";
                if (_cli.Length == 0)
                {
                    PluginLog.Warning("the orca CLI was not found - install Orca, or set ORCA_CLI_COMMAND");
                }

                return _cli;
            }
        }

        public static Boolean Focus(SessionInfo s)
        {
            if (s == null)
            {
                return false;
            }

            if (s.InOrca && IsHandle(s.OrcaTerminal))
            {
                PluginLog.Info($"to Orca terminal {s.OrcaTerminal} ({s.Project})");
                var switched = Orca("terminal", "switch", "--terminal", s.OrcaTerminal, "--json");
                Shell.Start("/usr/bin/open", "-b", "com.stablyai.orca");
                return switched;
            }

            if (IsBundleId(s.Bundle))
            {
                PluginLog.Info($"to app {s.Bundle} ({s.Project})");
                return Shell.Start("/usr/bin/open", "-b", s.Bundle);
            }

            PluginLog.Warning($"session {s.Key} has neither an Orca terminal nor an app to go to");
            return false;
        }

        // Bytes exactly as given: keys, not a message.
        public static Boolean Raw(SessionInfo s, String bytes)
        {
            if (s == null || String.IsNullOrEmpty(bytes))
            {
                return false;
            }

            if (s.InOrca && IsHandle(s.OrcaTerminal))
            {
                var sent = Orca("terminal", "send", "--terminal", s.OrcaTerminal, "--text", bytes, "--json");
                PluginLog.Info($"{(sent ? "sent" : "NOT sent")} {Describe(bytes)} to {s.Project}");
                return sent;
            }

            // Outside Orca the only keys System Events is asked for are the ones omp's prompts need.
            return bytes switch
            {
                Escape => TermInput.SendEscape(s.Bundle),
                Approve => TermInput.SendControl(s.Bundle, "q"),
                _ => TermInput.SendKeys(s.Bundle, bytes),
            };
        }

        // A line of text and Return: a message or a slash command.
        public static Boolean Line(SessionInfo s, String text)
        {
            if (s == null || String.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            if (s.InOrca && IsHandle(s.OrcaTerminal))
            {
                var sent = Orca("terminal", "send", "--terminal", s.OrcaTerminal, "--text", text, "--enter", "--json");
                PluginLog.Info($"{(sent ? "sent" : "NOT sent")} \"{text}\" to {s.Project}");
                return sent;
            }

            return TermInput.TypeText(s.Bundle, text, true);
        }

        private static Boolean Orca(params String[] args)
        {
            var cli = Cli;
            if (cli.Length == 0)
            {
                return false;
            }

            var run = Shell.Run(cli, TimeoutMs, args);
            var ok = run.Ok;
            try
            {
                using var doc = JsonDocument.Parse(run.Output);
                if (doc.RootElement.TryGetProperty("ok", out var v))
                {
                    ok = v.ValueKind == JsonValueKind.True;
                }

                if (!ok && doc.RootElement.TryGetProperty("error", out var err))
                {
                    PluginLog.Warning($"orca {args[0]} {args[1]}: {err}");
                }
            }
            catch (Exception)
            {
                if (!ok)
                {
                    PluginLog.Warning($"orca {args[0]} {args[1]} failed: {(run.Error.Length > 0 ? run.Error : run.Output).Trim()}");
                }
            }

            return ok;
        }

        private static String Describe(String bytes) => bytes switch
        {
            Approve => "Ctrl+Q",
            Escape => "Escape",
            Return => "Return",
            _ => $"{bytes.Length} key byte(s)",
        };

        // Read from a file and on its way to a command line: it has to look like what it claims to be.
        private static Boolean IsHandle(String value) =>
            value is { Length: > 5 and <= 80 }
            && value.StartsWith("term_", StringComparison.Ordinal)
            && value.All(c => Char.IsLetterOrDigit(c) || c is '-' or '_');

        private static Boolean IsBundleId(String value) =>
            value is { Length: >= 3 and <= 150 }
            && Char.IsLetterOrDigit(value[0])
            && value.All(c => Char.IsLetterOrDigit(c) || c is '.' or '-' or '_');
    }
}
