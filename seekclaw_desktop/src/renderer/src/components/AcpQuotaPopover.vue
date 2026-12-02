<script setup lang="ts">
import { computed, nextTick, ref, useId, watch, type CSSProperties } from 'vue'
import {
  acpQuotaGroupRemaining, acpQuotaLimitRemaining, findAcpQuotaGroup, formatAcpQuotaPercent, formatAcpQuotaReset,
  type AcpQuotaLimitKind
} from '../../../shared/acp-quota'

import type { AcpQuotaPopoverProps } from '../optional-acp'
import { vAppOverlay } from '../app-overlay'

const props = defineProps<AcpQuotaPopoverProps>()
const emit = defineEmits<{ refresh: [] }>()

const popoverId = useId()
const trigger = ref<HTMLButtonElement>()
const panel = ref<HTMLElement>()
const open = ref(false)
const now = ref(Date.now())
const position = ref<CSSProperties>({})

const limitOrder = ['weekly', 'fiveHour'] as const
const limitLabels: Record<AcpQuotaLimitKind, string> = { weekly: '每周额度', fiveHour: '5 小时额度' }
const groups = computed(() => props.snapshot?.groups ?? [])
const lastUpdated = computed(() => props.updatedAt === undefined ? undefined
  : new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' }).format(props.updatedAt))
const currentGroup = computed(() => findAcpQuotaGroup(props.snapshot, props.selectedModelId, props.selectedModelName))
const remaining = computed(() => acpQuotaGroupRemaining(currentGroup.value))
const triggerText = computed(() => remaining.value === undefined ? '—' : formatAcpQuotaPercent(remaining.value))
const unavailableReason = computed(() => {
  if (!groups.value.length) return emptyState.value
  if (!props.selectedModelName?.trim() && !props.selectedModelId?.trim()) return '当前模型待确认'
  return currentGroup.value ? '当前模型的剩余额度暂不可用' : '当前模型没有匹配的额度组'
})
const emptyState = computed(() => {
  if (props.loading) return '正在读取额度…'
  if (props.error) return props.error
  return '额度暂不可用'
})
const triggerLabel = computed(() => {
  if (props.disabled) return '模型额度暂不可用'
  if (remaining.value === undefined) return `查看模型额度，${unavailableReason.value}`
  if (props.error) return `查看模型额度，上次读取时剩余 ${triggerText.value}`
  return `查看模型额度，剩余 ${triggerText.value}`
})
const visibleGroups = computed(() => groups.value.map((group) => ({
  label: group.label,
  limits: limitOrder.map((kind) => {
    const limit = group.limits.find((entry) => entry.kind === kind)
    const remaining = acpQuotaLimitRemaining(limit)
    return {
      kind, remaining,
      value: limit?.disabled ? '暂不适用' : remaining === undefined ? '暂不可用' : `${formatAcpQuotaPercent(remaining)} 剩余`,
      reset: limit?.disabled ? undefined : formatAcpQuotaReset(limit?.resetsAt, now.value)
    }
  })
})))

function place(): void {
  if (!trigger.value || !open.value) return
  const rect = trigger.value.getBoundingClientRect()
  const edge = 10
  const gap = 8
  const width = Math.min(372, Math.max(0, window.innerWidth - edge * 2))
  const left = Math.max(edge, Math.min(rect.left - 36, window.innerWidth - width - edge))
  const above = rect.top - gap - edge
  const below = window.innerHeight - rect.bottom - gap - edge
  const aboveTrigger = above >= Math.min(280, below)
  position.value = {
    width: `${width}px`, left: `${left}px`,
    ...(aboveTrigger ? { bottom: `${window.innerHeight - rect.top + gap}px` } : { top: `${rect.bottom + gap}px` }),
    maxHeight: `${Math.max(0, aboveTrigger ? above : below)}px`,
    transformOrigin: aboveTrigger ? 'bottom left' : 'top left'
  }
}

function close(restoreFocus = false): void {
  if (!open.value) return
  open.value = false
  if (restoreFocus) trigger.value?.focus({ preventScroll: true })
}

function handleOutside(event: Event): void {
  const path = event.composedPath()
  if ((trigger.value && path.includes(trigger.value)) || (panel.value && path.includes(panel.value))) return
  close()
}

function handleEscape(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || !open.value) return
  event.preventDefault()
  event.stopPropagation()
  close(true)
}

function toggle(): void {
  if (open.value) {
    close(true)
    return
  }
  if (props.disabled) return
  now.value = Date.now()
  open.value = true
  place()
  emit('refresh')
  void nextTick(() => {
    if (open.value) panel.value?.focus({ preventScroll: true })
  })
}

watch(open, (visible, _previous, onCleanup) => {
  if (!visible) return
  document.addEventListener('pointerdown', handleOutside, true)
  document.addEventListener('focusin', handleOutside, true)
  document.addEventListener('keydown', handleEscape, true)
  window.addEventListener('resize', place)
  window.addEventListener('scroll', place, true)
  const clock = window.setInterval(() => { now.value = Date.now() }, 15_000)
  onCleanup(() => {
    document.removeEventListener('pointerdown', handleOutside, true)
    document.removeEventListener('focusin', handleOutside, true)
    document.removeEventListener('keydown', handleEscape, true)
    window.removeEventListener('resize', place)
    window.removeEventListener('scroll', place, true)
    window.clearInterval(clock)
  })
})
watch(() => [props.contextKey, props.disabled], () => close())
</script>

