<script setup lang="ts">
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'
import { ArrowUpRight, Globe2 } from '@lucide/vue'
import { computed, ref } from 'vue'
import { browserResultFromTool } from '../browser-result'
import type { ToolActivity } from '../types'

const DEFAULT_WIDTH = 520
const MIN_WIDTH = 320
const MAX_WIDTH = 1400
const props = withDefaults(defineProps<{ tool: ToolActivity; width?: number; liveAvailable?: boolean }>(), {
  width: DEFAULT_WIDTH,
  liveAvailable: false
})
const emit = defineEmits<{ close: []; openLive: []; resize: [width: number] }>()
const result = computed(() => browserResultFromTool(props.tool))
const title = computed(() => result.value.title || '浏览器结果')
const panelShell = ref<InstanceType<typeof WorkspaceSidePanel> | null>(null)
const panel = computed(() => panelShell.value?.element)

function startResize(event: PointerEvent): void {
  if (event.button !== 0 || !panel.value) return
  event.preventDefault()
  const handle = event.currentTarget as HTMLElement
  const startX = event.clientX
  const startWidth = panel.value.getBoundingClientRect().width
  const maxWidth = Math.min(MAX_WIDTH, Math.max(MIN_WIDTH, Math.floor(window.innerWidth * .85)))
  handle.setPointerCapture(event.pointerId)
  const move = (pointer: PointerEvent) => {
    const width = Math.min(maxWidth, Math.max(MIN_WIDTH, startWidth + startX - pointer.clientX))
    emit('resize', width)
  }
  const stop = () => {
    handle.removeEventListener('pointermove', move)
  }
  handle.addEventListener('pointermove', move)
  handle.addEventListener('lostpointercapture', stop, { once: true })
}
</script>

<template>
  <WorkspaceSidePanel ref="panelShell" class="browser-result-panel" :style="{ '--workspace-panel-width': `${width}px` }"
    aria-label="浏览器结果" close-label="关闭浏览器结果" resize-label="调整浏览器结果宽度"
    @close="emit('close')" @keydown.esc.stop="emit('close')" @resize-start="startResize" @resize-reset="emit('resize', DEFAULT_WIDTH)">
    <template #header>
      <Globe2 :size="16" class="browser-result-icon" aria-hidden="true" />
      <h2 :title="title">{{ title }}</h2>
    </template>
    <template v-if="liveAvailable" #actions>
      <button type="button" class="browser-result-live" @click="emit('openLive')">
        <ArrowUpRight :size="14" aria-hidden="true" />会话浏览器
      </button>
    </template>
    <div class="browser-result-content">
      <p v-if="result.url" class="browser-result-url">{{ result.url }}</p>
      <section v-if="result.text" aria-label="页面文字">
        <h3>页面文字</h3>
        <p class="browser-result-text">{{ result.text }}</p>
      </section>
      <details v-if="result.elements.length" class="browser-result-elements">
        <summary>页面元素（{{ result.elements.length }}）</summary>
        <ul>
          <li v-for="(element, index) in result.elements" :key="index">{{ element }}</li>
        </ul>
      </details>
      <pre v-if="result.fallback" class="browser-result-text">{{ result.fallback }}</pre>
      <p v-else-if="!result.text && !result.elements.length" class="browser-result-empty">此调用没有记录页面文字。</p>
    </div>
  </WorkspaceSidePanel>
</template>

<style scoped>
.browser-result-icon { flex: none; color: var(--text-muted); }
.browser-result-live { display: inline-flex; align-items: center; gap: 4px; padding: 5px 7px; border-radius: 6px; background: transparent; color: var(--text-secondary); font-size: 12px; cursor: pointer; }
.browser-result-live:hover { background: var(--surface-hover); color: var(--text); }
.browser-result-content { display: grid; align-content: start; gap: 13px; min-height: 0; overflow: auto; padding: 16px; overscroll-behavior: contain; }
.browser-result-content :is(p, h3, pre, ul) { margin: 0; overflow-wrap: anywhere; }
.browser-result-content h3 { margin-bottom: 6px; font-size: 13px; font-weight: 600; }
.browser-result-url, .browser-result-empty { color: var(--text-muted); font-size: 12px; }
.browser-result-text { color: var(--text-secondary); font-family: inherit; font-size: 13px; line-height: 1.65; white-space: pre-wrap; }
.browser-result-elements { color: var(--text-secondary); font-size: 12px; }
.browser-result-elements > summary { width: fit-content; cursor: pointer; }
.browser-result-elements ul { padding: 7px 0 0; list-style: none; font-size: 11px; line-height: 1.6; }
.browser-result-panel :is(button, summary):focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
</style>
