import type { ModelReasoningCapabilities, ResolvedModelReasoning } from './model-reasoning'
import { parseConversationWidgets } from './conversation-widgets'
import { countDiffLines } from './diff-parser'
import { isInternalUserMessage } from './internal-messages'
import type { HistoryDetailFactory } from './history-details'
import type {
  ChatMessage,
  FileAttachment,
  ImageAttachment,
  ProjectItem,
  QueuedMessage,
  ThreadItem,
  ThreadStats,
  ToolActivity
} from './types'

// Vue reactive proxies cannot be structured-cloned by Electron IPC; copy the
// attachments into plain objects at the IPC boundary so requests reach the
// daemon instead of failing with a DataCloneError.
export function plainImages(images?: ImageAttachment[]): ImageAttachment[] {
  return (images ?? []).map((image) => ({
    id: image.id,
    name: image.name,
    mediaType: image.mediaType,
    data: image.data,
    sizeBytes: image.sizeBytes,
    path: image.path
  }))
}

export function plainWorkspaceFolders(folders?: readonly string[] | null): string[] {
  return [...(folders ?? [])].map((folder) => String(folder))
}

import { formatSshWorkspacePath, isSshWorkspacePath, parseSshWorkspacePath } from '../../shared/ssh'

export const makeId = (): string => crypto.randomUUID()
export const pathName = (path: string): string => {
  const ssh = parseSshWorkspacePath(path)
  if (ssh) {
    if (ssh.remotePath === '~' || ssh.remotePath === '/') return ssh.remotePath
    return ssh.remotePath.replace(/\/+$/, '').split('/').pop() || ssh.remotePath
  }
  return path.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || path
}
export const normalizePath = (path: string): string =>
  isSshWorkspacePath(path) ? path.trim().replace(/\/+$/, '') : path.replace(/\\/g, '/').replace(/\/$/, '').toLocaleLowerCase()
export const samePath = (left?: string, right?: string): boolean => Boolean(left && right && normalizePath(left) === normalizePath(right))
export function projectWorkspaceFolders(project: Pick<ProjectItem, 'path' | 'workspaceFolders'>): string[] {
  const folders = [project.path, ...(project.workspaceFolders ?? [])]
  const seen = new Set<string>()
  return folders.filter((folder) => {
    if (!folder) return false
    const key = normalizePath(folder)
    if (seen.has(key)) return false
    seen.add(key)
    return true
  })
}
export function projectContainsPath(project: Pick<ProjectItem, 'path' | 'workspaceFolders'>, path?: string): boolean {
  return Boolean(path && projectWorkspaceFolders(project).some((folder) => samePath(folder, path)))
}

export interface RuntimeSessionHeader {
  id: string
  title?: string
  titleSource?: ThreadItem['titleSource']
  workspace?: string
  parentSessionId?: string | null
  archived?: boolean
  createdAt: string
  updatedAt: string
  hasStarted?: boolean
  reasoningLevel?: string
  modelRef?: string | null
  approvalMode?: string | null
  networkEnabled?: boolean
  llmRounds?: number
  executionSteps?: number
  inputTokens?: number
  totalInputTokens?: number
  cachedInputTokens?: number
  outputTokens?: number
  outputElapsedMs?: number
}

export interface RuntimeSession extends RuntimeSessionHeader {
  executionWorkspace?: string
  worktree?: ThreadItem['worktree']
  messages: Array<{
    role: 'user' | 'assistant' | 'tool'
    text: string
    historyMessageId?: string
    transcriptIndex?: number
    images?: Array<ImageAttachment & { historyImageIndex?: number }>
    thinking?: string
    modelRef?: string
    finishReason?: string | null
    errorMessage?: string | null
    /** Legacy upload notice, ignored during hydration. */
    viewedImages?: Array<{ id: string; name: string }>
    contextCompacted?: boolean
    toolBatchId?: string
    toolCalls?: Array<{ id?: string; name: string; detail?: string; input?: string; historyInputIndex?: number }>
    toolCallId?: string
    toolName?: string
    toolSuccess?: boolean
    toolDiff?: string
    historyToolDiff?: boolean
    historyToolResult?: boolean
    toolAddedLines?: number
    toolRemovedLines?: number
    toolFilePath?: string
    toolContent?: Array<Record<string, unknown>> | null
    toolStructuredContent?: unknown
    toolMetadata?: Record<string, unknown> | null
    toolWidgets?: unknown
    timestamp?: number
  }>
}

