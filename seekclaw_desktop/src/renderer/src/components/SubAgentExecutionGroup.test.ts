import { createSSRApp, h, onServerPrefetch, reactive, type ComponentOptions } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import type { SubAgentActivity } from '../types'
import SubAgentExecutionGroup from './SubAgentExecutionGroup.vue'

const groupId = 'batch:1'
const failedId = `${groupId}:agent:failed`
const running: SubAgentActivity = {
  id: 'live', role: 'coder', name: '编辑入口检查', task: '检查编辑入口', model: 'provider/model-coder', status: 'running', live: true,
  elapsedMs: 4200, progress: 'Using edit_file',
  steps: [{ id: 'edit', name: 'edit_file', filePath: 'src/editor.ts', addedLines: 3, removedLines: 1, state: 'running' }]
}
const failed: SubAgentActivity = {
  id: 'failed', role: 'tester', task: '复查测试结果', status: 'failed', live: false,
  elapsedMs: 3200, output: '命令退出码为 2', progress: 'Thinking'
}
const cancelled: SubAgentActivity = { id: 'cancelled', role: 'general', status: 'cancelled', live: false }

type GroupProps = InstanceType<typeof SubAgentExecutionGroup>['$props']

function render(agents: SubAgentActivity[], disclosures?: ReadonlyMap<string, boolean>): Promise<string> {
  return renderToString(createSSRApp({ render: () => h(SubAgentExecutionGroup, { group: { id: groupId, agents }, disclosures }) }))
}

function withDisclosures(props: GroupProps, exercise: (actions: {
  toggleGroup: () => void
  toggleAgent: (index: number) => void
}) => void): Promise<string> {
  const component = SubAgentExecutionGroup as unknown as ComponentOptions
  type Setup = NonNullable<ComponentOptions['setup']>
  const testedComponent = {
    ...component,
    setup(props: Parameters<Setup>[0], context: Parameters<Setup>[1]) {
      const state = component.setup!(props, context) as {
        groupExpanded: { value: boolean }
        agents: { value: unknown[] }
        setDisclosure: (id: string, value: boolean) => void
        toggleAgent: (entry: unknown) => void
      }
      onServerPrefetch(() => exercise({
        toggleGroup: () => state.setDisclosure(groupId, !state.groupExpanded.value),
        toggleAgent: (index) => state.toggleAgent(state.agents.value[index])
      }))
      return state
    }
  }
  return renderToString(createSSRApp({ render: () => h(testedComponent, props) }))
}

