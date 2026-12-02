import { computed, watch } from 'vue'
import { describe, expect, it, vi } from 'vitest'
import { compileTemplate, parse } from 'vue/compiler-sfc'
import appSource from './App.vue?raw'
import { createConversationSidePanels, type SidePanel } from './conversation-side-panel'

const sessionA = 'session:alpha'
const sessionB = 'session:beta'
const openBrowser = { kind: 'browser', expanded: false } as const
const expandedBrowser = { kind: 'browser', expanded: true } as const

describe('conversation dock resize bindings', () => {
  it('compiles dock resize listeners as Vue component events', () => {
    const template = parse(appSource).descriptor.template
    const { code, errors } = compileTemplate({ source: template!.content, filename: 'App.vue', id: 'dock-resize' })
    expect(errors).toEqual([])
    expect(code.match(/onResize: _ctx\.panelResize\.\w+/g)?.map(listener => listener.split('.').at(-1))).toEqual([
      'subagent', 'browser', 'browser', 'artifact', 'file', 'image', 'git'
    ])
  })
})

function memoryStorage() {
  const items = new Map<string, string>()
  return {
    getItem: vi.fn((key: string) => items.get(key) ?? null),
    setItem: vi.fn((key: string, value: string) => { items.set(key, value) })
  }
}

