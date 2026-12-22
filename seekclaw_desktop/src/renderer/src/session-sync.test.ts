import { ref } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  applySessionMode, invalidateThreadHistory, loadMessageHistoryImages, loadOlderThreadHistory, loadThreadHistoryDiffs,
  moveThreadWorkspace, readAllThreadHistory, refreshGlobalSessions, refreshProjectSessions, syncThreadSession
} from './session-sync'
import { getTaskDraft, saveTaskDraft, clearTaskDraft } from './composer-drafts'
import { inputKey } from './local-inputs'
import { sessionScope } from './app-helpers'
import { loadTurnDiff } from './conversation-diffs'
import { extractConversationTurns, groupConversationTimeline } from './components/conversation-turns'
import { readHistoryTool } from './history-details'
import type { RuntimeSessionHeader } from './app-helpers'
import type { ThreadItem } from './types'

afterEach(() => vi.unstubAllGlobals())

const saved = (id: string, parentSessionId?: string): RuntimeSessionHeader => ({
  id, title: id === 'user' ? '只读审查 Godot 渲染' : id,
  parentSessionId, createdAt: '2026-11-16T08:00:00Z', updatedAt: '2026-11-16T08:10:00Z'
})

describe('paged transcript synchronization', () => {
  const scope = { workspace: 'E:\\project' }
  const makeThread = (): ThreadItem => ({ id: 'thread', sessionId: 'session', title: '', updatedAt: 0, messages: [] })
  const response = (messages: unknown[], after: string, before: string | null = null,
    flags: { moreAfter?: boolean; reset?: boolean; earlierTurns?: unknown[] } = {}) => ({
    data: JSON.stringify({
      ...saved('session'), messages,
      history: { after, before, version: `v-${after}`, moreAfter: false, reset: false, ...flags }
    })
  })
  const prompt = (row: string, index: number) =>
    ({ role: 'user', text: row, historyMessageId: row, transcriptIndex: index })

  it('prepends older pages and appends deltas while keeping tool results joined and original offsets', async () => {
    const request = vi.fn()
      .mockResolvedValueOnce(response([prompt('new', 4), {
        role: 'assistant', text: '', transcriptIndex: 5, historyMessageId: 'call-row',
        toolCalls: [{ id: 'call', name: 'bash', input: '{}' }]
      }], 'end', 'older'))
      .mockResolvedValueOnce(response([prompt('old', 1)], 'old-end'))
      .mockResolvedValueOnce(response([{
        role: 'tool', text: 'finished', toolCallId: 'call', transcriptIndex: 6, historyMessageId: 'result'
      }], 'end2', null, { moreAfter: true }))
      .mockResolvedValueOnce(response([{ role: 'assistant', text: 'answer', transcriptIndex: 7, historyMessageId: 'answer-row' }], 'end3'))
      .mockResolvedValueOnce(response([], 'end3'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()

    expect(await syncThreadSession(thread, scope)).toBe(true)
    expect(thread.historyHasOlder).toBe(true)
    expect(await loadOlderThreadHistory(thread, scope)).toBe(true)
    expect(thread.historyHasOlder).toBe(false)
    expect(await syncThreadSession(thread, scope)).toBe(true)
    expect(await syncThreadSession(thread, scope)).toBe(true)
    expect(request.mock.calls.map(([, args]) => args.history)).toEqual([
      { limit: 64, includeTimeline: true }, { limit: 64, before: 'older', version: 'v-end', includeTimeline: true },
      { limit: 64, after: 'end', version: 'v-end', includeTimeline: true },
      { limit: 64, after: 'end2', version: 'v-end2', includeTimeline: true },
      { limit: 64, after: 'end3', version: 'v-end3', includeTimeline: true }
    ])
    expect(thread.messages.map(message => message.transcriptIndex)).toEqual([1, 4, 5, 7])
    expect(thread.messages[2]?.tools?.[0]).toMatchObject({ output: 'finished', state: 'done' })
  })

  it('shows all timeline markers from the first page and keeps their identity across appends and prepends', async () => {
    const earlier = Array.from({ length: 10 }, (_, i) => ({ ...prompt('prompt-' + i, i), timestamp: 5000 + i }))
    const request = vi.fn()
      .mockResolvedValueOnce(response([prompt('latest', 10)], 'end', 'older', { earlierTurns: earlier }))
      .mockResolvedValueOnce(response([prompt('extra', 11)], 'appended'))
      .mockResolvedValueOnce(response(earlier.slice(5), 'middle', 'first'))
      .mockResolvedValueOnce(response(earlier.slice(0, 5), 'first'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    const turns = () => extractConversationTurns(thread.messages, thread.earlierTurns)
    await syncThreadSession(thread, scope)
    expect(thread.messages).toHaveLength(1)
    expect(groupConversationTimeline(turns()).map(marker => marker.range)).toEqual(['第 1–10 轮', '第 11 轮'])
    expect(turns()[0]).toMatchObject({ userText: 'prompt-0', timestamp: 5000 })
    expect(request).toHaveBeenCalledTimes(1)
    const initial = turns()
    await syncThreadSession(thread, scope)
    expect(turns()).toHaveLength(12)
    expect(turns().slice(0, 11)).toEqual(initial)
    await loadOlderThreadHistory(thread, scope)
    expect(thread.earlierTurns).toHaveLength(5)
    expect(turns().slice(0, 11)).toEqual(initial)
    await loadOlderThreadHistory(thread, scope)
    expect(thread.earlierTurns).toBeUndefined()
    expect(turns().slice(0, 11)).toEqual(initial)
  })

  it('filters internal prompts and replaces previews on reset or invalidation', async () => {
    const request = vi.fn()
      .mockResolvedValueOnce(response([{ role: 'assistant', text: 'continued', transcriptIndex: 4 }], 'end', 'older', {
        earlierTurns: [
          { ...prompt('image', 0), text: '', hasImages: true },
          { ...prompt('file', 1), text: '', hasFiles: true },
          prompt('>>> [Context compaction] summary', 2), prompt('System: [Memory Recall] hidden', 3)
        ]
      }))
      .mockResolvedValueOnce(response([prompt('last', 1)], 'new', 'new-first', {
        reset: true, earlierTurns: [prompt('replacement', 0)]
      }))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    await syncThreadSession(thread, scope)
    expect(thread.earlierTurns?.map(turn => turn.userText)).toEqual(['[图片]', '[文件]'])
    await syncThreadSession(thread, scope)
    expect(thread.earlierTurns?.map(turn => turn.userText)).toEqual(['replacement'])
    invalidateThreadHistory(thread)
    expect(thread.earlierTurns).toBeUndefined()
  })

  it('loads a leading tool result and its diff before merging it into the call from an older page', async () => {
    const patch = '--- a/demo.ts\n+++ b/demo.ts\n@@ -1 +1 @@\n-old\n+new'
    const request = vi.fn()
      .mockResolvedValueOnce(response([{
        role: 'tool', text: 'preview', historyMessageId: 'result', transcriptIndex: 2,
        toolCallId: 'call', toolFilePath: 'demo.ts', historyToolResult: true, historyToolDiff: true,
        toolAddedLines: 1, toolRemovedLines: 1
      }, { role: 'assistant', text: 'answer', historyMessageId: 'answer', transcriptIndex: 3 }], 'tail', 'older'))
      .mockResolvedValueOnce({ data: JSON.stringify({ output: 'complete' }) })
      .mockResolvedValueOnce({ data: JSON.stringify({ diff: patch }) })
      .mockResolvedValueOnce(response([prompt('prompt', 0), {
        role: 'assistant', text: '', historyMessageId: 'call-row', transcriptIndex: 1,
        toolCalls: [{ id: 'call', name: 'edit_file', input: '{}' }]
      }], 'older-end'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()

    expect(await syncThreadSession(thread, scope)).toBe(true)
    const tool = thread.messages[0]?.tools?.[0]
    expect(tool).toMatchObject({ callId: 'call', output: 'preview', addedLines: 1, removedLines: 1 })
    expect(await readHistoryTool(tool!)).toMatchObject({ output: 'complete', diff: patch })
    const answerId = thread.messages[1]?.id

    expect(await loadOlderThreadHistory(thread, scope)).toBe(true)
    expect(thread.messages.map(message => message.historyMessageId)).toEqual(['prompt', 'call-row', 'answer'])
    expect(thread.messages.at(-1)?.id).toBe(answerId)
    const tools = thread.messages.flatMap(message => message.tools ?? [])
    expect(tools).toHaveLength(1)
    expect(await readHistoryTool(tools[0]!)).toMatchObject({ name: 'edit_file', input: '{}', output: 'complete', diff: patch })
    expect(request).toHaveBeenCalledTimes(4)
  })

  it('loads only the requested bodies and deduplicates reads until the transcript is reset', async () => {
    const image = { id: 'duplicate', name: 'image.png', data: '', mediaType: 'image/png', sizeBytes: 1, historyImageIndex: 0 }
    const patch = '--- a/demo.ts\n+++ b/demo.ts\n@@ -1 +1 @@\n-old\n+new'
    const request = vi.fn()
      .mockResolvedValueOnce(response([
        { ...prompt('image-row', 1), images: [image] },
        {
          role: 'assistant', text: '', transcriptIndex: 2, historyMessageId: 'call-row',
          toolCalls: [{ id: 'call', name: 'edit', historyInputIndex: 0 }]
        },
        {
          role: 'tool', text: 'preview', toolCallId: 'call', transcriptIndex: 3, historyMessageId: 'result-row',
          toolFilePath: 'demo.ts', historyToolResult: true, historyToolDiff: true, toolAddedLines: 1, toolRemovedLines: 1
        }
      ], 'end'))
      .mockResolvedValueOnce({ data: '{"data":"Zg=="}' })
      .mockResolvedValueOnce({ data: JSON.stringify({ diff: patch }) })
      .mockResolvedValueOnce({ data: '{"input":"[]"}' })
      .mockResolvedValueOnce({ data: '{"output":"complete","structuredContent":{"value":7}}' })
      .mockResolvedValueOnce(response([prompt('replacement', 0)], 'replacement', null, { reset: true }))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    await syncThreadSession(thread, scope)
    expect(request).toHaveBeenCalledTimes(1)
    const message = thread.messages[0]!
    const tool = thread.messages[1]!.tools![0]!
    const images = await Promise.all([loadMessageHistoryImages(message), loadMessageHistoryImages(message)])
    expect(images.map(row => row[0]?.data)).toEqual(['Zg==', 'Zg=='])
    expect(request.mock.calls[1]).toEqual(['session.history.detail', {
      ...scope, id: 'session', messageId: 'image-row', kind: 'image', index: 0
    }])
    expect(await loadThreadHistoryDiffs(thread, message)).toEqual([{ filePath: 'demo.ts', diff: patch }])
    expect((await loadTurnDiff([tool]))?.rawDiff).toBe(patch)
    expect(request).toHaveBeenCalledTimes(3)
    expect(await readHistoryTool(tool)).toMatchObject({ input: '[]', output: 'complete', diff: patch, structuredContent: { value: 7 } })
    await syncThreadSession(thread, scope)
    expect(thread.messages.map(message => message.content)).toEqual(['replacement'])
    await expect(loadMessageHistoryImages(message)).rejects.toThrow('会话历史已更新')
    expect(request).toHaveBeenCalledTimes(6)
  })

  it('does not apply a slow page or body after explicit invalidation', async () => {
    let finishPage!: (value: { data: string }) => void
    let finishImage!: (value: { data: string }) => void
    const request = vi.fn()
      .mockResolvedValueOnce(response([{
        ...prompt('image-row', 3),
        images: [{ id: 'image', name: 'a', mediaType: 'image/png', data: '', sizeBytes: 1, historyImageIndex: 0 }]
      }], 'end', 'earlier'))
      .mockImplementationOnce(() => new Promise(resolve => { finishPage = resolve }))
      .mockImplementationOnce(() => new Promise(resolve => { finishImage = resolve }))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    await syncThreadSession(thread, scope)
    const older = loadOlderThreadHistory(thread, scope)
    const image = loadMessageHistoryImages(thread.messages[0]!)
    invalidateThreadHistory(thread)
    finishPage(response([prompt('old', 1)], 'old'))
    finishImage({ data: '{"data":"Zg=="}' })
    expect(await older).toBe(false)
    await expect(image).rejects.toThrow('会话历史已更新')
    expect(thread.messages.map(message => message.content)).toEqual(['image-row'])
  })

  it('copies earlier pages without modifying the visible conversation', async () => {
    const request = vi.fn()
      .mockResolvedValueOnce(response([prompt('latest', 1)], 'tail', 'earlier'))
      .mockResolvedValueOnce(response([prompt('first', 0)], 'first'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    expect((await readAllThreadHistory(thread, scope)).map(message => message.content)).toEqual(['first', 'latest'])
    expect(thread.messages).toEqual([])
  })

  it('copies a running transcript from its cached cursor with the original live tail', async () => {
    let finishPage!: (value: { data: string }) => void
    const request = vi.fn()
      .mockResolvedValueOnce(response([{ ...prompt('saved-repeat', 2), text: 'repeat' }], 'tail', 'earlier'))
      .mockImplementationOnce(() => new Promise(resolve => { finishPage = resolve }))
      .mockResolvedValueOnce(response([prompt('first', 0)], 'first'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    expect(await syncThreadSession(thread, scope)).toBe(true)
    thread.running = true
    thread.activeTurnStartId = 'live-user'
    thread.messages.push(
      { id: 'live-user', role: 'user', content: 'repeat', createdAt: 10 },
      { id: 'live-answer', role: 'assistant', content: 'partial', state: 'streaming', createdAt: 11 }
    )
    const copying = readAllThreadHistory(thread, scope)
    thread.messages[2]!.content = 'continued streaming'
    finishPage(response([prompt('middle', 1)], 'middle-end', 'first-page'))

    const copied = await copying
    expect(copied.map(message => message.content)).toEqual(['first', 'middle', 'repeat', 'repeat', 'partial'])
    expect(copied.map(message => message.historyMessageId)).toEqual(['first', 'middle', 'saved-repeat', undefined, undefined])
    expect(request.mock.calls.map(([, args]) => args.history)).toEqual([
      { limit: 64, includeTimeline: true }, { limit: 64, before: 'earlier', version: 'v-tail' },
      { limit: 64, before: 'first-page', version: 'v-tail' }
    ])
    expect(thread.messages.map(message => message.content)).toEqual(['repeat', 'repeat', 'continued streaming'])
    expect(thread.historyHasOlder).toBe(true)
  })

  it('copies up to the retained row count after truncation even when the new turn is already being saved', async () => {
    const request = vi.fn()
      .mockResolvedValueOnce(response([prompt('old-turn', 2)], 'tail', 'earlier'))
      .mockResolvedValueOnce(response([prompt('persisted-live-user', 2), {
        role: 'assistant', text: 'persisted partial', historyMessageId: 'persisted-live-answer', transcriptIndex: 3
      }], 'new-tail', 'retained-page'))
      .mockResolvedValueOnce(response([prompt('first', 0), prompt('second', 1)], 'second'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const thread = makeThread()
    expect(await syncThreadSession(thread, scope)).toBe(true)
    invalidateThreadHistory(thread, 2)
    thread.running = true
    thread.activeTurnStartId = 'live-user'
    thread.messages = [
      { id: 'live-user', role: 'user', content: 'persisted-live-user', createdAt: 10 },
      { id: 'live-answer', role: 'assistant', content: 'streaming partial', state: 'streaming', createdAt: 11 }
    ]

    expect((await readAllThreadHistory(thread, scope)).map(message => message.content)).toEqual([
      'first', 'second', 'persisted-live-user', 'streaming partial'
    ])
    expect(thread.messages.map(message => message.id)).toEqual(['live-user', 'live-answer'])
  })
})

describe('sidebar session synchronization', () => {
  it('moves the draft and disregards a stale list and stale history from the previous workspace', async () => {
    const oldList = Promise.withResolvers<{ data: string }>()
    const oldHistory = Promise.withResolvers<{ data: string }>()
    const request = vi.fn().mockReturnValueOnce(oldList.promise).mockReturnValueOnce(oldHistory.promise)
      .mockResolvedValueOnce({ data: 'moving' }).mockResolvedValueOnce({ data: '[]' })
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const threads = ref<ThreadItem[]>([{ id: 'live', sessionId: 'moving', title: 'Before', updatedAt: 1, messages: [] }])
    const context = { threads, daemonState: ref({ connected: true, endpoint: 'test' }) }
    const thread = threads.value[0]!
    const project = { id: 'project', path: 'E:/repo', name: 'Repo' }
    const originalKey = inputKey(thread)
    saveTaskDraft(originalKey, 'unfinished draft', [], [])
    const listing = refreshGlobalSessions(context)
    const history = syncThreadSession(thread, { global: true })
    await moveThreadWorkspace(context, thread, undefined, project)
    expect(request).toHaveBeenCalledWith('session.move', { id: 'moving', global: true, targetProjectId: 'project' })
    oldList.resolve({ data: JSON.stringify([saved('moving')]) })
    oldHistory.resolve({ data: JSON.stringify({ ...saved('moving'), messages: [], executionWorkspace: 'old' }) })
    await listing
    expect(await history).toBe(false)
    expect(threads.value).toHaveLength(1)
    expect(thread.executionWorkspace).toBe(project.path)
    expect(sessionScope(thread, project)).toEqual({ workspace: project.path })
    expect(getTaskDraft(originalKey)).toBeUndefined()
    expect(getTaskDraft(inputKey(thread))?.value).toBe('unfinished draft')
    clearTaskDraft(inputKey(thread))
  })

  it('keeps failed and busy moves in their source and unbinds only on success', async () => {
    const request = vi.fn().mockRejectedValueOnce(new Error('busy')).mockResolvedValue({ data: 'moving' })
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const project = { id: 'p', name: 'P', path: 'E:/repo' }
    const threads = ref<ThreadItem[]>([{ id: 'live', sessionId: 'moving', title: '', updatedAt: 1,
      projectId: 'p', executionWorkspace: project.path, running: true, messages: [] }])
    const context = { threads, daemonState: ref({ connected: true, endpoint: 'test' }) }
    const thread = threads.value[0]!
    expect(() => moveThreadWorkspace(context, thread, project)).toThrow()
    expect(request).not.toHaveBeenCalled()
    thread.running = false
    await expect(moveThreadWorkspace(context, thread, project)).rejects.toThrow('busy')
    expect(thread.projectId).toBe('p')
    expect(thread.executionWorkspace).toBe(project.path)
    await moveThreadWorkspace(context, thread, project)
    expect(request).toHaveBeenLastCalledWith('session.move', { id: 'moving', workspace: project.path, targetGlobal: true })
    expect(thread.executionWorkspace).toBeUndefined()
    expect(sessionScope(thread)).toEqual({ global: true })
  })

  it('refreshes remote modes without applying an earlier list over a local change', async () => {
    const list = (approvalMode: string) => ({ data: JSON.stringify([{ ...saved('first'), approvalMode }]) })
    const delayed = Promise.withResolvers<ReturnType<typeof list>>()
    const request = vi.fn().mockResolvedValueOnce(list('full')).mockReturnValueOnce(delayed.promise)
      .mockResolvedValueOnce(list('manual'))
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const threads = ref<ThreadItem[]>([])
    const context = { threads, daemonState: ref({ connected: true, endpoint: 'test' }) }
    await refreshGlobalSessions(context)
    const older = refreshGlobalSessions(context)
    applySessionMode(threads.value[0]!, 'readonly')
    delayed.resolve(list('full'))
    await older
    expect(threads.value[0]!.approvalMode).toBe('readonly')
    await refreshGlobalSessions(context)
    expect(threads.value[0]!.approvalMode).toBe('manual')
  })

  it('keeps each session’s model independent when another session changes models', async () => {
    const request = vi.fn()
      .mockResolvedValueOnce({ data: JSON.stringify([
        { ...saved('first'), modelRef: 'provider/one' },
        { ...saved('second'), modelRef: 'provider/two' }
      ]) })
      .mockResolvedValueOnce({ data: JSON.stringify([
        { ...saved('first'), modelRef: 'provider/one' },
        { ...saved('second'), modelRef: 'provider/three' }
      ]) })
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const threads = ref<ThreadItem[]>([])
    const context = { threads, daemonState: ref({ connected: true, endpoint: 'test' }) }
    await refreshGlobalSessions(context)
    expect(threads.value.map((thread) => thread.modelRef)).toEqual(['provider/one', 'provider/two'])
    await refreshGlobalSessions(context)
    expect(threads.value.map((thread) => thread.modelRef)).toEqual(['provider/one', 'provider/three'])
  })

  it('filters internal project sessions and removes child rows cached by older versions without title guessing', async () => {
    const request = vi.fn().mockResolvedValue({ data: JSON.stringify([saved('user'), saved('scheduled'), saved('child', 'user')]) })
    vi.stubGlobal('window', { seekclaw: { daemon: { request } } })
    const threads = ref<ThreadItem[]>([
      { id: 'old-child', sessionId: 'child', projectId: 'project', title: 'Child', messages: [], updatedAt: 0 },
      { id: 'old-record-child', sessionId: 'legacy-child', projectId: 'project', title: 'Legacy child', messages: [], updatedAt: 0 },
      { id: 'draft', projectId: 'project', title: 'Unsaved', messages: [], updatedAt: 0 },
      { id: 'other', sessionId: 'other', projectId: 'other-project', title: 'Other', messages: [], updatedAt: 0 }
    ])
    await refreshProjectSessions({ threads, daemonState: ref({ connected: true, endpoint: 'test' }) }, { id: 'project', name: 'Project', path: 'E:\\project' })
    expect(threads.value.map((thread) => thread.id)).not.toContain('old-child')
    expect(threads.value.map((thread) => thread.id)).not.toContain('old-record-child')
    expect(threads.value.map((thread) => thread.sessionId)).toContain('user')
    expect(threads.value.map((thread) => thread.sessionId)).toContain('scheduled')
    expect(threads.value.map((thread) => thread.id)).toContain('draft')
    expect(threads.value.map((thread) => thread.id)).toContain('other')
  })

  it('applies the same ownership rule to global sessions and leaves project threads intact', async () => {
    vi.stubGlobal('window', { seekclaw: { daemon: { request: vi.fn().mockResolvedValue({ data: JSON.stringify([saved('user'), saved('child', 'user')]) }) } } })
    const threads = ref<ThreadItem[]>([
      { id: 'old-child', sessionId: 'child', title: 'Child', messages: [], updatedAt: 0 },
      { id: 'old-legacy', sessionId: 'legacy-child', title: 'Legacy child', messages: [], updatedAt: 0 },
      { id: 'project', sessionId: 'project-session', projectId: 'project', title: 'Project', messages: [], updatedAt: 0 }
    ])
    await refreshGlobalSessions({ threads, daemonState: ref({ connected: true, endpoint: 'test' }) })
    expect(threads.value.map((thread) => thread.sessionId)).toEqual(['project-session', 'user'])
  })
})
