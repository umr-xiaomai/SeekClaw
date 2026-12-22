import { shallowReactive } from 'vue'
import type { ThreadItem } from './types'

export function taskOrderKey(thread: ThreadItem): string {
  return thread.sessionId ?? thread.id
}

export function taskListKey(projectId?: string): string {
  return projectId ? `project:${projectId}` : 'global'
}

export function useSidebarOrder() {
  const storageKey = 'seekclaw-sidebar-order-v1'
  const lists = shallowReactive(new Map<string, string[]>())
  try {
    const saved = JSON.parse(localStorage.getItem(storageKey) ?? '{}')
    for (const [key, ids] of Object.entries(saved)) {
      if (Array.isArray(ids) && ids.every(id => typeof id === 'string')) lists.set(key, ids)
    }
  } catch { /* The default order works without local storage. */ }

  function sort<T>(list: string, items: T[], key: (item: T) => string,
    pinned: (item: T) => boolean, fallback?: (left: T, right: T) => number): T[] {
    const ranks = new Map(lists.get(list)?.map((id, index) => [id, index]))
    // New rows share the default sort until the user positions them.
    return items.sort((a, b) => Number(pinned(b)) - Number(pinned(a))
      || (ranks.get(key(a)) ?? -1) - (ranks.get(key(b)) ?? -1)
      || fallback?.(a, b) || 0)
  }

  function place(list: string, keys: string[], moving: string, anchor?: string, after = false, from = list): void {
    if (anchor === moving) return
    const next = keys.filter(key => key !== moving)
    const index = anchor ? next.indexOf(anchor) : -1
    next.splice(index < 0 ? 0 : index + Number(after), 0, moving)
    if (from !== list && lists.has(from)) lists.set(from, lists.get(from)!.filter(key => key !== moving))
    lists.set(list, next)
    try { localStorage.setItem(storageKey, JSON.stringify(Object.fromEntries(lists))) }
    catch { /* Retain this window's order even when storage is unavailable. */ }
  }

  return { sort, place }
}
