<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId, watch, type CSSProperties } from 'vue'
import { Clock3, LoaderCircle, Pause, Square, Terminal, X } from '@lucide/vue'
import { vAppOverlay } from '../app-overlay'
import {
  backgroundTasksBarVisible,
  backgroundTasksLabel,
  formatRemaining,
  sessionRunningCommands,
  sessionSchedules,
  type BackgroundCommandInfo
} from '../background-tasks'
import { describeCron } from '../conversation-widgets'
import type { ScheduledTaskInfo } from '../types'

const props = defineProps<{
  sessionId: string
  scope: Record<string, unknown>
  contextKey?: string
  scheduledRunning?: boolean
  runningName?: string
  turnExecuting?: boolean
}>()

const popoverId = useId()
const trigger = ref<HTMLButtonElement>()
const panel = ref<HTMLElement>()
const anchored = ref<HTMLElement>()
const open = ref(false)
const position = ref<CSSProperties>({})
const tasks = ref<ScheduledTaskInfo[]>([])
const commands = ref<BackgroundCommandInfo[]>([])
const now = ref(Date.now())
const loaded = ref(false)
const busy = ref('')
const error = ref('')
let generation = 0
let disposed = false
let unsubscribe: (() => void) | undefined
let refreshTimer: ReturnType<typeof setInterval> | undefined
let tickTimer: ReturnType<typeof setInterval> | undefined
let anchorObserver: ResizeObserver | undefined

const schedules = computed(() => sessionSchedules(tasks.value, props.sessionId))
const runningCommands = computed(() => sessionRunningCommands(commands.value))
const runningScheduleName = computed(() => props.scheduledRunning === true ? (props.runningName ?? '') : undefined)
const hasTasks = computed(() => schedules.value.length > 0 || runningCommands.value.length > 0)
const visible = computed(() => backgroundTasksBarVisible({
  turnExecuting: props.turnExecuting,
  scheduledRunning: props.scheduledRunning,
  loaded: loaded.value,
  hasTasks: hasTasks.value
}))
const label = computed(() => backgroundTasksLabel(
  schedules.value, runningCommands.value, now.value, runningScheduleName.value))
const unmatchedRunning = computed(() => props.scheduledRunning === true
  && !schedules.value.some((task) => task.name === props.runningName))

function isRunningTask(task: ScheduledTaskInfo): boolean {
  return props.scheduledRunning === true && task.name === props.runningName
}

function scheduleMeta(task: ScheduledTaskInfo): string {
  if (isRunningTask(task)) return `${describeCron(task.cron)} · 正在运行…`
  const meta = [describeCron(task.cron)]
  const runAt = task.nextRunAt ? new Date(task.nextRunAt).getTime() : NaN
  if (Number.isFinite(runAt)) {
    const remaining = formatRemaining(runAt, now.value)
    if (remaining) meta.push(remaining)
  }
  return meta.join(' · ')
}

async function request<T>(method: string, params: Record<string, unknown> = {}): Promise<T> {
  const response = await window.seekclaw.daemon.request(method, params)
  return JSON.parse(response.data) as T
}

async function refresh(): Promise<void> {
  if (disposed) return
  const version = ++generation
  try {
    const [allTasks, sessionCommands] = await Promise.all([
      request<ScheduledTaskInfo[]>('schedule.list'),
      request<BackgroundCommandInfo[]>('command.list', { ...props.scope, sessionId: props.sessionId })
    ])
    if (disposed || version !== generation) return
    tasks.value = Array.isArray(allTasks) ? allTasks : []
    commands.value = Array.isArray(sessionCommands) ? sessionCommands : []
    loaded.value = true
    error.value = ''
  } catch (reason) {
    if (disposed || version !== generation) return
    if (!loaded.value) error.value = reason instanceof Error ? reason.message : String(reason)
  }
}

