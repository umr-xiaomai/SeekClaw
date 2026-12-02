<script setup lang="ts">
import { onBeforeUnmount, ref } from 'vue'

const props = withDefaults(
  defineProps<{
    embedded?: boolean
    storageKey?: string
    defaultWidth?: number
    minWidth?: number
    maxWidth?: number
    canCollapse?: boolean
    collapseThreshold?: number
    ariaLabel?: string
  }>(),
  {
    storageKey: '',
    defaultWidth: 260,
    minWidth: 200,
    maxWidth: 500,
    canCollapse: false,
    collapseThreshold: 160,
    ariaLabel: '侧边栏导航'
  }
)

const emit = defineEmits<{
  resize: [width: number]
  collapse: []
}>()

function readStoredWidth(): number | null {
  if (!props.storageKey) return null
  try {
    const raw = localStorage.getItem(props.storageKey)
    if (!raw) return null
    const val = Number.parseInt(raw, 10)
    if (Number.isFinite(val) && val >= props.minWidth && val <= 800) {
      return val
    }
  } catch {
    // ignore
  }
  return null
}

function persistWidth(w: number): void {
  if (!props.storageKey) return
  try {
    localStorage.setItem(props.storageKey, String(w))
  } catch {
    // ignore
  }
}

const currentWidth = ref<number>(readStoredWidth() ?? props.defaultWidth)
const sidebar = ref<HTMLElement | null>(null)
const resizing = ref(false)
let resizeStartX = 0
let resizeStartWidth = 0

function stopResize(): void {
  if (!resizing.value) return
  resizing.value = false
  window.removeEventListener('pointermove', handleResize)
  window.removeEventListener('pointerup', stopResize)
  window.removeEventListener('pointercancel', stopResize)
  document.body.classList.remove('is-resizing-sidebar')
}

function handleResize(event: PointerEvent): void {
  if (!resizing.value) return
  const delta = event.clientX - resizeStartX
  const nextWidth = resizeStartWidth + delta

  if (props.canCollapse && nextWidth < props.collapseThreshold) {
    stopResize()
    emit('collapse')
    return
  }

  setWidth(nextWidth)
}

function setWidth(width: number): void {
  const effectiveMax = Math.min(
    props.maxWidth,
    Math.max(props.minWidth, Math.floor(window.innerWidth * 0.55))
  )
  const clamped = Math.min(effectiveMax, Math.max(props.minWidth, Math.round(width)))
  currentWidth.value = clamped
  persistWidth(clamped)
  emit('resize', clamped)
}

function startResize(event: PointerEvent): void {
  if (event.button !== 0) return
  event.preventDefault()
  resizing.value = true
  resizeStartX = event.clientX
  resizeStartWidth = sidebar.value?.offsetWidth ?? currentWidth.value
  document.body.classList.add('is-resizing-sidebar')
  window.addEventListener('pointermove', handleResize)
  window.addEventListener('pointerup', stopResize)
  window.addEventListener('pointercancel', stopResize)
}

function resizeFromKeyboard(event: KeyboardEvent): void {
  if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return
  event.preventDefault()
  const width = sidebar.value?.offsetWidth ?? currentWidth.value
  setWidth(width + (event.key === 'ArrowLeft' ? -12 : 12))
}

function resetWidth(): void {
  currentWidth.value = props.defaultWidth
  persistWidth(props.defaultWidth)
  emit('resize', props.defaultWidth)
}

onBeforeUnmount(() => {
  stopResize()
})
</script>

<template>
  <div v-if="embedded" class="two-pane-embedded">
    <slot name="embedded-controls" />
    <slot />
  </div>
  <div v-else class="two-pane-layout" :class="{ 'two-pane-layout--with-chrome': $slots.heading }">
    <aside ref="sidebar" class="two-pane-sidebar" :style="{ width: `${currentWidth}px` }" :aria-label="ariaLabel">
      <div v-if="$slots.back" class="workspace-page-back">
        <slot name="back" />
      </div>

      <div class="two-pane-sidebar-content">
        <slot name="sidebar" />
      </div>

      <div class="sidebar-resize-handle" role="separator" tabindex="0" aria-orientation="vertical"
        :aria-label="`${ariaLabel}宽度`" :aria-valuenow="currentWidth" :aria-valuemin="minWidth" :aria-valuemax="maxWidth"
        :title="canCollapse ? '拖拽调节宽度，拖至最小时隐藏，双击重置' : '拖拽调节宽度，双击重置'" @keydown="resizeFromKeyboard"
        @pointerdown="startResize" @dblclick="resetWidth" />
    </aside>

    <main class="two-pane-content">
      <header v-if="$slots.heading" class="workspace-page-heading">
        <slot name="heading" />
        <div class="workspace-chrome-drag" aria-hidden="true" />
      </header>
      <slot />
    </main>
  </div>
</template>

<style scoped>
.two-pane-embedded {
  display: flex;
  flex: 1 1 auto;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  overflow: hidden;
}

.two-pane-layout {
  container: workbench-layout / inline-size;
  display: flex;
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 0;
  overflow: hidden;
  background: transparent;
}

.two-pane-sidebar {
  position: relative;
  flex: 0 0 auto;
  height: 100%;
  min-height: 0;
  display: flex;
  flex-direction: column;
  background: var(--sidebar-panel);
  border-top: 1px solid var(--border);
  border-left: 1px solid var(--border);
  border-top-left-radius: var(--radius-dialog, 16px);
  border-right: 1px solid var(--border);
  box-sizing: border-box;
  overflow: hidden;
  user-select: none;
}

.two-pane-sidebar-content {
  flex: 1 1 auto;
  min-height: 0;
  min-width: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.sidebar-resize-handle {
  position: absolute;
  z-index: 25;
  top: 0;
  bottom: 0;
  right: 0;
  width: 7px;
  cursor: col-resize;
  user-select: none;
  touch-action: none;
}

.sidebar-resize-handle::after {
  content: "";
  position: absolute;
  top: 0;
  bottom: 0;
  right: 0;
  width: 2px;
  background: var(--accent);
  opacity: 0;
  transition: opacity 140ms ease;
}

.sidebar-resize-handle:hover::after,
.sidebar-resize-handle:focus-visible::after {
  opacity: 1;
}

:global(body.is-resizing-sidebar) .sidebar-resize-handle::after {
  opacity: 1;
}

.two-pane-content {
  container: workbench-content / inline-size;
  position: relative;
  flex: 1 1 auto;
  min-width: 0;
  min-height: 0;
  height: 100%;
  display: flex;
  flex-direction: column;
  background: var(--surface);
  border-top: 1px solid var(--border);
  border-top-left-radius: 0;
  border-left: none;
  box-sizing: border-box;
  overflow: hidden;
}

/* Constrain only the rendered navigation width; the user's stored width is preserved. */
@container workbench-layout (max-width: 760px) {
  .two-pane-sidebar {
    max-width: min(220px, 34cqw);
  }
}

@container workbench-layout (max-width: 580px) {
  .two-pane-sidebar {
    max-width: min(180px, 34cqw);
  }
}
</style>
