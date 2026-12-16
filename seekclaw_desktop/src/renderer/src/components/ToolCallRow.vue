<script setup lang="ts">
import { ArrowUpRight, Camera, Check, ChevronRight, Circle, CircleAlert, CircleDot, FileOutput, FileText, Image, ListChecks, PanelTop, Pencil, Plug, Search, ShieldAlert, SquareTerminal, Wrench } from '@lucide/vue'
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { createToolDiffPreview, type ToolDiffPreview } from '../conversation-diffs'
import { readHistoryTool } from '../history-details'
import { subAgentsFromTool } from '../subagent-activity'
import type { SubAgentActivity, ToolActivity } from '../types'
import McpToolContent from './McpToolContent.vue'
import SubAgentActivityList from './SubAgentActivityList.vue'
import { commandResult, explorationAttemptRange, toolDiffStats, toolDisplayState, toolInput, toolKind, toolLabel, toolPlan, toolTarget, type DisplayToolActivity } from './tool-presentation'

const props = withDefaults(defineProps<{
  tool: DisplayToolActivity
  expanded?: boolean
  awaitingApproval?: boolean
}>(), { expanded: undefined, awaitingApproval: false })
const emit = defineEmits<{
  openDiff: [filePath: string, diff: string]
  openDiffPreview: [preview: ToolDiffPreview, trigger: HTMLButtonElement]
  openBrowserResult: [tool: ToolActivity]
  openSubAgent: [activity: SubAgentActivity]
  'update:expanded': [expanded: boolean]
}>()

const localExpanded = ref(false)
const isExpanded = computed(() => props.expanded ?? localExpanded.value)
const detailedTool = shallowRef<DisplayToolActivity>()
const tool = computed(() => detailedTool.value ?? props.tool)
const loadingDetails = ref(false)
const detailError = ref(false)
let detailRequest = 0
const hasDetails = (activity: ToolActivity) => Boolean(activity.historyInput || activity.historyResult || activity.historyDiff)
const needsDetails = computed(() => (props.tool.fileEdits ?? props.tool.explorationAttempts ?? [props.tool]).some(hasDetails))

async function loadDetails(): Promise<void> {
  if (!isExpanded.value || !needsDetails.value || loadingDetails.value) return
  const request = ++detailRequest
  const source = props.tool
  loadingDetails.value = true
  detailError.value = false
  try {
    const fileEdits = source.fileEdits && await Promise.all(source.fileEdits.map(readHistoryTool))
    const explorationAttempts = source.explorationAttempts && await Promise.all(source.explorationAttempts.map(readHistoryTool))
    const detail = await readHistoryTool(source)
    if (request === detailRequest) detailedTool.value = { ...detail, fileEdits, explorationAttempts }
  } catch {
    if (request === detailRequest) detailError.value = true
  } finally {
    if (request === detailRequest) loadingDetails.value = false
  }
}

watch([isExpanded, () => props.tool], () => {
  detailRequest++
  detailedTool.value = undefined
  loadingDetails.value = false
  detailError.value = false
  void loadDetails()
}, { immediate: true })
onBeforeUnmount(() => { detailRequest++ })

const state = computed(() => toolDisplayState(tool.value))
const kind = computed(() => toolKind(tool.value))
const subAgents = computed(() => subAgentsFromTool(tool.value))
const icons = { shell: SquareTerminal, edit: Pencil, read: FileText, search: Search, image: Image, capture: Camera, browser: PanelTop, plan: ListChecks, mcp: Plug, artifact: FileOutput, other: Wrench }
const isWaiting = computed(() => props.awaitingApproval && state.value === 'running')
const icon = computed(() => {
  if (isWaiting.value) return ShieldAlert
  if (state.value === 'interrupted') return CircleAlert
  return icons[kind.value]
})
const target = computed(() => toolTarget(tool.value) || (kind.value === 'other' ? tool.value.name : ''))
const summaryTarget = computed(() => target.value.replace(/\s+/g, ' '))
const label = computed(() => isWaiting.value ? '等待批准' : toolLabel(tool.value, state.value))
const input = computed(() => toolInput(tool.value))
const explorationDetails = computed(() => (tool.value.explorationAttempts ?? []).map(attempt => ({
  attempt,
  range: explorationAttemptRange(attempt),
  input: toolInput(attempt)
})))
const plan = computed(() => toolPlan(tool.value))
const planStatus = {
  pending: { icon: Circle, label: '待处理' },
  running: { icon: CircleDot, label: '进行中' },
  done: { icon: Check, label: '已完成' }
}
const command = computed(() => commandResult(tool.value))
const terminalOutput = computed(() => command.value?.output ?? tool.value.output)
const highlightRunning = computed(() => kind.value === 'shell' && state.value === 'running' && !isWaiting.value)
const diffStats = computed(() => toolDiffStats(tool.value))
const hasDiffBadge = computed(() => diffStats.value.addedLines > 0 || diffStats.value.removedLines > 0)
const hasBrowserResult = computed(() => kind.value === 'browser' && state.value !== 'running'
  && Boolean(tool.value.output || tool.value.content?.length || tool.value.structuredContent != null))

