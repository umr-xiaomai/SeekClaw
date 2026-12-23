import { describe, expect, it } from 'vitest'
import type { ChatMessage } from '../types'
import {
  cleanMarkdownPreview,
  extractConversationTurns,
  findConversationTurn,
  groupConversationTimeline,
  sameConversationTurn,
  type ConversationTurn
} from './conversation-turns'

describe('conversation-turns', () => {
  it('cleans markdown symbols from preview text', () => {
    const raw = '## 标题\n这是包含 `inline_code` 和 **粗体** 的段落。\n```ts\nconst a = 1\n```'
    const cleaned = cleanMarkdownPreview(raw)
    expect(cleaned).toContain('标题 这是包含 inline_code 和 粗体 的段落。 [代码块]')
    expect(cleaned).not.toContain('##')
    expect(cleaned).not.toContain('**')
  })

  it('extracts turns with user text and assistant preview', () => {
    const messages: ChatMessage[] = [
      {
        id: 'msg-1',
        role: 'user',
        content: '请你回复这个PR的说明问题',
        createdAt: 1730455200000
      },
      {
        id: 'msg-2',
        role: 'assistant',
        content: '已在 PR #162 发布代码审查评论，内容包括 2 个问题修复。',
        createdAt: 1730455205000
      },
      {
        id: 'msg-3',
        role: 'user',
        content: '好的，请继续修改',
        createdAt: 1730455500000
      },
      {
        id: 'msg-4',
        role: 'assistant',
        content: '正在为你调整对应文件...',
        createdAt: 1730455503000
      }
    ]

    const turns = extractConversationTurns(messages)
    expect(turns.length).toBe(2)

    expect(turns[0]?.id).toBe('msg-1')
    expect(turns[0]?.userText).toBe('请你回复这个PR的说明问题')
    expect(turns[0]?.assistantPreview).toContain('已在 PR #162 发布代码审查评论')
    expect(turns[0]?.index).toBe(1)

    expect(turns[1]?.id).toBe('msg-3')
    expect(turns[1]?.userText).toBe('好的，请继续修改')
    expect(turns[1]?.assistantPreview).toContain('正在为你调整对应文件')
    expect(turns[1]?.index).toBe(2)
  })

  it('skips system memory, verification, directive, and compaction cards', () => {
    const messages: ChatMessage[] = [
      {
        id: 'sys-0',
        role: 'user',
        content: '>>> [Context compaction] 已压缩上下文',
        createdAt: 1730454900000
      },
      {
        id: 'sys-1',
        role: 'user',
        content: 'System: [Memory Recall] 用户偏好中文',
        createdAt: 1730455000000
      },
      {
        id: 'msg-1',
        role: 'user',
        content: '帮我检查代码',
        createdAt: 1730455100000
      },
      {
        id: 'sys-2',
        role: 'user',
        content: 'The automatic verification step reported errors:\nCommand: dotnet build',
        createdAt: 1730455200000
      },
      {
        id: 'sys-3',
        role: 'user',
        content: '>>> [System Directive: 请调用工具]',
        createdAt: 1730455300000
      }
    ]

    const turns = extractConversationTurns(messages)
    expect(turns.length).toBe(1)
    expect(turns[0]?.id).toBe('msg-1')
    expect(turns[0]?.userText).toBe('帮我检查代码')
  })
})

const makeTurns = (count: number): ConversationTurn[] => Array.from({ length: count }, (_, index) => ({
  id: `turn-${index + 1}`,
  index: index + 1,
  userText: `Inspect task ${index + 1}`,
  assistantPreview: '',
  timestamp: 1730455200000 + index * 60_000
}))

describe('groupConversationTimeline', () => {
  it.each([
    [9, [1, 1, 1, 1, 1, 1, 1, 1, 1]],
    [10, [10]],
    [11, [10, 1]]
  ])('groups %i turns oldest first, keeping each turn identity', (count, sizes) => {
    const turns = makeTurns(count)
    const markers = groupConversationTimeline(turns)
    expect(markers.map((marker) => marker.turns.length)).toEqual(sizes)
    const flattened = markers.flatMap((marker) => marker.turns)
    expect(flattened.map((turn) => turn.id)).toEqual(turns.map((turn) => turn.id))
    expect(flattened.at(-1)).toBe(turns.at(-1))
  })

  it('compresses 1007 turns into 100 capsules and 7 dots in one pass', () => {
    const turns = makeTurns(1007)
    const markers = groupConversationTimeline(turns)
    expect(markers).toHaveLength(107)
    expect(markers.slice(0, 100).every((marker) => marker.grouped && marker.turns.length === 10)).toBe(true)
    expect(markers.slice(100).map((marker) => [marker.grouped, marker.id])).toEqual(
      turns.slice(1000).map((turn) => [false, turn.id])
    )
    expect(markers[99]?.turns[7]).toBe(turns[997])
  })

  it('uses a concise literal prompt or falls back to the turn range for attachments', () => {
    const turns = makeTurns(11)
    turns[0]!.userText = '  ## Check `audio mixing`\nMore details'
    turns[10]!.userText = '[图片]'
    expect(groupConversationTimeline(turns).map((marker) => [marker.heading, marker.range])).toEqual([
      ['Check audio mixing', '第 1–10 轮'], ['第 11 轮', '第 11 轮']
    ])
  })
})

describe('timeline target resolution', () => {
  const target: ConversationTurn = {
    id: 'session:history:old-token',
    index: 4,
    userText: '请检查长会话历史分页和滚动锚点恢复。'.repeat(8) + '…',
    assistantPreview: '',
    timestamp: 1730455200000
  }

  it('keeps the clicked turn through re-signed history references and truncated previews', () => {
    const reset: ConversationTurn = {
      ...target,
      id: 'session:history:new-token',
      userText: '请检查长会话历史分页和滚动锚点恢复。'.repeat(8) + '完整正文继续'
    }
    expect(sameConversationTurn(target, reset)).toBe(true)
    expect(findConversationTurn([reset], target)).toBe(reset)
  })

  it('prefers the exact reference and rejects a different turn at the same position', () => {
    const exact = { ...target, timestamp: target.timestamp! + 1, userText: 'changed' }
    const otherTime = { ...target, id: 'other-token', timestamp: target.timestamp! + 1 }
    const otherText = { ...target, id: 'other-token', userText: '另一个完全不同的问题'.repeat(30) + '…' }
    expect(findConversationTurn([otherTime, exact], target)).toBe(exact)
    expect(sameConversationTurn(target, otherTime)).toBe(false)
    expect(sameConversationTurn(target, otherText)).toBe(false)
  })
})