export interface RuntimeWorkspace {
  path: string
  name: string
  mode: string
}

export interface RuntimeProject {
  id: string
  path: string
  name: string
  workspaceFolders?: string[]
  createdAt: string
  updatedAt: string
}

export interface RuntimeModelCatalogItem {
  configuredDefault?: boolean
  ref: string
  id?: string
  alias?: string
  displayName?: string
  active: boolean
  requestDefaultReasoningLevel?: string
  reasoning?: ResolvedModelReasoning
  capabilities?: ModelReasoningCapabilities & { vision?: boolean }
}

export { normalizeReasoningLevel } from './model-reasoning'

export function formatPromptWithFiles(content: string, files?: FileAttachment[]): string {
  if (!files || files.length === 0) return content

  const fileLines = files
    .map((file) => `- 文件名: "${file.name}" | 绝对路径: "${file.path}"`)
    .join('\n')

  const header = `[用户已附加以下本地文件。请直接根据任务需求调用相应的工具（如 read_file、bash 等）读取和处理这些文件，无需让用户手动提供文件路径]：\n${fileLines}`

  if (!content.trim()) {
    return `${header}\n\n请直接查看、分析并处理以上附加的文件。`
  }

  return `${header}\n\n用户指示：\n${content.trim()}`
}

export function parseAttachmentsFromText(rawText: string): { content: string; files: FileAttachment[] } {
  if (!rawText || !rawText.startsWith('[用户已附加以下本地文件')) {
    return { content: rawText, files: [] }
  }

  const files: FileAttachment[] = []
  const fileRegex = /- 文件名: "([^"]+)" \| 绝对路径: "([^"]+)"/g
  let match: RegExpExecArray | null
  while ((match = fileRegex.exec(rawText)) !== null) {
    const name = match[1] ?? ''
    const path = match[2] ?? ''
    if (!name || !path) continue
    const dot = name.lastIndexOf('.')
    const extension = dot >= 0 ? name.slice(dot + 1).toLowerCase() : ''
    files.push({
      id: `${name}:${path}`,
      name,
      path,
      sizeBytes: 0,
      extension
    })
  }

  const marker = '\n\n用户指示：\n'
  const defaultMarker = '\n\n请直接查看、分析并处理以上附加的文件。'
  let content = ''
  if (rawText.includes(marker)) {
    content = rawText.slice(rawText.indexOf(marker) + marker.length).trim()
  } else if (!rawText.includes(defaultMarker)) {
    content = ''
  }

  return { content, files }
}

export function getFileExtension(name: string): string {
  const dot = name.lastIndexOf('.')
  if (dot < 0 || dot === name.length - 1) return ''
  return name.slice(dot + 1).toLowerCase()
}

export function fileBadgeText(ext?: string): string {
  if (!ext) return 'FILE'
  const upper = ext.toUpperCase()
  if (upper.length <= 4) return upper
  return upper.slice(0, 3)
}

export function fileExtClass(ext?: string): string {
  const e = (ext || '').toLowerCase()
  if (e === 'pdf') return 'badge-pdf'
  if (['ts', 'js', 'py', 'cs', 'cpp', 'c', 'go', 'rs', 'java', 'vue', 'json', 'html', 'css', 'sql', 'sh', 'bat', 'ps1', 'dart'].includes(e)) return 'badge-code'
  if (['doc', 'docx', 'txt', 'md', 'rtf', 'odt'].includes(e)) return 'badge-doc'
  if (['xls', 'xlsx', 'csv', 'tsv'].includes(e)) return 'badge-sheet'
  if (['ppt', 'pptx'].includes(e)) return 'badge-slide'
  if (['zip', 'rar', '7z', 'tar', 'gz'].includes(e)) return 'badge-archive'
  if (['png', 'jpg', 'jpeg', 'webp', 'gif', 'svg', 'bmp', 'ico'].includes(e)) return 'badge-image'
  return 'badge-default'
}

/** Preserve in-memory child event state when saved messages replace live bubbles. */
export function mergeSubAgentActivities(messages: ChatMessage[], previous: ChatMessage[]): ChatMessage[] {
  const byMessageId = new Map(messages.filter((message) => message.role === 'assistant').map((message) => [message.id, message]))
  const byToolId = new Map<string, { message: ChatMessage; tool: ToolActivity }>()
  for (const message of messages) {
    if (message.role !== 'assistant') continue
    for (const tool of message.tools ?? []) {
      byToolId.set(tool.id, { message, tool })
      if (tool.callId) byToolId.set(tool.callId, { message, tool })
    }
  }
  for (const oldMessage of previous) {
    for (const oldTool of oldMessage.tools ?? []) {
      const tool = byToolId.get(oldTool.callId ?? oldTool.id)?.tool
      if (!tool) continue
      tool.batchId ??= oldTool.batchId
      tool.startedAt = oldTool.startedAt ?? tool.startedAt
      tool.finishedAt = oldTool.finishedAt ?? tool.finishedAt
    }
    for (const activity of oldMessage.subAgents ?? []) {
      const oldTool = oldMessage.tools?.find((tool) => tool.id === activity.sourceToolId || tool.callId === activity.sourceToolId)
      const source = activity.sourceToolId ? byToolId.get(activity.sourceToolId)
        ?? (oldTool?.callId ? byToolId.get(oldTool.callId) : undefined) : undefined
      const target = source?.message ?? byMessageId.get(oldMessage.id)
      if (!target) continue
      target.subAgents ??= []
      if (target.subAgents.some((agent) => agent.id === activity.id && agent.runId === activity.runId)) continue
      target.subAgents.push({ ...activity, sourceToolId: source?.tool.id ?? activity.sourceToolId })
    }
  }
  const eventIds = new Set(messages.flatMap((message) => (message.subAgentEvents ?? []).map((event) => event.id)))
  const oldTools = new Map(previous.flatMap((message) => (message.tools ?? []).map((tool) => [tool.id, tool] as const)))
  for (const oldMessage of previous) {
    if (!oldMessage.subAgentEvents?.length) continue
    const toolAnchor = oldMessage.tools?.map((tool) => byToolId.get(tool.callId ?? tool.id)).find(Boolean)?.message
    const contentAnchors = oldMessage.content.trim()
      ? messages.filter((message) => message.role === 'assistant' && message.content === oldMessage.content) : []
    for (const event of oldMessage.subAgentEvents) {
      if (eventIds.has(event.id)) continue
      const oldTool = event.agent.sourceToolId ? oldTools.get(event.agent.sourceToolId) : undefined
      const source = event.agent.sourceToolId ? byToolId.get(event.agent.sourceToolId)
        ?? (oldTool?.callId ? byToolId.get(oldTool.callId) : undefined) : undefined
      // Prefer the receiving message over the launch tool, so completion remains
      // after the parent's intervening work when runtime ids replace live ids.
      const target = byMessageId.get(oldMessage.id) ?? toolAnchor
        ?? (contentAnchors.length === 1 ? contentAnchors[0] : undefined) ?? source?.message
      if (!target) continue
      target.subAgentEvents ??= []
      target.subAgentEvents.push({ ...event, agent: { ...event.agent, sourceToolId: source?.tool.id ?? event.agent.sourceToolId } })
      target.subAgentEvents.sort((left, right) => left.createdAt - right.createdAt)
      eventIds.add(event.id)
    }
  }
  return messages
}

/** Retain the keys of matching live messages when the daemon saves a turn. */
function retainLiveMessageIds(messages: ChatMessage[], previous: ChatMessage[], sessionId: string): void {
  if (!previous.length) return
  const oldMessages = previous.filter((message) => !isInternalUserMessage(message))
  const byHistoryId = new Map(oldMessages.flatMap((message) => message.historyMessageId
    ? [[message.historyMessageId, message] as const] : []))
  let visibleIndex = 0
  for (const message of messages) {
    if (isInternalUserMessage(message)) continue
    const stored = message.historyMessageId ? byHistoryId.get(message.historyMessageId) : undefined
    const old = oldMessages[visibleIndex++]
    if (stored) {
      message.id = stored.id
      continue
    }
    // Stored ids use raw transcript positions. Only carry renderer ids across
    // snapshots so a shifted stored id cannot collide with a different row.
    if (!old || old.historyMessageId || old.role !== message.role || old.id.startsWith(`${sessionId}:`)) continue
    const sameCall = message.tools?.some((tool) => old.tools?.some((previousTool) => previousTool.id === tool.id))
    const sameText = Boolean(message.content) && old.content === message.content
    const sameAttachment = message.images?.some((image) => old.images?.some((previousImage) => previousImage.id === image.id))
    if (sameCall || sameText || sameAttachment) message.id = old.id
  }
}

function validTranscriptTime(value: number | undefined): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : undefined
}

