<script setup lang="ts">
import { Minus, Plus, RotateCcw, Users } from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import { vAppOverlay } from '../app-overlay'
import { createSubAgentConcurrency } from '../subagent-concurrency'

const props = defineProps<{
  sessionId: string
  scope: Record<string, unknown>
  ultra: boolean
  disabled?: boolean
}>()

const { snapshot, saving, error, loadError, setSession, refresh, setLimit, clearError } = createSubAgentConcurrency(
  (method, params) => window.seekclaw.daemon.request(method, params, { timeoutMs: 4_000 })
)
const id = useId()
const trigger = ref<HTMLButtonElement>()
const panel = ref<HTMLElement>()
const input = ref<HTMLInputElement>()
const open = ref(false)
const effectiveLimit = computed(() => snapshot.value?.sessionLimit ?? snapshot.value?.defaultLimit)
const draft = ref<string | null>(null)
const inputValue = computed(() => draft.value ?? String(effectiveLimit.value ?? ''))
const valid = computed(() => /^\d+$/.test(inputValue.value) && Number(inputValue.value) >= 1
  && Number(inputValue.value) <= (snapshot.value?.maxLimit ?? 0))
const counts = computed(() => snapshot.value ? `${snapshot.value.running}/${effectiveLimit.value}` : '—')
const label = computed(() => snapshot.value ? `子智能体，运行中 ${snapshot.value.running}，会话上限 ${effectiveLimit.value}` : '子智能体并发')
let unsubscribe: (() => void) | undefined
let observer: ResizeObserver | undefined
let rowObserver: MutationObserver | undefined

function place(): void {
  if (!trigger.value || !panel.value?.matches(':popover-open')) return
  const anchor = trigger.value.getBoundingClientRect()
  panel.value.style.left = `${Math.max(8, Math.min(anchor.left, window.innerWidth - panel.value.offsetWidth - 8))}px`
  panel.value.style.bottom = `${window.innerHeight - anchor.top + 6}px`
  panel.value.style.maxHeight = `${Math.max(0, anchor.top - 14)}px`
}

function onToggle(event: Event): void {
  open.value = (event as ToggleEvent).newState === 'open'
  draft.value = null
  if (open.value) {
    place()
    input.value?.select()
    clearError()
    void refresh()
  }
}

function resetSession(): void {
  draft.value = null
  panel.value?.hidePopover()
  setSession(props.sessionId, props.scope)
  void refresh()
}

function editLimit(event: Event): void {
  draft.value = (event.target as HTMLInputElement).value
  clearError()
}

function saveLimit(value: number | null): void {
  if (props.disabled || saving.value) return
  draft.value = null
  clearError()
  void setLimit(value === snapshot.value?.defaultLimit ? null : value)
}

function commitLimit(): void {
  if (draft.value !== null && valid.value) saveLimit(Number(draft.value))
}

function cancelEdit(event: KeyboardEvent): void {
  if (draft.value === null) return
  event.preventDefault()
  event.stopPropagation()
  draft.value = null
}

onMounted(() => {
  unsubscribe = window.seekclaw.daemon.onEvent((event) => {
    if (event.event === 'subagent.concurrency.changed' && event.sessionId === props.sessionId) void refresh()
  })
  window.addEventListener('resize', place)
  window.addEventListener('scroll', place, true)
  observer = new ResizeObserver(place)
  if (panel.value) observer.observe(panel.value)
  const region = trigger.value?.closest('.workspace-main')
  if (region) observer.observe(region)
  const row = trigger.value?.closest('.composer-status-row')
  if (row) {
    observer.observe(row)
    rowObserver = new MutationObserver(place)
    rowObserver.observe(row, { childList: true, characterData: true, subtree: true })
  }
  resetSession()
})

watch(() => [props.sessionId, props.scope.workspace, props.scope.global], resetSession)
watch(() => props.disabled, (disabled) => { if (disabled) panel.value?.hidePopover() })

onBeforeUnmount(() => {
  setSession()
  unsubscribe?.()
  observer?.disconnect()
  rowObserver?.disconnect()
  window.removeEventListener('resize', place)
  window.removeEventListener('scroll', place, true)
})
</script>

