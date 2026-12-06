import { describe, expect, it } from 'vitest'
import { ref } from 'vue'
import type { ModelDetailConfig } from './components/ModelConfigModal.vue'
import type { ProviderFormValue } from './components/ProviderEditorDialog.vue'
import {
  buildProviderPreviewPayload, buildProviderUpsertPayload, enableOpenCodeGo, headerControlCharacterError,
  openCodeGoBaseUrl, providerOpenCodePlan, validateProviderHeaders, validateProviderRouting
} from './provider-form'

function providerForm(overrides: Partial<ProviderFormValue> = {}): ProviderFormValue {
  return {
    id: 'example', name: 'Example', kind: 'openai', baseUrl: 'https://example.invalid/v1',
    modelListUrl: '', apiKey: '', models: '', enabled: true, priority: 0,
    timeoutSeconds: 120, proxy: '', promptCaching: true, isOpenCode: false, headers: {}, ...overrides
  }
}

describe('buildProviderUpsertPayload', () => {
  it('round-trips model routing metadata and detaches reasoning levels from the preview before crossing IPC', () => {
    const modelList = ref<ModelDetailConfig[]>(JSON.parse(`[
      {
        "id": "example-auto",
        "catalogCapabilities": {
          "protocol": "openai", "openCodeDialect": "openai-responses", "openCodePlan": "go",
          "temperatureSupported": false, "routeFingerprint": "fixture-route", "supportsReasoning": true,
          "supportedReasoningLevels": ["low", "high"], "defaultReasoningLevel": "low"
        },
        "capabilities": { "supportedReasoningLevels": ["high"], "defaultReasoningLevel": "high" },
        "reasoning": { "ordinaryLevels": ["high"], "selectionLevels": ["high"], "source": "manual" },
        "contextWindow": 128000, "contextWindowAuto": true, "effectiveContextWindow": 128000,
        "contextWindowSource": "detected", "detectedContextWindow": 128000,
        "maxOutput": 16000, "maxOutputAuto": false, "effectiveMaxOutput": 16000, "maxOutputSource": "manual"
      },
      {
        "id": "example-null", "catalogCapabilities": null,
        "capabilities": { "supportedReasoningLevels": null, "defaultReasoningLevel": null }
      }
    ]`))
    const value = providerForm({
      isOpenCode: true, baseUrl: openCodeGoBaseUrl('openai'),
      models: ' example-auto,\r\n example-null\n ',
      modelDetails: modelList.value.map((model) => ({ ...model }))
    })
    const catalog = { ...value.modelDetails?.[0]?.catalogCapabilities }
    expect(() => structuredClone(catalog)).toThrow()

    const payload = structuredClone(buildProviderUpsertPayload(value, null))

    expect(payload.models).toEqual(['example-auto', 'example-null'])
    expect(payload.modelDetails).toStrictEqual([
      {
        id: 'example-auto',
        catalogCapabilities: {
          protocol: 'openai', openCodeDialect: 'openai-responses', openCodePlan: 'go',
          temperatureSupported: false, routeFingerprint: 'fixture-route', supportsReasoning: true,
          supportedReasoningLevels: ['low', 'high'], defaultReasoningLevel: 'low'
        },
        capabilities: { supportedReasoningLevels: ['high'], defaultReasoningLevel: 'high' },
        contextWindowAuto: true, detectedContextWindow: 128000,
        maxOutput: 16000, maxOutputAuto: false
      },
      {
        id: 'example-null', catalogCapabilities: null,
        capabilities: { supportedReasoningLevels: null, defaultReasoningLevel: null }
      }
    ])
  })

  it('preserves the add and edit semantics for API keys', () => {
    const added = buildProviderUpsertPayload(providerForm({ apiKey: '  ' }), null)
    expect(added).not.toHaveProperty('apiKey')
    expect(added).not.toHaveProperty('clearApiKey')

    const cleared = buildProviderUpsertPayload(providerForm({ apiKey: '  ' }), 'example')
    expect(cleared).not.toHaveProperty('apiKey')
    expect(cleared).toHaveProperty('clearApiKey', true)

    const replaced = buildProviderUpsertPayload(providerForm({ apiKey: '  fake-key  ' }), 'example')
    expect(replaced).toHaveProperty('apiKey', 'fake-key')
    expect(replaced).not.toHaveProperty('clearApiKey')
  })
})

