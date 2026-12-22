import type { ChatMessage } from './types'

const SCHEDULED_RUN_PREFIX = '>>> [Scheduled run:'

const HIDDEN_SYSTEM_PREFIXES = [
  SCHEDULED_RUN_PREFIX,
  '>>> [Delegated context]',
  '>>> [output truncated]',
  '>>> [System Directive:',
  'The automatic verification step',
  'System: [Memory Recall]',
  'System: [Error]'
] as const

const COMPACTION_PREFIX = '>>> [Context compaction]'

/**
 * Runtime-injected loop directives (`output truncated`, `System Directive`,
 * `The automatic verification step`, memory/error markers) use `role: 'user'`
 * for LLM turn alternation, but must never render as user messages, appear in
 * the timeline, or split an active turn.
 */
export function isHiddenSystemUserMessage(message: Pick<ChatMessage, 'role' | 'content'>): boolean {
  if (message.role !== 'user') return false
  const text = (message.content ?? '').trimStart()
  return HIDDEN_SYSTEM_PREFIXES.some((prefix) => text.startsWith(prefix))
}

/** Scheduled runs start a new assistant-only turn; their private trigger prompt is never shown. */
export function isScheduledRunPromptMessage(message: Pick<ChatMessage, 'role' | 'content'>): boolean {
  return message.role === 'user' && (message.content ?? '').trimStart().startsWith(SCHEDULED_RUN_PREFIX)
}

export function isVerificationPromptUserMessage(message: Pick<ChatMessage, 'role' | 'content'>): boolean {
  return message.role === 'user' && (message.content ?? '').trimStart().startsWith('The automatic verification step')
}

/** Context compaction summaries sit at the top of truncated history as neutral system cards. */
export function isSystemBannerUserMessage(message: Pick<ChatMessage, 'role' | 'content'>): boolean {
  if (message.role !== 'user') return false
  return (message.content ?? '').trimStart().startsWith(COMPACTION_PREFIX)
}

export function isInternalUserMessage(message: Pick<ChatMessage, 'role' | 'content'>): boolean {
  return isHiddenSystemUserMessage(message) || isSystemBannerUserMessage(message)
}
