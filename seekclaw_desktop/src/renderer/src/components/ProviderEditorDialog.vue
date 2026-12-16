<script setup lang="ts">
import { Eye, EyeOff, Info, Plus, RefreshCw, Save, Settings2, Trash2, X } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import AppOverlay from './AppOverlay.vue'
import FieldLabel from './FieldLabel.vue'
import SelectMenu from './SelectMenu.vue'
import ModelConfigModal, { type ModelDetailConfig } from './ModelConfigModal.vue'
import { formatTokenCount } from '../app-helpers'
import {
  buildProviderPreviewPayload, enableOpenCodeGo, hasHeaderControlCharacters, headerControlCharacterError,
  openCodeGoBaseUrl, providerOpenCodePlan, validateProviderHeaders, validateProviderRouting, type ProviderHeaderFields
} from '../provider-form'

export interface ProviderFormValue {
  id: string
  name: string
  kind: 'openai' | 'anthropic'
  baseUrl: string
  modelListUrl: string
  apiKey: string
  models: string
  modelDetails?: ModelDetailConfig[]
  enabled: boolean
  priority: number
  timeoutSeconds: number
  proxy: string
  promptCaching: boolean
  isOpenCode: boolean
  headers: Record<string, string>
}

const props = defineProps<{
  open: boolean
  editingId: string | null
  value: ProviderFormValue
  saving?: boolean
  error?: string
}>()

const emit = defineEmits<{
  close: []
  save: [value: ProviderFormValue]
}>()

const form = reactive<Omit<ProviderFormValue, 'headers'>>({
  id: '', name: '', kind: 'openai', baseUrl: '', modelListUrl: '', apiKey: '', models: '',
  enabled: true, priority: 0, timeoutSeconds: 120, proxy: '', promptCaching: true, isOpenCode: false
})
const modelList = ref<ModelDetailConfig[]>([])
const newModelInput = ref('')
const modelIdInput = ref<HTMLInputElement | null>(null)
const showModelHint = ref(false)
const modelConfigModalOpen = ref(false)
const selectedModelConfig = ref<ModelDetailConfig | null>(null)
const firstInput = ref<HTMLInputElement | null>(null)
const nameInput = ref<HTMLInputElement | null>(null)
const baseUrlInput = ref<HTMLInputElement | null>(null)
const modelListUrlInput = ref<HTMLInputElement | null>(null)
let modelConfigTrigger: HTMLButtonElement | null = null
const revealKey = ref(false)
const protocolOptions = [
  { value: 'openai', label: 'OpenAI 兼容', description: '兼容 OpenAI Chat Completions 接口' },
  { value: 'anthropic', label: 'Anthropic', description: '使用 Anthropic Messages API' }
]

const showAdvanced = ref(false)

interface ProviderHeaderRow extends ProviderHeaderFields {
  id: number
  revealValue: boolean
  rejectedPaste: Partial<Record<keyof ProviderHeaderFields, boolean>>
}

const headerRows = ref<ProviderHeaderRow[]>([])
const validateHeadersOnSubmit = ref(false)
const addHeaderButton = ref<HTMLButtonElement | null>(null)
let nextHeaderId = 0
let followsOpenCodeBaseUrl = false
const headerFields = [
  { key: 'name', label: '请求头名称', placeholder: '名称' },
  { key: 'value', label: '请求头值', placeholder: '值 / $SESSION_ID' }
] as const
const headerValidation = computed(() => validateProviderHeaders(headerRows.value))
const openCodePlan = computed(() => providerOpenCodePlan(form))
const routingErrors = computed(() => validateProviderRouting(form))

function createHeaderRow(name = '', value = ''): ProviderHeaderRow {
  return { id: nextHeaderId++, name, value, revealValue: false, rejectedPaste: {} }
}

function headerInputId(row: ProviderHeaderRow, field: keyof ProviderHeaderFields): string {
  return `provider-header-${row.id}-${field}`
}

function focusHeaderInput(row: ProviderHeaderRow, field: keyof ProviderHeaderFields): void {
  void nextTick(() => document.getElementById(headerInputId(row, field))?.focus())
}

function addHeader(): void {
  const row = createHeaderRow()
  headerRows.value.push(row)
  focusHeaderInput(row, 'name')
}

function removeHeader(index: number): void {
  headerRows.value.splice(index, 1)
  const neighbor = headerRows.value[index] ?? headerRows.value[index - 1]
  if (neighbor) focusHeaderInput(neighbor, 'name')
  else void nextTick(() => addHeaderButton.value?.focus())
}

function handleHeaderPaste(event: ClipboardEvent, row: ProviderHeaderRow, field: keyof ProviderHeaderFields): void {
  // Single-line inputs strip line breaks before v-model sees pasted content.
  if (hasHeaderControlCharacters(event.clipboardData?.getData('text/plain') ?? '')) {
    event.preventDefault()
    row.rejectedPaste[field] = true
  }
}

