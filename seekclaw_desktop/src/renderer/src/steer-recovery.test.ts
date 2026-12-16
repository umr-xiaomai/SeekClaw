import { afterEach, expect, it } from 'vitest'
import { clearLocalInputs, saveQueue } from './local-inputs'
import { parseSteerStatus, settleSteer, steerConfirmationParams } from './steer-recovery'
import { restoreQueue } from './turn-recovery'
import type { ThreadItem } from './types'

function thread(): ThreadItem {
  return { id: 'thread', sessionId: 'session', title: 'Test', updatedAt: 1, messages: [] }
}

function pendingThread(): ThreadItem {
  const owner = thread()
  owner.queuedMessages = [{
    id: 'item', content: 'Guidance', images: [], createdAt: 1,
    pendingSteer: { turnId: 'original-turn', steerId: 'original-steer', scope: { workspace: '/original' } }
  }]
  return owner
}

afterEach(clearLocalInputs)

it('restores the pending receipt identity and removes the item after acknowledgement', () => {
  saveQueue(pendingThread())
  const restored = thread()
  restoreQueue(restored)
  expect(restored.queueHeld).toBe(true)
  expect(steerConfirmationParams(restored.sessionId!, restored.queuedMessages![0]!.pendingSteer!)).toEqual({
    workspace: '/original', sessionId: 'session', clientTurnId: 'original-turn', steerId: 'original-steer', statusOnly: true
  })
  expect(settleSteer(restored, 'original-steer', parseSteerStatus('accepted'))).toBe(true)
  expect(restored.queuedMessages).toEqual([])
  expect(settleSteer(restored, 'original-steer', 'accepted')).toBe(false)
})

it('keeps unresolved input and pauses the queue on definitive rejection', () => {
  const owner = pendingThread()
  owner.messages.push({ id: 'original-steer', role: 'user', content: 'Guidance', createdAt: 1 })
  expect(settleSteer(owner, 'original-steer', 'unknown')).toBe(false)
  expect(settleSteer(owner, 'old-attempt', 'notAccepted')).toBe(false)
  expect(() => parseSteerStatus('guidance queued')).toThrow()
  expect(owner.queuedMessages?.[0]?.pendingSteer).toBeDefined()
  expect(settleSteer(owner, 'original-steer', 'notAccepted')).toBe(true)
  expect(owner.messages).toEqual([])
  expect(owner.queuedMessages).toEqual([{ id: 'item', content: 'Guidance', images: [], createdAt: 1 }])
  expect(owner.queueHeld).toBe(true)
})

it('can discard an unresolved local entry without making it sendable', () => {
  const owner = pendingThread()
  owner.messages.push({ id: 'original-steer', role: 'user', content: 'Guidance', createdAt: 1 })
  owner.pendingGuidance = 1
  expect(settleSteer(owner, 'original-steer', 'discarded')).toBe(true)
  expect(owner.queuedMessages).toEqual([])
  expect(owner.messages).toEqual([])
  expect(owner.pendingGuidance).toBe(0)
})
