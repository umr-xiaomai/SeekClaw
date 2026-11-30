import { app, dialog, ipcMain, shell } from 'electron'
import type { BrowserWindow, IpcMainInvokeEvent } from 'electron'
import { decodeAcpStatus, stampClientSurface } from '../shared/acp.js'
import { ACP_DOWNLOAD_PAGE, ACP_SIGN_IN_DOCS, installOfficialAcpCli } from './acp-installer.js'
import type { DaemonClient } from './daemon-client.js'

export function registerAntigravityIpc(
  requirePrimaryFrame: (event: IpcMainInvokeEvent) => BrowserWindow,
  request: DaemonClient['request'],
  canRestart: () => boolean
): () => 'saving' | 'restarting' | undefined {
  let state: 'saving' | 'restarting' | undefined
  ipcMain.handle('acp:set-enabled-and-restart', async (event, enabled: unknown) => {
    requirePrimaryFrame(event)
    if (typeof enabled !== 'boolean') throw new Error('无效的 ACP 开关状态。')
    if (state || !canRestart()) throw new Error('SeekClaw 正在退出或切换 ACP。')

    state = 'saving'
    try {
      const response = await request('acp.update', stampClientSurface({ enabled }, 'desktop'), { timeoutMs: 300_000 })
      const status = decodeAcpStatus(response.details) ?? decodeAcpStatus(JSON.parse(response.data))
      if (response.event !== 'result' || status?.enabled !== enabled)
        throw new Error('Runtime 未确认已保存 ACP 设置。')
    } catch (error) {
      state = undefined
      throw new Error(`无法切换 ACP。${error instanceof Error ? error.message : String(error)}`)
    }

    state = 'restarting'
    app.relaunch()
    app.quit()
  })

  ipcMain.handle('acp:select-path', async (event, kind: unknown) => {
    const window = requirePrimaryFrame(event)
    if (kind !== 'file' && kind !== 'directory') throw new Error('Invalid Antigravity CLI path selection.')
    const result = await dialog.showOpenDialog(window, {
      title: kind === 'file' ? '选择 Antigravity CLI' : '选择 Antigravity CLI 安装目录',
      properties: [kind === 'file' ? 'openFile' : 'openDirectory'],
      ...(kind === 'file' && process.platform === 'win32'
        ? { filters: [{ name: 'Windows executable', extensions: ['exe'] }] } : {})
    })
    return result.canceled ? undefined : result.filePaths[0]
  })
  ipcMain.handle('acp:install', (event) => {
    requirePrimaryFrame(event)
    return installOfficialAcpCli()
  })
  ipcMain.handle('acp:open-official-page', (event, page: unknown) => {
    requirePrimaryFrame(event)
    if (page !== 'login' && page !== 'download') throw new Error('Invalid Antigravity page.')
    return shell.openExternal(page === 'login' ? ACP_SIGN_IN_DOCS : ACP_DOWNLOAD_PAGE)
  })
  return () => state
}
