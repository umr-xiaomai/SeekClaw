import { ref } from 'vue'
import { describe, expect, it, vi } from 'vitest'
import type { DaemonMessage } from '../../shared/ipc'
import { accumulateTurnUsage, buildContextWindowView, findContextWindowCapacity, readContextUsage } from './context-window'
import { createDaemonEventHandler } from './daemon-event-handler'
import { beginThreadSessionReload, type RuntimeSessionWithUsage } from './session-sync'
import type { ThreadItem } from './types'

const modelRef = 'supplier/model'
const snapshot = { modelRef, contextWindow: 128_000, usedTokens: 43_000, estimated: false,
  toolContext: { toolCount: 2, callCount: 3, tokens: 11_500 } }
const requestHistory = {
  originalMessages: 13, summaries: 1, toolResults: 2, images: 0, omittedImages: 3,
  imageOmissions: [{ reason: 'model', count: 1 }, { reason: 'budget', count: 2 }]
}
const firstRequest = { inputTokens: 1_000, totalInputTokens: 40_000, outputTokens: 100,
  cachedInputTokens: 39_000, elapsedMs: 2_000, reasoningTokens: 50 }
const secondRequest = { inputTokens: 2_000, totalInputTokens: 43_000, outputTokens: 200,
  cachedInputTokens: 41_000, elapsedMs: 4_000 }

function mainRequest(step: number, metrics: Record<string, unknown>): Record<string, unknown> {
  return { ...metrics, requestUsage: { ...metrics, step } }
}

function thread(fields: Partial<ThreadItem> = {}): ThreadItem {
  return { id: 'thread', title: 'task', sessionId: 'session', modelRef, messages: [], updatedAt: 0, ...fields }
}

function history(fields: Partial<RuntimeSessionWithUsage> = {}): RuntimeSessionWithUsage {
  return {
    id: 'session', modelRef, title: 'task', createdAt: '2026-10-01T00:00:00Z', updatedAt: '2026-10-01T00:00:00Z',
    messages: [], totalInputTokens: 129_000, outputTokens: 731, ...fields
  }
}

