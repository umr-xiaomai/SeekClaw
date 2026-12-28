import { createHash } from 'node:crypto'
import { EventEmitter } from 'node:events'
import { mkdtemp, rmdir } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'
import type { DaemonMessage } from '../shared/ipc.js'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

type Handler = (event: { sender: unknown; senderFrame: unknown }, ...args: unknown[]) => Promise<unknown>
const fixture = vi.hoisted(() => ({
  handlers: new Map<string, Handler>(),
  request: vi.fn(),
  spawn: vi.fn(),
  connect: vi.fn(),
  disconnect: vi.fn(),
  fetch: vi.fn<typeof globalThis.fetch>(),
  installed: false,
  tempPath: '/test',
  trayQuit: undefined as (() => void) | undefined
}))

vi.mock('electron', async () => {
  const { EventEmitter } = await import('node:events')
  const app = Object.assign(new EventEmitter(), {
    getPath: (key: string) => key === 'temp' ? fixture.tempPath : '/test',
    getVersion: () => '3.1.18',
    getAppPath: () => '/test',
    requestSingleInstanceLock: () => true,
    whenReady: async () => undefined,
    relaunch: vi.fn(),
    quit: vi.fn(() => {
      const event = { preventDefault: vi.fn() }
      app.emit('before-quit', event)
      return event.preventDefault.mock.calls.length === 0
    })
  })
  Object.defineProperty(app, 'isPackaged', { get: () => fixture.installed })
  class BrowserWindow extends EventEmitter {
    static current: BrowserWindow
    webContents = Object.assign(new EventEmitter(), {
      mainFrame: { url: '', send: vi.fn() }, isDestroyed: () => false, setWindowOpenHandler: vi.fn(), send: vi.fn()
    })
    show = vi.fn()
    hide = vi.fn()
    setBackgroundMaterial = vi.fn()
    setBackgroundColor = vi.fn()
    setIcon = vi.fn()
    isDestroyed() { return false }
    constructor() { super(); BrowserWindow.current = this }
    async loadFile(path: string) { this.webContents.mainFrame.url = pathToFileURL(path).href }
  }
  class Tray extends EventEmitter {
    setToolTip() {}
    setContextMenu() {}
    setImage() {}
    destroy() {}
  }
  return {
    app, BrowserWindow, Tray,
    Menu: { buildFromTemplate: (items: { label?: string; click?: () => void }[]) => {
      fixture.trayQuit = items.find(item => item.label === '退出')?.click
      return items
    } },
    dialog: {}, shell: {}, Notification: class {},
    nativeTheme: Object.assign(new EventEmitter(), { shouldUseDarkColors: false }),
    ipcMain: { handle: (name: string, handler: Handler) => fixture.handlers.set(name, handler) }
  }
})
vi.mock('node:child_process', async importOriginal => ({
  ...await importOriginal<typeof import('node:child_process')>(), spawn: fixture.spawn
}))
vi.mock('node:fs', async importOriginal => ({
  ...await importOriginal<typeof import('node:fs')>(), existsSync: () => true
}))
vi.mock('@electron-toolkit/utils', () => ({ electronApp: { setAppUserModelId() {} }, is: { dev: false }, optimizer: {} }))
vi.mock('../../resources/logo.png?asset', () => ({ default: '/test/icon' }))
vi.mock('../../resources/logo-white.png?asset', () => ({ default: '/test/icon-white' }))
vi.mock('./desktop-paths.js', () => ({ configureDesktopPaths: () => ({}) }))
vi.mock('./desktop-update-ipc.js', async (importOriginal) => ({
  ...await importOriginal<typeof import('./desktop-update-ipc.js')>(),
  isInstalledDesktop: async () => fixture.installed
}))
vi.mock('./desktop-update.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./desktop-update.js')>()
  return {
    ...actual,
    DesktopUpdater: class extends actual.DesktopUpdater {
      constructor(options: import('./desktop-update.js').DesktopUpdaterOptions) {
        super({ ...options, fetch: fixture.fetch, timings: { initialDelayMs: 0 } })
      }
    }
  }
})
vi.mock('./daemon-client.js', async () => {
  const { EventEmitter } = await import('node:events')
  return { DaemonClient: class extends EventEmitter {
    connect = fixture.connect
    request = fixture.request
    disconnect = fixture.disconnect
    get state() { return { connected: true } }
  } }
})
vi.mock('./conversation-browser.js', async importOriginal => ({
  ...await importOriginal<typeof import('./conversation-browser.js')>(),
  ConversationBrowser: class { dispose() {} }
}))
vi.mock('./web-server.js', () => ({
  isMutatingDaemonMethod: () => false,
  LanWebServer: class {
    onStatus() {}
    async init() {}
    async stop() {}
  }
}))
vi.mock('./computer-overlay.js', () => ({ destroyComputerOverlay() {} }))

