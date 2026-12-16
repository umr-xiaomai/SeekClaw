import { hydrateMessages, samePath, type RuntimeSession } from './app-helpers'
import { createHistoryDetails } from './history-details'
import { requestSubAgentHistoryPage, type SubAgentHistoryCursor, type SubAgentHistoryRequest, type SubAgentHistoryRow, type SubAgentHistorySession } from './subagent-history-pages'
import { isSubAgentTool, subAgentArguments, subAgentsFromTool, subAgentStatus } from './subagent-activity'
import type { SubAgentActivity, ThreadItem, ToolActivity } from './types'

type Scope = Record<string, unknown>
type RecordData = Record<string, unknown>
type SavedHistory = RuntimeSession & { subAgentTasks?: unknown }

interface Dispatch {
  agent: SubAgentActivity
  result?: RecordData
  action: string
  snapshot?: RecordData
  pending?: Promise<void>
  loaded?: boolean
}

const histories = new WeakMap<ThreadItem, (agent: SubAgentActivity) => Promise<void>>()

function object(value: unknown): RecordData | undefined {
  return value && typeof value === 'object' && !Array.isArray(value) ? value as RecordData : undefined
}

function text(value: unknown): string | undefined {
  return typeof value === 'string' && value.trim() ? value : undefined
}

function json(value?: string): unknown {
  try { return value ? JSON.parse(value) : undefined } catch { return undefined }
}

function number(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : undefined
}

function isTerminal(status: SubAgentActivity['status']): boolean {
  return ['completed', 'failed', 'cancelled', 'interrupted'].includes(status)
}

function timestamp(value: unknown): number | undefined {
  return number(typeof value === 'string' ? Date.parse(value) : value)
}

function applySnapshot(agent: SubAgentActivity, snapshot: RecordData): void {
  const status = subAgentStatus(snapshot.status)
  const startedAt = timestamp(snapshot.startedAt)
  const finishedAt = timestamp(snapshot.finishedAt ?? snapshot.updatedAt)
  const elapsedMs = number(snapshot.elapsedMs) ?? (isTerminal(status) && startedAt !== undefined
    && finishedAt !== undefined ? number(finishedAt - startedAt) : undefined)
  agent.startedAt = startedAt ?? agent.startedAt
  if (isTerminal(status)) agent.finishedAt = finishedAt ?? agent.finishedAt
  agent.elapsedMs = elapsedMs ?? agent.elapsedMs
  agent.batchId = text(snapshot.batchId) ?? agent.batchId
  agent.childSessionId = text(snapshot.childSessionId ?? snapshot.sessionId) ?? agent.childSessionId
  agent.workspace = text(snapshot.workspace) ?? agent.workspace
  if (isTerminal(status) || !isTerminal(agent.status)) {
    if (status !== 'unknown') agent.status = status
    agent.model = text(snapshot.model) ?? agent.model
    agent.output = text(snapshot.error) ?? text(snapshot.output) ?? agent.output
  }
}

function dispatchResult(tool: ToolActivity, id: string): RecordData | undefined {
  const value = tool.structuredContent ?? json(tool.output)
  const matches = (Array.isArray(value) ? value : [value]).map(object).filter(record => record?.id === id)
  return matches.length === 1 ? matches[0] : undefined
}

function matchesDispatch(record: RecordData, entry: Dispatch, parent: string, unique: boolean): boolean {
  const { agent, action, result } = entry
  const source = text(record.sourceToolId)
  const run = text(record.runId)
  const savedRun = text(result?.runId)
  const childId = text(record.childSessionId ?? record.sessionId)
  if (record.parent !== undefined && record.parent !== parent) return false
  if (agent.childSessionId && childId && agent.childSessionId !== childId) return false
  if (source && source !== agent.sourceToolId) return false
  if (run && savedRun && run !== savedRun) return false
  if (record.id !== agent.id && !(agent.id.startsWith('tool:') && source === agent.sourceToolId)) return false
  if (source || (run && (run === savedRun || run === agent.runId))) return true
  return !run && unique && action === 'spawn' && !agent.id.startsWith('tool:')
}

