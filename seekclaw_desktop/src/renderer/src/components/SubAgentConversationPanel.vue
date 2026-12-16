<script setup lang="ts">
import { useWorkspaceDockResize, type DockResizePhase } from '../workspace-dock-resize'
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'
import { ArrowLeft, Bot, Check, ChevronRight, CircleAlert, LoaderCircle } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import type { SubAgentActivity, ToolActivity } from '../types'
import { formatModelName, formatRelativeTime } from '../app-helpers'
import { buildConversationProjection } from '../conversation-process'
import { approachingHistoryStart, historyStartInput } from '../conversation-scroll'
import { conversationSubAgentEmblemIndices } from '../subagent-groups'
import type { ToolDiffPreview } from '../conversation-diffs'
import { subAgentName, subAgentStatusLabel, type ThreadSubAgentEntry } from '../subagent-activity'
import { createSubAgentConversationSource, emptySubAgentConversation } from '../subagent-conversation'
import { collectSubAgentEmblemIndices, subAgentEmblem } from '../subagent-emblems'
import ConversationProcess from './ConversationProcess.vue'

const DEFAULT_PANEL_WIDTH = 520
const MIN_PANEL_WIDTH = 320

const props = withDefaults(defineProps<{
  agent: SubAgentActivity
  agents?: ThreadSubAgentEntry[]
  parentEmblemIndices?: ReadonlyMap<string, number>
  sessionId: string
  workspace?: string
  width?: number
}>(), {
  agents: () => [],
  width: DEFAULT_PANEL_WIDTH
})

const emit = defineEmits<{
  close: []
  openDiffPreview: [preview: ToolDiffPreview, trigger: HTMLButtonElement]
  openDiff: [path: string, diff: string]
  openBrowserResult: [tool: ToolActivity, sessionId?: string]
  resize: [width: number, phase?: DockResizePhase]
  selectAgent: [agent: SubAgentActivity]
}>()

const viewMode = ref<'detail' | 'list'>('detail')
const snapshot = shallowRef(emptySubAgentConversation())
const panelShell = ref<InstanceType<typeof WorkspaceSidePanel> | null>(null)
const panelRef = computed(() => panelShell.value?.element)
const scroller = ref<HTMLElement | null>(null)
let previousScrollTop = 0
const followOutput = ref(true)
const nowTick = ref(Date.now())
let relativeTimer: ReturnType<typeof setInterval> | undefined

const currentAgent = computed<SubAgentActivity>(() => ({
  ...props.agent,
  status: snapshot.value.task?.status ?? props.agent.status
}))
const running = computed(() => ['starting', 'running'].includes(currentAgent.value.status))
const output = computed(() => snapshot.value.task?.output || props.agent.output)
const failure = computed(() => snapshot.value.task?.error)
const childSessionId = computed(() => snapshot.value.task?.sessionId || currentAgent.value.childSessionId)
const childWorkspace = computed(() => {
  const task = snapshot.value.task
  if (task?.sessionGlobal) return undefined
  return task?.sessionWorkspace || (task?.workspace && props.workspace ? task.workspace : props.workspace)
})
const rawModel = computed(() => snapshot.value.model || currentAgent.value.model || '')
const displayModel = computed(() => (rawModel.value ? formatModelName(rawModel.value) : ''))

const effectiveMessages = computed(() => {
  if (snapshot.value.messages.length > 0) return snapshot.value.messages
  if (!snapshot.value.loading && output.value) {
    return [
      ...(currentAgent.value.task
        ? [{ id: `subagent-fallback-user:${currentAgent.value.id}`, role: 'user' as const, content: currentAgent.value.task, createdAt: 0 }]
        : []),
      { id: `subagent-fallback-output:${currentAgent.value.id}`, role: 'assistant' as const, content: output.value, state: 'done' as const, createdAt: 0 }
    ]
  }
  return []
})

const streamingAssistantId = computed(() => {
  if (!running.value) return undefined
  const lastAssistant = [...effectiveMessages.value].reverse().find((m) => m.role === 'assistant')
  return lastAssistant?.id
})

const timelineEmblemIndices = computed(() => conversationSubAgentEmblemIndices(effectiveMessages.value))
const projection = computed(() => buildConversationProjection(effectiveMessages.value, {
  running: running.value,
  assistantId: streamingAssistantId.value
}))