const MAX_INLINE_DIFF_LINES = 60
const patches = computed(() => (tool.value.fileEdits ?? [tool.value]).flatMap((edit) =>
  edit.diff?.trim() ? [{ path: edit.filePath || target.value || '变更预览', diff: edit.diff }] : []))
const diffPreview = computed(() => isExpanded.value && patches.value.length ? createToolDiffPreview(patches.value) : null)
const inlineDiffPreview = computed(() => {
  let remaining = MAX_INLINE_DIFF_LINES
  let hiddenLines = 0
  const files = (diffPreview.value?.files ?? []).flatMap((file) => file.edits.flatMap((edit, index) => {
    const lines = edit.hunks.flatMap((hunk) => hunk.lines)
    const visible = lines.slice(0, remaining)
    remaining -= visible.length
    hiddenLines += lines.length - visible.length
    const label = file.edits.length > 1 ? `${file.path} · 第 ${index + 1} 次编辑` : file.path
    return visible.length ? [{ label, lines: visible }] : []
  }))
  return { files, hiddenLines }
})

function onToggle(event: Event): void {
  if (event.target !== event.currentTarget) return
  const open = (event.currentTarget as HTMLDetailsElement).open
  if (open === isExpanded.value) return
  localExpanded.value = open
  emit('update:expanded', open)
}

function openFullDiff(event: MouseEvent): void {
  if (tool.value.fileEdits && diffPreview.value && event.currentTarget instanceof HTMLButtonElement) {
    emit('openDiffPreview', diffPreview.value, event.currentTarget)
  } else if (tool.value.diff) {
    emit('openDiff', tool.value.filePath || target.value || '变更预览', tool.value.diff)
  }
}
</script>

