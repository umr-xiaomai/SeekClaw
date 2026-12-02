import { type ChildProcess, type spawn } from 'node:child_process'
import { EventEmitter } from 'node:events'
import type { BrowserWindow, IpcMain, IpcMainInvokeEvent } from 'electron'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { DesktopUpdateCheckResult, DesktopUpdateState } from '../shared/desktop-update.js'
import {
  createDesktopUpdateHandoff,
  isInstalledDesktop,
  launchDesktopInstaller,
  registerDesktopUpdateIpc,
  waitForRuntimeShutdown
} from './desktop-update-ipc.js'

const page = 'file:///C:/SeekClaw/resources/app.asar/out/renderer/index.html'
const executable = String.raw`C:\Users\Test\Programs\SeekClaw\SeekClaw.exe`
const installerPath = 'C:/Temp/staging/SeekClaw-Setup-3.2.0-win-x64.exe'

function pending<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>(accept => { resolve = accept })
  return { promise, resolve }
}

function ipcFixture() {
  const mainFrame = { url: page, send: vi.fn() }
  const contents = { mainFrame, isDestroyed: vi.fn(() => false) }
  const window = { webContents: contents, isDestroyed: vi.fn(() => false) }
  const handlers = new Map<string, Parameters<IpcMain['handle']>[1]>()
  const trusted = { sender: contents, senderFrame: mainFrame } as unknown as IpcMainInvokeEvent
  const eligibility = pending<boolean>()
  const eligible = vi.fn(() => eligibility.promise)
  const engine = {
    start: vi.fn(), status: vi.fn<() => DesktopUpdateState>(() => 'available'),
    check: vi.fn(async (): Promise<DesktopUpdateCheckResult> => 'available'),
    install: vi.fn(async () => {}), dispose: vi.fn(async () => {})
  }
  let publish!: (state: DesktopUpdateState) => void
  const createUpdater = vi.fn((onState: typeof publish) => { publish = onState; return engine })
  const canInstall = vi.fn(() => true)
  const onError = vi.fn()
  const lifecycle = registerDesktopUpdateIpc({
    ipc: { handle: (channel, handler) => { handlers.set(channel, handler) } },
    getWindow: () => window as unknown as BrowserWindow,
    applicationUrl: page,
    eligible,
    createUpdater,
    canInstall,
    onError
  })
  return {
    ...lifecycle, eligibility, eligible, mainFrame, contents, window, engine, createUpdater, canInstall, onError, trusted,
    status: handlers.get('desktop-update:status')!,
    check: handlers.get('desktop-update:check')!,
    install: handlers.get('desktop-update:install')!,
    publish: (state: DesktopUpdateState) => publish(state)
  }
}

function installFixture() {
  const canStart = vi.fn(() => true)
  const checkInstallation = vi.fn(async () => true)
  const stopRuntime = vi.fn(async () => {})
  const restoreRuntime = vi.fn(async () => {})
  const launch = vi.fn(async (_path: string) => {})
  const quit = vi.fn()
  const onError = vi.fn()
  const handoff = createDesktopUpdateHandoff({ canStart, checkInstallation, stopRuntime, restoreRuntime, launch, quit, onError })
  const controller = new AbortController()
  const takeOwnership = vi.fn(() => true)
  const request = { path: installerPath, signal: controller.signal, takeOwnership }
  return { ...handoff, canStart, checkInstallation, stopRuntime, restoreRuntime, launch, quit, onError, takeOwnership, controller, request }
}

function mockChild() {
  return Object.assign(new EventEmitter(), { exitCode: null, signalCode: null, unref: vi.fn(), kill: vi.fn() }) as unknown as ChildProcess
}

afterEach(() => { vi.useRealTimers() })

