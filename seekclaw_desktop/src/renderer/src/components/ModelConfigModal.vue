<script setup lang="ts">
import { Save, X } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { normalizeReasoningLevel, ordinaryReasoningOptions, type ModelReasoningCapabilities, type ResolvedModelReasoning } from '../model-reasoning'
import { ReasoningLevel } from '../types'
import AppOverlay from './AppOverlay.vue'
import ComboboxInput, { ComboboxOption } from './ComboboxInput.vue'
import FieldLabel from './FieldLabel.vue'
import SelectMenu from './SelectMenu.vue'

const tokenPresets: ComboboxOption[] = [
  { value: 128000, label: '128K', description: '128,000 Tokens' },
  { value: 256000, label: '256K', description: '256,000 Tokens' },
  { value: 384000, label: '384K', description: '384,000 Tokens' },
  { value: 512000, label: '512K', description: '512,000 Tokens' },
  { value: 1000000, label: '1M', description: '1,000,000 Tokens' },
  { value: 1500000, label: '1.5M', description: '1,500,000 Tokens' },
  { value: 2000000, label: '2M', description: '2,000,000 Tokens' }
]

export type ModelCapacitySource = 'manual' | 'detected' | 'builtin' | 'estimate'

export interface ModelDetailConfig {
  id: string
  alias?: string
  contextWindow?: number
  maxOutput?: number
  effectiveContextWindow?: number
  effectiveMaxOutput?: number
  contextWindowSource?: ModelCapacitySource
  maxOutputSource?: ModelCapacitySource
  vision?: boolean
  contextWindowAuto?: boolean
  maxOutputAuto?: boolean
  detectedContextWindow?: number | null
  detectedMaxOutput?: number | null
  capabilities?: ModelReasoningCapabilities
  reasoning?: ResolvedModelReasoning
  catalogCapabilities?: Pick<ModelReasoningCapabilities, 'supportedReasoningLevels' | 'defaultReasoningLevel'>
    & { protocol?: string; supportsReasoning?: boolean } | null
  subAgentEnabled?: boolean | null
}

const props = defineProps<{
  open: boolean
  model: ModelDetailConfig | null
}>()

const emit = defineEmits<{
  close: []
  save: [value: ModelDetailConfig]
}>()

const form = reactive({
  id: '',
  alias: '',
  contextWindow: 0,
  maxOutput: 0,
  contextWindowAuto: true, maxOutputAuto: true
})

const capacityError = ref('')
const capacityLabels: Record<ModelCapacitySource, string> = {
  manual: '手动设置', detected: '供应商检测', builtin: '内置目录', estimate: '估算值'
}

const firstInput = ref<HTMLInputElement | null>(null)
const contextWindowField = ref<HTMLLabelElement | null>(null)
const maxOutputField = ref<HTMLLabelElement | null>(null)
const defaultReasoning = ref('auto')
const manualLevels = ref(false)
const selectedLevels = ref<ReasoningLevel[]>([])
const subAgentEligibility = ref('unset')
const subAgentOptions = [
  { value: 'unset', label: '待确认' },
  { value: 'enabled', label: '可用作备选' },
  { value: 'disabled', label: '不用作备选' }
]
const defaultOptions = computed(() => [
  { value: 'auto', label: '跟随 Runtime 默认值' },
  ...ordinaryReasoningOptions.filter(({ value }) => defaultReasoning.value === value
    || (manualLevels.value ? selectedLevels.value : props.model?.reasoning?.ordinaryLevels)?.includes(value)),
  ...(defaultReasoning.value === ReasoningLevel.Ultra ? [{ value: ReasoningLevel.Ultra, label: 'Ultra（现有默认值）' }] : [])
])
const resolvedLevelLabels = computed(() => (props.model?.reasoning?.ordinaryLevels ?? []).flatMap(value => {
  const option = ordinaryReasoningOptions.find(option => option.value === value)
  return option ? [option.label] : []
}).join('、') || '自动')
const sourceLabels: Record<string, string> = { catalog: '供应商目录', builtin: '内置规则', manual: '手动配置', rejected: '接口未接受强度参数' }
const resolvedSource = computed(() => sourceLabels[props.model?.reasoning?.source ?? ''] ?? '暂无已确认的普通档')

