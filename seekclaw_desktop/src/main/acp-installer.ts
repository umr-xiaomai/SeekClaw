import { execFile, spawn } from 'node:child_process'
import { mkdtemp, unlink, rmdir, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, win32 } from 'node:path'

export const ACP_SIGN_IN_DOCS = 'https://antigravity.google/docs/cli/acp'
export const ACP_DOWNLOAD_PAGE = 'https://antigravity.google/download#antigravity-cli'
const INSTALLER_ORIGIN = 'https://antigravity.google'
const INSTALLER_SIZE_LIMIT = 256 * 1024
const INSTALL_TIMEOUT_MS = 180_000

export function officialInstallerFor(platform: NodeJS.Platform, systemRoot?: string) {
  if (platform === 'win32' && systemRoot && win32.isAbsolute(systemRoot)) return {
    url: `${INSTALLER_ORIGIN}/cli/install.ps1`,
    filename: 'install.ps1',
    executable: win32.join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe'),
    args: ['-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File'],
    taskkill: win32.join(systemRoot, 'System32', 'taskkill.exe')
  }
  if (platform === 'darwin' || platform === 'linux') return {
    url: `${INSTALLER_ORIGIN}/cli/install.sh`, filename: 'install.sh', executable: '/bin/bash', args: [], taskkill: undefined
  }
  return undefined
}

let installInFlight: Promise<void> | undefined

export function installOfficialAcpCli(): Promise<void> {
  installInFlight ??= install().finally(() => { installInFlight = undefined })
  return installInFlight
}

async function install(): Promise<void> {
  const installer = officialInstallerFor(process.platform, process.env.SystemRoot)
  if (!installer) throw new Error('此系统不支持一键安装，请使用官方安装指引。')
  const response = await fetch(installer.url, { redirect: 'error', signal: AbortSignal.timeout(20_000) })
  if (!response.ok || !response.body) throw new Error('无法下载 Antigravity 官方安装程序。')
  const chunks: Buffer[] = []
  let length = 0
  const reader = response.body.getReader()
  try {
    while (true) {
      const { done, value } = await reader.read()
      if (done) break
      length += value.byteLength
      if (length > INSTALLER_SIZE_LIMIT) throw new Error('官方安装程序超出大小限制。')
      chunks.push(Buffer.from(value))
    }
  } finally {
    await reader.cancel().catch(() => undefined)
  }
  if (!length) throw new Error('官方安装程序为空。')
  const directory = await mkdtemp(join(tmpdir(), 'seekclaw-agy-'))
  const script = join(directory, installer.filename)
  try {
    await writeFile(script, Buffer.concat(chunks), { flag: 'wx', mode: 0o600 })
    await new Promise<void>((resolve, reject) => {
      const processGroup = process.platform !== 'win32'
      const child = spawn(installer.executable, [...installer.args, script], {
        cwd: directory, shell: false, detached: processGroup, windowsHide: true, stdio: 'ignore'
      })
      let timedOut = false
      const timeout = setTimeout(() => {
        timedOut = true
        if (!child.pid) return
        if (processGroup) {
          try { process.kill(-child.pid, 'SIGKILL') } catch { child.kill() }
        } else if (installer.taskkill) {
          execFile(installer.taskkill, ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true, timeout: 5000 },
            () => { if (child.exitCode === null) child.kill() })
        }
        reject(new Error('Antigravity 安装超时。请重新检测或使用官方安装指引。'))
      }, INSTALL_TIMEOUT_MS)
      child.once('error', () => {
        clearTimeout(timeout)
        reject(new Error('无法启动 Antigravity 官方安装程序。'))
      })
      child.once('close', (code) => {
        clearTimeout(timeout)
        if (timedOut) reject(new Error('Antigravity 安装超时。'))
        else if (code === 0) resolve()
        else reject(new Error(`Antigravity 安装失败（退出码 ${code ?? '未知'}）。`))
      })
    })
  } finally {
    await unlink(script).catch(() => undefined)
    await rmdir(directory).catch(() => undefined)
  }
}