describe('Windows installer eligibility', () => {
  it('skips development, Linux and other architectures without probing files or the registry', async () => {
    const info = { executable, packaged: true, platform: 'win32', arch: 'x64' } as const
    const marker = vi.fn(async () => true)
    const registry = vi.fn(async () => true)
    await expect(isInstalledDesktop({ ...info, packaged: false }, marker, registry)).resolves.toBe(false)
    await expect(isInstalledDesktop({ ...info, platform: 'linux' }, marker, registry)).resolves.toBe(false)
    await expect(isInstalledDesktop({ ...info, arch: 'arm64' }, marker, registry)).resolves.toBe(false)
    expect(marker).not.toHaveBeenCalled()
    expect(registry).not.toHaveBeenCalled()
  })

  it('requires both an adjacent file marker and a registered current directory', async () => {
    const info = { executable, packaged: true, platform: 'win32', arch: 'x64' } as const
    const marker = vi.fn(async () => true)
    const registry = vi.fn(async () => true)
    await expect(isInstalledDesktop(info, marker, registry)).resolves.toBe(true)
    expect(marker).toHaveBeenCalledWith(String.raw`C:\Users\Test\Programs\SeekClaw\Uninstall SeekClaw.exe`)
    expect(registry).toHaveBeenCalledWith(String.raw`C:\Users\Test\Programs\SeekClaw`)
    registry.mockResolvedValueOnce(false)
    await expect(isInstalledDesktop(info, marker, registry)).resolves.toBe(false)
    marker.mockRejectedValueOnce(new Error('missing marker'))
    await expect(isInstalledDesktop(info, marker, registry)).resolves.toBe(false)
    expect(registry).toHaveBeenCalledTimes(2)
  })
})

