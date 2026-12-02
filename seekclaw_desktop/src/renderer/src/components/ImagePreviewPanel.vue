<script setup lang="ts">
import { useWorkspaceDockResize, type DockResizePhase } from '../workspace-dock-resize'
import { Image } from '@lucide/vue'
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { DEFAULT_IMAGE_PREVIEW_WIDTH } from '../image-preview'
import WorkspaceImageViewer from './WorkspaceImageViewer.vue'
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'

const props = defineProps<{ src: string; name: string; width: number }>()
const emit = defineEmits<{ close: []; resize: [width: number, phase?: DockResizePhase] }>()
const panel = ref<InstanceType<typeof WorkspaceSidePanel> | null>(null)
const closeLabel = '关闭图片预览 (Esc)'

const { startResize, resetPanelWidth } = useWorkspaceDockResize({
  element: () => panel.value?.element,
  defaultWidth: DEFAULT_IMAGE_PREVIEW_WIDTH,
  resize: (width, phase) => emit('resize', width, phase)
})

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
    @close="emit('close')" @resize-start="startResize" @resize-reset="resetPanelWidth">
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
