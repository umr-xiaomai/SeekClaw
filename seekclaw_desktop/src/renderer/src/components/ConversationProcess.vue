<script setup lang="ts">
import { Check, ChevronRight, CircleAlert } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { messageMatches } from '../app-helpers'
import { collectTurnDiff, type ToolDiffPreview } from '../conversation-diffs'
import { hasVisibleProcessMessage, type ConversationProcessItem, type ConversationTurnProjection } from '../conversation-process'
import { animateReverseLineCollapse, captureCollapseSnapshot, type CollapseSnapshot, type ReverseCollapseController } from '../reverse-collapse'
import { groupSubAgentRuns, isDelegation, isSubAgentPoll, type SubAgentExecutionBatch } from '../subagent-groups'
import { extractThinkingHeading } from '../thinking-status'
import type { ChatMessage, SubAgentActivity, ToolActivity } from '../types'
import ConversationMessage from './ConversationMessage.vue'
import ConversationCompactionNotice from './ConversationCompactionNotice.vue'
import ConversationWidgets from './ConversationWidgets.vue'
import ProcessActivityGroup from './ProcessActivityGroup.vue'
import SubAgentExecutionGroup from './SubAgentExecutionGroup.vue'
import ToolCallRow from './ToolCallRow.vue'
import { groupCompletedFileEdits, groupExplorationTools, phaseStatusText, preparingToolLabel, type DisplayToolActivity } from './tool-presentation'

const props = withDefaults(defineProps<{
  turn: ConversationTurnProjection
  assistantId?: string
  sessionId?: string
  workspace?: string
  executionWorkspace?: string
  phase?: string
  contextCompaction?: 'running' | 'resuming'
  hiddenFooterMessageId?: string
  /** Approval and clarification panels already indicate that the turn is paused. */
  awaitingUser?: boolean
  approvalCallIds?: ReadonlySet<string>
  activeApprovalCallId?: string
  imageSources?: Record<string, string>
  query?: string
  searchHitId?: string
  /** Optional controlled state, retained by the virtualized conversation view. */
  expanded?: boolean
  /** Open activity disclosures, retained when a virtualized turn leaves the viewport. */
  activityDisclosures?: ReadonlySet<string>
  subAgentDisclosures?: ReadonlyMap<string, boolean>
  emblemIndices?: ReadonlyMap<string, number>
  /** Read-only rendering (e.g. sub-agent view) keeps copy actions while hiding mutations. */
  readOnly?: boolean
  /** Render the user turn prompt as a compact collapsible disclosure. */
  compactTaskPrompt?: boolean
}>(), { phase: '', imageSources: () => ({}), query: '', expanded: undefined, readOnly: false, compactTaskPrompt: false })

const emit = defineEmits<{
  openDiffPreview: [preview: ToolDiffPreview, trigger: HTMLButtonElement]
  openDiff: [filePath: string, diff: string]
  branch: [message: ChatMessage]
  retry: [message: ChatMessage]
  edit: [message: ChatMessage]
  openSubAgent: [activity: SubAgentActivity]
  loadSubAgent: [activity: SubAgentActivity]
  setSubAgentDisclosure: [id: string, expanded: boolean]
  openBrowserResult: [tool: ToolActivity]
  'update:expanded': [expanded: boolean]
  setActivityDisclosure: [id: string, expanded: boolean]
}>()

const uncontrolledExpanded = ref(false)
const localActivityDisclosures = ref(new Set<string>())
const activityDisclosures = computed(() => props.activityDisclosures ?? localActivityDisclosures.value)
function setActivityDisclosure(id: string, expanded: boolean): void {
  if (props.activityDisclosures === undefined) {
    if (expanded) localActivityDisclosures.value.add(id)
    else localActivityDisclosures.value.delete(id)
  }
  emit('setActivityDisclosure', id, expanded)
}
const isExpanded = computed(() => Boolean(props.query.trim()) || (props.expanded ?? uncontrolledExpanded.value))
const turnMessages = computed(() => [...props.turn.process, ...(props.turn.response ? [props.turn.response] : [])]
  .map(item => item.message))
