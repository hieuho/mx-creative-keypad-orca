// omp-keypad-deck: publishes omp session state for the MX Creative Keypad plugin (schema 3).
// Single file, Node builtins only. Every handler is wrapped and never throws or returns a value.

const fs = require('fs')
const path = require('path')
const os = require('os')
const { execFileSync } = require('child_process')

const ROOT = path.join(os.homedir(), '.omp', 'deck')
const SESSIONS_DIR = path.join(ROOT, 'sessions')
const INBOX_DIR = path.join(ROOT, 'inbox')
const DEBOUNCE_MS = 100
const POLL_MS = 500

type Choice = { id: string; label: string }

function now(): number {
  return Math.floor(Date.now() / 1000)
}

function collapse(value: unknown, max: number): string {
  if (typeof value !== 'string') return ''
  const s = value.replace(/\s+/g, ' ').trim()
  return s.length > max ? s.slice(0, max - 1) + '…' : s
}

function decodeEntities(s: string): string {
  return s
    .replace(/&#x([0-9a-f]+);/gi, (_m, h) => String.fromCodePoint(parseInt(h, 16)))
    .replace(/&#(\d+);/g, (_m, d) => String.fromCodePoint(parseInt(d, 10)))
    .replace(/&quot;/g, '"')
    .replace(/&apos;|&#39;/g, "'")
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&nbsp;/g, ' ')
    .replace(/&amp;/g, '&')
}

function stripTags(s: string): string {
  return decodeEntities(s.replace(/<[^>]*>/g, ' ')).replace(/\s+/g, ' ').trim()
}

function attr(tag: string, name: string): string | undefined {
  const m = tag.match(new RegExp('\\s' + name + '\\s*=\\s*(?:"([^"]*)"|\'([^\']*)\'|([^\\s>]+))', 'i'))
  if (!m) return undefined
  return decodeEntities(m[1] ?? m[2] ?? m[3] ?? '')
}

// Ask forms: answerable only for exactly one named control that is a radio group (model.sole => Enter submits).
function parseAsk(html: unknown): { question: string; options: string[]; answerable: boolean } {
  const src = typeof html === 'string' ? html : ''
  let question = ''
  const legend = src.match(/<legend\b[^>]*>([\s\S]*?)<\/legend>/i)
  if (legend) question = stripTags(legend[1])
  if (!question) {
    const block = src.match(/<(p|label|h[1-6]|div|span)\b[^>]*>([\s\S]*?)<\/\1>/i)
    if (block) question = stripTags(block[2])
  }
  if (!question) {
    const inner = src.replace(/<(input|select|textarea|button)\b[\s\S]*?(<\/\1>|>)/gi, ' ')
    question = stripTags(inner)
  }
  question = collapse(question, 200) || 'asks you'

  const names: string[] = []
  const types = new Map<string, Set<string>>()
  const radios = new Map<string, string[]>()
  const re = /<(input|select|textarea)\b[^>]*>/gi
  let m: RegExpExecArray | null
  while ((m = re.exec(src)) !== null) {
    const tag = m[0]
    const name = attr(tag, 'name')
    if (!name) continue
    const kind = m[1].toLowerCase() === 'input' ? (attr(tag, 'type') || 'text').toLowerCase() : m[1].toLowerCase()
    if (kind === 'submit' || kind === 'button' || kind === 'reset' || kind === 'hidden') continue
    if (!types.has(name)) {
      names.push(name)
      types.set(name, new Set())
    }
    types.get(name)!.add(kind)
    if (kind === 'radio') {
      const list = radios.get(name) ?? []
      list.push(attr(tag, 'value') ?? 'on')
      radios.set(name, list)
    }
  }
  const first = names[0]
  const options = first !== undefined ? radios.get(first) ?? [] : []
  const kinds = first !== undefined ? types.get(first)! : undefined
  const answerable = names.length === 1 && kinds !== undefined && kinds.size === 1 && kinds.has('radio') && options.length > 0
  return { question, options, answerable }
}

function lastAssistant(messages: unknown): any {
  if (!Array.isArray(messages)) return undefined
  for (let i = messages.length - 1; i >= 0; i--) {
    const msg = messages[i]
    if (msg && typeof msg === 'object' && (msg as any).role === 'assistant') return msg
  }
  return undefined
}

function modeString(state: any): string {
  if (!state || typeof state !== 'object') return ''
  const parts: string[] = []
  for (const key of ['plan', 'vibe', 'goal', 'loop']) {
    const status = state[key]?.status
    if (status === 'active') parts.push(key)
    else if (status === 'paused') parts.push(key + ':paused')
  }
  return parts.join('+')
}

function ensureDir(dir: string): void {
  fs.mkdirSync(dir, { recursive: true, mode: 0o700 })
}

function isSub(ctx: any): boolean {
  if (ctx?.agentKind === 'sub' || ctx?.agent?.kind === 'sub') return true
  try {
    const header = ctx?.sessionManager?.getHeader?.()
    if (typeof header?.parentSession === 'string' && header.parentSession) return true
  } catch {}
  return false
}

export default function (pi: any): void {
  let ctxRef: any = null
  let key = ''
  const writtenKeys = new Set<string>()

  // Session state
  let started = 0
  let state = 'idle'
  let since = now()
  let kind = ''
  let tool = ''
  let detail = ''
  let question = ''
  let options: string[] = []
  let answerable = false
  let review = ''
  let choices: Choice[] = []
  let turns = 0
  let prompt = ''
  let turnSince = 0
  let mode = ''
  let pendingApproval = ''
  let pendingAsk = ''
  const args = new Map<string, string>()

  // Git cache
  let branch = ''
  let project = ''
  let gitCwd: string | null = null

  let writeTimer: NodeJS.Timeout | null = null
  let pollTimer: NodeJS.Timeout | null = null
  let agentEndTimer: NodeJS.Timeout | null = null

  function refreshGit(cwd: string): void {
    gitCwd = cwd
    branch = ''
    project = path.basename(cwd || '')
    try {
      const out = String(execFileSync('git', ['-C', cwd, 'rev-parse', '--show-toplevel', '--abbrev-ref', 'HEAD'], {
        timeout: 1500,
        stdio: ['ignore', 'pipe', 'ignore'],
        encoding: 'utf8'
      }))
      const lines = out.split('\n').map((l) => l.trim()).filter(Boolean)
      if (lines[0]) project = path.basename(lines[0])
      if (lines[1]) branch = lines[1]
    } catch {}
  }

  function owns(ctx: any): boolean {
    if (!ctx || ctx.hasUI === false || isSub(ctx)) return false
    let id = ''
    try {
      id = String(ctx.sessionManager?.getSessionId?.() ?? '')
    } catch {}
    if (!id) return false
    key = id
    ctxRef = ctx
    return true
  }

  function setState(next: string): void {
    if (next !== state) {
      state = next
      since = now()
    }
  }

  function clearPrompts(): void {
    kind = ''
    question = ''
    options = []
    answerable = false
    review = ''
    choices = []
    pendingApproval = ''
    pendingAsk = ''
    stopPoller()
  }

  function hasPrompt(): boolean {
    return pendingApproval !== '' || pendingAsk !== '' || review !== ''
  }

  function fileFor(k: string): string {
    return path.join(SESSIONS_DIR, k + '.json')
  }

  function snapshot(): Record<string, unknown> {
    const ctx = ctxRef
    const cwd = String(ctx?.cwd ?? process.cwd())
    if (gitCwd !== cwd) refreshGit(cwd)
    let model = ''
    let models: string[] = []
    let context = { tokens: 0, window: 0, percent: 0 }
    try {
      if (ctx?.model) model = ctx.model.provider + '/' + ctx.model.id
    } catch {}
    try {
      let list: any = ctx?.modelRegistry?.getAvailable?.()
      if (!Array.isArray(list)) list = ctx?.models?.list?.()
      if (Array.isArray(list)) models = list.filter((m: any) => m && m.provider && m.id).map((m: any) => m.provider + '/' + m.id)
    } catch {}
    try {
      const usage = ctx?.getContextUsage?.()
      if (usage) {
        context = {
          tokens: Number(usage.tokens) || 0,
          window: Number(usage.contextWindow) || 0,
          percent: Number(usage.percent) || 0
        }
      }
    } catch {}
    const orcaTerminal = process.env.ORCA_TERMINAL_HANDLE || ''
    return {
      schema: 3,
      key,
      pid: process.pid,
      cwd,
      project,
      branch,
      term: orcaTerminal ? 'orca' : 'other',
      orca_terminal: orcaTerminal,
      bundle: process.env.__CFBundleIdentifier || '',
      model,
      models,
      context,
      mode,
      state,
      kind,
      tool,
      detail,
      question,
      options,
      answerable,
      review,
      choices,
      turns,
      prompt,
      started,
      since,
      turn_since: turnSince,
      ts: now()
    }
  }

  function writeNow(): void {
    writeTimer = null
    if (!key) return
    try {
      ensureDir(SESSIONS_DIR)
      const file = fileFor(key)
      const tmp = file + '.tmp.' + process.pid
      fs.writeFileSync(tmp, JSON.stringify(snapshot()), { mode: 0o600 })
      fs.renameSync(tmp, file)
      writtenKeys.add(key)
    } catch {}
  }

  function scheduleWrite(): void {
    if (writeTimer !== null) return
    writeTimer = setTimeout(() => {
      try {
        writeNow()
      } catch {}
    }, DEBOUNCE_MS)
    if (typeof writeTimer.unref === 'function') writeTimer.unref()
  }

  function removeFile(k: string): void {
    try {
      fs.unlinkSync(fileFor(k))
    } catch {}
    writtenKeys.delete(k)
  }

  function stopPoller(): void {
    clearInterval(pollTimer ?? undefined)
    pollTimer = null
  }

  function pollInbox(): void {
    if (!review || !key) {
      stopPoller()
      return
    }
    const file = path.join(INBOX_DIR, key + '.json')
    let raw: string
    try {
      raw = fs.readFileSync(file, 'utf8')
    } catch {
      return
    }
    let msg: any
    try {
      msg = JSON.parse(raw)
    } catch {
      return
    }
    if (!msg || msg.review !== review || typeof msg.choice !== 'string') return
    try {
      fs.unlinkSync(file)
    } catch {}
    try {
      ctxRef?.resolvePlanReview?.(review, msg.choice)
    } catch {}
  }

  function startPoller(): void {
    stopPoller()
    try {
      ensureDir(INBOX_DIR)
    } catch {}
    pollTimer = setInterval(() => {
      try {
        pollInbox()
      } catch {}
    }, POLL_MS)
    if (typeof pollTimer.unref === 'function') pollTimer.unref()
  }

  function clearAgentEnd(): void {
    clearTimeout(agentEndTimer ?? undefined)
    agentEndTimer = null
  }

  function on(name: string, handler: (event: any, ctx: any) => void): void {
    pi.on(name, (event: any, ctx: any) => {
      try {
        if (!owns(ctx)) return
        handler(event, ctx)
      } catch {}
    })
  }

  on('session_start', () => {
    started = now()
    setState('idle')
    scheduleWrite()
  })

  on('input', (event, ctx) => {
    if (event?.source !== 'interactive' && event?.source !== 'rpc') return
    // A slash command is not a turn: /deck-model, /todo and the like never reach agent_end. One that
    // does start a turn (a skill, a prompt template) is caught by agent_start below.
    if (String(event?.text ?? '').trimStart().startsWith('/')) return
    clearAgentEnd()
    refreshGit(String(ctx?.cwd ?? process.cwd()))
    turns++
    prompt = collapse(event?.text, 140)
    turnSince = now()
    clearPrompts()
    tool = ''
    detail = ''
    setState('busy')
    scheduleWrite()
  })

  on('agent_start', () => {
    clearAgentEnd()
    if (state !== 'busy' && !hasPrompt()) turnSince = now()
    if (!hasPrompt()) setState('busy')
    scheduleWrite()
  })

  // Nothing to change, only fresher numbers: the model in use and how full its context is.
  on('turn_end', () => scheduleWrite())
  on('model_select', () => scheduleWrite())

  on('auto_compaction_start', () => {
    tool = 'compact'
    detail = ''
    if (!hasPrompt()) setState('busy')
    scheduleWrite()
  })

  on('tool_call', (event) => {
    const input = event?.input && typeof event.input === 'object' ? event.input : {}
    if (event?.toolName === 'ask') {
      const parsed = parseAsk(input.html)
      pendingAsk = String(event?.toolCallId ?? '')
      kind = 'question'
      tool = 'ask'
      detail = ''
      question = parsed.question
      options = parsed.options
      answerable = parsed.answerable
      setState('attention')
      scheduleWrite()
      return
    }
    tool = String(event?.toolName ?? '')
    detail = ''
    for (const field of ['command', 'file_path', 'path', 'pattern', 'url', 'query', 'description', 'prompt']) {
      const v = collapse(input[field], 160)
      if (v) {
        detail = v
        break
      }
    }
    if (event?.toolCallId) args.set(String(event.toolCallId), detail)
    if (!hasPrompt()) setState('busy')
    scheduleWrite()
  })

  on('tool_approval_requested', (event) => {
    pendingApproval = String(event?.toolCallId ?? '')
    kind = 'permission'
    tool = String(event?.toolName ?? '')
    detail = args.get(pendingApproval) ?? ''
    setState('attention')
    scheduleWrite()
  })

  on('tool_approval_resolved', (event) => {
    if (!pendingApproval || String(event?.toolCallId ?? '') !== pendingApproval) return
    pendingApproval = ''
    if (kind === 'permission') kind = ''
    if (!hasPrompt()) setState('busy')
    scheduleWrite()
  })

  on('tool_result', (event) => {
    const id = String(event?.toolCallId ?? '')
    if (id) args.delete(id)
    if (pendingAsk && id === pendingAsk) {
      pendingAsk = ''
      if (kind === 'question') kind = ''
      question = ''
      options = []
      answerable = false
      if (!hasPrompt()) setState('busy')
    }
    scheduleWrite()
  })

  on('plan_review_requested', (event) => {
    review = String(event?.reviewId ?? '')
    kind = 'plan'
    question = collapse(event?.title, 200)
    options = []
    answerable = false
    choices = Array.isArray(event?.options)
      ? event.options.filter((o: any) => o && !o.disabled).map((o: any) => ({ id: String(o.id), label: String(o.label ?? o.id) }))
      : []
    setState('attention')
    if (review) startPoller()
    scheduleWrite()
  })

  on('plan_review_resolved', (event) => {
    if (review && event?.reviewId && String(event.reviewId) !== review) return
    stopPoller()
    review = ''
    choices = []
    question = ''
    if (kind === 'plan') kind = ''
    if (!hasPrompt()) setState('busy')
    scheduleWrite()
  })

  on('mode_changed', (event) => {
    mode = modeString(event?.state)
    scheduleWrite()
  })

  on('agent_end', (event, ctx) => {
    clearAgentEnd()
    if (event?.willContinue === true) {
      if (!hasPrompt()) setState('busy')
      scheduleWrite()
      return
    }
    // Only omp's own word counts as an error: the final assistant message stopped on one.
    const last = lastAssistant(event?.messages)
    const errored = !!last && (last.stopReason === 'error' || (typeof last.errorMessage === 'string' && last.errorMessage !== ''))
    const finish = (): void => {
      clearAgentEnd()
      // A plan review opens as the turn ends; it is still waiting on you, so it stays on the tile.
      if (review) {
        setState('attention')
        scheduleWrite()
        return
      }
      clearPrompts()
      setState(errored ? 'error' : 'done')
      scheduleWrite()
    }
    if (typeof ctx?.isIdle !== 'function') {
      finish()
      return
    }
    // Same approach as Orca's pendingAgentEndCheck: settle only once the session is really idle.
    let delay = 50
    const check = (): void => {
      agentEndTimer = null
      try {
        if (review || ctx.isIdle()) {
          finish()
          return
        }
      } catch {
        return
      }
      if (!hasPrompt()) setState('busy')
      scheduleWrite()
      agentEndTimer = setTimeout(check, delay)
      if (typeof agentEndTimer.unref === 'function') agentEndTimer.unref()
      delay = Math.min(delay * 2, 2000)
    }
    agentEndTimer = setTimeout(check, 0)
    if (typeof agentEndTimer.unref === 'function') agentEndTimer.unref()
  })

  const onSessionChange = (): void => {
    for (const k of Array.from(writtenKeys)) if (k !== key) removeFile(k)
    clearAgentEnd()
    clearPrompts()
    args.clear()
    tool = ''
    detail = ''
    gitCwd = null
    if (!started) started = now()
    setState('idle')
    scheduleWrite()
  }
  on('session_switch', onSessionChange)
  on('session_branch', onSessionChange)

  pi.on('session_shutdown', (_event: any, ctx: any) => {
    try {
      clearAgentEnd()
      stopPoller()
      clearTimeout(writeTimer ?? undefined)
      writeTimer = null
      if (ctx && !isSub(ctx) && ctx.hasUI !== false) {
        try {
          const id = String(ctx.sessionManager?.getSessionId?.() ?? '')
          if (id) key = id
        } catch {}
      }
      if (key && (writtenKeys.has(key) || ctxRef)) removeFile(key)
      for (const k of Array.from(writtenKeys)) removeFile(k)
    } catch {}
  })

  if (typeof pi.registerCommand === 'function') {
    pi.registerCommand('deck-model', {
      description: 'Switch model (provider/id) from the MX Keypad',
      handler: async (selector: string, ctx: any) => {
        try {
          const wanted = String(selector ?? '').trim()
          const list = ctx?.modelRegistry?.getAvailable?.()
          const model = Array.isArray(list) ? list.find((m: any) => m && m.provider + '/' + m.id === wanted) : undefined
          if (!model) {
            ctx?.ui?.notify?.('deck-model: model not available: ' + wanted, 'error')
          } else if (typeof pi.setModel !== 'function' || !(await pi.setModel(model))) {
            ctx?.ui?.notify?.('deck-model: could not switch to ' + wanted, 'error')
          }
          // The switch lands in the session a moment later; write from the session's own context then.
          const later = setTimeout(() => scheduleWrite(), 300)
          if (typeof later.unref === 'function') later.unref()
        } catch {}
      }
    })
  }
}