<template>
  <SubAgentActivityList v-if="subAgents.length" :agents="subAgents" @open-sub-agent="emit('openSubAgent', $event)" />
  <details v-else class="tool-call" :class="{
    'is-running': state === 'running', 'is-shell': kind === 'shell',
    'is-interrupted': state === 'interrupted', 'is-waiting': isWaiting
  }"
    :open="isExpanded" @toggle="onToggle">
    <summary :title="target || tool.name">
      <component :is="icon" :size="14" class="activity-icon" aria-hidden="true" />
      <span class="activity-label" :class="{ 'thinking-shimmer': highlightRunning }">
        <span>{{ label }}</span>
        <code v-if="summaryTarget && kind === 'shell'" class="activity-command">{{ summaryTarget }}</code>
        <span v-else-if="summaryTarget" class="activity-target">{{ summaryTarget }}</span>
      </span>
      <span v-if="hasDiffBadge" class="tool-diff-stats" :aria-label="`新增 ${diffStats.addedLines} 行，删除 ${diffStats.removedLines} 行`">
        <span class="stat-add">+{{ diffStats.addedLines }}</span>
        <span class="stat-del">-{{ diffStats.removedLines }}</span>
      </span>
      <ChevronRight :size="12" class="activity-chevron" aria-hidden="true" />
    </summary>
    <div v-if="isExpanded && (loadingDetails || detailError)" class="tool-call-body">
      <span v-if="loadingDetails" role="status">正在加载工具详情</span>
      <button v-else type="button" class="tool-action" @click="loadDetails">重试加载工具详情</button>
    </div>
    <div v-else-if="isExpanded && tool.explorationAttempts" class="tool-call-body">
      <section v-for="({ attempt, range, input: attemptInput }, index) in explorationDetails" :key="attempt.id" class="tool-exploration-attempt">
        <div class="tool-call-meta">
          <span>第 {{ index + 1 }} 次 · {{ toolLabel(attempt) }}</span>
          <span v-if="range">{{ range }}</span>
        </div>
        <pre v-if="attemptInput" class="tool-call-code" aria-label="工具参数" tabindex="0">{{ attemptInput }}</pre>
        <McpToolContent v-if="attempt.content?.length || attempt.structuredContent != null" :tool="attempt" embedded />
        <pre v-else-if="attempt.output" class="tool-call-code" aria-label="工具输出" tabindex="0">{{ attempt.output }}</pre>
      </section>
    </div>
    <div v-else-if="isExpanded" class="tool-call-body">
      <section v-if="kind === 'shell'" class="tool-terminal" aria-label="命令详情">
        <header class="tool-terminal-header">
          <span>Shell</span>
          <span v-if="command?.exitCode !== undefined" class="tool-terminal-status">退出码 {{ command.exitCode }}</span>
          <span v-else-if="state === 'running' || command?.status === 'running'">正在运行</span>
          <span v-else-if="state === 'error'">命令执行失败</span>
        </header>
        <div v-if="input || terminalOutput" class="tool-terminal-scroll" tabindex="0" aria-label="命令和输出">
          <pre v-if="input" class="tool-terminal-input" aria-label="命令">{{ input }}</pre>
          <pre v-if="terminalOutput" class="tool-terminal-output" aria-label="工具输出">{{ terminalOutput }}</pre>
        </div>
      </section>
      <div v-else class="tool-call-meta">
        <span>{{ tool.fileEdits ? `${tool.fileEdits.length} 次编辑` : tool.name }}</span>
      </div>
      <template v-if="plan">
        <p v-if="plan.explanation" class="tool-plan-explanation">{{ plan.explanation }}</p>
        <ol class="tool-plan-steps" role="list" aria-label="计划步骤">
          <li v-for="(step, index) in plan.steps" :key="index" class="tool-plan-step" :class="`step-${step.status}`">
            <component :is="planStatus[step.status].icon" :size="13" class="tool-plan-status" aria-hidden="true" />
            <div>
              <span>{{ step.title }}</span>
              <span class="sr-only">，{{ planStatus[step.status].label }}</span>
              <p v-if="step.detail" class="tool-plan-detail">{{ step.detail }}</p>
            </div>
          </li>
        </ol>
      </template>
      <pre v-else-if="input && kind !== 'shell' && !tool.fileEdits" class="tool-call-code" aria-label="工具参数" tabindex="0">{{ input }}</pre>
      <template v-if="diffPreview">
        <section v-for="file in inlineDiffPreview.files" :key="file.label" class="tool-inline-diff" :aria-label="`差异预览 ${file.label}`">
          <div class="tool-diff-path" :title="file.label">{{ file.label }}</div>
          <div v-for="(line, index) in file.lines" :key="index" class="tool-diff-line" :class="`diff-${line.type}`">
            <span class="tool-diff-gutter" aria-hidden="true">{{ line.newLineNumber ?? line.oldLineNumber ?? '' }}</span>
            <span class="tool-diff-text"><span aria-hidden="true">{{ line.type === 'addition' ? '+' : line.type === 'deletion' ? '−' : ' ' }} </span>{{ line.content }}</span>
          </div>
        </section>
        <p v-if="inlineDiffPreview.hiddenLines" class="tool-diff-more">另有 {{ inlineDiffPreview.hiddenLines }} 行未显示</p>
        <pre v-for="(patch, index) in diffPreview.unparsed" :key="index" class="tool-call-code" aria-label="差异预览" tabindex="0">{{ patch.diff }}</pre>
      </template>
      <McpToolContent v-if="kind === 'mcp' || tool.content?.length || tool.structuredContent != null" :tool="tool" embedded />
      <pre v-else-if="tool.output && kind !== 'shell' && !tool.fileEdits" class="tool-call-code" aria-label="工具输出" tabindex="0">{{ tool.output }}</pre>
      <div v-if="patches.length || hasBrowserResult" class="tool-call-actions">
        <button v-if="patches.length" class="tool-action" type="button" @click="openFullDiff">
          在右侧查看差异 <ArrowUpRight :size="12" aria-hidden="true" />
        </button>
        <button v-if="hasBrowserResult" class="tool-action" type="button" @click="emit('openBrowserResult', tool)">
          在右侧查看浏览结果 <ArrowUpRight :size="12" aria-hidden="true" />
        </button>
      </div>
    </div>
  </details>
</template>