function headerIssue(row: ProviderHeaderRow, index: number, field: keyof ProviderHeaderFields): string | undefined {
  if (row.rejectedPaste[field]) return headerControlCharacterError
  return validateHeadersOnSubmit.value ? headerValidation.value.errors[index]?.[field] : undefined
}

function headersForRequest(): Record<string, string> | null {
  validateHeadersOnSubmit.value = true
  for (const [index, row] of headerRows.value.entries()) {
    const invalidField = headerFields.find(({ key }) => headerIssue(row, index, key))
    if (invalidField) {
      showAdvanced.value = true
      focusHeaderInput(row, invalidField.key)
      return null
    }
  }
  return headerValidation.value.headers
}

function setOpenCodeMode(event: Event): void {
  form.isOpenCode = (event.target as HTMLInputElement).checked
  if (!form.isOpenCode) {
    followsOpenCodeBaseUrl = false
    return
  }
  const { baseUrl, modelListUrl, appliedBasePreset } = enableOpenCodeGo(form)
  followsOpenCodeBaseUrl = appliedBasePreset
  form.baseUrl = baseUrl
  form.modelListUrl = modelListUrl
}

function checkRouting(): boolean {
  const { baseUrl, modelListUrl } = routingErrors.value
  if (baseUrl) baseUrlInput.value?.focus()
  else if (modelListUrl) modelListUrlInput.value?.focus()
  return !baseUrl && !modelListUrl
}

watch(() => form.kind, (kind) => {
  if (followsOpenCodeBaseUrl) form.baseUrl = openCodeGoBaseUrl(kind)
}, { flush: 'sync' })

function hasCustomAdvancedSettings(val: ProviderFormValue): boolean {
  return (
    (val.timeoutSeconds !== undefined && val.timeoutSeconds !== 120) ||
    (val.priority !== undefined && val.priority !== 0) ||
    Boolean(val.proxy && val.proxy.trim() !== '') ||
    val.enabled === false ||
    val.promptCaching === false ||
    val.isOpenCode || Object.keys(val.headers ?? {}).length > 0
  )
}

function resetAdvancedToDefaults(): void {
  form.timeoutSeconds = 120
  form.priority = 0
  form.proxy = ''
  form.enabled = true
  form.promptCaching = true
}

function onAdvancedToggle(): void {
  if (!showAdvanced.value) {
    resetAdvancedToDefaults()
    for (const row of headerRows.value) row.revealValue = false
  }
}

function syncModelsFromProps(): void {
  if (props.value.modelDetails && props.value.modelDetails.length > 0) {
    modelList.value = props.value.modelDetails.filter((m) => m.id?.trim()).map((m) => ({ ...m }))
  } else if (props.value.models) {
    const ids = props.value.models
      .split(/[\n,]/)
      .map((s) => s.trim())
      .filter(Boolean)
    modelList.value = ids.map((id) => ({
      id,
      alias: undefined,
      contextWindowAuto: true, maxOutputAuto: true
    }))
  } else {
    modelList.value = []
  }
}

const fetching = ref(false)
const fetchError = ref('')
const fetchNotice = ref('')
let fetchSequence = 0
watch(() => [props.open, form.kind, form.baseUrl, form.modelListUrl, form.apiKey, form.proxy,
  form.timeoutSeconds, form.isOpenCode, headerRows.value.map(({ name, value }) => [name, value])], () => {
  fetchSequence++
  fetching.value = false
  fetchError.value = ''
  fetchNotice.value = ''
}, { deep: true, flush: 'sync' })
async function fetchModels(): Promise<void> {
  if (!checkRouting()) return
  const headers = headersForRequest()
  if (headers === null) return
  const sequence = ++fetchSequence
  fetching.value = true
  fetchError.value = ''
  fetchNotice.value = ''
  try {
    const parameters = buildProviderPreviewPayload({ ...form, headers }, props.editingId)
    const result = await window.seekclaw.daemon.request('provider.models.preview', parameters)
    if (sequence !== fetchSequence || !props.open) return
    const fetched = JSON.parse(result.data) as ModelDetailConfig[]
    let added = 0
    for (const model of fetched) {
      if (!model.id?.trim()) continue
      const existing = modelList.value.find(item => item.id.toLowerCase() === model.id.toLowerCase())
      if (existing) {
        existing.detectedContextWindow = model.detectedContextWindow
        existing.detectedMaxOutput = model.detectedMaxOutput
        if (existing.contextWindowAuto !== false) {
          existing.effectiveContextWindow = model.effectiveContextWindow
          existing.contextWindowSource = model.contextWindowSource
        }
        if (existing.maxOutputAuto !== false) {
          existing.effectiveMaxOutput = model.effectiveMaxOutput
          existing.maxOutputSource = model.maxOutputSource
        }
        existing.catalogCapabilities = model.catalogCapabilities
        if (existing.capabilities?.supportedReasoningLevels == null) existing.reasoning = model.reasoning
      } else { modelList.value.push(model); added++ }
    }
    fetchNotice.value = `已获取 ${fetched.length} 个模型，新增 ${added} 个。保存后生效。`
  } catch (error) {
    if (sequence === fetchSequence) fetchError.value = error instanceof Error ? error.message : String(error)
  } finally { if (sequence === fetchSequence) fetching.value = false }
}

