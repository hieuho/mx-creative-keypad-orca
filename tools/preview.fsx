// dotnet fsi tools/preview.fsx <outdir> — renders every kind of tile to PNG without a keypad.
// Build first (Debug or Release): dotnet build plugin/src/OmpDeckPlugin.csproj -p:NoPluginLink=true
// With a third argument - a session file from ~/.omp/deck/sessions - it also renders that session.
#r "/Applications/Utilities/LogiPluginService.app/Contents/MonoBundle/.xamarin/osx-arm64/SkiaSharp.dll"
#r "/Applications/Utilities/LogiPluginService.app/Contents/MonoBundle/PluginApi.dll"
#r "../plugin/bin/Release/bin/OmpDeckPlugin.dll"
open System
open System.IO
open Loupedeck
open Loupedeck.OmpDeckPlugin

let out = if fsi.CommandLineArgs.Length > 1 then fsi.CommandLineArgs.[1] else "preview"
Directory.CreateDirectory out |> ignore
let now = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
let size = PluginImageSize.Width116
TileRenderer.IconDir <- Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "plugin", "src", "package", "actionicons"))
let save (name: string) (img: BitmapImage) = File.WriteAllBytes(Path.Combine(out, name + ".png"), img.ToArray())

let mk state kind tool detail fill =
    SessionInfo(Key = "k", Project = "web-app", Branch = "main", State = state, Kind = kind,
                Tool = tool, Detail = detail, Since = now - 312L, TurnSince = now - 151L,
                Prompt = "fix the login redirect loop", Model = "ollama/qwen3.8:27b",
                OrcaTerminal = "term_preview",
                ContextTokens = int64 (fill * 262144.0), ContextWindow = 262144L)

save "busy" (TileRenderer.Session(mk "busy" "" "bash" "npm test" 0.42, false, false, size, 3))
save "busy-selected" (TileRenderer.Session(mk "busy" "" "" "" 0.86, true, true, size, 6))
save "attention" (TileRenderer.Session(mk "attention" "permission" "bash" "rm -rf node_modules && npm install --legacy-peer-deps" 0.3, false, false, size, 0))
save "done" (TileRenderer.Session(mk "done" "" "" "" 0.64, false, false, size, 0))
save "idle" (TileRenderer.Session(mk "idle" "" "" "" -1.0, false, false, size, 0))
save "error" (TileRenderer.Session(mk "error" "" "" "" 0.95, false, false, size, 0))
save "needsme" (TileRenderer.Tally(2, "Needs me", "attention", 0, size))
save "working" (TileRenderer.Tally(3, "Working", "busy", 0, size))
save "allow" (TileRenderer.Allow(mk "attention" "permission" "bash" "git push origin main --force-with-lease" 0.3, 2, size, 0))
save "deny" (TileRenderer.Allow(mk "attention" "permission" "bash" "git push origin main --force-with-lease" 0.3, 1, size, 0, "deny"))
save "allow-none" (TileRenderer.Allow(null, 0, size, 0))
save "deny-none" (TileRenderer.Allow(null, 0, size, 0, "deny"))
save "key-allow" (TileRenderer.Command("allow", "green", false, size))
save "key-deny" (TileRenderer.Command("deny", "red", false, size))
save "key-compact" (TileRenderer.Command("/compact", null, false, size))
save "key-option" (TileRenderer.Command("2 Supabase Auth with RLS", "coral", false, size))
save "key-execute" (TileRenderer.Command("Approve and execute", "green", false, size))
let q = SessionInfo(Key = "q", Project = "web-app", State = "attention", Kind = "question", Since = now, Question = "Which auth provider should we use?", Options = [| "Clerk"; "Supabase Auth"; "Auth0" |], Answerable = true, Model = "ollama/qwen3.8:27b")
save "question" (TileRenderer.Session(q, true, false, size, 0))
let p = SessionInfo(Key = "p", Project = "web-app", State = "attention", Kind = "plan", Since = now, Question = "Plan: keypad deck for omp", Review = "r1", Model = "ollama/qwen3.8:27b")
save "plan" (TileRenderer.Session(p, false, false, size, 0))
let all = [ mk "busy" "" "bash" "npm test" 0.4; q; p; mk "done" "" "" "" 0.5 ] |> ResizeArray
save "overview" (TileRenderer.Overview(all, "q", size, 0))
save "info" (TileRenderer.Info(mk "done" "" "" "" 0.64, size))
save "model" (TileRenderer.Model("web-app", "qwen3.8:27b", "model · ctx 42%", "violet", false, false, size))
save "model-choice" (TileRenderer.ModelChoice(ModelDef(Id = "ollama/gemma4:latest", Label = "gemma4:latest", Color = "green"), true, false, size))
let claude = SessionInfo(Key = "c", Project = "web-app", State = "done", Since = now - 130L, Model = "anthropic/claude-sonnet-4-5-20250929",
                         ContextTokens = 84000L, ContextWindow = 200000L)
save "done-claude" (TileRenderer.Session(claude, false, false, size, 0))
save "model-claude" (TileRenderer.Model("web-app", claude.ModelName, "model · ctx 42%", "coral", false, false, size))
save "back" (TileRenderer.Back(all, false, size, 0))

if fsi.CommandLineArgs.Length > 2 then
    let file = fsi.CommandLineArgs.[2]
    use doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText file)
    let live = SessionStore.Parse(doc.RootElement, Path.GetFileNameWithoutExtension file)
    save "live" (TileRenderer.Session(live, false, false, size, 0))
    printfn "live: %s %s %s %s model=%s ctx=%.2f orca=%s" live.Project live.State live.Kind live.Question live.Model live.ContextFill live.OrcaTerminal
printfn "ok"
