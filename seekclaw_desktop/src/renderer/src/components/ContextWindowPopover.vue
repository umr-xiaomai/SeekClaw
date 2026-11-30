<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, useId, watch, type CSSProperties } from 'vue'
import type { ContextWindowView } from '../context-window'

const props = defineProps<{
  context: ContextWindowView
  contextKey?: string
  disabled?: boolean
  acp?: boolean
}>()

const popoverId = useId()
const trigger = ref<HTMLButtonElement>()
const panel = ref<HTMLElement>()
const open = ref(false)
const position = ref<CSSProperties>({})
const unavailable = '暂不可用'
const compact = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 2 })
const exact = new Intl.NumberFormat('zh-CN')
const percentFormatter = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 1 })

function tokens(value?: number): string {
  return value === undefined ? unavailable : compact.format(value)
}

function contextTokens(value?: number): string {
  return props.acp && value !== undefined ? exact.format(value) : tokens(value)
}

function percent(value?: number): string {
  if (value === undefined) return unavailable
  if (value > 0 && value < 0.1) return '<0.1%'
  if (value > 99.9 && value < 100) return '>99.9%'
  return `${percentFormatter.format(value)}%`
}

function duration(milliseconds?: number): string {
  if (milliseconds === undefined) return unavailable
  if (milliseconds < 1000) return `${Math.round(milliseconds)} ms`
  return `${percentFormatter.format(milliseconds / 1000)} s`
}

const remaining = computed(() => props.context.remainingPercent)
const triggerText = computed(() => remaining.value === undefined ? '—' : percent(remaining.value))
const triggerLabel = computed(() => remaining.value === undefined ? '查看上下文，剩余暂不可用' : `查看上下文，剩余 ${triggerText.value}`)
const occupied = computed(() => {
  const { usedTokens, capacity, estimated } = props.context
  if (usedTokens === undefined) return unavailable
  const window = capacity === undefined || props.acp ? '' : ` / ${tokens(capacity)}`
  return `${estimated ? '约 ' : ''}${contextTokens(usedTokens)}${window} tokens`
})
const turnLabel = computed(() => props.context.turnScope === 'current' ? '本轮' : '最近一轮')
const breakdown = computed(() => {
  const usage = props.context.turn
  const counts: [string, number | undefined][] = [
    ['输入', usage?.totalInputTokens ?? usage?.inputTokens], ['输出', usage?.outputTokens],
    ['缓存读取', usage?.cachedInputTokens], ['缓存写入', usage?.cacheCreationInputTokens], ['推理', usage?.reasoningTokens]
  ]
  const available = counts.flatMap(([label, value]): [string, string][] =>
    value === undefined ? [] : [[label, tokens(value)]])
  if (props.context.cacheHitPercent !== undefined) available.push(['缓存命中率', percent(props.context.cacheHitPercent)])
  return available
})
const toolContext = computed(() => {
  const tools = props.context.toolContext
  if (!tools || Object.values(tools).every((value) => value === undefined)) return unavailable
  return [
    tools.toolCount === undefined ? undefined : `${tokens(tools.toolCount)} 个工具定义`,
    tools.callCount === undefined ? undefined : `${tokens(tools.callCount)} 次历史调用`,
    tools.tokens === undefined ? undefined : `约 ${tokens(tools.tokens)} tokens`
  ].filter(Boolean).join(' · ')
})

function place(): void {
  if (!trigger.value || !open.value) return
  const rect = trigger.value.getBoundingClientRect()
  const edge = 10
  const gap = 8
  const width = Math.min(464, window.innerWidth - edge * 2)
  const left = Math.max(edge, Math.min(rect.left - 36, window.innerWidth - width - edge))
  position.value = {
    width: `${width}px`, left: `${left}px`, bottom: `${window.innerHeight - rect.top + gap}px`,
    maxHeight: `${Math.max(0, rect.top - gap - edge)}px`
  }
}

function close(restoreFocus = false): void {
  if (!open.value) return
  open.value = false
  if (restoreFocus) trigger.value?.focus({ preventScroll: true })
}

function handleOutside(event: PointerEvent): void {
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
  open.value = true
  place()
  void nextTick(() => panel.value?.focus({ preventScroll: true }))
}

function detach(): void {
  document.removeEventListener('pointerdown', handleOutside, true)
  document.removeEventListener('keydown', handleEscape, true)
  window.removeEventListener('resize', place)
  window.removeEventListener('scroll', place, true)
}

watch(open, (visible) => {
  if (!visible) {
    detach()
    return
  }
  document.addEventListener('pointerdown', handleOutside, true)
  document.addEventListener('keydown', handleEscape, true)
  window.addEventListener('resize', place)
  window.addEventListener('scroll', place, true)
})
watch(() => [props.contextKey, props.context.modelRef, props.disabled, props.acp], () => close())
onBeforeUnmount(detach)
</script>

