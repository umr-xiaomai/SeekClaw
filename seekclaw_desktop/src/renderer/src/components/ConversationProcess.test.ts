/// <reference types="node" />
import { createSSRApp, h, ref } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import type { DaemonMessage } from '../../../shared/ipc'
import { hydrateMessages } from '../app-helpers'
import { createDaemonEventHandler } from '../daemon-event-handler'
import { conversationSubAgentEmblemIndices, groupSubAgentRuns, SUBAGENT_PARALLEL_WINDOW_MS } from '../subagent-groups'
import { subAgentEmblem } from '../subagent-emblems'
import { attachSubAgentHistory } from '../subagent-history'
import { applySubAgentEvent } from '../subagent-activity'
import { collectTurnDiff } from '../conversation-diffs'
import type { ChatMessage, SubAgentActivity, SubAgentLifecycleEvent, ThreadItem } from '../types'
import { buildConversationProjection, projectConversationTurns, type ConversationProcessItem,
  type ConversationTurnProjection } from '../conversation-process'
import ConversationProcess from './ConversationProcess.vue'

function items(): ConversationProcessItem[] {
  return [
    { message: { id: 'user-1', role: 'user', content: '检查项目', createdAt: 0 }, widgets: [], showFooter: false },
    { message: { id: 'step-1', role: 'assistant', content: '只在展开时挂载的详细工作记录', createdAt: 0,
      tools: [{ id: 'read', name: 'read_file', filePath: '/src/app.ts', state: 'done' }],
      subAgents: [{ id: 'child-1', role: 'tester', status: 'running', live: true }] }, widgets: [], showFooter: false, isIntermediate: true },
    { message: { id: 'answer-1', role: 'assistant', content: '项目检查结果已准备好', state: 'streaming', createdAt: 0 }, widgets: [], showFooter: true }
  ]
}

const diagram = { id: 'diagram', name: 'diagram.png', mediaType: 'image/png', data: 'aGVsbG8=', sizeBytes: 5 }

const waveTime = 1_700_000_000_000
const wavePrompt: ChatMessage = { id: 'wave-user', role: 'user', content: '检查项目', createdAt: waveTime }

function dispatch(id: string, startedAt?: number, batchId?: string, finishedAt?: number): ChatMessage {
  return {
    id: `step-${id}`, role: 'assistant', content: '', createdAt: startedAt ?? 0,
    tools: [{ id, name: 'invoke_subagent', startedAt, finishedAt, batchId,
      input: JSON.stringify({ task: id }), state: finishedAt === undefined ? 'running' : 'done' }]
  }
}

function executionGroups(html: string): number {
  return [...html.matchAll(/class="subagent-execution-group"/g)].length
}

function renderWave(messages: ChatMessage[], running = false, subAgentDisclosures?: ReadonlyMap<string, boolean>): Promise<string> {
  const { turns: [turn] } = buildConversationProjection([wavePrompt, ...messages], { running, assistantId: messages.at(-1)?.id })
  return renderToString(createSSRApp({ render: () => h(ConversationProcess, {
    turn: turn!, expanded: true, assistantId: messages.at(-1)?.id, subAgentDisclosures,
    emblemIndices: conversationSubAgentEmblemIndices(messages)
  }) }))
}

