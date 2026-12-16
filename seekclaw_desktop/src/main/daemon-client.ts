import { EventEmitter } from 'node:events'
import { createConnection, type Socket } from 'node:net'
import { isAcpHistoryConfirmationRequired, isAcpMethod } from '../shared/acp.js'
import type { DaemonMessage, DaemonRequestOptions, DaemonState } from '../shared/ipc.js'
import { finishesQuestionTurn, parseQuestionRequest, parseQuestionResolved, type UserQuestion } from '../shared/user-questions.js'

interface PendingRequest {
  method: string
  localAcpChat: boolean
  desktopNativeChat: boolean
  answerQuestionId?: string
  resolve: (message: DaemonMessage) => void
  reject: (error: Error) => void
  /** Safety net that rejects the request if the daemon never answers at all. */
  idleTimer?: NodeJS.Timeout
}

const TERMINAL_EVENTS = new Set(['pong', 'result', 'done', 'cancelled', 'error', 'bye'])

export class DaemonClient extends EventEmitter {
  private socket: Socket | null = null
  private bufferChunks: string[] = []
  private nextId = 1
  private connecting: Promise<DaemonState> | null = null
  private readonly pending = new Map<number, PendingRequest>()
  // Keep ACP response routing even if the caller has already timed out.
  private readonly localAcpRequests = new Map<number, string>()
  private readonly questions = new Map<string, { question: UserQuestion; desktopEvent?: DaemonMessage }>()

  constructor(readonly endpoint: string) {
    super()
  }

  get state(): DaemonState {
    return { connected: this.socket?.readyState === 'open', endpoint: this.endpoint }
  }

  desktopPendingQuestions(): DaemonMessage[] {
    if (!this.state.connected) return []
    return [...this.questions.values()].flatMap(({ desktopEvent }) => desktopEvent ? [desktopEvent] : [])
  }

  desktopQuestionEvent(message: DaemonMessage): DaemonMessage | undefined {
    const question = parseQuestionRequest(message)
    return question ? this.questions.get(question.questionId)?.desktopEvent : undefined
  }

  async connect(): Promise<DaemonState> {
    if (this.socket?.readyState === 'open') return this.state
    if (this.connecting) return this.connecting

    this.connecting = new Promise<DaemonState>((resolve) => {
      const socket = createConnection(this.endpoint)
      let settled = false

      let timer: NodeJS.Timeout | null = setTimeout(() => {
        timer = null
        try {
          socket.destroy()
        } catch {}
        finish({ connected: false, endpoint: this.endpoint, error: 'Connection timed out' })
      }, 2500)

      const finish = (state: DaemonState): void => {
        if (settled) return
        settled = true
        if (timer) {
          clearTimeout(timer)
          timer = null
        }
        this.connecting = null
        this.emit('state', state)
        resolve(state)
      }

      socket.setEncoding('utf8')
      socket.once('connect', () => {
        this.socket = socket
        this.bindSocket(socket)
        finish({ connected: true, endpoint: this.endpoint })
      })
      socket.once('timeout', () => {
        socket.destroy()
        finish({ connected: false, endpoint: this.endpoint, error: 'Connection timed out' })
      })
      socket.once('error', (error) => {
        finish({ connected: false, endpoint: this.endpoint, error: error.message })
      })
    })

    return this.connecting
  }

  disconnect(): void {
    this.socket?.destroy()
    this.socket = null
    this.bufferChunks = []
    this.rejectPending(new Error('Daemon disconnected'))
    this.emit('state', { connected: false, endpoint: this.endpoint } satisfies DaemonState)
  }

  async request(
    method: string,
    params: Record<string, unknown> = {},
    options: DaemonRequestOptions = {}
  ): Promise<DaemonMessage> {
    let answerQuestionId: string | undefined
    if (method === 'agent.answer') {
      if (this.socket?.readyState !== 'open' || typeof params.questionId !== 'string'
        || !this.questions.has(params.questionId)) throw new Error('此问题已不再等待回答')
      answerQuestionId = params.questionId
    } else {
      const state = await this.connect()
      if (!state.connected || !this.socket)
        throw new Error(state.error ?? `Unable to connect to ${this.endpoint}`)
    }

    const id = this.nextId++
    const timeoutMs = options.timeoutMs ?? 60_000
    return new Promise<DaemonMessage>((resolve, reject) => {
      const localAcpChat = method === 'chat' && params.clientSurface === 'desktop' && params.expectedBackend === 'acp'
      const desktopNativeChat = method === 'chat' && params.clientSurface === 'desktop' && !localAcpChat
      const pending: PendingRequest = { method, localAcpChat, desktopNativeChat, answerQuestionId, resolve, reject }
      this.pending.set(id, pending)
      if (isAcpMethod(method)) this.localAcpRequests.set(id, method)
      // A request that never produces any event (for example a chat turn the
      // daemon never started) must not leave the UI waiting forever. Any first
      // event or terminal response clears the timer; the turn is then confirmed
      // to be running and may legitimately take minutes.
      pending.idleTimer = setTimeout(() => {
        if (this.pending.delete(id) === false) return
        const detail = `请求超时：Runtime 在 ${Math.round(timeoutMs / 1000)} 秒内未响应 (${method})`
        const isChatRequest = method === 'chat' || method === 'agent.runTurn' || method === 'agent/runTurn'
        if (isChatRequest) {
          const sessionId = typeof params.sessionId === 'string' ? params.sessionId : undefined
          // Surface a terminal event locally. Custom Error properties do not survive
          // Electron IPC, so this event is also how the renderer learns the request id
          // that must be treated as finished when late daemon events arrive.
          this.emit('event', {
            id,
            event: 'error',
            data: detail,
            requestMethod: method,
            ...(sessionId ? { sessionId } : {})
          } satisfies DaemonMessage)
          const surface = params.clientSurface
          this.cancelTurn(id, surface === 'desktop' || surface === 'lan' ? surface : undefined)
        }
        const error = new Error(detail) as Error & { requestId?: number }
        error.requestId = id
        reject(error)
      }, timeoutMs)

      this.socket!.write(`${JSON.stringify({ id, method, params })}\n`, (error) => {
        if (!error) return
        if (pending.idleTimer) clearTimeout(pending.idleTimer)
        this.pending.delete(id)
        this.localAcpRequests.delete(id)
        reject(error)
      })
    })
  }

