<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, useId, watch, type CSSProperties } from 'vue'
import type { ContextWindowView } from '../context-window'
import { vAppOverlay } from '../app-overlay'
import type { ContextImageOmissionReason } from '../types'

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
const workspace = ref<HTMLElement>()
let anchorObserver: ResizeObserver | undefined
let statusObserver: MutationObserver | undefined
const unavailable = '暂不可用'
const compact = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 2 })
const exact = new Intl.NumberFormat('zh-CN')
const percentFormatter = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 1 })
const omissionLabels: Record<ContextImageOmissionReason, string> = {
  model: '模型不支持图片',
  recency: '超出历史保留范围',
  budget: '超出请求预算',
  checkpoint: '所在历史已压缩',
  other: '其他原因'
}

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
const remainingTitle = computed(() => {
  const { remainingTokens, estimated } = props.context
  if (remainingTokens === undefined) return '剩余上下文'
  return `剩余 ${estimated ? '约 ' : ''}${contextTokens(remainingTokens)} tokens`
})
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
  if (props.context.cacheHitPercent !== undefined)
    available.push([`${turnLabel.value}缓存命中率`, percent(props.context.cacheHitPercent)])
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

const historyCounts = computed(() => {
  const history = props.context.history
  if (!history) return []
  const rows = [
    { label: '原文消息', count: history.originalMessages, unit: '条' },
    { label: '检查点摘要', count: history.summaries, unit: '条' },
    { label: '工具结果', count: history.toolResults, unit: '条' },
    { label: '发送图片', count: history.images, unit: '张' },
    { label: '省略图片', count: history.omittedImages, unit: '张' }
  ]
  return rows.flatMap(({ label, count, unit }) => count === undefined ? [] : [{ label, value: `${exact.format(count)} ${unit}` }])
})

