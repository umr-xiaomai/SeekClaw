<script setup lang="ts">
import { Check, ChevronLeft, ChevronRight, RotateCw, Search } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, ref, useId, watch } from 'vue'
import { formatModelName } from '../app-helpers'
import { vAppOverlay } from '../app-overlay'
import { effectiveReasoningLevel, reasoningLevels, supportedReasoningLevels } from '../model-reasoning'
import { ReasoningLevel } from '../types'
import ReasoningIntensitySlider from './ReasoningIntensitySlider.vue'

const props = withDefaults(defineProps<{
  model: string
  models: string[]
  modelLabels?: ReadonlyMap<string, { id: string; name: string }>
  reasoningLevel: ReasoningLevel
  reasoningLevels?: ReasoningLevel[]
  defaultReasoningLevel?: ReasoningLevel
  contextKey?: string
  modelChangePending?: boolean
  modelSelectionLocked?: boolean
  disabled?: boolean
}>(), { disabled: false })

const emit = defineEmits<{
  'update:model': [model: string]
  'update:reasoningLevel': [level: ReasoningLevel]
}>()

const panelId = useId()
const tooltipId = useId()
type PickerView = 'intensity' | 'model'
const open = ref(false)
const currentView = ref<PickerView>('intensity')
const trigger = ref<HTMLButtonElement | null>(null)
const popover = ref<HTMLElement | null>(null)
const content = ref<HTMLElement | null>(null)
const modelHeader = ref<HTMLButtonElement | null>(null)
const optionsList = ref<HTMLElement | null>(null)
const tooltip = ref<HTMLElement | null>(null)
const searchQuery = ref('')
const placedAbove = ref(true)
const popoverStyle = ref<Record<string, string>>({})
const contentHeight = ref<number>()
const previewIndex = ref<number | null>(null)
const quotaHint = ref(false)
const headerHovered = ref(false)
const hoveredRow = ref<HTMLButtonElement | null>(null)
const focusedRow = ref<HTMLButtonElement | null>(null)
const tooltipStyle = ref<Record<string, string>>()
let hintTimer: ReturnType<typeof setTimeout> | undefined
let resizeObserver: ResizeObserver | undefined
let resizeFrame: number | undefined
let keyboardOpened = false

const availableLevels = computed(() => props.reasoningLevels ?? supportedReasoningLevels())
const supportsReasoning = computed(() => availableLevels.value.length > 0)
const effectiveLevel = computed(() => effectiveReasoningLevel(props.reasoningLevel, availableLevels.value, props.defaultReasoningLevel))
const hasUltra = computed(() => availableLevels.value.includes(ReasoningLevel.Ultra))
const resetLevel = computed(() => effectiveReasoningLevel(props.defaultReasoningLevel ?? ReasoningLevel.Auto, availableLevels.value))
const steps = computed(() => availableLevels.value.flatMap(value => {
  const option = reasoningLevels.find(level => level.value === value)
  return option ? [option] : []
}))
const currentStepIndex = computed(() => Math.max(0, steps.value.findIndex(({ value }) => value === effectiveLevel.value)))
const shownStep = computed(() => steps.value[previewIndex.value ?? currentStepIndex.value])
const shownLevel = computed(() => shownStep.value?.value ?? effectiveLevel.value)
const currentLabel = computed(() => pickerLevelLabel(steps.value[currentStepIndex.value]))
const intensityTitle = computed(() => pickerLevelLabel(shownStep.value))

function pickerLevelLabel(step: { value: ReasoningLevel; label: string } | undefined): string {
  if (step?.value === ReasoningLevel.Ultra) return 'Ultra'
  if (step?.value === ReasoningLevel.XHigh) return '极高'
  return step?.label ?? '高'
}
const showPrompt = computed(() => open.value && currentView.value === 'intensity' && supportsReasoning.value)
const displayModel = computed(() => modelName(props.model))
const showTriggerReasoning = computed(() => Boolean(props.model) && supportsReasoning.value)
const triggerName = computed(() => showTriggerReasoning.value
  ? `模型与强度：${displayModel.value} (${currentLabel.value})`
  : `模型：${displayModel.value}`)
const filteredModels = computed(() => {
  const query = searchQuery.value.trim().toLowerCase()
  return query ? props.models.filter((model) => [model, modelName(model), modelId(model)]
    .some((value) => value.toLowerCase().includes(query))) : props.models
})
const tooltipRow = computed(() => hoveredRow.value ?? focusedRow.value)
const tooltipModel = computed(() => tooltipRow.value?.dataset.modelRef)