const overviewEntries = computed<ThreadSubAgentEntry[]>(() => {
  if (props.agents.length > 0) {
    return props.agents.map((entry) =>
      entry.agent.id === currentAgent.value.id
        ? { ...entry, agent: currentAgent.value, active: running.value }
        : entry
    )
  }
  return [{ agent: currentAgent.value, updatedAt: Date.now(), active: running.value }]
})

const activeEntries = computed(() => overviewEntries.value.filter((entry) => entry.active))
const settledEntries = computed(() => overviewEntries.value.filter((entry) => !entry.active))

const emblemIndexById = computed(() => {
  const orderedAgents = overviewEntries.value.map((entry) => entry.agent)
  if (!orderedAgents.some((a) => a.id === currentAgent.value.id)) {
    orderedAgents.unshift(currentAgent.value)
  }
  const indices = collectSubAgentEmblemIndices(orderedAgents)
  for (const [id, index] of props.parentEmblemIndices ?? []) indices.set(id, index)
  return indices
})

const currentEmblem = computed(() => subAgentEmblem(currentAgent.value.id, emblemIndexById.value))
const panelStyle = computed(() => ({
  '--subagent-panel-width': `${props.width}px`
}))

const source = createSubAgentConversationSource(window.seekclaw.daemon, (state) => {
  const previous = snapshot.value
  const element = scroller.value
  const prepended = previous.loadingOlder && !state.loadingOlder
    && previous.messages[0]?.id !== state.messages[0]?.id
    && state.messages.some(message => message.id === previous.messages[0]?.id)
  const scrollTop = element?.scrollTop ?? 0
  const scrollHeight = element?.scrollHeight ?? 0
  snapshot.value = state
  if (prepended && element) {
    void nextTick(() => {
      if (snapshot.value.session === state.session && scroller.value === element) {
        element.scrollTop = scrollTop + element.scrollHeight - scrollHeight
        previousScrollTop = element.scrollTop
      }
    })
  } else if (followOutput.value && viewMode.value === 'detail') {
    void nextTick(() => {
      if (scroller.value && followOutput.value) {
        scroller.value.scrollTop = scroller.value.scrollHeight
        previousScrollTop = scroller.value.scrollTop
      }
    })
  }
})

const historyInput = historyStartInput(loadOlder)

function loadOlder(): void {
  if (!snapshot.value.hasOlder || snapshot.value.loadingOlder || snapshot.value.loading) return
  followOutput.value = false
  void source.loadOlder()
}

watch(scroller, () => { previousScrollTop = 0 })

watch(() => [props.agent.id, props.agent.runId, props.agent.requestId, props.sessionId, props.workspace] as const, () => {
  viewMode.value = 'detail'
  followOutput.value = true
  previousScrollTop = 0
  void source.select({ agent: props.agent, parentSessionId: props.sessionId, workspace: props.workspace })
}, { immediate: true })

watch(viewMode, (mode) => {
  if (relativeTimer) {
    clearInterval(relativeTimer)
    relativeTimer = undefined
  }
  if (mode === 'list') {
    nowTick.value = Date.now()
    relativeTimer = setInterval(() => {
      nowTick.value = Date.now()
    }, 30_000)
  }
})

function openAgentDetail(agent: SubAgentActivity): void {
  viewMode.value = 'detail'
  if (agent.id === props.agent.id && agent.runId === props.agent.runId) {
    followOutput.value = true
    return
  }
  emit('selectAgent', agent)
}

function openNestedSubAgent(child: SubAgentActivity): void {
  const matched = overviewEntries.value.find((entry) => entry.agent.id === child.id)?.agent
  openAgentDetail(matched ?? child)
}

function onScroll(): void {
  const element = scroller.value
  if (!element) return
  const nearStart = approachingHistoryStart(element.scrollTop, previousScrollTop)
  previousScrollTop = element.scrollTop
  followOutput.value = element.scrollHeight - element.scrollTop - element.clientHeight < 64
  if (nearStart) loadOlder()
}

const { resizing, startResize, resetPanelWidth } = useWorkspaceDockResize({
  element: () => panelRef.value,
  defaultWidth: DEFAULT_PANEL_WIDTH,
  closeBelow: MIN_PANEL_WIDTH - 40,
  close: () => emit('close'),
  resize: (width, phase) => emit('resize', width, phase)
})

onBeforeUnmount(() => {
  if (relativeTimer) clearInterval(relativeTimer)
  source.dispose()
})
</script>

