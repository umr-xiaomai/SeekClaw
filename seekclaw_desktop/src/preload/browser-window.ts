import { contextBridge, ipcRenderer } from 'electron'
import type { BrowserWindowApi, ConversationBrowserState } from '../shared/browser.js'

const api: BrowserWindowApi = {
  state: () => ipcRenderer.invoke('browser-window:state'),
  command: (_scope, command) => ipcRenderer.invoke('browser-window:command', command),
  layout: layout => ipcRenderer.invoke('browser-window:layout', layout),
  overlay: visible => ipcRenderer.invoke('browser-window:overlay', visible),
  openLink: url => ipcRenderer.invoke('browser-window:open-link', url),
  onChanged(listener) {
    const wrapped = (_event: Electron.IpcRendererEvent, state: ConversationBrowserState) => listener(state)
    ipcRenderer.on('browser-window:changed', wrapped)
    return () => ipcRenderer.removeListener('browser-window:changed', wrapped)
  }
}

contextBridge.exposeInMainWorld('seekclawBrowserWindow', api)
