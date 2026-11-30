import { ipcRenderer } from 'electron'
import type { DesktopApi } from '../shared/ipc.js'

export function createAntigravityApi(): NonNullable<DesktopApi['acp']> {
  return {
    selectPath: kind => ipcRenderer.invoke('acp:select-path', kind),
    install: () => ipcRenderer.invoke('acp:install'),
    openOfficialPage: page => ipcRenderer.invoke('acp:open-official-page', page)
  }
}
