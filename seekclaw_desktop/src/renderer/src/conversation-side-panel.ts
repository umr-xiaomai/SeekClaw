import { shallowReactive } from 'vue'
import type { ArtifactPreviewRequest } from './artifact-preview'
import type { FileViewerTab } from './components/FileViewerPanel.vue'
import type { ToolDiffPreview } from './conversation-diffs'
import type { SubAgentActivity, ToolActivity } from './types'

const widthKinds = ['browser', 'file', 'artifact', 'image', 'git', 'subagent'] as const

export type SidePanelWidthKind = typeof widthKinds[number]

export type SidePanel =
  | { kind: 'browser'; expanded: boolean }
  | { kind: 'git'; tab: 'diff' | 'history'; diff?: ToolDiffPreview; trigger?: HTMLButtonElement }
  | { kind: 'files'; tabs: FileViewerTab[]; activeTabId: string }
  | { kind: 'artifact'; request: ArtifactPreviewRequest }
  | { kind: 'subagent'; id: string; agent?: SubAgentActivity }
  | { kind: 'browser-result'; sessionId?: string | null; toolId: string; tool?: ToolActivity }

export interface ConversationSidePanelState {
  panel: SidePanel | null
  widths: Partial<Record<SidePanelWidthKind, number>>
  browserHandled: boolean
}

type SidePanelStorage = Pick<Storage, 'getItem' | 'setItem'>

const emptyState: ConversationSidePanelState = Object.freeze({
  panel: null,
  widths: Object.freeze({}),
  browserHandled: false
})

function storageKey(key: string): string | undefined {
  if (key.startsWith('session:') && key.slice('session:'.length).trim()) {
    return `seekclaw-conversation-side-panel-v1:${key}`
  }
  return undefined
}

