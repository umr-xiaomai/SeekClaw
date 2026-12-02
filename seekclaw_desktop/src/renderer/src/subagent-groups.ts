import { isSubAgentTool, subAgentArguments, subAgentsFromTool } from './subagent-activity'
import { collectSubAgentEmblemIndices } from './subagent-emblems'
import type { ChatMessage, SubAgentActivity, ToolActivity } from './types'

export interface SubAgentExecutionBatch {
  id: string
  messageId: string
  toolId?: string
  beforeTools?: boolean
  agents: SubAgentActivity[]
}

export const SUBAGENT_PARALLEL_WINDOW_MS = 1_000
const ultraPrefix = 'internal:ultra:'

export function isDelegation(tool: ToolActivity): boolean {
  return isSubAgentTool(tool) && (tool.name.toLowerCase() === 'invoke_subagent'
    || ['spawn', 'send', 'followup'].includes(String(subAgentArguments(tool)?.action)))
}

export function isSubAgentPoll(tool: ToolActivity): boolean {
  return isSubAgentTool(tool) && ['list', 'status', 'wait'].includes(String(subAgentArguments(tool)?.action))
}

export function hasMainPhase(message: ChatMessage): boolean {
  return Boolean(message.content.trim() || message.thinking?.trim() || message.thinkingActive
    || message.errorMessage?.trim() || message.images?.length || message.files?.length
    || message.contextCompacted)
}

function sourceActivities(messages: readonly ChatMessage[]): Map<string, SubAgentActivity[]> {
  const bySource = new Map<string, SubAgentActivity[]>()
  for (const message of messages) {
    for (const agent of launchActivities(message)) {
      if (!agent.sourceToolId) continue
      const observed = bySource.get(agent.sourceToolId) ?? []
      observed.push(agent)
      bySource.set(agent.sourceToolId, observed)
    }
  }
  return bySource
}

function launchActivities(message: ChatMessage): SubAgentActivity[] {
  const starts = (message.subAgentEvents ?? []).filter(event => event.kind === 'started').map(event => event.agent)
  return [...starts, ...(message.subAgents ?? [])]
}

function callActivities(tool: ToolActivity, activities: SubAgentActivity[], bySource: ReadonlyMap<string, SubAgentActivity[]>): SubAgentActivity[] {
  const observed = [...(bySource.get(tool.id) ?? []), ...(tool.callId && tool.callId !== tool.id ? bySource.get(tool.callId) ?? [] : [])]
  const real = observed.filter(agent => !agent.id.startsWith('tool:'))
  const linked = real.length ? real : observed
  const fallbacks = subAgentsFromTool(tool).filter(agent => agent.sourceToolId === tool.id || agent.sourceToolId === tool.callId)
  const candidates = [...linked, ...fallbacks.filter(agent => !linked.some(item => item.id === agent.id)
    && !(linked.length && agent.id.startsWith('tool:')))]
  // Legacy starts had no source id. Match a placeholder only when the role/name identify it.
  return candidates.map(agent => {
    if (!agent.id.startsWith('tool:') || !agent.name) return agent
    const matches = new Map(activities.filter(item => !item.sourceToolId && item.role === agent.role && item.name === agent.name)
      .map(item => [item.id, item]))
    return matches.size === 1 ? matches.values().next().value! : agent
  })
}

