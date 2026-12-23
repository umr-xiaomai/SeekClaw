import type { Ref } from 'vue'
import type { DaemonState } from '../../shared/ipc'
import type { ProjectItem, ThreadItem } from './types'
import { parseSshWorkspacePath } from '../../shared/ssh'
import { clearTaskDraft, getTaskDraft, saveTaskDraft } from './composer-drafts'
import { inputKey, readInput } from './local-inputs'
import { applySessionTitle } from './session-title'
import { readContextUsage, readTurnUsage } from './context-window'
import { attachSubAgentHistory } from './subagent-history'
import { createHistoryDetails, readHistoryToolDiff } from './history-details'
import { isInternalUserMessage } from './internal-messages'
import type { ChatMessage } from './types'
export { loadMessageHistoryImages } from './history-details'
import {
  historyMessageKey,
  hydrateMessages,
  normalizeReasoningLevel,
  sessionScope,
  sessionStats,
  type RuntimeSession,
  type RuntimeSessionHeader
} from './app-helpers'

export interface SessionSyncContext {
  daemonState: Ref<DaemonState>
  threads: Ref<ThreadItem[]>
  lastMove?: Promise<void>
}

export function moveThreadWorkspace(context: SessionSyncContext, thread: ThreadItem,
  source?: ProjectItem, target?: ProjectItem): Promise<void> {
  if (thread.projectId !== source?.id || !context.threads.value.includes(thread)
    || thread.archived || !thread.sessionId) throw new Error('找不到可移动的已保存会话。')
  if (!context.daemonState.value.connected) throw new Error('请在运行时连接后移动任务。')
  const oldKey = inputKey(thread)
  if (thread.running || thread.recoveringTurn || thread.queueDraining || thread.queuedMessages?.length
    || readInput('pending', oldKey) || readInput('queue', oldKey)?.length)
    throw new Error('请等任务运行结束并处理完待发送消息后再移动。')

  const move = window.seekclaw.daemon.request('session.move', {
    ...sessionScope(thread, source), id: thread.sessionId,
    ...(target ? { targetProjectId: target.id } : { targetGlobal: true })
  }).then(() => {
    invalidateThreadHistory(thread)
    thread.projectId = target?.id
    thread.sshConnectionId = target && parseSshWorkspacePath(target.path)?.connectionId
    thread.executionWorkspace = target?.path
    thread.worktree = undefined
    thread.sessionLoaded = false
    const draft = getTaskDraft(oldKey)
    if (draft && oldKey !== inputKey(thread)) {
      saveTaskDraft(inputKey(thread), draft.value, draft.images, draft.files)
      clearTaskDraft(oldKey)
    }
  })
  // A list requested before the move may otherwise resurrect or remove the moved row.
  context.lastMove = move.catch(() => undefined)
  return move
}

let modeRevision = 0
const modeRevisions = new WeakMap<ThreadItem, number>()

// A slow list or history read must not undo a more recent permission change.
export function applySessionMode(thread: ThreadItem, mode: string | null | undefined, revision = ++modeRevision): void {
  if ((modeRevisions.get(thread) ?? 0) > revision) return
  modeRevisions.set(thread, revision)
  thread.approvalMode = mode ?? undefined
}