function modelName(model: string): string {
  return props.modelLabels?.get(model)?.name || formatModelName(model)
}
function modelId(model: string): string {
  return props.modelLabels?.get(model)?.id || formatModelName(model)
}

function positionPopover(): void {
  if (!open.value || !trigger.value) return
  const rect = trigger.value.getBoundingClientRect()
  const gap = 8
  const edge = 8
  const right = Math.min(window.innerWidth - edge, rect.right)
  const width = Math.max(0, Math.min(276, right - edge))
  const above = rect.top - gap - edge
  const below = window.innerHeight - rect.bottom - gap - edge
  placedAbove.value = above >= 124 || above >= below
  const nextStyle = {
    width: `${width}px`,
    left: `${right - width}px`,
    '--picker-available': `${Math.max(0, placedAbove.value ? above : below)}px`,
    ...(placedAbove.value ? { bottom: `${window.innerHeight - rect.top + gap}px` } : { top: `${rect.bottom + gap}px` })
  }
  if (Object.keys(nextStyle).some((key) => nextStyle[key as keyof typeof nextStyle] !== popoverStyle.value[key])
    || Object.keys(popoverStyle.value).length !== Object.keys(nextStyle).length) popoverStyle.value = nextStyle
  positionTooltip()
}

function measureContent(): void {
  if (content.value) contentHeight.value = content.value.scrollHeight
}

function positionTooltip(): void {
  if (!popover.value || !tooltipRow.value || !tooltip.value) return
  const card = popover.value.getBoundingClientRect()
  const row = tooltipRow.value.getBoundingClientRect()
  const list = optionsList.value?.getBoundingClientRect()
  if (list && (row.bottom <= list.top || row.top >= list.bottom)) {
    tooltipStyle.value = { visibility: 'hidden' }
    return
  }
  const width = tooltip.value.offsetWidth
  const rowCenter = row.top + row.height / 2 - card.top
  if (card.left >= width + 19) {
    tooltipStyle.value = { right: 'calc(100% + 11px)', top: `${rowCenter}px` }
  } else if (card.right + width + 19 <= window.innerWidth) {
    tooltipStyle.value = { left: 'calc(100% + 11px)', top: `${rowCenter}px` }
  } else {
    tooltipStyle.value = { right: '8px', top: `${rowCenter - 21}px` }
  }
}

function show(fromKeyboard: boolean): void {
  if (props.disabled) return
  keyboardOpened = fromKeyboard
  contentHeight.value = undefined
  open.value = true
  positionPopover()
  openView(supportsReasoning.value ? 'intensity' : 'model')
}

function openView(view: PickerView): void {
  currentView.value = view
  clearQuotaHint()
  headerHovered.value = false
  previewIndex.value = null
  hoveredRow.value = null
  focusedRow.value = null
  tooltipStyle.value = undefined
  searchQuery.value = ''
  void nextTick(() => {
    if (!open.value || currentView.value !== view) return
    positionPopover()
    measureContent()
    if (view === 'intensity') modelHeader.value?.focus({ preventScroll: true })
    else {
      const list = optionsList.value
      const row = list?.querySelector<HTMLButtonElement>('.model-option-row.active')
        ?? list?.querySelector<HTMLButtonElement>('.model-option-row')
      if (row) focusRow(row)
      else popover.value?.focus({ preventScroll: true })
    }
  })
}

function focusRow(row: HTMLButtonElement): void {
  row.focus({ preventScroll: true })
  row.scrollIntoView({ block: 'nearest', inline: 'nearest' })
  void nextTick(positionTooltip)
}

function hide(restoreFocus = false): void {
  open.value = false
  clearQuotaHint()
  previewIndex.value = null
  if (restoreFocus) void nextTick(() => trigger.value?.focus({ preventScroll: true }))
}

function toggle(event: MouseEvent): void {
  if (open.value) hide(true)
  else show(event.detail === 0)
}

function isModelOptionDisabled(model: string): boolean {
  return Boolean(props.modelChangePending || (props.modelSelectionLocked && model !== props.model))
}

function selectModel(model: string): void {
  if (isModelOptionDisabled(model)) return
  if (model !== props.model) emit('update:model', model)
  openView('intensity')
}

function selectStep(index: number): void {
  const step = steps.value[index]
  if (!props.modelChangePending && step && step.value !== props.reasoningLevel) emit('update:reasoningLevel', step.value)
}