describe('provider request options', () => {
  it('sends the unsaved switch and custom headers in both save and preview', () => {
    const draftHeaders = ref({ 'User-Agent': 'Manual Agent', 'X-OpenCode-Session': '$SESSION_ID', 'X-Project': 'fixture' })
    const value = providerForm({ isOpenCode: true, headers: draftHeaders.value, apiKey: 'fixture-key' })
    const saved = structuredClone(buildProviderUpsertPayload(value, 'example'))
    const preview = structuredClone(buildProviderPreviewPayload(value, 'example'))
    draftHeaders.value['X-Project'] = 'next draft'
    const headers = { 'User-Agent': 'Manual Agent', 'X-OpenCode-Session': '$SESSION_ID', 'X-Project': 'fixture' }

    expect(saved).toMatchObject({ isOpenCode: true, headers, apiKey: 'fixture-key', modelListUrl: '' })
    expect(preview).toEqual({
      editingId: 'example',
      draft: {
        id: 'example', kind: 'openai', baseUrl: 'https://example.invalid/v1', modelListUrl: '',
        apiKey: 'fixture-key', timeoutSeconds: 120, proxy: '', isOpenCode: true, headers
      }
    })
  })

  it('sends an empty header map and a false switch after clearing an existing provider', () => {
    const value = providerForm({ modelListUrl: 'https://example.invalid/model-catalog', apiKey: '' })
    const expected = { isOpenCode: false, modelListUrl: value.modelListUrl }
    const saved = buildProviderUpsertPayload(value, 'example')
    const { draft } = buildProviderPreviewPayload(value, 'example')

    expect(saved).toMatchObject({ ...expected, clearApiKey: true })
    expect(saved.headers).toStrictEqual({})
    expect(draft).toMatchObject({ ...expected, apiKey: '' })
    expect(draft.headers).toStrictEqual({})
  })

  it('uses the Go preset URL for the selected API protocol', () => {
    expect(openCodeGoBaseUrl('openai')).toBe('https://opencode.ai/inference/go/openai/v1')
    expect(openCodeGoBaseUrl('anthropic')).toBe('https://opencode.ai/inference/go/anthropic/v1')
  })
})

describe('OpenCode routing', () => {
  it.each([
    ['https://opencode.ai/inference/openai/v1', 'zen'],
    ['https://opencode.ai/zen/v1/', 'zen'],
    ['https://opencode.ai/inference/go/anthropic/v1', 'go'],
    ['https://opencode.ai/zen/go/v1', 'go'],
    ['https://example.invalid/inference/go/openai/v1', null],
    ['https://opencode.ai.example.invalid/inference', null]
  ] as const)('automatically detects %s with the switch off', (baseUrl, plan) => {
    const value = providerForm({ baseUrl })
    expect(providerOpenCodePlan(value)).toBe(plan)
    expect(validateProviderRouting(value)).toEqual({})
  })

  it.each(['', 'https://opencode.ai/zen', 'https://opencode.ai/inference/openai/v1/'])('fills or migrates %j to Go', (baseUrl) => {
    const value = providerForm({ kind: 'anthropic', baseUrl, isOpenCode: true, modelListUrl: 'https://opencode.ai/inference/v1/models' })
    const { appliedBasePreset, ...urls } = enableOpenCodeGo(value)
    expect(appliedBasePreset).toBe(true)
    expect(urls).toEqual({
      baseUrl: 'https://opencode.ai/inference/go/anthropic/v1',
      modelListUrl: 'https://opencode.ai/inference/go/v1/models'
    })
    expect(validateProviderRouting({ ...value, ...urls })).toEqual({})
  })

  it('keeps custom proxy and catalog drafts intact', () => {
    const value = providerForm({ isOpenCode: true, modelListUrl: 'https://example.invalid/catalog?service=go' })
    expect(enableOpenCodeGo(value)).toEqual({
      baseUrl: value.baseUrl, modelListUrl: value.modelListUrl, appliedBasePreset: false
    })
    const migrated = enableOpenCodeGo({ ...value, baseUrl: 'https://opencode.ai/inference/v1' })
    expect(migrated.modelListUrl).toBe(value.modelListUrl)
    expect(validateProviderRouting(value)).toEqual({})
  })

  it('keeps existing official Go and implicit model-list URLs intact', () => {
    const baseUrl = openCodeGoBaseUrl('anthropic')
    expect(enableOpenCodeGo(providerForm({ baseUrl }))).toEqual({
      baseUrl, modelListUrl: '', appliedBasePreset: false
    })
  })

  it('preserves unrecognized official URLs and asks for a matching plan before preview or save', () => {
    const value = providerForm({
      isOpenCode: true, baseUrl: 'https://opencode.ai/inference/openai/v1?draft=1',
      modelListUrl: 'https://opencode.ai/inference/custom-catalog'
    })
    expect(enableOpenCodeGo(value)).toEqual({
      baseUrl: value.baseUrl, modelListUrl: value.modelListUrl, appliedBasePreset: false
    })
    expect(validateProviderRouting(value)).toEqual({
      baseUrl: expect.stringContaining('关闭「OpenCode Go」'), modelListUrl: expect.stringContaining('留空自动选择')
    })
    expect(validateProviderRouting({ ...value, isOpenCode: false })).toEqual({})
    expect(validateProviderRouting({ ...value, isOpenCode: false, modelListUrl: 'https://opencode.ai/inference/go/v1/models' }))
      .toEqual({ modelListUrl: expect.stringContaining('Zen 的模型列表地址') })
  })

  it.each([
    ['opencode.ai/inference/go', 'HTTP 或 HTTPS'],
    ['http://opencode.ai/inference/go', '默认 HTTPS 端口'],
    ['https://opencode.ai:8443/inference/go', '默认 HTTPS 端口'],
    ['https://user@opencode.ai/inference/go', '不含用户名或密码']
  ])('reports malformed or invalid official Go URLs (%s)', (baseUrl, message) => {
    expect(validateProviderRouting(providerForm({ baseUrl, isOpenCode: true })))
      .toEqual({ baseUrl: expect.stringContaining(message) })
  })
})