function defaultStorage(): SidePanelStorage | undefined {
  try {
    return globalThis.localStorage
  } catch {
    return undefined
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function nonemptyString(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0
}

function lineNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value > 0
}

function normalizeWidths(value: unknown): ConversationSidePanelState['widths'] {
  const widths: ConversationSidePanelState['widths'] = {}
  if (!isRecord(value)) return widths
  for (const kind of widthKinds) {
    const width = value[kind]
    if (typeof width === 'number' && Number.isFinite(width) && width > 0) widths[kind] = width
  }
  return widths
}

function normalizeArtifact(value: unknown): ArtifactPreviewRequest | null {
  if (!isRecord(value) || !nonemptyString(value.sessionId) || !isRecord(value.artifact)) return null
  const { artifact, sessionId, workspace } = value
  const { version, kind, id, title, path, mediaType, description } = artifact
  if (version !== 1 || kind !== 'artifact' || !nonemptyString(id) || !nonemptyString(title)
    || !nonemptyString(path) || typeof mediaType !== 'string') return null
  return {
    sessionId,
    ...(nonemptyString(workspace) ? { workspace } : {}),
    artifact: {
      version, kind, id, title, path, mediaType,
      ...(typeof description === 'string' ? { description } : {})
    }
  }
}

function normalizeTabs(value: unknown): FileViewerTab[] {
  if (!Array.isArray(value)) return []
  const tabs: FileViewerTab[] = []
  const seen = new Set<string>()
  for (const item of value) {
    if (!isRecord(item)) continue
    const { id, href, workspace, label, line, endLine } = item
    if (!nonemptyString(id) || seen.has(id) || !nonemptyString(href) || typeof label !== 'string') continue
    const tab: FileViewerTab = { id, href, label }
    if (nonemptyString(workspace)) tab.workspace = workspace
    if (lineNumber(line)) {
      tab.line = line
      if (lineNumber(endLine) && endLine >= line) tab.endLine = endLine
    }
    tabs.push(tab)
    seen.add(id)
  }
  return tabs
}

function normalizePanel(value: unknown): SidePanel | null {
  if (!isRecord(value)) return null
  switch (value.kind) {
    case 'browser':
      return typeof value.expanded === 'boolean' ? { kind: 'browser', expanded: value.expanded } : null
    case 'git':
      return value.diff === undefined && (value.tab === 'diff' || value.tab === 'history')
        ? { kind: 'git', tab: value.tab } : null
    case 'files': {
      const tabs = normalizeTabs(value.tabs)
      const activeTab = tabs.find(tab => tab.id === value.activeTabId) ?? tabs[0]
      return activeTab ? { kind: 'files', tabs, activeTabId: activeTab.id } : null
    }
    case 'artifact': {
      const request = normalizeArtifact(value.request)
      return request ? { kind: 'artifact', request } : null
    }
    case 'subagent':
      return nonemptyString(value.id) ? { kind: 'subagent', id: value.id } : null
    case 'browser-result': {
      const toolId = value.tool === undefined ? value.toolId : isRecord(value.tool) ? value.tool.callId : undefined
      if (!nonemptyString(toolId)) return null
      const sessionId = value.sessionId
      return {
        kind: 'browser-result', toolId,
        ...(sessionId === null || nonemptyString(sessionId) ? { sessionId } : {})
      }
    }
    default:
      return null
  }
}

export function createConversationSidePanels(storage: SidePanelStorage | undefined = defaultStorage()): {
  get(key: string): ConversationSidePanelState
  update(key: string, patch: Partial<ConversationSidePanelState>): void
  migrate(from: string, to: string): void
  agentInvoked(key: string): void
  close(key: string): void
} {
  const updates = shallowReactive(new Map<string, ConversationSidePanelState>())
  const hydrated = new Map<string, ConversationSidePanelState | undefined>()

  function read(key: string): ConversationSidePanelState | undefined {
    const updated = updates.get(key)
    if (updated) return updated
    if (hydrated.has(key)) return hydrated.get(key)
    const itemKey = storageKey(key)
    if (!itemKey || !storage) return undefined

    let state: ConversationSidePanelState | undefined
    try {
      const raw = storage.getItem(itemKey)
      const value: unknown = raw === null ? null : JSON.parse(raw)
      if (isRecord(value)) {
        state = {
          panel: normalizePanel(value.panel),
          widths: normalizeWidths(value.widths),
          browserHandled: value.browserHandled === true
        }
      }
    } catch { }
    hydrated.set(key, state)
    return state
  }

  function persist(key: string, state: ConversationSidePanelState | null): boolean {
    const itemKey = storageKey(key)
    if (!itemKey || !storage) return true
    try {
      storage.setItem(itemKey, JSON.stringify(state && { ...state, panel: normalizePanel(state.panel) }))
      return true
    } catch {
      return false
    }
  }

  function get(key: string): ConversationSidePanelState {
    return read(key) ?? emptyState
  }

  function update(key: string, patch: Partial<ConversationSidePanelState>): void {
    const current = get(key)
    const panel = patch.panel === undefined ? current.panel : patch.panel
    const leftBrowser = current.panel?.kind === 'browser' && panel?.kind !== 'browser'
    const next: ConversationSidePanelState = {
      panel,
      widths: patch.widths === undefined ? current.widths : normalizeWidths(patch.widths),
      browserHandled: leftBrowser || (patch.browserHandled ?? current.browserHandled)
    }
    persist(key, next)
    hydrated.delete(key)
    updates.set(key, next)
  }

  function migrate(from: string, to: string): void {
    if (from === to) return
    const state = read(from)
    if (!state) return
    if (persist(to, state)) persist(from, null)
    hydrated.delete(to)
    if (storage && storageKey(from)) hydrated.set(from, undefined)
    updates.set(to, state)
    updates.delete(from)
  }

  function agentInvoked(key: string): void {
    const state = get(key)
    if (state.browserHandled) return
    update(key, {
      panel: state.panel?.kind === 'browser' ? state.panel : { kind: 'browser', expanded: false },
      browserHandled: true
    })
  }

  function close(key: string): void {
    update(key, { panel: null })
  }

  return { get, update, migrate, agentInvoked, close }
}