export function historyMessageKey(sessionId: string, reference: string): string {
  return `${sessionId}:history:${reference}`
}

export function hydrateMessages(saved: RuntimeSession, previous: ChatMessage[] = [], detail?: HistoryDetailFactory): ChatMessage[] {
  const messages: ChatMessage[] = []
  const resultCallIds = new Set<string>()
  let assistant: ChatMessage | undefined
  let orphan: ChatMessage | undefined
  let batchId: string | undefined
  saved.messages.forEach((item, index) => {
    const position = item.transcriptIndex ?? index
    const reference = item.historyMessageId
    const id = reference ? historyMessageKey(saved.id, reference) : `${saved.id}:${position}`
    const timestamp = validTranscriptTime(item.timestamp)
    const createdAt = timestamp ?? new Date(saved.createdAt).getTime() + position
    if (item.role === 'tool') {
      // A page can start inside a tool exchange. Rehydrating with the older
      // assistant row uses the original calls and no longer needs this bubble.
      let owner = assistant ?? orphan
      if (!owner) {
        owner = orphan = { id, historyMessageId: reference, transcriptIndex: position, role: 'assistant',
          content: '', state: 'done', createdAt }
        messages.push(owner)
      }
      const tools = owner.tools ??= []
      const callId = item.toolCallId?.trim() ? item.toolCallId : undefined
      const toolName = item.toolName
      const matchedById = callId ? tools.find((activity) => activity.callId === callId) : undefined
      // Legacy results can match by name when either side lacks an id.
      const tool = matchedById ?? (toolName ? tools.find((activity) =>
        activity.state === 'interrupted'
        && (!activity.callId || (!callId && !resultCallIds.has(activity.callId)))
        && activity.name.toLowerCase() === toolName.toLowerCase()) : undefined)
      const name = tool?.name || toolName || (orphan ? 'tool' : undefined)
      if (!name) return
      const hydrated: ToolActivity = tool ?? {
        id: callId ?? `${saved.id}:tool:${position}`,
        callId,
        name,
        state: 'done'
      }
      hydrated.callId ??= callId
      hydrated.finishedAt = timestamp
      hydrated.batchId ??= batchId ?? item.toolBatchId
      hydrated.state = item.toolSuccess === false ? 'error' : 'done'
      hydrated.output = item.text
      hydrated.content = item.toolContent ?? undefined
      hydrated.structuredContent = item.toolStructuredContent ?? undefined
      hydrated.metadata = item.toolMetadata ?? undefined
      hydrated.widgets = parseConversationWidgets(item.toolWidgets)
      if (reference && detail) {
        if (item.historyToolResult) hydrated.historyResult = detail(reference, 'toolResult')
        if (item.historyToolDiff) hydrated.historyDiff = detail(reference, 'diff')
      }
      hydrated.addedLines = item.toolAddedLines
      hydrated.removedLines = item.toolRemovedLines
      if (item.toolFilePath) {
        hydrated.filePath = item.toolFilePath
        if (!hydrated.detail) hydrated.detail = item.toolFilePath
      }
      if (item.toolDiff) {
        hydrated.diff = item.toolDiff
        const counts = countDiffLines(item.toolDiff)
        hydrated.addedLines = counts.addedLines
        hydrated.removedLines = counts.removedLines
      }
      if (!hydrated.detail && item.text && !item.text.includes('\n')) {
        hydrated.detail = item.text
      }
      if (!tool) tools.push(hydrated)
      return
    }

    orphan = undefined
    let messageContent = item.text
    let messageFiles: FileAttachment[] | undefined
    if (item.role === 'user' && item.text) {
      const parsed = parseAttachmentsFromText(item.text)
      messageContent = parsed.content
      if (parsed.files.length > 0) messageFiles = parsed.files
    }

    const message: ChatMessage = {
      id,
      historyMessageId: reference,
      transcriptIndex: position,
      role: item.role,
      content: messageContent,
      images: item.images?.map(({ historyImageIndex, ...image }) =>
        reference && detail && historyImageIndex !== undefined
          ? { ...image, historyData: detail(reference, 'image', historyImageIndex) } : image),
      files: messageFiles,
      thinking: item.thinking,
      modelRef: item.modelRef,
      contextCompacted: item.contextCompacted,
      finishReason: item.finishReason ?? undefined,
      tools: item.toolCalls?.map((call, callIndex) => {
        const callId = call.id?.trim() ? call.id : undefined
        return {
          id: callId ?? `${saved.id}:tool-call:${position}:${callIndex}`,
          callId,
          batchId: item.toolBatchId,
          // A synthetic exchange is saved after execution. Its assistant timestamp is not a launch time.
          startedAt: item.toolBatchId?.startsWith('internal:ultra:') ? undefined : validTranscriptTime(item.timestamp),
          name: call.name,
          detail: call.detail,
          input: call.input,
          historyInput: reference && detail && call.historyInputIndex !== undefined
            ? detail(reference, 'toolInput', call.historyInputIndex) : undefined,
          // The assistant requested this call. Only a tool result confirms that it settled.
          state: 'interrupted'
        }
      }),
      state: item.role === 'assistant'
        ? (item.errorMessage || item.finishReason === 'error' ? 'error' : 'done')
        : undefined,
      errorMessage: item.errorMessage ?? undefined,
      createdAt
    }
    messages.push(message)

    if (item.role !== 'assistant') return
    assistant = message
    batchId = item.toolBatchId
    resultCallIds.clear()
    if (!item.toolCalls?.length) return
    // Reserve the calls with exact matches before handling an earlier result without an id.
    for (let next = index + 1; next < saved.messages.length; next++) {
      const following = saved.messages[next]!
      if (following.role === 'assistant') break
      if (following.role === 'tool' && following.toolCallId) resultCallIds.add(following.toolCallId)
    }
  })
  retainLiveMessageIds(messages, previous, saved.id)
  return mergeSubAgentActivities(messages, previous)
}