async function mutate(id: string, operation: () => Promise<void>): Promise<void> {
  if (busy.value || disposed) return
  busy.value = id
  error.value = ''
  try {
    await operation()
    await refresh()
  } catch (reason) {
    if (!disposed) error.value = reason instanceof Error ? reason.message : String(reason)
  } finally {
    if (!disposed) busy.value = ''
  }
}

function pause(task: ScheduledTaskInfo): void {
  void mutate(task.id, async () => {
    await request('schedule.toggle', { id: task.id, enabled: false })
  })
}

function stop(command: BackgroundCommandInfo): void {
  void mutate(command.sessionId, async () => {
    await request('command.terminate', {
      ...props.scope, sessionId: props.sessionId, commandId: command.sessionId
    })
  })
}

function place(): void {
  if (!trigger.value || !open.value) return
  const anchor = trigger.value.getBoundingClientRect()
  if (!anchor.width || !anchor.height) {
    close()
    return
  }
  const bounds = anchored.value?.getBoundingClientRect()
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

function markTransitionHidden(element: Element): void {
  element.setAttribute('inert', '')
  element.setAttribute('aria-hidden', 'true')
}

function markTransitionVisible(element: Element): void {
  element.removeAttribute('inert')
  element.removeAttribute('aria-hidden')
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
  anchored.value = trigger.value?.closest<HTMLElement>('.workspace-main') ?? undefined
  open.value = true
  place()
  void nextTick(() => panel.value?.focus({ preventScroll: true }))
}

function detach(): void {
  anchorObserver?.disconnect()
  anchorObserver = undefined
  document.removeEventListener('pointerdown', handleOutside, true)
  document.removeEventListener('keydown', handleEscape, true)
  window.removeEventListener('resize', place)
  window.removeEventListener('scroll', place, true)
}

watch(open, (value) => {
  if (!value) {
    detach()
    return
  }
  document.addEventListener('pointerdown', handleOutside, true)
  document.addEventListener('keydown', handleEscape, true)
  window.addEventListener('resize', place)
  window.addEventListener('scroll', place, true)
  anchorObserver = new ResizeObserver(place)
  if (trigger.value) anchorObserver.observe(trigger.value)
  if (anchored.value) anchorObserver.observe(anchored.value)
})

watch(visible, (value) => {
  if (!value) close()
}, { flush: 'sync' })

watch(() => [props.sessionId, props.contextKey], () => {
  close()
  tasks.value = []
  commands.value = []
  loaded.value = false
  error.value = ''
  busy.value = ''
  generation++
  void refresh()
})

onMounted(() => {
  void refresh()
  unsubscribe = window.seekclaw.daemon.onEvent((event) => {
    if (event.event === 'schedule.changed' || event.event === 'schedule.updated' || event.event === 'schedule.run'
      || event.event === 'done' || event.event === 'cancelled' || event.event === 'error') {
      void refresh()
    }
  })
  refreshTimer = setInterval(() => void refresh(), 10_000)
  tickTimer = setInterval(() => { now.value = Date.now() }, 1_000)
})

onBeforeUnmount(() => {
  disposed = true
  generation++
  unsubscribe?.()
  if (refreshTimer) clearInterval(refreshTimer)
  if (tickTimer) clearInterval(tickTimer)
  detach()
})
</script>

<template>
  <Transition name="background-tasks-bar" @before-enter="markTransitionVisible" @before-leave="markTransitionHidden">
    <div v-if="visible" class="background-tasks">
      <button
        ref="trigger"
        type="button"
        class="background-tasks-trigger"
        :aria-label="`后台任务：${label}`"
        :title="label"
        aria-haspopup="dialog"
        :aria-expanded="open"
        :aria-controls="open ? popoverId : undefined"
        @click="toggle"
      >
        <Clock3 :size="14" :stroke-width="1.7" aria-hidden="true" />
        <span class="thinking-shimmer">{{ label }}</span>
      </button>
      <Teleport :to="anchored ?? 'body'">
        <Transition name="background-tasks-popover" @before-enter="markTransitionVisible" @before-leave="markTransitionHidden">
          <section v-if="open" v-app-overlay="'floating'" :id="popoverId" ref="panel"
            class="background-tasks-popover" :class="{ 'is-workspace-anchored': anchored }" :style="position"
            role="dialog" aria-label="后台任务" tabindex="-1">
            <header class="background-tasks-heading">
              <strong>后台任务</strong>
              <button type="button" class="background-tasks-close" aria-label="关闭后台任务" @click="close(true)">
                <X :size="14" aria-hidden="true" />
              </button>
            </header>
            <ul class="background-tasks-list">
              <li v-if="unmatchedRunning" class="background-task-row">
                <span class="background-task-icon is-running" aria-hidden="true"><LoaderCircle :size="15" class="spin" /></span>
                <span class="background-task-text">
                  <span class="background-task-title">{{ runningName || '定时任务' }}</span>
                  <span class="background-task-meta">正在运行…</span>
                </span>
              </li>
              <li v-for="task in schedules" :key="task.id" class="background-task-row">
                <span class="background-task-icon" :class="{ 'is-running': isRunningTask(task) }" aria-hidden="true">
                  <LoaderCircle v-if="isRunningTask(task)" :size="15" class="spin" />
                  <Clock3 v-else :size="15" />
                </span>
                <span class="background-task-text">
                  <span class="background-task-title">{{ task.name || '定时任务' }}</span>
                  <span class="background-task-meta">{{ scheduleMeta(task) }}</span>
                </span>
                <button type="button" class="background-task-action" :disabled="Boolean(busy)"
                  :aria-label="`暂停定时任务 ${task.name || ''}`.trim()" title="暂停" @click="pause(task)">
                  <LoaderCircle v-if="busy === task.id" :size="14" class="spin" aria-hidden="true" />
                  <Pause v-else :size="14" aria-hidden="true" />
                </button>
              </li>
              <li v-for="command in runningCommands" :key="command.sessionId" class="background-task-row">
                <span class="background-task-icon" aria-hidden="true"><Terminal :size="15" /></span>
                <span class="background-task-text">
                  <code class="background-task-title" :title="command.command">{{ command.command }}</code>
                  <span class="background-task-meta">后台命令 · 运行中</span>
                </span>
                <button type="button" class="background-task-action" :disabled="Boolean(busy)"
                  :aria-label="`停止后台命令 ${command.command}`" title="停止" @click="stop(command)">
                  <LoaderCircle v-if="busy === command.sessionId" :size="14" class="spin" aria-hidden="true" />
                  <Square v-else :size="10" fill="currentColor" aria-hidden="true" />
                </button>
              </li>
            </ul>
            <p v-if="error" class="background-tasks-error" role="alert">{{ error }}</p>
          </section>
        </Transition>
      </Teleport>
    </div>
  </Transition>
</template>

<style scoped>
.background-tasks { min-width: 0; margin: 0 0 14px; }

.background-tasks-trigger {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  max-width: 100%;
  min-height: 28px;
  margin-left: -7px;
  padding: 3px 7px;
  border: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--text-muted);
  font: inherit;
  font-size: 13px;
  line-height: 1.45;
  font-variant-numeric: tabular-nums;
  cursor: pointer;
}

