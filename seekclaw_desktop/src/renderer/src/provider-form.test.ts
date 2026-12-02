import { describe, expect, it } from 'vitest'
import { ref } from 'vue'
import type { ModelDetailConfig } from './components/ModelConfigModal.vue'
import type { ProviderFormValue } from './components/ProviderEditorDialog.vue'
import { buildProviderUpsertPayload } from './provider-form'

function providerForm(overrides: Partial<ProviderFormValue> = {}): ProviderFormValue {
  return {
    id: 'example', name: 'Example', kind: 'openai', baseUrl: 'https://example.invalid/v1',
    modelListUrl: '', apiKey: '', models: '', enabled: true, priority: 0,
    timeoutSeconds: 120, proxy: '', promptCaching: true, ...overrides
  }
}

describe('buildProviderUpsertPayload', () => {
  it('detaches reasoning levels from models returned by provider.models.preview before crossing IPC', () => {
    const modelList = ref<ModelDetailConfig[]>(JSON.parse(`[
      {
        "id": "example-auto",
        "catalogCapabilities": {
          "protocol": "openai", "supportsReasoning": true,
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
          protocol: 'openai', supportsReasoning: true,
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
