import { constants } from 'node:fs'
import { open, type FileHandle } from 'node:fs/promises'
import { join } from 'node:path'
import type {
  UsageDailyAggregate,
  UsageDashboardData,
  UsageDashboardQuery,
  UsageModelAggregate,
  UsageRequestRecord
} from '../shared/usage-dashboard.js'

type UsageCounts = Omit<UsageDailyAggregate, 'date'>

const chunkBytes = 128 * 1024
const maxLineBytes = 64 * 1024
const newlineByte = 0x0a
const timestampPattern = /^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$/
const utf8 = new TextDecoder('utf-8', { fatal: true })

function isCalendarDate(value: unknown): value is string {
  if (typeof value !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(value)) return false
  const midnight = new Date(`${value}T00:00:00Z`)
  return Number.isFinite(midnight.getTime()) && midnight.toISOString().slice(0, 10) === value
}

function localDate(timestamp: Date): string {
  const year = String(timestamp.getFullYear()).padStart(4, '0')
  const month = String(timestamp.getMonth() + 1).padStart(2, '0')
  const day = String(timestamp.getDate()).padStart(2, '0')
  return `${year}-${month}-${day}`
}

function boundedInteger(value: unknown, fallback: number, max: number): number {
  return typeof value === 'number' && Number.isFinite(value)
    ? Math.min(max, Math.max(1, Math.trunc(value)))
    : fallback
}

function normalizeQuery(query: unknown): Required<Omit<UsageDashboardQuery, 'date'>> & Pick<UsageDashboardQuery, 'date'> {
  if (query === undefined) return { page: 1, pageSize: 50, status: 'all' }
  if (query === null || typeof query !== 'object' || Array.isArray(query)) throw new Error('Invalid usage dashboard query')
  const { page, pageSize, status = 'all', date } = query as Record<string, unknown>
  if (status !== 'all' && status !== 'success' && status !== 'failure') throw new Error('Invalid usage status filter')
  if (date !== undefined && !isCalendarDate(date)) throw new Error('Invalid usage date filter')
  return {
    page: boundedInteger(page, 1, Number.MAX_SAFE_INTEGER),
    pageSize: boundedInteger(pageSize, 50, 100),
    status,
    date
  }
}

function tokenCount(value: unknown): number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : 0
}

function parseRecord(line: Buffer): { record: UsageRequestRecord; date: string } | undefined {
  let value: unknown
  try {
    value = JSON.parse(utf8.decode(line))
  } catch {
    return
  }
  if (value === null || typeof value !== 'object') return
  const entry = value as Record<string, unknown>
  const { timestamp, provider, model, elapsedMs, success } = entry
  if (typeof timestamp !== 'string' || !timestampPattern.test(timestamp) || !isCalendarDate(timestamp.slice(0, 10))) return
  const instant = new Date(timestamp)
  if (!Number.isFinite(instant.getTime()) || typeof provider !== 'string' || typeof model !== 'string' || typeof success !== 'boolean') return

  const inputTokens = tokenCount(entry.inputTokens)
  return {
    date: localDate(instant),
    record: {
      timestamp,
      provider,
      model,
      inputTokens,
      // Match the runtime's fallback for records that predate totalInputTokens.
      totalInputTokens: tokenCount(entry.totalInputTokens) || inputTokens,
      cachedInputTokens: tokenCount(entry.cachedInputTokens),
      cacheCreationInputTokens: tokenCount(entry.cacheCreationInputTokens),
      outputTokens: tokenCount(entry.outputTokens),
      elapsedMs: typeof elapsedMs === 'number' && Number.isFinite(elapsedMs) && elapsedMs >= 0 ? elapsedMs : 0,
      success
    }
  }
}

function newCounts(): UsageCounts {
  return {
    calls: 0,
    failures: 0,
    inputTokens: 0,
    totalInputTokens: 0,
    cachedInputTokens: 0,
    cacheCreationInputTokens: 0,
    outputTokens: 0,
    totalTokens: 0,
    avgLatencyMs: 0
  }
}

