<script setup lang="ts">
import { ArrowUpRight, ChevronRight } from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { formatModelName, phaseLabel } from '../app-helpers'
import type { ToolDiffPreview } from '../conversation-diffs'
import { subAgentName, subAgentStatusLabel } from '../subagent-activity'
import { collectSubAgentEmblemIndices, subAgentEmblem } from '../subagent-emblems'
import type { SubAgentActivity } from '../types'
import ToolCallRow from './ToolCallRow.vue'
import { groupCompletedFileEdits, toolLabel, toolTarget } from './tool-presentation'

const props = defineProps<{
  group: { id: string; agents: SubAgentActivity[] }
  disclosures?: ReadonlyMap<string, boolean>
  emblemIndices?: ReadonlyMap<string, number>
}>()

const emit = defineEmits<{
  setDisclosure: [id: string, value: boolean]
  loadSubAgent: [agent: SubAgentActivity]
  openSubAgent: [agent: SubAgentActivity]
  openDiff: [path: string, diff: string]
  openDiffPreview: [preview: ToolDiffPreview, trigger: HTMLButtonElement]
}>()

const localDisclosures = reactive(new Map<string, boolean>())
const now = ref(Date.now())
const mounted = ref(false)

function isActive(agent: SubAgentActivity): boolean {
  return (agent.status === 'running' && agent.live === true)
    || (agent.status === 'starting' && agent.live !== false)
}

function isSettled(agent: SubAgentActivity): boolean {
  return ['completed', 'failed', 'cancelled', 'interrupted'].includes(agent.status)
}

function isExpanded(id: string): boolean {
  return props.disclosures?.get(id) ?? localDisclosures.get(id) ?? false
}

function setDisclosure(id: string, value: boolean): void {
  if (!props.disclosures) localDisclosures.set(id, value)
  emit('setDisclosure', id, value)
}

function agentDisclosureId(agent: SubAgentActivity): string {
  return `${props.group.id}:agent:${agent.id}${agent.runId ? `:${agent.runId}` : ''}`
}

const activeAgents = computed(() => props.group.agents.filter(isActive))

watch(() => new Map(props.group.agents.map(agent => [agentDisclosureId(agent), isSettled(agent)])),
  (settled, previous) => {
    for (const [id, terminal] of settled) {
      if (terminal && previous.get(id) === false && isExpanded(id)) setDisclosure(id, false)
    }
  }, { flush: 'sync' })

const groupExpanded = computed(() => isExpanded(props.group.id))
const needsClock = computed(() => groupExpanded.value && props.group.agents.some(agent =>
  isActive(agent) && agent.startedAt !== undefined && Number.isFinite(agent.startedAt)
))

onMounted(() => { mounted.value = true })
onBeforeUnmount(() => { mounted.value = false })
watch(() => mounted.value && needsClock.value, (ticking, _, onCleanup) => {
  if (!ticking) return
  now.value = Date.now()
  const timer = setInterval(() => { now.value = Date.now() }, 1000)
  onCleanup(() => clearInterval(timer))
})

function statusWithElapsed(entry: { status: string; agent: SubAgentActivity }): string {
  const duration = elapsed(entry.agent)
  return duration ? `${entry.status} · ${duration}` : entry.status
}

function elapsed(agent: SubAgentActivity): string {
  const ms = isActive(agent) && agent.startedAt !== undefined && Number.isFinite(agent.startedAt)
    ? Math.max(0, now.value - agent.startedAt) : agent.elapsedMs
  if (ms === undefined || !Number.isFinite(ms) || ms < 0) return ''
  const seconds = Math.floor(ms / 1000)
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.floor(seconds / 60) % 60
  return [hours ? `${hours}h` : '', hours || minutes ? `${minutes}m` : '', `${seconds % 60}s`].filter(Boolean).join(' ')
}

function normalized(text: string): string {
  return text.trim().replace(/\s+/g, ' ').toLowerCase()
}

function currentProgress(agent: SubAgentActivity): string {
  const progress = agent.progress?.trim()
  if (!isActive(agent) || !progress) return ''
  const label = phaseLabel(progress)
  if (/^(思考中|思考|准备工具调用|responding|working|running|starting|正在工作|运行中|正在启动)[\s.…。!]*$/i.test(label)) return ''
  const tool = /^(Using|Used)\s+([^\s]+)$/i.exec(progress)
  if (tool) {
    const represented = agent.steps?.some(step => step.name.toLowerCase() === tool[2]?.toLowerCase()
      && (step.state === 'running') === (tool[1]?.toLowerCase() === 'using'))
    return represented ? '' : `${tool[1]?.toLowerCase() === 'using' ? '正在使用' : '已使用'} ${tool[2]}`
  }
  if (agent.steps?.some(step => {
    const target = toolTarget(step)
    const stepLabel = toolLabel(step)
    return [stepLabel, target, `${stepLabel} ${target}`].some(text => normalized(text) === normalized(label))
  })) return ''
  return label
}

function agentTitle(agent: SubAgentActivity): string {
  return agent.name?.trim() || agent.task?.trim() || subAgentName(agent)
}