function addModel(): void {
  const raw = newModelInput.value.trim()
  if (!raw) return
  const ids = raw.split(/[\n,]/).map((s) => s.trim()).filter(Boolean)
  for (const id of ids) {
    if (!modelList.value.some((m) => m.id.toLowerCase() === id.toLowerCase())) {
      modelList.value.push({
        id,
        subAgentEnabled: true,
        alias: undefined,
        contextWindowAuto: true, maxOutputAuto: true
      })
    }
  }
  newModelInput.value = ''
}

function removeModel(index: number): void {
  modelList.value.splice(index, 1)
}

function openModelConfig(model: ModelDetailConfig, event: MouseEvent): void {
  modelConfigTrigger = event.currentTarget as HTMLButtonElement
  selectedModelConfig.value = model
  modelConfigModalOpen.value = true
}

function handleModelConfigSave(updated: ModelDetailConfig): void {
  const index = modelList.value.findIndex((m) => m.id === updated.id)
  if (index !== -1) {
    modelList.value[index] = { ...updated }
  }
  closeModelConfig()
}

function closeModelConfig(): void {
  modelConfigModalOpen.value = false
  selectedModelConfig.value = null
  const trigger = modelConfigTrigger
  modelConfigTrigger = null
  void nextTick(() => trigger?.focus({ preventScroll: true }))
}

function close(): void {
  if (!props.saving) emit('close')
}

function save(): void {
  if (modelConfigModalOpen.value || !form.id.trim() || props.saving || !checkRouting()) return
  const headers = headersForRequest()
  if (headers === null) return
  if (!modelList.value.length) {
    showModelHint.value = true
    void nextTick(() => modelIdInput.value?.focus())
    return
  }
  if (!showAdvanced.value) {
    resetAdvancedToDefaults()
  }
  const currentModels = modelList.value.map((m) => m.id).filter(Boolean)
  emit('save', {
    ...form,
    headers,
    id: form.id.trim(),
    name: form.name.trim(),
    baseUrl: form.baseUrl.trim(),
    models: currentModels.join('\n'),
    modelDetails: modelList.value.map((m) => ({ ...m })),
    timeoutSeconds: showAdvanced.value
      ? (Number.isFinite(form.timeoutSeconds) && form.timeoutSeconds >= 5 ? form.timeoutSeconds : 120)
      : 120,
    priority: showAdvanced.value
      ? (Number.isFinite(form.priority) ? form.priority : 0)
      : 0,
    proxy: showAdvanced.value ? form.proxy.trim() : '',
    enabled: showAdvanced.value ? form.enabled : true,
    promptCaching: showAdvanced.value ? form.promptCaching : true
  })
}

function handleAddModelKeydown(event: KeyboardEvent): void {
  if (event.isComposing || event.ctrlKey || event.metaKey) return
  event.preventDefault()
  addModel()
}

function handleKeydown(event: KeyboardEvent): void {
  if (modelConfigModalOpen.value || event.defaultPrevented || event.isComposing) return
  if (event.key === 'Escape' || ((event.ctrlKey || event.metaKey) && event.key === 'Enter')) {
    event.preventDefault()
    if (event.repeat) return
    if (event.key === 'Escape') close()
    else save()
  }
}

watch(() => modelList.value.length, () => { showModelHint.value = false })

watch(() => props.open, (open) => {
  if (!open) {
    document.removeEventListener('keydown', handleKeydown)
    if (modelConfigModalOpen.value) closeModelConfig()
    return
  }
  const { headers, ...savedForm } = props.value
  followsOpenCodeBaseUrl = false
  Object.assign(form, savedForm, { isOpenCode: savedForm.isOpenCode ?? false })
  headerRows.value = Object.entries(headers ?? {}).map(([name, value]) => createHeaderRow(name, value))
  validateHeadersOnSubmit.value = false
  showModelHint.value = false
  syncModelsFromProps()
  newModelInput.value = ''
  showAdvanced.value = Boolean(props.editingId && hasCustomAdvancedSettings(props.value))
  if (!showAdvanced.value) {
    resetAdvancedToDefaults()
  }
  revealKey.value = false
  document.addEventListener('keydown', handleKeydown)
  void nextTick(() => (props.editingId ? nameInput.value : firstInput.value)?.focus())
}, { immediate: true })

