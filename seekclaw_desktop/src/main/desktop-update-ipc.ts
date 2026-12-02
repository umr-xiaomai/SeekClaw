import { execFile, spawn, type ChildProcess } from 'node:child_process'
import { lstat, mkdir, mkdtemp, readFile, rmdir, unlink } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { dirname, join, win32 } from 'node:path'
import type { BrowserWindow, IpcMain, IpcMainInvokeEvent } from 'electron'
import type { DesktopUpdateCheckResult, DesktopUpdateState } from '../shared/desktop-update.js'

const statusChannel = 'desktop-update:status'
const checkChannel = 'desktop-update:check'
const installChannel = 'desktop-update:install'
const stateChannel = 'desktop-update:state'

// app-builder-lib's UUIDv5 for the packaged appId com.hoilai.seekclaw.
// Its one-click, per-user NSIS template writes InstallLocation here.
const installRegistryPath = String.raw`HKCU\Software\4d841d4c-18cc-5599-9a2e-12cdf03499e2`
const installMarker = 'Uninstall SeekClaw.exe'

interface InstalledDesktop {
  packaged: boolean
  platform: NodeJS.Platform
  arch: string
  executable: string
}

export async function isInstalledDesktop(
  desktop: InstalledDesktop,
  probeMarker = async (file: string) => (await lstat(file)).isFile(),
  probeRegistry = matchesNsisInstallLocation
): Promise<boolean> {
  if (!desktop.packaged || desktop.platform !== 'win32' || desktop.arch !== 'x64') return false
  if (!win32.isAbsolute(desktop.executable) || win32.basename(desktop.executable).toLowerCase() !== 'seekclaw.exe') return false
  const directory = win32.dirname(desktop.executable)
  try {
    return await probeMarker(win32.join(directory, installMarker)) && await probeRegistry(directory)
  } catch {
    return false
  }
}

async function matchesNsisInstallLocation(directory: string): Promise<boolean> {
  const systemRoot = process.env.SystemRoot
  if (!systemRoot || !win32.isAbsolute(systemRoot)) return false
  const temp = await mkdtemp(join(tmpdir(), 'seekclaw-install-check-'))
  const registryFile = join(temp, 'install.reg')
  try {
    // REG EXPORT writes UTF-16, preserving install paths in any Windows locale.
    const matched = await new Promise<boolean>(resolve => {
      execFile(win32.join(systemRoot, 'System32', 'reg.exe'),
        ['export', installRegistryPath, registryFile, '/reg:64'],
        { windowsHide: true, timeout: 2_500 }, error => resolve(!error))
    })
    if (!matched) return false
    const registry = await readFile(registryFile, 'utf16le')
    const root = registry.split(/^\[/m)[1]
    const value = /^"InstallLocation"="([^"\r\n]+)"\r?$/mi.exec(root ?? '')?.[1]?.replaceAll('\\\\', '\\')
    if (!value || !win32.isAbsolute(value)) return false
    return win32.resolve(value).toLowerCase() === win32.resolve(directory).toLowerCase()
  } finally {
    await unlink(registryFile).catch(() => undefined)
    await rmdir(temp).catch(() => undefined)
  }
}

export async function initializeDesktopUpdateStaging(root: string): Promise<void> {
  try {
    await mkdir(root, { mode: 0o700 })
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code !== 'EEXIST') throw error
  }
  if (!(await lstat(root)).isDirectory()) throw new Error('Invalid desktop update staging directory')
}

interface UpdateEngine {
  start(): void
  status(): DesktopUpdateState
  check(): Promise<DesktopUpdateCheckResult>
  install(): Promise<void>
  dispose(): void | Promise<void>
}