export function sessionStats(saved: RuntimeSession): ThreadStats {
  const assistantCount = saved.messages.filter((item) => item.role === 'assistant').length
  return {
    llmRounds: saved.llmRounds || assistantCount,
    executionSteps: saved.executionSteps || assistantCount,
    inputTokens: saved.inputTokens ?? 0,
    totalInputTokens: saved.totalInputTokens ?? 0,
    cachedInputTokens: saved.cachedInputTokens ?? 0,
    outputTokens: saved.outputTokens ?? 0,
    outputElapsedMs: saved.outputElapsedMs ?? 0
  }
}

export function daemonErrorDetail(error: unknown): string {
  const message = error instanceof Error ? error.message : String(error)
  return message.replace(/^Error invoking remote method 'daemon:request': (?:Error: )?/, '')
}

export function sessionScope(thread: ThreadItem, project?: ProjectItem): Record<string, unknown> {
  if (thread.projectId && project) return { workspace: project.path }
  if (thread.sshConnectionId) return { workspace: formatSshWorkspacePath(thread.sshConnectionId, '~') }
  return { global: true }
}

export function messageMatches(message: ChatMessage, query: string): boolean {
  const normalized = query.trim().toLocaleLowerCase()
  if (!normalized) return true
  return message.content.toLocaleLowerCase().includes(normalized)
    || Boolean(message.errorMessage?.toLocaleLowerCase().includes(normalized))
}