onBeforeUnmount(() => document.removeEventListener('keydown', handleKeydown))
onBeforeUnmount(() => { fetchSequence++ })
</script>

<template>
  <Teleport to="body">
    <Transition name="modal-fade">
      <AppOverlay kind="modal" v-if="open" class="modal-backdrop provider-editor-backdrop" @mousedown.self="!modelConfigModalOpen && close()">
        <form class="provider-editor-dialog" role="dialog" aria-modal="true" aria-labelledby="provider-editor-title" :aria-busy="saving"
          :inert="modelConfigModalOpen" @submit.prevent="save">
          <header class="provider-editor-header">
            <div>
              <h2 id="provider-editor-title">{{ editingId ? '编辑模型提供商' : '新增模型提供商' }}</h2>
            </div>
            <button class="icon-button" type="button" title="关闭" aria-label="关闭" :disabled="saving" @click="close">
              <X :size="18" />
            </button>
          </header>

          <div class="provider-editor-body">
            <section class="provider-connection" aria-labelledby="provider-connection-title">
              <div class="provider-section-heading">
                <strong id="provider-connection-title">连接与鉴权</strong>
              </div>
              <div class="provider-form-grid">
                <label>
                  <FieldLabel en="Provider ID" zh="提供商 ID" help="用于模型引用和配置文件的唯一标识，例如 openai。创建后不可修改。" required />
                  <input ref="firstInput" v-model="form.id" :disabled="!!editingId" placeholder="openai"
                    autocomplete="off" />
                </label>
                <label>
                  <FieldLabel en="Display Name" zh="显示名称" help="仅用于界面展示；留空时会使用提供商 ID。" />
                  <input ref="nameInput" v-model="form.name" placeholder="OpenAI" autocomplete="off" />
                </label>
                <label>
                  <FieldLabel en="Protocol" zh="接口协议" help="选择服务端实际兼容的请求格式；协议与 API 地址必须匹配。" required />
                  <SelectMenu v-model="form.kind" label="接口协议" :options="protocolOptions" :menu-min-width="300" />
                </label>
                <label>
                  <FieldLabel en="Base URL" zh="API 地址" help="模型服务的 API 根地址。OpenAI 兼容服务通常以 /v1 结尾。" required />
                  <input ref="baseUrlInput" v-model="form.baseUrl" placeholder="https://api.openai.com/v1" spellcheck="false"
                    :aria-invalid="!!routingErrors.baseUrl" :aria-describedby="routingErrors.baseUrl ? 'provider-base-url-error' : (openCodePlan ? 'provider-opencode-plan' : undefined)"
                    @input="followsOpenCodeBaseUrl = false" />
                  <small v-if="routingErrors.baseUrl" id="provider-base-url-error" class="provider-field-error" role="alert">{{ routingErrors.baseUrl }}</small>
                  <small v-else-if="openCodePlan" id="provider-opencode-plan" class="provider-headers-help" role="status">{{
                    form.isOpenCode ? '已启用 OpenCode Go' : `按 API 地址自动使用 OpenCode ${openCodePlan === 'go' ? 'Go' : 'Zen'}`
                  }}</small>
                </label>
                <label>
                  <FieldLabel en="API Key" zh="API 密钥" help="直接查看和修改此模型提供商保存的访问密钥；清空后保存会删除密钥。" />
                  <span class="password-control">
                    <input v-model="form.apiKey" :type="revealKey ? 'text' : 'password'" placeholder="sk-…"
                      autocomplete="new-password" />
                    <button type="button" :title="revealKey ? '隐藏 API Key' : '显示 API Key'"
                      :aria-label="revealKey ? '隐藏 API Key' : '显示 API Key'" :aria-pressed="revealKey"
                      @click="revealKey = !revealKey">
                      <EyeOff v-if="revealKey" :size="16" />
                      <Eye v-else :size="16" />
                    </button>
                  </span>
                </label>
                <label>
                  <FieldLabel en="Model List URL" zh="模型列表 URL" help="获取模型目录的地址；留空时按 API 地址自动选择。" />
                  <input ref="modelListUrlInput" v-model="form.modelListUrl" placeholder="留空自动推断" spellcheck="false"
                    :aria-invalid="!!routingErrors.modelListUrl" :aria-describedby="routingErrors.modelListUrl ? 'provider-model-list-url-error' : undefined" />
                  <small v-if="routingErrors.modelListUrl" id="provider-model-list-url-error" class="provider-field-error" role="alert">{{ routingErrors.modelListUrl }}</small>
                </label>
              </div>

              <div class="provider-advanced-section">
                <label class="provider-advanced-check">
                  <input v-model="showAdvanced" type="checkbox" aria-controls="provider-advanced-options" :aria-expanded="showAdvanced" @change="onAdvancedToggle" />
                  <span>高级选项</span>
                </label>

                <div v-if="showAdvanced" id="provider-advanced-options" class="provider-advanced-content">
                  <div class="provider-section-heading">
                    <strong>请求与路由</strong>
                  </div>
                  <label class="provider-enabled-row provider-opencode-row">
                    <span>
                      <strong id="provider-opencode-label">OpenCode Go</strong>
                      <small id="provider-opencode-help">开启后自动填入 Go API 地址（留空时），并将已知的官方 Zen 地址切换为 Go。关闭后按 API 地址自动识别。</small>
                    </span>
                    <input :checked="form.isOpenCode" class="sr-only" type="checkbox" aria-labelledby="provider-opencode-label"
                      aria-describedby="provider-opencode-help" @change="setOpenCodeMode" />
                    <span class="toggle-switch" aria-hidden="true"><span /></span>
                  </label>
                  <div class="provider-headers" role="group" aria-labelledby="provider-headers-label" aria-describedby="provider-headers-help">
                    <div class="provider-headers-heading">
                      <strong id="provider-headers-label">自定义请求头</strong>
                      <button ref="addHeaderButton" type="button" class="secondary-button compact-button" @click="addHeader">
                        <Plus :size="13" /> 添加请求头
                      </button>
                    </div>
                    <p id="provider-headers-help" class="provider-headers-help">
                      可在值中使用 <code>$SESSION_ID</code> 引用当前会话 ID。<template v-if="openCodePlan">OpenCode 自动设置 <code>User-Agent</code> 和 <code>x-opencode-session</code>，同名自定义值不会发送。</template>
                    </p>
                    <div v-for="(row, index) in headerRows" :key="row.id" class="provider-header-row">
                      <span v-for="field in headerFields" :key="field.key" :class="{ 'password-control header-value-control': field.key === 'value' }">
                        <input :id="headerInputId(row, field.key)" v-model="row[field.key]" class="provider-header-input"
                          :type="field.key === 'value' && !row.revealValue ? 'password' : 'text'" :placeholder="field.placeholder"
                          :aria-label="`${field.label} ${index + 1}`" :aria-invalid="!!headerIssue(row, index, field.key)"
                          :aria-describedby="headerIssue(row, index, field.key) ? `${headerInputId(row, field.key)}-error` : undefined"
                          :autocomplete="field.key === 'value' ? 'new-password' : 'off'" spellcheck="false"
                          @paste="handleHeaderPaste($event, row, field.key)" @input="row.rejectedPaste[field.key] = false" />
                        <button v-if="field.key === 'value'" type="button" :title="row.revealValue ? '隐藏值' : '显示值'"
                          :aria-label="`${row.revealValue ? '隐藏' : '显示'}请求头值 ${index + 1}`" :aria-pressed="row.revealValue"
                          @click="row.revealValue = !row.revealValue">
                          <EyeOff v-if="row.revealValue" :size="14" />
                          <Eye v-else :size="14" />
                        </button>
                      </span>
                      <button type="button" class="icon-button compact danger-icon" title="删除请求头"
                        :aria-label="`删除请求头 ${index + 1}`" @click="removeHeader(index)">
                        <Trash2 :size="14" />
                      </button>
                      <template v-for="field in headerFields" :key="field.key">
                        <p v-if="headerIssue(row, index, field.key)" :id="`${headerInputId(row, field.key)}-error`"
                          class="provider-field-error" role="alert">{{ headerIssue(row, index, field.key) }}</p>
                      </template>
                    </div>
                  </div>
                  <div class="provider-form-grid">
                    <label>
                      <FieldLabel en="Timeout" zh="超时（秒）" help="单次模型请求允许等待的最长时间；网络较慢或推理模型可适当调高。" />
                      <input v-model.number="form.timeoutSeconds" type="number" min="5" step="1" />
                    </label>
                    <label>
                      <FieldLabel en="Priority" zh="优先级" help="自动路由时的模型提供商顺序。数值越小优先级越高；相同数值按配置顺序选择。" />
                      <input v-model.number="form.priority" type="number" step="1" />
                    </label>
                    <label>
                      <FieldLabel en="Proxy" zh="代理地址" help="仅此模型提供商使用的 HTTP/HTTPS 代理；留空表示遵循运行时默认网络设置。" />
                      <input v-model="form.proxy" placeholder="http://127.0.0.1:7890" spellcheck="false" />
                    </label>
                  </div>
                  <label class="provider-enabled-row">
                    <span>
                      <strong>启用</strong>
                      <small>允许该模型提供商参与模型选择和自动路由</small>
                    </span>
                    <input v-model="form.enabled" class="sr-only" type="checkbox" />
                    <span class="toggle-switch" aria-hidden="true"><span /></span>
                  </label>
                  <label class="provider-enabled-row">
                    <span>
                      <strong>提示词缓存</strong>
                      <small>保持稳定前缀；Anthropic 会发送原生 cache_control 检查点</small>
                    </span>
                    <input v-model="form.promptCaching" class="sr-only" type="checkbox" />
                    <span class="toggle-switch" aria-hidden="true"><span /></span>
                  </label>
                </div>
              </div>
            </section>

            <section class="provider-models-block" aria-label="模型列表">
              <div class="provider-models-header">
                <div class="provider-models-title">
                  <FieldLabel en="Models" zh="模型列表" help="此模型提供商可用的模型。可点击每行右侧设置按钮配置上下文长度与最大输出参数。" required />
                  <small class="models-count-badge">{{ modelList.length }} 个模型</small>
                </div>
                <button type="button" class="secondary-button compact-button fetch-models-btn" :disabled="fetching || !form.baseUrl.trim()" @click="fetchModels">
                  <RefreshCw :size="13" :class="{ spin: fetching }" /> {{ fetching ? '正在获取…' : '获取模型' }}
                </button>
              </div>

              <div class="model-add-bar">
                <input ref="modelIdInput" v-model="newModelInput" class="model-add-input" aria-label="手动输入模型 ID"
                  :aria-describedby="modelList.length ? undefined : 'provider-models-tip'"
                  placeholder="输入模型 ID，如 gpt-5，支持逗号或换行粘贴批量输入"
                  @keydown.enter="handleAddModelKeydown" />
                <button type="button" class="secondary-button compact-button add-model-btn"
                  :disabled="!newModelInput.trim()" @click="addModel">
                  <Plus :size="14" /> 添加模型
                </button>
              </div>

              <p v-if="fetchError" class="provider-fetch-error" role="alert">{{ fetchError }}</p>
              <p v-if="fetchNotice" class="fetch-notice" role="status">{{ fetchNotice }}</p>

              <div v-if="modelList.length === 0" id="provider-models-tip" class="models-empty-tip"
                :class="{ 'is-hint': showModelHint }" role="status">
                <template v-if="showModelHint">
                  <Info :size="15" aria-hidden="true" />
                  请至少添加一个模型后再保存。
                </template>
                <template v-else>填写连接信息后点击「获取模型」，也可以手动添加模型 ID</template>
              </div>

              <div v-else class="provider-models-table" tabindex="0" role="region" aria-label="已添加的模型">
                <div v-for="(model, idx) in modelList" :key="model.id" class="model-table-row">
                  <div class="model-row-left">
                    <span class="model-row-id" :title="model.id">{{ model.id }}</span>
                    <span v-if="model.alias" class="model-badge alias-badge" :title="`别名: ${model.alias}`">
                      {{ model.alias }}
                    </span>
                    <span class="model-badge"
                      :title="model.effectiveContextWindow ? `上下文窗口 ${model.effectiveContextWindow.toLocaleString()} Tokens` : '保存后解析上下文容量'">
                      {{ model.effectiveContextWindow ? formatTokenCount(model.effectiveContextWindow) : '待解析' }}{{ model.contextWindowSource === 'estimate' ? ' · 估算值' : '' }}
                    </span>
                  </div>
                  <div class="model-row-actions">
                    <button type="button" class="icon-button compact" title="配置模型参数"
                      @click="openModelConfig(model, $event)">
                      <Settings2 :size="15" />
                    </button>
                    <button type="button" class="icon-button compact danger-icon" title="删除模型"
                      @click="removeModel(idx)">
                      <Trash2 :size="15" />
                    </button>
                  </div>
                </div>
              </div>
            </section>
          </div>

          <div v-if="error" class="provider-editor-error" role="alert">{{ error }}</div>

          <footer class="provider-editor-footer">
            <span>按 Ctrl + Enter 保存</span>
            <div>
              <button class="secondary-button" type="button" :disabled="saving" @click="close">取消</button>
              <button class="secondary-button primary-action" type="submit" :disabled="saving || !form.id.trim()">
                <Save :size="15" /> {{ saving ? '正在保存…' : '保存模型提供商' }}
              </button>
            </div>
          </footer>
        </form>
      </AppOverlay>
    </Transition>
  </Teleport>

  <ModelConfigModal :open="modelConfigModalOpen" :model="selectedModelConfig" @close="closeModelConfig"
    @save="handleModelConfigSave" />