<template>
  <button ref="trigger" class="subagent-concurrency-trigger" type="button" :disabled="disabled"
    :popovertarget="id" :aria-label="label" :title="label" aria-haspopup="dialog" :aria-expanded="open">
    <Users :size="14" :stroke-width="1.65" aria-hidden="true" />
    <span aria-hidden="true">{{ counts }}</span>
  </button>
  <div :id="id" ref="panel" v-app-overlay="'floating'" class="subagent-concurrency-panel"
    popover="auto" role="dialog" aria-label="子智能体并发" @toggle="onToggle">
    <template v-if="snapshot">
      <div class="subagent-concurrency-setting">
        <label :for="`${id}-limit`">子智能体并发上限</label>
        <div class="subagent-limit-stepper">
          <button type="button" class="icon-button compact" title="减少并发上限" aria-label="减少并发上限"
            :disabled="disabled || saving || !valid || Number(inputValue) <= 1"
            @mousedown.prevent @click="saveLimit(Number(inputValue) - 1)"><Minus :size="14" /></button>
          <input :id="`${id}-limit`" ref="input" type="number" inputmode="numeric" autofocus required min="1" step="1"
            :max="snapshot.maxLimit" :value="inputValue" :disabled="disabled" :readonly="saving"
            :aria-invalid="!valid" :aria-describedby="!valid ? `${id}-error` : undefined"
            @input="editLimit" @blur="commitLimit" @keydown.enter.stop.prevent="commitLimit" @keydown.esc="cancelEdit" />
          <button type="button" class="icon-button compact" title="增加并发上限" aria-label="增加并发上限"
            :disabled="disabled || saving || !valid || Number(inputValue) >= snapshot.maxLimit"
            @mousedown.prevent @click="saveLimit(Number(inputValue) + 1)"><Plus :size="14" /></button>
        </div>
        <button type="button" class="icon-button compact" :title="`恢复默认（${snapshot.defaultLimit}）`" aria-label="恢复默认"
          :disabled="disabled || saving || (snapshot.sessionLimit === null && draft === null)"
          @mousedown.prevent @click="saveLimit(null)"><RotateCcw :size="14" /></button>
      </div>
      <p v-if="!valid" :id="`${id}-error`" class="subagent-concurrency-error" role="alert">请输入 1 到 {{ snapshot.maxLimit }} 的整数</p>
      <dl>
        <div><dt>运行中</dt><dd>{{ counts }}</dd></div>
        <div v-if="snapshot.starting"><dt>启动中</dt><dd>{{ snapshot.starting }}</dd></div>
        <div v-if="snapshot.waiting"><dt>等待下一批</dt><dd>{{ snapshot.waiting }}</dd></div>
        <div><dt>会话剩余名额</dt><dd>{{ Math.max(0, (effectiveLimit ?? 0) - snapshot.running - snapshot.starting) }}</dd></div>
        <div v-if="ultra || snapshot.turnStarted !== null">
          <dt>Ultra 本轮新建</dt><dd>{{ snapshot.turnStarted ?? '—' }}/{{ snapshot.turnStartLimit }}</dd>
        </div>
      </dl>
    </template>
    <p v-if="error || loadError" role="alert" class="subagent-concurrency-error">{{ error || loadError }}</p>
    <p v-else-if="!snapshot" role="status">正在读取并发状态…</p>
  </div>
</template>

<style scoped>
.subagent-concurrency-trigger {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex: none;
  gap: 5px;
  min-height: 24px;
  padding: 2px 7px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: inherit;
  font: inherit;
  white-space: nowrap;
}
.subagent-concurrency-trigger:hover:not(:disabled),
.subagent-concurrency-trigger[aria-expanded='true'] {
  background: var(--surface-hover);
  color: var(--text);
}
.subagent-concurrency-trigger:disabled { opacity: .55; }
.subagent-concurrency-panel {
  position: fixed;
  inset: auto;
  margin: 0;
  width: min(278px, calc(100vw - 16px));
  overflow: auto;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: 8px;
  background: var(--surface-raised);
  color: var(--text);
  box-shadow: 0 8px 24px color-mix(in srgb, #000 15%, transparent);
  font-size: var(--text-sm, 13px);
  font-variant-numeric: tabular-nums;
  overflow-wrap: anywhere;
}
.subagent-concurrency-setting,
.subagent-concurrency-panel dl > div {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.subagent-concurrency-setting label { flex: 1; }
.subagent-limit-stepper {
  display: flex;
  align-items: center;
  padding: 2px;
  border: 1px solid var(--border-strong);
  border-radius: var(--radius-control);
  background: var(--surface);
}
.subagent-limit-stepper:focus-within { border-color: var(--accent); }
.subagent-limit-stepper:has([aria-invalid="true"]) { border-color: var(--danger); }
.subagent-limit-stepper input {
  width: 40px;
  padding: 0;
  border: 0;
  background: transparent;
  color: inherit;
  font: inherit;
  text-align: center;
  appearance: textfield;
}
.subagent-limit-stepper input:focus-visible { outline: none; }
.subagent-limit-stepper input::-webkit-inner-spin-button,
.subagent-limit-stepper input::-webkit-outer-spin-button { appearance: none; }
.subagent-concurrency-panel dl { display: grid; gap: 5px; margin: 9px 0 0; }
.subagent-concurrency-panel dt { color: var(--text-secondary); }
.subagent-concurrency-panel dd { margin: 0; white-space: nowrap; }
.subagent-concurrency-panel p { margin: 0; }
.subagent-concurrency-panel .subagent-concurrency-error { margin-top: 8px; color: var(--danger); }
</style>
