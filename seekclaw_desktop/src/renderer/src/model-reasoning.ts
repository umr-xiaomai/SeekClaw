import { ReasoningLevel } from './types'

export interface ModelReasoningCapabilities {
  thinking?: boolean
  reasoning?: boolean
  maxReasoningLevel?: string
  supportedReasoningLevels?: string[] | null
  defaultReasoningLevel?: string | null
}

export interface ResolvedModelReasoning {
  ordinaryLevels: ReasoningLevel[]
  selectionLevels: ReasoningLevel[]
  configuredDefault?: ReasoningLevel | null
  catalogDefault?: ReasoningLevel | null
  source: string
}

export const reasoningLevels: { value: Exclude<ReasoningLevel, ReasoningLevel.None>; label: string; detailLabel: string }[] = [
  { value: ReasoningLevel.Auto, label: '自动', detailLabel: '自动' },
  { value: ReasoningLevel.Minimal, label: '最低', detailLabel: '最低强度 (Minimal)' },
  { value: ReasoningLevel.Low, label: '低', detailLabel: '低强度 (Low)' },
  { value: ReasoningLevel.Medium, label: '中', detailLabel: '中等强度 (Medium)' },
  { value: ReasoningLevel.High, label: '高', detailLabel: '高强度 (High)' },
  { value: ReasoningLevel.XHigh, label: '超高', detailLabel: '超高强度 (X-High)' },
  { value: ReasoningLevel.Max, label: '最大', detailLabel: '最大强度 (Max)' },
  { value: ReasoningLevel.Ultra, label: '极致', detailLabel: '极致强度 (Ultra)' }
]

export const ordinaryReasoningOptions = reasoningLevels.filter(({ value }) =>
  value !== ReasoningLevel.Auto && value !== ReasoningLevel.Ultra)

const unknownModelSelection = [ReasoningLevel.Auto, ReasoningLevel.Ultra]

export function selectableReasoningLevels(levels?: readonly ReasoningLevel[]): ReasoningLevel[] {
  const selectable = levels?.filter(value => reasoningLevels.some(option => option.value === value))
  return selectable?.some(value => value !== ReasoningLevel.Ultra) ? selectable : unknownModelSelection
}

export function supportedReasoningLevels(reasoning?: ResolvedModelReasoning): ReasoningLevel[] {
  return selectableReasoningLevels(reasoning?.selectionLevels)
}

export function normalizeReasoningLevel(value: unknown): Exclude<ReasoningLevel, ReasoningLevel.None> {
  const name = typeof value === 'string' ? value.trim().toLowerCase() : undefined
  return reasoningLevels.find(option => option.value === name)?.value ?? ReasoningLevel.Medium
}

export function effectiveReasoningLevel(requested: ReasoningLevel, supported: ReasoningLevel[]): ReasoningLevel {
  const selected = normalizeReasoningLevel(requested)
  if (supported.includes(selected)) return selected
  const order = ordinaryReasoningOptions.map(option => option.value)
  const medium = order.indexOf(ReasoningLevel.Medium)
  const available = order.filter(level => supported.includes(level))
  return available.sort((a, b) => Math.abs(order.indexOf(a) - medium) - Math.abs(order.indexOf(b) - medium))[0]
    ?? ReasoningLevel.Auto
}