</template>

<style scoped>
.provider-editor-backdrop {
  z-index: 160;
}

.provider-editor-dialog {
  display: grid;
  grid-template-rows: auto minmax(0, 1fr) auto auto;
  width: min(920px, 100%);
  height: min(760px, calc(100dvh - 2 * clamp(12px, 3vw, 28px)));
  overflow: hidden;
  --editor-padding: 24px;
}

.provider-editor-header,
.provider-editor-footer {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 14px var(--editor-padding);
  border: solid var(--border);
  border-width: 0 0 1px;
}

.provider-editor-header h2 {
  margin: 0;
  font-size: var(--text-lg);
  font-weight: var(--font-weight-medium);
  letter-spacing: -.01em;
}

.provider-editor-body {
  display: grid;
  grid-template-columns: minmax(0, 2fr) minmax(0, 3fr);
  min-height: 0;
}

.provider-connection {
  min-width: 0;
  overflow: auto;
  overscroll-behavior: contain;
  padding: 16px var(--editor-padding);
  border-inline-end: 1px solid var(--workspace-divider);
}

.provider-section-heading {
  margin-bottom: 12px;
  font-size: 13px;
}

.provider-form-grid {
  display: grid;
  gap: 10px;
}

.provider-form-grid > label {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 0;
  font-size: 12px;
}