beforeEach(async () => {
  vi.resetModules()
  vi.clearAllMocks()
  fixture.request.mockReset()
  fixture.connect.mockReset()
  fixture.spawn.mockReset()
  fixture.fetch.mockReset()
  fixture.handlers.clear()
  fixture.installed = false
  const { app } = await import('electron')
  app.removeAllListeners()
})

afterEach(() => { vi.unstubAllGlobals() })

async function bootMain() {
  const { app, BrowserWindow } = await import('electron')
  const mockedWindow = BrowserWindow as unknown as { current: EventEmitter & {
    webContents: { mainFrame: { url: string }; send: ReturnType<typeof vi.fn> }
    hide: ReturnType<typeof vi.fn>
    show: ReturnType<typeof vi.fn>
  } }
  const previous = mockedWindow.current
  await import('./index.js')
  await vi.waitFor(() => {
    expect(mockedWindow.current).not.toBe(previous)
    expect(mockedWindow.current?.webContents.mainFrame.url).toMatch(/^file:/)
  })
  const window = mockedWindow.current
  const sender = window.webContents
  return { app, window, sender, trusted: { sender, senderFrame: sender.mainFrame } }
}

function deferredResponse() {
  let resolve!: (message: DaemonMessage) => void
  let reject!: (error: Error) => void
  const promise = new Promise<DaemonMessage>((res, rej) => { resolve = res; reject = rej })
  return { promise, resolve, reject }
}