export async function refreshProjectSessions(context: SessionSyncContext, project: ProjectItem): Promise<void> {
  const { daemonState, threads } = context
  if (!daemonState.value.connected) return
  const move = context.lastMove
  if (move) await move
  const revision = ++modeRevision
  project.loaded = false
  try {
    const response = await window.seekclaw.daemon.request('session.list', {
      workspace: project.path,
      includeArchived: true
    })
    if (move !== context.lastMove) return await refreshProjectSessions(context, project)
    const savedSessions = (JSON.parse(response.data) as RuntimeSessionHeader[])
      .filter((session) => !session.parentSessionId)
    const sessionIds = new Set(savedSessions.map((session) => session.id))
    threads.value = threads.value.filter((thread) =>
      thread.projectId !== project.id || !thread.sessionId || sessionIds.has(thread.sessionId))

    for (const saved of savedSessions) {
      const existing = threads.value.find((thread) =>
        thread.projectId === project.id && thread.sessionId === saved.id)
      const fallbackTitle = `任务 ${new Date(saved.createdAt).toLocaleString()}`
      if (existing) {
        applySessionTitle(existing, saved)
        existing.updatedAt = new Date(saved.updatedAt).getTime()
        existing.archived = Boolean(saved.archived)
        existing.hasStarted ||= saved.hasStarted
        existing.reasoningLevel = normalizeReasoningLevel(saved.reasoningLevel)
        existing.modelRef = saved.modelRef ?? undefined
        existing.networkEnabled = saved.networkEnabled ?? true
        if ('approvalMode' in saved) applySessionMode(existing, saved.approvalMode, revision)
      } else {
        const thread: ThreadItem = {
          id: `${project.id}:session:${saved.id}`,
          title: fallbackTitle,
          projectId: project.id,
          updatedAt: new Date(saved.updatedAt).getTime(),
          messages: [],
          sessionId: saved.id,
          sessionLoaded: false,
          modelRef: saved.modelRef ?? undefined,
          hasStarted: saved.hasStarted,
          reasoningLevel: normalizeReasoningLevel(saved.reasoningLevel),
          networkEnabled: saved.networkEnabled ?? true,
          approvalMode: saved.approvalMode ?? undefined,
          archived: Boolean(saved.archived)
        }
        applySessionTitle(thread, saved.titleSource ? saved : { ...saved, title: saved.title || fallbackTitle })
        threads.value.push(thread)
      }
    }
  } finally {
    project.loaded = true
  }
}

export async function refreshGlobalSessions(context: SessionSyncContext): Promise<void> {
  const { daemonState, threads } = context
  if (!daemonState.value.connected) return
  const move = context.lastMove
  if (move) await move
  const revision = ++modeRevision
  const response = await window.seekclaw.daemon.request('session.list', {
    global: true,
    includeArchived: true
  })
  if (move !== context.lastMove) return refreshGlobalSessions(context)
  const savedSessions = (JSON.parse(response.data) as RuntimeSessionHeader[])
    .filter((session) => !session.parentSessionId)
  const sessionIds = new Set(savedSessions.map((session) => session.id))
  threads.value = threads.value.filter((thread) =>
    thread.projectId || !thread.sessionId || sessionIds.has(thread.sessionId))

  for (const saved of savedSessions) {
    const existing = threads.value.find((thread) => !thread.projectId && thread.sessionId === saved.id)
    const fallbackTitle = `任务 ${new Date(saved.createdAt).toLocaleString()}`
    if (existing) {
      applySessionTitle(existing, saved)
      existing.updatedAt = new Date(saved.updatedAt).getTime()
      existing.archived = Boolean(saved.archived)
      existing.hasStarted ||= saved.hasStarted
      existing.reasoningLevel = normalizeReasoningLevel(saved.reasoningLevel)
      existing.modelRef = saved.modelRef ?? undefined
      existing.networkEnabled = saved.networkEnabled ?? true
      if ('approvalMode' in saved) applySessionMode(existing, saved.approvalMode, revision)
    } else {
      const thread: ThreadItem = {
        id: `global:session:${saved.id}`,
        title: fallbackTitle,
        updatedAt: new Date(saved.updatedAt).getTime(),
        messages: [],
        sessionId: saved.id,
        sessionLoaded: false,
        modelRef: saved.modelRef ?? undefined,
        hasStarted: saved.hasStarted,
        reasoningLevel: normalizeReasoningLevel(saved.reasoningLevel),
        networkEnabled: saved.networkEnabled ?? true,
        approvalMode: saved.approvalMode ?? undefined,
        archived: Boolean(saved.archived)
      }
      applySessionTitle(thread, saved.titleSource ? saved : { ...saved, title: saved.title || fallbackTitle })
      threads.value.push(thread)
    }
  }
}

export async function refreshAllProjectSessions(
  context: SessionSyncContext,
  projects: ProjectItem[]
): Promise<void> {
  await Promise.all([
    refreshGlobalSessions(context).catch(() => undefined),
    ...projects.map((project) => refreshProjectSessions(context, project).catch(() => undefined))
  ])
}

interface HistoryPage {
  version: string
  before: string | null
  after: string
  moreAfter: boolean
  reset: boolean
  earlierTurns?: Array<{ historyMessageId: string; text: string; timestamp: number; hasImages?: boolean; hasFiles?: boolean }>
}

export type RuntimeSessionWithUsage = RuntimeSession & {
  contextUsage?: unknown
  turnUsage?: unknown
  history?: HistoryPage
}

