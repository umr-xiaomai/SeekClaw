import type { DaemonMessage } from '../../shared/ipc'
import { hydrateMessages, type RuntimeSession } from './app-helpers'
import { createHistoryDetails } from './history-details'
import { requestSubAgentHistoryPage, type SubAgentHistoryCursor, type SubAgentHistorySession } from './subagent-history-pages'
import type { ChatMessage, SubAgentActivity } from './types'

export interface SubAgentConversationSelection {
  agent: SubAgentActivity
  parentSessionId: string
  workspace?: string
}

export interface SubAgentTaskSnapshot {
  id: string
  parent?: string
  sessionId: string
  workspace?: string
  sessionWorkspace?: string
  sessionGlobal?: boolean
  role?: string
  model?: string | null
  status: SubAgentActivity['status']
  output?: string
  error?: string
}

export interface SubAgentConversationState {
  loading: boolean
  error: string
  task: SubAgentTaskSnapshot | null
  session: RuntimeSession | null
  messages: ChatMessage[]
  hasOlder?: boolean
  loadingOlder?: boolean
  olderError?: boolean
  model?: string
  progress?: string
}

interface ConversationApi {
  request(method: string, params: Record<string, unknown>): Promise<{ data: string }>
  onEvent(listener: (event: DaemonMessage) => void): () => void
}

interface LiveMessage {
  message: ChatMessage
  /** The first possible raw message index for this uncommitted response. */
  after: number
}

export const emptySubAgentConversation = (): SubAgentConversationState => ({
  loading: false, error: '', task: null, session: null, messages: []
})

const terminal = (status?: string): boolean => ['completed', 'failed', 'cancelled', 'interrupted'].includes(status ?? '')
const stringValue = (value: unknown): string | undefined => typeof value === 'string' && value ? value : undefined