export function conversationSubAgentEmblemIndices(messages: readonly ChatMessage[]): ReadonlyMap<string, number> {
  const bySource = sourceActivities(messages)
  const linked = new Set<SubAgentActivity>()
  const aliases = new Map<string, string>()
  const callAgents = new Map<ToolActivity, SubAgentActivity[]>()
  for (const message of messages) {
    const activities = launchActivities(message)
    for (const tool of (message.tools ?? []).filter(isDelegation)) {
      const agents = callActivities(tool, activities, bySource).filter(agent => !agent.id.startsWith('tool:'))
      for (const agent of agents) linked.add(agent)
      const placeholder = `tool:${tool.id}`
      aliases.set(placeholder, agents[0]?.id ?? placeholder)
      if (!agents.length) agents.push({ id: placeholder, role: 'general', status: 'unknown' })
      callAgents.set(tool, agents)
    }
  }
  const agents = messages.flatMap(message => [
    ...(message.tools ?? []).flatMap(tool => callAgents.get(tool) ?? []),
    ...launchActivities(message).filter(agent => !linked.has(agent))
  ]).filter(agent => aliases.get(agent.id) === undefined || aliases.get(agent.id) === agent.id)
  const indices = collectSubAgentEmblemIndices(agents)
  for (const [placeholder, child] of aliases) {
    const index = indices.get(child)
    if (index !== undefined) indices.set(placeholder, index)
  }
  return indices
}

type Slot = { message: ChatMessage; toolId?: string; beforeTools?: boolean; phase: number; order: number }
type Dispatch = {
  agent: SubAgentActivity
  slot: Slot
  tool?: ToolActivity
  startedAt?: number
  finishedAt?: number
  finishedOrder?: number
}
type Wave = { batch: SubAgentExecutionBatch; dispatches: Dispatch[] }

function time(value: number | undefined): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : undefined
}

function settled(agent: SubAgentActivity): boolean {
  return ['completed', 'failed', 'cancelled', 'interrupted'].includes(agent.status)
}

function pairedUltraBatch(left: Dispatch, right: Dispatch): boolean {
  const a = left.agent.batchId
  const b = right.agent.batchId
  return Boolean(a && b && (a === ultraPrefix + b || b === ultraPrefix + a))
}

function completedBefore(earlier: Dispatch, next: Dispatch, nextStart = next.startedAt): boolean {
  if (earlier.finishedAt !== undefined && nextStart !== undefined && earlier.finishedAt !== nextStart) {
    return earlier.finishedAt < nextStart
  }
  return earlier.finishedOrder !== undefined && earlier.finishedOrder < next.slot.order
}

function observedToolStart({ tool, slot }: Dispatch): number | undefined {
  const start = time(tool?.startedAt)
  // Hydration normally copies the assistant timestamp to every tool in the batch.
  return slot.message.transcriptIndex !== undefined && start === slot.message.createdAt ? undefined : start
}

function overlappingInvokes(earlier: Dispatch, next: Dispatch): boolean {
  // These calls await their child runs. An ordered tool would finish the earlier
  // invocation before the next one could start, even under the same batch ID.
  if (earlier.slot.message !== next.slot.message || earlier.tool?.name.toLowerCase() !== 'invoke_subagent'
    || next.tool?.name.toLowerCase() !== 'invoke_subagent') return false

  const earlierStart = observedToolStart(earlier)
  const nextStart = observedToolStart(next)
  const earlierFinish = time(earlier.tool.finishedAt)
  if (earlierStart !== undefined && nextStart !== undefined) {
    return earlierStart <= nextStart
      && (earlierFinish === undefined ? earlier.tool.state === 'running' : nextStart < earlierFinish)
  }

  // Saved tool results may be written together after execution. Child run
  // timestamps can establish overlap on reload.
  const childStart = time(earlier.agent.startedAt)
  const childFinish = time(earlier.agent.finishedAt)
  const nextChildStart = time(next.agent.startedAt)
  const nextChildFinish = time(next.agent.finishedAt)
  return childStart !== undefined && childFinish !== undefined && nextChildStart !== undefined
    && nextChildStart < childFinish
    && (childStart <= nextChildStart || nextChildFinish !== undefined && childStart < nextChildFinish)
}

