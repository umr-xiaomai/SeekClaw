import { describe, expect, it } from 'vitest'
import { isHiddenSystemUserMessage, isInternalUserMessage } from './internal-messages'

describe('internal messages', () => {
  it('hides scheduled run trigger prompts from the visible transcript', () => {
    const message = {
      role: 'user' as const,
      content: '>>> [Scheduled run: task-1 · 巡检]\n检查构建状态\n\n[Scheduled run: task-1. ...]'
    }
    expect(isHiddenSystemUserMessage(message)).toBe(true)
    expect(isInternalUserMessage(message)).toBe(true)
  })
})
