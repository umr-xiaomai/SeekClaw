import { toIpcPayload } from '../../shared/ipc'
import type { ProviderFormValue } from './components/ProviderEditorDialog.vue'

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