export function phaseLabel(status: string): string {
  const s = status.toLocaleLowerCase()
  if (s.includes('compacting')) return '压缩记忆'
  if (s.includes('verifying')) return '构建验证'
  if (s.includes('preparing tool call')) return '准备工具调用'
  if (s.includes('truncated')) return '自动续写'
  if (s.includes('extending')) return '自动续步'
  if (s.includes('summarizing')) return '总结成果'
  if (s.includes('thinking')) return '思考中'
  return status
}

export function queuedMessagePreview(message: QueuedMessage): string {
  const text = message.content.trim().replace(/\s+/g, ' ')
  if (text) return text.length > 120 ? `${text.slice(0, 120)}…` : text
  if (message.files?.length) {
    return `发送 ${message.files.length} 个附件文件`
  }
  return message.images.length > 1 ? `发送 ${message.images.length} 张图片` : '发送图片'
}

export function queuedImageUrl(image?: ImageAttachment): string {
  return image ? `data:${image.mediaType};base64,${image.data}` : ''
}

export function formatTokenCount(tokens?: number): string {
  const count = tokens || 1000000
  if (count >= 1_000_000) {
    const inMillions = count / 1_000_000
    const formatted = inMillions % 1 === 0 ? inMillions.toString() : inMillions.toFixed(2).replace(/\.?0+$/, '')
    return `${formatted}M`
  }
  if (count >= 1000) {
    const inThousands = count / 1000
    const formatted = inThousands % 1 === 0 ? inThousands.toString() : Math.round(inThousands).toString()
    return `${formatted}k`
  }
  return count.toString()
}

