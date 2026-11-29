<script setup lang="ts">
import { Save, X } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { ordinaryReasoningOptions, type ModelReasoningCapabilities, type ResolvedModelReasoning } from '../model-reasoning'
import { ReasoningLevel } from '../types'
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
function capacityHint(value?: number, source?: ModelCapacitySource): string {
  return value && source ? `${value.toLocaleString()} · ${capacityLabels[source]}` : '保存后由 Runtime 解析'
}

const firstInput = ref<HTMLInputElement | null>(null)
const defaultReasoning = ref('auto')
const manualLevels = ref(false)
const selectedLevels = ref<ReasoningLevel[]>([])
const subAgentEligibility = ref('unset')
const subAgentOptions = [
  { value: 'unset', label: '待确认' },
  { value: 'enabled', label: '允许委派' },
  { value: 'disabled', label: '禁止委派' }
]
const defaultOptions = computed(() => [
  { value: 'auto', label: '跟随 Runtime 默认值' },
  ...ordinaryReasoningOptions.filter(({ value }) => defaultReasoning.value === value
    || (manualLevels.value ? selectedLevels.value : props.model?.reasoning?.ordinaryLevels)?.includes(value)),
  ...(defaultReasoning.value === ReasoningLevel.Ultra ? [{ value: ReasoningLevel.Ultra, label: 'Ultra（现有默认值）' }] : [])
])
const resolvedLevelLabels = computed(() => props.model?.reasoning?.ordinaryLevels.map(value =>
  ordinaryReasoningOptions.find(option => option.value === value)?.label ?? value).join('、') || '自动')
const sourceLabels: Record<string, string> = { catalog: '供应商目录', builtin: '内置规则', manual: '手动配置', rejected: '接口未接受强度参数' }
const resolvedSource = computed(() => sourceLabels[props.model?.reasoning?.source ?? ''] ?? '暂无已确认的普通档')

function close(): void {
  emit('close')
}

function handleSave(): void {
  const isValid = (value: number): boolean => Number.isSafeInteger(value) && value > 0 && value <= 2_147_483_647
  if (!form.contextWindowAuto && !isValid(form.contextWindow) || !form.maxOutputAuto && !isValid(form.maxOutput)) {
    capacityError.value = '请为手动容量字段输入有效的正整数。'
    return
  }
  capacityError.value = ''
  const previousDefault = props.model?.capabilities?.defaultReasoningLevel
  const selectedDefault = defaultReasoning.value === 'auto' ? null : defaultReasoning.value
  const defaultValue = manualLevels.value && selectedDefault !== previousDefault
    && selectedDefault !== null && !selectedLevels.value.some(level => level === selectedDefault) ? null : selectedDefault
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
    defaultReasoning.value = capabilities?.defaultReasoningLevel ?? 'auto'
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
      <div v-if="open && model" class="modal-backdrop model-config-backdrop" @mousedown.self="close">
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
            <section class="model-form-section">
              <div class="model-section-heading">
                <strong>基本信息</strong>
              </div>
              <div class="model-form-grid two-columns">
                <label class="form-field">
                  <FieldLabel en="Model ID" zh="模型 ID" help="模型的原生唯一标识符，不可修改。" required />
                  <input
                    :value="form.id"
                    class="form-input"
                    disabled
                  />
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
            </section>

            <section class="model-form-section">
              <div class="model-section-heading">
                <strong>Token 与上下文参数</strong>
              </div>
              <div class="model-form-grid two-columns">
                <label class="form-field">
                  <FieldLabel
                    en="Context Window"
                    zh="上下文长度 (Tokens)"
                    help="单次会话支持的最大上下文 Token 总量。可直接输入数值，或点击右侧下拉箭头选择常用预设值。"
                    required
                  />
                  <span class="limit-mode"><input v-model="form.contextWindowAuto" type="checkbox"> 自动
                    <small>{{ capacityHint(model.effectiveContextWindow, model.contextWindowSource) }}</small></span>
                  <ComboboxInput
                    v-if="!form.contextWindowAuto"
                    v-model="form.contextWindow"
                    :options="tokenPresets"
                    placeholder="例如 1000000"
                  />
                </label>
                <label class="form-field">
                  <FieldLabel
                    en="Max Output"
                    zh="最大输出 (Tokens)"
                    help="模型单次响应允许输出的最大 Token 数量。可直接输入数值，或点击右侧下拉箭头选择常用预设值。"
                    required
                  />
                  <span class="limit-mode"><input v-model="form.maxOutputAuto" type="checkbox"> 自动
                    <small>{{ capacityHint(model.effectiveMaxOutput, model.maxOutputSource) }}</small></span>
                  <ComboboxInput
                    v-if="!form.maxOutputAuto"
                    v-model="form.maxOutput"
                    :options="tokenPresets"
                    placeholder="例如 128000"
                  />
                </label>
              </div>
              <p v-if="capacityError" class="model-context-hint" role="alert">{{ capacityError }}</p>
              <small class="model-context-hint">当会话估算 Tokens 接近该上下文长度时，运行时会自动压缩较早的历史消息。</small>
            </section>

            <section class="model-form-section">
              <div class="model-section-heading">
                <strong>思考能力</strong>
              </div>
              <div class="model-form-grid">
                <div class="form-field">
                  <span class="reasoning-field-label">默认思考强度</span>
                  <SelectMenu v-model="defaultReasoning" :options="defaultOptions" label="默认思考强度" />
                </div>
                <fieldset class="reasoning-fieldset">
                  <legend class="reasoning-field-label">支持的普通档</legend>
                  <small class="model-context-hint">{{ resolvedSource }}：{{ resolvedLevelLabels }}</small>
                  <label class="reasoning-check">
                    <input v-model="manualLevels" type="checkbox" /> 手动声明普通档
                  </label>
                  <div v-if="manualLevels" class="reasoning-checks">
                    <label v-for="level in ordinaryReasoningOptions" :key="level.value" class="reasoning-check">
                      <input v-model="selectedLevels" type="checkbox" :value="level.value" />
                      {{ level.label }}
                    </label>
                  </div>
                </fieldset>
                <div class="form-field">
                  <span class="reasoning-field-label">Ultra 子代理候选</span>
                  <SelectMenu v-model="subAgentEligibility" :options="subAgentEligibility === 'unset' ? subAgentOptions : subAgentOptions.slice(1)"
                    label="Ultra 子代理候选" />
                </div>
              </div>
            </section>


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
      </div>
    </Transition>
  </Teleport>
</template>

<style scoped>
.model-config-backdrop {
  position: fixed;
  z-index: 210;
  inset: 0;
  display: grid;
  place-items: center;
  padding: 20px;
  background: rgb(0 0 0 / 36%);
  backdrop-filter: blur(3px);
}

.model-config-dialog {
  display: flex;
  flex-direction: column;
  width: min(100%, 580px);
  max-height: min(760px, calc(100dvh - 40px));
  background: var(--modal-surface);
  border: 1px solid var(--border);
  border-radius: var(--radius-dialog, 16px);
  box-shadow: var(--dialog-shadow, var(--shadow));
  overflow: hidden;
}

.model-config-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 20px;
  padding: 18px 24px;
  background: transparent;
}