<template>
  <WorkspaceSidePanel
    ref="panelShell"
    class="subagent-conversation-panel"
    :class="{ 'is-resizing': resizing }"
    :style="panelStyle"
    aria-label="子智能体会话"
    close-label="关闭子智能体"
    resize-label="调整子智能体面板宽度"
    @close="emit('close')"
    @resize-start="startResize"
    @resize-reset="resetPanelWidth"
  >
    <template #header>
      <Bot :size="15" class="subagent-tab-icon" aria-hidden="true" />
      <h2>子智能体</h2>
    </template>
    <template v-if="viewMode === 'list'">
      <div class="subagent-overview-scroll">
        <section class="subagent-overview-section" aria-label="已开启的子代理">
          <h3 class="subagent-overview-heading">已开启 · {{ activeEntries.length }}</h3>
          <p v-if="activeEntries.length === 0" class="subagent-overview-empty">没有已开启的子代理</p>
          <div v-else class="subagent-overview-list">
            <button
              v-for="entry in activeEntries"
              :key="entry.agent.id"
              type="button"
              class="subagent-overview-row"
              @click="openAgentDetail(entry.agent)"
            >
              <svg class="agent-emblem" viewBox="0 0 16 16" width="18" height="18" aria-hidden="true">
                <path :d="subAgentEmblem(entry.agent.id, emblemIndexById).path" :fill="subAgentEmblem(entry.agent.id, emblemIndexById).color" fill-rule="evenodd" />
              </svg>
              <span class="subagent-overview-name">{{ subAgentName(entry.agent) }}</span>
              <span class="subagent-overview-status">
                <LoaderCircle :size="12" class="child-spin" aria-hidden="true" />
                <span>{{ subAgentStatusLabel(entry.agent) }}</span>
              </span>
            </button>
          </div>
        </section>

        <section class="subagent-overview-section" aria-label="已完成的子代理">
          <h3 class="subagent-overview-heading">完成 · {{ settledEntries.length }}</h3>
          <p v-if="settledEntries.length === 0" class="subagent-overview-empty">没有已完成的子代理</p>
          <div v-else class="subagent-overview-list">
            <button
              v-for="entry in settledEntries"
              :key="entry.agent.id"
              type="button"
              class="subagent-overview-row"
              @click="openAgentDetail(entry.agent)"
            >
              <svg class="agent-emblem" viewBox="0 0 16 16" width="18" height="18" aria-hidden="true">
                <path :d="subAgentEmblem(entry.agent.id, emblemIndexById).path" :fill="subAgentEmblem(entry.agent.id, emblemIndexById).color" fill-rule="evenodd" />
              </svg>
              <span class="subagent-overview-name">{{ subAgentName(entry.agent) }}</span>
              <span
                v-if="entry.agent.status !== 'completed'"
                class="subagent-overview-badge"
                :class="{ failed: entry.agent.status === 'failed' }"
              >
                {{ subAgentStatusLabel(entry.agent) }}
              </span>
              <time
                v-if="entry.updatedAt"
                class="subagent-overview-time"
                :datetime="new Date(entry.updatedAt).toISOString()"
              >
                {{ formatRelativeTime(entry.updatedAt, nowTick) }}
              </time>
            </button>
          </div>
        </section>
      </div>
    </template>

    <template v-else>
      <header class="subagent-detail-header">
        <div class="subagent-detail-title">
          <button
            type="button"
            class="subagent-back-btn"
            title="返回子智能体列表"
            aria-label="返回子智能体列表"
            @click="viewMode = 'list'"
          >
            <ArrowLeft :size="16" aria-hidden="true" />
          </button>
          <svg class="agent-emblem" viewBox="0 0 16 16" width="18" height="18" aria-hidden="true">
            <path :d="currentEmblem.path" :fill="currentEmblem.color" fill-rule="evenodd" />
          </svg>
          <h2 class="subagent-detail-name" :title="subAgentName(currentAgent)">{{ subAgentName(currentAgent) }}</h2>
          <span
            v-if="currentAgent.status !== 'unknown'"
            class="subagent-detail-status"
            :class="{ failed: currentAgent.status === 'failed', completed: currentAgent.status === 'completed' }"
          >
            <LoaderCircle v-if="running" :size="12" class="child-spin" aria-hidden="true" />
            <Check v-else-if="currentAgent.status === 'completed'" :size="12" aria-hidden="true" />
            <CircleAlert v-else :size="12" aria-hidden="true" />
            <span>{{ subAgentStatusLabel(currentAgent) }}</span>
          </span>
        </div>
        <span v-if="displayModel" class="subagent-detail-model" :title="rawModel">{{ displayModel }}</span>
      </header>

      <div ref="scroller" class="subagent-detail-scroll" :aria-busy="snapshot.loading || snapshot.loadingOlder"
        v-on="historyInput" @scroll="onScroll">
        <div class="conversation-content subagent-conversation-content">
          <div v-if="snapshot.loading && !snapshot.messages.length" class="child-empty" role="status">
            <LoaderCircle :size="20" class="child-spin" aria-hidden="true" />
            <span>正在加载工作过程…</span>
          </div>

          <div v-if="snapshot.error" class="child-load-error" role="alert">
            <CircleAlert :size="16" aria-hidden="true" />
            <div>
              <strong>暂时无法加载对话</strong>
              <p>{{ snapshot.error }}</p>
              <button type="button" @click="snapshot.olderError ? loadOlder() : source.refresh()">重试</button>
            </div>
          </div>

          <template v-if="projection.turns.length">
            <ConversationProcess
              v-for="turn in projection.turns"
              :key="turn.id"
              :turn="turn"
              :image-sources="projection.imageSources"
              :emblem-indices="timelineEmblemIndices"
              :session-id="childSessionId"
              :workspace="childWorkspace"
              :assistant-id="streamingAssistantId"
              :read-only="true"
              :compact-task-prompt="true"
              @open-diff="(path, diff) => emit('openDiff', path, diff)"
              @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)"
              @open-browser-result="emit('openBrowserResult', $event, childSessionId)"
              @open-sub-agent="openNestedSubAgent"
            />
          </template>
          <template v-else-if="!snapshot.loading">
            <details v-if="currentAgent.task" class="subagent-fallback-task">
              <summary>
                <ChevronRight :size="14" class="subagent-fallback-chevron" aria-hidden="true" />
                <span>任务指令</span>
              </summary>
              <div class="subagent-fallback-text">{{ currentAgent.task }}</div>
            </details>
            <div v-if="!snapshot.error" class="child-empty">
              <svg class="agent-emblem" viewBox="0 0 16 16" width="24" height="24" aria-hidden="true">
                <path :d="currentEmblem.path" :fill="currentEmblem.color" fill-rule="evenodd" />
              </svg>
              <span>{{ running ? '正在开始工作…' : '此子智能体暂无对话记录' }}</span>
            </div>
          </template>

          <div
            v-if="failure && !snapshot.messages.some(message => message.errorMessage === failure)"
            class="child-message-error"
            role="alert"
          >
            <CircleAlert :size="15" aria-hidden="true" />
            <span>{{ failure }}</span>
          </div>
        </div>
      </div>
    </template>
  </WorkspaceSidePanel>
