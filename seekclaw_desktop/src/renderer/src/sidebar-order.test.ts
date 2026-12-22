import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSidebarOrder } from './sidebar-order'

describe('manual sidebar order', () => {
  beforeEach(() => {
    const saved = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (key: string) => saved.get(key),
      setItem: (key: string, value: string) => saved.set(key, value) })
  })
  afterEach(() => vi.unstubAllGlobals())

  it('persists positions on either side of the destination and preserves pins and new rows', () => {
    const order = useSidebarOrder()
    const ids = ['one', 'two', 'three']
    const sorted = (rows: string[]) => useSidebarOrder().sort('projects', rows, id => id, id => id === 'pin')
    order.place('projects', ids, 'one', 'three', true)
    expect(sorted([...ids, 'pin', 'new'])).toEqual(['pin', 'new', 'two', 'three', 'one'])
    order.place('projects', sorted([...ids]), 'one', 'three')
    expect(sorted([...ids])).toEqual(['two', 'one', 'three'])
    expect(ids).toEqual(['one', 'two', 'three'])
  })

  it('moves to a different list without losing the order of either group', () => {
    const order = useSidebarOrder()
    order.place('global', ['a', 'b', 'c'], 'c', 'a')
    order.place('project:p', ['d', 'e'], 'a', 'e', false, 'global')
    const restored = useSidebarOrder()
    const sort = (key: string, items: string[]) => restored.sort(key, items, id => id, () => false)
    expect(sort('global', ['b', 'c'])).toEqual(['c', 'b'])
    expect(sort('project:p', ['a', 'e', 'd'])).toEqual(['d', 'a', 'e'])
  })
})