/** Read-only, parent-scoped projection. It never registers child sessions as sidebar tasks. */
export function createSubAgentConversationSource(api: ConversationApi, changed: (state: SubAgentConversationState) => void) {
  let state = emptySubAgentConversation()
  let selection: SubAgentConversationSelection | null = null
  let generation = 0
  let serial = 0
  let disposed = false
  let history: ChatMessage[] = []
  let savedHistory: SubAgentHistorySession | undefined
  let storageScope: string | undefined
  let details: ReturnType<typeof createHistoryDetails> | undefined
  let live: LiveMessage[] = []
  let active: LiveMessage | undefined
  let streamModel: string | undefined
  let pending: Promise<void> | undefined
  let trailing = false
  let timer: ReturnType<typeof setTimeout> | undefined

  function publish(): void {
    state = { ...state, messages: [...history, ...live.map((item) => ({ ...item.message }))] }
    changed(state)
  }

  function reconcile(session: RuntimeSession): void {
    const consumed = new Set<number>()
    live = live.filter((item) => {
      const index = session.messages.findIndex((saved, index) =>
        (saved.transcriptIndex ?? index) >= item.after && !consumed.has(index) && saved.role === item.message.role
        && (Boolean(item.message.content) || Boolean(item.message.thinking))
        && saved.text === item.message.content
        && (!item.message.thinking || saved.thinking === item.message.thinking))
      if (index < 0) return true
      consumed.add(index)
      return false
    })
    if (active && !live.includes(active)) active = undefined
  }

  function tailPosition(): number {
    const messages = savedHistory?.messages ?? []
    return (messages.at(-1)?.transcriptIndex ?? messages.length - 1) + 1
  }

  function newLive(): LiveMessage {
    const item: LiveMessage = {
      after: tailPosition(),
      message: { id: `subagent-live:${generation}:${++serial}`, role: 'assistant', content: '',
        thinking: '', modelRef: state.model, state: 'thinking', createdAt: Date.now() }
    }
    live.push(item)
    active = item
    return item
  }

  function schedule(): void {
    if (timer || disposed || !selection) return
    timer = setTimeout(() => { timer = undefined; void refresh() }, 180)
  }

  async function updateHistory(older = false): Promise<void> {
    if (disposed || !selection) return
    if (pending) {
      if (!older) { trailing = true; return pending }
      const token = generation
      const before = savedHistory?.history?.before
      await pending
      if (token !== generation || !before || before !== savedHistory?.history?.before) return
      return updateHistory(true)
    }
    const current = selection
    const token = generation
    const scope = current.workspace ? { workspace: current.workspace } : { global: true }
    if (older && !savedHistory?.history?.before) return
    state = { ...state, loading: !state.session, loadingOlder: older, olderError: false, error: '' }
    publish()
    const work = (async () => {
      try {
        const task = older ? state.task : JSON.parse((await api.request('subagent.status', {
          ...scope, sessionId: current.parentSessionId, taskId: current.agent.id
        })).data) as SubAgentTaskSnapshot
        if (!task || task.id !== current.agent.id || !task.sessionId
          || (task.parent && task.parent !== current.parentSessionId))
          throw new Error('子 Agent 记录与当前对话不匹配。')
        if (disposed || token !== generation) return
        const sessionScope = task.sessionGlobal === true ? { global: true }
          : task.sessionWorkspace ? { workspace: task.sessionWorkspace }
            : current.workspace && task.workspace ? { workspace: task.workspace } : scope
        const scopeKey = JSON.stringify(sessionScope)
        const previous = savedHistory?.id === task.sessionId && scopeKey === storageScope ? savedHistory : undefined
        const page = previous?.history
        const cursor = page && (older && page.before ? { before: page.before, version: page.version }
          : { after: page.after, version: page.version })
        const readPage = (anchor: SubAgentHistoryCursor | undefined = cursor) =>
          requestSubAgentHistoryPage(api.request, sessionScope, task.sessionId, current.parentSessionId, anchor)
        let session = await readPage()
        if (disposed || token !== generation) return
        let reuse = Boolean(page && session.history && !session.history.reset)
        if (older && reuse && previous && page && session.history) {
          // A backward page can observe an append without returning those rows.
          session = { ...previous, messages: [...session.messages, ...previous.messages],
            history: { ...page, before: session.history.before } }
        } else if (session.history) {
          let before = reuse ? page!.before : session.history.before
          let messages = reuse ? previous!.messages : []
          while (true) {
            if (session.messages.length) messages = [...messages, ...session.messages]
            if (!session.history?.moreAfter) break
            const { after, version } = session.history
            session = await readPage({ after, version })
            if (disposed || token !== generation) return
            if (!session.history || session.history.reset) {
              reuse = false
              before = session.history?.before ?? null
              messages = []
            } else if (session.history.moreAfter && session.history.after === after) {
              throw new Error('子 Agent 历史游标未更新。')
            }
          }
          session = { ...session, messages, history: session.history && { ...session.history, before } }
        }
        if (!reuse) {
          details?.invalidate()
          details = createHistoryDetails(task.sessionId, sessionScope)
        }
        const historyChanged = !reuse || session.messages !== savedHistory?.messages
        savedHistory = session
        storageScope = scopeKey
        if (!older || !reuse) reconcile(session)
        if (terminal(task.status)) { live = []; active = undefined }
        const model = session.messages.findLast((message) => message.role === 'assistant' && message.modelRef)?.modelRef
        if (historyChanged || terminal(task.status) !== terminal(state.task?.status)) {
          history = hydrateMessages(session, reuse ? history : [], details?.factory)
          if (!terminal(task.status)) {
            const completedCalls = new Set(session.messages.filter((message) => message.role === 'tool').map((message) => message.toolCallId))
            for (const message of history) for (const tool of message.tools ?? []) {
              if (tool.callId && !completedCalls.has(tool.callId)) tool.state = 'running'
            }
          }
        }
        state = { ...state, task, session, hasOlder: Boolean(session.history?.before),
          model: streamModel ?? model ?? session.modelRef ?? task.model ?? current.agent.model, error: '' }
      } catch (reason) {
        if (disposed || token !== generation) return
        state = { ...state, olderError: older, error: reason instanceof Error ? reason.message : String(reason) }
      } finally {
        if (!disposed && token === generation) {
          pending = undefined
          state = { ...state, loading: false, loadingOlder: false }
          publish()
          if (trailing) { trailing = false; schedule() }
        }
      }
    })()
    pending = work
    return work
  }

  const refresh = () => updateHistory()

  const unsubscribe = api.onEvent((event) => {
    if (disposed || !selection) return
    const details = event.details ?? {}
    const parent = event.event === 'subagent.updated' ? details.parentSessionId : event.sessionId
    const id = event.event === 'subagent.updated' ? details.taskId : details.subAgentId
    if (parent !== selection.parentSessionId || id !== selection.agent.id) return
    const runId = stringValue(details.runId)
    if (runId && selection.agent.runId && runId !== selection.agent.runId) return
    if (!runId && event.event !== 'subagent.updated' && selection.agent.requestId !== undefined
      && event.id !== selection.agent.requestId) return
    if (event.event === 'subagent_progress') {
      const kind = stringValue(details.kind)
      const delta = typeof details.delta === 'string' ? details.delta : ''
      if (kind === 'model') {
        if (active) active.message.state = 'done'
        active = undefined
        streamModel = delta || streamModel
        state = { ...state, model: delta || state.model }
        schedule()
      } else if (kind === 'stream_reset') {
        if (active) live = live.filter((item) => item !== active)
        active = undefined
        streamModel = delta || streamModel
        state = { ...state, model: delta || state.model }
      } else if (kind === 'text' || kind === 'thinking') {
        const item = active ?? newLive()
        if (kind === 'text') { item.message.content += delta; item.message.state = 'streaming' }
        else { item.message.thinking = (item.message.thinking ?? '') + delta; item.message.state = 'thinking' }
      } else if (kind === 'message_done') {
        if (active || delta) {
          const item = active ?? newLive()
          item.message.content = delta
          item.message.state = 'done'
        }
        schedule()
      } else if (kind === 'guidance' && delta) {
        if (active) active.message.state = 'done'
        active = undefined
        live.push({
          after: tailPosition(),
          message: { id: `subagent-guidance:${generation}:${++serial}`, role: 'user', content: delta, createdAt: Date.now() }
        })
        schedule()
      } else {
        if (kind === 'tool_start' && active) { active.message.state = 'done'; active = undefined }
        state = { ...state, progress: event.data }
        schedule()
      }
      publish()
    } else if (['subagent_start', 'subagent_done', 'subagent.updated'].includes(event.event)) {
      if (event.event === 'subagent_done' && active) active.message.state = 'done'
      schedule()
    }
  })

  return {
    select(next: SubAgentConversationSelection): Promise<void> {
      generation++
      if (timer) clearTimeout(timer)
      timer = undefined
      pending = undefined
      trailing = false
      selection = next
      history = []
      savedHistory = undefined
      storageScope = undefined
      details?.invalidate()
      details = undefined
      live = []
      active = undefined
      streamModel = undefined
      state = { ...emptySubAgentConversation(), model: next.agent.model, progress: next.agent.progress }
      publish()
      return refresh()
    },
    refresh,
    loadOlder: () => updateHistory(true),
    dispose(): void {
      disposed = true
      generation++
      if (timer) clearTimeout(timer)
      details?.invalidate()
      unsubscribe()
    }
  }
}
