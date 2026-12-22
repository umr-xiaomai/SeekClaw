import type {
  ContextImageOmissionReason, ContextRequestHistory, ContextUsageSnapshot, ThreadItem, TurnUsageMetrics
} from './types'

export interface ContextWindowView {
  modelRef: string
  contextModelRef?: string
  capacity?: number
  safeInputBudget?: number
  outputReserve?: number
  usedTokens?: number
  remainingTokens?: number
  remainingPercent?: number
  estimated?: boolean
  toolContext?: ContextUsageSnapshot['toolContext']
  history?: ContextRequestHistory
  turn?: TurnUsageMetrics
  turnScope: 'current' | 'recent'
  turnTotalTokens?: number
  sessionTotalTokens?: number
  cacheHitPercent?: number
  tokensPerSecond?: number
  speedUsesTotalRequestTime?: boolean
  sessionCacheHitPercent?: number
  sessionTokensPerSecond?: number
}

const METRICS = [
  'inputTokens', 'totalInputTokens', 'outputTokens', 'cachedInputTokens', 'cacheCreationInputTokens',
  'reasoningTokens', 'elapsedMs', 'outputElapsedMs', 'ttftMs'
] as const satisfies ReadonlyArray<keyof TurnUsageMetrics>

function record(value: unknown): Record<string, unknown> | undefined {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? value as Record<string, unknown>
    : undefined
}

function nonnegative(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : undefined
}

function capacity(value: unknown): number | undefined {
  const parsed = nonnegative(value)
  return parsed && Number.isInteger(parsed) ? parsed : undefined
}

function sameModel(left: string, right: string): boolean {
  return left.trim().toLowerCase() === right.trim().toLowerCase()
}

export function findContextWindowCapacity(catalog: ReadonlyArray<{ ref: string }>, modelRef: string): number | undefined {
  const model = catalog.find((item) => sameModel(item.ref, modelRef))
  return model && 'effectiveContextWindow' in model ? capacity(model.effectiveContextWindow) : undefined
}

function count(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : undefined
}

function readContextRequestHistory(value: unknown): ContextRequestHistory | undefined {
  const source = record(value)
  if (!source) return undefined
  const history: ContextRequestHistory = {}
  const fields = ['originalMessages', 'summaries', 'toolResults', 'images', 'omittedImages'] as const
  for (const field of fields) {
    const parsed = count(source[field])
    if (parsed !== undefined) history[field] = parsed
  }
  const omissions = new Map<ContextImageOmissionReason, number>()
  if (Array.isArray(source.imageOmissions)) {
    for (const item of source.imageOmissions) {
      const omission = record(item)
      const parsed = count(omission?.count)
      if (!parsed) continue
      const rawReason = omission?.reason
      const reason = rawReason === 'model' || rawReason === 'recency' || rawReason === 'budget' || rawReason === 'checkpoint'
        ? rawReason : 'other'
      const total = (omissions.get(reason) ?? 0) + parsed
      if (Number.isSafeInteger(total)) omissions.set(reason, total)
    }
  }
  if (omissions.size) history.imageOmissions = [...omissions].map(([reason, count]) => ({ reason, count }))
  return Object.keys(history).length ? history : undefined
}

export function readContextUsage(value: unknown, liveBoundModelRef?: string): ContextUsageSnapshot | undefined {
  const source = record(value)
  if (!source || typeof source.modelRef !== 'string' || !source.modelRef.trim()) return undefined
  const usedTokens = nonnegative(source.usedTokens)
  if (usedTokens === undefined || typeof source.estimated !== 'boolean') return undefined
  const tools = record(source.toolContext)
  const history = readContextRequestHistory(source.history)
  const safeInputBudget = capacity(source.safeInputBudget)
  const outputReserve = nonnegative(source.outputReserve)
  return {
    modelRef: source.modelRef.trim(),
    boundModelRef: typeof source.boundModelRef === 'string' && source.boundModelRef.trim()
      ? source.boundModelRef.trim()
      : liveBoundModelRef?.trim() || undefined,
    contextWindow: capacity(source.contextWindow),
    ...(safeInputBudget && { safeInputBudget }),
    ...(outputReserve !== undefined && { outputReserve }),
    usedTokens, estimated: source.estimated,
    ...(history && { history }),
    toolContext: tools && {
      toolCount: nonnegative(tools.toolCount), callCount: nonnegative(tools.callCount), tokens: nonnegative(tools.tokens)
    }
  }
}

export function readTurnUsage(value: unknown): TurnUsageMetrics | undefined {
  const source = record(value)
  if (!source) return undefined
  const metrics: TurnUsageMetrics = {}
  for (const key of METRICS) {
    const metric = nonnegative(source[key])
    if (metric !== undefined) metrics[key] = metric
  }
  // Older producers report raw input alone. A positive cache read without a
  // reported total cannot establish whether raw input already includes it.
  if (metrics.totalInputTokens === undefined && metrics.cachedInputTokens === 0) {
    metrics.totalInputTokens = metrics.inputTokens
  }
  return Object.values(metrics).some((metric) => metric !== undefined) ? metrics : undefined
}