interface ThreadHistory {
  sessionId: string
  scopeKey: string
  session: RuntimeSessionWithUsage
  page: HistoryPage
  details: ReturnType<typeof createHistoryDetails>
}

const sessionReloads = new WeakMap<ThreadItem, object>()
const threadHistory = new WeakMap<ThreadItem, ThreadHistory>()
const truncatedHistory = new WeakMap<ThreadItem, { sessionId: string; keepCount: number }>()
const historyPageSize = 64

function clearThreadHistory(thread: ThreadItem): void {
  threadHistory.get(thread)?.details.invalidate()
  threadHistory.delete(thread)
  thread.historyHasOlder = false
  thread.earlierTurns = undefined
}

/** The cached cursor is authoritative if the renderer's display flag is stale. */
export function hasOlderThreadHistory(thread: ThreadItem): boolean {
  const cached = threadHistory.get(thread)
  return Boolean(cached?.page.before && cached.sessionId === thread.sessionId)
}

export function invalidateThreadHistory(thread: ThreadItem, keepCount?: number): void {
  sessionReloads.delete(thread)
  clearThreadHistory(thread)
  if (thread.sessionId && keepCount !== undefined) {
    truncatedHistory.set(thread, { sessionId: thread.sessionId, keepCount })
  } else {
    truncatedHistory.delete(thread)
  }
}

export function beginThreadSessionReload(
  thread: ThreadItem, scope?: Record<string, unknown>
): ((saved?: RuntimeSessionWithUsage, history?: ThreadHistory) => boolean) & { cancel(): void } {
  const reload = {}
  sessionReloads.set(thread, reload)
  const { sessionId, modelRef, reasoningLevel, stats, contextUsage, turnUsage, approvalMode } = thread
  const revision = ++modeRevision
  const tail = thread.messages.at(-1)?.id
  const apply = ((saved, history) => {
    // Neither reloads started before this one nor responses for a superseded
    // model/session or in-flight turn may overwrite newer renderer state.
    if (sessionReloads.get(thread) !== reload || thread.running || thread.sessionId !== sessionId
      || thread.modelRef !== modelRef || thread.reasoningLevel !== reasoningLevel
      || thread.stats !== stats || thread.contextUsage !== contextUsage || thread.turnUsage !== turnUsage
      || thread.messages.at(-1)?.id !== tail || (saved && saved.id !== sessionId)) return false
    sessionReloads.delete(thread)
    if (!saved) {
      thread.sessionLoaded = false
      return true
    }

    const nextStats = sessionStats(saved)
    const nextModel = saved.modelRef ?? undefined
    const retainedUsageStillCurrent = stats && modelRef === nextModel
      && stats.totalInputTokens === nextStats.totalInputTokens
      && stats.outputTokens === nextStats.outputTokens && stats.outputElapsedMs === nextStats.outputElapsedMs
    if ('contextUsage' in saved) thread.contextUsage = readContextUsage(saved.contextUsage)
    else if (!retainedUsageStillCurrent) thread.contextUsage = undefined
    if ('turnUsage' in saved) {
      const metrics = readTurnUsage(saved.turnUsage)
      thread.turnUsage = metrics ? { metrics } : undefined
    } else if (!retainedUsageStillCurrent) thread.turnUsage = undefined
    if (history) {
      const previous = threadHistory.get(thread)
      if (previous?.details !== history.details) clearThreadHistory(thread)
      threadHistory.set(thread, history)
      thread.historyHasOlder = Boolean(history.page.before)
      if (!history.page.before) {
        thread.earlierTurns = undefined
      } else if (history.page.earlierTurns) {
        thread.earlierTurns = history.page.earlierTurns
          .filter(row => !isInternalUserMessage({ role: 'user', content: row.text }))
          .map(row => ({
            id: historyMessageKey(saved.id, row.historyMessageId),
            userText: row.text.trim() || (row.hasImages ? '[图片]' : row.hasFiles ? '[文件]' : '新消息'),
            timestamp: row.timestamp
          }))
      } else if (thread.earlierTurns?.length && previous?.page.before !== history.page.before) {
        const loaded = new Set(saved.messages.flatMap(row => row.role === 'user' && row.historyMessageId
          ? [historyMessageKey(saved.id, row.historyMessageId)] : []))
        thread.earlierTurns = thread.earlierTurns.filter(turn => !loaded.has(turn.id))
      }
    } else {
      clearThreadHistory(thread)
    }
    truncatedHistory.delete(thread)
    thread.messages = hydrateMessages(saved, thread.messages, history?.details.factory)
    thread.sessionLoaded = true
    thread.executionWorkspace = saved.executionWorkspace
    thread.worktree = saved.worktree
    applySessionTitle(thread, saved)
    thread.archived = Boolean(saved.archived)
    thread.hasStarted ||= saved.hasStarted
    thread.reasoningLevel = normalizeReasoningLevel(saved.reasoningLevel)
    thread.modelRef = nextModel
    thread.networkEnabled = saved.networkEnabled ?? true
    if ('approvalMode' in saved && thread.approvalMode === approvalMode)
      applySessionMode(thread, saved.approvalMode, revision)
    thread.stats = nextStats
    if (scope) attachSubAgentHistory(thread, saved, scope, (method, params) => window.seekclaw.daemon.request(method, params))
    return true
  }) as ((saved?: RuntimeSessionWithUsage, history?: ThreadHistory) => boolean) & { cancel(): void }
  apply.cancel = () => {
    if (sessionReloads.get(thread) === reload) sessionReloads.delete(thread)
  }
  return apply
}