const batches = computed(() => groupSubAgentRuns(turnMessages.value))
const allEvents = computed(() => turnMessages.value.flatMap(message => message.subAgentEvents ?? []))

function visibleNonSubAgentTools(message: ChatMessage) {
  return (message.tools ?? []).filter(tool => !isDelegation(tool) && !isSubAgentPoll(tool))
}

const turnDiffTools = computed(() => props.turn.running ? [] : turnMessages.value.flatMap(message => message.tools ?? [])
  .filter(tool => tool.state !== 'running' && (tool.diff || tool.historyDiff)))
const turnDiff = computed(() => collectTurnDiff(turnDiffTools.value))

const responseTools = computed(() => props.turn.response ? visibleNonSubAgentTools(props.turn.response.message) : [])
const hasProcessError = computed(() => props.turn.process.some(({ message }) =>
  Boolean(message.errorMessage?.trim())
))
const processTitle = computed(() => props.turn.missingFinalReply ? '工作记录' : '已完成工作')

type ActivityStep = {
  kind: 'activity'; id: string; tools: DisplayToolActivity[]; reasoning: string[]; explorationGrouped?: boolean
}
type MessageStep = { kind: 'message'; id: string; item: ConversationProcessItem }
type BatchStep = { kind: 'batch'; id: string; batch: SubAgentExecutionBatch }
type ProcessStep = ActivityStep | MessageStep | BatchStep
  | { kind: 'context-compaction'; id: string; pending?: boolean }

const processSteps = computed(() => {
  const steps: ProcessStep[] = []
  let activity: ActivityStep | undefined
  let lastActivity: ActivityStep | undefined
  let anchor = props.turn.id
  let pendingReasoning: string[] = []
  let seenBatch = false

  function startSegmentAfter(id: string): void {
    anchor = id
    activity = undefined
  }

  function addReasoning(message: ChatMessage): void {
    const reasoning = message.thinking?.trim()
    if (reasoning && (!isStreaming(message) || message.thinkingActive === false)) {
      (activity?.reasoning ?? pendingReasoning).push(reasoning)
    }
  }

  function ensureActivity(): ActivityStep {
    if (!activity) {
      // Use the section boundary as the key. Updates to a call's result and
      // additional calls in this section keep the same disclosure state.
      activity = { kind: 'activity', id: `activity:${anchor}`, tools: [], reasoning: pendingReasoning }
      pendingReasoning = []
      lastActivity = activity
      steps.push(activity)
    }
    return activity
  }

  function flushPostBatchReasoning(): void {
    if (seenBatch && pendingReasoning.length) ensureActivity()
  }

  function addTool(tool: ToolActivity): void {
    const activity = ensureActivity()
    if (!props.turn.running && tool.state === 'running') {
      // A stopped turn can end without a corresponding tool_done event.
      activity.tools.push({ ...tool, state: 'interrupted' })
    } else {
      activity.tools.push(tool)
    }
  }

  function addBatch(batch: SubAgentExecutionBatch): void {
    flushPostBatchReasoning()
    const id = `subagent-batch:${batch.id}`
    steps.push({ kind: 'batch', id, batch })
    seenBatch = true
    startSegmentAfter(id)
  }

  function addMessageActivities(message: ChatMessage, tools: ToolActivity[]): void {
    addReasoning(message)
    const atMessage = batches.value.filter(batch => batch.messageId === message.id)
    if (!atMessage.length) {
      for (const tool of tools) addTool(tool)
      return
    }
    const visibleTools = new Set(tools)
    const placed = new Set<string>()
    for (const batch of atMessage) {
      if (!batch.beforeTools) continue
      addBatch(batch)
      placed.add(batch.id)
    }
    for (const tool of message.tools ?? []) {
      if (visibleTools.has(tool)) addTool(tool)
      for (const batch of atMessage) {
        if (placed.has(batch.id) || batch.toolId !== tool.id) continue
        addBatch(batch)
        placed.add(batch.id)
      }
    }
    for (const batch of atMessage) if (!placed.has(batch.id)) addBatch(batch)
  }

  function addCompactionNotice(message: ChatMessage): void {
    if (message.contextCompacted) {
      const id = `context-compacted:${message.id}`
      steps.push({ kind: 'context-compaction', id })
      startSegmentAfter(id)
    }
  }

  for (const item of props.turn.process) {
    if (hasVisibleProcessMessage(item) || item.message.contextCompacted) flushPostBatchReasoning()
    addCompactionNotice(item.message)
    if (hasVisibleProcessMessage(item)) {
      const id = `message:${item.message.id}`
      steps.push({ kind: 'message', id, item })
      startSegmentAfter(id)
    }
    addMessageActivities(item.message, visibleNonSubAgentTools(item.message))
  }

  if (props.turn.response) {
    const message = props.turn.response.message
    addCompactionNotice(message)
    // Older sessions can persist a final answer in a message that also has tools.
    addMessageActivities(message, responseTools.value)
  }

  flushPostBatchReasoning()
  if (!props.turn.running && lastActivity && pendingReasoning.length) lastActivity.reasoning.push(...pendingReasoning)
  if (props.turn.running && props.contextCompaction === 'running') {
    const id = `context-compacted:${props.assistantId ?? props.turn.id}`
    steps.push({ kind: 'context-compaction', id, pending: true })
  }
  if (props.readOnly) return steps
  const workspace = props.executionWorkspace || props.workspace
  const fileEdits = groupCompletedFileEdits(steps.flatMap(step => step.kind === 'activity' ? step.tools : []), workspace)
  if (!fileEdits.size) return steps

  return steps.filter(step => {
    if (step.kind !== 'activity' || !step.tools.some(tool => fileEdits.has(tool.id))) return true
    // Keep the original edit boundaries for exploration, even when a repeat edit disappears.
    step.tools = groupExplorationTools(step.tools, workspace).flatMap(tool => {
      const replacement = fileEdits.get(tool.id)
      return replacement === null ? [] : [replacement ?? tool]
    })
    step.explorationGrouped = true
    return step.tools.length > 0 || step.reasoning.length > 0
  })
})
function awaitsApproval(tool: ToolActivity): boolean {
  return props.approvalCallIds?.has(tool.callId ?? tool.id) === true
}

