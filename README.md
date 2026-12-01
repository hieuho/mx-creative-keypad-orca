# mx-creative-keypad-orca

Every running [omp](https://github.com/can1357/oh-my-pi) session in an [Orca](https://orca.ai) terminal
shows up as a live tile on a **Logitech MX Creative Keypad**. From the keypad you can jump to a
session, answer its approvals, questions and plan reviews, switch its model (**Claude** or **Ollama**), and interrupt
it. When a session stops, your Mac plays two tones and an **MX Master 4** buzzes.

This is a fork of [mx-keypad-warp-claude-code](https://github.com/hshekhar-git/mx-keypad-warp-claude-code)
for an omp + Orca setup running Claude and Ollama models. The keypad side (tiles, animation, folders, tones, haptics, the
app switcher) is that project's work. This fork changes where session state comes from, how keys
reach a session, and which models you switch between.

| | Original | This fork |
|---|---|---|
| Agent | Claude Code, via shell hooks | **omp**, via an omp extension (`deck/omp-keypad-deck.ts`) |
| Terminal | Warp: pane focus, typing through System Events | **Orca**: `orca terminal switch` / `orca terminal send`, sent to the session's own terminal |
| Models | Claude models, plan usage, effort, permission mode | **Claude** and **Ollama** models (the ones omp offers in that session), plus context fill |

## Quick start

```sh
brew install dotnet            # .NET SDK; 10 or newer builds the net10.0 plugin
xcode-select --install         # Swift, for the app-switcher helper (skip if already installed)
./install.sh
```

Then, in **Logi Options+ → MX Creative Keypad**, drag the keys from **MX Keypad Orca omp** onto
the keypad. Start a **new** omp session in an Orca terminal. omp loads extensions when a session
starts, so sessions that were already running will not appear.

## How it works

```mermaid
flowchart LR
  subgraph omp["omp session (in an Orca terminal)"]
    ext["omp-keypad-deck.ts<br/>pi.on(...) events"]
  end
  ext -- "writes" --> state["~/.omp/deck/sessions/&lt;id&gt;.json"]
  state -- "watched by" --> plugin["OmpDeck plugin<br/>(Logi Plugin Service)"]
  plugin -- "orca terminal send / switch" --> omp
  plugin -- "plan answers" --> inbox["~/.omp/deck/inbox/&lt;id&gt;.json"]
  inbox -- "ctx.resolvePlanReview" --> ext
```

- **State.** The extension runs inside every omp session (subagents are skipped). It turns omp's
  events into one small JSON file per session: `input`, `agent_start`/`agent_end`,
  `tool_call`/`tool_result`, `tool_approval_requested`/`resolved` and
  `plan_review_requested`/`resolved`. The file also holds the session's Orca terminal handle
  (`ORCA_TERMINAL_HANDLE`), its current model, every model it can switch to, and how full its
  context is (`ctx.getContextUsage()`).
- **Keys.** The plugin sends keys with `orca terminal send --terminal <handle>`, which writes them
  straight into that one session's terminal. It does not matter which app is in front, and no
  Accessibility permission is needed.
- **Plan reviews.** omp lets an extension answer a plan review directly, so the plugin leaves the
  choice in an inbox file. The session's extension picks it up and calls `ctx.resolvePlanReview`.
- **Models.** The extension adds a `/deck-model <provider/id>` command, which switches models with
  `pi.setModel` (the same way Orca's own `/orca-model` does). The keypad sends that command.

No network connections and no credentials are involved. The extension only writes files, and the
plugin only reads them and runs `orca` and `open`.

## What the keys send

| Action | Sent to the session's Orca terminal | Why |
|---|---|---|
| **Allow** an approval | Ctrl+Q (`\x11`) | omp's `app.approval.approve` key |
| **Deny** an approval, **hold** a tile to interrupt | Escape (`\x1b`) | omp denies the approval, or stops the turn |
| Pick option *i* of a one-question form | ↓ pressed *i* times, then Return | omp's form opens on its first option, and Return submits a form with only one question |
| Plan review choice | an inbox file, no keystrokes | `ctx.resolvePlanReview(reviewId, choice)` |
| Model | `/deck-model <provider>/<id>` + Return (`anthropic/claude-sonnet-4-5`, `ollama/qwen3.8:27b`) | `pi.setModel` |
| Command keys, **Send to omp** | the text, plus Return if `submit` is on | |

Each answer key reads the session's file again just before sending. If the prompt it was drawn for
has already gone, it sends nothing.

## The main page

```
┌──────────────┬──────────────┬──────────────┐
│   OVERVIEW   │     NEXT     │    slot 1    │
│ 1 needs you  │   web-app    │  live tile   │
├──────────────┼──────────────┼──────────────┤
│    slot 2    │    slot 3    │    slot 4    │
├──────────────┼──────────────┼──────────────┤
│   Sessions   │    Allow     │    Model     │
│   (folder)   │  bash: rm …  │  qwen3.8:27b │
└──────────────┴──────────────┴──────────────┘
```

| Key | Shows | Press |
|---|---|---|
| **Overview** | every session as a square in its state's colour, under the most urgent headline: `1 needs you` → `2 errored` → `2 your turn` → `3 working` | steps through the sessions that need you, most urgent first |
| **Next** | the one session that most needs you, as a full tile: the command it wants to run, the question it asked, or the plan title | jumps to it in Orca |
| **Session slot 1–8** | your sessions, oldest first; a session keeps its slot as long as it runs | jumps to its Orca terminal and makes it the session the keys act on. **Hold** to interrupt it |
| **Allow** / **Deny** | the oldest open approval, written out: tool, command, project | allows / denies it. **Hold** to go and look first |
| **Model** | the target session's model and how full its context is | tap to step through models; the switch is sent 1.5 s after your last tap |
| **Models** (folder) | every model, with the one in use marked | switches to that model |
| **Needs me**, **Working** | counts | step through the sessions they count |
| **Apps**, **Open App** | the app switcher; Orca is pinned first | switch app |
| **Commands → …**, **Send to omp** | keys from `config.json`, or a text you set in Options+ | sends it to the target session |

The keys act on the **target session**: the one you last pressed or jumped to. If only one session
is running, it is always the target. (Orca has no command that reports which pane you are looking
at, so the keypad cannot tell on its own.)

## A session's page (inside **Sessions**)

```
┌───────────┬───────────┬───────────┐
│ ‹ sessions│  the tile │  32% ctx  │
├───────────┼───────────┼───────────┤
│   model   │ command 4 │ command 5 │
├───────────┼───────────┼───────────┤
│    esc    │ /compact  │   /todo   │   ← the decision row
└───────────┴───────────┴───────────┘
```

While the session is blocked, the decision row shows the answers instead:

- **allow / deny** for an approval
- the **actual option labels** for a form with one radio question
- the **choice labels** for a plan review (approve and execute, refine, keep, …)

Four to six answers take up the middle row as well. Forms with more than one field, checkboxes or
text fields show their question, but you answer them in the terminal.

`‹ sessions` keeps an eye on the other sessions. It blinks red with a name when another session is
blocked, turns green when others have finished, and shows one dot per other session in its state's
colour. **Hold** it to go straight to whichever session needs you most.

## Tiles

| Colour | State | From omp event |
|---|---|---|
| coral | **busy**: the running tool and turn time | `input`, `agent_start`, `tool_call` |
| red, blinking | **attention**: an approval, a question (`asks you`), a plan (`plan ready`) | `tool_approval_requested`, `tool_call` for `ask`, `plan_review_requested` |
| green | **done**, with how long ago and a short model tag (`done 2:10 · Opus 4.5`, `done 2:10 · qwen3.8`) | `agent_end` |
| purple | **error**: the turn died (provider error: Claude overloaded or rate-limited, a model that failed to load) | `agent_end`, where the last assistant message has `stopReason: "error"` |
| grey | **idle** | `session_start` |

The bar along the top shows context fill and turns yellow past 80%. Animation, the tones and the
MX Master 4 haptics (*omp needs you*, *omp finished*, *omp errored*) work as in the original. Tune
them under `beep` and `haptics` in `~/.omp/deck/config.json`. A session whose omp process dies in
the middle of a turn is removed from the deck and plays the tone for `gone`.

## Configuration

`~/.omp/deck/config.json` (copied from [`config.example.json`](config.example.json) by the
installer; it is re-read within a second of being saved):

- `models`: leave empty to get every model omp offers in that session. Claude models come first,
  cut down to the newest of each family (Opus, Sonnet, Haiku, …) plus any a session is on, and an
  alias and its dated snapshot share one key. The rest follow in omp's own order, 16 keys at most.
  Or list `{ "id": "anthropic/claude-sonnet-4-5", "color": "amber" }` or
  `{ "id": "ollama/qwen3.8:27b", "label": "Qwen 27B", "color": "violet" }` entries to choose which
  models appear, in what order, and how they look. A Claude id reads as its model name
  (`Sonnet 4.5`) unless you give it a `label`.
- `keys`: the command keys (`esc`, `/compact`, `/todo`, …).
- `beep`, `haptics`, `style`, `showContext`, `apps`, `sessions.focusOnOpen`: as in the original.

## Install details

`install.sh` does four things, and stops at the first one that fails:

1. **Checks prerequisites:** macOS, Logi Plugin Service 6.4 or newer, the .NET SDK, swiftc, the
   Orca CLI, omp, and whether Ollama answers (optional when you only use Claude).
2. **Builds** `OmpDeckPlugin.dll` and the `deck-apps` helper, and links the build folder into Logi
   Plugin Service.
3. **Installs the extension** at `~/.omp/agent/extensions/omp-keypad-deck.ts`. If a different copy
   is already there, it is kept as `.bak`. Also seeds `~/.omp/deck/config.json` if there is none.
4. **Loads the plugin** and waits until the service's log confirms it is running.

`./install.sh --check` only reports what is missing. `./install.sh --uninstall` removes the
extension and the plugin link, and leaves `~/.omp/deck` alone.

**Keep the folder where it is.** The plugin runs from this checkout. If you move it, run
`./install.sh` again.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| No tile for a session | omp loads extensions at start, so restart that session. Check that `~/.omp/deck/sessions/` gets a file. |
| Allow and Deny never light up | With omp's default `tools.approvalMode: yolo` nothing asks for approval. Use `always-ask` or `write` (or `--approval-mode always-ask`) to get approval prompts. |
| Jump or keys do nothing | The session is not in an Orca terminal (`term: "other"` in its file). It only gets app-level focus, and keys go through System Events, which needs Accessibility for Logi Plugin Service. |
| Model switch says `busy - wait` | Model switches are refused while a turn is running or a prompt is waiting. Wait until the session is idle or done. |
| No Claude models on the Model key | omp only offers models it is signed in to. Sign in to Anthropic in omp (`/login`), then start a new session. |
| Plugin log | `~/Library/Application Support/Logi/LogiPluginService/Logs/plugin_logs/OmpDeck.log` |

Render every tile to PNG without a keypad (after building):

```sh
dotnet fsi tools/preview.fsx preview                       # every kind of tile
dotnet fsi tools/preview.fsx preview ~/.omp/deck/sessions/<id>.json   # plus a live session
```

## License

MIT. Keypad layer © the original
[mx-keypad-warp-claude-code](https://github.com/hshekhar-git/mx-keypad-warp-claude-code) authors.