async function requestHistory(sessionId: string, scope: Record<string, unknown>, params: {
  before?: string; after?: string; version?: string; includeTimeline?: boolean
}): Promise<RuntimeSessionWithUsage> {
  const response = await window.seekclaw.daemon.request('session.get', {
    ...scope, id: sessionId, history: { limit: historyPageSize, ...params }
  })
  const saved = JSON.parse(response.data) as RuntimeSessionWithUsage
  if (saved.id !== sessionId) throw new Error('返回的记录与会话不匹配。')
  return saved
}

export async function syncThreadSession(
  thread: ThreadItem, scope: Record<string, unknown>, options: { reset?: boolean } = {}
): Promise<boolean> {
  const sessionId = thread.sessionId
  if (!sessionId || thread.running) return false
  const scopeKey = JSON.stringify(scope)
  const previous = threadHistory.get(thread)
  if (options.reset || (previous && (previous.sessionId !== sessionId || previous.scopeKey !== scopeKey)))
    invalidateThreadHistory(thread)
  const cached = threadHistory.get(thread)
  const apply = beginThreadSessionReload(thread, scope)
  let saved: RuntimeSessionWithUsage
  try {
    saved = await requestHistory(sessionId, scope, {
      includeTimeline: true, ...(cached && { after: cached.page.after, version: cached.page.version })
    })
  } catch (error) {
    apply.cancel()
    throw error
  }
  if (!saved.history) return apply(saved)

  let reuse = cached && !saved.history.reset ? cached : undefined
  let before = reuse ? reuse.page.before : saved.history.before
  let messages = [...(reuse?.session.messages ?? []), ...saved.messages]
  while (saved.history?.moreAfter) {
    try {
      saved = await requestHistory(sessionId, scope, { after: saved.history.after, version: saved.history.version, includeTimeline: true })
    } catch (error) {
      apply.cancel()
      throw error
    }
    if (!saved.history) return apply(saved)
    if (saved.history.reset) {
      reuse = undefined
      before = saved.history.before
      messages = []
    }
    messages.push(...saved.messages)
  }
  const page = { ...saved.history!, before }
  saved = { ...saved, messages }
  return apply(saved, { sessionId, scopeKey, session: saved, page, details: reuse?.details ?? createHistoryDetails(sessionId, scope) })
}

export async function loadOlderThreadHistory(
  thread: ThreadItem, scope: Record<string, unknown>, beforePrepend?: () => void
): Promise<boolean> {
  const cached = threadHistory.get(thread)
  if (!cached?.page.before || cached.sessionId !== thread.sessionId
    || cached.scopeKey !== JSON.stringify(scope) || thread.running) return false
  const apply = beginThreadSessionReload(thread, scope)
  let saved: RuntimeSessionWithUsage
  try {
    saved = await requestHistory(cached.sessionId, scope, {
      before: cached.page.before, version: cached.page.version, includeTimeline: true
    })
  } catch (error) {
    apply.cancel()
    throw error
  }
  if (!saved.history) {
    beforePrepend?.()
    return apply(saved)
  }
  if (saved.history.reset) {
    beforePrepend?.()
    return apply(saved, {
      sessionId: cached.sessionId, scopeKey: cached.scopeKey, session: saved, page: saved.history,
      details: createHistoryDetails(cached.sessionId, scope)
    })
  }
  if (saved.history.before === cached.page.before) {
    apply.cancel()
    throw new Error('会话历史游标未更新。')
  }
  // Older pages may arrive after an external append. Keep our existing end
  // cursor until synchronization has read every intervening message.
  const page = { ...cached.page, before: saved.history.before, earlierTurns: undefined }
  const session = { ...cached.session, approvalMode: saved.approvalMode ?? thread.approvalMode,
    messages: [...saved.messages, ...cached.session.messages] }
  beforePrepend?.()
  return apply(session, { ...cached, session, page })
}

