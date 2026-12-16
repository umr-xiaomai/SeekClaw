import { describe, expect, it } from 'vitest'
import type { DaemonMessage } from '../../shared/ipc'
import { receivePendingUserQuestion, type PendingUserQuestion } from './pending-user-questions'

const request: DaemonMessage = {
  id: 7,
  event: 'question_request',
  sessionId: 'session',
  data: JSON.stringify({ questionId: 'question', question: 'Continue?', options: ['Yes', 'No'] }),
  details: { desktopPendingQuestion: true }
}

describe('pending user questions', () => {
  it('keeps an early Desktop question and deduplicates replay without resetting the draft', () => {
    const pending: PendingUserQuestion[] = []
    receivePendingUserQuestion(pending, request, undefined, false, true)
    expect(pending).toMatchObject([{ sessionId: 'session', turnId: 7, questionId: 'question' }])

    pending[0]!.draft = 'my answer'
    receivePendingUserQuestion(pending, request, { sessionId: 'session', running: false }, true, true)
    expect(pending).toHaveLength(1)
    expect(pending[0]?.draft).toBe('my answer')
  })

  it('ignores completed or mismatched turns in the question session', () => {
    const pending: PendingUserQuestion[] = []
    receivePendingUserQuestion(pending, request, { sessionId: 'session', running: false, finishedRequestIds: [7] }, true, true)
    receivePendingUserQuestion(pending, request, { sessionId: 'session', running: true, requestId: 8 }, true, true)
    expect(pending).toEqual([])
  })

  it('requires a connected, running owner for ordinary events', () => {
    const pending: PendingUserQuestion[] = []
    const thread = { sessionId: 'session', running: true, requestId: undefined as number | undefined }
    receivePendingUserQuestion(pending, request, undefined, false, false)
    const ordinaryRequest = { ...request, details: undefined }
    receivePendingUserQuestion(pending, ordinaryRequest, thread, false, true)
    receivePendingUserQuestion(pending, ordinaryRequest, { ...thread, sessionId: 'other' }, true, true)
    expect(pending).toEqual([])

    receivePendingUserQuestion(pending, ordinaryRequest, thread, true, true)
    expect(thread.requestId).toBe(7)
    expect(pending).toHaveLength(1)
  })
})
