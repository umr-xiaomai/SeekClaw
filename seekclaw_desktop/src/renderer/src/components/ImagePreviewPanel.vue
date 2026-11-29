<script setup lang="ts">
import { Image } from '@lucide/vue'
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { DEFAULT_IMAGE_PREVIEW_WIDTH, MAX_IMAGE_PREVIEW_WIDTH, MIN_IMAGE_PREVIEW_WIDTH } from '../image-preview'
import WorkspaceImageViewer from './WorkspaceImageViewer.vue'
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'

const props = defineProps<{ src: string; name: string; width: number }>()
const emit = defineEmits<{ close: []; resize: [width: number] }>()
const panel = ref<InstanceType<typeof WorkspaceSidePanel> | null>(null)
const closeLabel = '关闭图片预览 (Esc)'

function startResize(event: PointerEvent): void {
  if (event.button !== 0 || !panel.value?.element) return
  event.preventDefault()
  const handle = event.currentTarget as HTMLElement
  const startX = event.clientX
  const startWidth = panel.value.element.getBoundingClientRect().width
  const maxWidth = Math.min(MAX_IMAGE_PREVIEW_WIDTH, Math.max(MIN_IMAGE_PREVIEW_WIDTH, Math.floor(window.innerWidth * .85)))
  handle.setPointerCapture(event.pointerId)
  const move = (pointer: PointerEvent) => {
    emit('resize', Math.min(maxWidth, Math.max(MIN_IMAGE_PREVIEW_WIDTH, startWidth + startX - pointer.clientX)))
  }
  handle.addEventListener('pointermove', move)
  handle.addEventListener('lostpointercapture', () => handle.removeEventListener('pointermove', move), { once: true })
}

function onEscape(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || event.defaultPrevented || !panel.value?.element?.getClientRects().length) return
  if ([...document.querySelectorAll('dialog:modal, [aria-modal="true"]')].some(el => el.getClientRects().length > 0)) return
  event.preventDefault()
  emit('close')
}

function focus(): void {
  panel.value?.element?.querySelector<HTMLButtonElement>('.workspace-side-panel-dismiss')?.focus({ preventScroll: true })
}

defineExpose({ focus })
onMounted(() => document.addEventListener('keydown', onEscape))
onBeforeUnmount(() => document.removeEventListener('keydown', onEscape))
</script>

<template>
  <WorkspaceSidePanel ref="panel" class="image-preview-panel" :style="{ '--workspace-panel-width': `${props.width}px` }"
    aria-label="图片预览" :close-label="closeLabel" resize-label="调整图片预览宽度"
    @close="emit('close')" @resize-start="startResize" @resize-reset="emit('resize', DEFAULT_IMAGE_PREVIEW_WIDTH)">
    <template #header>
      <Image :size="16" class="image-preview-icon" aria-hidden="true" />
      <h2 :title="name">{{ name }}</h2>
    </template>
    <WorkspaceImageViewer :src="src" :name="name" />
  </WorkspaceSidePanel>
</template>

<style scoped>
.image-preview-icon { flex: none; color: var(--text-secondary); }
</style>
