import { isSubAgentTool, subAgentArguments, subAgentsFromTool } from './subagent-activity'
import type { ChatMessage, SubAgentActivity, ToolActivity } from './types'

export interface SubAgentExecutionBatch {
  id: string
  messageId: string
  toolId?: string
  agents: SubAgentActivity[]
}

export function isDelegation(tool: ToolActivity): boolean {
  return isSubAgentTool(tool) && (tool.name.toLowerCase() === 'invoke_subagent'
    || ['spawn', 'send', 'followup'].includes(String(subAgentArguments(tool)?.action)))
}

export function isSubAgentPoll(tool: ToolActivity): boolean {
  return isSubAgentTool(tool) && ['list', 'status', 'wait'].includes(String(subAgentArguments(tool)?.action))
}

export function groupSubAgentRuns(messages: readonly ChatMessage[]): SubAgentExecutionBatch[] {
  const batches = new Map<string, SubAgentExecutionBatch>()
  const knownByChild = new Map<string, { batch: SubAgentExecutionBatch; index: number }>()
  const byRun = new Map<string, { batch: SubAgentExecutionBatch; index: number }>()

  for (const message of messages) {
    const delegates = (message.tools ?? []).filter(isDelegation)
    const starts = (message.subAgentEvents ?? []).filter(event => event.kind === 'started').map(event => event.agent)
    const updates = (message.subAgentEvents ?? []).filter(event => event.kind !== 'started').map(event => event.agent)
    const snapshots = message.subAgents ?? []
    const observed = [...starts, ...snapshots, ...updates]
    const explicitBatches = new Set(observed.flatMap(agent => agent.batchId ? [agent.batchId] : []))
    const messageBatch = explicitBatches.size === 1 ? [...explicitBatches][0] : undefined
    const fromTools = delegates.flatMap(subAgentsFromTool).filter(agent => !observed.some(item =>
      item.id === agent.id || (item.sourceToolId && item.sourceToolId === agent.sourceToolId)
      || (agent.id.startsWith('tool:') && !item.sourceToolId && item.role === agent.role && item.name && item.name === agent.name)))
    for (const tool of (message.tools ?? []).filter(isSubAgentPoll)) {
      for (const agent of subAgentsFromTool(tool)) {
        const previous = agent.runId ? byRun.get(`${agent.id}:${agent.runId}`) : knownByChild.get(agent.id)
        if (!previous) continue
        const old = previous.batch.agents[previous.index]!
        if (old.live || !['running', 'starting', 'unknown'].includes(old.status) || agent.status === 'running') continue
        previous.batch.agents[previous.index] = { ...old, status: agent.status, model: agent.model ?? old.model,
          output: agent.output ?? old.output, elapsedMs: agent.elapsedMs ?? old.elapsedMs }
      }
    }

    for (const agent of [...fromTools, ...starts, ...updates, ...snapshots]) {
      const runId = agent.runId ?? agent.sourceToolId
      const explicitKey = runId ? `${agent.id}:${runId}` : undefined
      const previous = (explicitKey ? byRun.get(explicitKey) : knownByChild.get(agent.id))
        ?? (!agent.runId ? knownByChild.get(agent.id) : undefined)
      if (previous) {
        const old = previous.batch.agents[previous.index]!
        if (!agent.live && agent.status === 'running' && !['starting', 'running', 'unknown'].includes(old.status)) continue
        previous.batch.agents[previous.index] = { ...old, ...agent, steps: agent.steps ?? old.steps }
        if (explicitKey) byRun.set(explicitKey, previous)
        continue
      }

      const source = delegates.find(tool => tool.id === agent.sourceToolId || tool.callId === agent.sourceToolId)
      const batchId = agent.batchId ?? messageBatch ?? `message:${message.id}`
      let batch = batches.get(batchId)
      if (!batch) {
        batch = { id: batchId, messageId: message.id, toolId: source?.id ?? delegates[0]?.id, agents: [] }
        batches.set(batchId, batch)
      }
      const position = { batch, index: batch.agents.length }
      batch.agents.push(agent)
      knownByChild.set(agent.id, position)
      if (explicitKey) byRun.set(explicitKey, position)
    }
  }
  return [...batches.values()]
}
