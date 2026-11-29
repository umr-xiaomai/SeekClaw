import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import { ReasoningLevel } from '../types'
import ReasoningIntensitySlider from './ReasoningIntensitySlider.vue'

describe('reasoning intensity slider', () => {
  it.each([
    { level: ReasoningLevel.High, hasUltra: true, index: 2, count: 5, ultra: false },
    { level: ReasoningLevel.XHigh, hasUltra: true, index: 3, count: 5, ultra: false },
    { level: ReasoningLevel.XHigh, hasUltra: false, index: 3, count: 4, ultra: false },
    { level: ReasoningLevel.Ultra, hasUltra: true, index: 4, count: 5, ultra: true },
    { level: ReasoningLevel.High, hasUltra: false, index: 0, count: 1, ultra: false }
  ])('renders $level with $count available stops', async ({ ultra, ...props }) => {
    const label = `tier ${props.level}`
    const html = await renderToString(createSSRApp({
      render: () => h(ReasoningIntensitySlider, { ...props, active: true, label })
    }))

    expect(html).toContain(`type="range" min="0" max="${props.count - 1}" step="1" value="${props.index}"`)
    expect(html).toContain(`aria-valuetext="${label}"`)
    expect(html.match(/<i[^>]*\bslider-step-dot\b/g)).toHaveLength(props.count)
    expect(html).not.toContain('slider-current')
    expect(html.includes('slider-stars')).toBe(ultra)
    expect(html.includes('slider-aurora')).toBe(ultra)
    expect(html).not.toContain('slider-burst')
  })
})