function setSingleToolDisclosure(step: ActivityStep, tool: ToolActivity, expanded: boolean): void {
  // Opening a standalone tool also opens its group if another tool joins.
  setActivityDisclosure(step.id, expanded)
  setActivityDisclosure(`tool:${tool.id}`, expanded)
}

const hasHistory = computed(() => processSteps.value.length > 0)
const completedAt = ref<number | null>(null)
function formatTurnDuration(ms: number): string {
  if (!Number.isFinite(ms) || ms < 500) return ''
  const totalSeconds = Math.max(1, Math.round(ms / 1000))
  const hours = Math.floor(totalSeconds / 3600)
  const minutes = Math.floor((totalSeconds % 3600) / 60)
  const seconds = totalSeconds % 60
  if (hours > 0) return `用时 ${hours}h ${minutes}m ${seconds}s`
  if (minutes > 0) return `用时 ${minutes}m ${seconds}s`
  return `用时 ${seconds}s`
}
const turnDurationLabel = computed(() => {
  if (props.turn.running) return ''
  const timestamps: number[] = []
  const pushTs = (value?: number | null) => {
    if (typeof value === 'number' && Number.isFinite(value) && value > 0) timestamps.push(value)
  }
  pushTs(props.turn.user?.message.createdAt)
  for (const item of props.turn.process) pushTs(item.message.createdAt)
  pushTs(props.turn.response?.message.createdAt)
  for (const ev of allEvents.value) pushTs(ev.createdAt)
  if (completedAt.value && timestamps.length > 0) pushTs(completedAt.value)
  if (timestamps.length < 2) return ''
  return formatTurnDuration(Math.max(...timestamps) - Math.min(...timestamps))
})
const liveStatus = computed(() => {
  if (!props.turn.running || props.awaitingUser || props.contextCompaction) return null
  const tail = props.turn.response ?? props.turn.process.at(-1)
  const currentItem = tail?.message.id === props.assistantId ? tail
    : props.turn.process.findLast(({ message }) => message.id === props.assistantId) ?? tail
  const current = currentItem?.message
  const hasImageAttachment = Boolean(props.turn.user?.message.images?.length)
  if (current?.errorMessage?.trim()) return null
  // Active operations already have dedicated rows.
  if (processSteps.value.some((step) => step.kind === 'activity'
    && step.tools.some((tool) => tool.state === 'running'))) return null
  const p = phaseStatusText(props.phase)
  if (p) return { label: p, shimmer: false }
  if (current?.preparingTool) return { label: preparingToolLabel(current.preparingTool), shimmer: false }
  if (current?.state === 'thinking' && (current.thinkingActive ?? true)
    && (!hasImageAttachment || current.thinking?.trim())) {
    const heading = extractThinkingHeading(current.thinking)
    return { label: heading && !/^(思考|thinking)$/i.test(heading) ? heading : '正在思考', shimmer: true }
  }
  if (batches.value.some(batch => batch.agents.some(agent => agent.live && agent.status === 'running'))) return null
  if (hasImageAttachment) {
    const hasOutput = currentItem && (hasVisibleProcessMessage(currentItem) || currentItem.message.thinking?.trim()
      || currentItem.message.tools?.length || batches.value.some(batch => batch.messageId === currentItem.message.id))
    return hasOutput ? null : { label: '等待模型响应…', shimmer: true }
  }
  if (props.turn.response && current?.id === props.turn.response.message.id && current.content.trim()) return null
  return { label: '正在思考', shimmer: true }
})

