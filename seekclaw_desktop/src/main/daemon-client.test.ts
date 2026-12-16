import { once } from 'node:events'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createServer, type Server } from 'node:net'
import { createInterface } from 'node:readline'
import { afterEach, describe, expect, it } from 'vitest'
import { isLocalAcpEvent } from '../shared/acp.js'
import type { DaemonMessage } from '../shared/ipc.js'
import { DaemonClient } from './daemon-client.js'

const servers: Server[] = []
const clients: DaemonClient[] = []

afterEach(async () => {
  for (const client of clients.splice(0)) client.disconnect()
  await Promise.all(servers.splice(0).map((server) => new Promise<void>((resolve) => server.close(() => resolve()))))
})

describe('DaemonClient', () => {
  it('streams JSONL events and resolves on the terminal event', async () => {
    const suffix = `${process.pid}-${Date.now()}`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)

    const server = createServer((socket) => {
      socket.setEncoding('utf8')
      socket.once('data', (chunk: string) => {
        const request = JSON.parse(chunk.trim()) as { id: number; method: string }
        expect(request.method).toBe('chat')
        socket.write(`${JSON.stringify({ id: request.id, event: 'thinking', data: 'checking' })}\n`)
        socket.write(`${JSON.stringify({ id: request.id, event: 'delta', data: 'hello' })}\n`)
        socket.write(`${JSON.stringify({ id: request.id, event: 'done', data: 'hello' })}\n`)
        socket.write(`${JSON.stringify({ id: request.id, event: 'usage', data: 'maintenance', requestMethod: 'chat', sessionId: 'session' })}\n`)
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    const events: DaemonMessage[] = []
    const maintenance = new Promise<DaemonMessage>(resolve => {
      client.on('event', (event: DaemonMessage) => {
        events.push(event)
        if (event.event === 'usage') resolve(event)
      })
    })

    const response = await client.request('chat', { message: 'hello' })

    expect(response.event).toBe('done')
    expect(response.data).toBe('hello')
    expect(response.requestMethod).toBe('chat')
    expect(await maintenance).not.toHaveProperty('requestMethod')
    expect(events.map((event) => event.event)).toEqual(['thinking', 'delta', 'done', 'usage'])
  })

  it('rejects a request that never receives any event after timeoutMs', async () => {
    const suffix = `${process.pid}-${Date.now()}-idle`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)

    // A server that accepts the connection but never answers. Resume the
    // socket so the client disconnect is observed and the teardown can close.
    const sockets: import('node:net').Socket[] = []
    const server = createServer((socket) => {
      sockets.push(socket)
      socket.on('error', () => undefined)
      socket.on('data', () => undefined)
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    await expect(client.request('chat', { message: 'hello' }, { timeoutMs: 150 }))
      .rejects.toThrow('请求超时')
  })

  it('keeps late ACP RPC results private after the request times out', async () => {
    const suffix = `${process.pid}-${Date.now()}-private-acp`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)
    let sendResponse: () => void = () => { throw new Error('ACP request not received') }
    const server = createServer((socket) => {
      const input = createInterface({ input: socket })
      input.once('line', line => {
        const { id } = JSON.parse(line)
        sendResponse = () => {
          const data = JSON.stringify({ resolvedExecutablePath: '/local-only/agy' })
          socket.write(`${JSON.stringify({ id, event: 'result', data })}\n`)
        }
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')
    const client = new DaemonClient(endpoint)
    clients.push(client)
    const late = once(client, 'event')
    await expect(client.request('acp.probe', {}, { timeoutMs: 100 })).rejects.toThrow('请求超时')
    sendResponse()
    const [event] = await late
    expect(event.requestMethod).toBe('acp.probe')
    expect(isLocalAcpEvent(event)).toBe(true)
  })

  it('preserves only the Desktop ACP chat rejection that can recover the draft', async () => {
    const suffix = `${process.pid}-${Date.now()}-acp-history`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)
    const code = 'acp_history_confirmation_required'
    const server = createServer((socket) => {
      const input = createInterface({ input: socket })
      input.on('line', (line) => {
        const { id, params } = JSON.parse(line)
        const reply = params.message === 'crash'
          ? { id, event: 'error', data: 'worker stopped unexpectedly', details: { backend: 'acp' } }
          : { id, event: 'error', data: 'review the latest history', details: { backend: 'acp', code } }
        socket.write(JSON.stringify(reply) + '\n')
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')
    const client = new DaemonClient(endpoint)
    clients.push(client)
    const events: DaemonMessage[] = []
    client.on('event', (event: DaemonMessage) => events.push(event))
    const target = { expectedBackend: 'acp', clientSurface: 'desktop' }

    const response = await client.request('chat', { ...target, message: 'retry' })
    expect(response).toMatchObject({ event: 'error', requestMethod: 'chat', details: { code } })
    expect(events).toEqual([response])
    await expect(client.request('chat', { ...target, message: 'crash' })).rejects.toThrow('worker stopped unexpectedly')
    await expect(client.request('chat', { ...target, clientSurface: 'lan', message: 'retry' }))
      .rejects.toThrow('review the latest history')
    await expect(client.request('chat', { ...target, expectedBackend: 'native', message: 'retry' }))
      .rejects.toThrow('review the latest history')
  })

  it.each(['desktop', 'lan'] as const)('cancels timed-out %s chat with the original surface', async (clientSurface) => {
    const suffix = `${process.pid}-${Date.now()}-timeout-cancel-${clientSurface}`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)

    let resolveCancel: (request: { id: number; method: string; params?: { requestId?: number } }) => void = () => undefined
    const cancelReceived = new Promise<{ id: number; method: string; params?: { requestId?: number } }>((resolve) => {
      resolveCancel = resolve
    })
    const server = createServer((socket) => {
      socket.setEncoding('utf8')
      let buffer = ''
      socket.on('data', (chunk: string) => {
        buffer += chunk
        let newline = buffer.indexOf('\n')
        while (newline >= 0) {
          const line = buffer.slice(0, newline).trim()
          buffer = buffer.slice(newline + 1)
          if (line) {
            const request = JSON.parse(line) as { id: number; method: string; params?: { requestId?: number } }
            if (request.method === 'agent.cancel') resolveCancel(request)
          }
          newline = buffer.indexOf('\n')
        }
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    const failure = await client.request('chat', { message: 'hello', clientSurface }, { timeoutMs: 120 })
      .then(() => null, (error: unknown) => error as Error & { requestId?: number })

    expect(failure).toBeInstanceOf(Error)
    expect(failure?.requestId).toBe(1)
    const cancel = await Promise.race([
      cancelReceived,
      new Promise<never>((_, reject) => setTimeout(() => reject(new Error('cancel not received')), 1000))
    ])
    expect(cancel.method).toBe('agent.cancel')
    expect(cancel.params).toEqual({ requestId: 1, clientSurface })
  })

  it('keeps waiting for a request that produced an event before timeoutMs', async () => {
    const suffix = `${process.pid}-${Date.now()}-activity`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)

    const server = createServer((socket) => {
      socket.setEncoding('utf8')
      socket.once('data', (chunk) => {
        const request = JSON.parse(chunk.toString().trim()) as { id: number }
        // Answer long after the timeout window, but first emit activity that
        // confirms the turn is running and should keep waiting.
        socket.write(`${JSON.stringify({ id: request.id, event: 'status', data: 'Thinking' })}\n`)
        setTimeout(() => {
          socket.write(`${JSON.stringify({ id: request.id, event: 'done', data: 'ok' })}\n`)
        }, 250)
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    const response = await client.request('chat', { message: 'hello' }, { timeoutMs: 100 })
    expect(response.event).toBe('done')
    expect(response.data).toBe('ok')
  })

  it('treats a cancelled turn as a terminal response', async () => {
    const suffix = `${process.pid}-${Date.now()}-cancel`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)

    const server = createServer((socket) => {
      socket.once('data', (chunk) => {
        const request = JSON.parse(chunk.toString().trim()) as { id: number }
        socket.write(`${JSON.stringify({ id: request.id, event: 'cancelled', data: 'partial' })}\n`)
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    const response = await client.request('chat', { message: 'hello' })

    expect(response.event).toBe('cancelled')
    expect(response.data).toBe('partial')
  })

  it('replays pending Desktop questions on their original connection until answered, resolved, or cancelled', async () => {
    const suffix = `${process.pid}-${Date.now()}-questions`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)
    const answers: unknown[] = []
    let connections = 0
    const server = createServer((socket) => {
      connections++
      const lines = createInterface({ input: socket })
      const send = (message: DaemonMessage) => socket.write(`${JSON.stringify(message)}\n`)
      let turnId: number
      lines.on('line', (line) => {
        const { id, method, params } = JSON.parse(line)
        if (method === 'chat') {
          turnId = id
          for (const questionId of ['answerable', 'resolved', 'remaining']) {
            send({ id, event: 'question_request', sessionId: 'session', data: JSON.stringify({ questionId, question: 'Which one?', options: ['A', 'B'] }) })
          }
          send({ id, event: 'question_resolved', sessionId: 'session', data: '{"questionId":"resolved"}' })
          send({ id, event: 'question_resolved', sessionId: 'other-session', data: '{"questionId":"answerable"}' })
        } else if (method === 'agent.answer') {
          if (!params.answer.trim()) {
            send({ id, event: 'error', data: 'Answer required' })
            return
          }
          answers.push(params)
          send({ id, event: 'result', data: '{}' })
        } else if (method === 'agent.cancel') {
          send({ id: turnId, event: 'cancelled', sessionId: 'session', data: '' })
          send({ id, event: 'result', data: '{}' })
        }
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    const liveDesktopEvents: DaemonMessage[] = []
    client.on('event', (event: DaemonMessage) => {
      const message = client.desktopQuestionEvent(event)
      if (message) liveDesktopEvents.push(message)
    })
    function waitForQuestions(): Promise<void> {
      return new Promise((resolve) => {
        function onEvent(event: DaemonMessage): void {
          if (event.event !== 'question_resolved' || event.sessionId !== 'other-session') return
          client.off('event', onEvent)
          resolve()
        }
        client.on('event', onEvent)
      })
    }

    const questions = waitForQuestions()
    const desktopChat = { sessionId: 'session', supportsUserQuestions: true, clientSurface: 'desktop' }
    const chat = client.request('chat', desktopChat)
    await questions
    expect(liveDesktopEvents).toHaveLength(3)
    expect(await client.connect()).toMatchObject({ connected: true })
    expect(connections).toBe(1)
    expect(client.desktopPendingQuestions()).toEqual([liveDesktopEvents[0], liveDesktopEvents[2]])
    expect(liveDesktopEvents[0]).toMatchObject({ details: { desktopPendingQuestion: true }, sessionId: 'session' })

    const answer = { questionId: 'answerable', answer: 'Custom answer' }
    await expect(client.request('agent.answer', { ...answer, answer: '' })).rejects.toThrow('Answer required')
    expect(client.desktopPendingQuestions()).toEqual([liveDesktopEvents[0], liveDesktopEvents[2]])
    await expect(client.request('agent.answer', answer)).resolves.toMatchObject({ event: 'result' })
    expect(client.desktopPendingQuestions()).toEqual([liveDesktopEvents[2]])
    await expect(client.request('agent.answer', answer)).rejects.toThrow('此问题已不再等待回答')
    await client.request('agent.cancel')
    await expect(chat).resolves.toMatchObject({ event: 'cancelled' })
    expect(client.desktopPendingQuestions()).toEqual([])
    await expect(client.request('agent.answer', { questionId: 'remaining', answer: 'A' })).rejects.toThrow('此问题已不再等待回答')

    for (const params of [{ clientSurface: 'lan' }, { clientSurface: 'desktop', expectedBackend: 'acp' }]) {
      const nonNativeQuestions = waitForQuestions()
      const nonNativeChat = client.request('chat', { ...desktopChat, ...params })
      await nonNativeQuestions
      expect(client.desktopPendingQuestions()).toEqual([])
      await client.request('agent.cancel')
      await nonNativeChat
    }
    expect(liveDesktopEvents).toHaveLength(3)

    const nextQuestions = waitForQuestions()
    const nextChat = client.request('chat', desktopChat)
    const disconnected = expect(nextChat).rejects.toThrow('Daemon disconnected')
    await nextQuestions
    expect(client.desktopPendingQuestions()).toHaveLength(2)
    client.disconnect()
    await disconnected
    expect(client.desktopPendingQuestions()).toEqual([])
    await expect(client.request('agent.answer', answer)).rejects.toThrow('此问题已不再等待回答')
    expect(connections).toBe(1)
    await client.connect()
    expect(client.desktopPendingQuestions()).toEqual([])
    await expect(client.request('agent.answer', answer)).rejects.toThrow('此问题已不再等待回答')
    expect(answers).toEqual([answer])
  })

  it('correctly reassembles large messages delivered across multiple fragmented chunks', async () => {
    const suffix = `${process.pid}-${Date.now()}-fragments`
    const endpoint = process.platform === 'win32'
      ? String.raw`\\.\pipe\seekclaw-test-${suffix}`
      : join(tmpdir(), `seekclaw-test-${suffix}.sock`)

    const largePayload = 'A'.repeat(50_000)
    const server = createServer((socket) => {
      socket.once('data', (chunk) => {
        const request = JSON.parse(chunk.toString().trim()) as { id: number }
        const line = `${JSON.stringify({ id: request.id, event: 'result', data: largePayload })}\n`
        // Fragment into 1KB slices
        const sliceSize = 1024
        for (let i = 0; i < line.length; i += sliceSize) {
          socket.write(line.slice(i, i + sliceSize))
        }
      })
    })
    servers.push(server)
    server.listen(endpoint)
    await once(server, 'listening')

    const client = new DaemonClient(endpoint)
    clients.push(client)
    const response = await client.request('session.get', { id: 'test' })

    expect(response.event).toBe('result')
    expect(response.data).toBe(largePayload)
  })
})
