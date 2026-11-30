import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { ToolActivity } from '../types'
import ProcessActivityGroup from './ProcessActivityGroup.vue'

function renderGroup(tools: readonly ToolActivity[], activityDisclosures = new Set<string>()) {
  return renderToString(createSSRApp({
    render: () => h(ProcessActivityGroup, {
      tools, expanded: true, activityDisclosures, workspace: String.raw`C:\project`
    })
  }))
}

function rowSummaries(html: string): string[] {
  return Array.from(html.matchAll(/<details class="tool-call(?: [^"]*)?"[^>]*>\s*<summary\b[^>]*>([\s\S]*?)<\/summary>/g),
    (match) => match[1]!)
}

function search(id: string, pattern: string, path: string): ToolActivity {
  return { id, name: 'grep', state: 'done', input: JSON.stringify({ pattern, path }) }
}

function read(id: string, path: string, offset: number, limit: number, content: string): ToolActivity {
  const output = Array.from({ length: limit }, (_, index) => `${offset + index}\t${content}\n`).join('')
  return { id, name: 'read_file', state: 'done', input: JSON.stringify({ path, offset, limit }), output }
}

describe('ProcessActivityGroup', () => {
  it('keeps one row at the first occurrence of normalized reads and shows both segments on disclosure', async () => {
    const first = read('read-first', 'C:/project/src/App.vue', 1, 200, 'first segment content')
    const second = read('read-second', String.raw`.\src\components\..\App.vue`, 540, 81, 'second segment content')
    const tools = [first, search('search', 'setup', 'src'), second]

    const collapsed = await renderGroup(tools)
    const rows = rowSummaries(collapsed)
    expect(collapsed).toContain(`读取并探索了 ${rows.length} 项`)
    expect(rows).toEqual([expect.stringContaining('已读取'), expect.stringContaining('已搜索')])
    expect(rows[0]).toContain('App.vue')
    expect(collapsed).not.toContain('tool-exploration-attempt')
    expect(collapsed).not.toContain('first segment content')
    expect(collapsed).not.toContain('second segment content')

    const expanded = await renderGroup(tools, new Set([`tool:${first.id}`]))
    expect(rowSummaries(expanded)).toEqual(rows)
    const attempts = expanded.split(/class="tool-exploration-attempt(?: [^"]*)?"/).slice(1)
    expect(attempts).toHaveLength(2)
    expect(attempts[0]).toContain('L1–200')
    expect(attempts[0]).toContain('first segment content')
    expect(attempts[1]).toContain('L540–620')
    expect(attempts[1]).toContain('second segment content')
  })

  it('deduplicates searches only when both pattern and scope match', async () => {
    const tools = [
      search('first', 'setup', 'src'),
      search('different-pattern', 'mounted', 'src'),
      search('different-scope', 'setup', 'tests'),
      { ...search('different-filter', 'setup', 'src'), input: '{"pattern":"setup","path":"src","glob":"*.vue"}' },
      { ...search('duplicate', 'setup', 'src'), input: '{"path":"./src","pattern":"setup"}' }
    ]
    const html = await renderGroup(tools)
    const rows = rowSummaries(html)
    expect(html).toContain(`读取并探索了 ${rows.length} 项`)
    expect(rows.filter((row) => row.includes('已搜索'))).toEqual(rows)
    expect(rows).toEqual([
      expect.stringContaining('setup'), expect.stringContaining('mounted'),
      expect.stringContaining('setup'), expect.stringContaining('setup')
    ])
  })

  it('counts reads on either side of an edit separately', async () => {
    const before = read('before', 'src/App.vue', 1, 2, 'before edit')
    const after = read('after', 'src/App.vue', 1, 2, 'after edit')
    const edit: ToolActivity = { id: 'edit', name: 'edit_file', state: 'done', filePath: 'src/App.vue' }
    const html = await renderGroup([before, edit, after])
    expect(html).toContain('读取并探索了 2 项')
    expect(rowSummaries(html)).toEqual([
      expect.stringContaining('已读取'), expect.stringContaining('已编辑'), expect.stringContaining('已读取')
    ])
  })

  it('keeps identical commands and edits as separate rows in their original order', async () => {
    const command: ToolActivity = {
      id: 'command-first', name: 'exec_command', state: 'done', input: JSON.stringify({ cmd: 'pnpm test' })
    }
    const edit: ToolActivity = { id: 'edit-first', name: 'edit_file', state: 'done', filePath: 'src/App.vue' }
    const html = await renderGroup([command, edit, { ...command, id: 'command-second' }, { ...edit, id: 'edit-second' }])
    expect(rowSummaries(html)).toEqual([
      expect.stringContaining('已运行'), expect.stringContaining('已编辑'),
      expect.stringContaining('已运行'), expect.stringContaining('已编辑')
    ])
  })
})