describe('Composer context metrics', () => {
  it('shows only directory capacity for a blank or legacy session', () => {
    const catalog = [{ ref: 'other/model', effectiveContextWindow: 2_000_000 }, { ref: modelRef, effectiveContextWindow: 128_000 }]
    const capacity = findContextWindowCapacity(catalog, modelRef.toUpperCase())
    expect(capacity).toBe(128_000)
    const blank = buildContextWindowView(thread(), modelRef, capacity)
    expect(blank).toMatchObject({ capacity: 128_000, usedTokens: undefined, remainingPercent: undefined, turnTotalTokens: undefined })
    const legacy = thread({ stats: { totalInputTokens: 950_000, outputTokens: 8_000 } })
    expect(buildContextWindowView(legacy, modelRef, capacity)).toMatchObject({
      capacity: 128_000, usedTokens: undefined, remainingTokens: undefined, sessionTotalTokens: 958_000
    })
  })

  it('keeps a request snapshot separate from totals across multiple model steps and across the session', () => {
    const active = thread({ running: true, requestId: 3, activeTurnToken: 'run', contextUsage: snapshot,
      stats: { totalInputTokens: 329_000, outputTokens: 731 } })
    accumulateTurnUsage(active, 3, mainRequest(1, firstRequest))
    accumulateTurnUsage(active, 3, mainRequest(2, secondRequest))
    const view = buildContextWindowView(active, modelRef, 200_000)
    expect(view).toMatchObject({
      capacity: 128_000, usedTokens: 43_000, remainingTokens: 85_000, remainingPercent: 66.40625,
      turnTotalTokens: 83_300, sessionTotalTokens: 329_731, tokensPerSecond: 50, speedUsesTotalRequestTime: true,
      toolContext: snapshot.toolContext,
      turn: { totalInputTokens: 83_000, outputTokens: 300, inputTokens: 3_000, elapsedMs: 6_000 }
    })
    expect(view.cacheHitPercent).toBeCloseTo(100 * 80_000 / 83_000)
    expect(view.turn?.reasoningTokens).toBeUndefined()
    expect(view.turn?.cacheCreationInputTokens).toBeUndefined()
  })

  it('separates a restored turn from a pending live request and shows elapsed-only samples', () => {
    const owner = thread()
    const saved = { totalInputTokens: 1200, outputTokens: 80, cachedInputTokens: 0, elapsedMs: 2400 }
    expect(beginThreadSessionReload(owner)(history({ contextUsage: snapshot, turnUsage: saved }))).toBe(true)
    expect(buildContextWindowView(owner, modelRef)).toMatchObject({
      turnScope: 'recent', turnTotalTokens: 1280, cacheHitPercent: 0, speedUsesTotalRequestTime: true
    })
    const superseded = beginThreadSessionReload(owner)
    owner.running = true
    expect(buildContextWindowView(owner, modelRef)).toMatchObject({ turnScope: 'current', turn: undefined })
    owner.requestId = 8
    // Generic counters can contain a synthetic zero. Only explicit request fields count here.
    accumulateTurnUsage(owner, 8, { inputTokens: 0, outputTokens: 0, requestUsage: { step: 1, elapsedMs: 33 } })
    accumulateTurnUsage(owner, 8, { requestUsage: { step: 1, elapsedMs: 33 } })
    accumulateTurnUsage(owner, 8, { requestUsage: { step: 2, totalInputTokens: 90, outputTokens: 2, elapsedMs: 67 } })
    expect(buildContextWindowView(owner, modelRef)).toMatchObject({
      turnScope: 'current', turn: { elapsedMs: 100 }, turnTotalTokens: undefined, tokensPerSecond: undefined
    })
    expect(owner.turnUsage?.metrics).toEqual({ elapsedMs: 100 })
    owner.running = false
    expect(superseded(history({ turnUsage: saved }))).toBe(false)
    expect(beginThreadSessionReload(owner)(history({ contextUsage: snapshot, turnUsage: null }))).toBe(true)
    expect(buildContextWindowView(owner, modelRef)).toMatchObject({
      turnScope: 'recent', turn: undefined, usedTokens: snapshot.usedTokens, sessionTotalTokens: 129_731
    })
  })

  it('shows the actual fallback window and clears it after selecting even that same fallback model explicitly', () => {
    const actual = 'backup/fallback'
    const contextUsage = { ...snapshot, modelRef: actual, boundModelRef: modelRef, contextWindow: 96_000 }
    const loaded = thread()
    expect(beginThreadSessionReload(loaded)(history({ contextUsage }))).toBe(true)
    expect(buildContextWindowView(loaded, modelRef, 128_000)).toMatchObject({
      contextModelRef: actual, capacity: 96_000, usedTokens: 43_000, remainingTokens: 53_000
    })
    expect(buildContextWindowView(loaded, actual, 128_000)).toMatchObject({
      contextModelRef: undefined, capacity: 128_000, usedTokens: undefined, remainingTokens: undefined
    })
    loaded.contextUsage = readContextUsage({ ...contextUsage, contextWindow: undefined })
    expect(buildContextWindowView(loaded, modelRef, 128_000)).toMatchObject({
      contextModelRef: actual, capacity: undefined, usedTokens: 43_000, remainingTokens: undefined
    })
  })

  it('retains the first TTFT and sums only measured streaming intervals across tool steps', () => {
    const active = thread({ running: true, requestId: 3, activeTurnToken: 'live' })
    accumulateTurnUsage(active, 3, mainRequest(1, { ...firstRequest, ttftMs: 1500, outputElapsedMs: 500 }))
    accumulateTurnUsage(active, 3, mainRequest(2, { ...secondRequest, ttftMs: 1500, outputElapsedMs: 2500 }))
    expect(buildContextWindowView(active, modelRef)).toMatchObject({
      tokensPerSecond: 100, speedUsesTotalRequestTime: false,
      turn: { ttftMs: 1500, elapsedMs: 6000, outputElapsedMs: 3000 }
    })
    accumulateTurnUsage(active, 3, mainRequest(3, firstRequest))
    expect(buildContextWindowView(active, modelRef)).toMatchObject({
      tokensPerSecond: 50, speedUsesTotalRequestTime: true, turn: { ttftMs: 1500 }
    })
  })

  it('reports turn and session cache/speed metrics independently', () => {
    const active = thread({
      running: true, requestId: 3, activeTurnToken: 'live',
      stats: { totalInputTokens: 100_000, cachedInputTokens: 80_000, outputTokens: 1_000, outputElapsedMs: 5_000 }
    })
    accumulateTurnUsage(active, 3, mainRequest(1, { ...firstRequest, outputElapsedMs: 250 }))
    const view = buildContextWindowView(active, modelRef)
    expect(view.turn).toMatchObject({ outputElapsedMs: 250 })
    expect(view.tokensPerSecond).toBe(400)
    expect(view.cacheHitPercent).toBeCloseTo(97.5)
    expect(view.sessionTokensPerSecond).toBe(200)
    expect(view.sessionCacheHitPercent).toBe(80)
  })

  it('reports remaining context on the raw window while exposing the input budget', () => {
    const budgeted = {
      ...snapshot, contextWindow: 1_000_000, safeInputBudget: 870_500, outputReserve: 128_000, usedTokens: 542_550
    }
    const parsed = readContextUsage(budgeted)
    expect(parsed).toMatchObject({ safeInputBudget: 870_500, outputReserve: 128_000 })
    const view = buildContextWindowView(thread({ contextUsage: parsed }), modelRef)
    expect(view).toMatchObject({
      capacity: 1_000_000, safeInputBudget: 870_500, outputReserve: 128_000,
      usedTokens: 542_550, remainingTokens: 457_450, estimated: false
    })
    expect(view.remainingPercent).toBeCloseTo(100 * 457_450 / 1_000_000)
    expect(readContextUsage({ ...snapshot, safeInputBudget: -1, outputReserve: '384000' })).toEqual(readContextUsage(snapshot))
  })

  it('guards model changes and requests with missing or invalid usage', () => {
    const active = thread({ running: true, requestId: 3, activeTurnToken: 'old', contextUsage: snapshot })
    accumulateTurnUsage(active, 3, mainRequest(1, { ...firstRequest, outputElapsedMs: 500 }))
    expect(buildContextWindowView(active, modelRef).tokensPerSecond).toBe(200)
    active.activeTurnToken = 'new'
    active.requestId = 4
    expect(buildContextWindowView(active, 'supplier/new', 98_000)).toMatchObject({
      capacity: 98_000, usedTokens: undefined, remainingPercent: undefined, toolContext: undefined, turn: undefined
    })
    accumulateTurnUsage(active, 4, mainRequest(1, { inputTokens: 4, outputTokens: 2, cachedInputTokens: 12 }))
    expect(buildContextWindowView(active, modelRef)).toMatchObject({ turnTotalTokens: undefined, cacheHitPercent: undefined })
    expect(readContextUsage({ ...snapshot, usedTokens: -5 })).toBeUndefined()
    active.contextUsage = readContextUsage({ ...snapshot, contextWindow: null, usedTokens: 0, estimated: true })
    expect(buildContextWindowView(active, modelRef, 200_000)).toMatchObject({
      capacity: 200_000, usedTokens: 0, remainingPercent: 100, estimated: true
    })
  })
})