function close(): void {
  emit('close')
}

function handleSave(): void {
  const isValid = (value: number): boolean => Number.isSafeInteger(value) && value > 0 && value <= 2_147_483_647
  const invalidContext = !form.contextWindowAuto && !isValid(form.contextWindow)
  const invalidOutput = !form.maxOutputAuto && !isValid(form.maxOutput)
  if (invalidContext || invalidOutput) {
    capacityError.value = '请为手动容量字段输入有效的正整数。'
    const field = invalidContext ? contextWindowField : maxOutputField
    void nextTick(() => field.value?.control?.focus())
    return
  }
  capacityError.value = ''
  const previousDefault = props.model?.capabilities?.defaultReasoningLevel
  const selectedDefault = defaultReasoning.value === 'auto' ? null : defaultReasoning.value
  const defaultValue = manualLevels.value && selectedDefault !== previousDefault
    && selectedDefault !== null && selectedDefault !== ReasoningLevel.Medium
    && !selectedLevels.value.some(level => level === selectedDefault) ? null : selectedDefault
  emit('save', {
    ...props.model,
    id: form.id,
    alias: form.alias?.trim() || undefined,
    contextWindow: form.contextWindowAuto ? undefined : form.contextWindow,
    maxOutput: form.maxOutputAuto ? undefined : form.maxOutput,
    contextWindowAuto: form.contextWindowAuto, maxOutputAuto: form.maxOutputAuto,
    effectiveContextWindow: form.contextWindowAuto ? props.model?.effectiveContextWindow : form.contextWindow,
    effectiveMaxOutput: form.maxOutputAuto ? props.model?.effectiveMaxOutput : form.maxOutput,
    contextWindowSource: form.contextWindowAuto ? props.model?.contextWindowSource : 'manual',
    maxOutputSource: form.maxOutputAuto ? props.model?.maxOutputSource : 'manual',
    subAgentEnabled: subAgentEligibility.value === 'unset' ? props.model?.subAgentEnabled : subAgentEligibility.value === 'enabled',
    catalogCapabilities: props.model?.catalogCapabilities,
    reasoning: props.model?.reasoning,
    capabilities: {
      ...props.model?.capabilities,
      defaultReasoningLevel: defaultValue,
      supportedReasoningLevels: manualLevels.value ? [...selectedLevels.value] : null
    }
  })
}

function handleKeydown(event: KeyboardEvent): void {
  if (event.key === 'Escape') close()
  if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') {
    event.preventDefault()
    handleSave()
  }
}

watch(() => props.open, (open) => {
  if (!open) {
    document.removeEventListener('keydown', handleKeydown)
    return
  }
  if (props.model) {
    form.id = props.model.id
    form.alias = props.model.alias ?? ''
    form.contextWindowAuto = props.model.contextWindowAuto ?? true
    form.maxOutputAuto = props.model.maxOutputAuto ?? true
    form.contextWindow = form.contextWindowAuto ? 0 : props.model.contextWindow ?? 0
    form.maxOutput = form.maxOutputAuto ? 0 : props.model.maxOutput ?? 0
    capacityError.value = ''

    const capabilities = props.model.capabilities
    manualLevels.value = capabilities?.supportedReasoningLevels != null
    selectedLevels.value = ordinaryReasoningOptions.map(({ value }) => value)
      .filter(value => capabilities?.supportedReasoningLevels?.includes(value))
    defaultReasoning.value = capabilities?.defaultReasoningLevel == null
      ? ReasoningLevel.Auto : normalizeReasoningLevel(capabilities.defaultReasoningLevel)
    subAgentEligibility.value = props.model.subAgentEnabled == null ? 'unset' : props.model.subAgentEnabled ? 'enabled' : 'disabled'
  }
  document.addEventListener('keydown', handleKeydown)
  void nextTick(() => firstInput.value?.focus())
}, { immediate: true })

onBeforeUnmount(() => document.removeEventListener('keydown', handleKeydown))
</script>

