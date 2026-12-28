import { EventEmitter } from 'node:events'
import type { BrowserWindow } from 'electron'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ views: [] as Array<any>, sessions: new Map<string, any>() }))
vi.mock('electron', async () => {
  const { EventEmitter } = await import('node:events')
  class Page extends EventEmitter {
    url = ''; title = 'Test'; loading = false; stopped?: () => void
    debugger = Object.assign(new EventEmitter(), {
      attach: vi.fn(),
      isAttached: () => true,
      sendCommand: vi.fn(async () => undefined)
    })
    navigationHistory = { canGoBack: () => false, canGoForward: () => false }
    loadURL = vi.fn(async (url: string) => { this.url = url })
    downloadURL = vi.fn()
    capturePage = vi.fn(async () => ({ isEmpty: () => false, toPNG: () => Buffer.from('test image') }))
    executeJavaScriptInIsolatedWorld = vi.fn(async () => ({ snapshot_id: 'snapshot', url: this.url, text: 'page' }))
    executeJavaScript = vi.fn(async () => ({ value: 'eval-result', type: 'string' }))
    getTitle() { return this.title }
    getURL() { return this.url }
    isLoading() { return this.loading }
    isDestroyed() { return false }
    isLoadingMainFrame() { return this.loading }
    stop() { this.stopped?.() }
    close = vi.fn()
    focus() { throw new Error('Browser must never steal focus') }
    setWindowOpenHandler = vi.fn()
    reload() {}
  }
  class View {
    webContents = new Page()
    bounds = { x: 0, y: 0, width: 0, height: 0 }
    visible = false
    constructor(public options: unknown) { mocks.views.push(this) }
    setBounds(bounds: typeof this.bounds) { this.bounds = bounds }
    getBounds() { return this.bounds }
    getVisible() { return this.visible }
    setVisible(value: boolean) { this.visible = value }
  }
  return {
    BrowserWindow: class {},
    WebContentsView: View,
    session: {
      fromPartition: (partition: string) => {
        if (!mocks.sessions.has(partition)) {
          const emitter = new EventEmitter()
          const s = Object.assign(emitter, {
            permissionHandler: undefined as ((...args: any[]) => void) | undefined,
            permissionCheckHandler: undefined as ((...args: any[]) => boolean) | undefined,
            setPermissionRequestHandler: vi.fn((fn: any) => { s.permissionHandler = fn }),
            setPermissionCheckHandler: vi.fn((fn: any) => { s.permissionCheckHandler = fn })
          })
          mocks.sessions.set(partition, s)
        }
        return mocks.sessions.get(partition)
      }
    }
  }
})
vi.mock('./browser-window.js', () => ({
  createBrowserWindow: vi.fn(() => ({
    window: {
      isDestroyed: () => false,
      destroy: vi.fn(),
      setIcon: vi.fn(),
      contentView: { addChildView: vi.fn(), removeChildView: vi.fn() },
      webContents: { send: vi.fn() }
    },
    ready: Promise.resolve()
  }))
}))
import type { ConversationBrowserState } from '../shared/browser.js'
import type { DaemonMessage } from '../shared/ipc.js'
import { browserCursorMoveScript } from './browser-cursor.js'
import { createBrowserWindow } from './browser-window.js'
import { BrowserConversationActivity, ConversationBrowser, formatPermissionLabel } from './conversation-browser.js'

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>(accept => { resolve = accept })
  return { promise, resolve }
}

function host(
  approvalHandler?: ConstructorParameters<typeof ConversationBrowser>[2],
  changed = vi.fn<(state: ConversationBrowserState) => void>(),
  windowOptions?: ConstructorParameters<typeof ConversationBrowser>[3],
  activity?: BrowserConversationActivity
) {
  const window = Object.assign(new EventEmitter(), {
    isDestroyed: () => false, isVisible: () => true, isMinimized: () => false,
    webContents: Object.assign(new EventEmitter(), { getZoomFactor: () => 1 }),
    getContentBounds: () => ({ width: 1200, height: 800 }), contentView: { addChildView: vi.fn(), removeChildView: vi.fn() }
  })
  return new ConversationBrowser(window as unknown as BrowserWindow, changed, approvalHandler, windowOptions, activity)
}
const a = 'a'.repeat(64), b = 'b'.repeat(64)
beforeEach(() => { mocks.views.length = 0; mocks.sessions.clear(); vi.mocked(createBrowserWindow).mockClear() })