</template>

<style scoped>
.subagent-conversation-panel { --workspace-panel-width: var(--subagent-panel-width, 520px); }

.subagent-conversation-panel.is-resizing,
.subagent-conversation-panel.is-resizing * {
  user-select: none;
  transition: none !important;
}

.subagent-tab-icon { flex: none; color: var(--text-secondary); }

.subagent-detail-header {
  display: flex;
  flex: none;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  min-height: 46px;
  padding: 8px 18px;
  border-bottom: 1px solid color-mix(in srgb, var(--border) 75%, transparent);
}

.subagent-detail-title {
  display: flex;
  flex: 1;
  min-width: 0;
  align-items: center;
  gap: 8px;
}

.subagent-back-btn {
  display: grid;
  place-items: center;
  flex: none;
  width: 26px;
  height: 26px;
  margin-left: -4px;
  padding: 0;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--text-secondary);
  cursor: pointer;
  transition: background 140ms ease, color 140ms ease;
}

.subagent-back-btn:hover {
  background: var(--surface-hover);
  color: var(--text);
}

.agent-emblem {
  flex: none;
}

.subagent-detail-name {
  margin: 0;
  min-width: 0;
  overflow: hidden;
  color: var(--text);
  font-size: 14px;
  font-weight: 600;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.subagent-detail-status {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  font-size: 11.5px;
  color: var(--text-muted);
}

.subagent-detail-status.completed {
  color: var(--hl-addition-color);
}

.subagent-detail-status.failed {
  color: var(--danger);
}

.subagent-detail-model {
  flex: none;
  max-width: 42%;
  overflow: hidden;
  color: var(--text-muted);
  font-size: 12.5px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.subagent-overview-scroll,
.subagent-detail-scroll {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  overflow-x: hidden;
  overscroll-behavior: contain;
  scrollbar-gutter: stable;
}

.subagent-overview-scroll {
  padding: 18px 20px 28px;
  display: flex;
  flex-direction: column;
  gap: 24px;
}

.subagent-overview-section {
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.subagent-overview-heading {
  margin: 0;
  color: var(--text-muted);
  font-size: 13px;
  font-weight: 500;
}

.subagent-overview-empty {
  margin: 2px 0 0;
  color: var(--text-muted);
  font-size: 13.5px;
}

.subagent-overview-list {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.subagent-overview-row {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  min-height: 38px;
  padding: 7px 8px;
  margin: 0 -8px;
  border: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--text);
  font-size: 13.5px;
  text-align: left;
  cursor: pointer;
  transition: background 140ms ease;
}

.subagent-overview-row:hover {
  background: var(--surface-hover);
}

.subagent-overview-name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  font-weight: 500;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.subagent-overview-status,
.subagent-overview-time {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  flex: none;
  color: var(--text-muted);
  font-size: 12.5px;
  white-space: nowrap;
}

.subagent-overview-badge {
  flex: none;
  padding: 1px 6px;
  border-radius: 999px;
  background: var(--surface-hover);
  color: var(--text-secondary);
  font-size: 11px;
}

.subagent-overview-badge.failed {
  color: var(--danger);
}

.subagent-detail-scroll {
  padding: 8px 20px 32px;
}

.conversation-content.subagent-conversation-content {
  width: 100%;
  max-width: none;
  min-height: 0;
  margin: 0;
  padding: 0;
}

.subagent-conversation-content :deep(.message) {
  margin-bottom: 14px;
}

.subagent-conversation-content :deep(.message-user.is-compact-prompt) {
  justify-content: flex-start;
  margin-bottom: 10px;
}

.subagent-fallback-task {
  margin-bottom: 14px;
  color: var(--text-muted);
  font-size: 13px;
}

.subagent-fallback-task summary {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 28px;
  list-style: none;
  cursor: pointer;
}

.subagent-fallback-task summary::-webkit-details-marker {
  display: none;
}

.subagent-fallback-chevron {
  flex: none;
  transition: transform 120ms ease;
}

.subagent-fallback-task[open] .subagent-fallback-chevron {
  transform: rotate(90deg);
}

.subagent-fallback-text {
  margin: 4px 0 8px 6px;
  padding: 6px 0 6px 14px;
  border-left: 1px solid var(--border);
  color: var(--text-secondary);
  line-height: 1.65;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.child-empty {
  display: flex;
  min-height: 140px;
  align-items: center;
  justify-content: center;
  flex-direction: column;
  gap: 12px;
  color: var(--text-muted);
  font-size: 12.5px;
}

.child-load-error {
  display: flex;
  gap: 9px;
  margin-bottom: 18px;
  color: var(--text-secondary);
  font-size: 12.5px;
  line-height: 1.65;
}

.child-load-error > svg {
  flex: none;
  margin-top: 2px;
  color: var(--danger);
}

.child-load-error strong {
  color: var(--text);
  font-weight: 500;
}

.child-load-error p {
  margin: 3px 0 7px;
  overflow-wrap: anywhere;
}

.child-load-error button {
  padding: 0;
  border: 0;
  background: transparent;
  color: var(--text);
  text-decoration: underline;
  text-underline-offset: 3px;
  cursor: pointer;
}

.child-message-error {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  margin-top: 12px;
  color: var(--danger);
  font-size: 12.5px;
  line-height: 1.65;
  overflow-wrap: anywhere;
}

.child-message-error > svg {
  flex: none;
  margin-top: 3px;
}

.child-spin {
  animation: child-spin 1s linear infinite;
}

.subagent-conversation-panel :is(button):focus-visible,
.subagent-fallback-task summary:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 2px;
}

@keyframes child-spin {
  to { transform: rotate(360deg); }
}

@media (prefers-reduced-motion: reduce) {
  .child-spin,
  .subagent-fallback-chevron {
    animation: none;
    transition: none;
  }
}

@container (max-width: 360px) {
  .subagent-detail-header {
    padding-inline: 14px;
  }
  .subagent-detail-scroll,
  .subagent-overview-scroll {
    padding-inline: 14px;
  }
}
</style>