export function accumulateTurnUsage(thread: ThreadItem, requestId: number, details: Record<string, unknown>): void {
  const request = record(details.requestUsage)
  const step = nonnegative(request?.step)
  // Legacy telemetry is scoped to a main-model request only when it carries
  // that request's context snapshot. General usage also includes auxiliary calls.
  if (request && (step === undefined || !Number.isInteger(step))) return
  if (!request && ('requestUsage' in details || !readContextUsage(details.contextUsage))) return
  const previousTurn = thread.turnUsage?.requestId === requestId && thread.turnUsage.turnToken === thread.activeTurnToken
    ? thread.turnUsage : undefined
  if (previousTurn?.steps && (step === undefined || previousTurn.steps.includes(step))) return

  const incoming = readTurnUsage(request ?? details)
  if (!incoming) return
  const previous = step === undefined || previousTurn?.steps ? previousTurn?.metrics : undefined
  const metrics: TurnUsageMetrics = {}
  for (const key of METRICS) {
    const next = incoming[key]
    const earlier = previous?.[key]
    if (key === 'ttftMs') {
      const first = previous ? earlier : next
      if (first !== undefined) metrics.ttftMs = first
      continue
    }
    // An omitted field in any model step makes that turn-wide metric incomplete.
    if (next !== undefined && (!previous || earlier !== undefined)) metrics[key] = (earlier ?? 0) + next
  }
  thread.turnUsage = {
    requestId,
    turnToken: thread.activeTurnToken,
    steps: step === undefined ? undefined : [...(previousTurn?.steps ?? []), step],
    metrics
  }
}

function total(input?: number, output?: number): number | undefined {
  return input !== undefined && output !== undefined ? input + output : undefined
}

export function buildContextWindowView(
  thread: ThreadItem | undefined, modelRef: string, catalogCapacity?: number
): ContextWindowView {
  const snapshot = thread?.contextUsage
  const context = thread?.hasStarted !== false && snapshot
    && sameModel(snapshot.boundModelRef ?? snapshot.modelRef, modelRef) ? snapshot : undefined
  const window = context?.contextWindow
    ?? (!context || sameModel(context.modelRef, modelRef) ? capacity(catalogCapacity) : undefined)
  const safeInputBudget = context?.safeInputBudget
  const usedTokens = context?.usedTokens
  const remainingTokens = window !== undefined && usedTokens !== undefined ? Math.max(0, window - usedTokens) : undefined
  const turnUsage = thread?.turnUsage
  const turn = thread?.running && (thread.requestId === undefined || turnUsage?.requestId !== thread.requestId
    || turnUsage?.turnToken !== thread.activeTurnToken) ? undefined : turnUsage?.metrics
  const elapsedMs = turn?.outputElapsedMs ?? turn?.elapsedMs
  const stats = thread?.stats
  const sessionTotal = total(stats?.totalInputTokens, stats?.outputTokens)
  const cacheHitPercent = turn?.cachedInputTokens !== undefined && turn.totalInputTokens !== undefined
    && turn.totalInputTokens > 0 && turn.cachedInputTokens <= turn.totalInputTokens
    ? 100 * turn.cachedInputTokens / turn.totalInputTokens : undefined
  const sessionCacheHitPercent = stats?.cachedInputTokens !== undefined && stats.totalInputTokens !== undefined
    && stats.totalInputTokens > 0 && stats.cachedInputTokens <= stats.totalInputTokens
    ? 100 * stats.cachedInputTokens / stats.totalInputTokens : undefined
  const sessionTokensPerSecond = stats?.outputTokens !== undefined && stats.outputElapsedMs !== undefined
    && stats.outputTokens > 0 && stats.outputElapsedMs > 0
    ? stats.outputTokens * 1000 / stats.outputElapsedMs : undefined

  return {
    modelRef,
    contextModelRef: context?.modelRef,
    capacity: window,
    safeInputBudget,
    outputReserve: context?.outputReserve,
    usedTokens,
    remainingTokens,
    remainingPercent: remainingTokens !== undefined && window !== undefined ? 100 * remainingTokens / window : undefined,
    estimated: context?.estimated,
    toolContext: context?.toolContext,
    history: context?.history,
    turn,
    turnScope: thread?.running ? 'current' : 'recent',
    turnTotalTokens: total(turn?.totalInputTokens, turn?.outputTokens),
    sessionTotalTokens: sessionTotal || undefined,
    cacheHitPercent,
    tokensPerSecond: elapsedMs && turn?.outputTokens !== undefined ? turn.outputTokens * 1000 / elapsedMs : undefined,
    speedUsesTotalRequestTime: turn?.outputElapsedMs === undefined && turn?.elapsedMs !== undefined,
    sessionCacheHitPercent,
    sessionTokensPerSecond
  }
}