function addRecord(counts: UsageCounts, record: UsageRequestRecord): void {
  counts.calls++
  if (!record.success) counts.failures++
  counts.inputTokens += record.inputTokens
  counts.totalInputTokens += record.totalInputTokens
  counts.cachedInputTokens += record.cachedInputTokens
  counts.cacheCreationInputTokens += record.cacheCreationInputTokens
  counts.outputTokens += record.outputTokens
  counts.totalTokens = counts.totalInputTokens + counts.outputTokens
  counts.avgLatencyMs += (record.elapsedMs - counts.avgLatencyMs) / counts.calls
}

/** Walk the size snapshot backwards, retaining at most one line across chunks. */
async function scanNewestFirst(file: FileHandle, size: number, visit: (line: Buffer) => void): Promise<void> {
  const chunk = Buffer.allocUnsafe(chunkBytes)
  const carry = Buffer.allocUnsafe(maxLineBytes)
  let carryLength = 0

  for (let end = size; end > 0;) {
    const length = Math.min(chunk.length, end)
    const start = end - length
    let read = 0
    while (read < length) {
      const { bytesRead } = await file.read(chunk, read, length - read, start + read)
      if (bytesRead === 0) throw new Error('Usage log changed during read')
      read += bytesRead
    }

    const bytes = chunk.subarray(0, length)
    let lineEnd = length
    while (lineEnd > 0) {
      const newline = bytes.lastIndexOf(newlineByte, lineEnd - 1)
      const partStart = newline + 1
      const lineLength = lineEnd - partStart + carryLength
      // A line without a delimiter may continue in the next (earlier) chunk.
      if (newline === -1) {
        if (lineLength <= maxLineBytes) bytes.copy(carry, maxLineBytes - lineLength, 0, lineEnd)
        carryLength = Math.min(lineLength, maxLineBytes + 1)
        break
      }
      if (lineLength > 0 && lineLength <= maxLineBytes) {
        if (carryLength === 0) {
          visit(bytes.subarray(partStart, lineEnd))
        } else {
          bytes.copy(carry, maxLineBytes - lineLength, partStart, lineEnd)
          visit(carry.subarray(maxLineBytes - lineLength))
        }
      }
      carryLength = 0
      lineEnd = newline
    }
    end = start
  }

  if (carryLength > 0 && carryLength <= maxLineBytes) visit(carry.subarray(maxLineBytes - carryLength))
}

export async function readUsageDashboard(userProfile: string, query?: unknown): Promise<UsageDashboardData> {
  const { page, pageSize, status, date } = normalizeQuery(query)
  const offset = (page - 1) * pageSize
  const result: UsageDashboardData = { records: [], aggregates: [], days: [], requestCount: 0 }
  const byModel = new Map<string, UsageModelAggregate>()
  const byDay = new Map<string, UsageDailyAggregate>()

  let file: FileHandle
  try {
    file = await open(join(userProfile, '.seekclaw', 'usage.jsonl'), constants.O_RDONLY | (constants.O_NONBLOCK ?? 0))
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'ENOENT') return result
    throw new Error('Could not read the local usage log')
  }

  try {
    const stat = await file.stat()
    if (!stat.isFile()) throw new Error('Usage log is not a regular file')
    await scanNewestFirst(file, stat.size, line => {
      const parsed = parseRecord(line)
      if (!parsed) return
      const { record, date: recordDate } = parsed
      const modelKey = JSON.stringify([record.provider, record.model])
      let model = byModel.get(modelKey)
      if (!model) {
        model = { ...newCounts(), provider: record.provider, model: record.model, successRate: 0 }
        byModel.set(modelKey, model)
      }
      addRecord(model, record)

      let day = byDay.get(recordDate)
      if (!day) {
        day = { ...newCounts(), date: recordDate }
        byDay.set(recordDate, day)
      }
      addRecord(day, record)

      if (date !== undefined && date !== recordDate) return
      if (status !== 'all' && record.success !== (status === 'success')) return
      if (result.requestCount >= offset && result.records.length < pageSize) result.records.push(record)
      result.requestCount++
    })
  } catch {
    throw new Error('Could not read the local usage log')
  } finally {
    await file.close()
  }

  result.aggregates = [...byModel.values()].sort((a, b) => b.totalTokens - a.totalTokens)
  for (const model of result.aggregates) model.successRate = (model.calls - model.failures) / model.calls
  result.days = [...byDay.values()].sort((a, b) => a.date.localeCompare(b.date))
  return result
}
