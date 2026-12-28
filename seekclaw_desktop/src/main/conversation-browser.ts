import { app, BrowserWindow, WebContentsView, session } from 'electron'
import { randomUUID } from 'node:crypto'
import { existsSync } from 'node:fs'
import { homedir, tmpdir } from 'node:os'
import { basename, extname, join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import type {
  BrowserApprovalDecision,
  BrowserApprovalRequest,
  BrowserCommand,
  BrowserOverlayPreview,
  BrowserPanelLayout,
  BrowserPresentation,
  ConversationBrowserState
} from '../shared/browser.js'
import type { DaemonMessage } from '../shared/ipc.js'
import type { RemoteBrowserFrame, RemoteBrowserInput } from '../shared/web-server.js'
import {
  browserCursorHideScript,
  browserCursorMoveScript,
  type VirtualCursorEffect
} from './browser-cursor.js'
import { browserPageScript } from './browser-page.js'
import { browserBounds, browserUrl } from './browser-policy.js'
import { createBrowserWindow, type BrowserWindowOptions } from './browser-window.js'

interface ConsoleLogEntry {
  level: string
  message: string
  source?: string
  line?: number
  timestamp: number
}

interface NetworkLogEntry {
  requestId: string
  url: string
  method: string
  type: string
  status?: number
  statusText?: string
  ok?: boolean
  error?: string
  timestamp: number
  durationMs?: number
}

interface DownloadRecord {
  id: string
  url: string
  filename: string
  savePath: string
  totalBytes: number
  receivedBytes: number
  state: 'in_progress' | 'completed' | 'cancelled' | 'interrupted'
  startedAt: number
  finishedAt?: number
}

interface Tab {
  id: string
  view: WebContentsView
  error?: string
  targetUrl?: string
  ready: Promise<void>
  presentation: BrowserPresentation
  hostWindow?: BrowserWindow
  screencastKey?: string
  cursor?: BrowserPoint
  faviconUrl?: string
  faviconSource?: string
  faviconRequest?: AbortController
  documentRevision: number
  agentPopupSignal?: AbortSignal
  consoleLogs: ConsoleLogEntry[]
  networkLogs: NetworkLogEntry[]
  pendingNetwork: Map<string, NetworkLogEntry>
}

interface BrowserPoint { x: number; y: number }
type MouseButton = 'left' | 'right' | 'middle'

interface BrowserSession {
  scope: string
  sessionId: string
  tabs: Map<string, Tab>
  selected: Partial<Record<BrowserPresentation, string>>
  agentTabId?: string
  standalone?: { window: BrowserWindow; ready: Promise<void>; layout: BrowserPanelLayout | null; overlay: boolean }
  autoClose: Partial<Record<BrowserPresentation, boolean>>
  paused: boolean
  busy: boolean
  queue: Promise<unknown>
  sessionConfigured?: boolean
  permissionDecisions: Map<string, boolean>
  preApprovedDownloads: Set<string>
  downloads: DownloadRecord[]
  downloadWaiters: Array<(record: DownloadRecord) => void>
}

interface RemoteViewer {
  id: string
  width: number
  height: number
  onFrame: (frame: RemoteBrowserFrame) => void
}

export type BrowserApprovalHandler = (req: BrowserApprovalRequest) => Promise<BrowserApprovalDecision>

interface OverlayCapture {
  preview: BrowserOverlayPreview
  isCurrent: () => boolean
}

const PAGE_INPUT_ACTIONS = new Set(['click', 'right_click', 'double_click', 'hover', 'drag', 'fill', 'type', 'select_option', 'press', 'scroll'])
const POPUP_SOURCE_ACTIONS = new Set([...PAGE_INPUT_ACTIONS, 'open', 'navigate', 'back', 'forward', 'reload', 'evaluate'])

const MAX_LOG_ENTRIES = 200
const MAX_DOWNLOAD_ENTRIES = 50
const MAX_FAVICON_BYTES = 128 * 1024
const MAX_EVALUATE_BYTES = 32 * 1024
const OVERLAY_CAPTURE_MS = 180
const OVERLAY_HANDOFF_MS = 300

function pushCapped<T>(list: T[], entry: T, limit: number): void {
  list.push(entry)
  if (list.length > limit) {
    list.splice(0, list.length - limit)
  }
}

function isBlankOrErrorUrl(url?: string): boolean {
  return !url || url === 'about:blank' || url.startsWith('chrome-error://')
}

function fallbackTitleForUrl(url: string): string {
  if (isBlankOrErrorUrl(url)) return '无法访问页面'
  try {
    return new URL(url).hostname || url
  } catch {
    return url
  }
}

function originForUrl(url: string): string {
  try {
    const parsed = new URL(url)
    return parsed.origin === 'null' ? url : parsed.origin
  } catch {
    return url
  }
}

function resolveDownloadsDir(): string {
  try {
    const dir = app?.getPath?.('downloads')
    if (dir) return dir
  } catch {
    // ignore outside Electron app lifecycle
  }
  const candidate = join(homedir(), 'Downloads')
  return existsSync(candidate) ? candidate : tmpdir()
}

function sanitizeDownloadFilename(rawName: string): string {
  const base = basename(rawName || 'download.bin').replace(/[<>:"/\\|?*\x00-\x1f]/g, '_').trim()
  return base || 'download.bin'
}

function filenameFromUrl(url: string): string {
  try {
    const parsed = new URL(url)
    const seg = parsed.pathname.split('/').filter(Boolean).pop()
    if (seg) return decodeURIComponent(seg)
  } catch {
    // ignore
  }
  return 'download.bin'
}

function uniqueDownloadPath(filename: string): string {
  const dir = resolveDownloadsDir()
  const safe = sanitizeDownloadFilename(filename)
  let candidate = join(dir, safe)
  if (!existsSync(candidate)) return candidate
  const ext = extname(safe)
  const stem = ext ? safe.slice(0, -ext.length) : safe
  for (let i = 1; i <= 999; i++) {
    candidate = join(dir, `${stem} (${i})${ext}`)
    if (!existsSync(candidate)) return candidate
  }
  return join(dir, `${stem}-${Date.now()}${ext}`)
}

function normalizePermissionName(raw: string, mediaTypes?: string[]): string {
  const lower = raw.trim().toLowerCase()
  if (lower === 'media') {
    const set = new Set((mediaTypes ?? []).map((t) => t.toLowerCase()))
    if (set.has('video') && set.has('audio')) return 'camera+microphone'
    if (set.has('video')) return 'camera'
    if (set.has('audio')) return 'microphone'
    return 'media'
  }
  if (lower === 'camera' || lower === 'video' || lower === 'webcam') return 'camera'
  if (lower === 'microphone' || lower === 'mic' || lower === 'audio' || lower === 'microphone-access') return 'microphone'
  if (lower === 'geolocation' || lower === 'location') return 'geolocation'
  if (lower === 'notifications' || lower === 'notification') return 'notifications'
  if (lower === 'clipboard-read' || lower === 'clipboard-sanitized-write' || lower === 'clipboard') return 'clipboard-read'
  if (lower === 'display-capture' || lower === 'screen' || lower === 'desktopcapture') return 'display-capture'
  if (lower === 'pointerlock' || lower === 'pointer-lock') return 'pointerlock'
  if (lower === 'midi' || lower === 'midisysex') return 'midi'
  return lower
}

export function formatPermissionLabel(permission: string, mediaTypes?: string[]): string {
  const normalized = normalizePermissionName(permission, mediaTypes)
  switch (normalized) {
    case 'camera':
      return '摄像头'
    case 'microphone':
      return '麦克风'
    case 'camera+microphone':
    case 'media':
      return '摄像头与麦克风'
    case 'geolocation':
      return '位置信息（定位）'
    case 'notifications':
      return '系统通知'
    case 'clipboard-read':
      return '剪贴板读取'
    case 'display-capture':
      return '屏幕/窗口共享'
    case 'midi':
      return 'MIDI 设备'
    default:
      return permission || '浏览器权限'
  }
}

interface KeyDescriptor {
  key: string
  code: string
  keyCode: number
  text?: string
  shiftRequired?: boolean
}

const SPECIAL_KEYS: Record<string, KeyDescriptor> = {
  enter: { code: 'Enter', key: 'Enter', keyCode: 13, text: '\r' },
  return: { code: 'Enter', key: 'Enter', keyCode: 13, text: '\r' },
  tab: { code: 'Tab', key: 'Tab', keyCode: 9 },
  escape: { code: 'Escape', key: 'Escape', keyCode: 27 },
  esc: { code: 'Escape', key: 'Escape', keyCode: 27 },
  backspace: { code: 'Backspace', key: 'Backspace', keyCode: 8 },
  delete: { code: 'Delete', key: 'Delete', keyCode: 46 },
  del: { code: 'Delete', key: 'Delete', keyCode: 46 },
  insert: { code: 'Insert', key: 'Insert', keyCode: 45 },
  space: { code: 'Space', key: ' ', keyCode: 32, text: ' ' },
  ' ': { code: 'Space', key: ' ', keyCode: 32, text: ' ' },
  home: { code: 'Home', key: 'Home', keyCode: 36 },
  end: { code: 'End', key: 'End', keyCode: 35 },
  pageup: { code: 'PageUp', key: 'PageUp', keyCode: 33 },
  pagedown: { code: 'PageDown', key: 'PageDown', keyCode: 34 },
  arrowup: { code: 'ArrowUp', key: 'ArrowUp', keyCode: 38 },
  up: { code: 'ArrowUp', key: 'ArrowUp', keyCode: 38 },
  arrowdown: { code: 'ArrowDown', key: 'ArrowDown', keyCode: 40 },
  down: { code: 'ArrowDown', key: 'ArrowDown', keyCode: 40 },
  arrowleft: { code: 'ArrowLeft', key: 'ArrowLeft', keyCode: 37 },
  left: { code: 'ArrowLeft', key: 'ArrowLeft', keyCode: 37 },
  arrowright: { code: 'ArrowRight', key: 'ArrowRight', keyCode: 39 },
  right: { code: 'ArrowRight', key: 'ArrowRight', keyCode: 39 }
}

for (let n = 1; n <= 12; n++) {
  SPECIAL_KEYS[`f${n}`] = { code: `F${n}`, key: `F${n}`, keyCode: 111 + n }
}

function resolveKeySpec(rawKey: string, extraModifiers?: string[]): { key: KeyDescriptor; modifiers: number; editingCommand?: string } {
  const parts = rawKey.split('+').map((p) => p.trim()).filter(Boolean)
  const modNames = new Set((extraModifiers ?? []).map((m) => m.toLowerCase()))
  let keyToken = parts.pop() || ''
  for (const prefix of parts) {
    modNames.add(prefix.toLowerCase())
  }
  if (!keyToken && parts.length === 0) throw new Error('Unsupported browser key')

  let modifiers = 0
  if (modNames.has('alt') || modNames.has('option')) modifiers |= 1
  if (modNames.has('ctrl') || modNames.has('control') || modNames.has('ctrlcmd')) modifiers |= 2
  if (modNames.has('meta') || modNames.has('cmd') || modNames.has('command') || modNames.has('win') || modNames.has('super')) modifiers |= 4
  if (modNames.has('shift')) modifiers |= 8

  const lower = keyToken.toLowerCase()
  let desc: KeyDescriptor | undefined = SPECIAL_KEYS[lower]
  if (!desc && keyToken.length === 1) {
    const codePoint = keyToken.charCodeAt(0)
    if (lower >= 'a' && lower <= 'z') {
      const upper = lower.toUpperCase()
      const hasShift = Boolean(modifiers & 8) || ((modifiers & (2 | 4 | 1)) === 0 && keyToken !== lower)
      desc = {
        key: hasShift ? upper : lower,
        code: `Key${upper}`,
        keyCode: upper.charCodeAt(0),
        text: (modifiers & (2 | 4 | 1)) === 0 ? (hasShift ? upper : lower) : undefined
      }
    } else if (lower >= '0' && lower <= '9') {
      desc = {
        key: keyToken,
        code: `Digit${keyToken}`,
        keyCode: codePoint,
        text: (modifiers & (2 | 4 | 1)) === 0 ? keyToken : undefined
      }
    } else if (codePoint >= 33 && codePoint <= 126) {
      desc = {
        key: keyToken,
        code: keyToken,
        keyCode: codePoint,
        text: (modifiers & (2 | 4 | 1)) === 0 ? keyToken : undefined
      }
    }
  }
  if (!desc) throw new Error(`Unsupported browser key: ${rawKey}`)

  const isPrimaryMod = Boolean((modifiers & 2) || (modifiers & 4)) && !(modifiers & 1)
  let editingCommand: string | undefined
  if (isPrimaryMod && !(modifiers & 8)) {
    if (lower === 'a') editingCommand = 'selectAll'
    else if (lower === 'c') editingCommand = 'copy'
    else if (lower === 'x') editingCommand = 'cut'
    else if (lower === 'v') editingCommand = 'paste'
    else if (lower === 'z') editingCommand = 'undo'
    else if (lower === 'y') editingCommand = 'redo'
  } else if (isPrimaryMod && (modifiers & 8) && lower === 'z') {
    editingCommand = 'redo'
  }

  return { key: desc, modifiers, editingCommand }
}

const conversationMethods = new Set(['chat', 'agent.runTurn', 'agent/runTurn'])
const conversationTerminalEvents = new Set(['done', 'error', 'cancelled', 'result'])

export class BrowserConversationActivity {
  private readonly turns = new Map<number, string>()
  private readonly sessionCounts = new Map<string, number>()

  isRunning(sessionId: string): boolean {
    return this.sessionCounts.has(sessionId)
  }

  observe({ id, event, requestMethod, sessionId }: DaemonMessage): string | undefined {
    if (!Number.isSafeInteger(id) || id <= 0 || !requestMethod || !conversationMethods.has(requestMethod)) return

    if (conversationTerminalEvents.has(event)) {
      const owner = this.turns.get(id)
      if (!owner) return
      this.turns.delete(id)
      const remaining = this.sessionCounts.get(owner)! - 1
      if (remaining > 0) {
        this.sessionCounts.set(owner, remaining)
        return
      }
      this.sessionCounts.delete(owner)
      return owner
    }

    if (typeof sessionId !== 'string' || !sessionId || this.turns.has(id)) return
    const previous = this.sessionCounts.get(sessionId) ?? 0
    this.turns.set(id, sessionId)
    this.sessionCounts.set(sessionId, previous + 1)
    return previous === 0 ? sessionId : undefined
  }

  clear(): string[] {
    const runningSessions = [...this.sessionCounts.keys()]
    this.turns.clear()
    this.sessionCounts.clear()
    return runningSessions
  }
}

/** Real Chromium views, with browser-local input. No OS input injection or window activation. */
export class ConversationBrowser {
  private readonly sessions = new Map<string, BrowserSession>()
  private readonly requests = new Map<string, { scope: string; controller: AbortController; agent: boolean; tab?: Tab }>()
  private readonly remoteStreams = new Map<string, Map<string, RemoteViewer>>()
  private remoteBackingWindow: BrowserWindow | null = null
  private layout: BrowserPanelLayout | null = null
  private modalVisible = false
  private approvalVisible = false
  private overlayHandoff?: { tab: Tab; capture: Promise<OverlayCapture | null>; release: () => void }
  private disposed = false

  constructor(
    private readonly window: BrowserWindow,
    private readonly changed: (state: ConversationBrowserState) => void,
    private readonly approvalHandler?: BrowserApprovalHandler,
    private readonly windowOptions?: BrowserWindowOptions,
    private readonly conversationActivity = new BrowserConversationActivity()
  ) {}

  setIcon(iconPath: string): void {
    if (this.windowOptions) this.windowOptions.icon = iconPath
    if (this.disposed) return
    for (const owner of this.sessions.values()) {
      const standalone = owner.standalone
      if (standalone && !standalone.window.isDestroyed()) standalone.window.setIcon(iconPath)
    }
  }

  publishConversationActivity(sessionIds: Iterable<string>, finished = false): void {
    const changed = new Set(sessionIds)
    for (const owner of this.sessions.values()) {
      if (!changed.has(owner.sessionId)) continue
      if (finished) {
        for (const presentation of ['panel', 'window'] as const) {
          if (owner.autoClose[presentation]) this.closePresentation(owner, presentation)
        }
      }
      this.publish(owner)
    }
  }

  private closePresentation(owner: BrowserSession, presentation: BrowserPresentation): void {
    delete owner.autoClose[presentation]
    const tabs = [...owner.tabs.values()].filter(tab => tab.presentation === presentation)
    for (const tab of tabs) this.closeTab(owner, tab)
    if (presentation === 'window' && owner.standalone) {
      const { window } = owner.standalone
      owner.standalone = undefined
      if (!window.isDestroyed()) window.destroy()
    }
  }

  private async askApproval(owner: BrowserSession, req: BrowserApprovalRequest): Promise<BrowserApprovalDecision> {
    if (!this.approvalHandler || this.disposed) {
      return { id: req.id, approved: false }
    }
    try {
      return await this.approvalHandler(req)
    } catch {
      return { id: req.id, approved: false }
    } finally {
      if (this.disposed || !this.sessions.has(owner.scope)) {
        // session already cleaned up
      }
    }
  }

  startRemoteStream(
    scope: string,
    viewport: { width: number; height: number },
    onFrame: (frame: RemoteBrowserFrame) => void
  ): () => void {
    const viewerId = randomUUID()
    let viewers = this.remoteStreams.get(scope)
    if (!viewers) {
      viewers = new Map()
      this.remoteStreams.set(scope, viewers)
    }
    viewers.set(viewerId, {
      id: viewerId,
      width: Math.max(280, Math.min(1920, Math.round(viewport.width) || 520)),
      height: Math.max(220, Math.min(1440, Math.round(viewport.height) || 680)),
      onFrame
    })
    this.applyLayout()
    this.syncRemoteScreencasts()
    return () => {
      const current = this.remoteStreams.get(scope)
      if (!current) return
      current.delete(viewerId)
      if (current.size === 0) this.remoteStreams.delete(scope)
      this.applyLayout()
      this.syncRemoteScreencasts()
    }
  }

  async dispatchRemoteInput(scope: string, input: RemoteBrowserInput): Promise<void> {
    if (this.disposed) return
    const owner = this.sessions.get(scope)
    if (!owner) return
    const tab = owner.tabs.get(owner.selected.panel || '')
    if (!tab) return
    await tab.ready
    if (this.disposed || tab.view.webContents.isDestroyed()) return
    const debuggerApi = this.debuggerFor(tab.view.webContents)

    const clampCoord = (value: number): number =>
      Number.isFinite(value) ? Math.max(0, Math.min(10000, Math.round(value))) : 0

    switch (input.type) {
      case 'mousePressed':
      case 'mouseReleased':
      case 'mouseMoved':
        await debuggerApi.sendCommand('Input.dispatchMouseEvent', {
          type: input.type,
          x: clampCoord(input.x),
          y: clampCoord(input.y),
          button: input.button ?? 'none',
          clickCount: input.type === 'mouseMoved' ? undefined : (input.clickCount ?? 1),
          buttons: input.type === 'mouseReleased' ? 0 : input.button === 'left' ? 1 : input.button === 'right' ? 2 : input.button === 'middle' ? 4 : 0
        })
        break
      case 'mouseWheel':
        await debuggerApi.sendCommand('Input.dispatchMouseEvent', {
          type: 'mouseWheel',
          x: clampCoord(input.x),
          y: clampCoord(input.y),
          deltaX: Math.max(-3000, Math.min(3000, Math.round(input.deltaX || 0))),
          deltaY: Math.max(-3000, Math.min(3000, Math.round(input.deltaY || 0)))
        })
        break
      case 'keyDown':
      case 'keyUp':
        await debuggerApi.sendCommand('Input.dispatchKeyEvent', {
          type: input.type,
          key: input.key,
          code: input.code,
          windowsVirtualKeyCode: input.keyCode,
          modifiers: input.modifiers ?? 0,
          ...(input.type === 'keyDown' && input.text ? { text: input.text, unmodifiedText: input.text } : {})
        })
        break
      case 'insertText':
        if (input.text) {
          await debuggerApi.sendCommand('Input.insertText', { text: input.text })
        }
        break
    }
  }

  state(scope: string, presentation?: BrowserPresentation): ConversationBrowserState {
    const owner = this.owner(scope)
    const activeTab = presentation ? undefined : this.agentTab(owner)
    const autoClosePresentation = presentation ?? activeTab?.presentation
    return {
      scope,
      sessionId: owner.sessionId,
      paused: owner.paused,
      busy: owner.busy,
      conversationRunning: this.conversationActivity.isRunning(owner.sessionId),
      autoClose: autoClosePresentation ? owner.autoClose[autoClosePresentation] === true : false,
      activeTabId: presentation ? owner.selected[presentation] : activeTab?.id,
      tabCount: owner.tabs.size,
      tabs: [...owner.tabs.values()].filter(tab => !presentation || tab.presentation === presentation).map(tab => {
        const page = tab.view.webContents
        const rawUrl = page.getURL()
        const url = tab.error
          ? (tab.targetUrl || (isBlankOrErrorUrl(rawUrl) ? 'about:blank' : rawUrl))
          : (isBlankOrErrorUrl(rawUrl) ? (tab.targetUrl || 'about:blank') : rawUrl)
        const rawTitle = page.getTitle()
        const title = tab.error
          ? fallbackTitleForUrl(url)
          : (!rawTitle || rawTitle === 'about:blank' ? '新标签页' : rawTitle)
        return {
          id: tab.id,
          presentation: tab.presentation,
          title,
          url,
          loading: page.isLoading(),
          canGoBack: page.navigationHistory.canGoBack(),
          canGoForward: page.navigationHistory.canGoForward(),
          agentControlled: Boolean(tab.cursor) && !owner.paused,
          faviconUrl: tab.faviconUrl,
          error: tab.error
        }
      })
    }
  }

  stateForSession(sessionId: string, presentation?: BrowserPresentation): ConversationBrowserState | null {
    const owner = [...this.sessions.values()].find(item => item.sessionId === sessionId)
    return owner ? this.state(owner.scope, presentation) : null
  }

  ensure(scope: string, sessionId: string): ConversationBrowserState {
    if (!/^[a-f0-9]{64}$/.test(scope) || !sessionId || sessionId.length > 256) throw new Error('Invalid browser owner')
    if (this.disposed) throw new Error('浏览器已关闭')
    if (!this.sessions.has(scope)) {
      if (this.sessions.size >= 12) {
        const empty = [...this.sessions.values()].find(owner => !owner.tabs.size && !owner.busy)
        if (empty) this.sessions.delete(empty.scope)
        else throw new Error('浏览器会话数量已达上限，请关闭其他会话的标签页')
      }
      this.sessions.set(scope, {
        scope,
        sessionId,
        tabs: new Map(),
        selected: {},
        autoClose: {},
        paused: false,
        busy: false,
        queue: Promise.resolve(),
        permissionDecisions: new Map(),
        preApprovedDownloads: new Set(),
        downloads: [],
        downloadWaiters: []
      })
    }
    if (this.owner(scope).sessionId !== sessionId) throw new Error('Browser owner mismatch')
    return this.state(scope)
  }

  async openPanel(scope: string, sessionId: string): Promise<ConversationBrowserState> {
    this.ensure(scope, sessionId)
    if (!this.owner(scope).selected.panel) await this.enqueue(scope, sessionId, { action: 'open' }, { ensurePanel: true })
    return this.state(scope, 'panel')
  }

  async execute(
    scope: string, sessionId: string, command: BrowserCommand, requestId?: string
  ): Promise<Record<string, unknown>> {
    return this.enqueue(scope, sessionId, command, { requestId })
  }

  private async enqueue(scope: string, sessionId: string, command: BrowserCommand, {
    requestId, uiPresentation = 'panel', sourceIsOpen, ensurePanel = false
  }: {
    requestId?: string; uiPresentation?: BrowserPresentation; sourceIsOpen?: () => boolean; ensurePanel?: boolean
  }): Promise<Record<string, unknown>> {
    this.ensure(scope, sessionId)
    const owner = this.owner(scope)
    const controller = new AbortController()
    const operationId = requestId || randomUUID()
    const request: { scope: string; controller: AbortController; agent: boolean; tab?: Tab } = { scope, controller, agent: !!requestId }
    this.requests.set(operationId, request)
    const operation = owner.queue.catch(() => undefined).then(async () => {
      this.check(owner, controller.signal, request.agent)
      if (sourceIsOpen && !sourceIsOpen()) throw new Error('浏览器操作来源已关闭')
      if (ensurePanel && owner.selected.panel) return {}
      const agentInvocation = request.agent && command.presentation !== 'window' && (
        command.action === 'open' || command.action === 'tabs' || this.agentTab(owner, command.tab_id)?.presentation !== 'window'
      )
      owner.busy = true
      this.publish(owner, agentInvocation)
      try {
        return await this.run(owner, command, controller.signal, request.agent, uiPresentation, tab => { request.tab = tab })
      } finally {
        owner.busy = false
        this.publish(owner)
      }
    })
    owner.queue = operation
    try {
      return await operation
    } finally {
      this.requests.delete(operationId)
    }
  }

  cancel(requestId: string): void {
    this.requests.get(requestId)?.controller.abort()
  }

  pause(scope: string, paused: boolean, presentation?: BrowserPresentation): ConversationBrowserState {
    const owner = this.owner(scope)
    owner.paused = paused
    if (paused) {
      for (const request of this.requests.values()) {
        if (request.scope === scope && request.agent) request.controller.abort()
      }
    }
    for (const tab of owner.tabs.values()) {
      if (tab.cursor) void this.renderVirtualCursor(owner, tab)
    }
    this.publish(owner)
    return this.state(scope, presentation)
  }

  cancelAgentRequests(): void {
    for (const request of this.requests.values()) {
      if (request.agent) request.controller.abort()
    }
  }

  setLayout(layout: BrowserPanelLayout | null): void {
    this.overlayHandoff?.release()
    this.layout = layout
    this.applyLayout()
  }

  setModalVisible(visible: boolean): void {
    this.overlayHandoff?.release()
    this.modalVisible = visible
    this.applyLayout()
  }

  setApprovalVisible(visible: boolean): void {
    if (this.approvalVisible === visible) return
    this.approvalVisible = visible
    if (visible) this.overlayHandoff?.release()
    this.applyLayout()
  }

  async captureOverlayFrame(scope: string, tabId: string): Promise<string | null> {
    if (typeof scope !== 'string' || typeof tabId !== 'string') return null
    const capture = await this.captureDesktopOverlay(scope, tabId)
    return capture?.isCurrent() ? capture.preview.source : null
  }

  async captureApprovalOverlay(): Promise<OverlayCapture | null> {
    const scope = this.layout?.scope
    const tabId = scope && this.sessions.get(scope)?.selected.panel
    return scope && tabId ? this.captureDesktopOverlay(scope, tabId) : null
  }

  private async captureDesktopOverlay(scope: string, tabId: string): Promise<OverlayCapture | null> {
    const layout = this.layout
    const owner = this.sessions.get(scope)
    const tab = owner?.tabs.get(tabId)
    if (!layout?.visible || layout.scope !== scope || !owner || tab?.presentation !== 'panel') return null
    const { view } = tab
    const page = view.webContents
    const isVisible = () => !this.disposed && this.layout === layout && !this.modalVisible && !this.approvalVisible &&
      !this.window.isDestroyed() && this.window.isVisible() && !this.window.isMinimized() &&
      tab.hostWindow === this.window && view.getVisible()

    try {
      if (!isVisible() || owner.selected.panel !== tabId || tab.error || page.isDestroyed()) return null
      const url = page.getURL()
      if (isBlankOrErrorUrl(url)) return null
      const revision = tab.documentRevision
      const isCurrent = () => !this.disposed && this.layout?.scope === scope &&
        owner.selected.panel === tabId && owner.tabs.get(tabId) === tab && !tab.error &&
        !page.isDestroyed() && tab.documentRevision === revision && page.getURL() === url
      if (this.overlayHandoff?.tab === tab) {
        const capture = await this.overlayHandoff.capture
        return capture?.isCurrent() && isVisible() ? capture : null
      }
      this.overlayHandoff?.release()
      const abort = new AbortController()
      const release = () => {
        clearTimeout(deadline)
        this.overlayHandoff = undefined
        abort.abort()
      }
      const deadline = setTimeout(release, OVERLAY_HANDOFF_MS)
      const capture = new Promise<OverlayCapture | null>(resolve => {
        let settled = false
        const finish = (frame: OverlayCapture | null) => {
          if (settled) return
          settled = true
          clearTimeout(timeout)
          abort.signal.removeEventListener('abort', cancel)
          resolve(frame)
        }
        const cancel = () => finish(null)
        const timeout = setTimeout(cancel, OVERLAY_CAPTURE_MS)
        abort.signal.addEventListener('abort', cancel, { once: true })
        void Promise.resolve().then(async () => {
          if (settled || !isVisible() || !isCurrent()) return null
          const image = await page.capturePage(undefined, { stayHidden: true })
          if (settled || !isVisible() || !isCurrent() || image.isEmpty()) return null
          const { width, height } = image.getSize()
          const scale = Math.min(1, 1600 / Math.max(width, height))
          const bounded = scale < 1 ? image.resize({ width: Math.max(1, Math.round(width * scale)), height: Math.max(1, Math.round(height * scale)) }) : image
          const jpeg = bounded.toJPEG(75)
          if (jpeg.length === 0 || jpeg.length > 2 * 1024 * 1024) return null
          return { preview: { scope, tabId, url, source: `data:image/jpeg;base64,${jpeg.toString('base64')}` }, isCurrent }
        }).then(finish, cancel)
      })
      this.overlayHandoff = { tab, capture, release }
      const frame = await capture
      return !abort.signal.aborted && frame?.isCurrent() && isVisible() ? frame : null
    } catch {
      return null
    }
  }

  recordCommandError(scope: string, command: BrowserCommand, error: unknown, presentation: BrowserPresentation = 'panel'): void {
    const owner = this.sessions.get(scope)
    if (!owner) return
    if (command.action === 'open') return // Navigation records errors on the newly created tab.
    const tab = owner.tabs.get(command.tab_id || owner.selected[presentation] || '')
    if (tab?.presentation !== presentation) return
    if (typeof command.url === 'string' && command.url.trim()) {
      tab.targetUrl = command.url.trim()
    }
    tab.error = error instanceof Error ? error.message : String(error)
    this.applyLayout()
    this.publish(owner)
  }

  private ensureRemoteBackingWindow(width: number, height: number): BrowserWindow {
    if (this.remoteBackingWindow && !this.remoteBackingWindow.isDestroyed()) {
      const [curW, curH] = this.remoteBackingWindow.getContentSize()
      if (Math.abs((curW ?? 0) - width) > 4 || Math.abs((curH ?? 0) - height) > 4) {
        this.remoteBackingWindow.setContentSize(width, height)
      }
      return this.remoteBackingWindow
    }
    const backing = new BrowserWindow({
      show: false,
      width,
      height,
      frame: false,
      skipTaskbar: true,
      focusable: false,
      paintWhenInitiallyHidden: true,
      enableLargerThanScreen: true,
      webPreferences: { sandbox: true, contextIsolation: true, nodeIntegration: false }
    })
    this.remoteBackingWindow = backing
    return backing
  }

  private remoteViewportFor(scope: string): { width: number; height: number } | null {
    const viewers = this.remoteStreams.get(scope)
    if (!viewers || viewers.size === 0) return null
    let width = 0
    let height = 0
    for (const viewer of viewers.values()) {
      width = Math.max(width, viewer.width)
      height = Math.max(height, viewer.height)
    }
    return { width: Math.max(280, width), height: Math.max(220, height) }
  }

  private detachView(tab: Tab): void {
    if (this.overlayHandoff?.tab === tab) this.overlayHandoff.release()
    const previous = tab.hostWindow
    tab.hostWindow = undefined
    if (previous && !previous.isDestroyed()) previous.contentView.removeChildView(tab.view)
  }

  private attachViewToHost(tab: Tab, host: BrowserWindow): void {
    if (tab.hostWindow === host) return
    this.detachView(tab)
    if (host.isDestroyed()) return
    host.contentView.addChildView(tab.view)
    tab.hostWindow = host
  }

  private applyLayout(): void {
    if (this.disposed || this.window.isDestroyed()) return
    for (const owner of this.sessions.values()) {
      const remoteViewport = this.remoteViewportFor(owner.scope)
      for (const tab of owner.tabs.values()) {
        if (tab.presentation === 'window') {
          const standalone = owner.standalone
          const layout = standalone?.layout
          const host = standalone?.window
          if (host && !host.isDestroyed() && layout?.visible && !standalone?.overlay && owner.selected.window === tab.id && !tab.error) {
            this.attachViewToHost(tab, host)
            tab.view.setBounds(browserBounds(layout.bounds, host.webContents.getZoomFactor(), host.getContentBounds()))
            tab.view.setVisible(true)
          } else {
            tab.view.setVisible(false)
          }
          continue
        }
        const showDesktop = Boolean(
          this.layout?.visible
          && this.layout.bounds.width > 0
          && this.layout.bounds.height > 0
          && !this.modalVisible
          && !this.approvalVisible
          && this.layout.scope === owner.scope
          && owner.selected.panel === tab.id
          && !tab.error
        )
        const showRemote = Boolean(
          !showDesktop
          && remoteViewport
          && owner.selected.panel === tab.id
          && !tab.error
        )
        if (!showDesktop && this.overlayHandoff?.tab === tab) this.overlayHandoff.release()
        if (showDesktop && this.layout) {
          this.attachViewToHost(tab, this.window)
          tab.view.setBounds(browserBounds(this.layout.bounds, this.window.webContents.getZoomFactor(), this.window.getContentBounds()))
          tab.view.setVisible(true)
        } else if (showRemote && remoteViewport) {
          const backing = this.ensureRemoteBackingWindow(remoteViewport.width, remoteViewport.height)
          this.attachViewToHost(tab, backing)
          tab.view.setBounds({ x: 0, y: 0, width: remoteViewport.width, height: remoteViewport.height })
          tab.view.setVisible(true)
        } else {
          this.attachViewToHost(tab, this.window)
          tab.view.setVisible(false)
        }
      }
    }
  }

  private syncRemoteScreencasts(): void {
    if (this.disposed) return
    for (const owner of this.sessions.values()) {
      const viewport = this.remoteViewportFor(owner.scope)
      for (const tab of owner.tabs.values()) {
        const currentUrl = tab.view.webContents.isDestroyed() ? 'about:blank' : tab.view.webContents.getURL()
        const shouldStream = Boolean(
          viewport
          && owner.selected.panel === tab.id
          && !tab.error
          && (!isBlankOrErrorUrl(currentUrl) || (tab.targetUrl && tab.targetUrl !== 'about:blank'))
        )
        const desiredKey = shouldStream && viewport ? `${viewport.width}x${viewport.height}` : undefined
        if (tab.screencastKey === desiredKey) continue
        tab.screencastKey = desiredKey
        void tab.ready.then(async () => {
          if (this.disposed || tab.view.webContents.isDestroyed()) return
          const debuggerApi = tab.view.webContents.debugger
          if (!debuggerApi.isAttached()) debuggerApi.attach('1.3')
          if (!desiredKey || !viewport) {
            await debuggerApi.sendCommand('Page.stopScreencast').catch(() => undefined)
            return
          }
          if (tab.screencastKey !== desiredKey) return
          await debuggerApi.sendCommand('Page.startScreencast', {
            format: 'jpeg',
            quality: 80,
            maxWidth: viewport.width,
            maxHeight: viewport.height,
            everyNthFrame: 1
          }).catch(() => undefined)
        }).catch(() => undefined)
      }
    }
  }

  private agentTab(owner: BrowserSession, tabId?: string): Tab | undefined {
    // Keep a closed agent target stale, so a later unaddressed input cannot land in another tab.
    return owner.tabs.get(tabId || (owner.agentTabId ?? owner.selected.panel ?? owner.selected.window ?? ''))
  }

  private owner(scope: string): BrowserSession {
    const owner = this.sessions.get(scope)
    if (!owner) throw new Error('尚未打开此会话的浏览器')
    return owner
  }

  private check(owner: BrowserSession, signal: AbortSignal, agent: boolean): void {
    if (this.disposed || signal.aborted) throw new Error('浏览器操作已取消；请读取页面后再继续')
    if (agent && owner.paused) throw new Error('用户已暂停 Agent 浏览器操作，请等待用户恢复')
  }

  private publish(owner: BrowserSession, agentInvocation = false): void {
    if (!this.disposed && !this.window.isDestroyed()) {
      const panelState = this.state(owner.scope, 'panel')
      this.changed(agentInvocation ? { ...panelState, agentInvocation: true } : panelState)
      const standalone = owner.standalone?.window
      if (standalone && !standalone.isDestroyed()) standalone.webContents.send('browser-window:changed', this.state(owner.scope, 'window'))
      this.syncRemoteScreencasts()
    }
  }

  private configureSession(owner: BrowserSession, isolatedSession: Electron.Session): void {
    if (owner.sessionConfigured) return
    owner.sessionConfigured = true

    isolatedSession.setPermissionRequestHandler((webContents, permission, callback, details) => {
      const mediaTypes = (details as { mediaTypes?: string[] } | undefined)?.mediaTypes
      const normalized = normalizePermissionName(permission, mediaTypes)
      if (normalized === 'pointerlock') { callback(false); return }
      const url = details?.requestingUrl || webContents.getURL() || 'about:blank'
      const origin = originForUrl(url)
      const cacheKey = `${origin}::${normalized}`

      if (owner.permissionDecisions.has(cacheKey)) {
        callback(owner.permissionDecisions.get(cacheKey) === true)
        return
      }
      if (!this.approvalHandler || this.disposed) {
        callback(false)
        return
      }

      void this.askApproval(owner, {
        id: randomUUID(),
        kind: 'permission',
        scope: owner.scope,
        sessionId: owner.sessionId,
        origin,
        url,
        permission: normalized,
        permissionLabel: formatPermissionLabel(permission, mediaTypes),
        allowRememberSession: true
      }).then((decision) => {
        if (decision.rememberSession) {
          owner.permissionDecisions.set(cacheKey, decision.approved)
        }
        callback(decision.approved)
      }).catch(() => callback(false))
    })

    isolatedSession.setPermissionCheckHandler((webContents, permission, requestingOrigin, details) => {
      const mediaTypes = (details as { mediaType?: string } | undefined)?.mediaType
        ? [(details as { mediaType?: string }).mediaType!]
        : undefined
      const normalized = normalizePermissionName(permission, mediaTypes)
      if (normalized === 'pointerlock') return false
      const origin = requestingOrigin || originForUrl(webContents?.getURL?.() || '')
      return owner.permissionDecisions.get(`${origin}::${normalized}`) === true
    })

    isolatedSession.removeAllListeners?.('will-download')
    isolatedSession.on?.('will-download', (_event, item) => {
      const url = item.getURL()
      const filename = sanitizeDownloadFilename(item.getFilename() || filenameFromUrl(url))
      const totalBytes = item.getTotalBytes()
      const origin = originForUrl(url)
      const savePath = uniqueDownloadPath(filename)
      const preApproved = owner.preApprovedDownloads.delete(url)

      const finishSetup = (approved: boolean) => {
        if (!approved || this.disposed) {
          try {
            item.cancel()
          } catch {
            // ignore
          }
          const cancelledRecord: DownloadRecord = {
            id: randomUUID(),
            url,
            filename,
            savePath: '',
            totalBytes,
            receivedBytes: 0,
            state: 'cancelled',
            startedAt: Date.now(),
            finishedAt: Date.now()
          }
          pushCapped(owner.downloads, cancelledRecord, MAX_DOWNLOAD_ENTRIES)
          const waiters = owner.downloadWaiters.splice(0)
          for (const resolve of waiters) resolve(cancelledRecord)
          return
        }

        try {
          item.setSavePath(savePath)
        } catch {
          // ignore
        }
        const record: DownloadRecord = {
          id: randomUUID(),
          url,
          filename,
          savePath,
          totalBytes,
          receivedBytes: 0,
          state: 'in_progress',
          startedAt: Date.now()
        }
        pushCapped(owner.downloads, record, MAX_DOWNLOAD_ENTRIES)
        item.on('updated', (_ev, state) => {
          record.receivedBytes = item.getReceivedBytes()
          if (item.getTotalBytes() > 0) record.totalBytes = item.getTotalBytes()
          if (state === 'interrupted') record.state = 'interrupted'
        })
        item.once('done', (_ev, state) => {
          record.receivedBytes = item.getReceivedBytes()
          if (item.getTotalBytes() > 0) record.totalBytes = item.getTotalBytes()
          record.state = state === 'completed' ? 'completed' : state === 'cancelled' ? 'cancelled' : 'interrupted'
          record.finishedAt = Date.now()
          const waiters = owner.downloadWaiters.splice(0)
          for (const resolve of waiters) resolve(record)
        })
        try {
          if (item.isPaused()) item.resume()
        } catch {
          // ignore
        }
      }

      if (preApproved) {
        finishSetup(true)
        return
      }

      // Pause synchronously while Desktop confirmation modal is presented.
      try {
        item.pause()
      } catch {
        // ignore
      }
      void this.askApproval(owner, {
        id: randomUUID(),
        kind: 'download',
        scope: owner.scope,
        sessionId: owner.sessionId,
        origin,
        url,
        filename,
        totalBytes: totalBytes > 0 ? totalBytes : undefined,
        savePath,
        allowRememberSession: false
      }).then((decision) => finishSetup(decision.approved))
    })
  }

  private ensureStandalone(owner: BrowserSession): BrowserWindow {
    if (owner.standalone) return owner.standalone.window
    if (!this.windowOptions) throw new Error('独立浏览器窗口暂不可用')
    const host = createBrowserWindow(this.windowOptions, {
      state: () => this.state(owner.scope, 'window'),
      command: async command => {
        try {
          await this.enqueue(owner.scope, owner.sessionId, command, {
            uiPresentation: 'window', sourceIsOpen: () => owner.standalone === standalone
          })
        } catch (error) {
          if (owner.standalone === standalone) this.recordCommandError(owner.scope, command, error, 'window')
          throw error
        }
        return this.state(owner.scope, 'window')
      },
      layout: layout => {
        standalone.layout = layout?.scope === owner.scope ? layout : null
        this.applyLayout()
      },
      overlay: visible => {
        standalone.overlay = visible
        this.applyLayout()
      },
      resize: () => this.applyLayout(),
      closed: () => {
        if (owner.standalone !== standalone) return
        owner.standalone = undefined
        delete owner.autoClose.window
        for (const tab of [...owner.tabs.values()]) {
          if (tab.presentation === 'window') this.closeTab(owner, tab)
        }
      }
    })
    const standalone = { ...host, layout: null as BrowserPanelLayout | null, overlay: false }
    // If WebContentsView construction fails, avoid an unhandled rejection from the shell.
    void standalone.ready.catch(() => undefined)
    owner.standalone = standalone
    return standalone.window
  }

  private newTab(owner: BrowserSession, presentation: BrowserPresentation): Tab {
    if (owner.tabs.size >= 6) throw new Error('每个会话最多打开 6 个标签页')
    const host = presentation === 'window' ? this.ensureStandalone(owner) : this.window
    const partition = `persist:seekclaw-browser-${owner.scope}`
    const isolatedSession = session.fromPartition(partition)
    this.configureSession(owner, isolatedSession)

    const view = new WebContentsView({
      webPreferences: {
        partition,
        sandbox: true,
        contextIsolation: true,
        nodeIntegration: false,
        webSecurity: true,
        allowRunningInsecureContent: false,
        backgroundThrottling: false,
        navigateOnDragDrop: false,
        disableDialogs: true
      }
    })
    const tab: Tab = {
      id: randomUUID(),
      view,
      ready: Promise.resolve(),
      presentation,
      documentRevision: 0,
      consoleLogs: [],
      networkLogs: [],
      pendingNetwork: new Map()
    }
    owner.tabs.set(tab.id, tab)
    owner.selected[presentation] = tab.id
    this.attachViewToHost(tab, host)
    view.setBounds({ x: 0, y: 48, width: 1000, height: 700 })
    view.setVisible(false)

    const page = view.webContents
    if (presentation === 'panel') {
      const guardInput = (event: Electron.Event) => {
        if (tab.hostWindow === this.window && (this.approvalVisible || this.overlayHandoff?.tab === tab)) {
          event.preventDefault()
        }
      }
      page.on('before-mouse-event', guardInput)
      page.on('before-input-event', guardInput)
    }
    const guard = (event: Electron.Event, url: string) => {
      try {
        browserUrl(url)
      } catch {
        event.preventDefault()
      }
    }
    page.on('will-navigate', guard)
    page.on('will-redirect', guard)
    page.on('will-frame-navigate', (event) => guard(event, event.url))
    page.on('will-attach-webview', event => event.preventDefault())
    page.setWindowOpenHandler(({ url }) => {
      try {
        const safeUrl = browserUrl(url)
        // Electron reports the source WebContents, but no originating input
        // event. Only a matching in-flight agent action supplies provenance.
        const source = tab.agentPopupSignal
        if (this.disposed || !owner.tabs.has(tab.id) || (source && (source.aborted || owner.paused))) return { action: 'deny' }
        void this.enqueue(owner.scope, owner.sessionId, { action: 'open', url: safeUrl, presentation }, {
          requestId: source ? randomUUID() : undefined,
          uiPresentation: presentation,
          sourceIsOpen: () => owner.tabs.has(tab.id) && !source?.aborted
        }).catch(() => undefined)
      } catch {
        /* External protocols and local files stay blocked. */
      }
      return { action: 'deny' }
    })
    page.on('did-start-loading', () => this.publish(owner))
    page.on('did-stop-loading', () => {
      this.publish(owner)
      // Chromium may omit the favicon event when a reload reports the same URL.
      // Only fall back to icons explicitly declared by this committed document.
      if (!tab.faviconSource && !tab.error && !isBlankOrErrorUrl(page.getURL())) {
        const revision = tab.documentRevision
        void page.executeJavaScriptInIsolatedWorld(999, [{
          code: browserPageScript({ action: 'favicon_links' }, '')
        }]).then((icons: unknown) => {
          if (this.disposed || tab.documentRevision !== revision || !owner.tabs.has(tab.id) || tab.faviconSource || !Array.isArray(icons)) return
          this.setFaviconCandidates(owner, tab, isolatedSession, icons)
        }).catch(() => undefined)
      }
    })
    page.on('dom-ready', () => { if (tab.cursor) void this.renderVirtualCursor(owner, tab) })
    page.on('did-start-navigation', (event) => {
      if (event.isMainFrame && !event.isSameDocument) {
        tab.documentRevision++
        tab.faviconRequest?.abort()
      }
    })
    page.on('page-title-updated', () => this.publish(owner))
    page.on('page-favicon-updated', (_event, favicons) => this.setFaviconCandidates(owner, tab, isolatedSession, favicons))
    page.on('did-navigate', () => {
      const currentUrl = page.getURL()
      this.clearFavicon(tab)
      if (!isBlankOrErrorUrl(currentUrl)) {
        tab.targetUrl = currentUrl
        tab.error = undefined
      }
      this.applyLayout()
      this.publish(owner)
    })
    page.on('did-navigate-in-page', () => this.publish(owner))
    page.on('did-fail-load', (_event, code, description, validatedURL, isMainFrame) => {
      if (isMainFrame && code !== -3) {
        if (!isBlankOrErrorUrl(validatedURL)) {
          tab.targetUrl = validatedURL
        }
        this.clearFavicon(tab)
        tab.error = `${description} (${code})`
        this.applyLayout()
        this.publish(owner)
      }
    })
    page.on('render-process-gone', () => {
      this.clearFavicon(tab)
      tab.error = '页面进程已退出，请刷新重试'
      this.publish(owner)
    })
    page.on('will-prevent-unload', event => event.preventDefault())

    page.on('console-message', ({ level, message, sourceId, lineNumber }) => {
      if (!message) return
      pushCapped(tab.consoleLogs, {
        level,
        message: message.slice(0, 2000),
        source: sourceId,
        line: lineNumber,
        timestamp: Date.now()
      }, MAX_LOG_ENTRIES)
    })

    if (typeof page.debugger?.on === 'function') {
      page.debugger.on('message', (_event, method, params) => {
        if (this.disposed || page.isDestroyed()) return
        if (method === 'Page.screencastFrame') {
          const frameParams = params as { sessionId?: number; data?: string; metadata?: { deviceWidth?: number; deviceHeight?: number } }
          if (typeof frameParams.sessionId === 'number') {
            void page.debugger.sendCommand('Page.screencastFrameAck', { sessionId: frameParams.sessionId }).catch(() => undefined)
          }
          const viewers = this.remoteStreams.get(owner.scope)
          if (!viewers || viewers.size === 0 || owner.selected.panel !== tab.id || !frameParams.data) return
          const payload: RemoteBrowserFrame = {
            scope: owner.scope,
            tabId: tab.id,
            data: frameParams.data,
            width: Math.max(1, Math.round(frameParams.metadata?.deviceWidth ?? 520)),
            height: Math.max(1, Math.round(frameParams.metadata?.deviceHeight ?? 680))
          }
          for (const viewer of viewers.values()) {
            viewer.onFrame(payload)
          }
          return
        }

        if (method === 'Network.requestWillBeSent') {
          const reqParams = params as {
            requestId?: string
            request?: { url?: string; method?: string }
            type?: string
            timestamp?: number
          }
          const reqId = reqParams.requestId
          if (!reqId) return
          tab.pendingNetwork.set(reqId, {
            requestId: reqId,
            url: String(reqParams.request?.url ?? '').slice(0, 1000),
            method: String(reqParams.request?.method ?? 'GET'),
            type: String(reqParams.type ?? 'Other'),
            timestamp: Date.now()
          })
          if (tab.pendingNetwork.size > 400) {
            const firstKey = tab.pendingNetwork.keys().next().value
            if (firstKey) tab.pendingNetwork.delete(firstKey)
          }
          return
        }

        if (method === 'Network.responseReceived') {
          const resParams = params as {
            requestId?: string
            response?: { status?: number; statusText?: string; url?: string }
            type?: string
          }
          const reqId = resParams.requestId
          if (!reqId) return
          const status = resParams.response?.status
          const entry = tab.pendingNetwork.get(reqId) ?? {
            requestId: reqId,
            url: String(resParams.response?.url ?? '').slice(0, 1000),
            method: 'GET',
            type: String(resParams.type ?? 'Other'),
            timestamp: Date.now()
          }
          entry.status = status
          entry.statusText = resParams.response?.statusText
          entry.ok = typeof status === 'number' ? status >= 200 && status < 400 : undefined
          tab.pendingNetwork.set(reqId, entry)
          return
        }

        if (method === 'Network.loadingFinished') {
          const finParams = params as { requestId?: string }
          const entry = finParams.requestId ? tab.pendingNetwork.get(finParams.requestId) : undefined
          if (!entry) return
          tab.pendingNetwork.delete(finParams.requestId!)
          entry.durationMs = Math.max(0, Date.now() - entry.timestamp)
          pushCapped(tab.networkLogs, entry, MAX_LOG_ENTRIES)
          return
        }

        if (method === 'Network.loadingFailed') {
          const failParams = params as { requestId?: string; errorText?: string }
          const entry = failParams.requestId ? tab.pendingNetwork.get(failParams.requestId) : undefined
          if (!entry) return
          tab.pendingNetwork.delete(failParams.requestId!)
          entry.ok = false
          entry.error = failParams.errorText || 'Failed'
          entry.durationMs = Math.max(0, Date.now() - entry.timestamp)
          pushCapped(tab.networkLogs, entry, MAX_LOG_ENTRIES)
        }
      })
    }

    tab.ready = page.loadURL('about:blank').then(async () => {
      page.debugger.attach('1.3')
      await page.debugger.sendCommand('Page.setInterceptFileChooserDialog', { enabled: true }).catch(() => undefined)
      await page.debugger.sendCommand('Network.enable').catch(() => undefined)
    })
    void tab.ready.catch(() => undefined)
    return tab
  }

  private setFaviconCandidates(owner: BrowserSession, tab: Tab, isolatedSession: Electron.Session, candidates: string[]): void {
    const source = candidates.find(url => /^https?:\/\//i.test(url) || /^data:image\/(?:png|jpeg|gif|webp|x-icon|vnd\.microsoft\.icon)[;,]/i.test(url))
    if (source === tab.faviconSource) return
    this.clearFavicon(tab)
    tab.faviconSource = source
    this.publish(owner)
    if (source) void this.loadFavicon(owner, tab, isolatedSession, source)
  }

  private clearFavicon(tab: Tab): void {
    tab.faviconRequest?.abort()
    tab.faviconRequest = undefined
    tab.faviconSource = undefined
    tab.faviconUrl = undefined
  }

  private async loadFavicon(owner: BrowserSession, tab: Tab, isolatedSession: Electron.Session, source: string): Promise<void> {
    const request = new AbortController()
    const signal = AbortSignal.any([request.signal, AbortSignal.timeout(4000)])
    const revision = tab.documentRevision
    const page = tab.view.webContents
    tab.faviconRequest = request
    const current = () => !signal.aborted && !this.disposed && owner.tabs.get(tab.id) === tab &&
      tab.faviconRequest === request && tab.documentRevision === revision && !page.isDestroyed()
    try {
      if (source.length > MAX_FAVICON_BYTES * 2) return
      const response = /^data:/i.test(source)
        ? await fetch(source, { signal })
        : await isolatedSession.fetch(browserUrl(source), {
          signal,
          credentials: originForUrl(source) === originForUrl(page.getURL()) ? 'include' : 'omit',
          redirect: 'error'
        })
      if (!response.ok || !response.body) return
      const reader = response.body.getReader()
      const chunks: Uint8Array[] = []
      let size = 0
      try {
        while (true) {
          const { done, value } = await reader.read()
          if (done) break
          size += value.length
          if (size > MAX_FAVICON_BYTES || !current()) return
          chunks.push(value)
        }
      } finally {
        await reader.cancel().catch(() => undefined)
      }
      if (!current()) return
      const icon = await page.executeJavaScriptInIsolatedWorld(999, [{
        code: browserPageScript({ action: 'favicon_png', bytes: Buffer.concat(chunks).toString('base64') }, '')
      }])
      if (current() && typeof icon === 'string' && /^data:image\/png;base64,[a-z0-9+/]+=*$/i.test(icon) && icon.length < 12_000) {
        tab.faviconUrl = icon
        this.publish(owner)
      }
    } catch {
      // Invalid, unavailable, oversized or stale favicon: the renderer uses its fallback icon.
    }
  }

  private async renderVirtualCursor(owner: BrowserSession, tab: Tab, effect?: VirtualCursorEffect): Promise<void> {
    const page = tab.view.webContents
    if (this.disposed || page.isDestroyed() || !tab.cursor) return
    const code = owner.paused ? browserCursorHideScript() : browserCursorMoveScript(tab.cursor.x, tab.cursor.y, effect)
    await page.executeJavaScriptInIsolatedWorld(999, [{ code }]).catch(() => undefined)
  }

  private async claimCursor(owner: BrowserSession, tab: Tab): Promise<void> {
    if (tab.cursor) return
    tab.cursor = { x: 100, y: 100 }
    this.publish(owner)
    await this.renderVirtualCursor(owner, tab)
  }

  private async locateElement(
    page: Electron.WebContents, elementId: string, snapshotId?: string, scroll = true
  ): Promise<BrowserPoint> {
    const result = await page.executeJavaScriptInIsolatedWorld(999, [{
      code: browserPageScript({ action: 'locate', element_id: elementId, snapshot_id: snapshotId, scroll }, randomUUID())
    }]) as Partial<BrowserPoint> & { browser_error?: string }
    if (result?.browser_error) throw new Error(result.browser_error)
    if (typeof result?.x !== 'number' || typeof result.y !== 'number') throw new Error('无法定位页面元素')
    return this.point(result.x, result.y)
  }

  private point(x = 100, y = 100): BrowserPoint {
    if (![x, y].every(value => Number.isFinite(value) && value >= 0 && value <= 10000)) {
      throw new Error('Invalid browser coordinates')
    }
    return { x: Math.round(x), y: Math.round(y) }
  }

  private async run(
    owner: BrowserSession, command: BrowserCommand, signal: AbortSignal, agent: boolean,
    uiPresentation: BrowserPresentation, bind: (tab: Tab) => void
  ): Promise<Record<string, unknown>> {
    const actions = new Set([
      'open', 'tabs', 'select', 'navigate', 'snapshot', 'screenshot',
      'click', 'right_click', 'double_click', 'hover', 'drag',
      'fill', 'type', 'select_option', 'press', 'scroll',
      'evaluate', 'console', 'network',
      'request_permission', 'download', 'downloads',
      'back', 'forward', 'reload', 'close', 'close_all', 'close_others'
    ])
    if (!actions.has(command.action)) throw new Error('Unsupported browser action')
    if (command.presentation !== undefined && (command.action !== 'open' || !['panel', 'window'].includes(command.presentation))) {
      throw new Error('presentation 仅用于 open，必须是 panel 或 window')
    }
    if (command.auto_close !== undefined && typeof command.auto_close !== 'boolean') {
      throw new Error('auto_close 必须是布尔值')
    }
    if (command.action === 'tabs') {
      if (command.auto_close !== undefined) {
        const target = this.agentTab(owner, command.tab_id)?.presentation ?? (agent ? 'panel' : uiPresentation)
        owner.autoClose[target] = command.auto_close
      }
      return { ...this.state(owner.scope, agent ? undefined : uiPresentation) }
    }

    const requestedPresentation = agent ? command.presentation ?? 'panel' : uiPresentation
    if (!agent && command.presentation !== undefined && command.presentation !== uiPresentation) {
      throw new Error('无法从此界面打开其他浏览器宿主')
    }
    if (command.action === 'close_all' || command.action === 'close_others') {
      const targetTab = command.tab_id ? owner.tabs.get(command.tab_id) : undefined
      const presentation = targetTab?.presentation ?? requestedPresentation
      if (!agent && presentation !== uiPresentation) throw new Error('标签页不存在，请先 open 或 tabs')
      if (command.auto_close !== undefined) owner.autoClose[presentation] = command.auto_close
      const keepId = command.tab_id ?? owner.selected[presentation]
      const keep = command.action === 'close_others'
        ? owner.tabs.get(keepId ?? '')
        : undefined
      if (command.action === 'close_others') {
        if (!keep || keep.presentation !== presentation) throw new Error('标签页不存在，请先 open 或 tabs')
        owner.selected[presentation] = keep.id
      }
      const closing = [...owner.tabs.values()].filter(item => item.presentation === presentation
        && (command.action === 'close_all' || item.id !== keep!.id))
      for (const item of closing) this.closeTab(owner, item)
      return { ...this.state(owner.scope, agent ? undefined : presentation) }
    }
    const tab = command.action === 'open'
      ? this.newTab(owner, requestedPresentation)
      : agent ? this.agentTab(owner, command.tab_id)
        : owner.tabs.get(command.tab_id || owner.selected[uiPresentation] || '')
    if (!tab || (!agent && tab.presentation !== uiPresentation)) throw new Error('标签页不存在，请先 open 或 tabs')
    if (command.auto_close !== undefined) owner.autoClose[tab.presentation] = command.auto_close
    else if (command.action === 'open' && owner.autoClose[tab.presentation] === undefined) {
      owner.autoClose[tab.presentation] = agent
    }
    bind(tab)
    if (agent) owner.agentTabId = tab.id
    owner.selected[tab.presentation] = tab.id
    this.applyLayout()
    this.publish(owner)
    await tab.ready
    if (tab.presentation === 'window') await owner.standalone?.ready
    this.check(owner, signal, agent)
    if (agent && POPUP_SOURCE_ACTIONS.has(command.action)) tab.agentPopupSignal = signal
    try {
      const result = await this.runTabCommand(owner, tab, command, signal, agent)
      if (command.action === 'close') return result
      return { ...result, presentation: tab.presentation, autoClose: owner.autoClose[tab.presentation] === true }
    } finally {
      tab.agentPopupSignal = undefined
    }
  }

  private async runTabCommand(
    owner: BrowserSession, tab: Tab, command: BrowserCommand, signal: AbortSignal, agent: boolean
  ): Promise<Record<string, unknown>> {
    if (command.action === 'open') {
      if (agent) await this.claimCursor(owner, tab)
      this.check(owner, signal, agent)
      if (command.url) tab.targetUrl = String(command.url)
      await this.navigate(owner, tab, browserUrl(command.url || 'about:blank'), signal)
    }
    const page = tab.view.webContents

    if (command.action === 'close') {
      this.closeTab(owner, tab)
      return { ...this.state(owner.scope, agent ? undefined : tab.presentation) }
    }
    if (command.action === 'console') {
      const levelFilter = command.level?.trim().toLowerCase()
      const textFilter = command.filter?.trim().toLowerCase()
      const limit = Math.max(1, Math.min(200, Math.round(command.limit ?? 50)))
      let logs = tab.consoleLogs.slice()
      if (levelFilter) logs = logs.filter((entry) => entry.level === levelFilter)
      if (textFilter) logs = logs.filter((entry) => entry.message.toLowerCase().includes(textFilter))
      logs = logs.slice(-limit)
      if (command.clear) tab.consoleLogs.length = 0
      return { tab_id: tab.id, url: page.getURL(), count: logs.length, logs }
    }
    if (command.action === 'network') {
      const textFilter = command.filter?.trim().toLowerCase()
      const statusFilter = command.status_filter ?? 'all'
      const limit = Math.max(1, Math.min(200, Math.round(command.limit ?? 50)))
      let requests = [...tab.networkLogs, ...tab.pendingNetwork.values()]
      if (statusFilter === 'error') {
        requests = requests.filter((entry) => entry.ok === false || (typeof entry.status === 'number' && entry.status >= 400))
      }
      if (textFilter) {
        requests = requests.filter((entry) => entry.url.toLowerCase().includes(textFilter) || entry.method.toLowerCase().includes(textFilter))
      }
      requests = requests.slice(-limit)
      if (command.clear) {
        tab.networkLogs.length = 0
        tab.pendingNetwork.clear()
      }
      return { tab_id: tab.id, url: page.getURL(), count: requests.length, requests }
    }
    if (command.action === 'downloads') {
      return { tab_id: tab.id, downloads: owner.downloads.slice(-50) }
    }
    if (command.action === 'request_permission') {
      const rawPerm = command.permission?.trim() || ''
      if (!rawPerm) throw new Error('请指定要申请的权限类型（例如 camera, microphone, geolocation, notifications）')
      const normalized = normalizePermissionName(rawPerm)
      const currentUrl = page.getURL() || tab.targetUrl || 'about:blank'
      if (normalized === 'pointerlock') return { tab_id: tab.id, url: currentUrl, granted: false }
      const origin = originForUrl(currentUrl)
      const decision = await this.askApproval(owner, {
        id: randomUUID(),
        kind: 'permission',
        scope: owner.scope,
        sessionId: owner.sessionId,
        origin,
        url: currentUrl,
        permission: normalized,
        permissionLabel: formatPermissionLabel(normalized),
        reason: command.reason?.trim() || undefined,
        allowRememberSession: true
      })
      if (decision.approved && decision.rememberSession) {
        owner.permissionDecisions.set(`${origin}::${normalized}`, true)
      } else if (decision.approved) {
        owner.permissionDecisions.set(`${origin}::${normalized}`, true)
      }
      return {
        tab_id: tab.id,
        url: currentUrl,
        origin,
        permission: normalized,
        granted: decision.approved,
        rememberSession: Boolean(decision.rememberSession)
      }
    }
    if (command.action === 'download') {
      const url = browserUrl(command.url)
      const origin = originForUrl(url)
      const filename = sanitizeDownloadFilename(command.filename || filenameFromUrl(url))
      const savePath = uniqueDownloadPath(filename)
      const decision = await this.askApproval(owner, {
        id: randomUUID(),
        kind: 'download',
        scope: owner.scope,
        sessionId: owner.sessionId,
        origin,
        url,
        filename,
        savePath,
        reason: command.reason?.trim() || undefined,
        allowRememberSession: false
      })
      if (!decision.approved) {
        return { tab_id: tab.id, url, filename, approved: false, state: 'cancelled' }
      }
      owner.preApprovedDownloads.add(url)
      const waitForDownload = new Promise<DownloadRecord>((resolve) => {
        const timer = setTimeout(() => {
          resolve({
            id: randomUUID(),
            url,
            filename,
            savePath,
            totalBytes: 0,
            receivedBytes: 0,
            state: 'in_progress',
            startedAt: Date.now()
          })
        }, 12000)
        owner.downloadWaiters.push((record) => {
          clearTimeout(timer)
          resolve(record)
        })
      })
      page.downloadURL(url)
      const record = await waitForDownload
      return { tab_id: tab.id, approved: true, ...record }
    }

    if (agent) await this.claimCursor(owner, tab)
    this.check(owner, signal, agent)

    if (command.action === 'navigate') {
      tab.targetUrl = String(command.url ?? '')
      await this.navigate(owner, tab, browserUrl(command.url), signal)
    }
    if (command.action === 'back' && page.navigationHistory.canGoBack()) {
      tab.error = undefined
      await this.waitForNavigation(page, signal, () => page.navigationHistory.goBack())
    }
    if (command.action === 'forward' && page.navigationHistory.canGoForward()) {
      tab.error = undefined
      await this.waitForNavigation(page, signal, () => page.navigationHistory.goForward())
    }
    if (command.action === 'reload') {
      tab.error = undefined
      const currentUrl = page.getURL()
      if (isBlankOrErrorUrl(currentUrl) && tab.targetUrl && tab.targetUrl !== 'about:blank') {
        await this.navigate(owner, tab, browserUrl(tab.targetUrl), signal)
      } else {
        await this.waitForNavigation(page, signal, () => page.reload())
      }
    }
    this.applyLayout()
    this.publish(owner)
    this.check(owner, signal, agent)

    if (command.action === 'screenshot') {
      const bounds = tab.view.getBounds()
      const width = Math.min(1600, bounds.width || 1000)
      const height = Math.min(1200, bounds.height || 700)
      let png: Buffer
      try {
        png = await this.capture(tab, width, height, signal)
      } catch {
        this.check(owner, signal, agent)
        throw new Error('页面尚未生成可截图的画面，请展开此会话的浏览器面板后重试截图。页面操作未重试。')
      }
      this.check(owner, signal, agent)
      if (png.length > 8 * 1024 * 1024) throw new Error('截图过大，请缩小浏览器面板')
      return { tab_id: tab.id, url: page.getURL(), image: { data: png.toString('base64') } }
    }

    if (command.action === 'evaluate') {
      const script = typeof command.script === 'string' ? command.script : ''
      if (!script.trim()) throw new Error('请提供要执行的 JavaScript 脚本')
      if (script.length > 64 * 1024) throw new Error('脚本长度超出限制（最大 64KB）')
      const evaluatorCode = `
        (async () => {
          const AsyncFunction = Object.getPrototypeOf(async function(){}).constructor;
          const rawCode = ${JSON.stringify(script)};
          let fn;
          try {
            fn = new AsyncFunction('return (\\n' + rawCode + '\\n)');
          } catch {
            fn = new AsyncFunction(rawCode);
          }
          const result = await fn();
          if (result === undefined) return { value: null, type: 'undefined' };
          if (result === null || typeof result === 'string' || typeof result === 'number' || typeof result === 'boolean') {
            return { value: result, type: typeof result };
          }
          if (typeof result === 'bigint') return { value: result.toString(), type: 'bigint' };
          try {
            const seen = new WeakSet();
            const json = JSON.stringify(result, (_k, v) => {
              if (typeof v === 'bigint') return v.toString();
              if (typeof v === 'function') return '[Function]';
              if (v && typeof v === 'object') {
                if (seen.has(v)) return '[Circular]';
                seen.add(v);
              }
              return v;
            });
            if (json === undefined) return { value: String(result), type: typeof result };
            if (json.length > ${MAX_EVALUATE_BYTES}) {
              return { value: json.slice(0, ${MAX_EVALUATE_BYTES}), type: 'truncated_json' };
            }
            return { value: JSON.parse(json), type: 'json' };
          } catch {
            return { value: String(result).slice(0, ${MAX_EVALUATE_BYTES}), type: typeof result };
          }
        })()
      `
      const evalResult = await page.executeJavaScript(evaluatorCode, true) as { value?: unknown; type?: string }
      this.check(owner, signal, agent)
      await this.settle(page, signal)
      const snap = await page.executeJavaScriptInIsolatedWorld(999, [{ code: browserPageScript({ action: 'snapshot' }, randomUUID()) }]) as Record<string, unknown>
      return {
        tab_id: tab.id,
        value: evalResult?.value ?? null,
        value_type: evalResult?.type ?? 'unknown',
        ...snap
      }
    }

    const revision = tab.documentRevision
    const checkInput = () => {
      this.check(owner, signal, agent)
      if (tab.documentRevision !== revision) throw new Error('页面已导航，请重新读取页面')
    }
    const aim = async (point: BrowserPoint) => {
      checkInput()
      const start = agent ? tab.cursor ?? point : point
      const steps = Math.max(1, Math.min(12, Math.ceil(Math.hypot(point.x - start.x, point.y - start.y) / 24)))
      for (let i = 1; i <= steps; i++) {
        if (i > 1) await delay(12, undefined, { signal })
        checkInput()
        const frame = this.interpolate(start, point, 1 - (1 - i / steps) ** 2)
        await this.dispatchMouseMove(page, frame.x, frame.y, 'none', 0)
        if (agent) {
          tab.cursor = frame
          await this.renderVirtualCursor(owner, tab)
        }
      }
      checkInput()
    }
    const effect = async (name: VirtualCursorEffect) => {
      if (agent && tab.documentRevision === revision) await this.renderVirtualCursor(owner, tab, name)
    }
    const target = () => command.element_id
      ? this.locateElement(page, command.element_id, command.snapshot_id)
      : this.point(command.x, command.y)

    let result: Record<string, unknown>
    const inputApi = PAGE_INPUT_ACTIONS.has(command.action) ? this.debuggerFor(page) : undefined
    try {
      if (inputApi) {
        // Chromium can discard CDP clicks and keys on an inactive page while
        // acknowledging the command. Emulate page focus without focusing the view.
        await inputApi.sendCommand('Emulation.setFocusEmulationEnabled', { enabled: true })
        checkInput()
      }
      if (command.action === 'press') {
        await this.press(page, command.key || '', command.modifiers)
      } else if (command.action === 'type') {
        if (typeof command.text !== 'string') throw new Error('type 操作需要提供 text 字符串')
        // Chromium routes this edit to the focused frame's caret or selection.
        await this.insertText(page, command.text)
      } else if (command.action === 'scroll') {
        const point = this.point(command.x ?? tab.cursor?.x ?? 200, command.y ?? tab.cursor?.y ?? 200)
        const deltaY = Math.max(-3000, Math.min(3000, command.delta_y ?? 600))
        if (!Number.isFinite(deltaY)) throw new Error('Invalid scroll delta')
        await aim(point)
        await this.debuggerFor(page).sendCommand('Input.dispatchMouseEvent', { type: 'mouseWheel', ...point, deltaX: 0, deltaY })
        await effect(deltaY < 0 ? 'scroll_up' : 'scroll_down')
      } else if (command.action === 'hover') {
        await aim(await target())
      } else if (command.action === 'drag') {
        const start = await target()
        const end = command.target_element_id
          ? await this.locateElement(page, command.target_element_id, command.snapshot_id, false)
          : this.point(command.to_x ?? 300, command.to_y ?? 300)
        const steps = Math.max(2, Math.min(30, Math.round(command.steps || 12)))
        await aim(start)
        await effect('drag')
        await this.drag(page, start, end, steps, checkInput, async point => {
          if (agent) {
            tab.cursor = point
            await this.renderVirtualCursor(owner, tab)
          }
        })
      } else if (['click', 'right_click', 'double_click'].includes(command.action)) {
        const point = await target()
        const button = command.action === 'right_click' ? 'right' : (command.button || 'left')
        const count = command.action === 'double_click' || (command.click_count ?? 1) >= 2 ? 2 : 1
        await aim(point)
        if (command.element_id) {
          const current = await this.locateElement(page, command.element_id, command.snapshot_id, false)
          if (current.x !== point.x || current.y !== point.y) throw new Error('目标元素已移动，请重新读取页面')
        }
        for (let i = 1; i <= count; i++) {
          checkInput()
          await this.dispatchMouseClick(page, point.x, point.y, button, i)
          if (tab.documentRevision !== revision) break
          await effect(button === 'right' ? 'right_click' : 'click')
        }
      } else if (command.action === 'fill' || command.action === 'select_option') {
        if (!command.element_id) throw new Error('请选择页面元素')
        // Validate in the isolated world before editing. Text edits are dispatched
        // by Chromium so beforeinput/input, selection and undo follow the editor.
        const actionResult = await page.executeJavaScriptInIsolatedWorld(999, [{
          code: browserPageScript({ ...command, actionOnly: true }, randomUUID())
        }]) as { browser_error?: string; insertText?: boolean }
        checkInput()
        if (actionResult.browser_error) throw new Error(actionResult.browser_error)
        if (actionResult.insertText) {
          await this.press(page, 'Ctrl+A')
          checkInput()
          if (command.text) await this.insertText(page, command.text)
          else await this.press(page, 'Backspace')
        }
        // The overlay follows form actions without a second click or any editor focus change.
        if (agent) {
          const point = await this.locateElement(page, command.element_id, command.snapshot_id, false).catch(() => undefined)
          if (point) await aim(point)
        }
      }
      await this.settle(page, signal)
      this.check(owner, signal, agent)
      result = await page.executeJavaScriptInIsolatedWorld(999, [{ code: browserPageScript({ action: 'snapshot' }, randomUUID()) }]) as Record<string, unknown>
      if (result.browser_error) throw new Error(String(result.browser_error))
    } catch (error) {
      this.check(owner, signal, agent)
      // Navigation can destroy the isolated execution context after a click. Never replay it.
      throw new Error(`页面操作未完成或页面已变化，请重新读取页面后继续；操作未重试。${error instanceof Error ? error.message : ''}`)
    } finally {
      if (inputApi && !page.isDestroyed() && inputApi.isAttached()) {
        await inputApi.sendCommand('Emulation.setFocusEmulationEnabled', { enabled: false }).catch(() => undefined)
      }
    }
    this.check(owner, signal, agent)
    return { tab_id: tab.id, ...result }
  }

  private async capture(tab: Tab, width: number, height: number, signal: AbortSignal): Promise<Buffer> {
    for (let attempt = 0; ; attempt++) {
      if (signal.aborted) throw new Error('浏览器操作已取消')
      try {
        const image = await tab.view.webContents.capturePage({ x: 0, y: 0, width, height }, { stayHidden: true, stayAwake: true })
        if (image.isEmpty()) throw new Error('页面尚未生成画面')
        return image.toPNG()
      } catch (error) {
        if (attempt >= 2 || !tab.view.getVisible() || signal.aborted) throw error
        await new Promise<void>(resolve => setTimeout(resolve, 50 * (attempt + 1)))
      }
    }
  }

  private async navigate(owner: BrowserSession, tab: Tab, url: string, signal: AbortSignal): Promise<void> {
    tab.error = undefined
    tab.targetUrl = url
    this.applyLayout()
    const stop = () => tab.view.webContents.stop()
    signal.addEventListener('abort', stop, { once: true })
    const timer = setTimeout(stop, 30000)
    try {
      await tab.view.webContents.loadURL(url)
    } catch (error) {
      tab.error = signal.aborted ? '导航已取消' : error instanceof Error ? error.message : String(error)
      this.applyLayout()
      this.publish(owner)
      throw new Error(tab.error)
    } finally {
      clearTimeout(timer)
      signal.removeEventListener('abort', stop)
    }
  }

  private async waitForNavigation(page: Electron.WebContents, signal: AbortSignal, navigate: () => void): Promise<void> {
    await new Promise<void>((resolve, reject) => {
      const cleanup = () => {
        clearTimeout(timer)
        signal.removeEventListener('abort', abort)
        page.removeListener('did-finish-load', finish)
        page.removeListener('did-navigate-in-page', inPage)
        page.removeListener('did-fail-load', fail)
      }
      const finish = () => { cleanup(); resolve() }
      const rejectNavigation = (message: string) => { cleanup(); reject(new Error(message)) }
      const inPage = (_event: Electron.Event, _url: string, main: boolean) => { if (main) finish() }
      const fail = (_event: Electron.Event, code: number, description: string, _url: string, main: boolean) => {
        if (main && code !== -3) rejectNavigation(`${description} (${code})`)
      }
      const abort = () => {
        rejectNavigation('浏览器操作已取消')
        if (!page.isDestroyed()) page.stop()
      }
      const timer = setTimeout(() => rejectNavigation('等待页面导航超时'), 30000)
      page.on('did-finish-load', finish)
      page.on('did-navigate-in-page', inPage)
      page.on('did-fail-load', fail)
      signal.addEventListener('abort', abort, { once: true })
      if (signal.aborted) return abort()
      try { navigate() } catch (error) {
        cleanup()
        reject(error)
      }
    })
  }

  private async settle(page: Electron.WebContents, signal: AbortSignal): Promise<void> {
    if (signal.aborted) throw new Error('浏览器操作已取消')
    if (!page.isLoadingMainFrame()) return
    await new Promise<void>((resolve, reject) => {
      const finish = () => { cleanup(); resolve() }
      const abort = () => { cleanup(); reject(new Error('浏览器操作已取消')) }
      const cleanup = () => {
        clearTimeout(timer)
        page.removeListener('did-stop-loading', finish)
        signal.removeEventListener('abort', abort)
      }
      const timer = setTimeout(finish, 15000)
      page.once('did-stop-loading', finish)
      signal.addEventListener('abort', abort, { once: true })
      if (signal.aborted) abort()
      else if (!page.isLoadingMainFrame()) finish()
    })
  }

  private async dispatchMouseMove(
    page: Electron.WebContents,
    x: number,
    y: number,
    button: 'none' | MouseButton,
    buttons: number
  ): Promise<void> {
    await this.debuggerFor(page).sendCommand('Input.dispatchMouseEvent', {
      type: 'mouseMoved',
      ...this.point(x, y),
      button,
      buttons
    })
  }

  private async dispatchMouseDown(
    page: Electron.WebContents,
    x: number,
    y: number,
    button: MouseButton,
    clickCount: number
  ): Promise<void> {
    const buttons = button === 'left' ? 1 : button === 'right' ? 2 : 4
    await this.debuggerFor(page).sendCommand('Input.dispatchMouseEvent', {
      type: 'mousePressed',
      ...this.point(x, y),
      button,
      buttons,
      clickCount
    })
  }

  private async dispatchMouseUp(
    page: Electron.WebContents,
    x: number,
    y: number,
    button: MouseButton,
    clickCount: number
  ): Promise<void> {
    await this.debuggerFor(page).sendCommand('Input.dispatchMouseEvent', {
      type: 'mouseReleased',
      ...this.point(x, y),
      button,
      buttons: 0,
      clickCount
    })
  }

  private async dispatchMouseClick(
    page: Electron.WebContents,
    x: number,
    y: number,
    button: 'left' | 'right' | 'middle',
    clickCount: number
  ): Promise<void> {
    await this.dispatchMouseDown(page, x, y, button, clickCount)
    await this.dispatchMouseUp(page, x, y, button, clickCount)
  }

  private debuggerFor(page: Electron.WebContents): Electron.Debugger {
    const debuggerApi = page.debugger
    if (!debuggerApi.isAttached()) debuggerApi.attach('1.3')
    return debuggerApi
  }

  private interpolate(start: BrowserPoint, end: BrowserPoint, fraction: number): BrowserPoint {
    return this.point(start.x + (end.x - start.x) * fraction, start.y + (end.y - start.y) * fraction)
  }

  private async drag(
    page: Electron.WebContents, start: BrowserPoint, end: BrowserPoint, steps: number,
    check: () => void, render: (point: BrowserPoint) => Promise<void>
  ): Promise<void> {
    const api = this.debuggerFor(page)
    let data: unknown
    let pressed = false
    let finished = false
    let point = start
    const intercept = (_event: Electron.Event, method: string, params: { data?: unknown }) => {
      if (method === 'Input.dragIntercepted') data = params.data
    }
    api.on('message', intercept)
    try {
      // Keep the HTML drag in Chromium, including its real DataTransfer. Do not
      // let it start a desktop drag loop or replay it as synthetic DOM events.
      await api.sendCommand('Input.setInterceptDrags', { enabled: true })
      check()
      await this.dispatchMouseDown(page, start.x, start.y, 'left', 1)
      pressed = true
      let entered = false
      for (let i = 1; i <= steps; i++) {
        await delay(14)
        check()
        point = this.interpolate(start, end, i / steps)
        if (!data) await this.dispatchMouseMove(page, point.x, point.y, 'left', 1)
        if (data) {
          if (!entered) {
            await api.sendCommand('Input.dispatchDragEvent', { type: 'dragEnter', ...point, data })
            entered = true
          }
          await api.sendCommand('Input.dispatchDragEvent', { type: 'dragOver', ...point, data })
        }
        await render(point)
      }
      check()
      if (data) await api.sendCommand('Input.dispatchDragEvent', { type: 'drop', ...end, data })
      await this.dispatchMouseUp(page, end.x, end.y, 'left', 1)
      finished = true
    } finally {
      api.removeListener('message', intercept)
      if (!page.isDestroyed() && api.isAttached()) {
        if (data && !finished) await api.sendCommand('Input.dispatchDragEvent', { type: 'dragCancel', ...point, data }).catch(() => undefined)
        if (pressed && !finished) {
          await api.sendCommand('Input.dispatchMouseEvent', {
            type: 'mouseReleased', x: -1, y: -1, button: 'left', buttons: 0, clickCount: 0
          }).catch(() => undefined)
        }
        await api.sendCommand('Input.setInterceptDrags', { enabled: false }).catch(() => undefined)
      }
    }
  }

  private async insertText(page: Electron.WebContents, text: string): Promise<void> {
    if (text) await this.debuggerFor(page).sendCommand('Input.insertText', { text })
  }

  private async press(page: Electron.WebContents, rawKey: string, extraModifiers?: string[]): Promise<void> {
    const api = this.debuggerFor(page)
    const { key, modifiers, editingCommand } = resolveKeySpec(rawKey, extraModifiers)
    const event = { key: key.key, code: key.code, windowsVirtualKeyCode: key.keyCode, modifiers }
    await api.sendCommand('Input.dispatchKeyEvent', {
      type: 'keyDown', ...event,
      ...(key.text && !(modifiers & 7) ? { text: key.text, unmodifiedText: key.text } : {}),
      ...(editingCommand ? { commands: [editingCommand] } : {})
    })
    await api.sendCommand('Input.dispatchKeyEvent', { type: 'keyUp', ...event })
  }

  private closeTab(owner: BrowserSession, tab: Tab): void {
    this.clearFavicon(tab)
    owner.tabs.delete(tab.id)
    for (const request of this.requests.values()) {
      if (request.tab === tab) request.controller.abort()
    }
    this.detachView(tab)
    tab.screencastKey = undefined
    const page = tab.view.webContents
    if (page && !page.isDestroyed()) page.close({ waitForBeforeUnload: false })
    if (owner.selected[tab.presentation] === tab.id) {
      owner.selected[tab.presentation] = [...owner.tabs.values()].findLast(item => item.presentation === tab.presentation)?.id
    }
    if (![...owner.tabs.values()].some(item => item.presentation === tab.presentation)) {
      delete owner.autoClose[tab.presentation]
      if (tab.presentation === 'window' && owner.standalone) {
        const { window } = owner.standalone
        owner.standalone = undefined
        if (!window.isDestroyed()) window.destroy()
      }
    }
    this.applyLayout()
    this.publish(owner)
  }

  dispose(): void {
    this.disposed = true
    for (const request of this.requests.values()) request.controller.abort()
    for (const owner of this.sessions.values()) {
      for (const tab of [...owner.tabs.values()]) this.closeTab(owner, tab)
    }
    this.sessions.clear()
    this.remoteStreams.clear()
    if (this.remoteBackingWindow && !this.remoteBackingWindow.isDestroyed()) {
      this.remoteBackingWindow.close()
    }
    this.remoteBackingWindow = null
  }
}