function sameWave(previous: Wave, next: Dispatch): boolean {
  const { dispatches } = previous
  const first = dispatches[0]!
  if (dispatches.some(item => item.agent.id === next.agent.id)) return false
  if (dispatches.every(item => completedBefore(item, next))) return false
  if (dispatches.some(item => item.startedAt !== undefined && next.startedAt !== undefined
    && item.startedAt <= next.startedAt && item.finishedAt !== undefined && next.startedAt <= item.finishedAt)) return true
  if (dispatches.some(item => item.agent.live && !settled(item.agent)
    && item.startedAt !== undefined && next.startedAt !== undefined && item.startedAt <= next.startedAt)) return true
  const starts = dispatches.flatMap(item => item.startedAt ?? [])
  if (starts.length && next.startedAt !== undefined) {
    return Math.abs(next.startedAt - Math.min(...starts)) <= SUBAGENT_PARALLEL_WINDOW_MS
  }
  // Old transcripts may have only one assistant timestamp for all calls, or none at all.
  // Adjacent unlabelled dispatches can still share a wave; distinct batches need timing evidence.
  return first.slot.message === next.slot.message || !next.agent.batchId || dispatches.every(item => !item.agent.batchId)
}

/** Project one user turn. Source calls anchor the row even before the first lifecycle event. */
export function groupSubAgentRuns(messages: readonly ChatMessage[]): SubAgentExecutionBatch[] {
  const dispatches: Dispatch[] = []
  const byRun = new Map<string, Dispatch>()
  const byChild = new Map<string, Dispatch>()
  const bySource = new Map<string, Dispatch>()
  const observedBySource = sourceActivities(messages)
  let order = 0
  let phase = 0

  function observe(agent: SubAgentActivity, slot: Slot, evidence: { tool?: ToolActivity; start?: number; finish?: number; terminal?: boolean; poll?: boolean } = {}): void {
    const runKey = agent.runId ? `${agent.id}:${agent.runId}` : undefined
    const source = evidence.tool?.callId ?? evidence.tool?.id ?? agent.sourceToolId
    const sourceKey = source ? `${agent.id}:${source}` : undefined
    const previous = (runKey ? byRun.get(runKey) : undefined) ?? (sourceKey ? bySource.get(sourceKey) : undefined)
      ?? (!runKey && !sourceKey ? byChild.get(agent.id) : undefined)
    if (previous) {
      const old = previous.agent
      if (evidence.poll && (old.live || settled(old) || !settled(agent))) return
      if (!agent.live && !settled(agent) && settled(old)) {
        previous.agent = { ...old, batchId: agent.batchId ?? old.batchId }
      } else {
        previous.agent = evidence.poll
          ? { ...old, status: agent.status, model: agent.model ?? old.model, output: agent.output ?? old.output, elapsedMs: agent.elapsedMs ?? old.elapsedMs }
          : { ...old, ...agent, batchId: agent.batchId ?? old.batchId, steps: agent.steps ?? old.steps }
      }
      previous.startedAt = time(agent.startedAt) ?? evidence.start ?? previous.startedAt
      previous.finishedAt = time(agent.finishedAt) ?? previous.finishedAt ?? evidence.finish
      if (evidence.terminal && settled(agent)) previous.finishedOrder ??= slot.order
      if (runKey) byRun.set(runKey, previous)
      if (sourceKey) bySource.set(sourceKey, previous)
      return
    }
    if (evidence.terminal) return
    const dispatch: Dispatch = {
      agent, slot, tool: evidence.tool,
      startedAt: time(agent.startedAt) ?? evidence.start,
      finishedAt: time(agent.finishedAt) ?? evidence.finish
    }
    dispatches.push(dispatch)
    byChild.set(agent.id, dispatch)
    if (runKey) byRun.set(runKey, dispatch)
    if (sourceKey) bySource.set(sourceKey, dispatch)
  }

  for (const message of messages) {
    if (message.role === 'user' || hasMainPhase(message)) phase++
    const tools = message.tools ?? []
    const events = message.subAgentEvents ?? []
    const snapshots = message.subAgents ?? []
    const delegates = tools.filter(isDelegation)
    const slots = new Map(events.map(event => {
      const index = event.afterToolId === null ? -1 : tools.findIndex(tool =>
        tool.id === event.afterToolId || tool.callId && tool.callId === event.afterToolId)
      return [event, index < 0 && event.afterToolId !== null ? tools.length : index]
    }))
    const slot = (toolId?: string, beforeTools?: boolean): Slot => ({ message, toolId, beforeTools, phase, order: order++ })
    function addEvents(index: number): void {
      for (const event of events) {
        if (slots.get(event) !== index) continue
        const at = slot(tools[index]?.id, index === -1)
        if (event.kind === 'started') observe(event.agent, at, { start: time(event.createdAt) })
        else observe(event.agent, at, { finish: time(event.createdAt), terminal: true })
      }
    }
    addEvents(-1)
    const activities = launchActivities(message)
    for (const [index, tool] of tools.entries()) {
      if (delegates.includes(tool)) {
        const agents = callActivities(tool, activities, observedBySource)
        const at = slot(tool.id)
        for (const agent of agents) {
          const batchId = agent.batchId ?? tool.batchId
          observe(batchId ? { ...agent, batchId } : agent, at, {
            tool, start: time(tool.startedAt),
            finish: tool.name.toLowerCase() === 'invoke_subagent' ? time(tool.finishedAt) : undefined
          })
        }
      } else if (isSubAgentPoll(tool)) {
        const at = slot(tool.id)
        for (const agent of subAgentsFromTool(tool)) {
          // A poll's own call id is not the identity of the instruction being polled.
          observe({ ...agent, sourceToolId: undefined }, at, { finish: time(tool.finishedAt), terminal: true, poll: true })
        }
      } else {
        phase++
      }
      addEvents(index)
    }
    addEvents(tools.length)
    const at = slot()
    for (const agent of snapshots) observe(agent, at)
  }

  const waves: Wave[] = []
  for (const next of dispatches) {
    const { agent, slot, tool } = next
    // A synthetic Ultra exchange can be serialized after unrelated main tools.
    // The runtime gives only a concurrent top-up the authored batch's suffix.
    const paired = waves.findLast(wave => wave.dispatches.some(item => pairedUltraBatch(item, next)))
    const explicit = agent.batchId ? waves.findLast(wave => {
      if (wave.dispatches.some(item => item.agent.id === agent.id)) return false
      const matching = wave.dispatches.filter(item => item.agent.batchId === agent.batchId)
      if (!matching.some(item => item.slot.phase === slot.phase)) {
        return matching.some(item => overlappingInvokes(item, next))
      }
      // Tool dispatch can precede child start by an approval wait.
      const dispatchedAt = observedToolStart(next) ?? next.startedAt
      return !wave.dispatches.every(item => item.slot.message === slot.message && completedBefore(item, next, dispatchedAt))
    }) : undefined
    const latest = waves.at(-1)
    let wave = paired ?? explicit
      ?? (latest && latest.dispatches[0]!.slot.phase === slot.phase && sameWave(latest, next) ? latest : undefined)
    if (!wave) {
      // Call ids are shared by live tool rows and the transcript. They also survive
      // the upgrade from a placeholder to a real child and explicit batch id.
      const key = tool ? `tool:${tool.callId ?? tool.id}`
        : agent.batchId ? `${agent.batchId}:${agent.runId ?? agent.id}` : `message:${slot.message.id}:${agent.runId ?? agent.id}`
      wave = { batch: { id: key, messageId: slot.message.id, toolId: slot.toolId, beforeTools: slot.beforeTools, agents: [] }, dispatches: [] }
      waves.push(wave)
    }
    wave.dispatches.push(next)
    const elapsed = agent.elapsedMs
    if (next.finishedAt === undefined && next.startedAt !== undefined && typeof elapsed === 'number' && Number.isFinite(elapsed) && elapsed >= 0 && settled(agent)) {
      next.finishedAt = next.startedAt + elapsed
    }
    wave.batch.agents.push(agent)
  }
  return waves.map(wave => wave.batch)
}
