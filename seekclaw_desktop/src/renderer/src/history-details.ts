import type { ChatMessage, HistoryDetailReference, ImageAttachment, ToolActivity } from './types'

type DetailKind = 'image' | 'toolInput' | 'toolResult' | 'diff'
export type HistoryDetailFactory = (messageId: string, kind: DetailKind, index?: number) => HistoryDetailReference

export function createHistoryDetails(sessionId: string, scope: Record<string, unknown>) {
  const cached = new Map<string, { value: Record<string, unknown>; size: number }>()
  const pending = new Map<string, Promise<Record<string, unknown>>>()
  const references = new Map<string, HistoryDetailReference>()
  const maxChars = 8 * 1024 * 1024
  let size = 0
  let active = true
  const stale = () => new Error('会话历史已更新，请重试。')

  const factory: HistoryDetailFactory = (messageId, kind, index) => {
    const key = `${messageId}/${kind}/${index ?? ''}`
    const existing = references.get(key)
    if (existing) return existing
    const reference: HistoryDetailReference = {
      async read() {
        if (!active) throw stale()
        const hit = cached.get(key)
        if (hit) {
          cached.delete(key)
          cached.set(key, hit)
          return hit.value
        }
        const inFlight = pending.get(key)
        if (inFlight) return inFlight
        const request = window.seekclaw.daemon.request('session.history.detail', { ...scope, id: sessionId, messageId, kind, index })
          .then(({ data }) => {
            if (!active) throw stale()
            const value = JSON.parse(data) as Record<string, unknown>
            if (data.length <= maxChars) {
              while (size + data.length > maxChars || cached.size >= 128) {
                const oldest = cached.keys().next().value!
                size -= cached.get(oldest)!.size
                cached.delete(oldest)
              }
              size += data.length
              cached.set(key, { value, size: data.length })
            }
            return value
          }).finally(() => pending.delete(key))
        pending.set(key, request)
        return request
      }
    }
    references.set(key, reference)
    return reference
  }
  return {
    factory,
    invalidate() {
      active = false
      cached.clear()
      pending.clear()
      references.clear()
    }
  }
}

export async function readHistoryImage(image: ImageAttachment): Promise<ImageAttachment> {
  const data = image.data || (await image.historyData?.read())?.data
  if (typeof data !== 'string' || !data) throw new Error('无法读取历史图片。')
  const { historyData: _reference, ...attachment } = image
  return { ...attachment, data }
}

export function loadMessageHistoryImages(message: ChatMessage): Promise<ImageAttachment[]> {
  return Promise.all((message.images ?? []).map((image) => image.historyData ? readHistoryImage(image) : image))
}

export async function readHistoryToolDiff(tool: ToolActivity): Promise<string | undefined> {
  if (tool.diff) return tool.diff
  const deferred = await tool.historyDiff?.read()
  return typeof deferred?.diff === 'string' ? deferred.diff : undefined
}

export async function readHistoryTool(tool: ToolActivity): Promise<ToolActivity> {
  if (!tool.historyInput && !tool.historyResult && !tool.historyDiff) return tool
  const [input, result, diff] = await Promise.all([
    tool.historyInput?.read(), tool.historyResult?.read(), readHistoryToolDiff(tool)
  ])
  return {
    ...tool,
    input: typeof input?.input === 'string' ? input.input : tool.input,
    output: typeof result?.output === 'string' ? result.output : tool.output,
    content: Array.isArray(result?.content) ? result.content : tool.content,
    structuredContent: result?.structuredContent ?? tool.structuredContent,
    metadata: result?.metadata && typeof result.metadata === 'object'
      ? result.metadata as Record<string, unknown> : tool.metadata,
    diff
  }
}