describe('parallel delegation timeline', () => {
  it('merges adjacent dispatches across messages and ids inside the timing window', async () => {
    const first = dispatch('first', waveTime, 'first-batch')
    const second = dispatch('second', waveTime + SUBAGENT_PARALLEL_WINDOW_MS, 'second-batch')
    expect(executionGroups(await renderWave([first, second]))).toBe(1)
    expect(groupSubAgentRuns([first, second])[0]).toMatchObject({ id: 'tool:first', messageId: first.id, toolId: 'first' })
    second.tools![0]!.startedAt!++
    expect(executionGroups(await renderWave([first, second]))).toBe(2)
    first.tools![0]!.state = 'done'
    first.tools![0]!.finishedAt = waveTime + 8_000
    expect(executionGroups(await renderWave([first, second]))).toBe(1)
  })

  it('keeps explicit provider batches together even when starts wait for separate approval', async () => {
    const first = dispatch('fast', waveTime, 'same-provider-batch', waveTime + 5)
    const second = dispatch('approved-later', waveTime + 10_000, 'same-provider-batch')
    expect(executionGroups(await renderWave([first, second]))).toBe(1)
    second.tools![0]!.batchId = 'new-provider-batch'
    second.tools![0]!.startedAt = waveTime + 10
    expect(executionGroups(await renderWave([first, second]))).toBe(2)
  })

  it('keeps calls dispatched together when the second child waits for approval', async () => {
    const batchId = 'approval-batch'
    const message = dispatch('first-approved', waveTime, batchId, waveTime + 125)
    message.tools!.push(dispatch('second-approved', waveTime + 20, batchId).tools![0]!)
    applySubAgentEvent([message], { id: 1, event: 'subagent_start', data: 'First task', details: {
      subAgentId: 'first-task', sourceToolId: 'first-approved', batchId, startedAt: waveTime + 10
    } }, message)
    applySubAgentEvent([message], { id: 1, event: 'subagent_done', data: 'Done', details: {
      subAgentId: 'first-task', sourceToolId: 'first-approved', batchId, success: true, finishedAt: waveTime + 120
    } }, message)
    applySubAgentEvent([message], { id: 1, event: 'subagent_start', data: 'Second task', details: {
      subAgentId: 'second-task', sourceToolId: 'second-approved', batchId, startedAt: waveTime + 10_000
    } }, message)

    expect(executionGroups(await renderWave([message], true))).toBe(1)
    expect(groupSubAgentRuns([message])).toMatchObject([{ agents: [{ id: 'first-task' }, { id: 'second-task' }] }])
  })

  it.each([
    { content: '开始下一阶段' },
    { thinking: '核对主任务' },
    { tools: [{ id: 'read-between', name: 'read_file', state: 'done' as const }] }
  ])('splits at main-agent work within a turn even with one provider id (%j)', async (phase) => {
    const first = dispatch('parallel-a', waveTime, 'provider-batch')
    const main: ChatMessage = { id: 'phase', role: 'assistant', content: '', createdAt: waveTime + 1, ...phase }
    const second = dispatch('parallel-b', waveTime + 2, 'provider-batch')
    expect(executionGroups(await renderWave([first, main, second]))).toBe(2)
  })

  it('groups overlapping invokes around a main read and starts a new group after both settle', async () => {
    const batchId = 'interleaved-batch'
    const message = dispatch('first-child', waveTime, batchId)
    const first = message.tools![0]!
    const second = dispatch('second-child', waveTime + 20, batchId).tools![0]!
    message.tools!.push({ id: 'main-read', name: 'read_file', filePath: '/src/main-only.ts', state: 'done',
      batchId, startedAt: waveTime + 5, finishedAt: waveTime + 10 }, second)

    const html = await renderWave([message], true)
    expect(executionGroups(html)).toBe(1)
    expect(groupSubAgentRuns([message])).toMatchObject([{ toolId: first.id, agents: [
      { task: 'first-child' }, { task: 'second-child' }
    ] }])
    const steps = html.split(/<div class="process-step"[^>]*>/).slice(1)
    expect(steps).toHaveLength(2)
    expect(steps[0]).toContain('2 个智能体')
    expect(steps[0]).not.toContain('/src/main-only.ts')
    expect(steps[1]).toContain('/src/main-only.ts')

    Object.assign(first, { state: 'done', finishedAt: waveTime + 40 })
    Object.assign(second, { state: 'done', finishedAt: waveTime + 60 })
    expect(executionGroups(await renderWave([message]))).toBe(1)
    const later = dispatch('later-child', waveTime + 90, batchId).tools![0]!
    message.tools!.push(later)
    expect(groupSubAgentRuns([message])).toMatchObject([
      { toolId: first.id, agents: [{ task: 'first-child' }, { task: 'second-child' }] },
      { toolId: later.id, agents: [{ task: 'later-child' }] }
    ])
  })

  it('keeps an ordered command between two groups in the same assistant tool batch', async () => {
    const batchId = 'serial-batch'
    const message = dispatch('before-command', waveTime, batchId, waveTime + 10)
    message.tools!.push({ id: 'serial-command', name: 'exec_command', input: '{"cmd":"pnpm serial-step"}', state: 'done',
      batchId, startedAt: waveTime + 10, finishedAt: waveTime + 10 },
      dispatch('after-command', waveTime + 10, batchId).tools![0]!)

    const html = await renderWave([message], true)
    expect(executionGroups(html)).toBe(2)
    const steps = html.split(/<div class="process-step"[^>]*>/).slice(1)
    expect(steps).toHaveLength(3)
    expect(steps[0]).toContain('class="subagent-execution-group"')
    expect(steps[1]).toContain('pnpm serial-step')
    expect(steps[2]).toContain('class="subagent-execution-group"')
  })

  it.each([
    { tool: 'read_file', firstSaved: 100, mainSaved: 101, secondStarted: 20, groups: 1 },
    { tool: 'exec_command', firstSaved: 40, mainSaved: 50, secondStarted: 60, groups: 2 }
  ])('groups restored children across $tool only when their runs overlapped', async ({ tool, firstSaved, mainSaved, secondStarted, groups }) => {
    const saved: Parameters<typeof attachSubAgentHistory>[1] = {
      id: 'saved-interleaved', createdAt: '2025-01-01', updatedAt: '2025-01-01', messages: [
        { role: 'assistant', text: '', timestamp: waveTime, toolBatchId: 'saved-batch', toolCalls: [
          { id: 'first', name: 'invoke_subagent' }, { id: 'main', name: tool }, { id: 'second', name: 'invoke_subagent' }
        ] },
        { role: 'tool', text: 'first completed', toolCallId: 'first', timestamp: waveTime + firstSaved },
        { role: 'tool', text: 'main completed', toolCallId: 'main', timestamp: waveTime + mainSaved },
        { role: 'tool', text: 'second completed', toolCallId: 'second', timestamp: waveTime + 102 }
      ],
      subAgentTasks: [
        { id: 'first-task', sourceToolId: 'first', status: 'completed', startedAt: waveTime + 5, updatedAt: waveTime + 38 },
        { id: 'second-task', sourceToolId: 'second', status: 'completed', startedAt: waveTime + secondStarted, updatedAt: waveTime + 98 }
      ]
    }
    const messages = hydrateMessages(saved)
    expect(executionGroups(await renderWave(messages))).toBe(2)
    const thread: ThreadItem = { id: 'thread', title: 'Restored batch', updatedAt: waveTime, sessionId: saved.id, messages }
    attachSubAgentHistory(thread, saved, {}, async () => ({ data: '[]' }))

    expect(executionGroups(await renderWave(messages))).toBe(groups)
    if (groups === 1) {
      expect(groupSubAgentRuns(messages)).toMatchObject([{ toolId: 'first', agents: [
        { id: 'first-task' }, { id: 'second-task' }
      ] }])
    }
  })

  it('uses lifecycle chronology when legacy timestamps are missing or invalid', async () => {
    const a: SubAgentActivity = { id: 'legacy-a', role: 'researcher', status: 'running' }
    const b: SubAgentActivity = { id: 'legacy-b', role: 'tester', status: 'running' }
    const first: ChatMessage = { id: 'legacy-first', role: 'assistant', content: '', createdAt: NaN,
      subAgentEvents: [{ id: 'a-start', kind: 'started', agentId: a.id, agent: a, contentOffset: 0, createdAt: NaN }] }
    const second: ChatMessage = { id: 'legacy-second', role: 'assistant', content: '', createdAt: 0,
      subAgentEvents: [{ id: 'b-start', kind: 'started', agentId: b.id, agent: b, contentOffset: 0, createdAt: 0 }] }
    expect(executionGroups(await renderWave([first, second]))).toBe(1)
    first.subAgentEvents!.push({ id: 'a-done', kind: 'completed', agentId: a.id,
      agent: { ...a, status: 'completed' }, contentOffset: 0, createdAt: NaN })
    expect(executionGroups(await renderWave([first, second]))).toBe(2)
  })

  it('renders main tools below a running group and keeps nested child tool rows inside it', async () => {
    const authored = dispatch('authored', waveTime, 'provider')
    const synthetic = dispatch('top-up', waveTime + 30, 'internal:ultra:provider')
    const transcript = [wavePrompt, authored, synthetic]
    applySubAgentEvent(transcript, { id: 1, event: 'subagent_start', data: 'Authored task', details: {
      subAgentId: 'author-child', sourceToolId: 'authored', batchId: 'provider', startedAt: waveTime
    } }, authored)
    applySubAgentEvent(transcript, { id: 1, event: 'subagent_start', data: 'Synthetic task', details: {
      subAgentId: 'top-up-child', sourceToolId: 'top-up', batchId: 'internal:ultra:provider', startedAt: waveTime + 30
    } }, synthetic)
    authored.subAgents![0]!.steps = [{ id: 'child-read', name: 'read_file', filePath: '/nested/child-only.ts', state: 'done' }]
    const main: ChatMessage = { id: 'main-tools', role: 'assistant', content: '', createdAt: waveTime + 40,
      tools: [{ id: 'main-shell', name: 'exec_command', input: '{"cmd":"pnpm main-only"}', state: 'running' }] }
    const messages = [authored, synthetic, main]
    const collapsed = await renderWave(messages, true)
    expect(executionGroups(collapsed)).toBe(1)
    expect(collapsed).toContain('正在工作')
    expect(collapsed).toContain('pnpm main-only')
    expect(collapsed).not.toContain('/nested/child-only.ts')

    const groupId = groupSubAgentRuns(messages)[0]!.id
    const html = await renderWave(messages, true, new Map([[groupId, true], [`${groupId}:agent:author-child:authored`, true]]))
    const steps = html.split(/<div class="process-step"[^>]*>/).slice(1)
    expect(steps).toHaveLength(2)
    expect(steps[0]).toContain('class="subagent-execution-group"')
    expect(steps[0]).toContain('/nested/child-only.ts')
    expect(steps[1]).toContain('pnpm main-only')
    expect(html).not.toContain('data-subagent-event-id=')
  })

  it('pairs the exact Ultra suffix across main tools in hydration and preserves the live anchor', async () => {
    const authored = dispatch('provider-call', waveTime)
    const initial = groupSubAgentRuns([authored])[0]!
    const topUp = dispatch('ultra-call', waveTime + 100, 'internal:ultra:provider')
    authored.tools![0]!.batchId = 'provider'
    const live = [wavePrompt, authored, topUp]
    applySubAgentEvent(live, { id: 1, event: 'subagent_start', data: 'Authored task', details: {
      subAgentId: 'author-child', sourceToolId: 'provider-call', batchId: 'provider', startedAt: waveTime
    } }, authored)
    applySubAgentEvent(live, { id: 1, event: 'subagent_start', data: 'Synthetic task', details: {
      subAgentId: 'ultra-child', sourceToolId: 'ultra-call', batchId: 'internal:ultra:provider', startedAt: waveTime + 100
    } }, topUp)
    expect(groupSubAgentRuns([authored, topUp])[0]?.id).toBe(initial.id)
    for (const [message, id, toolId] of [[authored, 'author-child', 'provider-call'], [topUp, 'ultra-child', 'ultra-call']] as const) {
      applySubAgentEvent(live, { id: 1, event: 'subagent_done', data: 'Done', details: {
        subAgentId: id, sourceToolId: toolId, success: true, elapsedMs: 100
      } }, message)
    }
    const saved: Parameters<typeof hydrateMessages>[0] = {
      id: 'saved', createdAt: '2025-01-01', updatedAt: '2025-01-01', messages: [
        { role: 'user', text: wavePrompt.content },
        { role: 'assistant', text: '', timestamp: waveTime, toolBatchId: 'provider', toolCalls: [
          { id: 'provider-call', name: 'invoke_subagent' }, { id: 'main-command', name: 'exec_command' }
        ] },
        { role: 'tool', text: 'author done', toolCallId: 'provider-call', timestamp: waveTime + 100 },
        { role: 'tool', text: 'command done', toolCallId: 'main-command', timestamp: waveTime + 8_000 },
        { role: 'assistant', text: '', timestamp: waveTime + 8_001, toolBatchId: 'internal:ultra:provider',
          toolCalls: [{ id: 'ultra-call', name: 'invoke_subagent' }] },
        { role: 'tool', text: 'top-up done', toolCallId: 'ultra-call', timestamp: waveTime + 200 }
      ]
    }
    expect(executionGroups(await renderWave(hydrateMessages(saved).slice(1)))).toBe(1)
    const restored = hydrateMessages(saved, live).slice(1)
    expect(groupSubAgentRuns(restored)).toMatchObject([{ id: initial.id, messageId: authored.id, agents: [
      { id: 'author-child', sourceToolId: 'provider-call', status: 'completed' },
      { id: 'ultra-child', sourceToolId: 'ultra-call', status: 'completed' }
    ] }])
    const html = await renderWave(restored)
    expect(executionGroups(html)).toBe(1)
    expect(html.indexOf('2 个智能体 已完成')).toBeLessThan(html.indexOf('运行了 1 条命令'))
    saved.messages[4]!.toolBatchId = 'internal:ultra:fresh-direct-batch'
    expect(executionGroups(await renderWave(hydrateMessages(saved).slice(1)))).toBe(2)
  })

  it('keeps persistent children across turns and aliases a resolved placeholder without moving a later emblem', () => {
    const first = dispatch('provisional', waveTime)
    const second = dispatch('later-call', waveTime + 20)
    second.subAgents = [{ id: 'later-child', role: 'tester', status: 'running', live: true, sourceToolId: 'later-call' }]
    const initial = conversationSubAgentEmblemIndices([first, second])
    first.subAgents = [{ id: 'resolved-child', role: 'researcher', status: 'completed', sourceToolId: 'provisional' }]
    const resumed = dispatch('resume-call', waveTime + 5_000)
    resumed.subAgents = [{ ...first.subAgents[0]!, runId: 'resumed-run', sourceToolId: 'resume-call' }]
    const updated = conversationSubAgentEmblemIndices([first, second, wavePrompt, resumed])
    expect(updated.get('resolved-child')).toBe(initial.get('tool:provisional'))
    expect(updated.get('tool:provisional')).toBe(updated.get('resolved-child'))
    expect(updated.get('tool:resume-call')).toBe(updated.get('resolved-child'))
    expect(subAgentEmblem('later-child', updated)).toEqual(subAgentEmblem('later-child', initial))
  })
})

