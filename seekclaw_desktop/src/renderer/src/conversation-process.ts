import type { ChatMessage, ConversationWidget, ToolActivity } from './types'
import { isHiddenSystemUserMessage, isInternalUserMessage, isScheduledRunPromptMessage, isVerificationPromptUserMessage } from './internal-messages'
import { widgetsAtTurnTails } from './conversation-widgets'

/** Presentation metadata already produced by the conversation view. */
export interface ConversationProcessItem {
  message: ChatMessage
  widgets: ConversationWidget[]
  showFooter: boolean
  isIntermediate?: boolean
  /** Assistant work requested by a hidden automatic-verification repair prompt. */
  afterVerification?: boolean
}

export interface ConversationTurnProjection<T extends ConversationProcessItem = ConversationProcessItem> {
  /** Stable while streamed assistant messages are appended to this user turn. */
  id: string
  user: T | null
  process: T[]
  response: T | null
  running: boolean
  missingFinalReply: boolean
  resultWidgets: ConversationWidget[]
}

function hasMessageBody(message: ChatMessage): boolean {
  return Boolean(message.content.trim() || message.errorMessage?.trim() || message.images?.length || message.files?.length)
}

export function hasVisibleProcessMessage(item: ConversationProcessItem): boolean {
  return hasMessageBody(item.message) || item.widgets.length > 0
}

export interface ConversationProcessOptions {
  running?: boolean
  assistantId?: string
  /** Original user message for a live turn, retained across steering messages. */
  activeTurnStartId?: string
}

function hasFinalReply(item: ConversationProcessItem, running: boolean): boolean {
  const message = item.message
  if (message.errorMessage?.trim()) return true
  if (message.finishReason === 'tool_calls' || message.finishReason === 'tool_use' || message.finishReason === 'function_call') return false
  if (running && (message.tools?.length || message.preparingTool)) return false
  return hasMessageBody(message)
}

function isEmptyAssistant(item: ConversationProcessItem): boolean {
  const message = item.message
  return !hasMessageBody(message) && !message.thinking?.trim() && !message.tools?.length
    && !message.preparingTool && !message.subAgents?.length && !message.subAgentEvents?.length
    && !message.contextCompacted && !message.finishReason && message.state !== 'error'
}

/**
 * Groups the existing message projection without modifying messages, widgets, or
 * execution state. Each user bubble owns its following assistant steps. The last
 * visible answer remains outside the disclosure, including a growing answer.
 */
export function projectConversationTurns<T extends ConversationProcessItem>(
  items: readonly T[],
  options: ConversationProcessOptions = {}
): ConversationTurnProjection<T>[] {
  const turns: Array<{ id: string; user: T | null; assistants: T[]; entries: T[] }> = []
  let activeTurn: (typeof turns)[number] | undefined
  let afterVerification = false
  for (const rawItem of items) {
    if (isScheduledRunPromptMessage(rawItem.message)) {
      // The trigger prompt is private, but the assistant work after it is its own turn.
      afterVerification = false
      turns.push({ id: `turn:${rawItem.message.id}`, user: null, assistants: [], entries: [] })
      continue
    }
    if (isHiddenSystemUserMessage(rawItem.message)) {
      if (isVerificationPromptUserMessage(rawItem.message)) afterVerification = true
      continue
    }
    const item = rawItem.message.role === 'assistant' && afterVerification && !rawItem.afterVerification
      ? { ...rawItem, afterVerification: true } as T
      : rawItem
    if (item.message.role === 'user') {
      afterVerification = false
      if (options.running && activeTurn) {
        activeTurn.entries.push(item)
        continue
      }
      const turn = { id: `turn:${item.message.id}`, user: item, assistants: [], entries: [] as T[] }
      turns.push(turn)
      if (options.running && item.message.id === options.activeTurnStartId) activeTurn = turn
      continue
    }
    let turn = turns.at(-1)
    if (!turn) {
      turn = { id: `turn:${item.message.id}`, user: null, assistants: [], entries: [] }
      turns.push(turn)
    }
    turn.assistants.push(item)
    turn.entries.push(item)
  }

  const visibleTurns = turns.filter((turn) => turn.user !== null || turn.assistants.length > 0)
  return visibleTurns.map((turn, index) => {
    // A stale assistant id can briefly survive the newly appended user bubble.
    // Only the latest user turn can own live work; never relabel its predecessor.
    const running = options.running === true && index === visibleTurns.length - 1 && (!options.assistantId
      || turn.assistants.length === 0
      || turn.assistants.some((item) => item.message.id === options.assistantId))
    const tail = turn.assistants.at(-1)
    const followUps = turn.assistants.filter(item => item.afterVerification)
    const preVerificationReply = !running
      ? turn.assistants.findLast(item => !item.afterVerification && hasFinalReply(item, false))
      : null
    const followUpEditedFiles = followUps.some(item => (item.message.tools ?? []).some(isFileEditingTool))
    let candidate = running ? tail : turn.assistants.findLast(item => !isEmptyAssistant(item))
    let reply = candidate && hasFinalReply(candidate, running) ? candidate : null
    // Verification repair that only investigated the failure must not push the
    // user's substantive answer into the collapsed work history.
    if (preVerificationReply && followUps.length > 0 && !followUpEditedFiles) {
      candidate = preVerificationReply
      reply = preVerificationReply
    }
    const resultWidgets = tail?.widgets.length ? tail.widgets : reply?.widgets ?? []
    const process = turn.entries.flatMap(item => {
      if (item.message.role === 'assistant' && item === reply) return []
      return [item.message.role === 'assistant' && item === tail && item.widgets.length
        ? { ...item, widgets: [] } : item]
    })
    return {
      id: turn.id,
      user: turn.user,
      process,
      response: reply && reply !== tail ? { ...reply, isIntermediate: false, showFooter: true } : reply,
      running,
      missingFinalReply: !running && Boolean(candidate) && !reply,
      resultWidgets
    }
  })
}