/* Keep inline help inside its own column, including on narrow windows. */
:deep(.bilingual-field-label) { position: relative; }
:deep(.field-tooltip) { position: static; }
:deep(.field-tooltip-bubble) {
  inset-inline: 0 auto;
  max-width: min(100%, 280px);
  overflow-wrap: anywhere;
}

.provider-models-title :deep(.field-tooltip-bubble) {
  max-width: min(230px, 65vw);
}

.provider-form-grid label:last-child :deep(.field-tooltip-bubble) {
  top: auto;
  bottom: calc(100% + 7px);
}

.provider-form-grid input,
.provider-header-input,
.model-add-input {
  width: 100%;
  min-width: 0;
  min-height: 38px;
  padding: 8px 10px;
  color: var(--text);
  background: transparent;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  outline: 0;
}

.provider-form-grid input:hover,
.provider-header-input:hover,
.model-add-input:hover {
  border-color: color-mix(in srgb, var(--text-muted) 58%, var(--border));
}

.provider-form-grid input:focus,
.provider-header-input:focus,
.model-add-input:focus {
  border-color: color-mix(in srgb, var(--accent) 66%, var(--border));
  box-shadow: 0 0 0 2px color-mix(in srgb, var(--accent) 20%, transparent);
}

.provider-form-grid input:disabled {
  color: var(--text-muted);
  background: var(--surface-hover);
  cursor: not-allowed;
}

