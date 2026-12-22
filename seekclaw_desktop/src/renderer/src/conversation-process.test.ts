import { describe, expect, it } from 'vitest'
import {
  buildConversationProjection,
  collectMessageImageSources,
  projectConversationTurns,
  summarizeConversationProcess,
  type ConversationProcessItem
} from './conversation-process'
import type { ChatMessage, ConversationWidget, ToolActivity } from './types'

function item(id: string, role: ChatMessage['role'], content = '', extra: Partial<ChatMessage> = {}): ConversationProcessItem {
  return { message: { id, role, content, createdAt: 0, ...extra }, widgets: [], showFooter: role === 'assistant' }
}
function tool(id: string, state: ToolActivity['state'] = 'done'): ToolActivity {
  return { id, name: 'read_file', detail: `${id}.ts`, state }
}

describe('conversation process projection', () => {
  it('collapses assistant history per user turn and leaves the final answer and all metadata intact', () => {
    const user = item('u1', 'user', 'Review this project')
    const read = item('a1', 'assistant', 'Inspecting files', { tools: [tool('read')] })
    const answer = item('a2', 'assistant', 'The review is complete.')
    answer.widgets = [{ version: 1, kind: 'artifact', id: 'artifact:report', title: 'Report', path: '/report.html', mediaType: 'text/html' }]
    const secondUser = item('u2', 'user', 'Explain the result')
    const secondAnswer = item('a3', 'assistant', 'Here is why.')
    const source = [user, read, answer, secondUser, secondAnswer]
    const turns = projectConversationTurns(source)

    expect(turns).toHaveLength(2)
    expect(turns[0]).toMatchObject({ id: 'turn:u1', user, process: [read], response: answer, running: false })
    expect(turns[1]).toMatchObject({ id: 'turn:u2', user: secondUser, process: [], response: secondAnswer })
    expect(turns[0]?.response).toBe(answer)
    expect(turns[0]?.response?.widgets).toBe(answer.widgets)
    expect(turns.flatMap((turn) => [turn.user, ...turn.process, turn.response].filter(Boolean))).toEqual(source)
  })

  it('keeps a stable turn id while a tool step becomes history and the answer streams', () => {
    const user = item('u1', 'user')
    const active = item('a1', 'assistant', 'Reading the source', { tools: [tool('read', 'running')], state: 'streaming' })
    const initial = projectConversationTurns([user, active], { running: true, assistantId: 'a1' })[0]!
    expect(initial.process).toEqual([active])
    expect(initial.response).toBeNull()
    expect(initial.running).toBe(true)

    const finished = item('a1', 'assistant', 'Reading the source', { tools: [tool('read')], state: 'done' })
    const betweenCalls = projectConversationTurns([user, finished], { running: true, assistantId: 'a1' })[0]!
    expect(betweenCalls.process).toEqual([finished])
    expect(betweenCalls.response).toBeNull()

    const answer = item('a2', 'assistant', 'The first finding is', { state: 'streaming' })
    const next = projectConversationTurns([user, finished, answer], { running: true, assistantId: 'a2' })[0]!
    expect(next.id).toBe(initial.id)
    expect(next.process).toEqual([finished])
    expect(next.response).toBe(answer)
  })

  it('keeps live steering messages and later assistant output in the original turn', () => {
    const user = item('u1', 'user', 'Inspect the project')
    const earlierOutput = item('a1', 'assistant', 'I found the relevant files.', { state: 'done' })
    const guidance = item('steer-1', 'user', 'Also check the tests')
    const active = item('a2', 'assistant', '', { state: 'thinking' })
    const source = [user, earlierOutput, guidance, active]

    const waiting = projectConversationTurns(source, {
      running: true, assistantId: active.message.id, activeTurnStartId: user.message.id
    })
    expect(waiting).toHaveLength(1)
    expect(waiting[0]).toMatchObject({
      id: 'turn:u1', running: true, user,
      process: [earlierOutput, guidance, active], response: null
    })

    active.message.content = 'I am checking the tests now.'
    active.message.state = 'streaming'
    const resumed = projectConversationTurns(source, {
      running: true, assistantId: active.message.id, activeTurnStartId: user.message.id
    })
    expect(resumed).toHaveLength(1)
    expect(resumed[0]?.process).toEqual([earlierOutput, guidance])
    expect(resumed[0]?.response).toBe(active)
  })

  it('shows a growing answer while retaining tool-only or thinking tails in process', () => {
    const user = item('u1', 'user')
    const answer = item('a1', 'assistant', 'Result', { state: 'streaming' })
    expect(projectConversationTurns([user, answer], { running: true, assistantId: 'a1' })[0]?.response).toBe(answer)
    const thinking = item('a2', 'assistant', '', { thinking: 'Working through this', state: 'thinking' })
    expect(projectConversationTurns([user, thinking], { running: true })[0]?.process).toEqual([thinking])
    const toolOnly = item('a3', 'assistant', '', { tools: [tool('read')] })
    expect(projectConversationTurns([user, toolOnly])[0]?.response).toBeNull()
  })

  it('keeps errors and result cards outside history even when no final text was returned', () => {
    const failed = item('a1', 'assistant', '', { errorMessage: 'Provider disconnected', tools: [tool('read', 'error')] })
    const result = item('a2', 'assistant', 'Saving the report', { finishReason: 'tool_calls', tools: [tool('save')] })
    const widget: ConversationWidget = { version: 1, kind: 'artifact', id: 'artifact:report', title: 'Report', path: '/report.txt', mediaType: 'text/plain' }
    result.widgets = [widget]
    expect(projectConversationTurns([failed])[0]).toMatchObject({ user: null, process: [], response: failed, missingFinalReply: false })
    expect(projectConversationTurns([result])[0]).toMatchObject({
      response: null, missingFinalReply: true, resultWidgets: [widget], process: [{ message: result.message, widgets: [] }]
    })
    expect(result.widgets).toEqual([widget])
  })

  it('keeps a saved reply visible when an empty tail carries its result cards', () => {
    const report: ConversationWidget = { version: 1, kind: 'artifact', id: 'artifact:report', title: 'Report', path: '/report.txt', mediaType: 'text/plain' }
    const answer: ChatMessage = { id: 'answer', role: 'assistant', content: 'Here is the result.', finishReason: 'stop', createdAt: 2 }
    const { turns: [turn] } = buildConversationProjection([
      { id: 'user', role: 'user', content: 'Prepare a report', createdAt: 0 },
      { id: 'work', role: 'assistant', content: '', tools: [{ ...tool('save'), widgets: [report] }], createdAt: 1 },
      answer,
      { id: 'empty', role: 'assistant', content: '', createdAt: 3 }
    ])
    expect(turn).toMatchObject({
      response: { message: answer, isIntermediate: false, showFooter: true },
      missingFinalReply: false, resultWidgets: [report]
    })
    expect(turn?.process.every(step => step.widgets.length === 0)).toBe(true)
  })

  it('marks only the owning turn as running and tolerates user-only and empty histories', () => {
    const turns = projectConversationTurns([item('u1', 'user'), item('a1', 'assistant', 'Done'), item('u2', 'user'), item('a2', 'assistant')], { running: true, assistantId: 'a2' })
    expect(turns.map((turn) => turn.running)).toEqual([false, true])
    expect(projectConversationTurns([item('u3', 'user')])[0]).toMatchObject({ process: [], response: null })
    expect(projectConversationTurns([])).toEqual([])
  })

  it('does not mark the previous answer as running before the new assistant placeholder is created', () => {
    const turns = projectConversationTurns([
      item('u1', 'user'), item('a1', 'assistant', 'Previous answer'), item('u2', 'user', 'Next request')
    ], { running: true, assistantId: 'a1' })
    expect(turns.map((turn) => turn.running)).toEqual([false, true])
    expect(turns[0]?.response?.message.id).toBe('a1')
    expect(turns[1]?.process).toEqual([])
  })

  it('summarizes completed and active operations without mutating the source', () => {
    const source = [item('a1', 'assistant', '', { tools: [tool('read'), tool('failed', 'error')] }), item('a2', 'assistant', '', { tools: [tool('active', 'running')] })]
    const summary = summarizeConversationProcess(source)
    expect(summary).toMatchObject({ stepCount: 2, toolCount: 3, errorCount: 1 })
    expect(summary.activeTool).toBe(source[1]?.message.tools?.[0])
    expect(summary.latestMessage).toBe(source[1]?.message)
    expect(source[0]?.message.tools).toHaveLength(2)
  })

  it('keeps the pre-verification answer visible when a repair round only investigated the failure', () => {
    const user = item('u1', 'user', '继续')
    const draft = item('a1', 'assistant', '已重做完成')
    const verifyPrompt = item('u-verify', 'user', 'The automatic verification step reported errors:\nCommand: dotnet build')
    const directivePrompt = item('u-dir', 'user', '>>> [System Directive: 本回合已达上限]')
    const delegatedContext = item('u-context', 'user', '>>> [Delegated context]\nSelected parent background')
    const afterVerify = item('a2', 'assistant', '结论：构建失败是因为锁文件。')
    const turns = projectConversationTurns([delegatedContext, user, draft, verifyPrompt, directivePrompt, afterVerify])

    expect(turns).toHaveLength(1)
    expect(turns[0]?.user).toBe(user)
    expect(turns[0]?.response?.message.id).toBe('a1')
    expect(turns[0]?.process.map(entry => entry.message.id)).toEqual(['a2'])
    expect(turns[0]?.process[0]?.afterVerification).toBe(true)
  })

  it('shows the post-verification answer when the repair round edited files', () => {
    const user = item('u1', 'user', '继续')
    const draft = item('a1', 'assistant', '已重做完成')
    const verifyPrompt = item('u-verify', 'user', 'The automatic verification step reported errors:\nCommand: dotnet build')
    const repaired = item('a2', 'assistant', '已修复构建错误', {
      tools: [{ id: 'edit', name: 'edit_file', detail: 'src/app.ts', state: 'done' }]
    })
    const turns = projectConversationTurns([user, draft, verifyPrompt, repaired])

    expect(turns[0]?.response?.message.id).toBe('a2')
    expect(turns[0]?.process.map(entry => entry.message.id)).toEqual(['a1'])
  })

  it('preserves the pre-verification answer after hydration without file edits', () => {
    const messages: ChatMessage[] = [
      { id: 'u1', role: 'user', content: '检查项目', createdAt: 1 },
      { id: 'a1', role: 'assistant', content: '项目核心信息', finishReason: 'stop', createdAt: 2 },
      { id: 'u-verify', role: 'user', content: 'The automatic verification step reported errors:\nCommand: dotnet build', createdAt: 3 },
      { id: 'a2', role: 'assistant', content: '我无法复现构建失败', finishReason: 'stop', createdAt: 4 }
    ]
    const { turns: [turn] } = buildConversationProjection(messages)
    expect(turn?.response?.message.id).toBe('a1')
    expect(turn?.process.map(entry => entry.message.id)).toEqual(['a2'])
  })

  it('builds identical unified projection and image sources for main and child threads', () => {
    const messages = [
      {
        id: 'u1', role: 'user' as const, content: 'Inspect image and repo', createdAt: 10,
        images: [{ id: 'img-1', name: 'chart.png', mediaType: 'image/png', data: 'AQID', sizeBytes: 3 }]
      },
      {
        id: 'a1', role: 'assistant' as const, content: 'Checking workspace...', createdAt: 11,
        tools: [{ id: 't1', name: 'read_file', filePath: 'README.md', state: 'done' as const }]
      },
      {
        id: 'a2', role: 'assistant' as const, content: 'Everything checks out.', createdAt: 12, state: 'done' as const
      }
    ]
    expect(collectMessageImageSources(messages)).toEqual({
      'img-1': 'data:image/png;base64,AQID'
    })
    const projection = buildConversationProjection(messages, { running: false })
    expect(projection.items.map((entry) => [entry.message.id, entry.isIntermediate, entry.showFooter])).toEqual([
      ['u1', false, false],
      ['a1', true, false],
      ['a2', false, true]
    ])
    expect(projection.turns).toHaveLength(1)
    expect(projection.turns[0]?.process.map((p) => p.message.id)).toEqual(['a1'])
    expect(projection.turns[0]?.response?.message.id).toBe('a2')
  })

  it('renders a scheduled run as its own assistant-only turn without showing the trigger prompt', () => {
    const user = item('u1', 'user', 'Check the build').message
    const answer = item('a1', 'assistant', 'The build is green.').message
    const trigger = item('s1', 'user', '>>> [Scheduled run: task-1 · 巡检]\nCheck again\n\n[Scheduled run: task-1. ...]').message
    const work = item('a2', 'assistant', '', { tools: [tool('read')] }).message
    const scheduled = item('a3', 'assistant', 'Build recovered.').message

    const projection = buildConversationProjection([user, answer, trigger, work, scheduled])

    expect(projection.turns).toHaveLength(2)
    expect(projection.turns[0]).toMatchObject({ id: 'turn:u1', process: [] })
    expect(projection.turns[0]?.response?.message.id).toBe('a1')
    expect(projection.turns[1]).toMatchObject({ id: 'turn:s1', user: null, running: false, missingFinalReply: false })
    expect(projection.turns[1]?.process.map((entry) => entry.message.id)).toEqual(['a2'])
    expect(projection.turns[1]?.response?.message.id).toBe('a3')
    expect(projection.turns[1]?.response?.showFooter).toBe(true)
  })
})
