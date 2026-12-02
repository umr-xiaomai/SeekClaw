export interface AcpStatus {
  enabled: boolean
  available: boolean
  executablePath?: string
  resolvedExecutablePath?: string
  version?: string
  switching?: boolean
  detail?: string
}

export interface AcpHistoryOption {
  messageId: number
  preview: string
}

export type AcpHistoryPreview = { required: false } | {
  required: true
  text: string
  revision: string
  options: AcpHistoryOption[]
}

export const MAX_ACP_HISTORY_SELECTION = 8

export function isAcpHistoryConfirmationRequired(message: {
  event: string
  details?: Record<string, unknown>
}): boolean {
  return message.event === 'error' && message.details?.code === 'acp_history_confirmation_required'
}

export function decodeAcpHistoryPreview(value: unknown): AcpHistoryPreview | undefined {
  if (!record(value)) return
  if (value.required === false) return { required: false }
  if (value.required !== true || !usableText(value.text) || !usableText(value.revision)) return
  const options: AcpHistoryOption[] = []
  const seen = new Set<number>()
  if (Array.isArray(value.options)) {
    for (const item of value.options) {
      if (!record(item) || typeof item.messageId !== 'number' || !Number.isSafeInteger(item.messageId)
        || item.messageId <= 0 || seen.has(item.messageId) || !usableText(item.preview)) continue
      seen.add(item.messageId)
      options.push({ messageId: item.messageId, preview: item.preview })
    }
  }
  return { required: true, text: value.text, revision: value.revision, options }
}

function usableText(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0
}

export type AcpMode = 'plan' | 'default' | 'accept-edits' | 'auto'
export interface AcpChoice { id: string; name: string }
interface AcpModeChoice extends AcpChoice { id: AcpMode }

const legacyAcpModes: AcpModeChoice[] = [{ id: 'plan', name: 'Plan' }, { id: 'default', name: 'Default' }]

export function isAcpMode(value: unknown): value is AcpMode {
  return value === 'plan' || value === 'default' || value === 'accept-edits' || value === 'auto'
}

export function acpModeChoices(options?: AcpSessionOptions): readonly AcpModeChoice[] {
  return options?.modes ?? legacyAcpModes
}

export function resolveAcpMode(options?: AcpSessionOptions, selected?: AcpMode): AcpMode | undefined {
  const modes = acpModeChoices(options)
  const has = (id: AcpMode) => modes.some((mode) => mode.id === id)
  if (selected && has(selected)) return selected
  // Probe metadata belongs to a temporary session. Only an explicit choice opts into auto-approval.
  return has('plan') ? 'plan' : has('default') ? 'default' : undefined
}
export interface AcpSessionOptions {
  modes?: AcpModeChoice[]
  models: AcpChoice[]
  reasoning: AcpChoice[]
  currentModeId?: AcpMode
  currentModelId?: string
  currentReasoningId?: string
  defaultModelId?: string
  defaultReasoningId?: string
  supportsImages?: boolean
}

export function isAcpMethod(method: string): boolean {
  return /^acp[./]/i.test(method.trim())
}

export function isLocalAcpEvent(message: {
  event: string
  requestMethod?: string
  details?: Record<string, unknown>
}): boolean {
  return isAcpMethod(message.event) || isAcpMethod(message.requestMethod ?? '') || message.details?.backend === 'acp'
}

export function stampClientSurface(
  params: Record<string, unknown> | undefined,
  surface: 'desktop' | 'lan'
): Record<string, unknown> {
  const stamped = { ...params, clientSurface: surface } as Record<string, unknown>
  if (surface === 'lan') {
    delete stamped.acpHistoryRevision
    delete stamped.acpHistoryMessageIds
    delete stamped.acpMode
    delete stamped.acpModel
    delete stamped.acpReasoning
  }
  return stamped
}

export function decodeAcpStatus(value: unknown): AcpStatus | undefined {
  if (!record(value) || typeof value.enabled !== 'boolean' || typeof value.available !== 'boolean') return
  return {
    enabled: value.enabled,
    available: value.available,
    switching: value.switching === true,
    executablePath: text(value.executablePath),
    resolvedExecutablePath: text(value.resolvedExecutablePath),
    version: text(value.version),
    detail: text(value.detail)
  }
}

function record(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === 'object' && !Array.isArray(value)
}

function text(value: unknown): string | undefined {
  return typeof value === 'string' && value.length > 0 ? value : undefined
}

function choices(value: unknown, idKey: string): AcpChoice[] {
  if (!Array.isArray(value)) return []
  return value.flatMap((item) => {
    if (!record(item)) return []
    if (Array.isArray(item.options)) return choices(item.options, idKey)
    const id = text(item[idKey]) ?? text(item.id)
    return id ? [{ id, name: text(item.name) ?? id }] : []
  })
}

/** Consume ACP session state and standard select config options as reported by the daemon. */
export function decodeAcpSession(details: Record<string, unknown>): AcpSessionOptions {
  const modes = record(details.modes) ? details.modes : undefined
  const models = record(details.models) ? details.models : undefined
  const configs = Array.isArray(details.configOptions) ? details.configOptions.filter(record) : []
  const config = (category: string) => configs.find((option) => option.category === category || option.id === category)
  const reasoning = config('thought_level')
  const model = config('model')
  const mode = config('mode')
  const modeList = Array.isArray(mode?.options) ? mode.options : modes?.availableModes ?? details.modes
  const currentMode = mode?.currentValue ?? modes?.currentModeId
  const images = record(details.promptCapabilities) ? details.promptCapabilities.image : details.supportsImages
  return {
    modes: Array.isArray(modeList) ? choices(modeList, Array.isArray(mode?.options) ? 'value' : 'id')
      .filter((choice): choice is AcpModeChoice => isAcpMode(choice.id)) : undefined,
    models: model ? choices(model.options, 'value') : choices(models?.availableModels ?? details.models, 'modelId'),
    reasoning: choices(reasoning?.options, 'value'),
    currentModeId: isAcpMode(currentMode) ? currentMode : undefined,
    currentModelId: text(model?.currentValue ?? models?.currentModelId),
    currentReasoningId: text(reasoning?.currentValue),
    ...(text(details.defaultModelId) ? { defaultModelId: text(details.defaultModelId) } : {}),
    ...(text(details.defaultReasoningId) ? { defaultReasoningId: text(details.defaultReasoningId) } : {}),
    supportsImages: typeof images === 'boolean' ? images : undefined
  }
}

export interface AcpContextUsage { used: number; size: number }

export function decodeAcpUsage(details: unknown): AcpContextUsage | undefined {
  if (!record(details)) return
  const { used, size } = details
  if (typeof used !== 'number' || !Number.isSafeInteger(used) || used < 0
    || typeof size !== 'number' || !Number.isSafeInteger(size) || size <= 0) return
  return { used, size }
}