<template>
  <button ref="trigger" type="button" class="acp-quota-trigger" data-acp-quota-trigger
    :disabled="disabled" :aria-label="triggerLabel" :title="triggerLabel"
    aria-haspopup="dialog" :aria-expanded="open" :aria-controls="open ? popoverId : undefined" @click="toggle">
    <span class="acp-quota-ring" :style="{ '--quota-remaining': `${remaining ?? 0}%` }" aria-hidden="true" />
    <span>{{ triggerText }}</span>
  </button>
  <Teleport to="body">
    <Transition name="acp-quota-popover">
      <section v-if="open" v-app-overlay="'floating'" :id="popoverId" ref="panel" class="acp-quota-popover" data-acp-quota-popover
        :style="position" role="dialog" :aria-labelledby="`${popoverId}-heading`" tabindex="-1">
        <header class="acp-quota-heading">
          <h2 :id="`${popoverId}-heading`">模型额度</h2>
          <span v-if="visibleGroups.length && loading" role="status">更新中…</span>
          <span v-else-if="visibleGroups.length && lastUpdated">更新于 {{ lastUpdated }}</span>
        </header>
        <p v-if="!visibleGroups.length" class="acp-quota-status" data-acp-quota-status role="status">{{ emptyState }}</p>
        <section v-for="(group, index) in visibleGroups" :key="index" class="acp-quota-group" data-acp-quota-group>
          <h3>{{ group.label }}</h3>
          <dl>
            <div v-for="limit in group.limits" :key="limit.kind" class="acp-quota-limit" :data-acp-quota-limit="limit.kind">
              <dt>{{ limitLabels[limit.kind] }}</dt>
              <dd class="acp-quota-value" data-acp-quota-remaining>
                {{ limit.value }}
                <span class="acp-quota-ring" :class="{ 'has-quota': (limit.remaining ?? 0) > 0 }"
                  :style="{ '--quota-remaining': `${limit.remaining ?? 0}%` }" aria-hidden="true" />
              </dd>
              <dd v-if="limit.reset" class="acp-quota-reset" data-acp-quota-reset>{{ limit.reset }}</dd>
            </div>
          </dl>
        </section>
        <p v-if="visibleGroups.length && !loading && (error || remaining === undefined)"
          class="acp-quota-status" data-acp-quota-status role="status">{{ error || unavailableReason }}</p>
      </section>
    </Transition>
  </Teleport>
</template>

<style scoped>
.acp-quota-trigger {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex: none;
  gap: 5px;
  min-height: 26px;
  padding: 2px 7px;
  border: 0;
  border-radius: 999px;
  background: transparent;
  color: var(--text-secondary);
  font: inherit;
  font-size: var(--text-xs, 12px);
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
  cursor: pointer;
  transition: background 140ms ease, color 140ms ease;
}

.acp-quota-trigger:hover:not(:disabled), .acp-quota-trigger[aria-expanded='true'] {
  background: var(--surface-hover);
  color: var(--text);
}

.acp-quota-trigger:focus-visible { outline: 2px solid var(--border-strong); outline-offset: 1px; }
.acp-quota-trigger:disabled { cursor: default; opacity: .55; }

.acp-quota-ring {
  flex: none;
  width: 14px;
  height: 14px;
  border-radius: 50%;
  background: conic-gradient(currentColor var(--quota-remaining), var(--border-strong) 0);
  mask: radial-gradient(farthest-side, transparent calc(100% - 2px), #000 calc(100% - 1.5px));
}

.acp-quota-ring.has-quota { color: var(--success); }

.acp-quota-popover {
  position: fixed;
  z-index: 1001;
  box-sizing: border-box;
  overflow: auto;
  overscroll-behavior: contain;
  padding: 14px 16px;
  border: 1px solid var(--border);
  border-radius: var(--radius-dialog, 16px);
  background: var(--surface-raised);
  color: var(--text);
  box-shadow: var(--popover-shadow);
  font-size: var(--text-sm, 13px);
  font-variant-numeric: tabular-nums;
  line-height: 1.45;
  outline: none;
}

.acp-quota-heading {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  align-items: baseline;
  gap: 2px 8px;
  color: var(--text-secondary);
}

.acp-quota-heading h2, .acp-quota-group h3 {
  margin: 0;
  font-size: inherit;
  font-weight: 500;
  overflow-wrap: anywhere;
}

.acp-quota-heading span { font-size: var(--text-xs, 12px); }
.acp-quota-group { margin-top: 12px; }
.acp-quota-group dl { display: grid; gap: 7px; margin: 5px 0 0; }

.acp-quota-limit {
  display: grid;
  grid-template-columns: minmax(0, 1fr) auto;
  align-items: baseline;
  column-gap: 8px;
  color: var(--text-secondary);
}

.acp-quota-limit dd { min-width: 0; margin: 0; }
.acp-quota-value { display: flex; justify-content: flex-end; align-items: center; gap: 6px; white-space: nowrap; }
.acp-quota-reset { grid-column: 1 / -1; overflow-wrap: anywhere; }
.acp-quota-status { margin: 8px 0 0; color: var(--text-secondary); overflow-wrap: anywhere; }

.acp-quota-popover-enter-active, .acp-quota-popover-leave-active { transition: opacity 125ms ease, transform 125ms ease; }
.acp-quota-popover-enter-from, .acp-quota-popover-leave-to { opacity: 0; transform: translateY(5px) scale(.99); }

@media (max-width: 390px) {
  .acp-quota-popover { padding: 12px; }
}

@media (prefers-reduced-motion: reduce) {
  .acp-quota-trigger, .acp-quota-popover-enter-active, .acp-quota-popover-leave-active { transition: none; }
}
</style>