.background-tasks-trigger > svg { flex: none; }

.background-tasks-trigger > span {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.background-tasks-trigger:is(:hover, [aria-expanded='true']) {
  color: var(--text);
  background: var(--chat-control-hover);
}

.background-tasks-trigger:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }

.background-tasks-popover {
  position: fixed;
  z-index: 1001;
  --popover-edge: 10px;
  --popover-width: 340px;
  bottom: calc(var(--anchor-bottom) + 8px);
  left: clamp(var(--popover-edge), calc(var(--anchor-left) - 10px),
    max(var(--popover-edge), calc(100% - var(--popover-width) - var(--popover-edge))));
  width: min(var(--popover-width), calc(100% - 2 * var(--popover-edge)));
  max-height: max(0px, calc(100% - var(--anchor-bottom) - 8px - var(--popover-edge)));
  overflow: auto;
  overscroll-behavior: contain;
  padding: 12px 10px 10px;
  border: 1px solid var(--border);
  border-radius: 14px;
  background: var(--surface-raised);
  color: var(--text);
  box-shadow: 0 12px 32px light-dark(rgb(0 0 0 / 12%), rgb(0 0 0 / 38%)),
    0 2px 5px light-dark(rgb(0 0 0 / 5%), rgb(0 0 0 / 16%));
  font-size: 13px;
  line-height: 1.45;
  font-variant-numeric: tabular-nums;
  outline: none;
  transform-origin: bottom left;
}