describe('conversation browser running state', () => {
  it('publishes transitions to both presentations while keeping the tab cursor state', async () => {
    const activity = new BrowserConversationActivity()
    const changed = vi.fn<(state: ConversationBrowserState) => void>()
    const browser = host(undefined, changed, { preload: 'preload', rendererFile: 'renderer' }, activity)
    const dispatch = (id: number, event: DaemonMessage['event'], sessionId?: string, requestMethod?: string) => {
      const session = activity.observe({ id, event, data: '', sessionId, requestMethod })
      if (session) browser.publishConversationActivity([session])
    }

    dispatch(1, 'status', 'first', 'chat')
    expect(changed).not.toHaveBeenCalled()
    expect(await browser.openPanel(a, 'first')).toMatchObject({
      conversationRunning: true,
      tabs: [expect.objectContaining({ agentControlled: false })]
    })
    expect(await browser.openPanel(b, 'second')).toMatchObject({ conversationRunning: false })
    const panelTabId = browser.state(a, 'panel').activeTabId!
    await browser.execute(a, 'first', { action: 'hover', tab_id: panelTabId, x: 20, y: 20 }, 'panel-hover')
    const { tab_id: windowTabId } = await browser.execute(a, 'first', { action: 'open', presentation: 'window' }, 'window-open')
    const { window } = vi.mocked(createBrowserWindow).mock.results[0]!.value
    const [, handlers] = vi.mocked(createBrowserWindow).mock.calls[0]!
    const send = vi.mocked(window.webContents.send)
    expect(handlers.state()).toMatchObject({ conversationRunning: true })
    changed.mockClear()
    send.mockClear()

    dispatch(1, 'delta', 'second', 'chat')
    dispatch(2, 'thinking', 'first', 'agent/runTurn')
    dispatch(1, 'done', undefined, 'chat')
    dispatch(1, 'usage', 'first')
    expect(changed).not.toHaveBeenCalled()
    expect(send).not.toHaveBeenCalled()
    expect(browser.state(b).conversationRunning).toBe(false)

    dispatch(2, 'result', undefined, 'agent/runTurn')
    dispatch(2, 'status', 'first')
    expect(changed.mock.calls).toEqual([[expect.objectContaining({
      scope: a, conversationRunning: false, busy: false,
      tabs: [expect.objectContaining({ id: panelTabId, agentControlled: true })]
    })]])
    expect(send.mock.calls).toEqual([['browser-window:changed', expect.objectContaining({
      scope: a, conversationRunning: false, busy: false,
      tabs: [expect.objectContaining({ id: windowTabId, agentControlled: true })]
    })]])
    expect(handlers.state()).toMatchObject({ conversationRunning: false })
    browser.dispose()
  })

  it('clears every active session on disconnect and ignores unrelated events', () => {
    const activity = new BrowserConversationActivity()
    const changed = vi.fn<(state: ConversationBrowserState) => void>()
    const browser = host(undefined, changed, undefined, activity)
    const dispatch = (id: number, event: DaemonMessage['event'], sessionId: string, requestMethod?: string) => {
      const session = activity.observe({ id, event, data: '', sessionId, requestMethod })
      if (session) browser.publishConversationActivity([session])
    }
    browser.ensure(a, 'first')
    browser.ensure(b, 'second')
    dispatch(0, 'status', 'first', 'chat')
    dispatch(1, 'model_start', 'first', 'session.compact')
    dispatch(2, 'status', 'first')
    expect(changed).not.toHaveBeenCalled()

    dispatch(3, 'status', 'first', 'agent.runTurn')
    dispatch(4, 'status', 'second', 'chat')
    dispatch(5, 'status', 'no-owner', 'chat')
    expect(changed.mock.calls.map(([state]) => [state.scope, state.conversationRunning])).toEqual([[a, true], [b, true]])
    changed.mockClear()
    browser.publishConversationActivity(activity.clear())
    dispatch(4, 'delta', 'second')
    expect(changed.mock.calls.map(([state]) => [state.scope, state.conversationRunning])).toEqual([[a, false], [b, false]])
    expect(browser.ensure('c'.repeat(64), 'no-owner').conversationRunning).toBe(false)
    browser.dispose()
  })

  it.each(['done', 'error', 'cancelled', 'result'] as const)('ends only the request matching %s', (event) => {
    const activity = new BrowserConversationActivity()
    activity.observe({ id: 1, event: 'status', data: '', sessionId: 'first', requestMethod: 'chat' })
    activity.observe({ id: 2, event: 'status', data: '', sessionId: 'second', requestMethod: 'chat' })
    expect(activity.observe({ id: 3, event, data: '', sessionId: 'first', requestMethod: 'chat' })).toBeUndefined()
    expect(activity.isRunning('first')).toBe(true)
    expect(activity.observe({ id: 1, event, data: '', requestMethod: 'chat' })).toBe('first')
    expect(activity.isRunning('first')).toBe(false)
    expect(activity.isRunning('second')).toBe(true)
  })
})