function resetReasoning(): void {
  if (!props.modelChangePending && resetLevel.value !== props.reasoningLevel) emit('update:reasoningLevel', resetLevel.value)
}

function clearQuotaHint(): void {
  clearTimeout(hintTimer)
  hintTimer = undefined
  quotaHint.value = false
}

watch(shownLevel, (level, previous) => {
  clearQuotaHint()
  if (open.value && currentView.value === 'intensity' && level === ReasoningLevel.Ultra && previous !== level && !headerHovered.value) {
    quotaHint.value = true
    hintTimer = setTimeout(clearQuotaHint, 3000)
  }
})

function handleOutsidePointer(event: PointerEvent): void {
  if (!open.value || !(event.target instanceof Element)) return
  if (trigger.value?.contains(event.target) || popover.value?.contains(event.target)) return
  const pointerTargetTakesFocus = event.target.closest('button, input, textarea, select, a[href], [tabindex], [contenteditable]')
  hide(keyboardOpened && !pointerTargetTakesFocus)
}

function handleKeydown(event: KeyboardEvent): void {
  if (event.defaultPrevented || event.isComposing) return
  if (event.key === 'Escape' && open.value) {
    event.preventDefault()
    event.stopPropagation()
    if (currentView.value === 'model') openView('intensity')
    else hide(true)
    return
  }
  if (!open.value) {
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault()
      show(true)
    }
    return
  }
  if (currentView.value !== 'model') return
  const items = Array.from(optionsList.value?.querySelectorAll<HTMLButtonElement>('.model-option-row') ?? [])
  if (!items.length) return
  const current = items.findIndex((el) => el === document.activeElement)
  let next: number
  switch (event.key) {
    case 'ArrowDown': next = (current + 1) % items.length; break
    case 'ArrowUp': next = current <= 0 ? items.length - 1 : current - 1; break
    case 'Home': case 'End':
      if (event.target instanceof HTMLInputElement) return
      next = event.key === 'Home' ? 0 : items.length - 1
      break
    default: return
  }
  event.preventDefault()
  event.stopPropagation()
  const destination = items[next]
  if (destination) {
    hoveredRow.value = null
    focusRow(destination)
    focusedRow.value = destination
  }
}

function onRowFocus(event: FocusEvent): void {
  const row = event.currentTarget as HTMLButtonElement
  if (row.matches(':focus-visible')) focusedRow.value = row
}

function onRowHover(event: PointerEvent): void {
  if (event.pointerType !== 'touch') hoveredRow.value = event.currentTarget as HTMLButtonElement
}

function removeListeners(): void {
  document.removeEventListener('pointerdown', handleOutsidePointer, true)
  window.removeEventListener('resize', positionPopover)
  window.removeEventListener('scroll', positionPopover, true)
  resizeObserver?.disconnect()
  if (resizeFrame !== undefined) cancelAnimationFrame(resizeFrame)
  resizeFrame = undefined
}

watch(open, (isOpen) => {
  if (!isOpen) {
    removeListeners()
    return
  }
  document.addEventListener('pointerdown', handleOutsidePointer, true)
  window.addEventListener('resize', positionPopover)
  window.addEventListener('scroll', positionPopover, true)
  void nextTick(() => {
    if (!open.value || typeof ResizeObserver === 'undefined') return
    resizeObserver = new ResizeObserver(() => {
      if (resizeFrame !== undefined) return
      resizeFrame = requestAnimationFrame(() => {
        resizeFrame = undefined
        positionPopover()
        measureContent()
      })
    })
    if (trigger.value) resizeObserver.observe(trigger.value)
    if (content.value) resizeObserver.observe(content.value)
  })
})
watch(tooltipModel, (model) => {
  tooltipStyle.value = undefined
  if (model) void nextTick(positionTooltip)
})
watch(searchQuery, () => {
  hoveredRow.value = null
  focusedRow.value = null
})
watch(() => props.model, () => { previewIndex.value = null })
watch(() => props.contextKey, () => { if (open.value) hide() })
watch(() => props.disabled, (disabled) => { if (disabled) hide() })
onBeforeUnmount(() => {
  clearTimeout(hintTimer)
  removeListeners()
})
</script>

