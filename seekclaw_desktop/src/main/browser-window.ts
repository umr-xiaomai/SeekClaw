import { BrowserWindow, nativeTheme, shell } from 'electron'
import type { BrowserCommand, BrowserPanelLayout, ConversationBrowserState } from '../shared/browser.js'
import { browserUrl } from './browser-policy.js'

export interface BrowserWindowOptions {
  preload: string
  rendererFile: string
  rendererUrl?: string
  icon?: string
}

interface BrowserWindowHandlers {
  state(): ConversationBrowserState
  command(command: BrowserCommand): Promise<ConversationBrowserState>
  layout(layout: BrowserPanelLayout | null): void
  overlay(visible: boolean): void
  resize(): void
  closed(): void
}

export function createBrowserWindow(options: BrowserWindowOptions, handlers: BrowserWindowHandlers): { window: BrowserWindow; ready: Promise<void> } {
  const window = new BrowserWindow({
    title: 'SeekClaw · 独立浏览器',
    width: 1100,
    height: 800,
    minWidth: 460,
    minHeight: 300,
    show: false,
    backgroundColor: nativeTheme.shouldUseDarkColors ? '#181818' : '#ffffff',
    ...(options.icon ? { icon: options.icon } : {}),
    autoHideMenuBar: true,
    webPreferences: {
      preload: options.preload,
      partition: 'seekclaw-browser-window-ui',
      sandbox: true,
      contextIsolation: true,
      nodeIntegration: false,
      webSecurity: true
    }
  })
  window.removeMenu()
  const contents = window.webContents
  // Only the trusted chrome can invoke these handlers. Site views have no preload.
  function handle<Args extends unknown[]>(channel: string, fn: (...args: Args) => unknown) {
    contents.ipc.handle(`browser-window:${channel}`, (event, ...args: Args) => {
      if (event.senderFrame !== contents.mainFrame) throw new Error('Invalid browser window sender')
      return fn(...args)
    })
  }
  handle('state', handlers.state)
  handle('command', handlers.command)
  handle('layout', handlers.layout)
  handle('overlay', (visible: boolean) => handlers.overlay(visible === true))
  handle('open-link', async (url: string) => {
    const state = handlers.state()
    if (state.tabs.some(tab => tab.id === state.activeTabId && tab.url === url) && /^https?:\/\//i.test(url)) {
      await shell.openExternal(browserUrl(url))
    }
  })
  contents.on('will-frame-navigate', event => event.preventDefault())
  contents.on('will-navigate', event => event.preventDefault())
  contents.on('will-attach-webview', event => event.preventDefault())
  contents.setWindowOpenHandler(() => ({ action: 'deny' }))
  contents.on('render-process-gone', () => { if (!window.isDestroyed()) window.destroy() })
  window.on('page-title-updated', event => event.preventDefault())
  window.on('resize', handlers.resize)
  window.on('closed', handlers.closed)

  const load = options.rendererUrl ? window.loadURL(options.rendererUrl) : window.loadFile(options.rendererFile)
  const ready = load.then(() => {
    if (!window.isDestroyed()) window.showInactive()
  }).catch(error => {
    if (!window.isDestroyed()) {
      window.destroy()
    }
    throw error
  })
  return { window, ready }
}