.model-config-header h2 {
  margin: 0;
  font-size: var(--text-base-plus);
  font-weight: var(--font-weight-bold);
  color: var(--text);
  letter-spacing: -0.01em;
}

.model-config-body {
  flex: 1;
  min-height: 0;
  padding: 4px 24px 20px;
  overflow-y: auto;
  overflow-x: hidden;
  display: flex;
  flex-direction: column;
  gap: 24px;
  background: transparent;
}

.model-form-section {
  display: flex;
  flex-direction: column;
}

.model-section-heading {
  display: flex;
  align-items: baseline;
  margin-bottom: 12px;
}

.model-section-heading strong {
  font-size: 13px;
  font-weight: 600;
  color: var(--text);
}

.model-form-grid {
  display: grid;
  grid-template-columns: 1fr;
  gap: 14px 16px;
  width: 100%;
}

.model-form-grid.two-columns {
  grid-template-columns: repeat(2, minmax(0, 1fr));
}

.form-field {
  display: flex;
  flex-direction: column;
  gap: 7px;
  min-width: 0;
  width: 100%;
}

.form-field.full-width {
  grid-column: 1 / -1;
}

.form-input {
  width: 100%;
  box-sizing: border-box;
  min-height: 38px;
  padding: 8px 12px;
  color: var(--text);
  background: transparent;
  border: 1px solid var(--border-strong);
  border-radius: 8px;
  outline: none;
  font-size: 13px;
  font-family: inherit;
  transition: border-color 140ms ease, box-shadow 140ms ease;
}

.form-input:hover {
  border-color: color-mix(in srgb, var(--text-muted) 58%, var(--border));
}

.form-input:focus {
  border-color: color-mix(in srgb, var(--accent) 66%, var(--border));
  box-shadow: 0 0 0 2px color-mix(in srgb, var(--accent) 20%, transparent);
}

.form-input:disabled {
  color: var(--text-muted);
  background: var(--surface-hover);
  cursor: not-allowed;
  border-color: var(--border);
}

.reasoning-field-label {
  color: var(--text);
  font-size: 13px;
  font-weight: 500;
}

.reasoning-fieldset {
  min-width: 0;
  margin: 0;
  padding: 0;
  border: 0;
}

.reasoning-fieldset legend {
  margin-bottom: 8px;
  padding: 0;
}

.reasoning-checks {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 8px 12px;
  padding: 10px 12px;
  background: var(--surface-subtle);
  border-radius: var(--radius-control, 8px);
}

.reasoning-check {
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 26px;
  cursor: pointer;
}

.reasoning-check input {
  width: 15px;
  height: 15px;
  margin: 0;
  accent-color: var(--accent);
}

.model-context-hint {
  display: block;
  margin-top: 8px;
  color: var(--text-muted);
  font-size: 11.5px;
  line-height: 1.5;
}

.limit-mode {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 7px;
  min-height: 38px;
  font-size: 13px;
  cursor: pointer;
}

.limit-mode input {
  width: 15px;
  height: 15px;
  margin: 0;
  accent-color: var(--accent);
}

.limit-mode input:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 3px;
}

.limit-mode small {
  min-width: 0;
  color: var(--text-muted);
  font-size: 11px;
  overflow-wrap: anywhere;
}

.model-config-footer {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  padding: 14px 24px 20px;
  flex-wrap: wrap;
  background: transparent;
}

.model-config-footer > span {
  color: var(--text-muted);
  font-size: 11.5px;
}

.footer-buttons {
  display: flex;
  gap: 8px;
}

@media (max-width: 560px) {
  .model-config-backdrop { padding: 12px; }
  .model-config-dialog { max-height: calc(100dvh - 24px); }
  .model-config-header { padding: 18px; }
  .model-config-body { padding: 0 18px 18px; }
  .model-config-footer { padding: 12px 18px 18px; }
  .model-form-grid.two-columns { grid-template-columns: minmax(0, 1fr); }
  .model-config-footer > span { flex-basis: 100%; }
  .footer-buttons { margin-left: auto; flex-wrap: wrap; justify-content: flex-end; }
}
</style>
