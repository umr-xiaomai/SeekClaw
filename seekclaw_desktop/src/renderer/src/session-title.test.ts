import { describe, expect, it } from 'vitest'
import { applySessionTitle, setInputSessionTitle } from './session-title'
import type { ChatMessage, ThreadItem } from './types'

const task = (): ThreadItem => ({ id: 'task', title: '未命名任务', titleSource: 'pending', messages: [],
  updatedAt: 1, titleGenerating: true })
const message = (id: string, content: string, role: ChatMessage['role'] = 'user'): ChatMessage =>
  ({ id, content, role, createdAt: 1 })

describe('input session title fallback', () => {
  it.each(['pending', 'input'] as const)('recovers a missing %s title when history loads', (titleSource) => {
    const thread = task()
    applySessionTitle(thread, { titleSource })
    thread.messages = [
      message('assistant', '助手回复', 'assistant'),
      message('internal', '>>> [System Directive: Continue]'),
      message('compaction', '>>> [Context compaction] 历史摘要'),
      message('blank', ' \r\n\t '),
      message('first', '\r\n \t\r\n  修复子智能体侧栏  \r\n补充任务细节'),
      message('later', '后续追问')
    ]

    setInputSessionTitle(thread)

    expect(thread.title).toBe('修复子智能体侧栏')
    expect(thread.titleSource).toBe('input')
  })

  it('leaves the title pending when there is no real user text', () => {
    const thread = task()
    thread.messages = [message('assistant', '助手回复', 'assistant'), message('blank', ' \n\t ')]

    setInputSessionTitle(thread)

    expect(thread.title).toBe('未命名任务')
    expect(thread.titleSource).toBe('pending')
  })

  it('keeps up to 42 whole graphemes in the temporary title', () => {
    const grapheme = '👩🏽‍💻'
    const boundary = grapheme.repeat(42)
    const exact = task()
    exact.messages = [message('first', boundary)]
    setInputSessionTitle(exact)
    expect(exact.title).toBe(boundary)

    const long = task()
    long.messages = [message('first', `${boundary}${grapheme}`)]
    setInputSessionTitle(long)
    expect(long.title.startsWith(grapheme.repeat(41))).toBe(true)
    expect(long.title).toMatch(/^(?:👩🏽‍💻)+(?:…)?$/u)
    expect(Array.from(new Intl.Segmenter(undefined, { granularity: 'grapheme' }).segment(long.title)))
      .toHaveLength(42)
  })

  it.each(['input', 'generated', 'manual'] as const)('preserves an existing %s title', (titleSource) => {
    const thread: ThreadItem = { ...task(), title: '已有标题', titleSource,
      messages: [message('first', '不同的首条消息')] }

    setInputSessionTitle(thread)

    expect(thread.title).toBe('已有标题')
    expect(thread.titleSource).toBe(titleSource)
  })
})

describe('session title synchronization', () => {
  it('shows the saved input title immediately and replaces it with the generated summary', () => {
    const thread = task()
    applySessionTitle(thread, { title: '修复侧栏显示', titleSource: 'input' })
    expect(thread.title).toBe('修复侧栏显示')
    expect(thread.titleSource).toBe('input')
    expect(thread.titleGenerating).toBe(true)
    applySessionTitle(thread, { title: '修复子智能体侧栏', titleSource: 'generated' })
    expect(thread.title).toBe('修复子智能体侧栏')
    expect(thread.titleSource).toBe('generated')
    expect(thread.titleGenerating).toBe(false)
  })

  it('keeps a local input title when an older pending snapshot arrives', () => {
    const thread = task()
    thread.messages = [message('first', '修复侧栏显示')]
    setInputSessionTitle(thread)
    applySessionTitle(thread, { title: '未命名任务', titleSource: 'pending' })
    expect(thread.title).toBe('修复侧栏显示')
    expect(thread.titleSource).toBe('input')
  })

  it('keeps completed and manual titles when an older snapshot arrives', () => {
    const thread = task()
    applySessionTitle(thread, { title: 'AI summary', titleSource: 'generated' })
    applySessionTitle(thread, { title: 'first prompt', titleSource: 'input' })
    expect(thread.title).toBe('AI summary')
    applySessionTitle(thread, { title: '我的名称', titleSource: 'manual' })
    applySessionTitle(thread, { title: 'stale AI summary', titleSource: 'generated' })
    expect(thread.title).toBe('我的名称')
  })

  it('preserves names from existing versions and applies external manual renames', () => {
    const thread = task()
    applySessionTitle(thread, { title: '旧会话' })
    expect(thread.titleSource).toBe('manual')
    expect(thread.titleGenerating).toBe(false)
    applySessionTitle(thread, { title: '另一个客户端改名', titleSource: 'manual' })
    expect(thread.title).toBe('另一个客户端改名')
  })
})