  private bindSocket(socket: Socket): void {
    socket.on('data', (chunk: string) => {
      if (this.socket === socket) this.consume(chunk)
    })
    socket.on('close', () => {
      if (this.socket !== socket) return
      this.socket = null
      this.bufferChunks = []
      this.rejectPending(new Error('Daemon connection closed'))
      this.emit('state', { connected: false, endpoint: this.endpoint } satisfies DaemonState)
    })
    socket.on('error', (error) => {
      if (this.socket !== socket) return
      this.socket = null
      this.bufferChunks = []
      socket.destroy()
      this.rejectPending(new Error(`Daemon connection failed: ${error.message}`))
      this.emit('state', {
        connected: false,
        endpoint: this.endpoint,
        error: error.message
      } satisfies DaemonState)
    })
  }

  private consume(chunk: string): void {
    let start = 0
    let newline = chunk.indexOf('\n')
    while (newline >= 0) {
      const part = chunk.slice(start, newline)
      let line: string
      if (this.bufferChunks.length === 0) {
        line = part.trim()
      } else {
        this.bufferChunks.push(part)
        line = this.bufferChunks.join('').trim()
        this.bufferChunks = []
      }
      if (line) this.consumeLine(line)
      start = newline + 1
      newline = chunk.indexOf('\n', start)
    }
    if (start < chunk.length) {
      this.bufferChunks.push(chunk.slice(start))
    }
  }

  private consumeLine(line: string): void {
    let message: DaemonMessage
    try {
      message = JSON.parse(line) as DaemonMessage
    } catch {
      return
    }

    const request = this.pending.get(message.id)
    if (request?.idleTimer) {
      clearTimeout(request.idleTimer)
      request.idleTimer = undefined
    }
    delete message.requestMethod
    const requestMethod = request?.method ?? this.localAcpRequests.get(message.id)
    const event = requestMethod ? { ...message, requestMethod } : message
    const question = parseQuestionRequest(event)
    if (question && request?.method === 'chat') {
      const desktopEvent = request.desktopNativeChat
        ? { ...event, details: { ...event.details, desktopPendingQuestion: true } }
        : undefined
      this.questions.set(question.questionId, { question, desktopEvent })
    }
    const resolved = parseQuestionResolved(event)
    if (resolved && this.questions.get(resolved.questionId)?.question.sessionId === resolved.sessionId)
      this.questions.delete(resolved.questionId)
    if (event.event === 'result' && request?.answerQuestionId)
      this.questions.delete(request.answerQuestionId)
    if (TERMINAL_EVENTS.has(event.event)) {
      for (const [id, pending] of this.questions) {
        if (finishesQuestionTurn(event, pending.question)) this.questions.delete(id)
      }
    }
    this.emit('event', event)
    if (!TERMINAL_EVENTS.has(message.event)) return
    this.localAcpRequests.delete(message.id)

    if (!request) return
    this.pending.delete(message.id)
    // Electron invoke drops custom Error fields. Return this pre-commit ACP
    // rejection intact so the renderer can recover the owning draft by code.
    if (message.event === 'error' && !(request.localAcpChat && isAcpHistoryConfirmationRequired(event)))
      request.reject(new Error(message.data))
    else request.resolve(event)
  }

  private rejectPending(error: Error): void {
    this.localAcpRequests.clear()
    this.questions.clear()
    for (const request of this.pending.values()) {
      if (request.idleTimer) clearTimeout(request.idleTimer)
      request.reject(error)
    }
    this.pending.clear()
  }

  private cancelTurn(requestId: number, clientSurface?: 'desktop' | 'lan'): void {
    const socket = this.socket
    if (!socket || socket.readyState !== 'open') return
    const id = this.nextId++
    try {
      socket.write(
        `${JSON.stringify({ id, method: 'agent.cancel', params: { requestId, ...(clientSurface ? { clientSurface } : {}) } })}\n`,
        () => undefined)
    } catch {
      // The request itself is already rejected; a failed cancellation must not mask it.
    }
  }
}
