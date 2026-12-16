import type { DaemonMessage } from '../../shared/ipc'
import { parseQuestionRequest, type UserQuestion } from '../../shared/user-questions'
import type { ThreadItem } from './types'

export interface PendingUserQuestion extends UserQuestion {
  draft: string
  submitting: boolean
  submitted: boolean
  error: string
}

export function receivePendingUserQuestion(
  pending: PendingUserQuestion[],
  event: DaemonMessage,
  thread: Pick<ThreadItem, 'sessionId' | 'running' | 'requestId' | 'finishedRequestIds'> | undefined,
  connected: boolean,
  desktop: boolean
): void {
  const question = parseQuestionRequest(event)
  if (!question) return
  const owner = thread?.sessionId === question.sessionId ? thread : undefined
  // Desktop can replay the original connection's question before IPC connect returns or sessions load.
  if (!(desktop && event.details?.desktopPendingQuestion === true) && (!connected || !owner?.running)) return
  if (owner?.finishedRequestIds?.includes(question.turnId)
    || (owner?.requestId !== undefined && owner.requestId !== question.turnId)) return

  if (owner?.running) owner.requestId = question.turnId
  if (!pending.some((item) => item.sessionId === question.sessionId && item.questionId === question.questionId)) {
    pending.push({ ...question, draft: '', submitting: false, submitted: false, error: '' })
  }
}
