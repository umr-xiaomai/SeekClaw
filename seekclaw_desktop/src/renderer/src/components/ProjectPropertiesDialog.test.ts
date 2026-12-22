import { createSSRApp, effectScope, h, nextTick, ref } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import { useProjectContextUsage } from './project-context-usage'
import ProjectPropertiesDialog from './ProjectPropertiesDialog.vue'

const local = { id: 'local', name: 'Unitree', path: 'E:/Project/Unitree' }
const remote = { id: 'remote', name: 'Remote', path: 'ssh://test/~/project' }
const multiple = {
  id: 'multiple',
  name: 'Studio',
  path: 'E:/Project/Studio',
  workspaceFolders: ['E:/Project/Shared']
}

function renderEditor(project = local, saving = false, saveError?: string): Promise<string> {
  return renderToString(createSSRApp({ render: () => h(ProjectPropertiesDialog, { open: true, project, saving, saveError }) }))
}

const sample = {
  contextWindow: 128000,
  safeInputBudget: 20000,
  rules: [{ id: 'rule', label: 'AGENTS.md', tokens: 4835 }],
  skills: [{ id: 'skill', label: 'review-code', tokens: 4324 }],
  mcp: [{ id: 'mcp', label: 'fixture-server', tokens: 92, count: 4 }]
}

async function flushUsage(): Promise<void> {
  await nextTick()
  await Promise.resolve()
}

describe('project editor', () => {
  it('shows the primary workspace and exposes the add folder action', async () => {
    const html = await renderEditor()
    expect(html.match(/<input\b/g)).toHaveLength(1)
    for (const label of ['编辑项目', 'Unitree', 'E:/Project/Unitree', '此电脑', '主要', '保存更改', '添加文件夹', '项目 Token 用量']) {
      expect(html).toContain(label)
    }
    for (const label of ['更换文件夹', '关联任务', 'Git', 'role="tab"']) {
      expect(html).not.toContain(label)
    }
    expect(html).not.toContain('移除文件夹')
  })

  it('renders additional workspace folders with a remove action and updates the workspace count', async () => {
    const html = await renderEditor(multiple)
    expect(html).toContain('Studio')
    expect(html).toContain('E:/Project/Studio')
    expect(html).toContain('E:/Project/Shared')
    expect(html).toContain('添加文件夹')
    expect(html).toContain('移除文件夹：Shared')
    expect(html).toContain('主要')
    expect(html).toMatch(/project-edit-workspace-count[^>]*>2</)
  })

  it('offers adding folders for the primary workspace and reports an empty workspace list when no path exists', async () => {
    const empty = await renderEditor({ id: 'empty', name: 'Empty', path: '' })
    expect(empty).toContain('暂无主工作区。')
    expect(empty).not.toContain('移除文件夹')
  })

  it('shows the existing SSH path and preserves saving and failure feedback', async () => {
    const saving = await renderEditor(remote, true)
    expect(saving).toContain('ssh://test/~/project')
    expect(saving).toContain('SSH')
    expect(saving).toContain('readonly')
    expect(saving).toContain('保存中')
    expect(saving).not.toContain('此电脑')
    await expect(renderEditor(remote, false, '无法保存项目名称')).resolves.toContain('无法保存项目名称')
  })
})

describe('project Token usage', () => {
  it('queries by project and model, and calculates both bars against the safe input budget', async () => {
    const scope = effectScope()
    const request = vi.fn().mockResolvedValue({ data: JSON.stringify(sample) })
    const state = scope.run(() => useProjectContextUsage(() => 'p1', () => 'studio/model', request))!
    try {
      expect(request).toHaveBeenCalledWith({ id: 'p1', model: 'studio/model' })
      await flushUsage()
      expect(state.status.value).toBe('ready')
      expect(state.bars.value.map((bar) => bar.summary)).toEqual([
        '4,835 / 20,000 Token（24.2%）', '4,416 / 20,000 Token（22.1%）'
      ])
      expect(state.bars.value[1]?.segments.map((segment) => segment.key)).toEqual(['skills', 'mcp'])
      expect(state.breakdowns.value.find((group) => group.key === 'mcp')?.entries).toEqual(sample.mcp)
    } finally {
      scope.stop()
    }
  })

  it('drops stale responses, retries failures, and distinguishes unavailable estimates from zero', async () => {
    const scope = effectScope()
    const projectId = ref('p1')
    const model = ref('studio/old')
    let resolveOld!: (response: { data: string }) => void
    const request = vi.fn().mockImplementationOnce(() => new Promise((resolve) => { resolveOld = resolve }))
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce({ data: JSON.stringify({ ...sample, rules: [], skills: null }) })
    const state = scope.run(() => useProjectContextUsage(() => projectId.value, () => model.value, request))!
    try {
      projectId.value = 'p2'
      model.value = ''
      await flushUsage()
      expect(request).toHaveBeenLastCalledWith({ id: 'p2' })
      expect(state.status.value).toBe('failed')
      resolveOld({ data: JSON.stringify(sample) })
      await flushUsage()
      expect(state.usage.value).toBeNull()
      state.retry()
      await flushUsage()
      expect(request).toHaveBeenCalledTimes(3)
      expect(state.breakdowns.value.map(({ tokens }) => tokens)).toEqual([0, null, 92])
      expect(state.bars.value[1]?.summary).toBe('已知 92 / 20,000 Token（0.5%） · 部分暂无')
    } finally {
      scope.stop()
    }
  })
})