export function formatModelName(name?: string): string {
  if (!name) return '未配置模型'
  const trimmed = name.trim()
  if (!trimmed) return '未配置模型'
  // Model references are providerId/modelId; the model id itself may contain '/'.
  const separator = trimmed.indexOf('/')
  if (separator > 0 && separator < trimmed.length - 1) return trimmed.slice(separator + 1)
  return trimmed
}

export function formatRelativeTime(timestamp?: number, now = Date.now()): string {
  if (!timestamp || !Number.isFinite(timestamp)) return ''
  const diffMs = Math.max(0, now - timestamp)
  const minutes = Math.floor(diffMs / 60_000)
  if (minutes < 1) return '刚刚'
  if (minutes < 60) return `${minutes}分钟前`
  const hours = Math.floor(minutes / 60)
  if (hours < 24) return `${hours}小时前`
  const days = Math.floor(hours / 24)
  if (days < 30) return `${days}天前`
  return formatMessageTime(timestamp)
}

export function formatMessageTime(timestamp?: number): string {
  if (!timestamp) return ''
  const date = new Date(timestamp)
  if (isNaN(date.getTime())) return ''
  const month = date.getMonth() + 1
  const day = date.getDate()
  const hours = date.getHours()
  const minutes = date.getMinutes().toString().padStart(2, '0')
  return `${month}月${day}日 ${hours}:${minutes}`
}

export const SIDEBAR_WIDTH_STORAGE_KEY = 'seekclaw-sidebar-width-v2'
export const DEFAULT_SIDEBAR_WIDTH = 240
export const MIN_SIDEBAR_WIDTH = 180
export const MAX_SIDEBAR_WIDTH = 640

export function loadStoredSidebarWidth(storage?: Pick<Storage, 'getItem' | 'setItem'>): number {
  const store = storage ?? (typeof localStorage !== 'undefined' ? localStorage : null)
  if (!store) return DEFAULT_SIDEBAR_WIDTH
  try {
    const rawV2 = store.getItem(SIDEBAR_WIDTH_STORAGE_KEY)
    if (rawV2) {
      const val = Number(rawV2)
      if (Number.isFinite(val) && val >= MIN_SIDEBAR_WIDTH && val <= MAX_SIDEBAR_WIDTH) {
        return val
      }
    }
    const rawV1 = store.getItem('seekclaw-sidebar-width-v1')
    if (rawV1) {
      const val = Number(rawV1)
      if (Number.isFinite(val) && val >= MIN_SIDEBAR_WIDTH && val <= MAX_SIDEBAR_WIDTH && val !== 300) {
        store.setItem(SIDEBAR_WIDTH_STORAGE_KEY, String(val))
        return val
      }
    }
    return DEFAULT_SIDEBAR_WIDTH
  } catch {
    return DEFAULT_SIDEBAR_WIDTH
  }
}