it.skipIf(!__SEEKCLAW_ENABLE_ACP__)('retries a failed ACP save after a blocked tray quit, then relaunches once after commit', async () => {
  const child = Object.assign(new EventEmitter(), { exitCode: null as number | null, kill: vi.fn() })
  fixture.spawn.mockReturnValue(child)
  fixture.connect.mockResolvedValue({ connected: true }).mockResolvedValueOnce({ connected: false })
  const { app, window, sender, trusted } = await bootMain()
  const toggle = fixture.handlers.get('acp:set-enabled-and-restart')!
  const request = fixture.handlers.get('daemon:request')!
  await expect(toggle({ ...trusted, sender: {} }, true)).rejects.toThrow('local SeekClaw Desktop window')
  await expect(toggle({ ...trusted, senderFrame: {} }, true)).rejects.toThrow('local SeekClaw Desktop window')
  const trustedUrl = sender.mainFrame.url
  sender.mainFrame.url = 'https://example.invalid/'
  await expect(toggle(trusted, true)).rejects.toThrow('SeekClaw Desktop application page')
  sender.mainFrame.url = trustedUrl
  await expect(request(trusted, 'acp.update', { enabled: true })).rejects.toThrow('确认重启')
  expect(fixture.request).not.toHaveBeenCalled()

  const failingSave = deferredResponse()
  fixture.request.mockReturnValueOnce(failingSave.promise)
  const failedAttempt = toggle(trusted, true)
  fixture.trayQuit!()
  expect(app.quit).toHaveLastReturnedWith(false)
  expect(app.relaunch).not.toHaveBeenCalled()
  expect(fixture.disconnect).not.toHaveBeenCalled()
  failingSave.reject(new Error('disk full'))
  await expect(failedAttempt).rejects.toThrow('disk full')
  expect(app.relaunch).not.toHaveBeenCalled()
  expect(fixture.disconnect).not.toHaveBeenCalled()
  const closing = { preventDefault: vi.fn() }
  window.emit('close', closing)
  expect(closing.preventDefault).toHaveBeenCalledOnce()
  expect(window.hide).toHaveBeenCalledOnce()

  const saving = deferredResponse()
  fixture.request.mockReturnValueOnce(saving.promise)
  const confirmed = toggle(trusted, true)
  expect(fixture.request).toHaveBeenLastCalledWith('acp.update', { clientSurface: 'desktop', enabled: true }, { timeoutMs: 300_000 })
  await expect(toggle(trusted, false)).rejects.toThrow('正在退出或切换 ACP')
  await expect(request(trusted, 'session.new')).rejects.toThrow('正在切换 ACP')
  expect(app.relaunch).not.toHaveBeenCalled()
  const shutdown = deferredResponse()
  fixture.request.mockReturnValueOnce(shutdown.promise)
  saving.resolve({ id: 1, event: 'result', data: '', details: { enabled: true, available: true } })
  await confirmed
  expect(app.relaunch).toHaveBeenCalledOnce()
  expect(app.quit).toHaveBeenCalledTimes(2)
  expect(app.quit).toHaveLastReturnedWith(false)
  expect(fixture.request).toHaveBeenLastCalledWith('shutdown')
  expect(fixture.disconnect).not.toHaveBeenCalled()
  app.quit()
  expect(app.quit).toHaveLastReturnedWith(false)
  await expect(toggle(trusted, false)).rejects.toThrow('正在退出或切换 ACP')
  await expect(request(trusted, 'session.new')).rejects.toThrow('正在切换 ACP')
  child.exitCode = 0
  child.emit('exit', 0)
  shutdown.resolve({ id: 2, event: 'bye', data: '' })
  await vi.waitFor(() => expect(app.quit).toHaveLastReturnedWith(true))
  expect(app.quit).toHaveBeenCalledTimes(4)
  expect(app.relaunch).toHaveBeenCalledOnce()
  expect(fixture.disconnect).toHaveBeenCalledOnce()
  expect(child.kill).not.toHaveBeenCalled()
})

async function withPackagedMain(test: (main: Awaited<ReturnType<typeof bootMain>>) => Promise<void>) {
  fixture.tempPath = await mkdtemp(join(tmpdir(), 'seekclaw-main-updater-test-'))
  fixture.installed = true
  vi.stubGlobal('process', Object.create(process, { resourcesPath: { value: fixture.tempPath } }))
  try {
    await test(await bootMain())
  } finally {
    await rmdir(join(fixture.tempPath, 'SeekClaw-Desktop-update')).catch(() => undefined)
    await rmdir(fixture.tempPath)
  }
}

it('keeps the packaged window and real chat IPC responsive while the GitHub check hangs', async () => {
  let checkSignal: AbortSignal | null | undefined
  fixture.fetch.mockImplementation((_url, init) => {
    checkSignal = init?.signal
    return new Promise<Response>(() => {})
  })
  fixture.connect.mockResolvedValue({ connected: true })
  const reply = { id: 2, event: 'result', data: 'received' }
  fixture.request.mockResolvedValue(reply)

  await withPackagedMain(async ({ app, window, trusted }) => {
    await vi.waitFor(() => expect(fixture.fetch).toHaveBeenCalledOnce())
    expect(checkSignal?.aborted).toBe(false)
    window.emit('ready-to-show')
    expect(window.show).toHaveBeenCalledOnce()
    expect(fixture.handlers.get('desktop-update:status')!(trusted)).toBe('hidden')
    const request = fixture.handlers.get('daemon:request')!
    await expect(request({ ...trusted, senderFrame: {} }, 'chat')).rejects.toThrow('local SeekClaw Desktop window')
    await expect(request(trusted, 'chat', { sessionId: 's1', message: 'test' })).resolves.toEqual(reply)
    expect(fixture.request).toHaveBeenCalledWith('chat', {
      sessionId: 's1', message: 'test', clientSurface: 'desktop'
    }, undefined)
    expect(checkSignal?.aborted).toBe(false)
    app.quit()
    expect(checkSignal?.aborted).toBe(true)
    expect(app.quit).toHaveLastReturnedWith(true)
  })
})