<template>
  <Teleport to="body">
    <Transition name="modal-fade">
      <AppOverlay kind="modal" v-if="open && model" class="modal-backdrop model-config-backdrop" @mousedown.self="close">
        <form
          class="model-config-dialog"
          role="dialog"
          aria-modal="true"
          aria-labelledby="model-config-title"
          novalidate
          @submit.prevent="handleSave"
        >
          <header class="model-config-header">
            <div>
              <h2 id="model-config-title">配置模型参数</h2>
            </div>
            <button class="icon-button" type="button" title="关闭" aria-label="关闭" @click="close">
              <X :size="18" />
            </button>
          </header>

          <div class="model-config-body">
            <div class="model-identity">
              <label class="form-field">
                <FieldLabel en="Model ID" zh="模型 ID" help="模型的原生唯一标识符，不可修改。" required />
                <input :value="form.id" class="form-input" readonly tabindex="-1" />
              </label>
              <label class="form-field">
                <FieldLabel en="Display Alias" zh="显示别名" help="在任务会话与模型切换器中展示的易读别名；留空则直接展示模型原生 ID。" />
                <input
                  ref="firstInput"
                  v-model="form.alias"
                  class="form-input"
                  placeholder="可选，例如 快速模型 / Flash"
                  autocomplete="off"
                />
              </label>
            </div>

            <div class="model-parameters">
              <section class="model-capacity" aria-labelledby="model-capacity-title">
                <h3 id="model-capacity-title">容量参数 <small>Tokens</small></h3>

                <div class="capacity-card">
                  <FieldLabel
                    en="Context Window"
                    zh="上下文长度"
                    help="会话上下文的 Token 上限。可输入数值或从下拉菜单选预设。"
                    required
                  />
                  <label class="config-check capacity-auto">
                    <input v-model="form.contextWindowAuto" type="checkbox" aria-label="自动解析上下文长度"> 自动
                  </label>
                  <div v-if="form.contextWindowAuto" class="capacity-reading">
                    <strong v-if="model.effectiveContextWindow">{{ model.effectiveContextWindow.toLocaleString() }}</strong>
                    <small>{{ model.contextWindowSource ? capacityLabels[model.contextWindowSource] : '保存后由 Runtime 重新解析' }}</small>
                  </div>
                  <label v-else ref="contextWindowField" class="capacity-entry">
                    <span class="sr-only">上下文长度 (Tokens)</span>
                    <ComboboxInput v-model="form.contextWindow" :options="tokenPresets" placeholder="例如 1000000" />
                  </label>
                </div>

                <div class="capacity-card">
                  <FieldLabel
                    en="Max Output"
                    zh="最大输出"
                    help="单次回复的 Token 上限。可输入数值或从下拉菜单选预设。"
                    required
                  />
                  <label class="config-check capacity-auto">
                    <input v-model="form.maxOutputAuto" type="checkbox" aria-label="自动解析最大输出"> 自动
                  </label>
                  <div v-if="form.maxOutputAuto" class="capacity-reading">
                    <strong v-if="model.effectiveMaxOutput">{{ model.effectiveMaxOutput.toLocaleString() }}</strong>
                    <small>{{ model.maxOutputSource ? capacityLabels[model.maxOutputSource] : '保存后由 Runtime 重新解析' }}</small>
                  </div>
                  <label v-else ref="maxOutputField" class="capacity-entry">
                    <span class="sr-only">最大输出 (Tokens)</span>
                    <ComboboxInput v-model="form.maxOutput" :options="tokenPresets" placeholder="例如 128000" />
                  </label>
                </div>

                <p v-if="capacityError" class="model-context-hint capacity-error" role="alert">{{ capacityError }}</p>
                <small class="model-context-hint">当会话估算 Tokens 接近该上下文长度时，运行时会自动压缩较早的历史消息。</small>
              </section>

              <section class="model-reasoning" aria-labelledby="model-reasoning-title">
                <h3 id="model-reasoning-title">思考能力</h3>
                <div class="reasoning-select-row">
                  <span class="reasoning-field-label">默认思考强度</span>
                  <SelectMenu v-model="defaultReasoning" :options="defaultOptions" label="默认思考强度" />
                </div>
                <fieldset class="reasoning-fieldset" aria-describedby="model-reasoning-source">
                  <legend class="sr-only">支持的普通档</legend>
                  <div class="reasoning-level-heading">
                    <span class="reasoning-field-label" aria-hidden="true">支持的普通档</span>
                    <label class="config-check">
                      <input v-model="manualLevels" type="checkbox" /> 手动声明普通档
                    </label>
                  </div>
                  <small id="model-reasoning-source" class="model-context-hint">{{ resolvedSource }}：{{ resolvedLevelLabels }}</small>
                  <div v-if="manualLevels" class="reasoning-checks">
                    <label v-for="level in ordinaryReasoningOptions" :key="level.value" class="config-check">
                      <input v-model="selectedLevels" type="checkbox" :value="level.value" />
                      {{ level.label }}
                    </label>
                  </div>
                </fieldset>
                <div class="reasoning-select-row reasoning-delegation">
                  <span class="reasoning-field-label">作为 Ultra 备选模型</span>
                  <SelectMenu v-model="subAgentEligibility" :options="subAgentEligibility === 'unset' ? subAgentOptions : subAgentOptions.slice(1)"
                    label="作为 Ultra 备选模型" />
                </div>
                <small class="model-context-hint">Ultra 会直接处理简单任务。需要委派时，由模型选择最少够用的子代理，每回合最多 10 个。</small>
              </section>
            </div>
          </div>

          <footer class="model-config-footer">
            <span>按 Ctrl + Enter 保存</span>
            <div class="footer-buttons">
              <button class="secondary-button" type="button" @click="close">取消</button>
              <button class="secondary-button primary-action" type="submit">
                <Save :size="15" /> 保存配置
              </button>
            </div>
          </footer>
        </form>
      </AppOverlay>
    </Transition>
  </Teleport>
