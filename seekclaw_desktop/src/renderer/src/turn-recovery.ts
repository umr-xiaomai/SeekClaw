import { inputKey, readInput, saveInput, saveQueue } from './local-inputs'
import type { ChatMessage, ThreadItem } from './types'

export interface TurnSnapshot {
  status: 'running' | 'done' | 'paused' | 'cancelled' | 'error' | 'unknown' | 'interrupted'
  revision?: number
  inputStored?: boolean
  step?: number
  text?: string
  phase?: string
  tools?: { callId: string; name: string }[]
}

const notices: Record<Exclude<TurnSnapshot['status'], 'running'>, string> = {
  done: '',
  paused: '本轮执行已暂停',
  cancelled: '本轮执行已取消',
  error: '本轮执行出错',
  interrupted: '运行时已重启，本轮执行中断',
  unknown: '未确认上次提交，请检查会话后再发送'
}

export function restoreQueue(thread: ThreadItem): void {
  if (thread.queuedMessages) return
  const restored = readInput('queue', inputKey(thread))
  if (!restored?.length) return
  thread.queuedMessages = [...restored]
  thread.queueHeld = true
}

export function holdQueue(thread: ThreadItem): void {
  if (thread.queuedMessages?.length) thread.queueHeld = true
}

interface RecoveryContext {
  connected: () => boolean
  owns: (thread: ThreadItem) => boolean
  read: (thread: ThreadItem, clientTurnId: string, revision?: number) => Promise<TurnSnapshot>
  reload: (thread: ThreadItem) => Promise<void>
}

// A receipt is a status query, never a replay of the original request. Only
// disconnected turns are polled. Healthy chats continue to use daemon events.
export function createTurnRecovery(context: RecoveryContext) {
  const active = new Map<ThreadItem, { timer?: ReturnType<typeof setTimeout> }>()
  function stop(): void {
    for (const entry of active.values()) clearTimeout(entry.timer)
    active.clear()
  }

  function reconcile(thread: ThreadItem): void {
    const key = inputKey(thread)
    const pending = readInput('pending', key)
    if (!pending || !thread.sessionId || thread.activeTurnToken || active.has(thread) || !context.connected()) return
    const { clientTurnId, message } = pending
    const entry: { timer?: ReturnType<typeof setTimeout> } = {}
    active.set(thread, entry)
    holdQueue(thread)
    thread.recoveringTurn = clientTurnId
    thread.recoveryNotice = '正在确认上次提交'
    let revision: number | undefined
    let step: number | undefined
    let failures = 0
    const current = () => active.get(thread) === entry && context.connected() && context.owns(thread)
      && !thread.activeTurnToken && inputKey(thread) === key && readInput('pending', key)?.clientTurnId === clientTurnId
    function release(): void {
      if (active.get(thread) === entry) active.delete(thread)
    }
    async function poll(): Promise<void> {
      if (!current()) return release()
      try {
        const snapshot = await context.read(thread, clientTurnId, revision)
        if (!current()) return release()
        const unconfirmed = snapshot.status === 'unknown' || snapshot.inputStored === false
        if (!unconfirmed && message && thread.queuedMessages?.some(item => item.id === message.id)) {
          thread.queuedMessages = thread.queuedMessages.filter(item => item.id !== message.id)
          if (!thread.queuedMessages.length) thread.queueHeld = false
          saveQueue(thread)
        }
        if (snapshot.status !== 'running') {
          thread.running = false
          thread.phase = undefined
          thread.assistantId = undefined
          await context.reload(thread)
          if (!current()) return release()
          if (unconfirmed && message) {
            thread.queuedMessages ??= []
            if (!thread.queuedMessages.some(item => item.id === message.id))
              thread.queuedMessages.unshift(message)
            holdQueue(thread)
            saveQueue(thread)
          }
          thread.recoveryNotice = unconfirmed && message && snapshot.status !== 'unknown'
            ? '上次提交未写入会话，已放回待发队列' : notices[snapshot.status]
          thread.recoveringTurn = undefined
          void saveInput('pending', key)
          return release()
        }
        if (revision === undefined || snapshot.step !== undefined && snapshot.step !== step) {
          thread.running = false
          await context.reload(thread)
          if (!current()) return release()
          step = snapshot.step
        }
        thread.running = true
        thread.recoveryNotice = '已连接到正在执行的任务'
        if (snapshot.text !== undefined) {
          thread.phase = snapshot.phase || '正在执行'
          const id = `recover:${clientTurnId}`
          const preview: ChatMessage = {
            id, role: 'assistant', content: snapshot.text, state: snapshot.text ? 'streaming' : 'thinking',
            createdAt: Date.now(), tools: (snapshot.tools ?? []).map(tool => ({
              ...tool, id: tool.callId, state: 'running'
            }))
          }
          const previous = thread.messages.find(item => item.id === id)
          if (previous) Object.assign(previous, preview, { createdAt: previous.createdAt })
          else thread.messages.push(preview)
          thread.assistantId = id
        }
        revision = snapshot.revision
        failures = 0
        entry.timer = setTimeout(poll, 1200)
      } catch {
        if (!current()) return release()
        if (++failures < 4) {
          entry.timer = setTimeout(poll, failures * 1000)
          return
        }
        thread.recoveryNotice = '暂时无法确认上次提交'
        release()
      }
    }
    void poll()
  }
  return { reconcile, stop }
}