it('restarts managed Runtime and keeps the window usable if the verified installer cannot spawn', async () => {
  const firstChild = Object.assign(new EventEmitter(), { exitCode: null as number | null, signalCode: null, kill: vi.fn() })
  const replacement = Object.assign(new EventEmitter(), { exitCode: null as number | null, signalCode: null, kill: vi.fn() })
  const failedInstaller = new EventEmitter()
  const mockInstaller = new TextEncoder().encode('fixture installer')
  const name = 'SeekClaw-Setup-3.1.19-win-x64.exe'
  const downloadUrl = `https://github.com/umr-xiaomai/SeekClaw/releases/download/desktop-v3.1.19/${name}`
  fixture.fetch.mockImplementation(async (input) => {
    if (String(input) === downloadUrl) return new Response(mockInstaller)
    return Response.json([{
      tag_name: 'desktop-v3.1.19', draft: false, prerelease: false,
      assets: [{ name, state: 'uploaded', browser_download_url: downloadUrl, size: mockInstaller.length,
        digest: `sha256:${createHash('sha256').update(mockInstaller).digest('hex')}` }]
    }])
  })
  fixture.connect.mockResolvedValue({ connected: true })
    .mockResolvedValueOnce({ connected: false })
    .mockResolvedValueOnce({ connected: true })
    .mockImplementationOnce(async () => {
      expect(fixture.disconnect).toHaveBeenCalledOnce()
      return { connected: false }
    })
  fixture.spawn.mockReturnValueOnce(firstChild).mockImplementationOnce(() => {
    expect(firstChild.exitCode).toBe(0)
    queueMicrotask(() => failedInstaller.emit('error', new Error('spawn failure')))
    return failedInstaller
  }).mockReturnValueOnce(replacement)
  fixture.request.mockImplementation(async (method: string) => {
    if (method === 'shutdown') {
      queueMicrotask(() => {
        firstChild.exitCode = 0
        firstChild.emit('exit', 0)
      })
      return { id: 1, event: 'bye', data: '' }
    }
    return { id: 2, event: 'result', data: method }
  })

  await withPackagedMain(async ({ app, trusted }) => {
    const status = fixture.handlers.get('desktop-update:status')!
    await vi.waitFor(() => expect(status(trusted)).toBe('available'))
    await fixture.handlers.get('desktop-update:install')!(trusted)
    expect(status(trusted)).toBe('failed')
    expect(fixture.spawn).toHaveBeenCalledTimes(3)
    expect(fixture.spawn.mock.calls[1]?.[0]).toMatch(/SeekClaw-Setup-3\.1\.19-win-x64\.exe$/)
    expect(fixture.spawn.mock.calls[2]?.[1]).toEqual(['daemon'])
    expect(fixture.connect).toHaveBeenCalledTimes(4)
    expect(app.quit).not.toHaveBeenCalled()
    await expect(fixture.handlers.get('daemon:request')!(trusted, 'chat', { sessionId: 's1' }))
      .resolves.toMatchObject({ event: 'result', data: 'chat' })
    fixture.request.mockImplementationOnce(async () => {
      replacement.exitCode = 0
      replacement.emit('exit', 0)
      return { id: 3, event: 'bye', data: '' }
    })
    app.quit()
    await vi.waitFor(() => expect(app.quit).toHaveLastReturnedWith(true))
  })
})
