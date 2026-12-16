import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import { createSubAgentConcurrency } from '../subagent-concurrency'
import SubAgentConcurrencyControl from './SubAgentConcurrencyControl.vue'

vi.mock('../subagent-concurrency', { spy: true })

describe('sub-agent concurrency control', () => {
  it('distinguishes running, starting, and cumulative Ultra starts', async () => {
    const state = createSubAgentConcurrency(vi.fn())
    state.snapshot.value = {
      sessionLimit: 2, defaultLimit: 3, maxLimit: 100, running: 1, starting: 1,
      turnStarted: 7, turnStartLimit: 10, waiting: 2
    }
    vi.mocked(createSubAgentConcurrency).mockReturnValueOnce(state)
    const html = await renderToString(createSSRApp({
      render: () => h(SubAgentConcurrencyControl, { sessionId: 'test', scope: { global: true }, ultra: true })
    }))

    expect(html).toContain('popovertarget=')
    expect(html).toContain('子智能体并发上限')
    expect(html).toContain('type="number"')
    expect(html).toContain('min="1"')
    expect(html).toContain('max="100"')
    expect(html).not.toContain('全局占用')
    expect(html).not.toContain('单服务商上限')
    expect(html).toContain('子智能体，运行中 1，会话上限 2')
    expect(html).toMatch(/<dt[^>]*>运行中<\/dt><dd[^>]*>1\/2<\/dd>/)
    expect(html).toMatch(/<dt[^>]*>启动中<\/dt><dd[^>]*>1<\/dd>/)
    expect(html).toMatch(/<dt[^>]*>Ultra 本轮新建<\/dt><dd[^>]*>7\/10<\/dd>/)
    expect(html).toMatch(/<dt[^>]*>等待下一批<\/dt><dd[^>]*>2<\/dd>/)
    expect(html).toMatch(/<dt[^>]*>会话剩余名额<\/dt><dd[^>]*>0<\/dd>/)
  })
})