const liveProcessRef = ref<HTMLElement | null>(null)
const wipeHostRef = ref<HTMLElement | null>(null)
const detailsEntering = ref(false)
let activeWipe: ReverseCollapseController | null = null
let enteringTimer: ReturnType<typeof setTimeout> | undefined
let mounted = false

interface TurnVisualSignature {
  hasDetails: boolean
  isRunning: boolean
  isExpanded: boolean
}

function currentVisualSignature(): TurnVisualSignature {
  return {
    hasDetails: hasHistory.value,
    isRunning: props.turn.running,
    isExpanded: isExpanded.value
  }
}

let lastSignature: TurnVisualSignature | null = null

function cancelActiveWipe(): void {
  activeWipe?.cancel()
  activeWipe = null
}

onMounted(() => {
  mounted = true
  lastSignature = currentVisualSignature()
})

onBeforeUnmount(() => {
  mounted = false
  cancelActiveWipe()
  if (enteringTimer) clearTimeout(enteringTimer)
})

watch(() => props.turn.running, (running, prevRunning) => {
  if (running) {
    completedAt.value = null
  } else if (prevRunning) {
    completedAt.value = Date.now()
  }
}, { flush: 'sync' })

watch(currentVisualSignature, (nextSig) => {
  const prevSig = lastSignature
  lastSignature = nextSig
  if (!mounted || !prevSig) return

  if (nextSig.isExpanded || nextSig.isRunning) {
    cancelActiveWipe()
    return
  }

  if (prevSig.isRunning && !nextSig.isRunning && nextSig.hasDetails) {
    const snapshot: CollapseSnapshot | null = captureCollapseSnapshot(liveProcessRef.value)
    if (!snapshot) return

    detailsEntering.value = true
    if (enteringTimer) clearTimeout(enteringTimer)
    enteringTimer = setTimeout(() => {
      detailsEntering.value = false
    }, 260)

    void nextTick(() => {
      if (!mounted || isExpanded.value || props.turn.running) return
      cancelActiveWipe()
      activeWipe = animateReverseLineCollapse(wipeHostRef.value, snapshot, 500)
    })
  }
}, { flush: 'pre' })

