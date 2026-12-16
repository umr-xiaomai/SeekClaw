import { describe, expect, it, vi } from 'vitest'
import { createSubAgentConcurrency, type SubAgentConcurrencySnapshot } from './subagent-concurrency'

function reply(sessionLimit: number | null, running = 0): { data: string } {
  const snapshot: SubAgentConcurrencySnapshot = {
    sessionLimit, defaultLimit: 3, maxLimit: 100,
    running, starting: 0, turnStarted: null, turnStartLimit: Math.max(10, sessionLimit ?? 3)
  }
  return { data: JSON.stringify(snapshot) }
}

describe('sub-agent concurrency state', () => {
  it('rejects invalid limits locally and sends only whole numbers or a reset', async () => {
    const request = vi.fn().mockResolvedValueOnce(reply(null))
      .mockResolvedValueOnce(reply(100)).mockResolvedValueOnce(reply(1)).mockResolvedValueOnce(reply(null))
    const control = createSubAgentConcurrency(request)
    control.setSession('current', { global: true })
    await control.refresh()
    for (const value of [0, -1, 1.5, 101, NaN, Infinity]) {
      await control.setLimit(value)
      expect(control.error.value).toContain('1 到 100')
    }
    expect(request).toHaveBeenCalledTimes(1)
    for (const value of [100, 1, null]) {
      await control.setLimit(value)
      expect(request).toHaveBeenLastCalledWith('subagent.concurrency.set', { global: true, id: 'current', limit: value })
      expect(control.error.value).toBe('')
      expect(control.snapshot.value?.sessionLimit).toBe(value)
    }
  })

  it('discards reads and saves from a previous session', async () => {
    const previousRead = Promise.withResolvers<{ data: string }>()
    const previousSave = Promise.withResolvers<{ data: string }>()
    const request = vi.fn()
      .mockResolvedValueOnce(reply(null))
      .mockReturnValueOnce(previousRead.promise)
      .mockReturnValueOnce(previousSave.promise)
      .mockResolvedValueOnce(reply(2, 1))
    const control = createSubAgentConcurrency(request)
    control.setSession('first', { global: true })
    await control.refresh()
    const reading = control.refresh()
    const saving = control.setLimit(1)

    control.setSession('second', { workspace: 'workspace' })
    await control.refresh()
    previousRead.resolve(reply(3))
    previousSave.resolve(reply(1))
    await Promise.all([reading, saving])

    expect(request.mock.calls).toEqual([
      ['subagent.concurrency.get', { global: true, id: 'first' }],
      ['subagent.concurrency.get', { global: true, id: 'first' }],
      ['subagent.concurrency.set', { global: true, id: 'first', limit: 1 }],
      ['subagent.concurrency.get', { workspace: 'workspace', id: 'second' }]
    ])
    expect(control.snapshot.value).toMatchObject({ sessionLimit: 2, running: 1 })
    expect(control.saving.value).toBe(false)
  })

  it('coalesces invalidations during save and does not apply an older snapshot', async () => {
    const read = Promise.withResolvers<{ data: string }>()
    const save = Promise.withResolvers<{ data: string }>()
    const fresh = Promise.withResolvers<{ data: string }>()
    const refreshed = Promise.withResolvers<void>()
    const request = vi.fn()
      .mockResolvedValueOnce(reply(null))
      .mockReturnValueOnce(read.promise)
      .mockReturnValueOnce(save.promise)
      .mockImplementationOnce(() => { refreshed.resolve(); return fresh.promise })
    const control = createSubAgentConcurrency(request)
    control.setSession('current', { global: true })
    await control.refresh()

    const reading = control.refresh()
    const saving = control.setLimit(1)
    await Promise.all([control.refresh(), control.refresh()])
    expect(request).toHaveBeenCalledTimes(3)
    save.resolve(reply(1))
    await saving
    expect(control.snapshot.value?.sessionLimit).toBe(1)

    read.resolve(reply(null))
    await refreshed.promise
    expect(control.snapshot.value?.sessionLimit).toBe(1)
    fresh.resolve(reply(1, 1))
    await reading
    expect(request).toHaveBeenCalledTimes(4)
    expect(control.snapshot.value).toMatchObject({ sessionLimit: 1, running: 1 })
  })
})