describe('conversation browser lifecycle', () => {
  it('marks only the start push of an agent invocation and keeps query snapshots clean while busy', async () => {
    const changed = vi.fn<(state: ConversationBrowserState) => void>()
    const browser = host(undefined, changed)
    const states = () => changed.mock.calls.map(([state]) => state)
    let release!: () => void
    const opening = browser.execute(a, 'first', { action: 'open' }, 'open')
    await vi.waitFor(() => expect(states()[0]).toMatchObject({
      scope: a, sessionId: 'first', busy: true, tabs: [], agentInvocation: true
    }))
    expect(await opening).not.toHaveProperty('agentInvocation')
    expect(states().slice(1).every(state => !Object.hasOwn(state, 'agentInvocation'))).toBe(true)

    changed.mockClear()
    mocks.views[0].webContents.executeJavaScriptInIsolatedWorld.mockImplementationOnce(() => new Promise(resolve => {
      release = () => resolve({ text: 'page' })
    }))
    const snapshot = browser.execute(a, 'first', { action: 'snapshot' }, 'snapshot')
    await vi.waitFor(() => expect(release).toBeTypeOf('function'))
    expect(browser.state(a, 'panel')).toMatchObject({ busy: true })
    expect(browser.state(a, 'panel')).not.toHaveProperty('agentInvocation')
    expect(browser.stateForSession('first', 'panel')).not.toHaveProperty('agentInvocation')
    mocks.views[0].webContents.emit('did-start-loading')
    expect(states().at(-1)).not.toHaveProperty('agentInvocation')
    release()
    expect(await snapshot).not.toHaveProperty('agentInvocation')
    expect(states()[0]).toMatchObject({ busy: true, agentInvocation: true })
    expect(states().slice(1).every(state => !Object.hasOwn(state, 'agentInvocation'))).toBe(true)
    expect(states().at(-1)).toMatchObject({ busy: false })
    browser.dispose()
  })

  it('keeps standalone targets and manual commands unmarked while allowing agent tabs and panel opens', async () => {
    const changed = vi.fn<(state: ConversationBrowserState) => void>()
    const browser = host(undefined, changed, { preload: 'preload', rendererFile: 'renderer' })
    const marked = () => changed.mock.calls.map(([state]) => state).filter(state => Object.hasOwn(state, 'agentInvocation'))
    const windowTab = await browser.execute(a, 'first', { action: 'open', presentation: 'window' }, 'window')
    expect(marked()).toHaveLength(0)
    const { window } = vi.mocked(createBrowserWindow).mock.results[0]!.value
    const [, handlers] = vi.mocked(createBrowserWindow).mock.calls[0]!

    expect(await browser.openPanel(a, 'first')).not.toHaveProperty('agentInvocation')
    const panelTabId = browser.state(a, 'panel').activeTabId
    expect(panelTabId).toBeTruthy()
    await browser.execute(a, 'first', { action: 'snapshot' }, 'implicit-window')
    await browser.execute(a, 'first', { action: 'select', tab_id: panelTabId }, 'select-panel')
    expect(marked()).toEqual([expect.objectContaining({ busy: true, agentInvocation: true })])
    changed.mockClear()
    await browser.execute(a, 'first', { action: 'snapshot', tab_id: windowTab.tab_id as string }, 'explicit-window-tab')
    expect(await handlers.command({ action: 'tabs' })).not.toHaveProperty('agentInvocation')
    expect(await browser.execute(a, 'first', { action: 'tabs' })).not.toHaveProperty('agentInvocation')
    expect(marked()).toHaveLength(0)

    expect(await browser.execute(a, 'first', { action: 'tabs', tab_id: windowTab.tab_id as string }, 'list')).not.toHaveProperty('agentInvocation')
    await browser.execute(a, 'first', { action: 'open', presentation: 'panel' }, 'open-panel')
    expect(marked()).toEqual(Array(2).fill(expect.objectContaining({ busy: true, agentInvocation: true })))
    const sent = vi.mocked(window.webContents.send).mock.calls
    expect(sent.length).toBeGreaterThan(0)
    for (const [channel, state] of sent) {
      expect(channel).toBe('browser-window:changed')
      expect(state).not.toHaveProperty('agentInvocation')
    }
    expect(handlers.state()).not.toHaveProperty('agentInvocation')
    browser.dispose()
  })

  it('does not mark queued cancellations or agent requests rejected by pause', async () => {
    const changed = vi.fn<(state: ConversationBrowserState) => void>()
    const browser = host(undefined, changed)
    await browser.openPanel(a, 'first')
    let release!: () => void
    mocks.views[0].webContents.executeJavaScriptInIsolatedWorld.mockImplementationOnce(() => new Promise(resolve => {
      release = () => resolve({ text: 'page' })
    }))
    const active = browser.execute(a, 'first', { action: 'snapshot' })
    await vi.waitFor(() => expect(release).toBeTypeOf('function'))
    changed.mockClear()
    const queued = browser.execute(a, 'first', { action: 'tabs' }, 'queued')
    await Promise.resolve()
    expect(changed).not.toHaveBeenCalled()
    browser.cancel('queued')
    const cancelled = expect(queued).rejects.toThrow('已取消')
    release()
    await active
    await cancelled
    browser.pause(a, true)
    await expect(browser.execute(a, 'first', { action: 'tabs' }, 'paused')).rejects.toThrow('已暂停')
    for (const [state] of changed.mock.calls) expect(state).not.toHaveProperty('agentInvocation')
    browser.dispose()
  })
  it('supports close_all and close_others for browser UI tabs', async () => {
    const browser = host()
    await browser.openPanel(a, 'first')
    const first = browser.state(a, 'panel').activeTabId!
    await browser.execute(a, 'first', { action: 'open' }, 'second')
    const second = browser.state(a, 'panel').activeTabId!
    await browser.execute(a, 'first', { action: 'open' }, 'third')
    const third = browser.state(a, 'panel').activeTabId!
    expect(new Set([first, second, third]).size).toBe(3)

    const afterOthers = await browser.execute(a, 'first', { action: 'close_others', tab_id: first })
    expect(afterOthers).toMatchObject({ tabs: [expect.objectContaining({ id: first })], activeTabId: first })
    expect(browser.state(a, 'panel').tabs).toHaveLength(1)

    await browser.execute(a, 'first', { action: 'open' }, 'fourth')
    const afterAll = await browser.execute(a, 'first', { action: 'close_all' })
    expect(afterAll).toMatchObject({ tabs: [] })
    expect(browser.state(a, 'panel').tabs).toHaveLength(0)
    browser.dispose()
  })

  it('auto-closes agent-opened standalone windows when the conversation turn finishes', async () => {
    const activity = new BrowserConversationActivity()
    const changed = vi.fn<(state: ConversationBrowserState) => void>()
    const browser = host(undefined, changed, { preload: 'preload', rendererFile: 'renderer' }, activity)
    const opened = await browser.execute(a, 'first',
      { action: 'open', presentation: 'window', url: 'https://example.com' }, 'open-window')
    expect(opened).toMatchObject({ presentation: 'window', autoClose: true })
    const { window } = vi.mocked(createBrowserWindow).mock.results[0]!.value
    expect(browser.state(a, 'window')).toMatchObject({ autoClose: true })
    expect(browser.state(a, 'window').tabs).toHaveLength(1)
    expect(browser.state(a, 'panel').tabs).toHaveLength(0)

    const dispatch = (id: number, event: DaemonMessage['event'], sessionId?: string, requestMethod?: string) => {
      const session = activity.observe({ id, event, data: '', sessionId, requestMethod })
      if (session) browser.publishConversationActivity([session], !activity.isRunning(session))
    }
    dispatch(1, 'status', 'first', 'chat')
    expect(window.destroy).not.toHaveBeenCalled()
    dispatch(1, 'done', undefined, 'chat')
    expect(window.destroy).toHaveBeenCalledOnce()
    expect(browser.state(a, 'window').tabs).toHaveLength(0)
    expect(browser.state(a).autoClose).toBe(false)
    expect(browser.state(a, 'panel').tabs).toHaveLength(0)
    browser.dispose()
  })

  it('auto-closes agent-opened panel browsers on turn finish while manual panels stay open', async () => {
    const activity = new BrowserConversationActivity()
    const browser = host(undefined, vi.fn(), { preload: 'preload', rendererFile: 'renderer' }, activity)
    const dispatch = (id: number, event: DaemonMessage['event'], sessionId?: string, requestMethod?: string) => {
      const session = activity.observe({ id, event, data: '', sessionId, requestMethod })
      if (session) browser.publishConversationActivity([session], !activity.isRunning(session))
    }
    const opened = await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' }, 'open-panel-agent')
    expect(opened).toMatchObject({ presentation: 'panel', autoClose: true })
    expect(browser.state(a, 'panel')).toMatchObject({ autoClose: true })
    dispatch(1, 'status', 'first', 'chat')
    dispatch(1, 'done', undefined, 'chat')
    expect(browser.state(a, 'panel').tabs).toHaveLength(0)
    expect(browser.state(a).autoClose).toBe(false)

    const manual = await browser.openPanel(a, 'first')
    expect(manual.autoClose).toBe(false)
    dispatch(2, 'status', 'first', 'chat')
    dispatch(2, 'done', undefined, 'chat')
    expect(browser.state(a, 'panel').tabs).toHaveLength(1)

    const kept = await browser.execute(a, 'first',
      { action: 'open', url: 'https://example.com/keep', auto_close: false }, 'keep-panel')
    expect(kept).toMatchObject({ presentation: 'panel', autoClose: false })
    dispatch(3, 'status', 'first', 'chat')
    dispatch(3, 'done', undefined, 'chat')
    expect(browser.state(a, 'panel').tabs).toHaveLength(2)

    const enabled = await browser.execute(a, 'first',
      { action: 'snapshot', tab_id: kept.tab_id as string, auto_close: true }, 'enable-panel-auto-close')
    expect(enabled).toMatchObject({ autoClose: true })
    dispatch(4, 'status', 'first', 'chat')
    dispatch(4, 'result', undefined, 'chat')
    expect(browser.state(a, 'panel').tabs).toHaveLength(0)
    browser.dispose()
  })

  it('closes only the presentation whose auto_close choice is enabled', async () => {
    const activity = new BrowserConversationActivity()
    const browser = host(undefined, vi.fn(), { preload: 'preload', rendererFile: 'renderer' }, activity)
    const panel = await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' }, 'open-panel')
    const windowTab = await browser.execute(a, 'first',
      { action: 'open', presentation: 'window', url: 'https://example.com', auto_close: false }, 'open-window')
    expect(panel.autoClose).toBe(true)
    expect(windowTab.autoClose).toBe(false)
    const { window } = vi.mocked(createBrowserWindow).mock.results[0]!.value
    const session = activity.observe({ id: 1, event: 'status', data: '', sessionId: 'first', requestMethod: 'chat' })
    expect(session).toBe('first')
    const finished = activity.observe({ id: 1, event: 'done', data: '', requestMethod: 'chat' })
    browser.publishConversationActivity([finished!], true)
    expect(browser.state(a, 'panel').tabs).toHaveLength(0)
    expect(browser.state(a, 'window').tabs).toHaveLength(1)
    expect(window.destroy).not.toHaveBeenCalled()
    browser.dispose()
  })

  it('rejects non-boolean auto_close values', async () => {
    const browser = host()
    await expect(browser.execute(a, 'first',
      { action: 'open', presentation: 'window', auto_close: 'yes' as unknown as boolean }, 'bad-auto-close'))
      .rejects.toThrow('auto_close')
    browser.dispose()
  })

  it('lets auto_close keep a standalone window open or toggle closing on a later action', async () => {
    const activity = new BrowserConversationActivity()
    const browser = host(undefined, vi.fn(), { preload: 'preload', rendererFile: 'renderer' }, activity)
    const opened = await browser.execute(a, 'first',
      { action: 'open', presentation: 'window', url: 'https://example.com', auto_close: false }, 'open-window')
    expect(opened).toMatchObject({ presentation: 'window', autoClose: false })
    const tabId = opened.tab_id as string
    const { window } = vi.mocked(createBrowserWindow).mock.results[0]!.value
    const dispatch = (id: number, event: DaemonMessage['event'], sessionId?: string, requestMethod?: string) => {
      const session = activity.observe({ id, event, data: '', sessionId, requestMethod })
      if (session) browser.publishConversationActivity([session], !activity.isRunning(session))
    }
    dispatch(1, 'status', 'first', 'chat')
    dispatch(1, 'done', undefined, 'chat')
    expect(window.destroy).not.toHaveBeenCalled()
    expect(browser.state(a, 'window').tabs).toHaveLength(1)

    const enabled = await browser.execute(a, 'first', { action: 'snapshot', tab_id: tabId, auto_close: true }, 'enable-auto-close')
    expect(enabled).toMatchObject({ autoClose: true })
    dispatch(2, 'status', 'first', 'chat')
    dispatch(2, 'result', undefined, 'chat')
    expect(window.destroy).toHaveBeenCalledOnce()
    expect(browser.state(a, 'window').tabs).toHaveLength(0)
    browser.dispose()
  })

  it('updates standalone window icons when the theme switches', async () => {
    const browser = host(undefined, vi.fn(), { preload: 'preload', rendererFile: 'renderer', icon: '/icons/light.png' })
    await browser.execute(a, 'first', { action: 'open', presentation: 'window', url: 'https://example.com' }, 'open-window')
    const { window } = vi.mocked(createBrowserWindow).mock.results[0]!.value
    expect(vi.mocked(createBrowserWindow).mock.calls[0]![0]).toMatchObject({ icon: '/icons/light.png' })

    browser.setIcon('/icons/dark.png')
    expect(window.setIcon).toHaveBeenCalledWith('/icons/dark.png')

    await browser.execute(b, 'second', { action: 'open', presentation: 'window', url: 'https://example.com' }, 'open-window-2')
    expect(vi.mocked(createBrowserWindow).mock.calls[1]![0]).toMatchObject({ icon: '/icons/dark.png' })
    browser.dispose()
  })

  it('isolates tabs, blocks popups to local files, and destroys views on disposal', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    await browser.execute(b, 'second', { action: 'open', url: 'https://example.org' })
    expect(mocks.sessions.size).toBe(2)
    expect(mocks.views[0].options.webPreferences).toMatchObject({ sandbox: true, contextIsolation: true, nodeIntegration: false, disableDialogs: true })
    expect(mocks.views[0].options.webPreferences.preload).toBeUndefined()
    expect(mocks.views[0].getBounds().width).toBeGreaterThan(0)
    const popup = mocks.views[0].webContents.setWindowOpenHandler.mock.calls[0][0]
    expect(popup({ url: 'file:///C:/secret' })).toEqual({ action: 'deny' })
    expect(browser.state(a).tabs).toHaveLength(1)
    browser.dispose()
    for (const view of mocks.views) expect(view.webContents.close).toHaveBeenCalledOnce()
  })
  it('pauses only the owning conversation and refuses queued actions after cancellation', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open' })
    await browser.execute(b, 'second', { action: 'open' })
    let release!: () => void
    mocks.views[0].webContents.executeJavaScriptInIsolatedWorld.mockImplementationOnce(() => new Promise(resolve => { release = () => resolve({ text: 'page' }) }))
    const active = browser.execute(a, 'first', { action: 'snapshot' }, 'active').catch((error: unknown) => error)
    await vi.waitFor(() => expect(release).toBeTypeOf('function'))
    const queued = browser.execute(a, 'first', { action: 'click', x: 10, y: 20 }, 'queued').catch((error: unknown) => error)
    browser.pause(a, true)
    expect(await browser.execute(b, 'second', { action: 'snapshot' }, 'other')).toMatchObject({ text: 'page' })
    release()
    expect(await active).toBeInstanceOf(Error)
    expect(await queued).toBeInstanceOf(Error)
    expect(mocks.views[0].webContents.debugger.sendCommand).not.toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.anything())
    browser.dispose()
  })
  it('waits briefly for a newly visible frame without activating the window or repeating page input', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    browser.setLayout({ scope: a, visible: true, bounds: { x: 0, y: 48, width: 1000, height: 700 } })
    const page = mocks.views[0].webContents
    page.capturePage.mockRejectedValueOnce(new Error('No composited surface'))
    const result = await browser.execute(a, 'first', { action: 'screenshot' }, 'capture')
    expect(result.image).toEqual({ data: Buffer.from('test image').toString('base64') })
    expect(page.capturePage).toHaveBeenCalledTimes(2)
    expect(page.capturePage).toHaveBeenLastCalledWith({ x: 0, y: 0, width: 1000, height: 700 }, { stayHidden: true, stayAwake: true })
    expect(page.debugger.sendCommand).not.toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.anything())
    browser.dispose()
  })
  it('does not show a hidden view or keep retrying after screenshot cancellation', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open' })
    const view = mocks.views[0], page = view.webContents
    page.capturePage.mockRejectedValue(new Error('No composited surface'))
    await expect(browser.execute(a, 'first', { action: 'screenshot' })).rejects.toThrow('页面尚未生成')
    expect(view.visible).toBe(false)
    expect(page.capturePage).toHaveBeenCalledTimes(1)
    browser.setLayout({ scope: a, visible: true, bounds: { x: 0, y: 48, width: 1000, height: 700 } })
    page.capturePage.mockClear()
    const capture = browser.execute(a, 'first', { action: 'screenshot' }, 'cancel-capture').catch((error: unknown) => error)
    await vi.waitFor(() => expect(page.capturePage).toHaveBeenCalledOnce())
    browser.cancel('cancel-capture')
    expect(await capture).toMatchObject({ message: expect.stringContaining('已取消') })
    expect(page.capturePage).toHaveBeenCalledOnce()
    browser.dispose()
  })
  it('blocks native input during frame capture and preserves the frame for an overlapping approval', async () => {
    const browser = host()
    const url = 'https://example.com/'
    await browser.execute(a, 'first', { action: 'open', url })
    browser.setLayout({ scope: a, visible: true, bounds: { x: 0, y: 48, width: 1000, height: 700 } })
    const view = mocks.views[0]
    const { webContents: page } = view
    const tabId = browser.state(a).activeTabId!
    const image = { isEmpty: () => false, getSize: () => ({ width: 1000, height: 700 }), toJPEG: () => Buffer.from('frame') }
    const ready = deferred<typeof image>()
    page.capturePage.mockReturnValueOnce(ready.promise)
    try {
      const overlay = browser.captureOverlayFrame(a, tabId)
      const approval = browser.captureApprovalOverlay()
      const input = { preventDefault: vi.fn() }
      page.emit('before-mouse-event', input)
      page.emit('before-input-event', input)
      expect(input.preventDefault).toHaveBeenCalledTimes(2)
      expect(view.visible).toBe(true)
      ready.resolve(image)
      const capture = await approval
      const source = await overlay
      expect(source).toBe(`data:image/jpeg;base64,${Buffer.from('frame').toString('base64')}`)
      expect(capture?.preview).toEqual({ scope: a, tabId, url, source })
      expect(page.capturePage).toHaveBeenCalledOnce()

      browser.setApprovalVisible(true)
      expect(view.visible).toBe(false)
      expect(capture?.isCurrent()).toBe(true)
      browser.setApprovalVisible(false)
      expect(view.visible).toBe(true)
      page.emit('before-mouse-event', input)
      expect(input.preventDefault).toHaveBeenCalledTimes(2)
      page.url = 'https://example.com/another-page'
      expect(capture?.isCurrent()).toBe(false)
    } finally {
      ready.resolve(image)
      browser.dispose()
    }
  })

  it('cancels a pending frame and releases input when the overlay closes early', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com/' })
    browser.setLayout({ scope: a, visible: true, bounds: { x: 0, y: 48, width: 1000, height: 700 } })
    const page = mocks.views[0].webContents
    const ready = deferred<{ isEmpty: () => boolean }>()
    page.capturePage.mockReturnValueOnce(ready.promise)
    try {
      const capture = browser.captureOverlayFrame(a, browser.state(a).activeTabId!)
      await Promise.resolve()
      expect(page.capturePage).toHaveBeenCalledOnce()
      browser.setModalVisible(false)
      expect(await capture).toBeNull()
      const input = { preventDefault: vi.fn() }
      page.emit('before-input-event', input)
      expect(input.preventDefault).not.toHaveBeenCalled()
    } finally {
      ready.resolve({ isEmpty: () => true })
      browser.dispose()
    }
  })

  it('keeps the panel hidden until both renderer overlays and pending approvals clear', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    browser.setLayout({ scope: a, visible: true, bounds: { x: 0, y: 48, width: 1000, height: 700 } })
    const view = mocks.views[0]
    expect(view.visible).toBe(true)
    browser.setApprovalVisible(true)
    browser.setModalVisible(true)
    browser.setModalVisible(false)
    expect(view.visible).toBe(false)
    browser.setModalVisible(true)
    browser.setApprovalVisible(false)
    expect(view.visible).toBe(false)
    browser.setModalVisible(false)
    expect(view.visible).toBe(true)
    browser.dispose()
  })
  it('records failed navigation errors with targetUrl, hides the native view, and handles recordCommandError safely', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    browser.setLayout({ scope: a, visible: true, bounds: { x: 0, y: 48, width: 1000, height: 700 } })
    const view = mocks.views[0], page = view.webContents
    expect(view.visible).toBe(true)

    page.loadURL.mockRejectedValueOnce(new Error("ERR_NAME_NOT_RESOLVED (-105) loading 'https://xn--gzro94e9ms/'"))
    await expect(browser.execute(a, 'first', { action: 'navigate', url: 'https://xn--gzro94e9ms/' })).rejects.toThrow('ERR_NAME_NOT_RESOLVED')
    expect(view.visible).toBe(false)
    let state = browser.state(a)
    expect(state.tabs[0]?.url).toBe('https://xn--gzro94e9ms/')
    expect(state.tabs[0]?.error).toContain('ERR_NAME_NOT_RESOLVED')

    browser.recordCommandError(a, { action: 'navigate', url: 'https://broken.invalid/' }, new Error('ERR_CONNECTION_REFUSED (-102)'))
    state = browser.state(a)
    expect(state.tabs[0]?.url).toBe('https://broken.invalid/')
    expect(state.tabs[0]?.error).toContain('ERR_CONNECTION_REFUSED')
    expect(view.visible).toBe(false)

    // Unknown scope should be a no-op without throwing
    expect(() => browser.recordCommandError('c'.repeat(64), { action: 'navigate', url: 'https://example.com' }, new Error('ignored'))).not.toThrow()
    browser.dispose()
  })

  it('supports AI virtual cursor SVGs, hover/right_click/double_click/drag, combo shortcuts, evaluate, console, and network logs', async () => {
    expect(browserCursorMoveScript(120, 240, 'click')).toContain('__seekclaw_ai_cursor_host__')
    expect(browserCursorMoveScript(120, 240)).toContain('#151a24')
    expect(formatPermissionLabel('geolocation')).toContain('位置')

    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    const page = mocks.views[0].webContents

    // Hover moves virtual cursor and dispatches mouseMoved
    await browser.execute(a, 'first', { action: 'hover', x: 120, y: 140 }, 'req-hover')
    expect(page.debugger.sendCommand).toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.objectContaining({
      type: 'mouseMoved', x: 120, y: 140
    }))

    // Right click & double click
    await browser.execute(a, 'first', { action: 'right_click', x: 150, y: 160 }, 'req-rc')
    expect(page.debugger.sendCommand).toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.objectContaining({
      type: 'mousePressed', button: 'right', x: 150, y: 160
    }))
    await browser.execute(a, 'first', { action: 'double_click', x: 180, y: 190 }, 'req-dc')
    expect(page.debugger.sendCommand).toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.objectContaining({
      type: 'mousePressed', button: 'left', clickCount: 2
    }))

    // Drag
    await browser.execute(a, 'first', { action: 'drag', x: 10, y: 20, to_x: 110, to_y: 120, steps: 4 }, 'req-drag')
    expect(page.debugger.sendCommand).toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.objectContaining({
      type: 'mouseReleased', x: 110, y: 120
    }))

    // Combo shortcut Ctrl+A
    await browser.execute(a, 'first', { action: 'press', key: 'Ctrl+A' }, 'req-key')
    expect(page.debugger.sendCommand).toHaveBeenCalledWith('Input.dispatchKeyEvent', expect.objectContaining({
      type: 'keyDown', key: 'a', modifiers: 2, commands: ['selectAll']
    }))

    // Evaluate JS
    const evalOut = await browser.execute(a, 'first', { action: 'evaluate', script: '1 + 1' }, 'req-eval')
    expect(page.executeJavaScript).toHaveBeenCalled()
    expect(evalOut.value).toBe('eval-result')

    // Console & Network log capture
    page.emit('console-message', { level: 'error', message: 'Boom error', sourceId: 'app.js', lineNumber: 12 })
    const consoleOut = await browser.execute(a, 'first', { action: 'console', level: 'error' }, 'req-con')
    expect(consoleOut.count).toBe(1)

    page.debugger.emit('message', {}, 'Network.requestWillBeSent', {
      requestId: 'r1', request: { url: 'https://api.example.com/data', method: 'POST' }, type: 'Fetch'
    })
    page.debugger.emit('message', {}, 'Network.responseReceived', {
      requestId: 'r1', response: { status: 500, statusText: 'Internal Server Error' }
    })
    page.debugger.emit('message', {}, 'Network.loadingFinished', { requestId: 'r1' })
    const netOut = await browser.execute(a, 'first', { action: 'network', status_filter: 'error' }, 'req-net')
    expect(netOut.count).toBe(1)

    browser.dispose()
  })

  it('releases a cancelled drag outside the viewport and clears temporary Chromium input state', async () => {
    const browser = host()
    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    const { debugger: api } = mocks.views[0].webContents
    const drag = browser.execute(a, 'first', { action: 'drag', x: 100, y: 100, to_x: 300, to_y: 400, steps: 30 }, 'cancel-drag')
      .catch((error: unknown) => error)
    await vi.waitFor(() => expect(api.sendCommand).toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.objectContaining({
      type: 'mousePressed', buttons: 1
    })))
    browser.pause(a, true)
    expect(await drag).toMatchObject({ message: expect.stringContaining('已取消') })
    expect(api.sendCommand).toHaveBeenCalledWith('Input.dispatchMouseEvent', expect.objectContaining({
      type: 'mouseReleased', x: -1, y: -1, buttons: 0, clickCount: 0
    }))
    expect(api.sendCommand).toHaveBeenCalledWith('Input.setInterceptDrags', { enabled: false })
    expect(api.sendCommand).toHaveBeenLastCalledWith('Emulation.setFocusEmulationEnabled', { enabled: false })
    browser.dispose()
  })

  it('prompts Desktop approval handler for permissions and downloads with session caching', async () => {
    const requests: any[] = []
    const browser = host(async (req) => {
      requests.push(req)
      if (req.kind === 'permission') return { id: req.id, approved: true, rememberSession: true }
      return { id: req.id, approved: req.filename === 'report.pdf' }
    })

    await browser.execute(a, 'first', { action: 'open', url: 'https://example.com' })
    const permRes = await browser.execute(a, 'first', {
      action: 'request_permission',
      permission: 'camera',
      reason: 'Need camera for QR scan'
    }, 'req-perm')
    expect(permRes.granted).toBe(true)
    expect(requests[0]).toMatchObject({
      kind: 'permission',
      permission: 'camera',
      permissionLabel: '摄像头',
      reason: 'Need camera for QR scan'
    })

    // Page-initiated permission check uses cached decision without extra popup
    const session = mocks.sessions.get(`persist:seekclaw-browser-${a}`)
    expect(session.permissionCheckHandler(mocks.views[0].webContents, 'media', 'https://example.com', { mediaType: 'video' })).toBe(true)

    // Download cancellation when rejected
    const deniedDl = await browser.execute(a, 'first', {
      action: 'download',
      url: 'https://example.com/malware.zip',
      filename: 'malware.zip'
    }, 'req-dl-deny')
    expect(deniedDl).toMatchObject({ approved: false, state: 'cancelled' })

    // Download triggers downloadURL when approved
    const okDlPromise = browser.execute(a, 'first', {
      action: 'download',
      url: 'https://example.com/report.pdf',
      filename: 'report.pdf'
    }, 'req-dl-ok')
    await vi.waitFor(() => expect(mocks.views[0].webContents.downloadURL).toHaveBeenCalledWith('https://example.com/report.pdf'))

    const fakeItem = Object.assign(new EventEmitter(), {
      getURL: () => 'https://example.com/report.pdf',
      getFilename: () => 'report.pdf',
      getTotalBytes: () => 1024,
      getReceivedBytes: () => 1024,
      setSavePath: vi.fn(),
      pause: vi.fn(),
      isPaused: () => false,
      resume: vi.fn(),
      cancel: vi.fn()
    })
    session.emit('will-download', {}, fakeItem)
    fakeItem.emit('done', {}, 'completed')
    const okDl = await okDlPromise
    expect(okDl).toMatchObject({ approved: true, state: 'completed', filename: 'report.pdf' })

    browser.dispose()
  })
})
