import { EventEmitter } from 'node:events'
import { pathToFileURL } from 'node:url'
import type { DaemonMessage } from '../shared/ipc.js'
import { expect, it, vi } from 'vitest'

type Handler = (event: { sender: unknown; senderFrame: unknown }, ...args: unknown[]) => Promise<unknown>
const fixture = vi.hoisted(() => ({
  handlers: new Map<string, Handler>(),
  request: vi.fn(),
  spawn: vi.fn(),
  connect: vi.fn(),
  disconnect: vi.fn(),
  trayQuit: undefined as (() => void) | undefined
}))

vi.mock('electron', async () => {
  const { EventEmitter } = await import('node:events')
  const app = Object.assign(new EventEmitter(), {
    getPath: () => '/test',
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
  class BrowserWindow extends EventEmitter {
    static current: BrowserWindow
    webContents = Object.assign(new EventEmitter(), {
      mainFrame: { url: '' }, setWindowOpenHandler: vi.fn(), send: vi.fn()
    })
    hide = vi.fn()
    constructor() { super(); BrowserWindow.current = this }
    async loadFile(path: string) { this.webContents.mainFrame.url = pathToFileURL(path).href }
  }
  class Tray extends EventEmitter {
    setToolTip() {}
    setContextMenu() {}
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
vi.mock('./desktop-paths.js', () => ({ configureDesktopPaths: () => ({}) }))
vi.mock('./daemon-client.js', async () => {
  const { EventEmitter } = await import('node:events')
  return { DaemonClient: class extends EventEmitter {
    connect = fixture.connect
    request = fixture.request
    disconnect = fixture.disconnect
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
  await import('./index.js')
  const { app, BrowserWindow } = await import('electron')
  const mockedWindow = BrowserWindow as unknown as { current: EventEmitter & {
    webContents: { mainFrame: { url: string } }
    hide: ReturnType<typeof vi.fn>
  } }
  await vi.waitFor(() => expect(mockedWindow.current).toBeDefined())
  const window = mockedWindow.current
  const sender = window.webContents
  const trusted = { sender, senderFrame: sender.mainFrame }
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
