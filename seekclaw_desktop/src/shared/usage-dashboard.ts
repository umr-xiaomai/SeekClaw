export interface UsageRequestRecord {
  /** Runtime timestamp with its recorded UTC offset. */
  timestamp: string
  provider: string
  model: string
  inputTokens: number
  totalInputTokens: number
  cachedInputTokens: number
  cacheCreationInputTokens: number
  outputTokens: number
  elapsedMs: number
  success: boolean
}

interface UsageAggregateCounts {
  calls: number
  failures: number
  inputTokens: number
  totalInputTokens: number
  cachedInputTokens: number
  cacheCreationInputTokens: number
  outputTokens: number
  totalTokens: number
  avgLatencyMs: number
}

export interface UsageModelAggregate extends UsageAggregateCounts {
  provider: string
  model: string
  /** Fraction of calls that succeeded, between 0 and 1. */
  successRate: number
}

export interface UsageDailyAggregate extends UsageAggregateCounts {
  /** Desktop host's local calendar date (YYYY-MM-DD). */
  date: string
}

export interface UsageDashboardQuery {
  /** One-based, defaults to 1. */
  page?: number
  /** Defaults to 50 and is capped at 100. */
  pageSize?: number
  status?: 'all' | 'success' | 'failure'
  /** Restricts the request log to this local calendar date (YYYY-MM-DD). */
  date?: string
}

export interface UsageDashboardData {
  /** One page of matching records, newest append first. */
  records: UsageRequestRecord[]
  /** All recorded usage grouped by provider and model, independent of request filters. */
  aggregates: UsageModelAggregate[]
  /** All recorded local days, oldest first. Days with no calls are omitted. */
  days: UsageDailyAggregate[]
  /** Total valid records matching the active date and status filters. */
  requestCount: number
}
