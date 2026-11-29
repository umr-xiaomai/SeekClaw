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

export const reasoningLevels = [
  { value: ReasoningLevel.Auto, label: '自动', detailLabel: '自动' },
  { value: ReasoningLevel.None, label: '关闭', detailLabel: '已关闭思考 (None)' },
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

export function supportedReasoningLevels(reasoning?: ResolvedModelReasoning): ReasoningLevel[] {
  return reasoning?.selectionLevels ?? unknownModelSelection
}

export function effectiveReasoningLevel(
  requested: ReasoningLevel, supported: ReasoningLevel[], fallback: ReasoningLevel = ReasoningLevel.Auto
): ReasoningLevel {
  if (supported.includes(requested)) return requested
  if (supported.includes(fallback)) return fallback
  return supported[0] ?? ReasoningLevel.Auto
}
