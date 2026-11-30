import { describe, expect, it, vi } from 'vitest'
import { hydrateMessages, type RuntimeSession } from './app-helpers'
import { attachSubAgentHistory, expandSubAgentHistory } from './subagent-history'
import type { ThreadItem } from './types'

const createdAt = '2026-11-30T16:00:00Z'
const workspace = 'E:\\Project'
const scope = { workspace }
const task = { id: 'task', sessionId: 'child', parent: 'parent', role: 'coder', sessionWorkspace: workspace }
const response = (data: unknown) => ({ data: JSON.stringify(data) })

function call(id: string, action: string, result: unknown): RuntimeSession['messages'] {
  return [
    { role: 'assistant', text: '', toolCalls: [{ id, name: 'subagent', input: JSON.stringify({ action, id: task.id }) }] },
    { role: 'tool', text: JSON.stringify(result), toolCallId: id }
  ]
}

function childCall(id: string, modelRef: string): RuntimeSession['messages'] {
  return [
    { role: 'assistant', text: '', modelRef, toolCalls: [{ id, name: 'edit_file', input: '{}' }] },
    { role: 'tool', text: 'saved', toolCallId: id, toolFilePath: 'App.vue', toolDiff: '+added\n-removed' }
  ]
}

function setup(messages: RuntimeSession['messages'], records: unknown, child: unknown) {
  const saved = { id: 'parent', createdAt, updatedAt: createdAt, messages }
  const thread: ThreadItem = { title: 'Parent', id: 'thread', updatedAt: 0, sessionId: 'parent', messages: hydrateMessages(saved) }
  const request = vi.fn(async (method: string) => response(method === 'subagent.list' ? records : child))
  attachSubAgentHistory(thread, saved, scope, request)
  const agents = thread.messages.flatMap(message => message.subAgents ?? [])
  return { agents, request, thread }
}

describe('historical sub-agent steps', () => {
  it('recovers legacy terminal metadata and fetches the exact child only on expansion', async () => {
    const child = { id: 'child', parentSessionId: 'parent', workspace, createdAt, messages: childCall('edit', 'provider/actual') }
    const { agents, request, thread } = setup(call('spawn', 'spawn', { ...task, status: 'running' }), [
      { ...task, status: 'completed', output: 'done', model: 'provider/route', startedAt: createdAt, elapsedMs: 1000 }
    ], child)
    await Promise.resolve()
    expect(request.mock.calls).toHaveLength(1)
    const agent = agents[0]!
    await Promise.all([expandSubAgentHistory(thread, agent), expandSubAgentHistory(thread, agent)])
    expect(request).toHaveBeenCalledWith('subagent.list', { workspace, sessionId: 'parent' })
    expect(request).toHaveBeenCalledWith('session.get', { workspace, id: 'child' })
    expect(request.mock.calls).toHaveLength(2)
    expect(agent).toMatchObject({ status: 'completed', output: 'done', elapsedMs: 1000, model: 'provider/actual', live: false,
      steps: [{ id: 'edit', state: 'done', filePath: 'App.vue', addedLines: 1, removedLines: 1 }] })
  })

  it('assigns repeated child runs by dispatch id and keeps their tool histories separate', async () => {
    const first = { ...task, sourceToolId: 'a', runId: 'run-a', batchId: 'batch-a', status: 'running' }
    const second = { ...task, sourceToolId: 'b', runId: 'run-b', batchId: 'batch-b', status: 'running' }
    const child = { id: 'child', parentSessionId: 'parent', workspace, createdAt, messages: [
      { role: 'user', text: 'one', startsTurn: true, subAgentRunId: 'run-a' }, ...childCall('first-edit', 'provider/first'),
      { role: 'user', text: 'two', startsTurn: true, subAgentRunId: 'run-b' }, ...childCall('second-edit', 'provider/second')
    ] }
    const { agents, thread } = setup([...call('a', 'spawn', first), ...call('b', 'send', second)], [{
      ...second, status: 'failed', error: 'second error', runs: [{ ...first, status: 'completed', output: 'first result' }]
    }], child)
    await Promise.all(agents.map(agent => expandSubAgentHistory(thread, agent)))
    expect(agents[0]).toMatchObject({ runId: 'run-a', batchId: 'batch-a', status: 'completed', output: 'first result',
      model: 'provider/first', steps: [{ id: 'first-edit' }] })
    expect(agents[1]).toMatchObject({ runId: 'run-b', batchId: 'batch-b', status: 'failed', output: 'second error',
      model: 'provider/second', steps: [{ id: 'second-edit' }] })
  })

  it('keeps multiple legacy dispatches compact when an unversioned snapshot cannot identify the run', async () => {
    const { agents, thread } = setup([...call('a', 'spawn', { ...task, status: 'running' }), ...call('b', 'send', { ...task, status: 'running' })],
      [{ ...task, status: 'completed', output: 'unversioned result' }],
      { id: 'child', parentSessionId: 'parent', workspace, createdAt, messages: childCall('unknown-edit', 'provider/other') })
    await Promise.all(agents.map(agent => expandSubAgentHistory(thread, agent)))
    expect(agents.map(agent => [agent.status, agent.steps])).toEqual([['running', undefined], ['running', undefined]])
  })

  it('ignores child history with a conflicting parent or workspace', async () => {
    for (const identity of [{ parentSessionId: 'unrelated', workspace }, { parentSessionId: 'parent', workspace: 'E:\\Other' }]) {
      const { agents, thread } = setup(call('a', 'spawn', { ...task, status: 'running' }), [],
        { id: 'child', ...identity, createdAt, messages: childCall('edit', 'provider/other') })
      await expandSubAgentHistory(thread, agents[0]!)
      expect(agents[0]?.steps).toBeUndefined()
    }
  })
})
