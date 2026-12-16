import type { RuntimeSession } from './app-helpers'

export type SubAgentHistoryRequest = (method: string, params: Record<string, unknown>) => Promise<{ data: string }>

export type SubAgentHistoryRow = RuntimeSession['messages'][number] & {
  startsTurn?: boolean
  subAgentRunId?: string
}

export type SubAgentHistorySession = Omit<RuntimeSession, 'messages'> & {
  messages: SubAgentHistoryRow[]
  history?: {
    before: string | null
    after: string
    version: string
    moreAfter: boolean
    reset: boolean
  }
}

export type SubAgentHistoryCursor = { version: string } & ({ before: string } | { after: string })

export async function requestSubAgentHistoryPage(
  request: SubAgentHistoryRequest,
  scope: Record<string, unknown>,
  id: string,
  parentSessionId: string,
  cursor?: SubAgentHistoryCursor
): Promise<SubAgentHistorySession> {
  const { data } = await request('session.get', { ...scope, id, history: { limit: 64, ...cursor } })
  const session = JSON.parse(data) as SubAgentHistorySession
  if (!session || session.id !== id || !Array.isArray(session.messages)
    || (session.parentSessionId != null && session.parentSessionId !== parentSessionId)) {
    throw new Error('无法读取子 Agent 的对话记录。')
  }
  return session
}