describe('validateProviderHeaders', () => {
  it('skips blank rows and preserves literal header values', () => {
    const result = validateProviderHeaders([
      { name: '', value: '' },
      { name: '   ', value: ' ' },
      { name: ' X-Session.ID_2 ', value: 'session-$SESSION_ID' },
      { name: '__proto__', value: 'fixture' },
      { name: 'User-Agent', value: '  manual-agent  ' }
    ])

    expect(result.headers).toStrictEqual({
      'X-Session.ID_2': 'session-$SESSION_ID', ['__proto__']: 'fixture', 'User-Agent': '  manual-agent  '
    })
    expect(result.errors).toEqual([{}, {}, {}, {}, {}])
  })

  it('marks incomplete rows, invalid names, and case-insensitive duplicate names', () => {
    const result = validateProviderHeaders([
      { name: 'X-Session', value: 'one' },
      { name: 'x-session', value: 'two' },
      { name: '', value: 'value' },
      { name: 'X-Incomplete', value: '' },
      { name: 'X Invalid:', value: 'value' }
    ])

    expect(result.headers).toBeNull()
    expect(result.errors).toEqual([
      {}, { name: '请求头名称重复（不区分大小写）。' }, { name: '请输入请求头名称。' },
      { value: '请输入请求头值。' }, { name: '请求头名称只能包含 HTTP token 字符。' }
    ])
  })

  it.each([
    'Host', 'CONTENT-Length', 'Connection', 'Keep-Alive', 'Proxy-Authenticate', 'Proxy-Authorization',
    'Proxy-Connection', 'TE', 'Trailer', 'Transfer-Encoding', 'Upgrade', 'HTTP2-Settings'
  ])('rejects connection-managed header %s without exposing its value', (name) => {
    expect(validateProviderHeaders([{ name: ` ${name} `, value: 'fixture-secret' }])).toEqual({
      headers: null,
      errors: [{ name: '此请求头由 HTTP 连接管理，不能自定义。' }]
    })
  })

  it.each(['\r', '\n', '\t', '\0', '\x1f', '\x7f', '\x85'])('rejects controls in either field (%j)', (control) => {
    const result = validateProviderHeaders([
      { name: 'X-Header' + control, value: 'value' },
      { name: '', value: control }
    ])

    expect(result.headers).toBeNull()
    expect(result.errors).toEqual([{ name: headerControlCharacterError }, { value: headerControlCharacterError }])
  })
})