function joinNames(names: readonly string[]): string {
  return names.length <= 1 ? names.join('') : `${names.slice(0, -1).join('、')} 和 ${names.at(-1)}`
}

// Approximate one CJK glyph as two Latin characters to keep the label compact before CSS ellipsis.
function nameWidth(character: string): number {
  return /^[\x00-\x7F]$/.test(character) ? 1 : 2
}

const nameLimit = 16
function compactName(name: string): string {
  let result = ''
  let width = 0
  for (const character of name) {
    width += nameWidth(character)
    if (width > nameLimit) return `${result}…`
    result += character
  }
  return result
}

const allNames = computed(() => joinNames(props.group.agents.map(agentTitle)))
const activeLabel = computed(() => {
  const names = activeAgents.value.map(agentTitle)
  const exceedsBudget = names.length >= 2 && names.length <= 3
    && [...joinNames(names)].reduce((width, char) => width + nameWidth(char), 0) > 40
  if (names.length >= 4 || exceedsBudget) {
    return { names: names.slice(0, 2).map(compactName).join('、'), count: ` 等 ${names.length} 个智能体` }
  }
  return { names: joinNames(names.map(compactName)), count: '' }
})

const summary = computed(() => {
  const total = props.group.agents.length
  const settled = props.group.agents.filter(isSettled).length
  if (activeAgents.value.length) {
    return `正在工作${settled ? `（已完成 ${settled}/${total}）` : ''}`
  }

  const counts = new Map<string, number>()
  for (const agent of props.group.agents) {
    const status = agent.status === 'running' || agent.status === 'starting' ? 'started' : agent.status
    counts.set(status, (counts.get(status) ?? 0) + 1)
  }
  const subject = `${total} 个智能体`
  const terminalLabels = [['failed', '失败'], ['cancelled', '取消'], ['interrupted', '中断']] as const
  const countLabels = (labels: readonly (readonly [string, string])[]) => labels.flatMap(([status, label]) => {
    const count = counts.get(status)
    return count ? [`${count} 个${label}`] : []
  })
  const exceptions = countLabels(terminalLabels)
  if (settled === total) {
    return `${subject} 已完成${exceptions.length ? `（${exceptions.join('，')}）` : ''}`
  }

  const parts = countLabels([
    ['completed', '已完成'], ...terminalLabels, ['started', '已启动'], ['unknown', '状态未知']
  ])
  return [subject, ...parts].join(' · ')
})

const agents = computed(() => {
  const indices = collectSubAgentEmblemIndices(props.group.agents)
  return props.group.agents.map(agent => {
    const id = agentDisclosureId(agent)
    const active = isActive(agent)
    const expanded = isExpanded(id)
    const steps = expanded ? (agent.steps ?? []).map(step =>
      !active && step.state === 'running' ? { ...step, state: 'interrupted' as const } : step
    ) : []
    const edits = active ? undefined : groupCompletedFileEdits(steps)
    return {
      agent,
      id,
      active,
      expanded,
      title: agentTitle(agent),
      model: agent.model?.trim() ? formatModelName(agent.model) : '',
      status: active && agent.status === 'running' ? '运行中' : subAgentStatusLabel(agent),
      emblem: subAgentEmblem(agent.id, props.emblemIndices?.has(agent.id) ? props.emblemIndices : indices),
      canOpen: !agent.id.startsWith('tool:'),
      progress: expanded ? currentProgress(agent) : '',
      output: expanded && isSettled(agent) ? agent.output?.trim() : '',
      steps: steps.flatMap(step => {
        const replacement = edits?.get(step.id)
        return replacement === null ? [] : [replacement ?? step]
      })
    }
  })
})

function toggleAgent(entry: (typeof agents.value)[number]): void {
  const expanded = !entry.expanded
  setDisclosure(entry.id, expanded)
  if (expanded && !entry.active && entry.agent.steps === undefined && entry.canOpen) {
    emit('loadSubAgent', entry.agent)
  }
}
</script>

