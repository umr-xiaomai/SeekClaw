import type { Ref } from 'vue'
import type { DaemonState } from '../../shared/ipc'
import type { ProjectItem, ThreadItem } from './types'
import { applySessionTitle } from './session-title'
import { readContextUsage, readTurnUsage } from './context-window'
import { attachSubAgentHistory } from './subagent-history'
import {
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
}

export async function refreshProjectSessions(context: SessionSyncContext, project: ProjectItem): Promise<void> {
  const { daemonState, threads } = context
  if (!daemonState.value.connected) return
  project.loaded = false
  try {
    const response = await window.seekclaw.daemon.request('session.list', {
      workspace: project.path,
      includeArchived: true
    })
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
      } else {
        threads.value.push({
          id: `${project.id}:session:${saved.id}`,
          title: saved.titleSource === 'input' || saved.titleSource === 'pending' ? '未命名任务' : saved.title || fallbackTitle,
          titleSource: saved.titleSource ?? 'manual',
          provisionalTitle: saved.titleSource === 'input' ? saved.title?.trim() : undefined,
          projectId: project.id,
          updatedAt: new Date(saved.updatedAt).getTime(),
          messages: [],
          sessionId: saved.id,
          sessionLoaded: false,
          modelRef: saved.modelRef ?? undefined,
          hasStarted: saved.hasStarted,
          reasoningLevel: normalizeReasoningLevel(saved.reasoningLevel),
          networkEnabled: saved.networkEnabled ?? true,
          archived: Boolean(saved.archived)
        })
      }
    }
  } finally {
    project.loaded = true
  }
}

export async function refreshGlobalSessions(context: SessionSyncContext): Promise<void> {
  const { daemonState, threads } = context
  if (!daemonState.value.connected) return
  const response = await window.seekclaw.daemon.request('session.list', {
    global: true,
    includeArchived: true
  })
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
    } else {
      threads.value.push({
        id: `global:session:${saved.id}`,
        title: saved.titleSource === 'input' || saved.titleSource === 'pending' ? '未命名任务' : saved.title || fallbackTitle,
        titleSource: saved.titleSource ?? 'manual',
        provisionalTitle: saved.titleSource === 'input' ? saved.title?.trim() : undefined,
        updatedAt: new Date(saved.updatedAt).getTime(),
        messages: [],
        sessionId: saved.id,
        sessionLoaded: false,
        modelRef: saved.modelRef ?? undefined,
        hasStarted: saved.hasStarted,
        reasoningLevel: normalizeReasoningLevel(saved.reasoningLevel),
        networkEnabled: saved.networkEnabled ?? true,
        archived: Boolean(saved.archived)
      })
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

export type RuntimeSessionWithUsage = RuntimeSession & { contextUsage?: unknown; turnUsage?: unknown }

const sessionReloads = new WeakMap<ThreadItem, object>()

export function beginThreadSessionReload(
  thread: ThreadItem, scope?: Record<string, unknown>
): (saved?: RuntimeSessionWithUsage) => boolean {
  const reload = {}
  sessionReloads.set(thread, reload)
  const { sessionId, modelRef, reasoningLevel, stats, contextUsage, turnUsage } = thread
  const tail = thread.messages.at(-1)?.id
  return (saved) => {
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
    thread.messages = hydrateMessages(saved, thread.messages)
    thread.sessionLoaded = true
    thread.executionWorkspace = saved.executionWorkspace
    thread.worktree = saved.worktree
    applySessionTitle(thread, saved)
    thread.archived = Boolean(saved.archived)
    thread.hasStarted ||= saved.hasStarted
    thread.reasoningLevel = normalizeReasoningLevel(saved.reasoningLevel)
    thread.modelRef = nextModel
    thread.networkEnabled = saved.networkEnabled ?? true
    thread.stats = nextStats
    if (scope) attachSubAgentHistory(thread, saved, scope, (method, params) => window.seekclaw.daemon.request(method, params))
    return true
  }
}

export async function reloadThreadSession(
  context: Pick<SessionSyncContext, 'daemonState'>,
  thread: ThreadItem,
  project?: ProjectItem
): Promise<void> {
  if (!thread.sessionId || thread.running || !context.daemonState.value.connected) return
  const scope = sessionScope(thread, project)
  const apply = beginThreadSessionReload(thread, scope)
  try {
    const response = await window.seekclaw.daemon.request('session.get', {
      id: thread.sessionId,
      ...scope
    })
    // 让出事件循环，避免后台同步任务卡顿前台动画与交互
    await new Promise((resolve) => setTimeout(resolve, 0))
    apply(JSON.parse(response.data) as RuntimeSessionWithUsage)
  } catch {
    apply()
  }
}