function place(): void {
  if (!trigger.value || !open.value) return
  const anchor = trigger.value.getBoundingClientRect()
  if (!anchor.width || !anchor.height) {
    close()
    return
  }
  const bounds = workspace.value?.getBoundingClientRect()
  position.value = {
    '--anchor-left': `${anchor.left - (bounds?.left ?? 0)}px`,
    '--anchor-bottom': `${(bounds?.bottom ?? window.innerHeight) - anchor.top}px`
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
  workspace.value = trigger.value?.closest<HTMLElement>('.workspace-main') ?? undefined
  open.value = true
  place()
  void nextTick(() => panel.value?.focus({ preventScroll: true }))
}

function detach(): void {
  anchorObserver?.disconnect()
  anchorObserver = undefined
  statusObserver?.disconnect()
  statusObserver = undefined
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
  anchorObserver = new ResizeObserver(place)
  if (trigger.value) anchorObserver.observe(trigger.value)
  if (workspace.value) anchorObserver.observe(workspace.value)
  const composerRegion = trigger.value?.closest('.composer-region')
  if (composerRegion) anchorObserver.observe(composerRegion)
  const statusRow = trigger.value?.closest('.composer-status-row')
  if (statusRow) {
    // Neighboring metrics can move the trigger without resizing it or the footer.
    statusObserver = new MutationObserver(place)
    statusObserver.observe(statusRow, { childList: true, characterData: true, subtree: true })
  }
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
  <Teleport :to="workspace ?? 'body'">
    <Transition name="context-window-popover">
      <section v-if="open" v-app-overlay="'floating'" :id="popoverId" ref="panel" class="context-window-popover"
        :class="{ 'is-workspace-anchored': workspace }" :style="position"
        role="dialog" aria-label="上下文用量" tabindex="-1">
        <header class="context-window-heading">
          <strong>{{ remainingTitle }}</strong>
          <strong>{{ remaining === undefined ? unavailable : percent(remaining) }}</strong>
        </header>
        <dl class="context-window-group">
          <div v-if="context.contextModelRef && context.contextModelRef !== context.modelRef">
            <dt>实际请求模型</dt><dd>{{ context.contextModelRef }}</dd>
          </div>
          <div><dt>上下文容量</dt><dd>{{ context.capacity === undefined ? unavailable : `${contextTokens(context.capacity)} tokens` }}</dd></div>
          <div v-if="context.outputReserve !== undefined">
            <dt title="为单次模型回复预留在窗口内的输出空间">输出预留</dt><dd>{{ contextTokens(context.outputReserve) }} tokens</dd>
          </div>
          <div v-if="context.safeInputBudget !== undefined">
            <dt title="扣除输出预留和安全留白后，可用于输入的预算；自动压缩在接近该预算时触发">可用输入预算</dt>
            <dd>{{ contextTokens(context.safeInputBudget) }} tokens</dd>
          </div>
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
            <div v-if="context.turn?.ttftMs !== undefined">
              <dt title="首次模型请求到收到第一段思考、正文或工具调用的时间">首个 Token 耗时</dt>
              <dd>{{ duration(context.turn.ttftMs) }}</dd>
            </div>
            <div v-if="context.tokensPerSecond !== undefined">
              <dt :title="context.speedUsesTotalRequestTime ? '按完整模型请求耗时计算，包含等待时间' : '按流式输出耗时计算，扣除每次请求的首个 Token 等待时间'">{{ turnLabel }}平均输出速率</dt>
              <dd>{{ percentFormatter.format(context.tokensPerSecond) }} tokens/s</dd>
            </div>
            <div v-if="context.turn?.elapsedMs !== undefined"><dt>{{ turnLabel }}模型请求耗时</dt><dd>{{ duration(context.turn.elapsedMs) }}</dd></div>
          </dl>
          <dl class="context-window-group">
            <div v-if="context.sessionTotalTokens !== undefined"><dt>会话累计 tokens</dt><dd>{{ tokens(context.sessionTotalTokens) }}</dd></div>
            <div v-if="context.sessionTokensPerSecond !== undefined"><dt>会话平均输出速率</dt><dd>{{ percentFormatter.format(context.sessionTokensPerSecond) }} tokens/s</dd></div>
            <div v-if="context.sessionCacheHitPercent !== undefined"><dt>会话缓存命中率</dt><dd>{{ percent(context.sessionCacheHitPercent) }}</dd></div>
            <div><dt>最近一次工具上下文</dt><dd>{{ toolContext }}</dd></div>
          </dl>
          <section v-if="context.history" class="context-window-history" :aria-labelledby="`${popoverId}-history`">
            <h3 :id="`${popoverId}-history`">最近一次实际请求</h3>
            <dl class="context-window-group">
              <div v-for="row in historyCounts" :key="row.label"><dt>{{ row.label }}</dt><dd>{{ row.value }}</dd></div>
              <div v-if="context.history.imageOmissions?.length" class="context-window-breakdown-row">
                <dt>图片省略原因</dt>
                <dd class="context-window-breakdown">
                  <span v-for="{ reason, count } in context.history.imageOmissions" :key="reason">
                    {{ omissionLabels[reason] }} <strong>{{ exact.format(count) }} 张</strong>
                  </span>
                </dd>
              </div>
            </dl>
          </section>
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
  min-height: 24px;
  padding: 2px 7px;
  border: 0;
  border-radius: 999px;
  background: transparent;
  color: inherit;
  font: inherit;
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
  flex: none;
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
  /* Keep the popover inside its containing block even during a layout change. */
  --popover-edge: 10px;
  --popover-width: 464px;
  bottom: calc(var(--anchor-bottom) + 8px);
  left: clamp(var(--popover-edge), calc(var(--anchor-left) - 36px),
    max(var(--popover-edge), calc(100% - var(--popover-width) - var(--popover-edge))));
  width: min(var(--popover-width), calc(100% - 2 * var(--popover-edge)));
  max-height: max(0px, calc(100% - var(--anchor-bottom) - 8px - var(--popover-edge)));
  container: context-usage / inline-size;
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

.context-window-popover.is-workspace-anchored { position: absolute; }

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

.context-window-history { margin-top: 12px; padding-top: 10px; border-top: 1px solid var(--border); }
.context-window-history h3 { margin: 0; font-size: inherit; font-weight: 600; }
.context-window-history .context-window-group { margin-top: 6px; }

.context-window-popover-enter-active, .context-window-popover-leave-active { transition: opacity 125ms ease, transform 125ms ease; }
.context-window-popover-leave-active { pointer-events: none; }
.context-window-popover-enter-from, .context-window-popover-leave-to { opacity: 0; transform: translateY(5px) scale(.99); }

@container context-usage (max-width: 340px) {
  .context-window-heading { flex-wrap: wrap; gap: 4px 8px; }
  .context-window-group > div { gap: 8px; }
  .context-window-group .context-window-breakdown-row { display: grid; gap: 4px; }
  .context-window-breakdown { justify-content: flex-start; }
}

@media (prefers-reduced-motion: reduce) {
  .context-window-trigger, .context-window-popover-enter-active, .context-window-popover-leave-active { transition: none; }
}
</style>