function isDimmed(message: ChatMessage): boolean {
  return Boolean(props.query.trim()) && !messageMatches(message, props.query)
}
function showsFooter(item: ConversationProcessItem): boolean {
  return item.showFooter && item.message.id !== props.hiddenFooterMessageId
}
function isStreaming(message: ChatMessage): boolean {
  return props.turn.running && message.id === props.assistantId
}
function onToggle(event: Event): void {
  if (props.turn.running || event.target !== event.currentTarget) return
  const details = event.currentTarget as HTMLDetailsElement
  // Search reveals history temporarily without overwriting the user's preference.
  if (props.query.trim()) {
    if (!details.open) details.open = true
    return
  }
  if (details.open === (props.expanded ?? uncontrolledExpanded.value)) return
  uncontrolledExpanded.value = details.open
  emit('update:expanded', details.open)
}
</script>

<template>
  <div class="conversation-turn" :data-turn-id="turn.id">
    <ConversationMessage v-if="turn.user" :message="turn.user.message"
      :data-search-current-hit="searchHitId === turn.user.message.id ? '' : undefined"
      :tabindex="searchHitId === turn.user.message.id ? -1 : undefined"
      :image-sources="imageSources"
      :widgets="turn.user.widgets" :session-id="sessionId" :workspace="workspace"
      :show-footer="turn.user.showFooter" :is-intermediate="turn.user.isIntermediate"
      :read-only="readOnly" :compact-task-prompt="compactTaskPrompt" :dimmed="isDimmed(turn.user.message)"
      @open-diff="(path, diff) => emit('openDiff', path, diff)" @branch="emit('branch', $event)" @edit="emit('edit', $event)" />

    <details v-if="hasHistory" :open="turn.running || isExpanded"
      :class="turn.running ? 'process-live-timeline' : ['conversation-process', { 'is-entering': detailsEntering }]"
      @toggle="onToggle">
      <summary v-show="!turn.running" :title="turn.running ? undefined : turnDurationLabel || processTitle">
        <template v-if="!turn.running">
          <CircleAlert v-if="hasProcessError" :size="14" class="process-state is-error" aria-label="工作过程包含异常" />
          <Check v-else-if="!turn.missingFinalReply" :size="14" class="process-state" aria-hidden="true" />
          <span class="process-title">{{ processTitle }}</span>
          <span v-if="turnDurationLabel" class="process-description">{{ turnDurationLabel }}</span>
          <ChevronRight :size="14" class="process-chevron" aria-hidden="true" />
        </template>
      </summary>
      <div v-if="turn.running || isExpanded" ref="liveProcessRef" class="process-timeline"
        :class="{ 'process-history': !turn.running }">
        <div v-for="step in processSteps" :key="step.id" class="process-step">
          <template v-if="step.kind === 'activity'">
            <ToolCallRow v-if="turn.running && step.tools.length === 1" :tool="step.tools[0]!"
              :awaiting-approval="awaitsApproval(step.tools[0]!)"
              :expanded="activityDisclosures.has(`tool:${step.tools[0]!.id}`)"
              @update:expanded="setSingleToolDisclosure(step, step.tools[0]!, $event)"
              @open-diff="(path, diff) => emit('openDiff', path, diff)" @open-browser-result="emit('openBrowserResult', $event)"
              @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)"
              @open-sub-agent="emit('openSubAgent', $event)" />
            <ProcessActivityGroup v-else :tools="step.tools" :workspace="executionWorkspace || workspace"
              :exploration-grouped="step.explorationGrouped" :reasoning="turn.running && step.tools.length ? undefined : step.reasoning"
              :expanded="activityDisclosures.has(step.id)" :activity-disclosures="activityDisclosures"
              :approval-call-ids="turn.running ? approvalCallIds : undefined" :active-approval-call-id="activeApprovalCallId"
              @update:expanded="setActivityDisclosure(step.id, $event)" @set-activity-disclosure="setActivityDisclosure"
              @open-diff="(path, diff) => emit('openDiff', path, diff)" @open-browser-result="emit('openBrowserResult', $event)"
              @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)"
              @open-sub-agent="emit('openSubAgent', $event)" />
          </template>
          <ConversationCompactionNotice v-else-if="step.kind === 'context-compaction'"
            :message="step.pending ? (phase === '正在压缩并重试' ? phase : '正在压缩上下文') : '上下文已自动压缩'"
            :pending="step.pending" />
          <SubAgentExecutionGroup v-else-if="step.kind === 'batch'" :group="step.batch" :disclosures="subAgentDisclosures" :emblem-indices="emblemIndices"
            @set-disclosure="(id, open) => emit('setSubAgentDisclosure', id, open)"
            @load-sub-agent="emit('loadSubAgent', $event)" @open-sub-agent="emit('openSubAgent', $event)"
            @open-diff="(path, diff) => emit('openDiff', path, diff)"
            @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)" />
          <ConversationMessage v-else :message="step.item.message"
            :data-search-current-hit="searchHitId === step.item.message.id ? '' : undefined"
            :tabindex="searchHitId === step.item.message.id ? -1 : undefined"
            :image-sources="imageSources" :widgets="step.item.widgets"
            :session-id="sessionId" :workspace="workspace" :streaming="isStreaming(step.item.message)"
            :smooth-output="!query.trim()" :show-footer="showsFooter(step.item)" :is-intermediate="step.item.isIntermediate"
            progress hide-tools hide-sub-agents :read-only="readOnly"
            :dimmed="isDimmed(step.item.message)" @open-diff="(path, diff) => emit('openDiff', path, diff)"
            @branch="emit('branch', $event)" @retry="emit('retry', $event)" @edit="emit('edit', $event)"
            @open-sub-agent="emit('openSubAgent', $event)" />
        </div>
      </div>
    </details>

    <div ref="wipeHostRef" class="collapse-wipe-host" aria-hidden="true" />

    <p v-if="turn.missingFinalReply" class="turn-response-note" role="status">本轮未记录最终回复</p>
    <div v-if="turn.response" class="turn-response-host">
      <ConversationMessage :message="turn.response.message"
        :data-search-current-hit="searchHitId === turn.response.message.id ? '' : undefined"
        :tabindex="searchHitId === turn.response.message.id ? -1 : undefined"
        :image-sources="imageSources"
        :widgets="turn.resultWidgets" :turn-diff="turnDiff" :turn-diff-tools="turnDiffTools" :session-id="sessionId" :workspace="workspace"
        :streaming="isStreaming(turn.response.message)" :show-footer="showsFooter(turn.response)"
        :smooth-output="!query.trim()" :read-only="readOnly"
        hide-tools
        :is-intermediate="turn.response.isIntermediate" :hide-sub-agents="true" :dimmed="isDimmed(turn.response.message)"
        @open-diff="(path, diff) => emit('openDiff', path, diff)" @branch="emit('branch', $event)" @retry="emit('retry', $event)" @edit="emit('edit', $event)"
        @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)"
        @open-sub-agent="emit('openSubAgent', $event)" />
    </div>
    <ConversationWidgets v-else-if="turn.resultWidgets.length || turnDiffTools.length"
      :widgets="turn.resultWidgets" :diff="turnDiff" :diff-tools="turnDiffTools" :session-id="sessionId" :workspace="workspace"
      @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)" />
    <div v-if="liveStatus" class="process-tail-status" :class="{ 'process-thinking-row': liveStatus.shimmer }"
      role="status" aria-live="polite">
      <span v-if="liveStatus.shimmer" class="thinking-dots" aria-hidden="true"><i></i><i></i><i></i></span>
      <span :class="{ 'thinking-shimmer': liveStatus.shimmer }">{{ liveStatus.label }}</span>
    </div>
  </div>
