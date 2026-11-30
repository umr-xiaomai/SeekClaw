import { dialog, ipcMain, shell } from 'electron'
import type { BrowserWindow, IpcMainInvokeEvent } from 'electron'
import { ACP_DOWNLOAD_PAGE, ACP_SIGN_IN_DOCS, installOfficialAcpCli } from './acp-installer.js'

export function registerAntigravityIpc(requirePrimaryFrame: (event: IpcMainInvokeEvent) => BrowserWindow): void {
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
}