.background-tasks-popover.is-workspace-anchored { position: absolute; }

.background-tasks-heading {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 2px 6px 8px;
}

.background-tasks-heading strong {
  color: var(--text-muted);
  font-size: 12px;
  font-weight: 500;
}

.background-tasks-close {
  display: inline-grid;
  place-items: center;
  width: 24px;
  height: 24px;
  padding: 0;
  border: 0;
  border-radius: 7px;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
}

.background-tasks-close:is(:hover, :focus-visible) { color: var(--text); background: var(--chat-control-hover); }

.background-tasks-list {
  display: grid;
  gap: 2px;
  margin: 0;
  padding: 0;
  list-style: none;
}

.background-task-row {
  display: flex;
  align-items: center;
  gap: 10px;
  min-width: 0;
  padding: 7px 6px;
  border-radius: 9px;
}

.background-task-row:is(:hover, :focus-within) { background: var(--chat-control-hover); }

.background-task-icon {
  display: inline-grid;
  place-items: center;
  flex: none;
  width: 16px;
  color: var(--text-muted);
}

.background-task-icon.is-running { color: var(--accent); }

.background-task-text { display: grid; flex: 1 1 auto; gap: 1px; min-width: 0; }

.background-task-title {
  overflow: hidden;
  color: var(--text);
  font-size: 13px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

code.background-task-title { font: 12px/1.4 var(--font-mono, ui-monospace, monospace); }

.background-task-meta {
  overflow: hidden;
  color: var(--text-muted);
  font-size: 12px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.background-task-action {
  display: inline-grid;
  place-items: center;
  flex: none;
  width: 26px;
  height: 26px;
  padding: 0;
  border: 1px solid var(--border);
  border-radius: 50%;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
  opacity: 0;
  transition: opacity 110ms ease, color 110ms ease, background 110ms ease;
}

.background-task-row:is(:hover, :focus-within) .background-task-action,
.background-task-action:focus-visible { opacity: 1; }

.background-task-action:hover:not(:disabled) { color: var(--text); background: var(--chat-control-hover); }
.background-task-action:disabled { opacity: 0.5; cursor: default; }
.background-task-action:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }

.background-tasks-error {
  margin: 8px 6px 2px;
  color: var(--danger);
  font-size: 12px;
  overflow-wrap: anywhere;
}

.background-tasks-bar-enter-active,
.background-tasks-bar-leave-active { transition: opacity 160ms ease, transform 160ms ease; }
.background-tasks-bar-leave-active { pointer-events: none; }
.background-tasks-bar-enter-from,
.background-tasks-bar-leave-to { opacity: 0; transform: translateY(4px); }

.background-tasks-popover-enter-active,
.background-tasks-popover-leave-active { transition: opacity 125ms ease, transform 125ms ease; }
.background-tasks-popover-leave-active { pointer-events: none; }
.background-tasks-popover-enter-from,
.background-tasks-popover-leave-to { opacity: 0; transform: translateY(5px) scale(0.99); }

@media (hover: none) {
  .background-task-action { opacity: 1; }
}

@media (prefers-reduced-motion: reduce) {
  .background-task-action,
  .background-tasks-bar-enter-active,
  .background-tasks-bar-leave-active,
  .background-tasks-popover-enter-active,
  .background-tasks-popover-leave-active { transition: none; }
}
</style>
