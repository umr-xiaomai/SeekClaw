import { appendFile, mkdir, mkdtemp, rm, rmdir, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { readUsageDashboard } from './usage-dashboard.js'

const newRecord = (overrides: Record<string, unknown> = {}): Record<string, unknown> => ({
  timestamp: '2024-06-15T12:00:00+00:00',
  provider: 'provider',
  model: 'model',
  inputTokens: 10,
  totalInputTokens: 14,
  cachedInputTokens: 4,
  cacheCreationInputTokens: 2,
  outputTokens: 3,
  elapsedMs: 30,
  success: true,
  ...overrides
})

function ndjson(...entries: Record<string, unknown>[]): string {
  return entries.map(entry => JSON.stringify(entry)).join('\r\n') + '\r\n'
}

describe('readUsageDashboard', () => {
  let profile: string
  let logDir: string
  let log: string

  beforeEach(async () => {
    vi.stubEnv('TZ', 'UTC')
    profile = await mkdtemp(join(tmpdir(), 'seekclaw-usage-dashboard-'))
    logDir = join(profile, '.seekclaw')
    log = join(logDir, 'usage.jsonl')
    await mkdir(logDir)
  })

  afterEach(async () => {
    vi.unstubAllEnvs()
    await rm(log, { force: true })
    await rmdir(logDir)
    await rmdir(profile)
  })

  it('returns empty data when the log is missing or empty', async () => {
    const empty = { records: [], aggregates: [], days: [], requestCount: 0 }
    expect(await readUsageDashboard(profile)).toEqual(empty)
    await writeFile(log, '')
    expect(await readUsageDashboard(profile)).toEqual(empty)
  })

  it('returns only allowlisted fields and keeps all aggregates when requests are filtered', async () => {
    await writeFile(log, ndjson(
      newRecord({
        inputTokens: 8,
        totalInputTokens: undefined,
        cachedInputTokens: undefined,
        cacheCreationInputTokens: undefined,
        elapsedMs: 90,
        success: false
      }),
      newRecord({ provider: 'other', model: 'model', timestamp: '2024-06-14T12:00:00Z' }),
      newRecord({ cost: 99, ttftMs: 78, requestId: 'private', prompt: 'private', sessionId: 'private' })
    ))

    const all = await readUsageDashboard(profile, { pageSize: 1 })
    expect(all.requestCount).toBe(3)
    expect(all.records).toEqual([newRecord()])
    expect(all.aggregates).toHaveLength(2)
    expect(all.aggregates[0]).toEqual({
      provider: 'provider', model: 'model', calls: 2, failures: 1,
      inputTokens: 18, totalInputTokens: 22, cachedInputTokens: 4, cacheCreationInputTokens: 2,
      outputTokens: 6, totalTokens: 28, avgLatencyMs: 60, successRate: 0.5
    })
    expect(all.days[1]).toEqual({
      date: '2024-06-15', calls: 2, failures: 1,
      inputTokens: 18, totalInputTokens: 22, cachedInputTokens: 4, cacheCreationInputTokens: 2,
      outputTokens: 6, totalTokens: 28, avgLatencyMs: 60
    })

    const failures = await readUsageDashboard(profile, { status: 'failure', date: '2024-06-15' })
    expect(failures.records).toEqual([newRecord({
      inputTokens: 8, totalInputTokens: 8, cachedInputTokens: 0, cacheCreationInputTokens: 0,
      elapsedMs: 90, success: false
    })])
    expect(failures.requestCount).toBe(1)
    expect(failures.aggregates).toEqual(all.aggregates)
    expect(failures.days).toEqual(all.days)

    const successes = await readUsageDashboard(profile, { page: 2, pageSize: 1, status: 'success' })
    expect(successes.records.map(record => record.provider)).toEqual(['other'])
    expect(successes.requestCount).toBe(2)
    expect(await readUsageDashboard(profile, { page: 3, pageSize: 1, status: 'success' })).toMatchObject({
      records: [], requestCount: 2
    })
  })

  it('uses the host calendar for year boundaries, offset timestamps and daylight saving time across 53 weeks', async () => {
    vi.stubEnv('TZ', 'America/Los_Angeles')
    await writeFile(log, ndjson(
      newRecord({ timestamp: '2024-01-01T07:59:59.1234567+00:00' }),
      newRecord({ timestamp: '2024-01-01T00:00:00-08:00' }),
      newRecord({ timestamp: '2024-03-11T06:59:59Z' }),
      newRecord({ timestamp: '2024-03-11T07:00:00Z' }),
      newRecord({ timestamp: '2025-01-05T08:00:00Z' })
    ))

    const result = await readUsageDashboard(profile, { date: '2023-12-31' })
    expect(result.days.map(day => day.date)).toEqual(['2023-12-31', '2024-01-01', '2024-03-10', '2024-03-11', '2025-01-05'])
    expect(result.records.map(record => record.timestamp)).toEqual(['2024-01-01T07:59:59.1234567+00:00'])
    expect(result.requestCount).toBe(1)
    await expect(readUsageDashboard(profile, { date: '2024-02-30' })).rejects.toThrow('Invalid usage date filter')
    await expect(readUsageDashboard(profile, { status: 'invalid' })).rejects.toThrow('Invalid usage status filter')
  })

  it('reads Unicode split across chunks and skips malformed, oversized and in-flight lines', async () => {
    const first = newRecord({ model: 'oldest' })
    const unicode = newRecord({ model: '\u6a21\u578b' })
    const latest = newRecord({ model: 'latest' })
    const partial = JSON.stringify(latest).slice(0, -6)
    const badTimestamp = newRecord({ timestamp: '2024-02-30T12:00:00Z' })
    const suffix = `\r\nnot-json\r\n${ndjson(badTimestamp, latest)}${partial}`
    const unicodeSuffix = JSON.stringify(unicode).split('\u6a21')[1]!
    // Place a chunk boundary after the first byte of the three-byte character.
    const paddingSize = 128 * 1024 - Buffer.byteLength(unicodeSuffix + suffix) - 2 - 2
    const largeLine = 'x'.repeat(paddingSize)
    const logContents = `${ndjson(first)}${ndjson(unicode)}${largeLine}${suffix}`
    await writeFile(log, logContents)

    const result = await readUsageDashboard(profile)
    expect(result.records).toEqual([latest, unicode, first])
    expect(result.requestCount).toBe(3)

    await appendFile(log, JSON.stringify(latest).slice(-6))
    const afterAppend = await readUsageDashboard(profile)
    expect(afterAppend.records).toEqual([latest, latest, unicode, first])
    expect(afterAppend.requestCount).toBe(4)
  })

  it('caps page size and counts matches through a multi-chunk log', async () => {
    const requestTotal = 10_000
    await writeFile(log, ndjson(...Array.from({ length: requestTotal }, (_, index) => newRecord({
      outputTokens: index, success: index % 2 === 0
    }))))

    const result = await readUsageDashboard(profile, { page: 2, pageSize: 10_000, status: 'success' })
    expect(result.records).toHaveLength(100)
    expect(result.records[0]?.outputTokens).toBe(9798)
    expect(result.records.at(-1)?.outputTokens).toBe(9600)
    expect(result.requestCount).toBe(requestTotal / 2)
    expect(result.days[0]).toMatchObject({ calls: requestTotal, failures: requestTotal / 2 })
    expect(result.aggregates[0]).toMatchObject({ calls: requestTotal, successRate: 0.5 })

    const last = await readUsageDashboard(profile, { page: requestTotal, pageSize: 1 })
    expect(last.records[0]?.outputTokens).toBe(0)
    expect(last.requestCount).toBe(requestTotal)
  })
})
