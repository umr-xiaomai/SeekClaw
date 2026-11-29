<script setup lang="ts">
import { ImageOff, Maximize, Minus, Plus } from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'

const props = defineProps<{ src: string; name: string; detail?: string }>()
const viewport = ref<HTMLElement | null>(null)
const viewportSize = ref({ width: 0, height: 0 })
const imageSize = ref({ width: 0, height: 0 })
const failed = ref(false)
const zoom = ref(1)
const fit = ref(true)
const minZoom = 0.05
const maxZoom = 8
const padding = 12
const loaded = computed(() => imageSize.value.width > 0 && imageSize.value.height > 0)
const fitZoom = computed(() => Math.min(
  1,
  Math.max(1, viewportSize.value.width - 2 * padding) / imageSize.value.width,
  Math.max(1, viewportSize.value.height - 2 * padding) / imageSize.value.height
))
const scale = computed(() => loaded.value ? (fit.value ? fitZoom.value : zoom.value) : 1)
const imageStyle = computed(() => loaded.value ? {
  width: `${Math.max(1, Math.floor(imageSize.value.width * scale.value))}px`,
  height: `${Math.max(1, Math.floor(imageSize.value.height * scale.value))}px`
} : undefined)
let observer: ResizeObserver | undefined

function measureViewport(): void {
  if (viewport.value) viewportSize.value = { width: viewport.value.clientWidth, height: viewport.value.clientHeight }
}

function onLoad(event: Event): void {
  const image = event.currentTarget as HTMLImageElement
  imageSize.value = { width: image.naturalWidth, height: image.naturalHeight }
  measureViewport()
}

function setZoom(value: number): void {
  fit.value = false
  zoom.value = Math.max(Math.min(minZoom, fitZoom.value), Math.min(maxZoom, value))
}

watch(() => props.src, () => {
  imageSize.value = { width: 0, height: 0 }
  fit.value = true
  failed.value = false
})

onMounted(() => {
  measureViewport()
  if (viewport.value && typeof ResizeObserver !== 'undefined') {
    observer = new ResizeObserver(measureViewport)
    observer.observe(viewport.value)
  }
})
onBeforeUnmount(() => observer?.disconnect())
</script>

<template>
  <div class="workspace-image-viewer">
    <div class="workspace-image-toolbar" :title="name">
      <span v-if="loaded || detail" class="workspace-image-meta">
        <template v-if="loaded">{{ imageSize.width }} × {{ imageSize.height }}</template>
        <template v-if="loaded && detail"> · </template>{{ detail }}
      </span>
      <div class="workspace-image-actions" role="group" aria-label="图片缩放">
        <button type="button" title="适应面板" aria-label="适应面板" :aria-pressed="fit" :disabled="!loaded" @click="fit = true">
          <Maximize :size="14" aria-hidden="true" />
        </button>
        <button type="button" title="缩小" aria-label="缩小" :disabled="!loaded || scale <= Math.min(minZoom, fitZoom)" @click="setZoom(scale / 1.25)">
          <Minus :size="14" aria-hidden="true" />
        </button>
        <button type="button" class="workspace-image-scale" title="实际大小" aria-label="实际大小" :disabled="!loaded" @click="setZoom(1)">
          {{ loaded ? Math.max(1, Math.round(scale * 100)) + '%' : '–' }}
        </button>
        <button type="button" title="放大" aria-label="放大" :disabled="!loaded || scale >= maxZoom" @click="setZoom(scale * 1.25)">
          <Plus :size="14" aria-hidden="true" />
        </button>
      </div>
    </div>
    <div ref="viewport" class="workspace-image-viewport" role="region" :aria-label="name" tabindex="0">
      <div class="workspace-image-stage">
        <div v-if="failed" class="workspace-image-error" role="status">
          <ImageOff :size="20" aria-hidden="true" />无法显示图片
        </div>
        <img v-else :key="src" :src="src" :alt="name" :style="imageStyle" draggable="false" @load="onLoad" @error="failed = true">
      </div>
    </div>
  </div>
</template>

<style scoped>
.workspace-image-viewer {
  display: flex;
  flex: 1 1 0;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  background: var(--workspace-dock, var(--surface));
}
.workspace-image-toolbar {
  display: flex;
  flex: none;
  flex-wrap: wrap;
  align-items: center;
  justify-content: flex-end;
  gap: 2px 8px;
  padding: 4px 8px 4px 12px;
  border-bottom: 1px solid var(--workspace-divider, var(--border));
  color: var(--text-muted);
  font-size: 12px;
}
.workspace-image-meta { margin-inline-end: auto; }
.workspace-image-actions { display: flex; align-items: center; gap: 2px; }
.workspace-image-actions button {
  display: grid;
  place-items: center;
  min-width: 25px;
  height: 25px;
  padding: 0 4px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--text-secondary);
}
.workspace-image-actions button:hover:not(:disabled),
.workspace-image-actions button[aria-pressed='true'] { color: var(--text); background: var(--surface-hover); }
.workspace-image-actions button:disabled { opacity: .45; }
.workspace-image-actions .workspace-image-scale { min-width: 42px; font-variant-numeric: tabular-nums; }
.workspace-image-viewport {
  flex: 1;
  min-height: 0;
  overflow: auto;
  overscroll-behavior: contain;
}
.workspace-image-viewport:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
.workspace-image-stage {
  display: grid;
  place-items: center;
  width: max-content;
  min-width: 100%;
  min-height: 100%;
  padding: 12px;
}
.workspace-image-stage img { display: block; max-width: none; }
.workspace-image-stage img:not([style]) { visibility: hidden; width: 0; height: 0; }
.workspace-image-error { display: grid; justify-items: center; gap: 8px; color: var(--text-muted); }
</style>
