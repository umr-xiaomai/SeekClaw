import { afterEach, describe, expect, it, vi } from 'vitest'
import { clearLocalInputs, inputKey, readInput, saveInput, saveQueue } from './local-inputs'
import { createTurnRecovery, restoreQueue, type TurnSnapshot } from './turn-recovery'
import type { QueuedMessage, ThreadItem } from './types'

function thread(): ThreadItem {
  return { id: 'temporary', sessionId: 's', projectId: 'p', title: 'active', updatedAt: 1, messages: [] }
}

const submitted: QueuedMessage = {
  id: 'old', content: 'apply once', images: [{ id: 'image', name: 'plot.png', mediaType: 'image/png', data: 'YQ==', sizeBytes: 1 }],
  files: [{ id: 'file', name: 'changes', path: '/sample/changes', extension: '', sizeBytes: 20 }], createdAt: 1
}

function prepare() {
  const task = thread()
  const key = inputKey(task)
  void saveInput('pending', key, { clientTurnId: 'turn', message: submitted })
  const read = vi.fn<() => Promise<TurnSnapshot>>()
  const reload = vi.fn(async (item: ThreadItem) => {
    item.messages = [{ id: 'stored', role: 'user', createdAt: 2, content: 'stored' }]
  })
  const recovery = createTurnRecovery({ connected: () => true, owns: () => true, read, reload })
  return { recovery, read, task, key, reload }
}

afterEach(() => {
  clearLocalInputs()
  vi.useRealTimers()
})

describe('turn recovery', () => {
  it('recovers a queue with attachments by session, isolated from other projects and unsent drafts', () => {
    const owner = thread()
    owner.queuedMessages = [submitted]
    saveQueue(owner)
    const restored = thread()
    restored.id = 'p:session:s'
    restoreQueue(restored)
    expect(restored.queueHeld).toBe(true)
    expect(restored.queuedMessages).toEqual([submitted])
    expect(readInput('queue', inputKey({ ...restored, projectId: 'other' }))).toBeUndefined()
    expect(readInput('queue', inputKey({ projectId: 'p' }))).toBeUndefined()
    expect(inputKey({})).not.toBe(inputKey({ sshConnectionId: 'remote' }))
    restored.queuedMessages?.shift()
    saveQueue(restored)
    expect(readInput('queue', inputKey(restored))).toBeUndefined()
  })

  it('updates a single live preview until the final persisted transcript replaces it', async () => {
    vi.useFakeTimers()
    const { task, read, key, recovery, reload } = prepare()
    read.mockResolvedValueOnce({ status: 'running', revision: 1, step: 2, text: 'one', tools: [{ callId: 'id', name: 'read_file' }] })
      .mockResolvedValueOnce({ status: 'running', revision: 1 })
      .mockResolvedValueOnce({ status: 'running', revision: 2, step: 2, text: 'one two' })
      .mockResolvedValueOnce({ status: 'done' })
    recovery.reconcile(task)
    recovery.reconcile(task)
    await vi.advanceTimersByTimeAsync(0)
    expect(read).toHaveBeenCalledTimes(1)
    expect(task.running).toBe(true)
    expect(task.messages.at(-1)?.tools?.[0]).toMatchObject({ name: 'read_file', state: 'running' })
    await vi.advanceTimersByTimeAsync(1200)
    expect(read).toHaveBeenLastCalledWith(task, 'turn', 1)
    expect(task.messages.at(-1)?.content).toBe('one')
    await vi.advanceTimersByTimeAsync(1200)
    expect(task.messages.map(message => message.content)).toEqual(['stored', 'one two'])
    await vi.advanceTimersByTimeAsync(1200)
    expect(reload).toHaveBeenCalledTimes(2)
    expect(task.running).toBe(false)
    expect(task.messages.map(message => message.content)).toEqual(['stored'])
    expect(readInput('pending', key)).toBeUndefined()
    expect(vi.getTimerCount()).toBe(0)
  })

  it('holds unconfirmed input once, including a crash between saving the receipt and removing the queue item', async () => {
    vi.useFakeTimers()
    const { task, read, key, recovery } = prepare()
    task.queuedMessages = [submitted, { ...submitted, id: 'next' }]
    read.mockResolvedValue({ status: 'unknown' })
    recovery.reconcile(task)
    await vi.advanceTimersByTimeAsync(0)
    expect(task.queueHeld).toBe(true)
    expect(task.queuedMessages.map(item => item.id)).toEqual(['old', 'next'])
    expect(readInput('pending', key)).toBeUndefined()
    expect(readInput('queue', key)).toEqual(task.queuedMessages)
    expect(task.recoveryNotice).toMatch(/未确认/)
  })

  it.each(['interrupted', 'cancelled', 'paused', 'error'] as const)('does not replay an accepted %s turn', async status => {
    vi.useFakeTimers()
    const { task, read, recovery } = prepare()
    task.queuedMessages = [submitted, { ...submitted, id: 'next' }]
    read.mockResolvedValue({ status })
    recovery.reconcile(task)
    await vi.advanceTimersByTimeAsync(0)
    expect(task.recoveryNotice).toBeTruthy()
    expect(task.queuedMessages.map(item => item.id)).toEqual(['next'])
    expect(task.queueHeld).toBe(true)
    expect(task.running).toBe(false)
  })

  it.each(['cancelled', 'interrupted', 'error'] as const)('retains an input lost before persistence on %s', async status => {
    vi.useFakeTimers()
    const { task, read, recovery, key } = prepare()
    read.mockResolvedValueOnce({ status, inputStored: false })
    recovery.reconcile(task)
    await vi.advanceTimersByTimeAsync(0)
    expect(task.queueHeld).toBe(true)
    expect(readInput('queue', key)).toEqual([submitted])
    expect(readInput('pending', key)).toBeUndefined()
    expect(task.recoveryNotice).toContain('待发队列')
  })

  it('discards responses after a later disconnect or session replacement', async () => {
    vi.useFakeTimers()
    const { task, read, key, recovery, reload } = prepare()
    const pending = Promise.withResolvers<TurnSnapshot>()
    read.mockReturnValueOnce(pending.promise)
    recovery.reconcile(task)
    recovery.stop()
    pending.resolve({ status: 'done' })
    await vi.advanceTimersByTimeAsync(0)
    expect(readInput('pending', key)).toBeDefined()
    read.mockResolvedValueOnce({ status: 'unknown' })
    recovery.reconcile(task)
    task.sessionId = 'new'
    await vi.advanceTimersByTimeAsync(0)
    expect(reload).not.toHaveBeenCalled()
    expect(task.queuedMessages).toBeUndefined()
    expect(readInput('pending', key)).toBeDefined()
  })
})
