import type { ChatMessage, ThreadItem } from '../types'
import { isInternalUserMessage, isScheduledRunPromptMessage } from '../internal-messages'

export interface ConversationTurn {
  id: string
  userText: string
  assistantPreview: string
  index: number
  timestamp?: number
}

export function cleanMarkdownPreview(text?: string | null): string {
  if (!text) return ''
  return text
    .replace(/^#{1,6}\s+/gm, '')
    .replace(/```[\s\S]*?```/g, '[代码块]')
    .replace(/`([^`]+)`/g, '$1')
    .replace(/\*\*([^*]+)\*\*/g, '$1')
    .replace(/\*([^*]+)\*/g, '$1')
    .replace(/\[([^\]]+)\]\([^)]+\)/g, '$1')
    .replace(/\r?\n+/g, ' ')
    .trim()
}

export function extractConversationTurns(messages: ChatMessage[] = [], earlier: ThreadItem['earlierTurns'] = []): ConversationTurn[] {
  const turns: ConversationTurn[] = earlier.map((turn, index) => ({ ...turn, index: index + 1, assistantPreview: '' }))
  let currentTurnIndex = turns.length - 1

  for (const message of messages) {
    if (isScheduledRunPromptMessage(message)) { currentTurnIndex = -1; continue }
    if (isInternalUserMessage(message)) continue

    if (message.role === 'user') {
      const content = message.content?.trim() || ''

      const turn: ConversationTurn = {
        id: message.id,
        userText: content || (message.images?.length ? '[图片]' : (message.files?.length ? '[文件]' : '新消息')),
        assistantPreview: '',
        index: turns.length + 1,
        timestamp: message.createdAt
      }
      turns.push(turn)
      currentTurnIndex = turns.length - 1
    } else if (message.role === 'assistant' && currentTurnIndex >= 0) {
      const turnItem = turns[currentTurnIndex]
      if (turnItem) {
        if (message.content?.trim()) {
          const cleaned = cleanMarkdownPreview(message.content)
          turnItem.assistantPreview = cleaned.length > 150 ? cleaned.slice(0, 150) + '...' : cleaned
        } else if (!turnItem.assistantPreview) {
          if (message.tools?.length) {
            turnItem.assistantPreview = '执行了工具操作'
          } else if (message.state === 'thinking') {
            turnItem.assistantPreview = '正在深度思考...'
          }
        }
      }
    }
  }

  return turns
}

/**
 * Preview rows use a short server excerpt and a signed history reference.
 * A history reset can re-sign that reference, so fall back to the turn's
 * stable position, timestamp and preview prefix.
 */
export type ConversationTurnIdentity = Pick<ConversationTurn, 'id' | 'userText' | 'timestamp'> & {
  index?: number
}

export function sameConversationTurn(left: ConversationTurnIdentity, right: ConversationTurnIdentity): boolean {
  if (left.id === right.id) return true
  if (left.index !== undefined && right.index !== undefined && left.index !== right.index) return false
  if (left.timestamp !== undefined && right.timestamp !== undefined && left.timestamp !== right.timestamp) return false
  const leftText = left.userText.trim()
  const rightText = right.userText.trim()
  if (leftText === rightText) return true
  if (!leftText || !rightText) return false
  if (leftText.endsWith('…')) return rightText.startsWith(leftText.slice(0, -1))
  if (rightText.endsWith('…')) return leftText.startsWith(rightText.slice(0, -1))
  return false
}

export function findConversationTurn<T extends ConversationTurnIdentity>(
  turns: readonly T[],
  target: ConversationTurnIdentity
): T | undefined {
  return turns.find((turn) => turn.id === target.id)
    ?? turns.find((turn) => sameConversationTurn(turn, target))
}

const TIMELINE_GROUP_SIZE = 10

export interface ConversationTimelineMarker {
  id: string
  turns: ConversationTurn[]
  heading: string
  range: string
  grouped: boolean
}

export function groupConversationTimeline(turns: readonly ConversationTurn[]): ConversationTimelineMarker[] {
  const markers: ConversationTimelineMarker[] = []
  for (let start = 0; start < turns.length;) {
    const grouped = turns.length - start >= TIMELINE_GROUP_SIZE
    const members = turns.slice(start, start + (grouped ? TIMELINE_GROUP_SIZE : 1))
    const first = members[0]!
    const range = grouped ? `第 ${first.index}–${members.at(-1)!.index} 轮` : `第 ${first.index} 轮`
    const firstLine = first.userText.trim().split(/\r?\n/, 1)[0]
    const text = cleanMarkdownPreview(firstLine).replace(/\s+/g, ' ')
    const characters = [...text]
    const heading = !text || /^\[(图片|文件|代码块)\]$/.test(text)
      ? range
      : characters.length > 42 ? `${characters.slice(0, 42).join('')}…` : text
    markers.push({ id: first.id, turns: members, heading, range, grouped })
    start += members.length
  }
  return markers
}
