export type UsageMetric = 'tokens' | 'requests' | 'cache'

interface TokenCounts {
  inputTokens?: number
  totalInputTokens?: number
  cachedInputTokens?: number
  cacheCreationInputTokens?: number
  outputTokens?: number
  totalTokens?: number
}

interface AggregateCounts extends TokenCounts {
  calls: number
  failures?: number
  avgLatencyMs?: number
}

export interface UsageTotals {
  calls: number
  failures: number
  input: number
  totalInput: number
  cached: number
  cacheWrite: number
  output: number
  tokens: number
}

export interface UsageGroup extends UsageTotals {
  key: string
  name: string
  providers: string[]
  models: string[]
  avgLatencyMs?: number
}

interface UsageDailyCounts extends AggregateCounts {
  date: string
}

export interface UsageHeatDay {
  day: number
  key: string
  totals: UsageTotals
  level: number
  future: boolean
}

export const HEATMAP_WEEKS = 53
export const HEATMAP_DAYS = HEATMAP_WEEKS * 7
const DAY_MS = 86_400_000

export function blankUsage(): UsageTotals {
  return { calls: 0, failures: 0, input: 0, totalInput: 0, cached: 0, cacheWrite: 0, output: 0, tokens: 0 }
}

export function addUsage(target: UsageTotals, source: UsageTotals): UsageTotals {
  for (const key of Object.keys(target) as (keyof UsageTotals)[]) target[key] += source[key]
  return target
}

function tokenCounts(source: TokenCounts) {
  const cached = source.cachedInputTokens ?? 0
  const cacheWrite = source.cacheCreationInputTokens ?? 0
  const output = source.outputTokens ?? 0
  const fallbackInput = source.inputTokens ?? 0
  const totalInput = source.totalInputTokens || (source.totalTokens ? Math.max(0, source.totalTokens - output) : 0) || fallbackInput
  // The raw input field is inclusive on some providers. Recorded gross input, when
  // present, can be split consistently for both inclusive and disjoint providers.
  const input = source.totalInputTokens || source.totalTokens
    ? Math.max(0, totalInput - cached - cacheWrite)
    : fallbackInput
  return { input, totalInput, cached, cacheWrite, output, tokens: source.totalTokens ?? (totalInput + output) }
}

export function recordUsage(source: TokenCounts & { success: boolean }): UsageTotals {
  return { ...tokenCounts(source), calls: 1, failures: source.success ? 0 : 1 }
}

export function aggregateUsage(source: AggregateCounts): UsageTotals {
  return { ...tokenCounts(source), calls: source.calls, failures: source.failures ?? 0 }
}

export function cacheHitRate(totals: UsageTotals): number | undefined {
  return totals.totalInput ? Math.min(1, totals.cached / totals.totalInput) : undefined
}

export function groupUsage(
  sources: readonly (AggregateCounts & { provider: string; model: string })[],
  dimension: 'provider' | 'model'
): UsageGroup[] {
  const groups = new Map<string, { usage: UsageTotals; providers: Set<string>; models: Set<string>; elapsed: number; timed: number }>()
  for (const source of sources) {
    const name = source[dimension]
    let group = groups.get(name)
    if (!group) {
      group = { usage: blankUsage(), providers: new Set(), models: new Set(), elapsed: 0, timed: 0 }
      groups.set(name, group)
    }
    addUsage(group.usage, aggregateUsage(source))
    if (source.provider) group.providers.add(source.provider)
    if (source.model) group.models.add(source.model)
    if (source.avgLatencyMs != null && Number.isFinite(source.avgLatencyMs) && source.avgLatencyMs >= 0) {
      group.elapsed += source.avgLatencyMs * source.calls
      group.timed += source.calls
    }
  }
  return Array.from(groups, ([name, group]) => ({
    ...group.usage,
    key: name,
    name: name || '未知',
    providers: [...group.providers].sort(),
    models: [...group.models].sort(),
    avgLatencyMs: group.timed ? group.elapsed / group.timed : undefined
  })).sort((a, b) => b.tokens - a.tokens || b.calls - a.calls || a.name.localeCompare(b.name))
}

// Treat local calendar dates as UTC ordinals for DST-safe date arithmetic.
export function localDay(date = new Date()): number {
  return Date.UTC(date.getFullYear(), date.getMonth(), date.getDate()) / DAY_MS
}

export function heatDayDate(day: number): Date {
  return new Date(day * DAY_MS)
}

function parseDay(key: string): number | undefined {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(key)) return undefined
  const day = Date.parse(`${key}T00:00:00Z`) / DAY_MS
  return Number.isFinite(day) && heatDayDate(day).toISOString().slice(0, 10) === key ? day : undefined
}

export function buildDailyUsage(
  days: readonly UsageDailyCounts[] | undefined,
  records: readonly (TokenCounts & { timestamp: string; success: boolean })[]
): Map<number, UsageTotals> {
  const daily = new Map<number, UsageTotals>()
  if (days) {
    for (const point of days) {
      const day = parseDay(point.date)
      if (day != null) daily.set(day, aggregateUsage(point))
    }
  } else {
    for (const record of records) {
      const day = localDay(new Date(record.timestamp))
      if (Number.isFinite(day)) daily.set(day, addUsage(daily.get(day) ?? blankUsage(), recordUsage(record)))
    }
  }
  return daily
}

export function latestHeatWeek(today: number): number {
  const weekday = heatDayDate(today).getUTCDay()
  return today - ((weekday + 6) % 7)
}

function metricValue(totals: UsageTotals, metric: UsageMetric): number {
  if (metric === 'requests') return totals.calls
  if (metric === 'cache') return cacheHitRate(totals) ?? 0
  return totals.tokens
}

export function heatScale(daily: ReadonlyMap<number, UsageTotals>, today: number, metric: UsageMetric): number {
  if (metric === 'cache') return 1
  let max = 0
  for (const [day, totals] of daily) {
    if (day <= today) max = Math.max(max, metricValue(totals, metric))
  }
  return max
}

export function heatBlockCount(daily: ReadonlyMap<number, UsageTotals>, today: number): number {
  let earliest = today
  for (const [day, totals] of daily) {
    if (totals.calls || totals.tokens || totals.cached) earliest = Math.min(earliest, day)
  }
  const latestEnd = latestHeatWeek(today) + 6
  return 1 + Math.floor((latestEnd - earliest) / HEATMAP_DAYS)
}

export function makeHeatBlock(
  daily: ReadonlyMap<number, UsageTotals>, today: number, index: number, metric: UsageMetric, max: number
) {
  const end = latestHeatWeek(today) + 6 - index * HEATMAP_DAYS
  const start = end - HEATMAP_DAYS + 1
  const totals = blankUsage()
  const months: { column: number; month: number }[] = []
  const cells: UsageHeatDay[] = []
  for (let day = start; day <= end; day += 1) {
    const date = heatDayDate(day)
    const future = day > today
    const usage = (future ? undefined : daily.get(day)) ?? blankUsage()
    addUsage(totals, usage)
    const value = metricValue(usage, metric)
    const ratio = max > 0 ? value / max : 0
    const level = ratio > 0 ? Math.min(4, Math.ceil((metric === 'cache' ? ratio : Math.sqrt(ratio)) * 4)) : 0
    if (date.getUTCDate() === 1) months.push({ column: Math.floor((day - start) / 7) + 1, month: date.getUTCMonth() + 1 })
    cells.push({ day, key: date.toISOString().slice(0, 10), totals: usage, level, future })
  }
  return { start, end, shownEnd: Math.min(end, today), totals, months, cells }
}