<template>
  <div class="model-reasoning-wrap">
    <button
      ref="trigger"
      type="button"
      class="model-reasoning-trigger"
      :class="{ open, 'show-prompt': showPrompt }"
      :disabled="disabled"
      aria-haspopup="dialog"
      :aria-expanded="open"
      :aria-controls="open ? panelId : undefined"
      :title="triggerName"
      :aria-label="triggerName"
      @click="toggle"
      @keydown.enter.prevent="open ? hide(true) : show(true)"
      @keydown="handleKeydown"
    >
      <span v-if="showPrompt" class="trigger-label">选择推理强度</span>
      <span v-else class="trigger-label">
        <span class="trigger-model-name">{{ displayModel }}</span>
        <span v-if="showTriggerReasoning" class="trigger-reasoning-label">{{ currentLabel }}</span>
      </span>
    </button>

    <Teleport to="body">
      <Transition name="picker-popover">
        <section
          v-if="open"
          v-app-overlay="'floating'"
          :id="panelId"
          ref="popover"
          class="model-reasoning-popover"
          :data-view="currentView"
          :data-placement="placedAbove ? 'above' : 'below'"
          role="dialog"
          :aria-label="currentView === 'intensity' ? '模型与思考强度' : '选择模型'"
          :aria-busy="modelChangePending || undefined"
          tabindex="-1"
          :style="{ ...popoverStyle, height: contentHeight === undefined ? undefined : `${contentHeight + 2}px` }"
          @keydown="handleKeydown"
        >
          <div class="picker-clip">
            <div ref="content" class="picker-content">
              <div v-if="currentView === 'intensity'" class="intensity-view" :class="{ 'no-reasoning': !supportsReasoning }">
                <button
                  ref="modelHeader"
                  type="button"
                  class="model-header-button intensity-model-link"
                  aria-label="选择模型"
                  @click="openView('model')"
                  @keydown.enter.prevent="openView('model')"
                  @pointerenter="headerHovered = true; clearQuotaHint()"
                  @pointerleave="headerHovered = false"
                >
                  <span v-if="supportsReasoning" class="intensity-title" :data-level="shownLevel">{{ intensityTitle }}</span>
                  <span v-else class="intensity-title no-reasoning-title">此模型不支持推理强度</span>
                  <span class="model-header-subtitle">
                    <span class="model-header-caption" :class="{ 'hint-visible': quotaHint }" :title="displayModel">
                      <span>{{ displayModel }}</span>
                      <ChevronRight :size="12" aria-hidden="true" />
                    </span>
                    <span v-if="quotaHint" class="model-quota-hint" role="status">使用额度消耗更快</span>
                  </span>
                </button>
                <button
                  v-if="supportsReasoning"
                  type="button"
                  class="model-reset-btn"
                  title="重置为默认推理强度"
                  aria-label="重置为默认推理强度"
                  :disabled="modelChangePending"
                  @click="resetReasoning"
                  @keydown.enter.prevent="resetReasoning"
                ><RotateCw :size="16" aria-hidden="true" /></button>

                <ReasoningIntensitySlider
                  v-if="supportsReasoning"
                  :count="steps.length"
                  :index="currentStepIndex"
                  :level="effectiveLevel"
                  :preview-level="shownLevel"
                  :label="shownStep?.detailLabel ?? ''"
                  :has-ultra="hasUltra"
                  :active="open"
                  :disabled="modelChangePending"
                  @preview="previewIndex = $event"
                  @change="selectStep"
                />
              </div>

              <div v-else class="model-select-view">
                <header class="model-select-header">
                  <button type="button" class="model-back-btn" title="返回强度设置" aria-label="返回强度设置" @click="openView('intensity')" @keydown.enter.prevent="openView('intensity')">
                    <ChevronLeft :size="15" aria-hidden="true" />
                    <span>选择模型</span>
                  </button>
                </header>
                <div v-if="models.length > 6" class="model-search-box">
                  <Search :size="13" aria-hidden="true" />
                  <input v-model="searchQuery" type="text" class="model-search-input" placeholder="搜索模型…" aria-label="搜索模型" />
                </div>
                <div ref="optionsList" class="model-options-list" role="listbox" aria-label="可用模型列表">
                  <button
                    v-for="option in filteredModels"
                    :key="option"
                    type="button"
                    class="model-option-row"
                    :class="{ active: option === model }"
                    :data-model-ref="option"
                    :data-model-id="modelId(option)"
                    role="option"
                    :aria-selected="option === model"
                    :aria-disabled="isModelOptionDisabled(option) || undefined"
                    :aria-describedby="tooltipModel === option ? tooltipId : undefined"
                    @click="selectModel(option)"
                    @keydown.enter.prevent="selectModel(option)"
                    @pointerenter="onRowHover"
                    @pointerleave="hoveredRow = null"
                    @focus="onRowFocus"
                    @blur="focusedRow = null"
                  >
                    <span class="model-option-name">{{ modelName(option) }}</span>
                    <Check v-if="option === model" :size="15" class="model-option-check" aria-hidden="true" />
                  </button>
                  <div v-if="filteredModels.length === 0" class="model-empty-hint" role="status">没有找到匹配的模型</div>
                </div>
              </div>
            </div>
          </div>
          <Transition name="picker-tooltip">
            <span
              v-if="currentView === 'model' && tooltipModel"
              :id="tooltipId"
              ref="tooltip"
              class="model-id-tooltip"
              role="tooltip"
              :style="tooltipStyle ?? { visibility: 'hidden' }"
            >{{ modelId(tooltipModel) }}</span>
          </Transition>
        </section>
      </Transition>
    </Teleport>
  </div>
