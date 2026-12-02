import { isInternalUserMessage } from './internal-messages'
import type { ThreadItem } from './types'

const UNTITLED_TASK = '未命名任务'
const MAX_INPUT_TITLE_LENGTH = 42
const graphemes = new Intl.Segmenter(undefined, { granularity: 'grapheme' })

function shortInputTitle(content: string): string {
  const firstLine = content.trimStart().split(/\r?\n|\r/u, 1)[0] ?? ''
  const text = firstLine.trim().replace(/\s+/gu, ' ')
  let length = 0
  let ellipsisIndex = 0
  for (const { index } of graphemes.segment(text)) {
    if (++length === MAX_INPUT_TITLE_LENGTH) ellipsisIndex = index
    if (length > MAX_INPUT_TITLE_LENGTH) return `${text.slice(0, ellipsisIndex)}…`
  }
  return text
}

export function setInputSessionTitle(thread: ThreadItem): void {
  if (thread.titleSource !== 'pending' && thread.titleSource !== 'input') return
  if (thread.titleSource === 'input' && thread.title.trim() && thread.title !== UNTITLED_TASK) return
  const firstInput = thread.messages.find(message =>
    message.role === 'user' && !isInternalUserMessage(message) && message.content.trim())
  if (!firstInput) return
  const title = shortInputTitle(firstInput.content)
  if (!title) return
  thread.title = title
  thread.titleSource = 'input'
}

export function showsSessionTitleSkeleton(thread: ThreadItem): boolean {
  return thread.titleGenerating === true && thread.titleSource !== 'input'
}

export function applySessionTitle(thread: ThreadItem, saved: { title?: string; titleSource?: ThreadItem['titleSource'] }): void {
  const source = saved.titleSource ?? 'manual'
  // An older session snapshot can race a completed summary or a manual rename.
  if ((source === 'pending' || source === 'input')
    && (thread.titleSource === 'generated' || thread.titleSource === 'manual')) return
  if (source === 'generated' && thread.titleSource === 'manual') return
  if (source === 'pending' && thread.titleSource === 'input') return
  const inputTitle = source === 'input' && saved.title ? shortInputTitle(saved.title) : ''
  if (source === 'input' && !inputTitle && thread.titleSource === 'input') return
  thread.titleSource = source
  thread.title = source === 'input' ? inputTitle || UNTITLED_TASK
    : source === 'pending' ? UNTITLED_TASK : saved.title || UNTITLED_TASK
  if (source === 'generated' || source === 'manual') thread.titleGenerating = false
  else setInputSessionTitle(thread)
}