describe('desktop updater IPC', () => {
  it('returns hidden immediately while eligibility is pending and starts once in the background', async () => {
    const f = ipcFixture()
    f.startInBackground()
    f.startInBackground()
    expect(f.status(f.trusted)).toBe('hidden')
    expect(f.createUpdater).not.toHaveBeenCalled()
    f.eligibility.resolve(true)
    await vi.waitFor(() => expect(f.engine.start).toHaveBeenCalledOnce())
    expect(f.status(f.trusted)).toBe('available')
    f.publish('downloading')
    expect(f.mainFrame.send).toHaveBeenLastCalledWith('desktop-update:state', 'downloading')
    f.dispose()
    expect(f.engine.dispose).toHaveBeenCalledOnce()
    expect(f.status(f.trusted)).toBe('hidden')
  })

  it('joins the pending eligibility probe before manually checking', async () => {
    const f = ipcFixture()
    f.startInBackground()
    const result = f.check(f.trusted)
    await Promise.resolve()
    expect(f.eligible).toHaveBeenCalledOnce()
    expect(f.status(f.trusted)).toBe('hidden')
    expect(f.engine.check).not.toHaveBeenCalled()
    f.eligibility.resolve(true)
    await expect(result).resolves.toBe('available')
    expect(f.engine.start).toHaveBeenCalledOnce()
    expect(f.engine.check).toHaveBeenCalledOnce()
    expect(f.engine.install).not.toHaveBeenCalled()
  })

  it('distinguishes an unsupported build from temporary initialization failure', async () => {
    const unsupported = ipcFixture()
    unsupported.eligibility.resolve(false)
    await expect(unsupported.check(unsupported.trusted)).resolves.toBe('unsupported')
    expect(unsupported.createUpdater).not.toHaveBeenCalled()

    const unavailable = ipcFixture()
    unavailable.eligible.mockRejectedValueOnce(new Error('could not initialize staging'))
    await expect(unavailable.check(unavailable.trusted)).resolves.toBe('failed')
    expect(unavailable.onError).toHaveBeenCalledOnce()
    unavailable.eligibility.resolve(true)
    await expect(unavailable.check(unavailable.trusted)).resolves.toBe('available')
  })

  it('never starts if the app quits during the background probe', async () => {
    const f = ipcFixture()
    f.startInBackground()
    await Promise.resolve()
    f.dispose()
    f.eligibility.resolve(true)
    await Promise.resolve()
    expect(f.createUpdater).not.toHaveBeenCalled()
    expect(f.status(f.trusted)).toBe('hidden')
  })

  it('isolates updater initialization failure', async () => {
    const f = ipcFixture()
    f.engine.start.mockImplementation(() => { throw new Error('startup failed') })
    f.startInBackground()
    f.eligibility.resolve(true)
    await vi.waitFor(() => expect(f.onError).toHaveBeenCalledOnce())
    expect(f.engine.dispose).toHaveBeenCalledOnce()
    expect(f.status(f.trusted)).toBe('hidden')
  })

  it('accepts only the primary frame on the application page with no installer inputs', async () => {
    const f = ipcFixture()
    f.startInBackground()
    f.eligibility.resolve(true)
    await vi.waitFor(() => expect(f.engine.start).toHaveBeenCalledOnce())
    expect(() => f.status({ ...f.trusted, sender: {} } as IpcMainInvokeEvent)).toThrow('桌面主窗口')
    await expect(f.install({ ...f.trusted, senderFrame: { ...f.mainFrame } } as unknown as IpcMainInvokeEvent)).rejects.toThrow('桌面主窗口')
    await expect(f.check({ ...f.trusted, sender: {} } as IpcMainInvokeEvent)).rejects.toThrow('桌面主窗口')
    await expect(f.check({ ...f.trusted, senderFrame: { ...f.mainFrame } } as unknown as IpcMainInvokeEvent)).rejects.toThrow('桌面主窗口')
    for (const url of ['https://example.invalid', `${page}.other`, `${page}?browserChild=1`]) {
      f.mainFrame.url = url
      await expect(f.install(f.trusted)).rejects.toThrow('桌面主窗口')
      await expect(f.check(f.trusted)).rejects.toThrow('桌面主窗口')
      f.publish('available')
    }
    expect(f.mainFrame.send).not.toHaveBeenCalled()
    f.mainFrame.url = `${page}#settings`
    await expect(f.check(f.trusted, 'unexpected')).rejects.toThrow('不接受参数')
    expect(f.engine.check).not.toHaveBeenCalled()
    await expect(f.check(f.trusted)).resolves.toBe('available')
    await expect(f.install(f.trusted, installerPath)).rejects.toThrow('无法安装')
    f.canInstall.mockReturnValueOnce(false)
    await expect(f.install(f.trusted)).rejects.toThrow('无法安装')
    expect(f.engine.install).not.toHaveBeenCalled()
    await expect(f.install(f.trusted)).resolves.toBeUndefined()
    expect(f.engine.install).toHaveBeenCalledOnce()
  })
})