describe('conversation process presentation', () => {
  it('keeps the timeline open through guidance and appends the resumed response below it', async () => {
    const source: ConversationProcessItem[] = [
      { message: { id: 'user-1', role: 'user', content: '检查项目', createdAt: 1 }, widgets: [], showFooter: false },
      { message: { id: 'first-output', role: 'assistant', content: '我已经完成第一轮检查。', state: 'done', createdAt: 2 }, widgets: [], showFooter: false },
      { message: { id: 'guidance-1', role: 'user', content: '再检查一下测试。', createdAt: 3 }, widgets: [], showFooter: false },
      { message: { id: 'current-output', role: 'assistant', content: '现在检查测试覆盖。', state: 'streaming', createdAt: 4 }, widgets: [], showFooter: false }
    ]
    const turn = projectConversationTurns(source, {
      running: true, assistantId: 'current-output', activeTurnStartId: 'user-1'
    })[0]!
    const html = await renderToString(createSSRApp({
      render: () => h(ConversationProcess, { turn, assistantId: 'current-output' })
    }))

    expect(html).toContain('process-live-timeline')
    expect(html).not.toContain('class="conversation-process"')
    expect(html.indexOf('我已经完成第一轮检查。')).toBeLessThan(html.indexOf('再检查一下测试。'))
    expect(html.indexOf('再检查一下测试。')).toBeLessThan(html.indexOf('现在检查测试覆盖。'))
  })

  it('shows intermediate work live while running and collapses into 已完成工作 用时 after completion', async () => {
    const timedItems: ConversationProcessItem[] = [
      { message: { id: 'user-1', role: 'user', content: '检查项目', createdAt: 1_700_000_000_000 }, widgets: [], showFooter: false },
      {
        message: {
          id: 'step-1', role: 'assistant', content: '只在展开时挂载的详细工作记录', thinking: '先排查入口文件', createdAt: 1_700_000_002_000,
          tools: [{ id: 'read', name: 'read_file', filePath: '/src/app.ts', state: 'done' }],
          subAgents: [{ id: 'child-1', role: 'tester', status: 'running', live: true }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 'answer-1', role: 'assistant', content: '项目检查结果已准备好', thinking: '汇总检查结果', state: 'streaming', createdAt: 1_700_000_018_000
        },
        widgets: [], showFooter: true
      }
    ]

    const liveTurn = projectConversationTurns(timedItems, { running: true, assistantId: 'answer-1' })[0]!
    const liveHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: liveTurn, assistantId: 'answer-1' }) }))
    expect(liveHtml).toContain('message-user-1')
    expect(liveHtml).toContain('process-live-timeline')
    expect(liveHtml).toContain('只在展开时挂载的详细工作记录')
    expect(liveHtml).toContain('项目检查结果已准备好')
    expect(liveHtml).not.toContain('process-history')
    expect(liveHtml).not.toContain('已完成思考')
    expect(liveHtml).not.toContain('先排查入口文件')
    expect(liveHtml).not.toContain('汇总检查结果')

    timedItems[1]!.message.subAgents![0]!.status = 'completed'
    timedItems[1]!.message.subAgents![0]!.live = false
    timedItems[2]!.message.state = 'done'
    const finishedTurn = projectConversationTurns(timedItems, { running: false })[0]!
    const collapsedHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: finishedTurn }) }))
    expect(collapsedHtml).toContain('已完成工作')
    expect(collapsedHtml).toContain('用时 18s')
    expect(collapsedHtml).not.toContain('项操作')
    expect(collapsedHtml).not.toContain('个步骤')
    expect(collapsedHtml).not.toContain('只在展开时挂载的详细工作记录')
    expect(collapsedHtml).not.toContain('process-history')
    expect(executionGroups(collapsedHtml)).toBe(0)
    expect(collapsedHtml).toContain('项目检查结果已准备好')
    // Finished reasoning remains inspectable inside the existing disclosure.
    expect(collapsedHtml).not.toContain('已完成思考')

    const expandedHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: finishedTurn, expanded: true }) }))
    expect(expandedHtml).toContain('process-history')
    expect(expandedHtml).toContain('只在展开时挂载的详细工作记录')
    expect(expandedHtml.match(/<details class="tool-group"/g)).toHaveLength(2)
    expect(expandedHtml).toContain('思考记录')
    expect(expandedHtml).not.toContain('已完成思考')
    expect(expandedHtml).not.toContain('先排查入口文件')
    expect(expandedHtml).not.toContain('汇总检查结果')
    expect(expandedHtml).not.toContain('/src/app.ts')
  })

  it('nests a subagent-only batch after the main turn finishes and preserves its drill-down', async () => {
    const child: SubAgentActivity = { id: 'child-only', role: 'tester', status: 'running', live: true,
      steps: [{ id: 'child-read', name: 'read_file', filePath: '/nested/child-only.ts', state: 'done' }] }
    const work: ChatMessage = { id: 'delegation-only', role: 'assistant', content: '', createdAt: waveTime + 1000,
      subAgents: [child] }
    const answer: ChatMessage = { id: 'answer', role: 'assistant', content: '检查结果已整理。', createdAt: waveTime + 2000 }
    const render = (running: boolean, expanded?: boolean, subAgentDisclosures?: ReadonlyMap<string, boolean>) => {
      const { turns: [turn] } = buildConversationProjection([wavePrompt, work, answer], { running, assistantId: answer.id })
      return renderToString(createSSRApp({ render: () => h(ConversationProcess, {
        turn: turn!, assistantId: answer.id, expanded, subAgentDisclosures
      }) }))
    }

    const live = await render(true)
    expect(executionGroups(live)).toBe(1)
    expect(live).toContain('正在工作')
    child.status = 'completed'
    child.live = false
    const childFinished = await render(true)
    expect(executionGroups(childFinished)).toBe(1)
    expect(childFinished).toContain('1 个智能体 已完成')
    expect(childFinished).not.toContain('process-title')

    const collapsed = await render(false)
    expect(collapsed).toMatch(/class="process-title"[^>]*>已完成工作/)
    expect(executionGroups(collapsed)).toBe(0)
    expect(collapsed.indexOf('检查结果已整理。')).toBeGreaterThan(collapsed.indexOf('</details>'))

    const expanded = await render(false, true)
    expect(executionGroups(expanded)).toBe(1)
    expect(expanded).toContain('1 个智能体 已完成')
    expect(expanded).not.toContain('data-agent-id="child-only"')
    const batchPosition = expanded.indexOf('class="subagent-execution-group"')
    expect(batchPosition).toBeGreaterThan(expanded.indexOf('process-history'))
    expect(batchPosition).toBeLessThan(expanded.indexOf('</details>'))

    const groupId = groupSubAgentRuns([work])[0]!.id
    const inspected = await render(false, true, new Map([[groupId, true], [`${groupId}:agent:${child.id}`, true]]))
    const workDetails = inspected.split('<div class="turn-response-host"')[0]!
    expect(workDetails).toContain('data-agent-id="child-only"')
    expect(workDetails).toContain('/nested/child-only.ts')
  })

  it.each([['failed', '失败'], ['cancelled', '取消'], ['interrupted', '中断']] as const)(
    'nests %s subagent results from saved history and preserves their status', async (status, label) => {
      const final = status === 'failed' ? '检查未能完成。' : ''
      const messages = hydrateMessages({ id: 'saved', createdAt: '2025-01-01', updatedAt: '2025-01-01', messages: [
        { role: 'user', text: wavePrompt.content },
        { role: 'assistant', text: '', toolCalls: [{ id: 'delegation', name: 'invoke_subagent' }] },
        { role: 'tool', text: JSON.stringify({ id: 'saved-child', role: 'tester', status }), toolCallId: 'delegation' },
        ...(final ? [{ role: 'assistant' as const, text: final }] : [])
      ] })
      const { turns: [turn] } = buildConversationProjection(messages)
      const render = (expanded: boolean) => renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: turn!, expanded }) }))
      const collapsed = await render(false)
      expect(executionGroups(collapsed)).toBe(0)
      if (final) {
        expect(collapsed).toMatch(/class="process-title"[^>]*>已完成工作/)
        expect(collapsed.indexOf(final)).toBeGreaterThan(collapsed.indexOf('class="turn-response-host"'))
      } else {
        expect(collapsed).toMatch(/class="process-title"[^>]*>工作记录/)
        expect(collapsed).toContain('本轮未记录最终回复')
        expect(collapsed).not.toContain('turn-response-host')
      }

      const expanded = await render(true)
      expect(executionGroups(expanded)).toBe(1)
      expect(expanded).toContain(`1 个智能体 已完成（1 个${label}）`)
      expect(expanded).not.toContain('正在工作')
    }
  )

  it('restores progress and one collapsed action summary per work segment when reopening a saved turn', async () => {
    const { turns: [turn] } = buildConversationProjection([
      { id: 'u1', role: 'user', content: '修复保存问题', createdAt: 0 },
      { id: 'p1', role: 'assistant', content: '我先复现保存问题。', createdAt: 1 },
      { id: 'a1', role: 'assistant', content: '', thinking: '定位保存入口', createdAt: 2,
        tools: [{ id: 'read-1', name: 'read_file', filePath: '/src/save.ts', state: 'done' }] },
      { id: 'a2', role: 'assistant', content: '', thinking: '比较两条路径', createdAt: 3 },
      { id: 'a3', role: 'assistant', content: '', thinking: '更新保存逻辑', createdAt: 4,
        tools: [{ id: 'edit-1', name: 'edit_file', filePath: '/src/save.ts', state: 'done', addedLines: 2, removedLines: 1 }] },
      { id: 'a4', role: 'assistant', content: '', thinking: '运行检查', createdAt: 5,
        tools: [{ id: 'run-1', name: 'exec_command', detail: 'pnpm run smoke:save', output: 'smoke output', state: 'error' }] },
      { id: 'p2', role: 'assistant', content: '已经定位到问题，补上回归测试。', createdAt: 6 },
      { id: 'a5', role: 'assistant', content: '修复完成。', thinking: '整理验证结果', createdAt: 7,
        tools: [{ id: 'run-2', name: 'exec_command', detail: 'pnpm test -- save', state: 'done' }] }
    ])
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: turn!, expanded: true }) }))
    const progress = html.indexOf('已经定位到问题，补上回归测试。')
    expect(html.match(/<details class="tool-group"/g)).toHaveLength(2)
    expect(html).toContain('已编辑 1 个文件，读取并探索了 1 项，运行了 1 条命令')
    expect(progress).toBeGreaterThan(html.indexOf('已编辑 1 个文件'))
    expect(html.lastIndexOf('运行了 1 条命令')).toBeGreaterThan(progress)
    expect(html).not.toContain('项失败')
    expect(html).not.toContain('process-state is-error')
    expect(html).toMatch(/class="stat-add"[^>]*>\+2<\/span>/)
    for (const text of ['已完成思考', '思考记录', '定位保存入口', '/src/save.ts', 'pnpm run smoke:save', 'pnpm test -- save', 'smoke output']) {
      expect(html).not.toContain(text)
    }
    expect(html.indexOf('修复完成。')).toBeGreaterThan(html.indexOf('turn-response-host'))
  })

  it('reveals searchable history without hiding the final result or its artifact action', async () => {
    const source = items()
    source[2]!.message.state = 'done'
    source[2]!.widgets = [{ version: 1, kind: 'artifact', id: 'artifact:report', title: '检查报告', path: '/report.html', mediaType: 'text/html' }]
    const turn = projectConversationTurns(source)[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, query: '详细工作记录', sessionId: 'session-1' }) }))
    expect(html).toContain('process-history')
    expect(html).toContain('只在展开时挂载的详细工作记录')
    expect(html).toContain('项目检查结果已准备好')
    expect(html).toContain('检查报告')
    expect(html).toContain('打开交互预览')
  })

  it.each([true, false])('shows a missing reply after restoring a saved tool turn (empty last step: %s)', async (emptyTail) => {
    const progress = '检查已通过，正在整理结果。'
    const saved = hydrateMessages({ id: 'saved', createdAt: '2026-12-11', updatedAt: '2026-12-11', messages: [
      { role: 'user', text: '完成检查后关机' },
      { role: 'assistant', text: progress, finishReason: 'tool_calls', toolCalls: [{ id: 'edit', name: 'edit_file' }] },
      { role: 'tool', text: '已编辑', toolCallId: 'edit', toolFilePath: 'src/app.ts',
        toolDiff: '--- a/src/app.ts\n+++ b/src/app.ts\n@@ -1 +1 @@\n-before\n+after\n',
        toolWidgets: [{ version: 1, kind: 'artifact', id: 'artifact:result', title: '已保存的检查报告', path: '/report.txt', mediaType: 'text/plain' }] },
      ...(emptyTail ? [
        { role: 'assistant' as const, text: '', finishReason: 'tool_calls', toolCalls: [{ id: 'poll', name: 'write_stdin' }] },
        { role: 'tool' as const, text: '命令仍在运行', toolCallId: 'poll' }
      ] : [])
    ] })
    const render = (messages: ChatMessage[], expanded = false, running = false) => {
      const { turns: [turn] } = buildConversationProjection(messages, { running })
      return renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: turn!, expanded }) }))
    }

    const collapsed = await render(saved)
    expect(collapsed).toContain('工作记录')
    expect(collapsed).toContain('本轮未记录最终回复')
    expect(collapsed).not.toContain('已完成工作')
    expect(collapsed).not.toContain(progress)
    expect(collapsed).not.toContain('turn-response-host')
    expect(collapsed).toContain('查看代码变更')
    expect(collapsed).toContain('已保存的检查报告')

    const expanded = await render(saved, true)
    expect(expanded).toContain(progress)
    expect(expanded.indexOf('本轮未记录最终回复')).toBeGreaterThan(expanded.lastIndexOf('</details>'))
    expect(expanded.indexOf('已保存的检查报告')).toBeGreaterThan(expanded.lastIndexOf('</details>'))
    expect(await render(saved, false, true)).not.toContain('本轮未记录最终回复')

    const finished = await render([...saved, { id: 'final', role: 'assistant', content: '检查和交付均已完成。', createdAt: 5 }])
    expect(finished).toContain('已完成工作')
    expect(finished).toContain('检查和交付均已完成。')
    expect(finished).not.toContain('本轮未记录最终回复')
    expect(finished.indexOf('查看代码变更')).toBeGreaterThan(finished.indexOf('检查和交付均已完成。'))
  })

  it('keeps a combined patch card with the finished response, independent of collapsed tool details', async () => {
    const source = items()
    const patch = (path: string, oldText: string, newText: string) =>
      `--- a/${path}\n+++ b/${path}\n@@ -1 +1 @@\n-${oldText}\n+${newText}\n`
    const edits = [
      { id: 'edit-1', name: 'edit_file', state: 'done', diff: patch('src/save.ts', 'old', 'first') },
      { id: 'edit-2', name: 'edit_file', state: 'done', diff: patch('src/save.test.ts', 'test before', 'test after') },
      { id: 'edit-3', name: 'edit_file', state: 'done', diff: patch('src/save.ts', 'first', 'second') }
    ] as const
    source[1]!.message.tools = [...edits]
    const live = projectConversationTurns(source, { running: true, assistantId: 'answer-1' })[0]!
    const liveHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: live, assistantId: 'answer-1' }) }))
    expect(liveHtml).not.toContain('查看代码变更')

    source[2]!.message.state = 'done'
    const finished = projectConversationTurns(source)[0]!
    const finishedHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: finished }) }))
    expect(finishedHtml).not.toContain('process-history')
    expect(finishedHtml.indexOf('查看代码变更')).toBeGreaterThan(finishedHtml.indexOf('项目检查结果已准备好'))
    expect(finishedHtml).toContain('2 个文件')
    expect(finishedHtml).toContain('新增 3 行，删除 3 行')

    const preview = collectTurnDiff(edits)
    expect(preview?.files.map((file) => [file.path, file.edits.length])).toEqual([['src/save.ts', 2], ['src/save.test.ts', 1]])
    expect(preview?.files[0]?.edits[1]?.hunks[0]?.lines.map((line) => line.content)).toEqual(['first', 'second'])
  })

  it('merges live repeat edits at the first edit across commentary and preserves exploration on either side', async () => {
    const firstDiff = '--- a/src/app.ts\n+++ b/src/app.ts\n@@ -1 +1 @@\n-originalVersion\n+intermediateVersion\n'
    const lastDiff = '--- a/src/app.ts\n+++ b/src/app.ts\n@@ -1 +1 @@\n-intermediateVersion\n+finalVersion\n'
    const first: ChatMessage = {
      id: 'first-step', role: 'assistant', content: '', createdAt: 1,
      tools: [{ id: 'first-edit', name: 'edit_file', state: 'done', filePath: 'src\\app.ts', diff: firstDiff }]
    }
    const commentary: ChatMessage = {
      id: 'commentary', role: 'assistant', content: '继续完善实现', createdAt: 2,
      tools: [
        { id: 'before', name: 'read_file', state: 'done', filePath: 'src/app.ts', output: 'beforeEditRead' },
        { id: 'search', name: 'grep', state: 'done', input: '{"pattern":"SearchBetweenEdits"}' },
        { id: 'repeat-edit', name: 'edit_file', state: 'running', filePath: 'e:/EXECUTION/src/./app.ts', diff: lastDiff },
        { id: 'after', name: 'read_file', state: 'done', filePath: 'src/app.ts', output: 'afterEditRead' }
      ]
    }
    const render = (approval = false) => {
      const { turns: [turn] } = buildConversationProjection([wavePrompt, first, commentary], { running: true, assistantId: commentary.id })
      return renderToString(createSSRApp({ render: () => h(ConversationProcess, {
        turn: turn!, assistantId: commentary.id, executionWorkspace: 'E:\\execution', workspace: 'E:\\project',
        activityDisclosures: new Set(['tool:first-edit', 'tool:before', 'tool:after', 'activity:message:commentary']),
        awaitingUser: approval, approvalCallIds: approval ? new Set(['repeat-edit']) : undefined
      }) }))
    }

    const pending = await render(true)
    expect(pending).toContain('等待批准')
    expect(pending).toContain('is-waiting')
    expect(pending).not.toContain('2 次编辑')
    expect(pending).not.toContain('finalVersion')
    expect(await render()).toContain('正在编辑')

    commentary.tools![2]!.state = 'done'
    const html = await render()
    expect(html).not.toContain('等待批准')
    expect(html).not.toContain('正在编辑')
    expect(html.match(/新增 2 行，删除 2 行/g)).toHaveLength(1)
    expect(html.match(/<details class="tool-call/g)).toHaveLength(4)
    expect(html.match(/class="tool-exploration-attempt"/g)).toBeNull()
    expect(html).toContain('2 次编辑')
    expect(html).toContain('在右侧查看差异')
    const order = ['originalVersion', 'finalVersion', '继续完善实现', 'beforeEditRead', 'SearchBetweenEdits', 'afterEditRead']
    const positions = order.map(text => html.indexOf(text))
    expect(positions[0]).toBeGreaterThan(-1)
    expect(positions).toEqual([...new Set(positions)].sort((left, right) => left - right))
  })

  it('keeps a single expanded history edit with both diffs and retains failed, interrupted and different-file rows', async () => {
    const messages: ChatMessage[] = [wavePrompt,
      { id: 'initial', role: 'assistant', content: '', createdAt: 1, tools: [
        { id: 'first', name: 'edit_file', state: 'done', input: '{"path":"./src/app.ts"}', diff: '@@ -1 +1 @@\n-beforeSavedEdit\n+firstSavedEdit\n' }
      ] },
      { id: 'followup', role: 'assistant', content: '继续更新和检查', createdAt: 2, tools: [
        { id: 'second', name: 'edit_file', state: 'done', input: '{"path":"src/features/../app.ts"}', diff: '@@ -1 +1 @@\n-firstSavedEdit\n+lastSavedEdit\n' }
      ] },
      { id: 'checks', role: 'assistant', content: '检查其他文件', createdAt: 3, tools: [
        { id: 'other', name: 'edit_file', state: 'done', filePath: 'tests/app.ts' },
        { id: 'error', name: 'edit_file', state: 'error', filePath: 'src/app.ts', output: 'Permission denied' },
        { id: 'stopped', name: 'edit_file', state: 'running', filePath: 'src/app.ts' }
      ] },
      { id: 'result', role: 'assistant', content: '检查结束。', createdAt: 4 }
    ]
    const { turns: [turn] } = buildConversationProjection(messages)
    const render = (expanded: boolean) => renderToString(createSSRApp({ render: () => h(ConversationProcess, {
      turn: turn!, expanded, activityDisclosures: new Set([
        `activity:${turn!.id}`, 'activity:message:followup', 'activity:message:checks', 'tool:first', 'tool:error'
      ])
    }) }))

    const collapsed = await render(false)
    expect(collapsed).toContain('已完成工作')
    expect(collapsed).not.toContain('lastSavedEdit')
    const expanded = await render(true)
    expect(expanded).toContain('process-history')
    expect(expanded.match(/<details class="tool-group"/g)).toHaveLength(2)
    expect(expanded.match(/<details class="tool-call/g)).toHaveLength(4)
    expect(expanded).toContain('2 次编辑')
    expect(expanded).toContain('在右侧查看差异')
    expect(expanded).toContain('beforeSavedEdit')
    expect(expanded.indexOf('lastSavedEdit')).toBeLessThan(expanded.indexOf('继续更新和检查'))
    expect(expanded).toContain('tests/app.ts')
    expect(expanded).toContain('编辑失败')
    expect(expanded).toContain('Permission denied')
    expect(expanded).toContain('is-interrupted')
    expect(messages[3]!.tools![2]!.state).toBe('running')
  })

  it('keeps child edits and edits to the same path in another turn in their own rows', async () => {
    const mainEdit = (id: string) => ({ id, name: 'edit_file', state: 'done' as const, filePath: 'src/app.ts' })
    const child: SubAgentActivity = { id: 'child-edit', role: 'tester', status: 'completed', live: false,
      steps: [{ ...mainEdit('child-1'), addedLines: 3 }, { ...mainEdit('child-2'), addedLines: 4 }] }
    const first: ChatMessage = { id: 'first', role: 'assistant', content: '', createdAt: 1, tools: [mainEdit('main-1')] }
    const delegation: ChatMessage = { id: 'delegation', role: 'assistant', content: '', createdAt: 2, subAgents: [child] }
    const repeat: ChatMessage = { id: 'repeat', role: 'assistant', content: '', createdAt: 3, tools: [mainEdit('main-2')] }
    const nextPrompt: ChatMessage = { ...wavePrompt, id: 'next-user' }
    const next: ChatMessage = { id: 'next', role: 'assistant', content: '', createdAt: 4, tools: [mainEdit('next-edit')] }
    const { turns } = buildConversationProjection([wavePrompt, first, delegation, repeat, nextPrompt, next])
    const groupId = groupSubAgentRuns([delegation])[0]!.id
    const html = await renderToString(createSSRApp({ render: () => h('div', turns.map(turn => h(ConversationProcess, {
      turn, expanded: true, activityDisclosures: new Set([`activity:${turn.id}`, 'tool:main-1', 'tool:next-edit']),
      subAgentDisclosures: new Map([[groupId, true], [`${groupId}:agent:${child.id}`, true]])
    }))) }))

    const [firstTurn, secondTurn] = html.split('data-turn-id="turn:next-user"')
    expect(firstTurn!.match(/<details class="tool-call/g)).toHaveLength(2)
    expect(firstTurn).toContain('2 次编辑')
    expect(firstTurn).toContain('新增 7 行，删除 0 行')
    expect(secondTurn!.match(/<details class="tool-call/g)).toHaveLength(1)
    expect(secondTurn).toContain('src/app.ts')
    expect(secondTurn).not.toContain('次编辑')
  })

  it('restores the disclosure state supplied by the virtualized conversation', async () => {
    const turn = projectConversationTurns(items())[0]!
    const expanded = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, expanded: true }) }))
    expect(expanded).toContain('process-history')
    const collapsed = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, expanded: false }) }))
    expect(collapsed).not.toContain('process-history')
  })

  it('keeps actual child completion ahead of a later stale tool snapshot across the turn', async () => {
    const source = items()
    source[1]!.message.subAgents![0]!.status = 'completed'
    source[1]!.message.subAgents![0]!.live = false
    source[2]!.message.tools = [{ id: 'status', name: 'subagent', input: '{"action":"status","id":"child-1"}',
      output: '{"id":"child-1","role":"tester","status":"running"}', state: 'done' }]
    const turn = projectConversationTurns(source)[0]!
    const collapsed = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn }) }))
    expect(collapsed).not.toContain('测试工程师已启动')
    expect(collapsed).not.toContain('测试工程师正在工作')
    expect(collapsed).not.toContain('测试工程师已完成工作')
    const expanded = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, expanded: true }) }))
    expect(expanded).toContain('1 个智能体 已完成')
    expect(expanded).not.toContain('测试工程师已启动')
  })

  it('restores a settled child as one compact group and reveals one row when opened', async () => {
    const source = items()
    const agent: SubAgentActivity = { id: 'child-1', role: 'tester', status: 'completed', live: false }
    source[1]!.message.subAgents = [agent]
    const start: SubAgentLifecycleEvent = { id: 'child:start', agentId: agent.id, kind: 'started', agent: { ...agent, status: 'running' }, createdAt: 1, contentOffset: 0 }
    const done: SubAgentLifecycleEvent = { id: 'child:done', agentId: agent.id, kind: 'completed', agent, createdAt: 2, contentOffset: 0 }
    source[1]!.message.subAgentEvents = [start]
    source[2]!.message.subAgentEvents = [done]
    const finishedTurn = projectConversationTurns(source)[0]!
    const collapsed = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: finishedTurn }) }))
    expect(collapsed).not.toContain('data-subagent-event-id=')
    expect(collapsed).toContain('项目检查结果已准备好')
    const expanded = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: finishedTurn, expanded: true, subAgentDisclosures: new Map([['message:step-1:child-1', true]]) }) }))
    expect(expanded.match(/data-agent-id="child-1"/g)).toHaveLength(1)
    expect(expanded).not.toContain('开始工作')
    expect(expanded).toContain('测试工程师')
  })

  it('renders inline Codex sub-agent lifecycle with lead-in commentary and shimmering thinking (no spinner)', async () => {
    const a1: SubAgentActivity = { id: 'a1', name: 'Demo explainer', role: 'researcher', status: 'running', live: true }
    const a2: SubAgentActivity = { id: 'a2', name: 'Demo scenario', role: 'general', status: 'completed', live: false }
    const liveItems: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '演示一下子智能体', createdAt: 0 }, widgets: [], showFooter: false },
      {
        message: {
          id: 'step-1',
          role: 'assistant',
          content: '我来做个简单演示：让两个子智能体分别介绍自己的分工和适用场景，再把结果汇总给你。',
          state: 'thinking',
          createdAt: 0,
          tools: [
            { id: 't1', name: 'subagent', input: '{"action":"spawn","role":"researcher","name":"Demo explainer"}', state: 'done' },
            { id: 't2', name: 'subagent', input: '{"action":"spawn","role":"general","name":"Demo scenario"}', state: 'done' }
          ],
          subAgents: [a1, a2],
          subAgentEvents: [
            { id: 'e1', agentId: 'a1', kind: 'started', agent: a1, createdAt: 1, contentOffset: 0 },
            { id: 'e2', agentId: 'a2', kind: 'started', agent: { ...a2, status: 'running' }, createdAt: 2, contentOffset: 0 },
            { id: 'e3', agentId: 'a2', kind: 'completed', agent: a2, createdAt: 3, contentOffset: 0 }
          ]
        },
        widgets: [],
        showFooter: false,
        isIntermediate: true
      }
    ]
    const turn = projectConversationTurns(liveItems, { running: true, assistantId: 'step-1' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, assistantId: 'step-1' }) }))
    expect(html).toContain('我来做个简单演示')
    expect(html).toContain('Demo explainer')
    expect(html).toContain('Demo scenario')
    expect(html).toContain('正在工作（已完成 1/2）')
    expect(html).toContain('thinking-shimmer')
    expect(html).toContain('正在思考')
    expect(html.match(/thinking-shimmer/g)).toHaveLength(1)
    expect(html).not.toContain('分析需求')
    expect(html).not.toContain('lucide-loader-circle')
    expect(html).not.toContain('工作过程')
  })

  it('shows child lifecycle events between the tools received before and after them', async () => {
    const tools: NonNullable<ChatMessage['tools']> = [
      { id: 'read-1', name: 'read_file', state: 'done' },
      { id: 'spawn-1', name: 'subagent', input: '{"action":"spawn","role":"tester"}', state: 'running' }
    ]
    const message: ChatMessage = { id: 'model-step', role: 'assistant', content: '我先检查项目。', createdAt: 0, tools }
    const messages: ChatMessage[] = [{ id: 'prompt', role: 'user', content: '检查项目', createdAt: 0 }, message]
    const details = { subAgentId: 'child-1', name: '检查员', role: 'tester' }
    applySubAgentEvent(messages, { id: 1, event: 'subagent_start', data: '运行检查', details }, message)
    tools[1]!.state = 'done'
    tools.push({ id: 'edit-1', name: 'edit_file', state: 'done' })
    applySubAgentEvent(messages, { id: 1, event: 'subagent_done', data: '通过', details: { ...details, success: true } }, message)
    tools.push({ id: 'run-1', name: 'exec_command', input: '{"cmd":"pnpm test"}', state: 'running' })

    const { turns: [turn] } = buildConversationProjection(messages, { running: true, assistantId: message.id })
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: turn! }) }))
    const timeline = ['我先检查项目。', '已读取', '1 个智能体 已完成', 'pnpm test']
    const positions = timeline.map((text) => html.indexOf(text))
    expect(positions.every((position, index) => position >= 0 && (index === 0 || position > positions[index - 1]!))).toBe(true)
  })

  it('uses shimmering 正在思考 without a spinner when thinking initially', async () => {
    const thinkingItems: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '你好', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'a1', role: 'assistant', content: '', thinking: '分析需求', state: 'thinking', createdAt: 0 }, widgets: [], showFooter: false }
    ]
    const turn = projectConversationTurns(thinkingItems, { running: true, assistantId: 'a1' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, assistantId: 'a1' }) }))
    expect(html.match(/process-tail-status/g)).toHaveLength(1)
    expect(html).toContain('thinking-shimmer')
    expect(html).toContain('正在思考')
    expect(html).not.toContain('正在回复')
    expect(html).not.toContain('lucide-loader-circle')
    expect(html).not.toContain('thinking-dots')
    expect(html).not.toContain('response-placeholder')
    expect(html).not.toContain('process-live-timeline')
  })

  it.each(['thinking', 'text', 'tool'] as const)('waits on image uploads until the first %s output', async (output) => {
    const thread: ThreadItem = {
      id: 'thread', title: '核对原图', updatedAt: 0, running: true, sessionId: 'session', assistantId: 'a1',
      messages: [
        { id: 'u1', role: 'user', content: '', images: [diagram], createdAt: 0 },
        { id: 'a1', role: 'assistant', content: '', thinking: '', thinkingActive: false, state: 'thinking', createdAt: 1 }
      ]
    }
    const scrollToBottom = vi.fn().mockResolvedValue(undefined)
    const handle = createDaemonEventHandler({
      threads: ref([thread]), activeThreadId: ref(thread.id), projects: ref([]),
      handleScheduleUpdated: vi.fn(), scrollToBottom, reloadThreadSession: vi.fn(),
      rememberFinishedRequest: vi.fn(), isFinishedRequest: () => false, scheduleQueuedDrain: vi.fn(),
      reloadBackgroundThreadIfIdle: vi.fn()
    })
    const emit = (event: DaemonMessage['event'], data = '', details?: DaemonMessage['details']) =>
      handle({ id: 10, event, data, details, requestMethod: 'chat', sessionId: 'session' })
    const render = () => {
      const { turns: [turn], imageSources } = buildConversationProjection(thread.messages, thread)
      return renderToString(createSSRApp({ render: () => h(ConversationProcess, {
        turn: turn!, assistantId: thread.assistantId, phase: thread.phase, imageSources
      }) }))
    }

    const beforeEvents = await render()
    expect(beforeEvents).toMatch(/class="thinking-shimmer"[^>]*>等待模型响应…/)
    expect(beforeEvents).toContain('aria-label="预览 diagram.png"')
    expect(beforeEvents).toContain('src="data:image/png;base64,aGVsbG8="')
    emit('image_view', diagram.name, { imageId: diagram.id })
    expect(thread.messages[1]).not.toHaveProperty('viewedImages')
    expect(thread.requestId).toBeUndefined()
    expect(scrollToBottom).not.toHaveBeenCalled()
    emit('status', 'Thinking')
    emit('model_start', 'test/model', { step: 2 })
    emit('pong')
    expect(thread.messages).toHaveLength(2)
    expect(await render()).toBe(beforeEvents)

    if (output === 'thinking') {
      emit('thinking', '  ')
      expect(await render()).toMatch(/class="thinking-shimmer"[^>]*>等待模型响应…/)
      emit('thinking', '分析原图')
      const thinking = await render()
      expect(thinking).toMatch(/class="thinking-shimmer"[^>]*>正在思考/)
      expect(thinking).not.toContain('等待模型响应…')
      emit('thinking_done')
      expect(await render()).not.toContain('process-tail-status')
    }
    if (output !== 'tool') {
      emit('delta', '原图与项目一致。')
      const response = await render()
      expect(response).toContain('原图与项目一致。')
      expect(response).toContain('process-tail-status')
      expect(response).toMatch(/class="thinking-shimmer"[^>]*>正在回复/)
      expect(response).not.toContain('等待模型响应…')
    } else {
      emit('tool_start', 'capture_screen', { callId: 'capture' })
      const running = await render()
      expect(running).toContain('正在截图')
      expect(running).not.toContain('process-tail-status')
      emit('tool_done', 'capture_screen', { callId: 'capture', success: true })
      const done = await render()
      expect(done).toContain('已截图')
      expect(done).not.toContain('process-tail-status')
      emit('status', 'Thinking')
      emit('model_start', 'test/model', { step: 3 })
      const nextRequest = await render()
      expect(thread.assistantId).not.toBe('a1')
      expect(nextRequest).toContain('已截图')
      expect(nextRequest).toMatch(/class="thinking-shimmer"[^>]*>等待模型响应…/)
      emit('thinking', '## 核对截图\n分析截图内容')
      const nextThinking = await render()
      expect(nextThinking).toMatch(/class="thinking-shimmer"[^>]*>核对截图/)
      expect(nextThinking).not.toContain('等待模型响应…')
    }
  })

  it('keeps a single titled thinking status after progress while coalescing live tool steps across hidden reasoning', async () => {
    const source: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '检查项目', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'p1', role: 'assistant', content: '', thinking: '先检查入口文件', createdAt: 1,
        tools: [{ id: 'read-a', name: 'read_file', filePath: '/src/a.ts', state: 'done' }] }, widgets: [], showFooter: false },
      { message: { id: 'reasoning', role: 'assistant', content: '', thinking: '比较内部实现细节', createdAt: 2 }, widgets: [], showFooter: false },
      { message: { id: 'p2', role: 'assistant', content: '', thinking: '再检查依赖', createdAt: 3,
        tools: [{ id: 'read-b', name: 'read_file', filePath: '/src/b.ts', state: 'done' }] }, widgets: [], showFooter: false },
      { message: { id: 'progress', role: 'assistant', content: '入口和依赖已确认，继续检查边界。', createdAt: 4 }, widgets: [], showFooter: false },
      { message: { id: 'current', role: 'assistant', content: '', thinking: '## Keeping scope minimal\n内部推理内容',
        state: 'thinking', createdAt: 5 }, widgets: [], showFooter: false }
    ]
    const snapshot = JSON.stringify(source)
    const turn = projectConversationTurns(source, { running: true, assistantId: 'current' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, assistantId: 'current' }) }))
    expect(html).toContain('读取并探索了 2 项')
    expect(html).toContain('入口和依赖已确认，继续检查边界。')
    expect(html.match(/thinking-shimmer/g)).toHaveLength(1)
    expect(html).toContain('Keeping scope minimal')
    expect(html.lastIndexOf('process-tail-status')).toBeGreaterThan(html.indexOf('继续检查边界'))
    expect(html).not.toContain('已完成思考')
    expect(html).not.toContain('先检查入口文件')
    expect(html).not.toContain('比较内部实现细节')
    expect(html).not.toContain('再检查依赖')
    expect(html).not.toContain('内部推理内容')
    expect(JSON.stringify(source)).toBe(snapshot)
  })

  it('keeps a running sub-agent as the only status while the response streams', async () => {
    const source: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '检查项目', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'a1', role: 'assistant', content: '已经确认入口，正在整理后续内容。', thinking: '不展示原始思考',
        state: 'streaming', createdAt: 1 }, widgets: [], showFooter: false }
    ]
    source[1]!.message.subAgents = [{ id: 'child-1', role: 'researcher', status: 'running', live: true }]
    const turn = projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, assistantId: 'a1' }) }))
    expect(html).toContain('已经确认入口，正在整理后续内容。')
    expect(html).not.toContain('process-tail-status')
    expect(html).not.toContain('正在回复')
    expect(html).not.toContain('不展示原始思考')
    expect(html).not.toContain('已完成思考')
  })

  it('keeps the working status while the response streams and clears it when the turn stops', async () => {
    const source: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '检查项目', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'a1', role: 'assistant', content: '正在整理检查结果。', state: 'streaming', createdAt: 1 },
        widgets: [], showFooter: false }
    ]
    const render = (turn: ConversationTurnProjection,
      options: { awaitingUser?: boolean; contextCompaction?: 'running' } = {}) =>
      renderToString(createSSRApp({ render: () => h(ConversationProcess, {
        turn, assistantId: 'a1', ...options
      }) }))

    const runningTurn = projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!
    const streaming = await render(runningTurn)
    expect(streaming).toContain('正在整理检查结果。')
    expect(streaming.match(/role="status"/g)).toHaveLength(1)
    expect(streaming).toContain('process-tail-status')
    expect(streaming).toMatch(/class="thinking-shimmer"[^>]*>正在回复/)
    expect(streaming).not.toContain('正在思考')

    const awaiting = await render(runningTurn, { awaitingUser: true })
    expect(awaiting).toContain('正在整理检查结果。')
    expect(awaiting).not.toContain('process-tail-status')
    expect(awaiting).not.toContain('正在回复')

    const compacting = await render(runningTurn, { contextCompaction: 'running' })
    expect(compacting).toContain('正在整理检查结果。')
    expect(compacting).not.toContain('process-tail-status')
    expect(compacting).not.toContain('正在回复')

    source[1]!.message.state = 'error'
    source[1]!.message.errorMessage = '连接中断'
    const failedTurn = projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!
    const failed = await render(failedTurn)
    expect(failed).toContain('连接中断')
    expect(failed).not.toContain('process-tail-status')
    expect(failed).not.toContain('正在回复')

    source[1]!.message.errorMessage = undefined
    const failedWithoutDetail = await render(projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!)
    expect(failedWithoutDetail).not.toContain('process-tail-status')
    expect(failedWithoutDetail).not.toContain('正在回复')

    source[1]!.message.state = 'done'
    const finishedTurn = projectConversationTurns(source)[0]!
    const finished = await render(finishedTurn)
    expect(finished).toContain('正在整理检查结果。')
    expect(finished).not.toContain('process-tail-status')
    expect(finished).not.toContain('正在回复')
  })

  it.each(['模型连接中断，正在重试 (1/3)', '正在压缩上下文'])('preserves the runtime phase as the single live status: %s', async (phase) => {
    const source: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '继续', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'a1', role: 'assistant', content: '', thinking: '**先检查项目**',
        state: 'thinking', createdAt: 1 }, widgets: [], showFooter: false }
    ]
    const turn = projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, assistantId: 'a1', phase }) }))
    expect(html).toContain(phase)
    expect(html.match(/role="status"/g)).toHaveLength(1)
    expect(html).not.toContain('thinking-shimmer')
    expect(html).not.toContain('先检查项目')
  })

  it('lets a running tool own its indicator and keeps errors reachable without a misleading tail status', async () => {
    const source: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '读取文件', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'a1', role: 'assistant', content: '', thinking: '检查内容', state: 'thinking', createdAt: 1,
        tools: [{ id: 'read', name: 'read_file', filePath: '/src/app.ts', state: 'running' }] }, widgets: [], showFooter: false }
    ]
    const activeTurn = projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!
    const activeHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: activeTurn, assistantId: 'a1' }) }))
    expect(activeHtml).toContain('正在读取')
    expect(activeHtml).not.toContain('process-tail-status')
    expect(activeHtml).not.toContain('正在回复')
    expect(activeHtml).not.toContain('thinking-shimmer')

    source[1]!.message.tools![0]!.state = 'error'
    source[1]!.message.errorMessage = '读取失败：访问被拒绝'
    const failedTurn = projectConversationTurns(source, { running: true, assistantId: 'a1' })[0]!
    const failedHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: failedTurn, assistantId: 'a1' }) }))
    expect(failedHtml).toContain('读取失败：访问被拒绝')
    expect(failedHtml).not.toContain('process-tail-status')
    expect(failedHtml).not.toContain('thinking-shimmer')
  })

  it('keeps one open work segment as active calls finish and join the completed tools', async () => {
    const messages = items().slice(0, 2).map(({ message }) => message)
    const commentary = messages[1]!
    commentary.tools = [
      { id: 'read', name: 'read_file', filePath: 'src/app.ts', state: 'done' },
      { id: 'search', name: 'grep', input: '{"pattern":"test"}', output: 'search result', state: 'running' },
      { id: 'shell', name: 'exec_command', input: '{"cmd":"pnpm test"}', state: 'running' }
    ]
    const { turns: [initial] } = buildConversationProjection(messages, { running: true, assistantId: commentary.id })
    const disclosures = new Set(['activity:message:step-1', 'tool:search'])
    const render = (turn: NonNullable<typeof initial>) => renderToString(createSSRApp({
      render: () => h(ConversationProcess, { turn, assistantId: commentary.id, activityDisclosures: disclosures })
    }))
    const active = await render(initial!)
    expect(active).not.toContain('process-title')
    expect(active.match(/<details class="tool-group"/g)).toHaveLength(1)
    expect(active).toContain('正在运行 pnpm test')
    const groupStart = active.indexOf('class="tool-group-items"')
    expect(groupStart).toBeGreaterThan(active.indexOf('只在展开时挂载的详细工作记录'))
    const rows = active.slice(groupStart)
    expect(rows).toContain('已读取')
    expect(rows).toContain('正在搜索')
    expect(rows).toContain('正在运行')
    expect(rows.indexOf('已读取')).toBeLessThan(rows.indexOf('正在搜索'))
    expect(rows.indexOf('正在搜索')).toBeLessThan(rows.indexOf('正在运行'))
    expect(active).not.toContain('process-tail-status')

    commentary.tools[1]!.state = 'error'
    const { turns: [updated] } = buildConversationProjection(messages, { running: true, assistantId: commentary.id })
    const failed = await render(updated!)
    expect(failed.match(/<details class="tool-group"/g)).toHaveLength(1)
    expect(failed).not.toContain('项失败')
    expect(failed).not.toContain('is-error')
    expect(failed).toContain('搜索失败')
    expect(failed).toContain('search result')

    commentary.tools[2]!.state = 'done'
    const { turns: [settled] } = buildConversationProjection(messages, { running: true, assistantId: commentary.id })
    const completed = await render(settled!)
    expect(completed.match(/<details class="tool-group"/g)).toHaveLength(1)
    expect(completed).toContain('读取并探索了 2 项')
    expect(completed).toContain('运行了 1 条命令')
    expect(completed).toContain('search result')
  })

  it('shows an unfinished operation after a turn stops without a tool result', async () => {
    const source = items().slice(0, 2)
    source[1]!.message.tools = [
      { id: 'pending', name: 'exec_command', input: '{"cmd":"pnpm test"}', state: 'running' }
    ]
    const turn = projectConversationTurns(source)[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, expanded: true }) }))
    expect(html).toContain('1 项未完成')
    expect(html).not.toContain('正在运行')
    expect(source[1]!.message.tools[0]!.state).toBe('running')
  })

  it('summarizes the visible approval request when several calls need approval', async () => {
    const source = items().slice(0, 2)
    source[1]!.message.tools = [
      { id: 'first', name: 'exec_command', input: '{"cmd":"first command"}', state: 'running' },
      { id: 'second', name: 'exec_command', input: '{"cmd":"second command"}', state: 'running' }
    ]
    const turn = projectConversationTurns(source, { running: true, assistantId: 'step-1' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, {
      turn, awaitingUser: true, approvalCallIds: new Set(['first', 'second']), activeApprovalCallId: 'first'
    }) }))
    expect(html).toContain('等待批准 first command')
    expect(html).not.toContain('second command')
    expect(html).not.toContain('process-tail-status')
  })

  it('coalesces consecutive tool-only steps and deduplicates repeated sub-agent wait polls when expanded', async () => {
    const polled: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '分析项目', createdAt: 0 }, widgets: [], showFooter: false },
      {
        message: {
          id: 'p1', role: 'assistant', content: '先阅读主要文件。', createdAt: 0,
          tools: [{ id: 'spawn-1', name: 'subagent', input: '{"action":"spawn","role":"researcher"}', output: '{"id":"child-1","role":"researcher","status":"running"}', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 'p2', role: 'assistant', content: '', createdAt: 0,
          tools: [{ id: 'read-1', name: 'read_file', filePath: '/a.ts', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 'p3', role: 'assistant', content: '', createdAt: 0,
          tools: [{ id: 'read-2', name: 'read_file', filePath: '/b.ts', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 'p4', role: 'assistant', content: '', createdAt: 0,
          tools: [{ id: 'wait-1', name: 'subagent', input: '{"action":"wait","id":"child-1"}', output: '{"id":"child-1","role":"researcher","status":"running"}', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 'p5', role: 'assistant', content: '', createdAt: 0,
          tools: [{ id: 'wait-2', name: 'subagent', input: '{"action":"wait","id":"child-1"}', output: '{"id":"child-1","role":"researcher","status":"completed"}', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 'p6', role: 'assistant', content: '', createdAt: 0,
          tools: [{ id: 'wait-3', name: 'subagent', input: '{"action":"wait","id":"child-1"}', output: '{"id":"child-1","role":"researcher","status":"running"}', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: { id: 'ans', role: 'assistant', content: '分析完成。', state: 'done', createdAt: 0 },
        widgets: [], showFooter: true
      }
    ]
    const turn = projectConversationTurns(polled)[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, expanded: true }) }))
    expect(html.match(/>读取并探索了 2 项<\/span>/g)).toHaveLength(1)
    expect(html.match(/1 个智能体 已完成/g)).toHaveLength(1)
    expect(html).not.toContain('研究员已启动')
    expect(html.match(/class="process-step"/g)).toHaveLength(3)
    expect(html).toContain('aria-label="重新生成"')
  })

  it('shows one quiet thinking line before the first token and between tool calls', async () => {
    const initialTtft: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '你好', createdAt: 0 }, widgets: [], showFooter: false },
      { message: { id: 'a1', role: 'assistant', content: '', thinking: '', state: 'thinking', thinkingActive: false, createdAt: 0 }, widgets: [], showFooter: false }
    ]
    const initialTurn = projectConversationTurns(initialTtft, { running: true, assistantId: 'a1' })[0]!
    const initialHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: initialTurn, assistantId: 'a1' }) }))
    expect(initialHtml.match(/>正在思考<\/span>/g)).toHaveLength(1)
    expect(initialHtml).toContain('thinking-shimmer')
    expect(initialHtml).not.toContain('lucide-loader-circle')

    const expandedTtft: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '继续', createdAt: 0 }, widgets: [], showFooter: false },
      {
        message: {
          id: 'p1', role: 'assistant', content: '', thinking: '先修改脚本', createdAt: 0,
          tools: [{ id: 'edit-1', name: 'edit_file', filePath: 'tmp/build.py', state: 'done' }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: { id: 'p2', role: 'assistant', content: '', thinking: '', state: 'thinking', thinkingActive: false, createdAt: 0 },
        widgets: [], showFooter: false
      }
    ]
    const expandedTurn = projectConversationTurns(expandedTtft, { running: true, assistantId: 'p2' })[0]!
    const expandedHtml = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: expandedTurn, assistantId: 'p2', expanded: true }) }))
    expect(expandedHtml).toContain('已编辑')
    expect(expandedHtml.match(/>正在思考<\/span>/g)).toHaveLength(1)
    expect(expandedHtml.indexOf('正在思考')).toBeGreaterThan(expandedHtml.indexOf('已编辑'))
    expect(expandedHtml).not.toContain('正在等待模型响应')

    const pausedHtml = await renderToString(createSSRApp({
      render: () => h(ConversationProcess, { turn: expandedTurn, assistantId: 'p2', awaitingUser: true })
    }))
    expect(pausedHtml).toContain('已编辑')
    expect(pausedHtml).not.toContain('process-tail-status')
  })

  it('shows preparing tool status below open commentary before tool_start arrives', async () => {
    const commentaryWithPreparing: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '继续', createdAt: 0 }, widgets: [], showFooter: false },
      {
        message: {
          id: 'a1',
          role: 'assistant',
          content: '好的，我换一种做法：改为手工用 HTML 排版。',
          thinking: '切换输出方案',
          state: 'streaming',
          preparingTool: 'edit_file',
          createdAt: 0
        },
        widgets: [],
        showFooter: true
      }
    ]
    const turn = projectConversationTurns(commentaryWithPreparing, { running: true, assistantId: 'a1' })[0]!
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn, assistantId: 'a1' }) }))
    expect(html).toContain('好的，我换一种做法')
    expect(html).toContain('正在准备编辑文件…')
  })

  it('keeps context compaction between the preceding tools and the next reply', async () => {
    const messages: ChatMessage[] = [
      { id: 'user', role: 'user', content: '核对原图。', createdAt: 0 },
      { id: 'earlier', role: 'assistant', content: '先检查项目。', createdAt: 1,
        tools: [{ id: 'command', state: 'done', name: 'exec_command', input: '{"cmd":"Get-Location"}' }] },
      { id: 'reply', role: 'assistant', content: '原图与项目一致。', createdAt: 2, state: 'streaming',
        contextCompacted: true }
    ]
    const { turns: [turn] } = buildConversationProjection(messages, { running: true, assistantId: 'reply' })
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, { turn: turn! }) }))
    const timeline = ['先检查项目。', 'Get-Location', '上下文已自动压缩', '原图与项目一致。']
    const positions = timeline.map((text) => html.indexOf(text))
    expect(positions[0]).toBeGreaterThanOrEqual(0)
    positions.slice(1).forEach((position, index) => expect(position).toBeGreaterThan(positions[index]!))
  })

  it('reopens uploads as attachments and keeps actual inspection and screenshot tool history', async () => {
    const timestamp = new Date(waveTime).toISOString()
    const messages = hydrateMessages({ id: 'saved', createdAt: timestamp, updatedAt: timestamp, messages: [
      { role: 'user', text: '核对原图。', images: [diagram] },
      { role: 'assistant', text: '', viewedImages: [{ id: diagram.id, name: diagram.name }] },
      { role: 'assistant', text: '', toolCalls: [
        { id: 'view', name: 'view_image', input: '{"path":"diagram.png"}' },
        { id: 'capture', name: 'capture_screen' }
      ] },
      { role: 'tool', text: 'Inspection result', toolCallId: 'view', toolName: 'view_image', toolSuccess: true },
      { role: 'tool', text: 'Screenshot result', toolCallId: 'capture', toolName: 'capture_screen', toolSuccess: true },
      { role: 'assistant', text: '核对完成。' }
    ] })
    const { turns: [turn], imageSources } = buildConversationProjection(messages)
    const activityDisclosures = new Set([`activity:${turn!.id}`, 'tool:view', 'tool:capture'])
    const html = await renderToString(createSSRApp({ render: () => h(ConversationProcess, {
      turn: turn!, imageSources, expanded: true, activityDisclosures
    }) }))
    expect(messages[1]).not.toHaveProperty('viewedImages')
    const attachment = html.match(/<button[^>]*class="image-attachment"[^>]*>([\s\S]*?)<\/button>/g) ?? []
    expect(attachment).toHaveLength(1)
    expect(attachment[0]).toContain('aria-label="预览 diagram.png"')
    expect(attachment[0]).toContain('src="data:image/png;base64,aGVsbG8="')
    expect(attachment[0]).not.toMatch(/>[^<]*(?:diagram\.png|图片)[^<]*</)
    expect(html).not.toMatch(/已查看\s+\d+\s+张图像/)
    expect(html).not.toContain('等待模型响应…')
    expect(html).toContain('已查看图像，已截图')
    expect(html).toContain('Inspection result')
    expect(html).toContain('Screenshot result')
  })

  it('renders context compaction as neutral system card and coalesces consecutive sub-agent launch steps', async () => {
    const compaction: ConversationProcessItem = {
      message: { id: 'sys-compact', role: 'user', content: '>>> [Context compaction] 总结\n已完成阶段性总结', createdAt: 0 },
      widgets: [],
      showFooter: false
    }
    const a1: SubAgentActivity = { id: 'sa-1', role: 'researcher', batchId: 'confirmed-batch', status: 'running', live: false }
    const a2: SubAgentActivity = { id: 'sa-2', role: 'researcher', batchId: 'confirmed-batch', status: 'running', live: false }
    const turnItems: ConversationProcessItem[] = [
      { message: { id: 'u1', role: 'user', content: '分析架构', createdAt: 0 }, widgets: [], showFooter: false },
      {
        message: {
          id: 's1', role: 'assistant', content: '', createdAt: 1,
          subAgents: [a1],
          subAgentEvents: [{ id: 'ev-1', agentId: 'sa-1', kind: 'started', agent: a1, createdAt: 1, contentOffset: 0 }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      {
        message: {
          id: 's2', role: 'assistant', content: '', createdAt: 2,
          subAgents: [a2],
          subAgentEvents: [{ id: 'ev-2', agentId: 'sa-2', kind: 'started', agent: a2, createdAt: 2, contentOffset: 0 }]
        },
        widgets: [], showFooter: false, isIntermediate: true
      },
      { message: { id: 'ans', role: 'assistant', content: '分析完毕', state: 'done', createdAt: 3 }, widgets: [], showFooter: true }
    ]

    const compactionHtml = await renderToString(createSSRApp({
      render: () => h(ConversationProcess, { turn: projectConversationTurns([compaction])[0]! })
    }))
    expect(compactionHtml).toContain('message-system')
    expect(compactionHtml).not.toContain('message-user')
    expect(compactionHtml).toContain('记忆压缩')

    const turnHtml = await renderToString(createSSRApp({
      render: () => h(ConversationProcess, { turn: projectConversationTurns(turnItems)[0]!, expanded: true })
    }))
    expect(turnHtml.match(/class="subagent-execution-group"/g)).toHaveLength(1)
    expect(turnHtml).toContain('2 个智能体')
  })

  it('supports shared read-only sub-agent mode with compact task disclosure and copy-only footer', async () => {
    const source = items()
    source[2]!.message.state = 'done'
    source[2]!.message.createdAt = 1_700_000_000_000
    const turn = projectConversationTurns(source)[0]!
    const html = await renderToString(createSSRApp({
      render: () => h(ConversationProcess, {
        turn,
        readOnly: true,
        compactTaskPrompt: true
      })
    }))

    expect(html).toContain('task-prompt-disclosure')
    expect(html).toContain('任务指令')
    expect(html).not.toContain('user-bubble')
    expect(html).not.toContain('编辑此消息')
    expect(html).toContain('已完成工作')
    expect(html).toContain('assistant-footer')
    expect(html).toContain('复制回答')
    expect(html).not.toContain('在此分叉新任务')
    expect(html).not.toContain('重新生成')
    expect(html).not.toContain('message-time')
  })
})