export function registerDesktopUpdateIpc(options: {
  ipc: Pick<IpcMain, 'handle'>
  getWindow: () => BrowserWindow | null
  applicationUrl: string
  eligible: () => Promise<boolean>
  createUpdater: (onState: (state: DesktopUpdateState) => void) => UpdateEngine
  canInstall: () => boolean
  onError: (error: unknown) => void
}): { startInBackground: () => void; dispose: () => Promise<void> | undefined } {
  let expectedPage: string | undefined
  try {
    const url = new URL(options.applicationUrl)
    url.hash = ''
    expectedPage = url.href
  } catch {
    // The updater remains inaccessible if the configured app URL is invalid.
  }
  let engine: UpdateEngine | undefined
  let initialization: Promise<'ready' | 'unsupported' | 'failed'> | undefined
  let disposed = false

  function getApplicationFrame() {
    const window = options.getWindow()
    if (!window || window.isDestroyed() || window.webContents.isDestroyed()) return undefined
    const contents = window.webContents
    const frame = contents.mainFrame
    if (!expectedPage || frame.url.split('#', 1)[0] !== expectedPage) return undefined
    return { contents, frame }
  }

  function authorize(event: IpcMainInvokeEvent): void {
    const target = getApplicationFrame()
    if (!target || event.sender !== target.contents || event.senderFrame !== target.frame)
      throw new Error('此操作仅限 SeekClaw 桌面主窗口。')
  }

  function publish(state: DesktopUpdateState): void {
    if (disposed) return
    try {
      getApplicationFrame()?.frame.send(stateChannel, state)
    } catch (error) {
      options.onError(error)
    }
  }

  function disposeEngine(): Promise<void> | undefined {
    const current = engine
    engine = undefined
    if (!current) return
    try {
      const state = current.status()
      const disposal = Promise.resolve(current.dispose()).catch(options.onError)
      if (state === 'downloading' || state === 'installing') return disposal
    } catch (error) {
      options.onError(error)
    }
  }

  function initialize(): Promise<'ready' | 'unsupported' | 'failed'> {
    if (disposed) return Promise.resolve('failed')
    initialization ??= Promise.resolve().then(async () => {
      if (disposed) return 'failed' as const
      const eligible = await options.eligible()
      if (disposed) return 'failed' as const
      if (!eligible) return 'unsupported' as const
      engine = options.createUpdater(publish)
      engine.start()
      return 'ready' as const
    }).catch(error => {
      disposeEngine()
      initialization = undefined
      options.onError(error)
      return 'failed' as const
    })
    return initialization
  }

  options.ipc.handle(statusChannel, (event) => {
    authorize(event)
    return engine?.status() ?? 'hidden'
  })
  options.ipc.handle(checkChannel, async (event, ...args: unknown[]): Promise<DesktopUpdateCheckResult> => {
    authorize(event)
    if (args.length > 0) throw new Error('检查更新不接受参数。')
    const result = await initialize()
    if (result !== 'ready') return result
    return engine?.check() ?? 'failed'
  })
  options.ipc.handle(installChannel, async (event, ...args: unknown[]) => {
    authorize(event)
    if (args.length > 0 || !engine || !options.canInstall()) throw new Error('暂时无法安装桌面更新。')
    await engine.install()
  })

  return {
    startInBackground() {
      void initialize()
    },
    dispose() {
      if (disposed) return
      disposed = true
      return disposeEngine()
    }
  }
}

interface InstallHandoff {
  path: string
  signal: AbortSignal
  takeOwnership: () => boolean
}

export function createDesktopUpdateHandoff(options: {
  canStart: () => boolean
  checkInstallation: () => Promise<boolean>
  stopRuntime: () => Promise<void>
  restoreRuntime: () => Promise<void>
  launch: (path: string) => Promise<void>
  quit: () => void
  onError: (error: unknown) => void
}): { isActive: () => boolean; requestInstall: (installer: InstallHandoff) => Promise<void> } {
  let phase: 'idle' | 'handoff' | 'committed' = 'idle'
  return {
    isActive: () => phase === 'handoff',
    async requestInstall({ path, signal, takeOwnership }) {
      if (phase !== 'idle' || !options.canStart()) throw new Error('SeekClaw 正在退出或切换 ACP。')
      // The registry recheck happens before the handoff lock. Normal quit and ACP
      // restart can still proceed if this check is waiting for Windows.
      if (!await options.checkInstallation()) throw new Error('找不到当前运行的 SeekClaw 安装。')
      signal.throwIfAborted()
      if (phase !== 'idle' || !options.canStart()) throw new Error('SeekClaw 正在退出或切换 ACP。')
      phase = 'handoff'
      try {
        await options.stopRuntime()
        signal.throwIfAborted()
        await options.launch(path)
        if (!takeOwnership()) throw new Error('无法接管已校验的安装包。')
      } catch (error) {
        try {
          await options.restoreRuntime()
        } catch (restoreError) {
          options.onError(restoreError)
        } finally {
          phase = 'idle'
        }
        throw error
      }
      phase = 'committed'
      options.quit()
    }
  }
}

export function launchDesktopInstaller(path: string, launch = spawn): Promise<void> {
  return new Promise((resolve, reject) => {
    const child = launch(path, ['/S', '--updated', '--force-run'], {
      cwd: dirname(path),
      detached: true,
      windowsHide: true,
      stdio: 'ignore'
    })
    child.once('error', reject)
    child.once('spawn', () => {
      child.unref()
      resolve()
    })
  })
}

export function waitForRuntimeShutdown(
  child: ChildProcess,
  requestShutdown: () => Promise<unknown>,
  timeoutMs = 5_000
): Promise<void> {
  if (child.exitCode === 0) return Promise.resolve()
  if (child.exitCode !== null || child.signalCode !== null)
    return Promise.reject(new Error('SeekClaw Runtime 未正常退出。'))
  return new Promise((resolve, reject) => {
    const handleExit = (code: number | null): void => {
      clearTimeout(timer)
      if (code === 0) resolve()
      else reject(new Error('SeekClaw Runtime 未正常退出。'))
    }
    const timer = setTimeout(() => {
      child.removeListener('exit', handleExit)
      reject(new Error('等待 SeekClaw Runtime 正常退出超时。'))
    }, timeoutMs)
    child.once('exit', handleExit)
    // Wait for the process itself to exit. The shutdown reply can precede it,
    // and the connection can close without the reply reaching Electron.
    void Promise.resolve().then(requestShutdown).catch(() => undefined)
  })
}