describe('verified installer handoff', () => {
  it('blocks competing restarts only during handoff, waits for Runtime, then launches and claims the file before quitting', async () => {
    const f = installFixture()
    const stop = pending<void>()
    const launch = pending<void>()
    f.stopRuntime.mockReturnValueOnce(stop.promise)
    f.launch.mockReturnValueOnce(launch.promise)
    f.quit.mockImplementation(() => {
      expect(f.takeOwnership).toHaveBeenCalledOnce()
      expect(f.isActive()).toBe(false)
    })
    const installing = f.requestInstall(f.request)
    expect(f.isActive()).toBe(false)
    await vi.waitFor(() => expect(f.isActive()).toBe(true))
    await expect(f.requestInstall(f.request)).rejects.toThrow('正在退出或切换 ACP')
    expect(f.launch).not.toHaveBeenCalled()
    stop.resolve()
    await vi.waitFor(() => expect(f.launch).toHaveBeenCalledExactlyOnceWith(installerPath))
    expect(f.quit).not.toHaveBeenCalled()
    expect(f.takeOwnership).not.toHaveBeenCalled()
    launch.resolve()
    await installing
    expect(f.quit).toHaveBeenCalledOnce()
    await expect(f.requestInstall(f.request)).rejects.toThrow('正在退出或切换 ACP')
    expect(f.launch).toHaveBeenCalledOnce()
  })

  it('yields to ACP or normal quit during the install directory recheck', async () => {
    const f = installFixture()
    const check = pending<boolean>()
    f.checkInstallation.mockReturnValueOnce(check.promise)
    const installing = f.requestInstall(f.request)
    f.canStart.mockReturnValue(false)
    check.resolve(true)
    await expect(installing).rejects.toThrow('正在退出或切换 ACP')
    expect(f.stopRuntime).not.toHaveBeenCalled()
    expect(f.launch).not.toHaveBeenCalled()
  })

  it('restores Runtime after an installer spawn failure, then accepts a retry', async () => {
    const f = installFixture()
    f.launch.mockRejectedValueOnce(new Error('spawn failed'))
    await expect(f.requestInstall(f.request)).rejects.toThrow('spawn failed')
    expect(f.restoreRuntime).toHaveBeenCalledOnce()
    expect(f.isActive()).toBe(false)
    expect(f.takeOwnership).not.toHaveBeenCalled()
    expect(f.quit).not.toHaveBeenCalled()
    await f.requestInstall(f.request)
    expect(f.quit).toHaveBeenCalledOnce()
  })

  it('leaves the installer unclaimed if Runtime shutdown fails or download ownership was cancelled', async () => {
    const f = installFixture()
    f.stopRuntime.mockRejectedValueOnce(new Error('Runtime shutdown timed out'))
    await expect(f.requestInstall(f.request)).rejects.toThrow('Runtime shutdown timed out')
    expect(f.restoreRuntime).toHaveBeenCalledOnce()
    f.controller.abort()
    await expect(f.requestInstall(f.request)).rejects.toMatchObject({ name: 'AbortError' })
    expect(f.launch).not.toHaveBeenCalled()
    expect(f.takeOwnership).not.toHaveBeenCalled()
  })

  it('waits for status code zero even after Runtime has acknowledged shutdown', async () => {
    const child = mockChild()
    const requestShutdown = vi.fn(async () => {})
    const exited = vi.fn()
    const stopped = waitForRuntimeShutdown(child, requestShutdown).then(exited)
    await Promise.resolve()
    expect(requestShutdown).toHaveBeenCalledOnce()
    expect(exited).not.toHaveBeenCalled()
    child.emit('exit', 0)
    await stopped
    expect(exited).toHaveBeenCalledOnce()
    expect(child.kill).not.toHaveBeenCalled()
  })

  it('times out without killing the managed Runtime and rejects nonzero exit', async () => {
    vi.useFakeTimers()
    const child = mockChild()
    const stop = waitForRuntimeShutdown(child, async () => {}, 100)
    const rejected = expect(stop).rejects.toThrow('超时')
    await vi.advanceTimersByTimeAsync(100)
    await rejected
    expect(child.kill).not.toHaveBeenCalled()
    expect(child.listenerCount('exit')).toBe(0)
    const failed = expect(waitForRuntimeShutdown(child, async () => {})).rejects.toThrow('未正常退出')
    child.emit('exit', 1)
    await failed
  })

  it('launches a detached installer with fixed arguments and surfaces spawn errors', async () => {
    const child = mockChild()
    const mockSpawn = vi.fn(() => child)
    const launching = launchDesktopInstaller(installerPath, mockSpawn as unknown as typeof spawn)
    expect(mockSpawn).toHaveBeenCalledExactlyOnceWith(installerPath, ['/S', '--updated', '--force-run'], {
      cwd: 'C:/Temp/staging', detached: true, windowsHide: true, stdio: 'ignore'
    })
    child.emit('spawn')
    await launching
    expect(child.unref).toHaveBeenCalledOnce()
    const missingChild = mockChild()
    mockSpawn.mockReturnValueOnce(missingChild)
    const failed = expect(launchDesktopInstaller(installerPath, mockSpawn as unknown as typeof spawn)).rejects.toThrow('ENOENT')
    missingChild.emit('error', new Error('ENOENT'))
    await failed
    expect(missingChild.unref).not.toHaveBeenCalled()
  })
})
