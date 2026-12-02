import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import ConversationProcess from './components/ConversationProcess.vue'
import { projectConversationItems, projectConversationTurns } from './conversation-process'
import type { ChatMessage, ThreadItem } from './types'
import { adjacentSearchIndex, searchMessages, searchTasks } from './workspace-search'

function task(id: string, patch: Partial<ThreadItem> = {}): ThreadItem {
  return { id, title: `Example ${id}`, sessionId: id, updatedAt: 1, messages: [], ...patch }
}

function message(id: string, role: ChatMessage['role'], content: string, patch: Partial<ChatMessage> = {}): ChatMessage {
  return { id, role, content, createdAt: 1, ...patch }
}

describe('desktop workspace search', () => {
  it('searches task titles across projects and standalone tasks with no drafts or archived tasks', () => {
    const projects = [{ id: 'p', name: 'SeekClaw', path: 'E:/SeekClaw' }]
    const results = searchTasks([
      task('standalone', { updatedAt: 3 }),
      task('project-task', { projectId: 'p', pinned: true }),
      task('draft', { sessionId: undefined }),
      task('archived', { archived: true }),
      task('unavailable-project', { projectId: 'gone' }),
      task('other', { title: 'Different title' })
    ], projects, ' eXamPle ')
    expect(results).toEqual([
      { id: 'project-task', title: 'Example project-task', detail: 'SeekClaw' },
      { id: 'standalone', title: 'Example standalone', detail: undefined }
    ])
  })

  it('only limits the initial recent list, not a title search', () => {
    const tasks = Array.from({ length: 20 }, (_, index) => task(String(index), { updatedAt: index }))
    expect(searchTasks(tasks, [], '').map(result => result.id)).toEqual(Array.from({ length: 12 }, (_, index) => String(19 - index)))
    expect(searchTasks(tasks, [], 'example')).toHaveLength(20)
  })

  it('finds only rendered message targets, including a process message and an error, in conversation order', async () => {
    const turns = projectConversationTurns(projectConversationItems([
      message('u1', 'user', 'Find NEEDLE here'),
      message('notice', 'assistant', '', { contextCompacted: true, thinking: 'needle' }),
      message('progress', 'assistant', `${'long '.repeat(80)}needle near the end`, { contextCompacted: true }),
      message('ordinary', 'assistant', 'ordinary response'),
      message('u2', 'user', 'Second prompt'),
      message('failed', 'assistant', '', { errorMessage: 'NEEDLE returned an error' })
    ]))
    const results = searchMessages(turns, ' needle ')
    expect(results.map(({ id, turnId }) => [id, turnId])).toEqual([
      ['u1', 'u1'], ['progress', 'u1'], ['failed', 'u2']
    ])
    expect(results[1]?.title).toContain('needle near the end')
    expect(results[1]?.title.startsWith('…')).toBe(true)
    expect(results[2]?.title).toBe('NEEDLE returned an error')
    expect(searchMessages(turns, '  ')).toEqual([])

    for (const hit of results) {
      const turn = turns.find(candidate => candidate.user?.message.id === hit.turnId)!
      const html = await renderToString(createSSRApp({
        render: () => h(ConversationProcess, { turn, query: 'needle', searchHitId: hit.id })
      }))
      expect(html).toMatch(new RegExp(`<article[^>]*id="message-${hit.id}"[^>]*data-search-current-hit(?:="")?[^>]*tabindex="-1"`))
      expect(html.match(/data-search-current-hit/g)).toHaveLength(1)
      expect(html).not.toContain('id="message-notice"')
    }
  })

  it('wraps previous and next and recovers if the active result was removed', () => {
    expect(adjacentSearchIndex(2, 3, 1)).toBe(0)
    expect(adjacentSearchIndex(0, 3, -1)).toBe(2)
    expect(adjacentSearchIndex(-1, 3, 1)).toBe(0)
    expect(adjacentSearchIndex(-1, 3, -1)).toBe(2)
    expect(adjacentSearchIndex(0, 0, 1)).toBe(-1)
  })
})