.password-control {
  position: relative;
  display: block;
}

.password-control input { padding-right: 39px; }

.password-control button {
  position: absolute;
  top: 3px;
  right: 3px;
  display: grid;
  width: 32px;
  height: 32px;
  padding: 0;
  place-items: center;
  color: var(--text-muted);
  background: transparent;
  border-radius: 5px;
}

.password-control button:hover {
  color: var(--text);
  background: var(--surface-hover);
}
.provider-advanced-section {
  margin-top: 18px;
  padding-top: 14px;
  border-top: 1px solid color-mix(in srgb, var(--border) 65%, transparent);
}

.provider-advanced-check {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  cursor: pointer;
  user-select: none;
  font-size: 13px;
  color: var(--text-muted);
  transition: color 150ms ease;
}

.provider-advanced-check:hover {
  color: var(--text);
}

.provider-advanced-check input[type="checkbox"] {
  appearance: none;
  -webkit-appearance: none;
  width: 15px;
  height: 15px;
  margin: 0;
  border: 1.5px solid var(--border-strong);
  border-radius: 3px;
  background: var(--surface);
  cursor: pointer;
  display: grid;
  place-content: center;
  transition: all 150ms ease;
  position: relative;
  flex-shrink: 0;
}

.provider-advanced-check input[type="checkbox"]:hover {
  border-color: var(--text-muted);
}

.provider-advanced-check input[type="checkbox"]:checked {
  background: var(--accent);
  border-color: var(--accent);
}

.provider-advanced-check input[type="checkbox"]:checked::after {
  content: "";
  width: 4px;
  height: 8px;
  border: solid white;
  border-width: 0 1.5px 1.5px 0;
  transform: rotate(45deg);
  margin-top: -1.5px;
}

.provider-advanced-check input[type="checkbox"]:focus-visible {
  outline: 2px solid color-mix(in srgb, var(--accent) 58%, transparent);
  outline-offset: 2px;
}

.provider-advanced-content {
  margin-top: 16px;
}

.provider-opencode-row { margin-top: 0; }

.provider-headers {
  display: grid;
  gap: 7px;
  margin-block: 12px 16px;
  font-size: 13px;
}

.provider-headers-heading {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}