</template>

<style scoped>
.model-config-backdrop {
  z-index: 210;
  grid-template-columns: minmax(0, 1fr);
  grid-template-rows: minmax(0, 1fr);
  padding: 20px;
  background: rgb(0 0 0 / 36%);
  backdrop-filter: blur(3px);
}

.model-config-dialog {
  display: flex;
  flex-direction: column;
  width: min(100%, 720px);
  min-width: 0;
  max-height: min(100%, 760px);
  background: var(--modal-surface);
  border: 1px solid var(--border);
  border-radius: var(--radius-dialog, 16px);
  box-shadow: var(--dialog-shadow, var(--shadow));
  overflow: hidden;
}

.model-config-header,
.model-config-footer {
  display: flex;
  flex: none;
  align-items: center;
  justify-content: space-between;
  gap: 8px 16px;
  padding-inline: 20px;
}

.model-config-header {
  padding-block: 12px 8px;
}

.model-config-header h2 {
  margin: 0;
  font-size: var(--text-base-plus);
  font-weight: var(--font-weight-bold);
  color: var(--text);
  letter-spacing: -0.01em;
}

.model-config-body {
  flex: 0 1 auto;
  min-height: 0;
  padding: 4px 20px 16px;
  overflow: auto;
  scroll-padding-block: 8px;
}

.model-identity,
.model-parameters {
  display: grid;
  align-items: start;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px 16px;
}

.model-identity {
  padding-bottom: 12px;
  border-bottom: 1px solid var(--border);
}

.model-parameters {
  grid-template-columns: minmax(0, 0.9fr) minmax(0, 1.1fr);
  padding-top: 12px;
}

.model-capacity,
.model-reasoning {
  display: grid;
  gap: 9px;
  min-width: 0;
  font-size: var(--text-sm);
}

.model-reasoning {
  padding-inline-start: 16px;
  border-inline-start: 1px solid var(--border);
}

.model-parameters h3 {
  margin: 0;
  color: var(--text);
  font-size: var(--text-sm);
  font-weight: var(--font-weight-bold);
}

.model-parameters h3 small {
  margin-inline-start: 4px;
  color: var(--text-muted);
  font-size: var(--text-xs-plus);
  font-weight: normal;
}

.form-field {
  display: grid;
  gap: 5px;
  min-width: 0;
}

/* Keep help within its label column, even while the tooltip is hidden. */
.model-config-body :deep(.bilingual-field-label) {
  position: relative;
  min-width: 0;
}

.model-config-body :deep(.field-tooltip) {
  position: static;
}

.model-config-body :deep(.field-tooltip-bubble) {
  box-sizing: border-box;
  left: auto;
  inset-inline-start: 0;
  max-width: min(280px, 100%);
  overflow-wrap: anywhere;
}

