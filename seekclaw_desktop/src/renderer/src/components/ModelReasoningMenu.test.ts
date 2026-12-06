import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import ModelReasoningMenu from './ModelReasoningMenu.vue'
import { effectiveReasoningLevel, normalizeReasoningLevel, ordinaryReasoningOptions, supportedReasoningLevels } from '../model-reasoning'
import { ReasoningLevel } from '../types'

function renderModel(model: string, reasoningLevels?: ReasoningLevel[], reasoningLevel = ReasoningLevel.Max): Promise<string> {
  return renderToString(createSSRApp({
    render: () => h(ModelReasoningMenu, { model, models: [model], reasoningLevel, reasoningLevels })
  }))
}

describe('model reasoning menu labels', () => {
  it.each([
    ['openai/gpt-5.4', 'gpt-5.4'],
    ['openrouter/anthropic/claude-sonnet-4.6', 'anthropic/claude-sonnet-4.6'],
    ['gateway/team/namespace/model-preview', 'team/namespace/model-preview'],
    ['  local/Qwen/Qwen3.5-397B-A17B  ', 'Qwen/Qwen3.5-397B-A17B'],
    ['gpt-5.4', 'gpt-5.4']
  ])('preserves the full model id in %s', async (reference, modelId) => {
    const html = await renderModel(reference, [ReasoningLevel.Max, ReasoningLevel.Ultra])

    expect(html).toContain(`>${modelId}</span>`)
    expect(html).toContain(`模型与强度：${modelId} (最大)`)
    expect(html).toMatch(/class="trigger-reasoning-label"[^>]*>最大<\/span>/)
    expect(html).not.toContain('最大强度 (Max)')
  })

  it('exposes the text-only composer trigger as a closed dialog control', async () => {
    const html = await renderModel('openai/gpt-5.4')
    const trigger = html.match(/<button[^>]*class="model-reasoning-trigger[^>]*>[\s\S]*?<\/button>/)?.[0]

    expect(trigger).toContain('aria-haspopup="dialog"')
    expect(trigger).toContain('aria-expanded="false"')
    expect(trigger).not.toMatch(/<(?:svg|img|i)\b/)
  })

  it.each([
    [ReasoningLevel.XHigh, '极高'],
    [ReasoningLevel.Ultra, 'Ultra']
  ])('uses the picker label for the closed %s trigger', async (level, label) => {
    const html = await renderModel('fixture/team/aurora-pro', [ReasoningLevel.High, ReasoningLevel.XHigh, ReasoningLevel.Ultra], level)

    expect(html).toContain(`模型与强度：team/aurora-pro (${label})`)
    expect(html).toMatch(new RegExp(`class="trigger-reasoning-label"[^>]*>${label}</span>`))
  })

  it('uses an available level when a saved choice is unavailable', async () => {
    const html = await renderModel('gateway/model', [ReasoningLevel.Low, ReasoningLevel.High], ReasoningLevel.Medium)

    expect(html).toMatch(/class="trigger-reasoning-label"[^>]*>低<\/span>/)
  })

  it('shows Auto for an unknown model and keeps Ultra selectable', async () => {
    const html = await renderModel('gateway/team/vision-model')
    expect(html).toContain('模型与强度：team/vision-model (自动)')
    expect(supportedReasoningLevels()).toEqual([ReasoningLevel.Auto, ReasoningLevel.Ultra])
    const ultra = await renderModel('gateway/team/vision-model', undefined, ReasoningLevel.Ultra)
    expect(ultra).toContain('模型与强度：team/vision-model (Ultra)')
  })

  it('hides the old off level and falls back to medium for an obsolete selection', async () => {
    const levels = [ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.Max, ReasoningLevel.Ultra]
    expect(supportedReasoningLevels({ source: 'catalog', ordinaryLevels: levels.slice(0, -1), selectionLevels: levels })).toEqual(levels.slice(1))
    expect(ordinaryReasoningOptions.map(option => option.value)).not.toContain(ReasoningLevel.None)
    expect(normalizeReasoningLevel('unknown-level')).toBe(ReasoningLevel.Medium)
    expect(normalizeReasoningLevel(' AUTO ')).toBe(ReasoningLevel.Auto)
    expect(effectiveReasoningLevel(ReasoningLevel.High, levels)).toBe(ReasoningLevel.Medium)
    const html = await renderModel('gateway/model', levels, ReasoningLevel.None)
    expect(html).toMatch(/class="trigger-reasoning-label"[^>]*>中<\/span>/)
    expect(html).not.toContain('关闭')
  })

  it('keeps the unconfigured-model fallback', async () => {
    const html = await renderModel('')

    expect(html).toContain('>未配置模型</span>')
    expect(html).not.toContain('class="trigger-reasoning-label"')
  })
})