<template>
  <button
    ref="trigger"
    class="context-window-trigger"
    type="button"
    :disabled="disabled"
    :aria-label="triggerLabel"
    :title="triggerLabel"
    aria-haspopup="dialog"
    :aria-expanded="open"
    :aria-controls="open ? popoverId : undefined"
    @click="toggle"
  >
    <span class="context-window-ring" :class="{ 'is-unavailable': remaining === undefined }"
      :style="{ '--context-remaining': `${remaining ?? 0}%` }" aria-hidden="true" />
    <span>{{ triggerText }}</span>
  </button>
  <Teleport to="body">
    <Transition name="context-window-popover">
      <section v-if="open" :id="popoverId" ref="panel" class="context-window-popover" :style="position"
        role="dialog" aria-label="上下文用量" tabindex="-1">
        <header class="context-window-heading">
          <strong>{{ context.remainingTokens === undefined ? '剩余上下文' : `剩余 ${context.estimated ? '约 ' : ''}${contextTokens(context.remainingTokens)} tokens` }}</strong>
          <strong>{{ remaining === undefined ? unavailable : percent(remaining) }}</strong>
        </header>
        <dl class="context-window-group">
          <div v-if="context.contextModelRef && context.contextModelRef !== context.modelRef">
            <dt>实际请求模型</dt><dd>{{ context.contextModelRef }}</dd>
          </div>
          <div><dt>上下文容量</dt><dd>{{ context.capacity === undefined ? unavailable : `${contextTokens(context.capacity)} tokens` }}</dd></div>
          <div><dt>上下文已占用</dt><dd>{{ occupied }}</dd></div>
        </dl>
        <dl v-if="acp" class="context-window-group">
          <div><dt>数据来源</dt><dd>{{ context.capacity === undefined ? '等待 Antigravity 上报' : 'Antigravity CLI' }}</dd></div>
        </dl>
        <template v-else>
          <dl class="context-window-group">
            <div class="context-window-breakdown-row">
              <dt>{{ turnLabel }}模型用量</dt>
              <dd v-if="breakdown.length" class="context-window-breakdown">
                <span v-for="[label, value] in breakdown" :key="label">{{ label }} <strong>{{ value }}</strong></span>
              </dd>
              <dd v-else>{{ context.turn ? '模型未提供 token 用量' : context.turnScope === 'current' ? '等待模型请求完成' : '暂无用量记录' }}</dd>
            </div>
            <div v-if="context.turnTotalTokens !== undefined"><dt>{{ turnLabel }} token 合计</dt><dd>{{ tokens(context.turnTotalTokens) }}</dd></div>
            <div v-if="context.tokensPerSecond !== undefined">
              <dt :title="context.speedUsesTotalRequestTime ? '按完整模型请求耗时计算，包含等待时间' : undefined">平均输出速率</dt>
              <dd>{{ percentFormatter.format(context.tokensPerSecond) }} tokens/s</dd>
            </div>
            <div v-if="context.turn?.elapsedMs !== undefined"><dt>{{ turnLabel }}模型请求耗时</dt><dd>{{ duration(context.turn.elapsedMs) }}</dd></div>
          </dl>
          <dl class="context-window-group">
            <div v-if="context.sessionTotalTokens !== undefined"><dt>会话累计 tokens</dt><dd>{{ tokens(context.sessionTotalTokens) }}</dd></div>
            <div><dt>最近一次工具上下文</dt><dd>{{ toolContext }}</dd></div>
          </dl>
        </template>
      </section>
    </Transition>
  </Teleport>
</template>

<style scoped>
.context-window-trigger {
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
  cursor: pointer;
  transition: background 140ms ease, color 140ms ease;
}

.context-window-trigger:hover:not(:disabled), .context-window-trigger[aria-expanded='true'] {
  background: var(--surface-hover);
  color: var(--text);
}

.context-window-trigger:focus-visible {
  outline: 2px solid var(--border-strong);
  outline-offset: 1px;
}

.context-window-trigger:disabled { cursor: default; opacity: .55; }

.context-window-ring {
  width: 14px;
  height: 14px;
  border-radius: 50%;
  background: conic-gradient(currentColor var(--context-remaining), var(--border-strong) 0);
  mask: radial-gradient(farthest-side, transparent calc(100% - 2px), #000 calc(100% - 1.5px));
}

.context-window-ring.is-unavailable { background: var(--border-strong); }

.context-window-popover {
  position: fixed;
  z-index: 1001;
  overflow: auto;
  overscroll-behavior: contain;
  padding: 16px 18px;
  border: 1px solid var(--border);
  border-radius: 16px;
  background: var(--surface-raised);
  color: var(--text);
  box-shadow: 0 12px 38px color-mix(in srgb, #000 15%, transparent);
  font-size: var(--text-sm, 13px);
  line-height: 1.55;
  font-variant-numeric: tabular-nums;
  outline: none;
  transform-origin: bottom left;
}

.context-window-heading,
.context-window-group > div {
  display: flex;
  justify-content: space-between;
  align-items: baseline;
  gap: 16px;
}

.context-window-heading { font-size: var(--text-lg, 16px); }
.context-window-heading strong { font-weight: 600; }
.context-window-group { display: grid; gap: 4px; margin: 12px 0 0; }
.context-window-group dt { flex-shrink: 0; color: var(--text-secondary); }
.context-window-group dd { min-width: 0; margin: 0; text-align: right; overflow-wrap: anywhere; }
.context-window-breakdown { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 2px 10px; }
.context-window-breakdown span { white-space: nowrap; color: var(--text-secondary); }
.context-window-breakdown strong { color: var(--text); font-weight: 500; }

.context-window-popover-enter-active, .context-window-popover-leave-active { transition: opacity 125ms ease, transform 125ms ease; }
.context-window-popover-enter-from, .context-window-popover-leave-to { opacity: 0; transform: translateY(5px) scale(.99); }

@media (max-width: 390px) {
  .context-window-popover { padding: 12px; }
  .context-window-group > div { gap: 8px; }
  .context-window-group .context-window-breakdown-row { display: grid; gap: 4px; }
  .context-window-breakdown { justify-content: flex-start; }
}

@media (prefers-reduced-motion: reduce) {
  .context-window-trigger, .context-window-popover-enter-active, .context-window-popover-leave-active { transition: none; }
}
</style>