.form-input {
  box-sizing: border-box;
  width: 100%;
  min-width: 0;
  min-height: 36px;
  padding: 7px 10px;
  color: var(--text);
  background: transparent;
  border: 1px solid var(--border-strong);
  border-radius: var(--radius-control, 8px);
  outline: none;
  font: inherit;
  transition: border-color 140ms ease, box-shadow 140ms ease;
}

.form-input:hover {
  border-color: color-mix(in srgb, var(--text-muted) 58%, var(--border));
}

.form-input:focus {
  border-color: color-mix(in srgb, var(--accent) 66%, var(--border));
  box-shadow: 0 0 0 2px color-mix(in srgb, var(--accent) 20%, transparent);
}

.form-input[readonly] {
  color: var(--text-muted);
  background: var(--surface-subtle);
  border-color: var(--border);
}

.capacity-card {
  --capacity-card-inline-padding: 10px;
  --capacity-card-block-padding: 7px;
  --capacity-card-header-height: 26px;
  position: relative;
  display: grid;
  align-items: center;
  grid-template-columns: minmax(0, 1fr) auto;
  gap: 4px 8px;
  padding: var(--capacity-card-block-padding) var(--capacity-card-inline-padding);
  border: 1px solid var(--border);
  border-radius: var(--radius-control, 8px);
  background: var(--surface-subtle);
}

.capacity-card :deep(.bilingual-field-label) {
  position: static;
}

.capacity-card :deep(.field-tooltip-bubble) {
  inset-block-start: calc(var(--capacity-card-block-padding) + var(--capacity-card-header-height));
  inset-inline-start: var(--capacity-card-inline-padding);
  max-width: min(280px, calc(100% - 2 * var(--capacity-card-inline-padding)));
}

.capacity-auto {
  justify-self: end;
  min-height: var(--capacity-card-header-height);
}

.capacity-reading,
.capacity-entry {
  grid-column: 1 / -1;
  min-width: 0;
}

.capacity-reading {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0 8px;
  min-height: 23px;
}

.capacity-reading strong {
  font-variant-numeric: tabular-nums;
  font-weight: 600;
}

.capacity-reading small,
.model-context-hint {
  color: var(--text-muted);
  font-size: var(--text-xs-plus);
  line-height: 1.5;
}

.model-context-hint {
  display: block;
  margin: 0;
  overflow-wrap: anywhere;
}

.capacity-error {
  color: var(--danger);
}

.reasoning-select-row {
  display: grid;
  align-items: center;
  grid-template-columns: minmax(0, 1fr) minmax(0, 1.4fr);
  gap: 4px 8px;
}

.reasoning-field-label {
  color: var(--text);
  font-weight: 500;
}

.reasoning-fieldset {
  min-width: 0;
  margin: 0;
  padding: 0;
  border: 0;
}

.reasoning-level-heading {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 2px 8px;
}

.reasoning-checks {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 1px 6px;
  margin-top: 5px;
  padding: 4px 8px;
  background: var(--surface-subtle);
  border-radius: var(--radius-control, 8px);
}

.config-check {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 26px;
  cursor: pointer;
}

.config-check input {
  flex: none;
  width: 15px;
  height: 15px;
  margin: 0;
  accent-color: var(--accent);
}

.config-check input:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 2px;
}

.reasoning-delegation {
  border-top: 1px solid var(--border);
  padding-top: 9px;
}

.model-config-footer {
  flex-wrap: wrap;
  padding-block: 10px 12px;
  border-top: 1px solid var(--border);
}

.model-config-footer > span {
  color: var(--text-muted);
  font-size: var(--text-xs-plus);
}

.footer-buttons {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 8px;
  margin-inline-start: auto;
}

@media (max-width: 600px) {
  .model-config-backdrop { padding: 12px; }
  .model-config-header, .model-config-footer { padding-inline: 14px; }
  .model-config-body { padding-inline: 14px; }
  .model-parameters { grid-template-columns: minmax(0, 1fr); }
  .model-reasoning {
    padding: 12px 0 0;
    border: 0;
    border-top: 1px solid var(--border);
  }
}

@media (max-width: 420px) {
  .model-identity, .reasoning-select-row { grid-template-columns: minmax(0, 1fr); }
}
</style>
