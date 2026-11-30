import { describe, expect, it } from 'vitest'
import type { ConversationBrowserState } from '../../shared/browser'
import { livePanelTarget } from './browser-result'
import type { ToolActivity } from './types'

const state: ConversationBrowserState = {
  scope: 'scope', sessionId: 'session', paused: false, busy: false, activeTabId: 'selected',
  tabs: ['selected', 'previous'].map(id => ({
    id, presentation: 'panel', title: id, url: 'about:blank', loading: false, canGoBack: false, canGoForward: false
  }))
}

function result(tabId?: string, sessionId = state.sessionId) {
  const tool: ToolActivity = {
    id: 'result', name: 'browser', state: 'done', output: JSON.stringify({ tab_id: tabId, text: 'Page' })
  }
  return { tool, sessionId }
}

describe('browser result live panel target', () => {
  it('targets the result tab without changing the panel selection until clicked', () => {
    expect(livePanelTarget(state, result('previous'))).toEqual({ state, tabId: 'previous' })
    expect(state.activeTabId).toBe('selected')
  })

  it('hides the link for window, closed, or foreign-conversation results', () => {
    expect(livePanelTarget(state, result('window-tab'))).toBeNull()
    expect(livePanelTarget(state, result('closed-tab'))).toBeNull()
    expect(livePanelTarget(state, result('previous', 'other-session'))).toBeNull()
  })

  it('keeps links for legacy results without a tab ID if a panel tab is available', () => {
    expect(livePanelTarget(state, result())).toEqual({ state, tabId: '' })
    expect(livePanelTarget({ ...state, tabs: [] }, result())).toBeNull()
  })
})
