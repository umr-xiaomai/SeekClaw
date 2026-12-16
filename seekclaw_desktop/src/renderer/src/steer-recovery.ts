import type { QueuedMessage, ThreadItem } from './types'

type SteerStatus = 'accepted' | 'notAccepted' | 'unknown'

export function steerConfirmationParams(sessionId: string, pending: NonNullable<QueuedMessage['pendingSteer']>) {
  return {
    ...pending.scope, sessionId, clientTurnId: pending.turnId, steerId: pending.steerId, statusOnly: true
  }
}

export function parseSteerStatus(data: string): SteerStatus {
  if (data === 'accepted' || data === 'notAccepted' || data === 'unknown') return data
  throw new Error('Invalid steering receipt')
}

export function settleSteer(thread: ThreadItem, steerId: string, status: SteerStatus | 'discarded'): boolean {
  const queued = thread.queuedMessages?.find(message => message.pendingSteer?.steerId === steerId)
  if (!queued || status === 'unknown') return false

  if (status === 'notAccepted') {
    delete queued.pendingSteer
    thread.queueHeld = true
  } else {
    thread.queuedMessages = thread.queuedMessages?.filter(message => message !== queued)
    if (!thread.queuedMessages?.length) thread.queueHeld = false
  }
  if (status !== 'accepted' && thread.messages.some(message => message.id === steerId)) {
    thread.messages = thread.messages.filter(message => message.id !== steerId)
    thread.pendingGuidance = Math.max(0, (thread.pendingGuidance ?? 1) - 1)
  }
  return true
}
