export type AcpQuotaLimitKind = 'weekly' | 'fiveHour'

export interface AcpQuotaLimit {
  kind: AcpQuotaLimitKind
  remainingPercent?: number
  /** Unix timestamp in milliseconds. */
  resetsAt?: number
  disabled?: boolean
}

export interface AcpQuotaGroup {
  label: string
  /** Model display names or IDs reported by the provider. */
  models: readonly string[]
  limits: readonly AcpQuotaLimit[]
}

export interface AcpQuotaSnapshot {
  groups: readonly AcpQuotaGroup[]
}

const modelSeparators = /[\s._:()\-\p{Dash_Punctuation}]+/gu
const effortSuffix = / (?:none|minimal|low|medium|high|xhigh|extra high|max|ultra|auto|default|thinking)$/u

function normalizeModel(value?: string): string {
  return value?.normalize('NFKC').toLowerCase().replace(modelSeparators, ' ').trim() ?? ''
}

/** Match only a provider-reported model alias. Ambiguous aliases leave the quota unknown. */
export function findAcpQuotaGroup(
  snapshot: AcpQuotaSnapshot | undefined,
  selectedModelId?: string,
  selectedModelName?: string
): AcpQuotaGroup | undefined {
  const id = normalizeModel(selectedModelId)
  const unqualifiedId = normalizeModel(selectedModelId?.split('/').at(-1))
  const aliases = new Set([
    normalizeModel(selectedModelName), id, unqualifiedId,
    id.replace(effortSuffix, ''), unqualifiedId.replace(effortSuffix, '')
  ])
  aliases.delete('')
  const groups = snapshot?.groups.map((group) => ({ group, models: group.models.map(normalizeModel) })) ?? []
  for (const alias of aliases) {
    const matches = groups.filter(({ models }) => models.includes(alias))
    if (matches.length > 1) return undefined
    if (matches.length === 1) return matches[0]?.group
  }
}

export function acpQuotaLimitRemaining(limit?: AcpQuotaLimit): number | undefined {
  const value = limit?.remainingPercent
  return !limit?.disabled && value !== undefined && Number.isFinite(value) && value >= 0 && value <= 100
    ? value
    : undefined
}

/** The indicator represents the tightest reported, applicable limit. */
export function acpQuotaGroupRemaining(group?: AcpQuotaGroup): number | undefined {
  const remaining = group?.limits.flatMap((limit) => {
    const value = acpQuotaLimitRemaining(limit)
    return value === undefined ? [] : [value]
  })
  return remaining?.length ? Math.min(...remaining) : undefined
}

const percentFormatter = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 2 })

export function formatAcpQuotaPercent(value: number): string {
  if (value > 0 && value < 0.01) return '<0.01%'
  if (value > 99.99 && value < 100) return '>99.99%'
  return `${percentFormatter.format(value)}%`
}

export function formatAcpQuotaReset(resetsAt: number | undefined, now: number): string | undefined {
  if (resetsAt === undefined || !Number.isFinite(resetsAt) || resetsAt <= 0) return undefined
  if (resetsAt <= now) return '等待额度更新'
  const minutes = Math.ceil((resetsAt - now) / 60_000)
  const days = Math.floor(minutes / 1440)
  const hours = Math.floor((minutes % 1440) / 60)
  const remainder = minutes % 60
  const duration = [days && `${days} 天`, hours && `${hours} 小时`, remainder && `${remainder} 分钟`]
    .filter(Boolean).join(' ')
  return `约 ${duration}后重置`
}