<template>
  <div v-if="agents.length" class="subagent-execution-group">
    <button type="button" class="execution-toggle execution-group-header" :aria-expanded="groupExpanded" :title="allNames"
      @click="setDisclosure(group.id, !groupExpanded)">
      <span class="execution-emblems" aria-hidden="true">
        <svg v-for="entry in agents" :key="entry.id" viewBox="0 0 16 16" width="16" height="16"
          class="execution-emblem" :class="{ 'is-active': entry.active }">
          <path :d="entry.emblem.path" :fill="entry.emblem.color" fill-rule="evenodd" />
        </svg>
      </span>
      <span class="execution-group-text">
        <span v-if="activeLabel.names" class="execution-group-names">{{ activeLabel.names }}</span>
        <span v-if="activeLabel.count" class="execution-group-count">{{ activeLabel.count }}</span>
        <span class="execution-group-summary">{{ summary }}</span>
      </span>
      <ChevronRight :size="14" class="execution-chevron" aria-hidden="true" />
    </button>
    <div v-if="groupExpanded" class="execution-agent-list">
      <div v-for="entry in agents" :key="entry.id" class="execution-agent" :data-agent-id="entry.agent.id">
        <div class="execution-agent-header">
          <button type="button" class="execution-toggle execution-agent-toggle" :aria-expanded="entry.expanded"
            @click="toggleAgent(entry)">
            <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true"
              class="execution-emblem" :class="{ 'is-active': entry.active }">
              <path :d="entry.emblem.path" :fill="entry.emblem.color" fill-rule="evenodd" />
            </svg>
            <span class="execution-agent-title" :title="entry.agent.task?.trim() || entry.title">{{ entry.title }}</span>
            <span v-if="entry.model" class="execution-model" :title="entry.agent.model">{{ entry.model }}</span>
            <span class="execution-status" :class="{ 'is-failed': entry.agent.status === 'failed' }">
              {{ statusWithElapsed(entry) }}
            </span>
            <ChevronRight :size="14" class="execution-chevron" aria-hidden="true" />
          </button>
          <button v-if="entry.canOpen" type="button" class="execution-open-session"
            :aria-label="`打开子智能体会话：${entry.title}`" title="打开子智能体会话"
            @click="emit('openSubAgent', entry.agent)">
            <ArrowUpRight :size="14" aria-hidden="true" />
          </button>
        </div>
        <div v-if="entry.expanded && (entry.steps.length || entry.progress || entry.output)" class="execution-agent-steps">
          <ToolCallRow v-for="step in entry.steps" :key="step.id" :tool="step"
            :expanded="isExpanded(`${entry.id}:tool:${step.id}`)"
            @update:expanded="setDisclosure(`${entry.id}:tool:${step.id}`, $event)"
            @open-sub-agent="emit('openSubAgent', $event)"
            @open-diff="(path, diff) => emit('openDiff', path, diff)"
            @open-diff-preview="(preview, trigger) => emit('openDiffPreview', preview, trigger)" />
          <p v-if="entry.progress" class="execution-progress">{{ entry.progress }}</p>
          <p v-if="entry.output" class="execution-result">结论：{{ entry.output }}</p>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.subagent-execution-group { min-width: 0; color: var(--text-muted); font-size: 13px; line-height: 1.45; }
.execution-toggle, .execution-open-session { display: flex; align-items: center; gap: 6px; min-height: 26px; padding: 3px 5px; border: 0; border-radius: 6px; background: transparent; color: inherit; font: inherit; text-align: start; cursor: pointer; }
.execution-toggle:hover, .execution-open-session:hover { background: var(--chat-control-hover); color: var(--text); }
.execution-toggle:focus-visible, .execution-open-session:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
.execution-group-header { max-width: 100%; margin-inline-start: -5px; }
.execution-group-text { display: flex; align-items: center; min-width: 0; overflow: hidden; }
.execution-group-names, .execution-group-count, .execution-group-summary { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
/* Give the names only the space left after the count and summary. */
.execution-group-names { flex: 1 1 0; }
.execution-group-count { white-space: pre; }
.execution-group-summary:not(:first-child) { margin-inline-start: 6px; }
.execution-emblems { display: inline-flex; align-items: center; gap: 1px; flex: none; }
.execution-emblem, .execution-chevron { flex: none; }
.execution-chevron { opacity: .55; transition: transform 160ms ease, opacity 160ms ease; }
.execution-toggle:hover > .execution-chevron, .execution-toggle:focus-visible > .execution-chevron { opacity: 1; transform: rotate(25deg); }
.execution-toggle[aria-expanded='true'] > .execution-chevron { opacity: 1; transform: rotate(90deg); }
.execution-agent-list, .execution-agent-steps { display: grid; gap: 2px; min-width: 0; margin: 2px 0 2px 7px; padding-inline-start: 12px; border-inline-start: 1px solid var(--border); }
.execution-agent, .execution-agent-toggle { min-width: 0; }
.execution-agent-header { display: flex; align-items: center; gap: 2px; margin-inline-start: -5px; }
.execution-agent-toggle { flex: 0 1 auto; }
.execution-agent-title, .execution-model { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.execution-agent-title { color: var(--text-secondary); }
.execution-model { max-width: 20ch; padding: 0 4px; background: var(--chat-control-hover); border-radius: 4px; font-size: 11px; }
.execution-status { flex: none; white-space: nowrap; font-size: 11px; font-variant-numeric: tabular-nums; }
.execution-status.is-failed { color: var(--danger); }
.execution-open-session { flex: none; }
.execution-progress, .execution-result { margin: 0; padding: 3px 0; overflow-wrap: anywhere; }
.execution-result { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 3; overflow: hidden; color: var(--text-secondary); white-space: pre-wrap; }
.execution-emblem.is-active { animation: subagent-emblem-pulse 2.4s ease-in-out infinite; }
@keyframes subagent-emblem-pulse {
  0%, 100% { opacity: 1; }
  50% { opacity: .55; }
}
@media (prefers-reduced-motion: reduce) {
  .execution-chevron { transition: none; }
  .execution-emblem.is-active { animation: none; }
}
</style>
