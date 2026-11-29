import { describe, expect, it } from 'vitest'
import {
  buildDailyUsage, cacheHitRate, groupUsage, heatBlockCount, heatDayDate, heatScale,
  HEATMAP_DAYS, localDay, makeHeatBlock, recordUsage
} from './usage-dashboard-utils'

const tokenFields = {
  inputTokens: 1000,
  totalInputTokens: 1000,
  cachedInputTokens: 700,
  cacheCreationInputTokens: 100,
  outputTokens: 50
}

function calendarDay(year: number, month: number, date: number) {
  return localDay(new Date(year, month - 1, date, 12))
}

describe('usage dashboard totals', () => {
  it('uses gross input to normalize both inclusive and disjoint provider counts', () => {
    const expected = { calls: 1, failures: 0, input: 200, totalInput: 1000, cached: 700, cacheWrite: 100, output: 50, tokens: 1050 }
    expect(recordUsage({ ...tokenFields, success: true })).toEqual(expected)
    expect(recordUsage({ ...tokenFields, success: true, inputTokens: 200 })).toEqual(expected)
    expect(cacheHitRate(expected)).toBe(0.7)
  })

  it('uses recorded input for legacy records without gross input', () => {
    expect(recordUsage({ inputTokens: 23, outputTokens: 7, success: false })).toEqual({
      calls: 1, failures: 1, input: 23, totalInput: 23, cached: 0, cacheWrite: 0, output: 7, tokens: 30
    })
  })

  it('groups shared model names and weights latency by calls', () => {
    const sources = [
      { ...tokenFields, provider: 'one', model: 'shared', calls: 3, failures: 1, avgLatencyMs: 1200 },
      { ...tokenFields, provider: 'two', model: 'shared', calls: 1, failures: 0, avgLatencyMs: 400 }
    ]
    expect(groupUsage(sources, 'model')).toMatchObject([
      { name: 'shared', providers: ['one', 'two'], calls: 4, failures: 1, tokens: 2100, avgLatencyMs: 1000 }
    ])
    expect(groupUsage(sources, 'provider').map(group => group.name)).toEqual(['one', 'two'])
  })
})

describe('usage heatmap', () => {
  it('creates adjacent 53-week Monday-first ranges with blank future cells and real month labels', () => {
    const today = calendarDay(2026, 11, 25)
    const daily = buildDailyUsage([
      { date: '2026-11-25', ...tokenFields, calls: 2 },
      { date: '2025-11-23', ...tokenFields, calls: 2 },
      { date: '2026-11-29', ...tokenFields, calls: 999 }
    ], [])
    const max = heatScale(daily, today, 'requests')
    expect(max).toBe(2)
    expect(heatBlockCount(daily, today)).toBe(2)
    const recent = makeHeatBlock(daily, today, 0, 'requests', max)
    const older = makeHeatBlock(daily, today, 1, 'requests', max)
    expect(recent.cells).toHaveLength(HEATMAP_DAYS)
    expect(recent.start).toBe(older.end + 1)
    expect(heatDayDate(recent.start).getUTCDay()).toBe(1)
    expect(heatDayDate(recent.end).getUTCDay()).toBe(0)
    expect(recent.cells.filter(cell => cell.future).map(cell => cell.key)).toEqual([
      '2026-11-26', '2026-11-27', '2026-11-28', '2026-11-29'
    ])
    expect(recent.cells.find(cell => cell.day === today)?.level).toBe(4)
    expect(older.cells.at(-1)?.level).toBe(4)
    expect(recent.totals.calls).toBe(2)
    expect(recent.months).toContainEqual({ column: 49, month: 11 })
  })

  it('keeps zero-activity cells neutral and uses a fixed percentage scale for cache hits', () => {
    const today = calendarDay(2026, 11, 25)
    const daily = buildDailyUsage([{ date: '2026-11-25', ...tokenFields, cachedInputTokens: 500, calls: 1 }], [])
    const block = makeHeatBlock(daily, today, 0, 'cache', heatScale(daily, today, 'cache'))
    expect(block.cells.find(cell => cell.day === today)?.level).toBe(2)
    expect(block.cells.find(cell => cell.day === today - 1)?.level).toBe(0)
  })

  it('uses the supplied daily totals independently of a paged log and rejects invalid dates', () => {
    const records = [{ ...tokenFields, timestamp: '2026-11-25T12:00:00', success: true }]
    const daily = buildDailyUsage([
      { date: '2026-02-30', calls: 7 },
      { date: '2026-11-25', calls: 57 }
    ], records)
    expect(daily.size).toBe(1)
    expect(daily.get(calendarDay(2026, 11, 25))?.calls).toBe(57)
    expect(buildDailyUsage(undefined, records).get(calendarDay(2026, 11, 25))?.calls).toBe(1)
  })
})