describe('Native request history details', () => {
  it('restores counts for the actual request, including zero, and respects the bound model', () => {
    const owner = thread()
    const fallback = { ...snapshot, modelRef: 'backup/fallback', boundModelRef: modelRef, history: requestHistory }
    expect(beginThreadSessionReload(owner)(history({ contextUsage: fallback }))).toBe(true)
    expect(buildContextWindowView(owner, modelRef)).toMatchObject({
      contextModelRef: 'backup/fallback', history: requestHistory
    })
    expect(buildContextWindowView(owner, 'backup/fallback').history).toBeUndefined()
    expect(buildContextWindowView({ ...owner, hasStarted: false }, modelRef).history).toBeUndefined()
  })

  it.each([undefined, null, [], {}, { images: '3', summaries: -1, toolResults: 0.5, originalMessages: Infinity }])(
    'preserves token metrics with legacy or unusable history (%j)', (history) => {
      const parsed = readContextUsage({ ...snapshot, history })
      expect(parsed).toEqual(readContextUsage(snapshot))
      expect(parsed?.history).toBeUndefined()
    }
  )

  it('decodes partial counts and groups future image omission reasons', () => {
    const parsed = readContextUsage({ ...snapshot, history: {
      originalMessages: 7, toolResults: Number.MAX_SAFE_INTEGER + 1, images: 0, omittedImages: 8,
      imageOmissions: [
        null, { reason: 'model', count: -1 }, { reason: 'budget', count: '1' },
        { reason: 'recency', count: 1 }, { reason: 'budget', count: 1 },
        { reason: 'checkpoint', count: 2 }, { reason: 'recency', count: 1 },
        { reason: 'future-reason', count: 2 }, { count: 1 }
      ]
    } })
    expect(parsed?.history).toEqual({
      originalMessages: 7, images: 0, omittedImages: 8,
      imageOmissions: [
        { reason: 'recency', count: 2 }, { reason: 'budget', count: 1 },
        { reason: 'checkpoint', count: 2 }, { reason: 'other', count: 3 }
      ]
    })
  })
})