export async function readAllThreadHistory(thread: ThreadItem, scope: Record<string, unknown>): Promise<ChatMessage[]> {
  const sessionId = thread.sessionId
  if (!sessionId) return thread.messages
  const cache = thread.running ? threadHistory.get(thread) : undefined
  const cached = cache?.sessionId === sessionId && cache.scopeKey === JSON.stringify(scope) ? cache : undefined
  const truncated = thread.running ? truncatedHistory.get(thread) : undefined
  const keepCount = truncated?.sessionId === sessionId ? truncated.keepCount : undefined
  const lastStored = thread.running ? thread.messages.findLastIndex(message => message.transcriptIndex !== undefined) : -1
  const boundary = thread.messages[lastStored]
  const live = thread.running ? thread.messages.slice(lastStored + 1).map(message => ({ ...message })) : []
  if (keepCount === 0 || (keepCount === undefined && !cached && !boundary && live.length)) return live

  // The daemon may already have saved part of the active turn. Complete the
  // snapshot from before it, then append the renderer's copy of that turn.
  let saved = cached?.session ?? await requestHistory(sessionId, scope, {})
  const anchor = cached?.page ?? saved.history
  let before = anchor?.before
  const pages = [saved.messages]
  while (before && anchor) {
    const page = await requestHistory(sessionId, scope, { before, version: anchor.version })
    if (page.history?.reset) throw new Error('复制时会话历史有更新，请重试。')
    if (!page.history) {
      saved = page
      pages.splice(0, pages.length, page.messages)
      break
    }
    pages.push(page.messages)
    before = page.history.before
  }
  if (thread.sessionId !== sessionId || (cached && threadHistory.get(thread)?.details !== cached.details)
    || (truncated && truncatedHistory.get(thread) !== truncated && truncatedHistory.has(thread)))
    throw new Error('复制时会话历史有更新，请重试。')
  let messages = pages.reverse().flat()
  if (keepCount !== undefined) {
    messages = messages.filter((item, index) => (item.transcriptIndex ?? index) < keepCount)
  } else if (live.length && boundary && (!cached || !saved.history)) {
    // A reload may still be pending after truncation. Use the last known row
    // and its following tool results as the end of the saved prefix.
    const index = messages.findIndex((item, position) => (item.transcriptIndex ?? position) === boundary.transcriptIndex)
    if (index < 0 || (boundary.historyMessageId && messages[index]?.historyMessageId !== boundary.historyMessageId))
      throw new Error('复制时会话历史有更新，请重试。')
    let end = index + 1
    while (messages[end]?.role === 'tool') end++
    messages = messages.slice(0, end)
  }
  return [...hydrateMessages({ ...saved, messages }, [], cached?.details.factory), ...live]
}

export async function loadThreadHistoryDiffs(thread: ThreadItem, message: ChatMessage): Promise<Array<{ filePath: string; diff: string }>> {
  const start = thread.messages.findIndex((item) => item.id === message.id)
  if (start < 0) return []
  const tools = thread.messages.slice(start + 1).flatMap((item) => item.tools ?? [])
  const patches: Array<{ filePath: string; diff: string }> = []
  for (const tool of tools) {
    if (!tool.filePath) continue
    const diff = await readHistoryToolDiff(tool)
    if (diff) patches.push({ filePath: tool.filePath, diff })
  }
  return patches
}

export async function reloadThreadSession(
  context: Pick<SessionSyncContext, 'daemonState'>,
  thread: ThreadItem,
  project?: ProjectItem
): Promise<void> {
  if (!thread.sessionId || thread.running || !context.daemonState.value.connected) return
  try {
    await syncThreadSession(thread, sessionScope(thread, project))
  } catch { /* An unsuccessful background refresh leaves the last loaded page visible. */ }
}