describe('createConversationSidePanels', () => {
  it('restores independent panel state and widths for multiple sessions', () => {
    const storage = memoryStorage()
    const panels = createConversationSidePanels(storage)
    panels.agentInvoked(sessionA)
    panels.update(sessionA, { panel: expandedBrowser, widths: { browser: 640 } })
    panels.update(sessionB, { panel: { kind: 'git', tab: 'history' }, widths: { git: 425 } })

    const restarted = createConversationSidePanels(storage)
    expect(restarted.get(sessionA)).toEqual({ panel: expandedBrowser, widths: { browser: 640 }, browserHandled: true })
    expect(restarted.get(sessionB)).toEqual({ panel: { kind: 'git', tab: 'history' }, widths: { git: 425 }, browserHandled: false })
  })

  it('preserves a browser panel already open and remembers a manual close after restart', () => {
    const storage = memoryStorage()
    const panels = createConversationSidePanels(storage)
    const compactBrowser = { kind: 'browser', expanded: false } as const
    panels.update(sessionA, { panel: compactBrowser })
    panels.agentInvoked(sessionA)
    expect(panels.get(sessionA)).toMatchObject({ panel: compactBrowser, browserHandled: true })

    panels.update(sessionB, { panel: openBrowser })
    panels.close(sessionB)
    const restarted = createConversationSidePanels(storage)
    restarted.agentInvoked(sessionB)
    expect(restarted.get(sessionB)).toMatchObject({ panel: null, browserHandled: true })
  })

  it('remembers a deliberate replacement of the browser before the first invocation', () => {
    const storage = memoryStorage()
    const panels = createConversationSidePanels(storage)
    const git = { kind: 'git', tab: 'diff' } as const
    panels.update(sessionA, { panel: openBrowser })
    panels.update(sessionA, { panel: git })

    const restarted = createConversationSidePanels(storage)
    restarted.agentInvoked(sessionA)
    expect(restarted.get(sessionA)).toMatchObject({ panel: git, browserHandled: true })
  })

  it('migrates draft state into the session and keeps temporary keys in memory', () => {
    const storage = memoryStorage()
    const panels = createConversationSidePanels(storage)
    const draft = 'draft:composer:project'
    const temporary = 'pending:workspace'
    panels.agentInvoked(draft)
    panels.update(draft, { widths: { browser: 700, file: 464 } })
    panels.agentInvoked(temporary)
    expect(storage.getItem).not.toHaveBeenCalled()
    expect(storage.setItem).not.toHaveBeenCalled()

    panels.migrate(draft, sessionA)
    expect(panels.get(draft)).toEqual({ panel: null, widths: {}, browserHandled: false })
    expect(storage.setItem).toHaveBeenCalledTimes(1)
    const restarted = createConversationSidePanels(storage)
    expect(restarted.get(sessionA)).toEqual({ panel: openBrowser, widths: { browser: 700, file: 464 }, browserHandled: true })
    expect(restarted.get(temporary).panel).toBeNull()
  })

  it('memoizes lazy reads without triggering reactive updates during a computed read', () => {
    const storage = memoryStorage()
    createConversationSidePanels(storage).agentInvoked(sessionA)
    const panels = createConversationSidePanels(storage)
    storage.getItem.mockClear()
    storage.setItem.mockClear()
    const selected = computed(() => panels.get(sessionA))
    const onChange = vi.fn()
    const stop = watch(selected, onChange, { flush: 'sync' })

    expect(selected.value.panel).toEqual(openBrowser)
    expect(panels.get(sessionA)).toBe(selected.value)
    expect(storage.getItem).toHaveBeenCalledTimes(1)
    expect(storage.setItem).not.toHaveBeenCalled()
    expect(onChange).not.toHaveBeenCalled()

    panels.close(sessionA)
    expect(selected.value.panel).toBeNull()
    expect(onChange).toHaveBeenCalledTimes(1)
    stop()
  })

  it('keeps state usable when storage reads and writes fail', () => {
    const unavailable = () => { throw new Error('storage unavailable') }
    const panels = createConversationSidePanels({ getItem: unavailable, setItem: unavailable })
    const draft = 'draft:composer:project'
    expect(panels.get(sessionA).panel).toBeNull()
    panels.agentInvoked(draft)
    panels.migrate(draft, sessionA)
    expect(panels.get(sessionA).panel).toEqual(openBrowser)
    panels.close(sessionA)
    panels.agentInvoked(sessionA)
    expect(panels.get(sessionA)).toMatchObject({ panel: null, browserHandled: true })
  })

  it('filters malformed persisted state and falls back to the first valid file tab', () => {
    const storage = memoryStorage()
    storage.getItem.mockReturnValueOnce('{bad json').mockReturnValueOnce(JSON.stringify({
      browserHandled: 'true',
      widths: { browser: 0, file: 560, image: '800', unsupported: 100 },
      panel: {
        kind: 'files', activeTabId: 'invalid', tabs: [
          { id: 'invalid', href: 123, label: 'invalid' },
          { id: 'valid', href: '/foo.ts', label: 'foo.ts', line: 10, endLine: 8, focusNonce: 1, output: 'ignored' },
          { id: 'valid', href: '/bar.ts', label: 'duplicate' }
        ]
      }
    }))
    const panels = createConversationSidePanels(storage)
    expect(panels.get(sessionA)).toEqual({ panel: null, widths: {}, browserHandled: false })
    expect(panels.get(sessionB)).toEqual({
      browserHandled: false,
      widths: { file: 560 },
      panel: { kind: 'files', activeTabId: 'valid', tabs: [{ id: 'valid', href: '/foo.ts', label: 'foo.ts', line: 10 }] }
    })
  })

  it('persists artifact and subagent descriptors without live payloads', () => {
    const storage = memoryStorage()
    const panels = createConversationSidePanels(storage)
    const artifact = { version: 1, kind: 'artifact', id: 'file', title: 'Report', path: '/report.html', mediaType: 'text/html' } as const
    const request = { artifact: { ...artifact, body: 'private artifact content' }, sessionId: 'alpha', trigger: {} as HTMLElement }
    panels.update(sessionA, { panel: { kind: 'artifact', request } })
    panels.update(sessionB, { panel: { kind: 'subagent', id: 'child', agent: { id: 'child', role: 'worker', status: 'completed', output: 'private agent output' } } })

    const [artifactWrite, subagentWrite] = storage.setItem.mock.calls
    expect(JSON.parse(artifactWrite![1]).panel).toEqual({ kind: 'artifact', request: { artifact, sessionId: 'alpha' } })
    expect(JSON.parse(subagentWrite![1]).panel).toEqual({ kind: 'subagent', id: 'child' })
  })

  it('keeps tool diffs transient and restores browser results using stable call IDs only', () => {
    const storage = memoryStorage()
    const panels = createConversationSidePanels(storage)
    const diff: SidePanel = { kind: 'git', tab: 'diff', diff: { files: [], unparsed: [], rawDiff: 'private patch', fileCount: 0, additions: 0, deletions: 0 } }
    const tool = { id: 'temporary-tool-id', name: 'browser', state: 'done', output: 'private output' } as const
    panels.update(sessionA, { panel: diff })
    expect(panels.get(sessionA).panel).toBe(diff)
    expect(createConversationSidePanels(storage).get(sessionA).panel).toBeNull()

    panels.update(sessionA, { panel: { kind: 'browser-result', toolId: tool.id, tool } })
    expect(createConversationSidePanels(storage).get(sessionA).panel).toBeNull()
    panels.update(sessionA, { panel: { kind: 'browser-result', toolId: tool.id, tool: { ...tool, callId: 'call-1' }, sessionId: 'child' } })

    const descriptor = { kind: 'browser-result', toolId: 'call-1', sessionId: 'child' }
    const restarted = createConversationSidePanels(storage)
    expect(restarted.get(sessionA).panel).toEqual(descriptor)
    restarted.update(sessionA, { widths: { browser: 650 } })
    expect(JSON.parse(storage.setItem.mock.lastCall![1]).panel).toEqual(descriptor)
  })
})
