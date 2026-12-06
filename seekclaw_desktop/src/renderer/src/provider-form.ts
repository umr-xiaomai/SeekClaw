import { toIpcPayload } from '../../shared/ipc'
import type { ProviderFormValue } from './components/ProviderEditorDialog.vue'

export interface ProviderHeaderFields {
  name: string
  value: string
}

type ProviderHeaderErrors = Partial<ProviderHeaderFields>

const httpHeaderToken = /^[!#$%&'*+.^_\x60|~0-9A-Za-z-]+$/
const headerControlCharacters = /[\u0000-\u001f\u007f-\u009f]/
// Keep in sync with Runtime's ProviderRequestHeaders.ForbiddenNames.
const forbiddenHeaderNames = new Set([
  'host', 'content-length', 'connection', 'keep-alive', 'proxy-authenticate', 'proxy-authorization',
  'proxy-connection', 'te', 'trailer', 'transfer-encoding', 'upgrade', 'http2-settings'
])
export const headerControlCharacterError = '请求头不能包含换行或控制字符。'

export function hasHeaderControlCharacters(text: string): boolean {
  return headerControlCharacters.test(text)
}

export function validateProviderHeaders(rows: readonly ProviderHeaderFields[]): {
  headers: Record<string, string> | null
  errors: ProviderHeaderErrors[]
} {
  const entries: [string, string][] = []
  const seen = new Set<string>()
  const errors = rows.map((row): ProviderHeaderErrors => {
    const name = row.name.trim()
    const issue: ProviderHeaderErrors = {}
    if (hasHeaderControlCharacters(row.name)) issue.name = headerControlCharacterError
    if (hasHeaderControlCharacters(row.value)) issue.value = headerControlCharacterError
    // Report invalid text without treating it as a reason to require the other field.
    if ((!name || issue.name) && (!row.value.trim() || issue.value)) return issue

    const nameKey = name.toLowerCase()
    if (!issue.name) {
      if (!name) issue.name = '请输入请求头名称。'
      else if (!httpHeaderToken.test(name)) issue.name = '请求头名称只能包含 HTTP token 字符。'
      else if (forbiddenHeaderNames.has(nameKey)) issue.name = '此请求头由 HTTP 连接管理，不能自定义。'
      else if (seen.has(nameKey)) issue.name = '请求头名称重复（不区分大小写）。'
      else seen.add(nameKey)
    }
    if (!issue.value && !row.value.trim()) issue.value = '请输入请求头值。'
    if (!issue.name && !issue.value) entries.push([name, row.value])
    return issue
  })
  const headers = errors.some(({ name, value }) => name || value) ? null : Object.fromEntries(entries)
  return { headers, errors }
}

type OpenCodePlan = 'go' | 'zen'
type ProviderRoutingFields = Pick<ProviderFormValue, 'kind' | 'baseUrl' | 'modelListUrl' | 'isOpenCode'>
type ProviderUrlField = 'baseUrl' | 'modelListUrl'
const openCodeHost = 'opencode.ai'

function parseUrl(text: string): URL | null {
  try { return new URL(text.trim()) } catch { return null }
}

function officialOpenCodePlan(url: URL | null): OpenCodePlan | null {
  if (!url || url.hostname.replace(/\.+$/, '') !== openCodeHost) return null
  let path = url.pathname
  try { path = decodeURIComponent(path) } catch { /* A malformed escape can follow a plain plan prefix. */ }
  if (/^\/(?:inference|zen)\/go(?:\/|$)/i.test(path)) return 'go'
  if (/^\/(?:inference|zen)(?:\/|$)/i.test(path)) return 'zen'
  return null
}

function isOfficialOpenCodeAuthority(url: URL): boolean {
  return url.protocol === 'https:' && url.hostname === openCodeHost && !url.port && !url.username && !url.password
}

export function providerOpenCodePlan({ isOpenCode, baseUrl }: ProviderRoutingFields): OpenCodePlan | null {
  return isOpenCode ? 'go' : officialOpenCodePlan(parseUrl(baseUrl))
}

export function validateProviderRouting(value: ProviderRoutingFields): Partial<Record<ProviderUrlField, string>> {
  const plan = providerOpenCodePlan(value)
  if (!plan) return {}

  const errors: Partial<Record<ProviderUrlField, string>> = {}
  for (const field of ['baseUrl', 'modelListUrl'] as const) {
    if (field === 'modelListUrl' && !value[field].trim()) continue
    const url = parseUrl(value[field])
    if (!url || !/^https?:\/\/[^/\\]/i.test(value[field].trim())) {
      errors[field] = '请输入完整的 HTTP 或 HTTPS 地址。'
      continue
    }
    const target = officialOpenCodePlan(url)
    if (!target) continue
    if (!isOfficialOpenCodeAuthority(url)) {
      errors[field] = '官方 OpenCode 地址须使用 https://opencode.ai 和默认 HTTPS 端口，不含用户名或密码。'
    } else if (target !== plan) {
      const targetName = target === 'go' ? 'Go' : 'Zen'
      const planName = plan === 'go' ? 'Go' : 'Zen'
      errors[field] = field === 'baseUrl'
        ? '此地址属于 OpenCode Zen。请换成 Go 地址，或关闭「OpenCode Go」以自动使用 Zen。'
        : `此地址属于 OpenCode ${targetName}。请填写 ${planName} 的模型列表地址，或留空自动选择。`
    }
  }
  return errors
}

function isKnownZenUrl(text: string, field: ProviderUrlField): boolean {
  // Match literal known endpoints, without rewriting query strings, credentials, or custom paths.
  const path = /^https:\/\/opencode\.ai(?::443)?(\/[^?#]*)$/i.exec(text.trim())?.[1]?.replace(/\/+$/, '')
  if (!path) return false
  return field === 'baseUrl'
    ? /^\/(?:zen(?:\/v1)?|inference(?:\/(?:v1|openai\/v1|anthropic\/v1|google\/v1beta))?)$/i.test(path)
    : /^\/(?:zen\/models|(?:zen|inference)\/v1\/models)$/i.test(path)
}

export function enableOpenCodeGo(value: ProviderRoutingFields): {
  baseUrl: string
  modelListUrl: string
  appliedBasePreset: boolean
} {
  const appliedBasePreset = !value.baseUrl.trim() || isKnownZenUrl(value.baseUrl, 'baseUrl')
  return {
    baseUrl: appliedBasePreset ? openCodeGoBaseUrl(value.kind) : value.baseUrl,
    modelListUrl: isKnownZenUrl(value.modelListUrl, 'modelListUrl')
      ? `https://${openCodeHost}/inference/go/v1/models`
      : value.modelListUrl,
    appliedBasePreset
  }
}

export function openCodeGoBaseUrl(kind: ProviderFormValue['kind']): string {
  return kind === 'anthropic'
    ? 'https://opencode.ai/inference/go/anthropic/v1'
    : 'https://opencode.ai/inference/go/openai/v1'
}

export function buildProviderPreviewPayload(
  value: Pick<ProviderFormValue, 'id' | 'kind' | 'baseUrl' | 'modelListUrl' | 'apiKey' | 'timeoutSeconds' | 'proxy' | 'isOpenCode' | 'headers'>,
  editingId: string | null
) {
  const { id, kind, baseUrl, modelListUrl, apiKey, timeoutSeconds, proxy, isOpenCode, headers } = value
  return toIpcPayload({
    editingId,
    draft: { id, kind, baseUrl, modelListUrl, apiKey, timeoutSeconds, proxy, isOpenCode, headers }
  })
}

export function buildProviderUpsertPayload(value: ProviderFormValue, editingId: string | null): Record<string, unknown> {
  const { apiKey, models, modelDetails, ...provider } = value
  const parameters: Record<string, unknown> = {
    ...provider,
    models: models.split(/\r?\n|,/).map((model) => model.trim()).filter(Boolean),
    modelDetails: (modelDetails ?? []).map((model) => ({
      ...model,
      reasoning: undefined,
      contextWindow: model.contextWindowAuto === false ? model.contextWindow : undefined,
      maxOutput: model.maxOutputAuto === false ? model.maxOutput : undefined,
      effectiveContextWindow: undefined,
      effectiveMaxOutput: undefined,
      contextWindowSource: undefined,
      maxOutputSource: undefined
    }))
  }
  const key = apiKey.trim()
  if (key) parameters.apiKey = key
  else if (editingId) parameters.clearApiKey = true
  return toIpcPayload(parameters)
}