describe('sub-agent execution groups', () => {
  it('expands parallel live agents and routes steps, progress and stats to their own rows', async () => {
    const reviewer: SubAgentActivity = {
      id: 'reviewer', role: 'researcher', task: '检查文档', status: 'running', live: true,
      progress: '正在比对配置', steps: [{ id: 'read', name: 'read_file', filePath: 'docs/setup.md', state: 'done' }]
    }
    const thinking: SubAgentActivity = { id: 'thinking', role: 'general', status: 'running', live: true, progress: 'Thinking...' }
    const html = await render([running, reviewer, thinking, failed])
    const editorRow = html.slice(html.indexOf('data-agent-id="live"'), html.indexOf('data-agent-id="reviewer"'))
    const reviewerRow = html.slice(html.indexOf('data-agent-id="reviewer"'), html.indexOf('data-agent-id="thinking"'))
    expect(html).toContain('>4 个智能体 · 3 个运行中</span>')
    expect(editorRow).toContain('aria-expanded="true"')
    expect(editorRow).toMatch(/class="execution-agent-title" title="检查编辑入口"[^>]*>编辑入口检查<\/span>/)
    expect(editorRow).toContain('model-coder')
    expect(editorRow).toContain('运行中 · 4s')
    expect(editorRow).toContain('src/editor.ts')
    expect(editorRow).toContain('新增 3 行，删除 1 行')
    expect(editorRow).not.toContain('docs/setup.md')
    expect(reviewerRow).toContain('aria-expanded="true"')
    expect(reviewerRow).toMatch(/class="execution-agent-title" title="检查文档"[^>]*>检查文档<\/span>/)
    expect(reviewerRow).toContain('docs/setup.md')
    expect(reviewerRow).toContain('正在比对配置')
    expect(reviewerRow).not.toContain('src/editor.ts')
    for (const hidden of ['命令退出码为 2', '正在使用 edit_file', '思考', 'Thinking...']) {
      expect(html).not.toContain(hidden)
    }
  })

  it('uses the exact completion summary with counts for terminal exceptions', async () => {
    const completed: SubAgentActivity = { ...running, status: 'completed', live: false }
    const interrupted: SubAgentActivity = { id: 'interrupted', role: 'coder', status: 'interrupted' }
    expect(await render([completed])).toContain('>1 个智能体 已完成</span>')
    expect(await render([completed, failed, { ...failed, id: 'failed-2' }, cancelled, interrupted]))
      .toContain('>5 个智能体 已完成（2 个失败，1 个取消，1 个中断）</span>')
  })

  it('restores failure details from history without marking a stale snapshot completed or running', async () => {
    const stale = { ...running, live: false }
    const agents = [failed, cancelled, stale]
    const compact = await render(agents)
    expect(compact).toContain('>3 个智能体 · 1 个失败 · 1 个取消 · 1 个已启动</span>')
    expect(compact).toContain('aria-expanded="false"')
    expect(compact).not.toContain('data-agent-id')

    const historical = await render(agents, new Map([[groupId, true], [failedId, true]]))
    expect(historical).toContain('执行失败 · 3s')
    expect(historical).toContain('结论：命令退出码为 2')
    expect(historical).toContain('已取消')
    expect(historical).not.toContain('is-active')
    expect(historical).not.toContain('src/editor.ts')
    expect(historical.match(/data-agent-id="failed"/g)).toHaveLength(1)
  })

  it('honors explicit map overrides and loads historical steps when the child is manually expanded', async () => {
    const liveId = `${groupId}:agent:${running.id}`
    const disclosures = reactive(new Map([[groupId, false]]))
    const load = vi.fn()
    const update = vi.fn((id: string, value: boolean) => { disclosures.set(id, value) })
    const html = await withDisclosures({
      group: { id: groupId, agents: [failed, running] }, disclosures,
      onSetDisclosure: update, onLoadSubAgent: load
    }, ({ toggleGroup, toggleAgent }) => {
      toggleGroup()
      expect(update).toHaveBeenLastCalledWith(groupId, true)
      expect(load).not.toHaveBeenCalled()
      toggleAgent(0)
      expect(update).toHaveBeenLastCalledWith(failedId, true)
      expect(load).toHaveBeenCalledExactlyOnceWith(failed)
      toggleAgent(1)
      expect(update).toHaveBeenLastCalledWith(liveId, false)
      expect(load).toHaveBeenCalledTimes(1)
    })
    expect(html).toContain('结论：命令退出码为 2')
    expect(html).not.toContain('src/editor.ts')
  })

  it('keeps local disclosure overrides as an agent transitions to completed', async () => {
    const agent = reactive({ ...running })
    const update = vi.fn()
    const html = await withDisclosures({ group: { id: groupId, agents: [agent] }, onSetDisclosure: update },
      ({ toggleGroup, toggleAgent }) => {
        toggleAgent(0)
        expect(update).toHaveBeenLastCalledWith(`${groupId}:agent:${agent.id}`, false)
        toggleAgent(0)
        expect(update).toHaveBeenLastCalledWith(`${groupId}:agent:${agent.id}`, true)
        agent.status = 'completed'
        agent.live = false
        agent.output = '入口已确认'
        toggleGroup()
        expect(update).toHaveBeenLastCalledWith(groupId, true)
      })
    expect(html).toContain('结论：入口已确认')
  })
})