<style scoped>
.tool-call { min-width: 0; color: var(--text-muted); font-size: 13px; line-height: 1.45; }
.tool-call > summary {
  display: flex;
  align-items: center;
  gap: 6px;
  width: fit-content;
  min-width: 0;
  max-width: 100%;
  min-height: 26px;
  margin-inline-start: -5px;
  padding: 3px 5px;
  border-radius: 6px;
  cursor: pointer;
  list-style: none;
}
.tool-call > summary::-webkit-details-marker { display: none; }
.tool-call > summary:hover, .tool-call[open] > summary { color: var(--text); }
.tool-call > summary:hover { background: var(--chat-control-hover); }
.tool-call > summary:focus-visible { outline: 2px solid var(--accent); outline-offset: 3px; }
.activity-icon, .activity-chevron { flex: none; }
.activity-label { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.activity-command, .activity-target { margin-left: 5px; color: var(--text-secondary); }
.activity-command { font: inherit; }
.activity-label.thinking-shimmer :is(.activity-command, .activity-target) { color: inherit; }
.activity-chevron { opacity: .62; transition: transform 130ms ease, opacity 130ms ease; }
.tool-call > summary:is(:hover, :focus-visible) .activity-chevron, .tool-call[open] .activity-chevron { opacity: 1; }
.tool-call[open] > summary .activity-chevron { transform: rotate(90deg); }
.tool-diff-stats { display: inline-flex; align-items: center; gap: 5px; flex: none; font: 11px/1.4 var(--font-mono); }
.stat-add { color: var(--success); }
.stat-del { color: var(--danger); }
.is-running > summary { color: var(--text-secondary); }
.is-waiting > summary, .is-interrupted > summary { color: var(--warning); }
.tool-call-body { min-width: 0; margin: 2px 0 3px 7px; padding: 4px 0 7px 13px; border-left: 1px solid var(--border); }
.is-shell .tool-call-body { margin: 3px 0 7px 22px; padding: 0; border: 0; }
.tool-terminal {
  min-width: 0;
  overflow: hidden;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: var(--chat-card-bg);
}
.tool-terminal-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 10px;
  padding: 7px 10px;
  color: var(--text-muted);
  font-size: 11.5px;
}
.tool-terminal-header > :first-child { color: var(--text-secondary); font-weight: 550; }
.tool-terminal-status { font-variant-numeric: tabular-nums; }
.tool-terminal-scroll { max-height: 244px; overflow: auto; padding: 2px 10px 9px; }
.tool-terminal-scroll:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
.tool-terminal-input, .tool-terminal-output {
  min-width: max-content;
  margin: 0;
  color: var(--text-secondary);
  font: 12px/1.6 var(--font-mono);
  white-space: pre;
}
.tool-terminal-input { color: var(--text-muted); }
.tool-terminal-input + .tool-terminal-output { margin-top: 7px; }
.tool-call-meta { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 4px 10px; margin: 0 0 4px; font-size: 11px; overflow-wrap: anywhere; }
.tool-plan-explanation { margin: 0 0 4px; color: var(--text-secondary); overflow-wrap: anywhere; }
.tool-plan-steps { display: grid; gap: 4px; margin: 0 0 7px; padding: 0; list-style: none; }
.tool-plan-step { display: flex; align-items: flex-start; gap: 8px; color: var(--text-secondary); overflow-wrap: anywhere; }
.tool-plan-step.step-pending { color: var(--text-muted); }
.tool-plan-status { flex: none; margin-top: 3px; }
.step-done .tool-plan-status { color: var(--success); }
.step-running .tool-plan-status { color: var(--accent); }
.tool-plan-detail { margin: 0; color: var(--text-muted); font-size: 12px; }
.tool-call-code, .tool-call-body :deep(.mcp-result-body) {
  min-width: 0;
  max-height: 260px;
  overflow: auto;
  margin: 3px 0 6px;
  padding: 9px 10px;
  border-radius: 8px;
  background: var(--surface-subtle);
  color: var(--text-secondary);
  font: 12px/1.62 var(--font-mono);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
.tool-call-body :deep(.mcp-result-body pre) { white-space: pre-wrap; overflow-wrap: anywhere; }
.tool-inline-diff { min-width: 0; max-height: 240px; overflow: auto; margin: 6px 0 10px; border: 1px solid var(--border); border-radius: 8px; font: 12px/1.65 var(--font-mono); }
.tool-diff-path { overflow: hidden; padding: 7px 9px; border-bottom: 1px solid var(--border); background: var(--surface-subtle); color: var(--text-secondary); text-overflow: ellipsis; white-space: nowrap; }
.tool-diff-line { display: grid; grid-template-columns: 34px minmax(0, 1fr); padding: 1px 7px 1px 0; white-space: pre-wrap; overflow-wrap: anywhere; }
.tool-diff-line.diff-addition { background: color-mix(in srgb, var(--success) 12%, transparent); color: var(--success); }
.tool-diff-line.diff-deletion { background: color-mix(in srgb, var(--danger) 12%, transparent); color: var(--danger); }
.tool-diff-gutter { padding: 0 6px; text-align: right; color: var(--text-muted); user-select: none; }
.tool-diff-text { min-width: 0; }
.tool-diff-more { margin: 0 0 4px; font-size: 11px; }
.tool-call-actions { display: flex; flex-wrap: wrap; gap: 4px 8px; }
.tool-action { display: inline-flex; align-items: center; gap: 4px; min-height: 26px; padding: 2px 5px; border: 0; border-radius: 5px; color: var(--text-secondary); background: transparent; font-size: 11.5px; }
.tool-action:hover { background: var(--surface-hover); color: var(--text); }
@media (prefers-reduced-motion: reduce) {
  .activity-chevron { transition: none; }
}
</style>
