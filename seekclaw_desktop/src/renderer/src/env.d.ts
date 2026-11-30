/// <reference types="vite/client" />

import type { DesktopApi } from '../../shared/ipc'

declare global {
  interface Window {
    seekclawBrowserWindow?: import('../../shared/browser').BrowserWindowApi
    seekclaw: DesktopApi
  }
}

export {}