const FILE_EDIT_TOOLS = new Set(['edit_file', 'write_file', 'apply_patch', 'notebook_edit'])
function isFileEditingTool(tool: ToolActivity): boolean {
  return tool.state !== 'error' && (FILE_EDIT_TOOLS.has(tool.name.toLowerCase()) || Boolean(tool.diff))
}

export interface ConversationProcessSummary {
  stepCount: number
  toolCount: number
  errorCount: number
  activeTool?: ToolActivity
  latestMessage?: ChatMessage
}

/** Keep summary counts independent of the disclosure's mounted DOM. */
export function summarizeConversationProcess(items: readonly ConversationProcessItem[]): ConversationProcessSummary {
  let toolCount = 0
  let errorCount = 0
  let activeTool: ToolActivity | undefined
  for (const item of items) {
    if (item.message.errorMessage?.trim()) errorCount++
    for (const tool of item.message.tools ?? []) {
      toolCount++
      if (tool.state === 'error') errorCount++
      if (tool.state === 'running') activeTool = tool
    }
  }
  return { stepCount: items.length, toolCount, errorCount, activeTool, latestMessage: items.at(-1)?.message }
}

/** Collect base64 image data URIs referenced across a conversation's messages. */
export function collectMessageImageSources(messages: readonly ChatMessage[]): Record<string, string> {
  const sources: Record<string, string> = {}
  for (const message of messages) {
    for (const image of message.images ?? []) {
      sources[image.id] = `data:${image.mediaType};base64,${image.data}`
    }
  }
  return sources
}

/**
 * Shared projection converting raw chat messages into intermediate/tail items with widgets.
 * Used identically by both the main conversation view and sub-agent side panel.
 */
export function projectConversationItems(
  rawMessages: readonly ChatMessage[],
  options: { running?: boolean; activeTurnStartId?: string } = {}
): ConversationProcessItem[] {
  const messages = rawMessages.filter((message) =>
    !isHiddenSystemUserMessage(message) || isScheduledRunPromptMessage(message))
  const afterVerificationIds = new Set<string>()
  let afterVerification = false
  for (const message of rawMessages) {
    if (isHiddenSystemUserMessage(message)) {
      if (isVerificationPromptUserMessage(message)) afterVerification = true
      continue
    }
    if (message.role === 'user') afterVerification = false
    else if (message.role === 'assistant' && afterVerification) afterVerificationIds.add(message.id)
  }
  const isRunning = options.running === true
  const lastUserIndex = messages.findLastIndex((m) => m.role === 'user' && !isInternalUserMessage(m))
  const turnWidgets = widgetsAtTurnTails(messages, {
    running: isRunning,
    startMessageId: options.activeTurnStartId
  })

  return messages.map((message, index) => {
    let showFooter = false
    let isIntermediate = false
    if (message.role === 'assistant') {
      const inActiveRunningTurn = isRunning && (lastUserIndex < 0 || index >= lastUserIndex)
      let hasLaterAssistant = false
      for (let j = index + 1; j < messages.length; j++) {
        const next = messages[j]
        if (!next || next.role === 'user') break
        if (next.role === 'assistant') {
          hasLaterAssistant = true
          break
        }
      }
      if (hasLaterAssistant) {
        isIntermediate = true
      }
      if (!inActiveRunningTurn && (Boolean(message.content?.trim()) || Boolean(message.errorMessage?.trim()))) {
        showFooter = !hasLaterAssistant
      }
    }
    return { message, showFooter, isIntermediate, widgets: turnWidgets.get(message.id) ?? [],
      ...(afterVerificationIds.has(message.id) ? { afterVerification: true } : {}) }
  })
}

export interface ConversationProjection {
  items: ConversationProcessItem[]
  turns: ConversationTurnProjection[]
  imageSources: Record<string, string>
}

/**
 * Unified turn projection for both the main chat window and sub-agent side panel,
 * ensuring intermediate work collapsing, widgets, and image sources stay identical.
 */
export function buildConversationProjection(
  messages: readonly ChatMessage[],
  options: ConversationProcessOptions = {}
): ConversationProjection {
  const items = projectConversationItems(messages, options)
  const turns = projectConversationTurns(items, {
    running: options.running,
    assistantId: options.assistantId,
    activeTurnStartId: options.activeTurnStartId
  })
  return {
    items,
    turns,
    imageSources: collectMessageImageSources(messages)
  }
}