</template>

<style scoped>
.conversation-turn { display: flow-root; min-width: 0; }
.process-live-timeline { min-width: 0; margin: 0 0 10px; }
.process-timeline { display: grid; grid-template-columns: minmax(0, 1fr); gap: 3px; min-width: 0; }
.conversation-process { min-width: 0; margin: 0 0 12px; color: var(--text-muted); interpolate-size: allow-keywords; }
.conversation-process:has(+ .collapse-wipe-host:not(:empty)) { margin-bottom: 4px; }
.conversation-process.is-entering { animation: process-header-enter 220ms cubic-bezier(0.22, 1, 0.36, 1) both; }
@keyframes process-header-enter { from { opacity: 0; transform: translateY(3px); } to { opacity: 1; transform: translateY(0); } }
.conversation-process > summary { display: flex; align-items: center; gap: 6px; min-height: 28px; width: fit-content; max-width: 100%; padding: 3px 6px; margin-inline-start: -6px; border-radius: 7px; cursor: pointer; list-style: none; font-size: 13px; line-height: 1.45; }
.conversation-process > summary::-webkit-details-marker { display: none; }
.conversation-process > summary:hover { background: var(--chat-control-hover); }
.conversation-process > summary:hover, .conversation-process[open] > summary { color: var(--text); }
.conversation-process > summary:focus-visible { outline: 2px solid var(--accent); outline-offset: 3px; }
.process-chevron, .process-state { flex-shrink: 0; }
.process-chevron { opacity: 0.7; transition: transform 120ms ease; }
.conversation-process[open] > summary .process-chevron { transform: rotate(90deg); }
.process-title { flex-shrink: 0; color: var(--text-secondary); font-weight: 500; }
.process-state.is-error { color: var(--danger); }
.process-description { min-width: 0; overflow: hidden; color: var(--text-muted); text-overflow: ellipsis; white-space: nowrap; font-size: 12.5px; }
.process-history { gap: 1px; margin: 4px 0 9px 6px; padding: 2px 0 2px 12px; border-inline-start: 1px solid var(--border); overflow: clip; block-size: auto; opacity: 1; transition: block-size 220ms cubic-bezier(0.22, 1, 0.36, 1), opacity 180ms ease; }
@starting-style { .conversation-process[open] > .process-history { block-size: 0; opacity: 0; } }
.process-step { display: flow-root; min-width: 0; }
.turn-response-note { margin: 4px 0 12px; color: var(--text-secondary); font-size: 14px; line-height: 1.5; }
.process-tail-status { display: flex; align-items: center; min-height: 27px; padding: 1px 0; margin: 4px 0; color: var(--text-muted); font-size: 14px; line-height: 1.5; }
.process-thinking-row > span:not(.thinking-dots) { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.thinking-dots { display: inline-flex; align-items: center; flex: none; gap: 3px; margin-right: 7px; }
.thinking-dots i {
  width: 4px;
  height: 4px;
  border-radius: 50%;
  background: currentColor;
  opacity: 0.3;
  animation: thinking-dot 1.7s cubic-bezier(0.45, 0, 0.25, 1) infinite;
}
.thinking-dots i:nth-child(2) { animation-delay: 180ms; }
.thinking-dots i:nth-child(3) { animation-delay: 360ms; }
@keyframes thinking-dot {
  0%, 62%, 100% { opacity: 0.28; transform: translateY(0) scale(0.86); }
  28% { opacity: 0.95; transform: translateY(-2px) scale(1); }
}
@media (prefers-reduced-motion: reduce) { .thinking-dots { display: none; } }
.turn-response-host { display: flow-root; min-width: 0; }
.collapse-wipe-host { display: flow-root; min-width: 0; }
.collapse-wipe-host :deep(.collapse-wipe-shell) { overflow: hidden; margin-bottom: 8px; pointer-events: none; will-change: height, opacity; }
.collapse-wipe-host :deep(.collapse-wipe-body) { display: flow-root; width: 100%; }
@media (prefers-reduced-motion: reduce) {
  .process-chevron, .process-history { transition: none; }
  .conversation-process.is-entering { animation: none; }
}
</style>
