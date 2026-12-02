import { createSSRApp, h, onServerPrefetch, reactive, type ComponentOptions } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import type { SubAgentActivity } from '../types'
import SubAgentExecutionGroup from './SubAgentExecutionGroup.vue'

const groupId = 'batch:1'
const failedId = `${groupId}:agent:failed`
const liveId = `${groupId}:agent:live`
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

function render(agents: SubAgentActivity[], options: Pick<GroupProps, 'disclosures' | 'emblemIndices'> = {}): Promise<string> {
  return renderToString(createSSRApp({ render: () => h(SubAgentExecutionGroup, { group: { id: groupId, agents }, ...options }) }))
}

function namedAgents(names: string[]): SubAgentActivity[] {
  return names.map((name, index) => ({ id: `agent-${index}`, role: 'general', name, status: 'running', live: true }))
}

function header(html: string): string {
  return html.match(/<button[^>]*class="execution-toggle execution-group-header"[\s\S]*?<\/button>/)?.[0] ?? ''
}

function headerText(html: string, part: 'names' | 'count' | 'summary'): string | undefined {
  return html.match(new RegExp(`<span class="execution-group-${part}"[^>]*>([^<]*)</span>`))?.[1]
}

function emblems(html: string): { path: string; color: string }[] {
  return Array.from(html.matchAll(/<path d="([^"]+)" fill="(#[\da-f]+)"/g), ([, path, color]) => ({ path: path!, color: color! }))
}

function withDisclosures(props: GroupProps, exercise: (actions: {
  toggleGroup: () => void
  toggleAgent: (index: number) => void
  agentExpanded: (index: number) => boolean
  groupExpanded: () => boolean
}) => void): Promise<string> {
  const component = SubAgentExecutionGroup as unknown as ComponentOptions
  type Setup = NonNullable<ComponentOptions['setup']>
  const testedComponent = {
    ...component,
    setup(props: Parameters<Setup>[0], context: Parameters<Setup>[1]) {
      const state = component.setup!(props, context) as {
        groupExpanded: { value: boolean }
        agents: { value: { expanded: boolean }[] }
        setDisclosure: (id: string, value: boolean) => void
        toggleAgent: (entry: unknown) => void
      }
      onServerPrefetch(() => exercise({
        toggleGroup: () => state.setDisclosure(groupId, !state.groupExpanded.value),
        toggleAgent: (index) => state.toggleAgent(state.agents.value[index]),
        agentExpanded: (index) => state.agents.value[index]!.expanded,
        groupExpanded: () => state.groupExpanded.value
      }))
      return state
    }
  }
  return renderToString(createSSRApp({ render: () => h(testedComponent, props) }))
}

describe('sub-agent execution groups', () => {
  it.each([
    [['甲'], '甲', undefined],
    [['甲', '乙'], '甲 和 乙', undefined],
    [['甲', '乙', '丙'], '甲、乙 和 丙', undefined],
    [['甲', '乙', '丙', '丁'], '甲、乙', ' 等 4 个智能体'],
    [['甲', '乙', '丙', '丁', '戊'], '甲、乙', ' 等 5 个智能体']
  ] as const)('joins active names %j in the header', async (names, expectedNames, expectedCount) => {
    const html = await render(namedAgents([...names]))
    const groupHeader = header(html)
    expect(headerText(groupHeader, 'names')).toBe(expectedNames)
    expect(headerText(groupHeader, 'count')).toBe(expectedCount)
    expect(headerText(groupHeader, 'summary')).toBe('正在工作')
    expect(html.match(/execution-group-header/g)).toHaveLength(1)
    expect(html).not.toContain('开始工作')
  })

  it('summarizes two active names when their full joined label exceeds the width budget', async () => {
    const names = ['跨平台文件访问权限', '消息列表交互样式检查']
    const html = header(await render(namedAgents(names)))
    expect(headerText(html, 'names')).toBe('跨平台文件访问权…、消息列表交互样式…')
    expect(headerText(html, 'count')).toBe(' 等 2 个智能体')
    expect(html).toContain(`title="${names[0]} 和 ${names[1]}"`)
  })

  it('shortens wide Chinese names before layout and keeps every full name in the hover title', async () => {
    const long = ['跨平台文件访问权限检查与回归验证', '消息列表交互样式检查与回归验证', '工具执行状态核对与检查']
    const html = header(await render(namedAgents(long)))
    expect(html).toContain(`title="${long[0]}、${long[1]} 和 ${long[2]}"`)
    expect(headerText(html, 'names')).toBe('跨平台文件访问权…、消息列表交互样式…')
    expect(headerText(html, 'count')).toBe(' 等 3 个智能体')
    const singleName = `${long[0]}流程与结果复核`
    const single = header(await render(namedAgents([singleName])))
    expect(headerText(single, 'names')).toBe('跨平台文件访问权…')
    expect(headerText(single, 'count')).toBeUndefined()
    expect(single).toContain(`title="${singleName}"`)
  })

  it('renders the count and progress separately from the long active names', async () => {
    const names = ['跨平台文件访问权限检查', '消息列表交互样式复核', '工具执行状态核对', '测试结果确认']
    const html = header(await render([...namedAgents(names), failed]))
    expect(headerText(html, 'names')).toBe('跨平台文件访问权…、消息列表交互样式…')
    expect(headerText(html, 'count')).toBe(' 等 4 个智能体')
    expect(headerText(html, 'summary')).toBe('正在工作（已完成 1/5）')
    expect(html).toContain(`title="${names.join('、')} 和 ${failed.task}"`)
  })

  it('renders six ordered emblems, cycles five slots, and keeps conversation slots as agents settle', async () => {
    const agents = namedAgents(['甲', '乙', '丙', '丁', '戊', '己'])
    const disclosures = new Map([[groupId, true]])
    const initial = await render(agents, { disclosures })
    const defaults = emblems(header(initial))
    expect(defaults.map(emblem => emblem.color)).toEqual(['#8b5cf6', '#ec4899', '#f59331', '#4c8bf5', '#10b981', '#8b5cf6'])
    expect(new Set(defaults.map(emblem => emblem.path)).size).toBe(5)
    expect(defaults[5]).toEqual(defaults[0])
    expect(emblems(initial.slice(initial.indexOf('execution-agent-list')))).toEqual(defaults)

    const emblemIndices = new Map(agents.map((agent, index) => [agent.id, index + 2]))
    const before = await render(agents, { disclosures, emblemIndices })
    const expected = [...defaults.slice(2, 5), ...defaults.slice(0, 3)]
    expect(emblems(header(before))).toEqual(expected)
    const settled = agents.map((agent, index) => index === 1 ? { ...agent, status: 'failed' as const } : agent)
    const after = await render(settled, { disclosures, emblemIndices })
    expect(emblems(header(after))).toEqual(expected)
    expect(emblems(after.slice(after.indexOf('execution-agent-list')))).toEqual(expected)
    expect(header(before).match(/is-active/g)).toHaveLength(6)
    expect(header(after).match(/is-active/g)).toHaveLength(5)
  })

  it('keeps the group and agent details collapsed by default as live agents start and finish', async () => {
    const agent = reactive<SubAgentActivity>({ ...running, status: 'starting' })
    const agents = reactive([agent])
    const html = await withDisclosures({ group: { id: groupId, agents } },
      ({ toggleGroup, agentExpanded, groupExpanded }) => {
        expect(groupExpanded()).toBe(false)
        agent.status = 'running'
        expect(groupExpanded()).toBe(false)

        toggleGroup()
        expect(agentExpanded(0)).toBe(false)
        agents.push(namedAgents(['复核入口'])[0]!)
        expect(agentExpanded(1)).toBe(false)
        agent.status = 'completed'
        expect(groupExpanded()).toBe(true)
        expect(agentExpanded(0)).toBe(false)
      })
    expect(html).toContain('execution-agent-list')
    expect(html).not.toContain('execution-agent-steps')
  })

  it('routes steps, progress and stats to their own rows after manual expansion', async () => {
    const reviewer: SubAgentActivity = {
      id: 'reviewer', role: 'researcher', task: '检查文档', status: 'running', live: true,
      progress: '正在比对配置', steps: [{ id: 'read', name: 'read_file', filePath: 'docs/setup.md', state: 'done' }]
    }
    const thinking: SubAgentActivity = { id: 'thinking', role: 'general', status: 'running', live: true, progress: 'Thinking...' }
    const html = await render([running, reviewer, thinking, failed], {
      disclosures: new Map([[groupId, true], [liveId, true], [`${groupId}:agent:reviewer`, true], [`${groupId}:agent:thinking`, true]])
    })
    const editorRow = html.slice(html.indexOf('data-agent-id="live"'), html.indexOf('data-agent-id="reviewer"'))
    const reviewerRow = html.slice(html.indexOf('data-agent-id="reviewer"'), html.indexOf('data-agent-id="thinking"'))
    expect(header(html)).toContain('>编辑入口检查、检查文档 和 通用助手</span>')
    expect(header(html)).toContain('>正在工作（已完成 1/4）</span>')
    expect(header(html)).toContain('title="编辑入口检查、检查文档、通用助手 和 复查测试结果"')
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
    expect(await render([failed, { ...failed, id: 'failed-2' }]))
      .toContain('>2 个智能体 已完成（2 个失败）</span>')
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

    const historical = await render(agents, { disclosures: new Map([[groupId, true], [failedId, true]]) })
    expect(historical).toContain('执行失败 · 3s')
    expect(historical).toContain('结论：命令退出码为 2')
    expect(historical).toContain('已取消')
    expect(historical).not.toContain('is-active')
    expect(historical).not.toContain('src/editor.ts')
    expect(historical.match(/data-agent-id="failed"/g)).toHaveLength(1)
  })

  it('honors explicit map overrides and loads historical steps when the child is manually expanded', async () => {
    const disclosures = reactive(new Map([[groupId, false]]))
    const load = vi.fn()
    const update = vi.fn((id: string, value: boolean) => { disclosures.set(id, value) })
    const html = await withDisclosures({
      group: { id: groupId, agents: [failed, running] }, disclosures,
      onSetDisclosure: update, onLoadSubAgent: load
    }, ({ toggleGroup, toggleAgent, agentExpanded }) => {
      toggleGroup()
      expect(update).toHaveBeenLastCalledWith(groupId, true)
      expect(load).not.toHaveBeenCalled()
      toggleAgent(0)
      expect(update).toHaveBeenLastCalledWith(failedId, true)
      expect(load).toHaveBeenCalledExactlyOnceWith(failed)
      expect(agentExpanded(1)).toBe(false)
      toggleAgent(1)
      expect(update).toHaveBeenLastCalledWith(liveId, true)
      expect(load).toHaveBeenCalledTimes(1)
      toggleAgent(1)
      expect(update).toHaveBeenLastCalledWith(liveId, false)
    })
    expect(html).toContain('结论：命令退出码为 2')
    expect(html).not.toContain('src/editor.ts')
  })

  it.each(['local', 'controlled'] as const)('collapses only the settling child and allows reopening with %s disclosures', async (mode) => {
    const agent = reactive({ ...running })
    const sibling = reactive(namedAgents(['复核入口'])[0]!)
    const disclosures = mode === 'controlled' ? reactive(new Map<string, boolean>()) : undefined
    const update = vi.fn((id: string, value: boolean) => { disclosures?.set(id, value) })
    const html = await withDisclosures({ group: { id: groupId, agents: [agent, sibling] }, disclosures, onSetDisclosure: update },
      ({ toggleGroup, toggleAgent, agentExpanded, groupExpanded }) => {
        expect(groupExpanded()).toBe(false)
        toggleGroup()
        expect(agentExpanded(0)).toBe(false)
        toggleAgent(1)
        toggleAgent(0)
        expect(update).toHaveBeenLastCalledWith(liveId, true)
        agent.status = 'failed'
        agent.live = false
        agent.output = '入口检查失败'
        expect(update).toHaveBeenLastCalledWith(liveId, false)
        expect(agentExpanded(0)).toBe(false)
        expect(agentExpanded(1)).toBe(true)
        expect(groupExpanded()).toBe(true)

        toggleAgent(0)
        sibling.status = 'completed'
        sibling.live = false
        expect(agentExpanded(0)).toBe(true)
        expect(agentExpanded(1)).toBe(false)
        expect(groupExpanded()).toBe(true)
      })
    expect(header(html)).toContain('>2 个智能体 已完成（1 个失败）</span>')
    expect(html).toContain('结论：入口检查失败')
  })
})
