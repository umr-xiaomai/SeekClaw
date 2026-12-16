import { messageMatches } from './app-helpers'
import { hasVisibleProcessMessage, type ConversationTurnProjection } from './conversation-process'
import type { ProjectItem, ThreadItem } from './types'

export type SearchScope = 'global' | 'conversation'
export type TaskSearchFilter = 'active' | 'archived' | 'all'

export interface SearchResult {
  id: string
  title: string
  detail?: string
  archived?: boolean
  canRestore?: boolean
}

export function searchTasks(
  threads: readonly ThreadItem[],
  projects: readonly ProjectItem[],
  query: string,
  filter: TaskSearchFilter = 'active',
  pinnedIds?: ReadonlySet<string>
): SearchResult[] {
  const normalized = query.trim().toLocaleLowerCase()
  const names = new Map(projects.map(project => [project.id, project.name]))
  const results: Array<{ thread: ThreadItem; rank: number; pinned: boolean }> = []
  for (const thread of threads) {
    if (filter !== 'all' && Boolean(thread.archived) !== (filter === 'archived')) continue
    if (!thread.sessionId && !thread.messages.length && !thread.running) continue
    if (thread.projectId && !names.has(thread.projectId)) continue

    const title = thread.title.toLocaleLowerCase()
    if (!title.includes(normalized)) continue
    const rank = !normalized || title === normalized ? 0 : title.startsWith(normalized) ? 1 : 2
    const pinned = thread.pinned ?? pinnedIds?.has(thread.id) ?? false
    results.push({ thread, rank, pinned })
  }
  results.sort((left, right) => left.rank - right.rank
    || Number(right.pinned) - Number(left.pinned)
    || right.thread.updatedAt - left.thread.updatedAt)
  return (normalized ? results : results.slice(0, 12)).map(({ thread }) => ({
    id: thread.id,
    title: thread.title,
    detail: thread.projectId ? names.get(thread.projectId) : undefined,
    ...(thread.archived ? { archived: true, canRestore: Boolean(thread.sessionId && !thread.running) } : {})
  }))
}

function excerpt(text: string, query: string): string {
  const index = text.toLocaleLowerCase().indexOf(query.toLocaleLowerCase())
  const start = Math.max(0, index - 36)
  const end = Math.min(text.length, Math.max(start + 120, index + query.length + 24))
  return `${start ? '…' : ''}${text.slice(start, end).trim().replace(/\s+/g, ' ')}${end < text.length ? '…' : ''}`
}

interface MessageSearchResult extends SearchResult {
  turnId: string
}

export function searchMessages(turns: readonly ConversationTurnProjection[], query: string): MessageSearchResult[] {
  const text = query.trim()
  if (!text) return []
  const results: MessageSearchResult[] = []
  for (const turn of turns) {
    for (const item of [turn.user, ...turn.process.filter(hasVisibleProcessMessage), turn.response]) {
      if (!item || !messageMatches(item.message, text)) continue
      const { id, content, errorMessage, role } = item.message
      const source = content.toLocaleLowerCase().includes(text.toLocaleLowerCase()) ? content : errorMessage ?? ''
      results.push({ id, turnId: turn.user?.message.id ?? turn.id, title: excerpt(source, text), detail: role === 'user' ? '你' : '助手' })
    }
  }
  return results
}

export function adjacentSearchIndex(index: number, count: number, direction: -1 | 1): number {
  if (!count) return -1
  if (index < 0 || index >= count) return direction === 1 ? 0 : count - 1
  return (index + direction + count) % count
}