function childScope(parentScope: Scope, record: RecordData): Scope | undefined {
  if (typeof record.sessionGlobal === 'boolean' && record.sessionGlobal !== (parentScope.global === true)) return undefined
  if (parentScope.global === true) return { global: true }
  const workspace = text(record.sessionWorkspace) ?? text(record.workspace) ?? text(parentScope.workspace)
  return workspace ? { workspace } : undefined
}

function isRunBoundary(message: SubAgentHistoryRow): boolean {
  return message.role === 'user' && Boolean(message.startsTurn || message.subAgentRunId)
}

function runMessages(messages: SubAgentHistoryRow[], runId?: string): SubAgentHistoryRow[] | undefined {
  const boundaries = messages.filter(isRunBoundary)
  if (runId) {
    const matches = boundaries.filter(boundary => boundary.subAgentRunId === runId)
    if (matches.length !== 1) return undefined
    const start = messages.indexOf(matches[0]!)
    const next = messages.findIndex((message, index) => index > start && isRunBoundary(message))
    return messages.slice(start, next < 0 ? undefined : next)
  }
  if (boundaries.length > 1 || boundaries.some(boundary => boundary.subAgentRunId)) return undefined
  return messages
}

export function attachSubAgentHistory(thread: ThreadItem, saved: SavedHistory, scope: Scope, request: SubAgentHistoryRequest): void {
  histories.delete(thread)
  const messages = thread.messages
  const current = () => thread.sessionId === saved.id && thread.messages === messages
  const childRequests = new Map<string, Promise<SubAgentHistorySession>>()
  const savedRows = new Map(saved.messages.map((row, index) => [row.transcriptIndex ?? index, row]))
  const dispatches: Dispatch[] = []
  const seen = new Set<string>()
  for (const message of messages) {
    const savedMessage = message.transcriptIndex === undefined ? undefined : savedRows.get(message.transcriptIndex)
    for (const tool of message.tools ?? []) {
      if (!isSubAgentTool(tool)) continue
      const action = tool.name.toLowerCase() === 'invoke_subagent' ? 'invoke' : text(subAgentArguments(tool)?.action)
      if (!action || !['invoke', 'spawn', 'send', 'followup'].includes(action)) continue
      const sourceToolId = tool.callId ?? tool.id
      for (const fallback of subAgentsFromTool(tool)) {
        const result = dispatchResult(tool, fallback.id)
        if (result?.instructionQueued === true || (fallback.sourceToolId && fallback.sourceToolId !== sourceToolId)) continue
        message.subAgents ??= []
        const existing = message.subAgents.find(agent => agent.sourceToolId === sourceToolId && agent.id === fallback.id
          && (!fallback.runId || !agent.runId || fallback.runId === agent.runId))
        if (!existing) message.subAgents.push({ ...fallback, sourceToolId })
        const agent = existing ?? message.subAgents.at(-1)!
        agent.batchId ??= tool.batchId ?? text(savedMessage?.toolBatchId)
        const key = JSON.stringify([sourceToolId, agent.id])
        if (seen.has(key)) continue
        seen.add(key)
        dispatches.push({ agent, action, result })
      }
    }
  }
  if (!dispatches.length) return

  const unique = ({ agent }: Dispatch) => dispatches.filter(item => item.agent.id === agent.id
    || (agent.childSessionId && item.agent.childSessionId === agent.childSessionId)).length === 1
  function reconcile(records: unknown): void {
    if (!current() || !Array.isArray(records)) return
    const snapshots = records.flatMap(value => {
      const record = object(value)
      if (!record) return []
      const { runs, ...latest } = record
      const archived = Array.isArray(runs) ? runs.flatMap(value => {
        const run = object(value)
        if (!run) return []
        const { id, parent, sessionId, sessionGlobal, sessionWorkspace, workspace } = latest
        return [{ id, parent, sessionId, sessionGlobal, sessionWorkspace, workspace, ...run }]
      }) : []
      return [...archived, latest]
    })
    for (const entry of dispatches) {
      if (entry.agent.live) continue
      const candidates = snapshots.filter(record => matchesDispatch(record, entry, saved.id, unique(entry)))
      if (candidates.length !== 1) continue
      entry.snapshot = { ...entry.snapshot, ...candidates[0] }
      const agent = entry.agent
      if (agent.id.startsWith('tool:')) agent.id = text(entry.snapshot.id) ?? agent.id
      agent.runId ??= text(entry.snapshot.runId)
      applySnapshot(agent, entry.snapshot)
    }
  }

  reconcile(saved.subAgentTasks)
  const records = Promise.resolve().then(() => request('subagent.list', { ...scope, sessionId: saved.id }))
    .then(response => reconcile(json(response.data))).catch(() => undefined)

  function requestChild(child: Scope, childId: string, cursor?: SubAgentHistoryCursor) {
    const key = JSON.stringify([child, childId, cursor])
    const inFlight = childRequests.get(key)
    if (inFlight) return inFlight
    const pending = requestSubAgentHistoryPage(request, child, childId, saved.id, cursor)
      .finally(() => childRequests.delete(key))
    childRequests.set(key, pending)
    return pending
  }

  histories.set(thread, async (agent) => {
    const matches = dispatches.filter(entry => entry.agent.sourceToolId === agent.sourceToolId
      && entry.agent.id === agent.id && (!entry.agent.runId || !agent.runId || entry.agent.runId === agent.runId))
    if (matches.length !== 1 || !current()) return
    const entry = matches[0]!
    if (entry.loaded || entry.agent.live || entry.agent.steps?.length) return
    if (entry.pending) return entry.pending
    const work = (async () => {
      await records
      if (!current() || entry.agent.live) return
      const record = { ...entry.result, ...entry.snapshot }
      const childId = entry.agent.childSessionId
      const child = childScope(scope, record)
      if (!childId || childId === saved.id || !child) return
      const runId = text(entry.snapshot?.runId) ?? text(entry.result?.runId)
      if (!runId && (!unique(entry) || !['spawn', 'invoke'].includes(entry.action))) return
      let cursor: SubAgentHistoryCursor | undefined
      let session: SubAgentHistorySession
      const pages: SubAgentHistoryRow[][] = []
      let restarted = false
      do {
        session = await requestChild(child, childId, cursor)
        if (!current() || entry.agent.live
          || (session.workspace && !samePath(session.workspace, text(child.workspace)))) return
        if (!session.history || session.history.reset) {
          if (cursor && restarted) return
          restarted = Boolean(cursor)
          pages.length = 0
        }
        pages.push(session.messages)
        if (runId && session.messages.some(row => isRunBoundary(row) && row.subAgentRunId === runId)) break
        if (!session.history?.before) break
        const { before, version } = session.history
        if (cursor && 'before' in cursor && before === cursor.before) return
        cursor = { before, version }
      } while (true)
      const messages = runMessages(pages.reverse().flat(), runId)
      if (!messages) return
      const details = createHistoryDetails(childId, child)
      const hydrated = hydrateMessages({ ...session, messages }, [], details.factory)
      const assistants = hydrated.filter(message => message.role === 'assistant')
      entry.agent.steps = assistants.flatMap(message => message.tools ?? [])
      entry.agent.model = assistants.findLast(message => message.modelRef)?.modelRef ?? entry.agent.model
      entry.loaded = isTerminal(entry.agent.status)
    })().catch(() => undefined).finally(() => { entry.pending = undefined })
    entry.pending = work
    return work
  })
}

export async function expandSubAgentHistory(thread: ThreadItem, agent: SubAgentActivity): Promise<void> {
  await histories.get(thread)?.(agent)
}