describe('Composer context usage routing', () => {
  it('tracks the owning live request without an assistant bubble, and ignores stale or mismatched events', () => {
    const active = thread({ id: 'other', sessionId: 'other-session', running: true, requestId: 1 })
    const owner = thread({ running: true, hasStarted: false, requestId: 3, activeTurnToken: 'run' })
    const handler = createDaemonEventHandler({
      threads: ref([active, owner]), activeThreadId: ref(active.id), projects: ref([]),
      handleScheduleUpdated: vi.fn(), scrollToBottom: vi.fn(), reloadThreadSession: vi.fn(),
      rememberFinishedRequest: vi.fn(), isFinishedRequest: (_thread, id) => id === 2,
      scheduleQueuedDrain: vi.fn(), reloadBackgroundThreadIfIdle: vi.fn()
    })
    const usage = { event: 'usage', data: modelRef, requestMethod: 'chat', id: 3, sessionId: 'session' } as const
    const fallback = { ...snapshot, modelRef: 'backup/fallback', boundModelRef: modelRef, history: requestHistory }
    handler({ ...usage, details: { ...firstRequest, outputElapsedMs: 300 } }) // auxiliary usage before the first main step
    expect(owner.turnUsage).toBeUndefined()
    handler({ ...usage, details: {
      ...mainRequest(1, firstRequest), outputElapsedMs: 500, contextUsage: { ...fallback, usedTokens: 40_000 }
    } })
    handler({ ...usage, details: { ...mainRequest(2, secondRequest), outputElapsedMs: 2_500 } })
    handler({ ...usage, details: { ...firstRequest, requestUsage: null } })
    handler({ ...usage, event: 'context_usage' as DaemonMessage['event'], details: { contextUsage: fallback } })
    handler({ ...usage, id: 2, details: { ...secondRequest, contextUsage: { ...snapshot, usedTokens: 5 } } })
    handler({ ...usage, id: 1, sessionId: 'wrong', details: { ...secondRequest, contextUsage: snapshot } })
    handler({ ...usage, id: 4, details: { ...secondRequest, contextUsage: { ...snapshot, usedTokens: 6 } } })
    expect(owner.hasStarted).toBe(true)
    expect(owner.contextUsage).toEqual(fallback)
    expect(buildContextWindowView(owner, modelRef)).toMatchObject({
      contextModelRef: 'backup/fallback', history: requestHistory
    })
    expect(owner.turnUsage).toMatchObject({ requestId: 3, steps: [1, 2], metrics: { totalInputTokens: 83_000, outputTokens: 300 } })
    expect(owner.stats).toMatchObject({ totalInputTokens: 163_000, outputTokens: 500, outputElapsedMs: 5_300 })
    expect(active.turnUsage).toBeUndefined()
    expect(active.contextUsage).toBeUndefined()
  })

  it('restores telemetry only from current history and leaves live/model changes intact', () => {
    const owner = thread()
    const stale = beginThreadSessionReload(owner)
    const recent = beginThreadSessionReload(owner)
    expect(stale(history({ contextUsage: { ...snapshot, usedTokens: 8 } }))).toBe(false)
    expect(recent(history({ contextUsage: snapshot, turnUsage: secondRequest }))).toBe(true)
    expect(owner.contextUsage).toEqual(snapshot)
    expect(owner.turnUsage?.metrics).toMatchObject(secondRequest)
    expect(buildContextWindowView(owner, modelRef).sessionTotalTokens).toBe(129_731)

    const superseded = beginThreadSessionReload(owner)
    owner.modelRef = 'supplier/new'
    expect(superseded(history())).toBe(false)
    expect(owner.modelRef).toBe('supplier/new')
    expect(buildContextWindowView(owner, owner.modelRef).usedTokens).toBeUndefined()

    owner.modelRef = modelRef
    const live = beginThreadSessionReload(owner)
    owner.running = true
    expect(live(history({ contextUsage: null }))).toBe(false)
    expect(owner.contextUsage).toEqual(snapshot)
  })
})