.provider-headers-help,
.provider-field-error {
  margin: 0;
  font-size: 11px;
}

.provider-headers-help { color: var(--text-muted); }

.provider-header-row {
  display: grid;
  grid-template-columns: minmax(0, 1fr) minmax(0, 1.3fr) auto;
  align-items: center;
  gap: 6px;
}

.provider-header-input {
  min-height: 32px;
  padding: 5px 7px;
  font-size: 12px;
}

.provider-form-grid input[aria-invalid="true"],
.provider-header-input[aria-invalid="true"] { border-color: var(--danger); }

.header-value-control input { padding-inline-end: 30px; }

.header-value-control button {
  inset-inline: auto 3px;
  width: 26px;
  height: 26px;
}

.provider-field-error {
  grid-column: 1 / -1;
  color: var(--danger-text);
}

.provider-models-block {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
  min-height: 0;
  padding: 16px var(--editor-padding);
}

.provider-models-header,
.provider-models-title {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.provider-models-header { justify-content: space-between; }
.provider-models-title { font-size: 13px; }

.models-count-badge {
  padding: 2px 8px;
  color: var(--text-muted);
  font-size: 11px;
  background: var(--surface-hover);
  border-radius: 10px;
}

.model-add-bar {
  display: flex;
  align-items: center;
  gap: 8px;
}

.model-add-input { flex: 1; }
.add-model-btn { min-height: 38px; }

.fetch-models-btn,
.add-model-btn {
  flex-shrink: 0;
  white-space: nowrap;
}

.models-empty-tip {
  padding: 16px;
  text-align: center;
  color: var(--text-muted);
  font-size: 12px;
  background: var(--surface);
  border: 1px dashed var(--border);
  border-radius: var(--radius-control);
}

.models-empty-tip.is-hint {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  color: var(--text);
  background: color-mix(in srgb, var(--accent) 6%, var(--surface));
  border: 1px solid color-mix(in srgb, var(--accent) 20%, var(--border));
}

.models-empty-tip.is-hint svg { flex-shrink: 0; color: var(--accent); }

.provider-models-table {
  flex: 1;
  min-height: 0;
  overflow: auto;
  overscroll-behavior: contain;
  padding: 6px;
  background: var(--surface);
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
}

.model-table-row {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 7px 10px;
  background: var(--surface-raised);
  border: 1px solid transparent;
  border-radius: 6px;
}

.model-table-row + .model-table-row { margin-top: 4px; }

.model-table-row:hover {
  border-color: var(--border);
  background: var(--surface-hover);
}

.model-row-left {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 3px 6px;
  min-width: 0;
  flex: 1;
}

.model-row-id,
.model-badge {
  max-width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.model-row-id {
  font-size: var(--text-md);
  font-weight: var(--font-weight-medium);
}

.model-badge {
  padding: 1px 6px;
  color: var(--text-muted);
  background: var(--surface-hover);
  border-radius: 4px;
  font-size: 10px;
}

.alias-badge { color: var(--text-secondary); }

.model-row-actions {
  display: flex;
  gap: 4px;
  flex-shrink: 0;
}

.provider-editor-error,
.provider-fetch-error,
.fetch-notice {
  margin: 0;
  font-size: 12px;
  overflow-wrap: anywhere;
}

.provider-editor-error,
.provider-fetch-error {
  padding: 8px 10px;
  color: var(--danger-text);
  background: color-mix(in srgb, var(--danger) 9%, transparent);
  border: 1px solid color-mix(in srgb, var(--danger) 25%, transparent);
  border-radius: var(--radius-control);
}

.provider-fetch-error,
.provider-editor-error {
  max-height: min(120px, 18dvh);
  overflow: auto;
}

.provider-editor-error {
  grid-row: 3;
  margin: 0 var(--editor-padding) 10px;
}

.fetch-notice { color: var(--text-muted); }

.provider-editor-footer {
  grid-row: 4;
  flex-wrap: wrap;
  border-width: 1px 0 0;
}

.provider-editor-footer > span {
  color: var(--text-muted);
  font-size: 11px;
}

.provider-editor-footer > div {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 8px;
  margin-inline-start: auto;
}

@media (max-width: 740px), (max-height: 450px) {
  .provider-editor-dialog { --editor-padding: 16px; }

  .provider-editor-body {
    display: block;
    overflow: auto;
  }

  .provider-connection {
    overflow: visible;
    border-inline-end: 0;
    border-bottom: 1px solid var(--workspace-divider);
  }

  .provider-fetch-error,
  .provider-models-table { overflow: visible; }
  .provider-fetch-error { max-height: none; }
}

@media (max-width: 520px), (max-height: 450px) {
  .provider-editor-header,
  .provider-editor-footer { padding-block: 9px; }
  .provider-editor-footer > span { display: none; }
}
</style>