</template>

<style scoped>
.model-reasoning-wrap {
  display: inline-flex;
  min-width: 0;
  max-width: 100%;
  flex: 0 1 auto;
}

.model-reasoning-trigger {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  min-width: 0;
  max-width: 100%;
  min-height: 30px;
  padding: 4px 9px;
  border: 0;
  border-radius: 9999px;
  background: transparent;
  color: light-dark(#1f2937, #e5e7eb);
  cursor: pointer;
  transition: background-color 140ms ease, color 140ms ease;
}

.model-reasoning-trigger:is(:hover, .open):not(:disabled) { background: light-dark(#e5e7eb, #3b3d45); }
.model-reasoning-trigger:disabled { opacity: .5; cursor: not-allowed; }
.model-reasoning-trigger.show-prompt { color: light-dark(#6b7280, #b3bac7); }
.trigger-label { display: flex; align-items: baseline; gap: 4px; min-width: 0; font-size: 12.5px; line-height: 1.4; }
.trigger-model-name, .model-option-name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.trigger-reasoning-label { flex: none; white-space: nowrap; color: light-dark(#646b78, #b3bac7); }

.model-reasoning-popover {
  --picker-text: light-dark(#18181b, #f0f1f4);
  --picker-muted: light-dark(#6b7280, #b1b8c4);
  --picker-hover: light-dark(#f1f2f4, #34373f);
  position: fixed;
  z-index: 1000;
  box-sizing: border-box;
  border: 1px solid light-dark(rgb(0 0 0 / 8%), rgb(255 255 255 / 13%));
  border-radius: 17px;
  background: light-dark(#fff, #25272e);
  color: var(--picker-text);
  box-shadow: 0 8px 28px rgb(0 0 0 / 8%), 0 2px 6px rgb(0 0 0 / 4%);
  outline: none;
  transition: height 160ms cubic-bezier(.22, 1, .36, 1);
}

.picker-clip { max-height: 100%; overflow: clip; border-radius: inherit; }
.intensity-view, .model-select-view { animation: picker-view-in 145ms ease-out both; }
@keyframes picker-view-in { from { opacity: .55; } to { opacity: 1; } }

.intensity-view {
  position: relative;
  box-sizing: border-box;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  justify-items: center;
  gap: 14px;
  padding: 14px 15px 18px;
}

.intensity-view.no-reasoning { padding-block: 16px; }
.model-header-button {
  grid-row: 1;
  display: grid;
  justify-items: center;
  gap: 2px;
  max-width: calc(100% - 54px);
  min-width: 0;
  padding: 4px 14px;
  border: 0;
  border-radius: 10px;
  background: transparent;
  color: inherit;
  cursor: pointer;
}

.model-header-button:hover, .model-header-button:focus-visible { background: var(--picker-hover); }
.intensity-title { font-size: 16px; font-weight: 600; line-height: 19px; color: light-dark(#2267a5, #83bef7); }
.intensity-title[data-level='none'], .intensity-title.no-reasoning-title { color: var(--picker-muted); }
.intensity-title[data-level='low'] { color: light-dark(#566d89, #b1c3de); }
.intensity-title[data-level='medium'] { color: light-dark(#366b9f, #9ac4ee); }
.intensity-title[data-level='xhigh'] { color: light-dark(#147c99, #7cd6ef); }
.intensity-title[data-level='ultra'] { color: light-dark(#6d5ef3, #b8a7ff); }
.intensity-title.no-reasoning-title { font-size: 13px; }

.model-header-subtitle {
  display: grid;
  min-width: 0;
  max-width: 100%;
  color: var(--picker-muted);
  font-size: 13px;
  line-height: 15px;
}
.model-header-caption, .model-quota-hint { grid-area: 1 / 1; min-width: 0; }
.model-header-caption {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 3px;
  transition: opacity 150ms ease;
}
.model-header-caption > span { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.model-header-caption > svg { flex: none; }
.model-header-caption.hint-visible { opacity: 0; transition: none; }
.model-quota-hint { white-space: nowrap; }

.model-reset-btn, .model-back-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--picker-muted);
  cursor: pointer;
}
.model-reset-btn { position: absolute; top: 14px; right: 14px; width: 28px; height: 28px; padding: 0; }
.model-reset-btn:disabled { opacity: .45; cursor: default; }
.model-reset-btn:not(:disabled):hover, .model-back-btn:hover { background: var(--picker-hover); }

.model-select-view {
  display: flex;
  flex-direction: column;
  box-sizing: border-box;
  max-height: min(298px, var(--picker-available));
  padding: 6px;
}
.model-select-header { flex: none; margin: 0 2px 2px; }
.model-back-btn { gap: 3px; padding: 4px 6px; min-height: 26px; font-size: 12px; }
.model-search-box {
  display: flex;
  flex: none;
  align-items: center;
  gap: 6px;
  margin: 0 3px 4px;
  padding: 3px 7px;
  border-radius: 7px;
  background: var(--picker-hover);
  color: var(--picker-muted);
}
.model-search-box:focus-within { outline: 1px solid light-dark(#3778b5, #8dbcf0); }
.model-search-input { min-width: 0; width: 100%; border: 0; outline: 0; background: transparent; color: var(--picker-text); font: inherit; font-size: 12px; }
.model-options-list { min-height: 0; overflow: auto; overscroll-behavior: contain; padding: 1px 2px; }
.model-options-list::-webkit-scrollbar { width: 5px; }
.model-options-list::-webkit-scrollbar-thumb { border-radius: 10px; background: light-dark(#bcbec4, #595d68); }
.model-option-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  width: 100%;
  height: 35px;
  padding: 0 12px;
  border: 0;
  border-radius: 9px;
  background: transparent;
  color: var(--picker-text);
  text-align: left;
  font-size: 13.5px;
  cursor: pointer;
}
.model-option-row:hover, .model-option-row:focus-visible { background: var(--picker-hover); }
.model-option-row[aria-disabled='true'] { color: var(--picker-muted); cursor: not-allowed; }
.model-option-check { flex: none; color: light-dark(#3f3f46, #e0e2e7); }
.model-empty-hint { padding: 12px; color: var(--picker-muted); font-size: 13px; }

.model-id-tooltip {
  position: absolute;
  width: max-content;
  max-width: min(232px, calc(100vw - 32px));
  padding: 5px 10px;
  border-radius: 8px;
  background: #1c1c1e;
  color: #fff;
  box-shadow: 0 4px 10px rgb(0 0 0 / 18%);
  font-size: 12px;
  line-height: 16px;
  overflow-wrap: anywhere;
  transform: translateY(-50%);
  pointer-events: none;
}

.model-reasoning-trigger:focus-visible, .model-header-button:focus-visible,
.model-reset-btn:focus-visible, .model-back-btn:focus-visible, .model-option-row:focus-visible {
  outline: 2px solid light-dark(#3778b5, #8dbcf0);
  outline-offset: -2px;
}
.picker-popover-enter-active, .picker-popover-leave-active { transition: opacity 120ms ease; }
.picker-popover-enter-from, .picker-popover-leave-to { opacity: 0; }
.picker-popover-leave-active { pointer-events: none; }
.picker-tooltip-enter-active, .picker-tooltip-leave-active { transition: opacity 110ms ease; }
.picker-tooltip-enter-from, .picker-tooltip-leave-to { opacity: 0; }

@media (prefers-reduced-motion: reduce) {
  .model-reasoning-trigger, .model-reasoning-popover, .model-header-caption,
  .picker-popover-enter-active, .picker-popover-leave-active,
  .picker-tooltip-enter-active, .picker-tooltip-leave-active { transition: none; }
  .intensity-view, .model-select-view { animation: none; }
}
</style>
