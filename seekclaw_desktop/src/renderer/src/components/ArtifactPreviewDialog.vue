<script setup lang="ts">
import { useWorkspaceDockResize, type DockResizePhase } from '../workspace-dock-resize'
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'
import { Code2, LoaderCircle, Monitor, RefreshCw, Smartphone } from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { ArtifactWidget } from '../types'
import { previewDocument } from '../conversation-widgets'
import '../conversation-widgets.css'

const ARTIFACT_PANEL_WIDTH_STORAGE_KEY = 'seekclaw-artifact-panel-width-v1'
const DEFAULT_PANEL_WIDTH = 560
const MIN_PANEL_WIDTH = 320
const MAX_PANEL_WIDTH = 1400

function loadStoredPanelWidth(): number {
  if (typeof localStorage === 'undefined') return DEFAULT_PANEL_WIDTH
  try {
    const raw = localStorage.getItem(ARTIFACT_PANEL_WIDTH_STORAGE_KEY)
    if (!raw) return DEFAULT_PANEL_WIDTH
    const val = Number(raw)
    if (Number.isFinite(val) && val >= MIN_PANEL_WIDTH && val <= MAX_PANEL_WIDTH) {
      return val
    }
    return DEFAULT_PANEL_WIDTH
  } catch {
    return DEFAULT_PANEL_WIDTH
  }
}

const props = withDefaults(defineProps<{
  open?: boolean
  artifact: ArtifactWidget
  sessionId: string
  workspace?: string
  width?: number
}>(), {
  open: true
})
const emit = defineEmits<{ close: []; resize: [width: number, phase?: DockResizePhase] }>()
const filename = computed(() => props.artifact.path.split(/[\\/]/).pop() || props.artifact.path)

const panelShell = ref<InstanceType<typeof WorkspaceSidePanel> | null>(null)
const panelRef = computed(() => panelShell.value?.element)
const html = ref<string | null>(null)
const error = ref('')
const loading = ref(false)
const mobile = ref(false)
const frameVersion = ref(0)
const panelWidth = ref(props.width ?? loadStoredPanelWidth())
const standaloneResizeWidth = ref<number | null>(null)
const effectivePanelWidth = computed(() => props.width ?? standaloneResizeWidth.value ?? panelWidth.value)
const previewHtml = computed(() => html.value === null ? undefined : previewDocument(html.value))

let generation = 0
let disposed = false
async function load(): Promise<void> {
  const version = ++generation
  loading.value = true
  error.value = ''
  try {
    const response = await window.seekclaw.daemon.request('artifact.read', {
      widgetId: props.artifact.id,
      sessionId: props.sessionId,
      workspace: props.workspace,
      global: !props.workspace
    })
    const result = JSON.parse(response.data) as { html: string }
    if (typeof result.html !== 'string') throw new Error('预览内容无效')
    if (!disposed && version === generation) {
      html.value = result.html
      frameVersion.value++
    }
  } catch (reason) {
    if (!disposed && version === generation) {
      error.value = reason instanceof Error ? reason.message : String(reason)
    }
  } finally {
    if (!disposed && version === generation) {
      loading.value = false
    }
  }
}

function savePanelWidth(width: number): void {
  panelWidth.value = width
  if (typeof localStorage !== 'undefined') {
    try {
      localStorage.setItem(ARTIFACT_PANEL_WIDTH_STORAGE_KEY, String(width))
    } catch { /* ignore */ }
  }
}

const { resizing, startResize, resetPanelWidth, cancel: cancelResize } = useWorkspaceDockResize({
  element: () => panelRef.value,
  defaultWidth: DEFAULT_PANEL_WIDTH,
  closeBelow: MIN_PANEL_WIDTH - 40,
  close: () => emit('close'),
  resize(width, phase) {
    if (props.width !== undefined) {
      emit('resize', width, phase)
      return
    }
    if (phase === 'cancel') {
      standaloneResizeWidth.value = null
      return
    }
    const limit = Math.max(MIN_PANEL_WIDTH, Math.floor(window.innerWidth * 0.85))
    const clamped = Math.min(MAX_PANEL_WIDTH, limit, Math.max(MIN_PANEL_WIDTH, width))
    if (phase === 'preview') standaloneResizeWidth.value = clamped
    else {
      savePanelWidth(clamped)
      standaloneResizeWidth.value = null
      emit('resize', clamped)
    }
  }
})

function handleKeydown(event: KeyboardEvent): void {
  if (event.key === 'Escape' && !event.defaultPrevented && panelRef.value?.getClientRects().length && props.open) {
    emit('close')
  }
}

watch([() => props.open, () => props.artifact.id, () => props.sessionId, () => props.workspace], ([open]) => {
  if (open) void load()
  else {
    generation++
    cancelResize()
  }
})

onMounted(() => {
  window.addEventListener('keydown', handleKeydown)
  if (props.open) void load()
})

onBeforeUnmount(() => {
  disposed = true
  generation++
  window.removeEventListener('keydown', handleKeydown)
})
</script>

<template>
  <Transition name="side-panel">
    <WorkspaceSidePanel
      v-if="open"
      ref="panelShell"
      class="artifact-preview-panel"
      :class="{ 'is-resizing': resizing }"
      :style="{ '--artifact-panel-width': `${effectivePanelWidth}px` }"
      :aria-label="`预览 ${artifact.title}`"
      close-label="关闭产物预览 (Esc)"
      resize-label="调整预览面板宽度"
      @close="emit('close')"
      @resize-start="startResize"
      @resize-reset="resetPanelWidth"
    >
      <template #header>
        <div class="artifact-preview-title">
          <span class="artifact-title-badge">
            <Code2 :size="15" />
            <strong :title="artifact.path">{{ filename }}</strong>
          </span>
          <small v-if="artifact.title !== filename" :title="artifact.title">{{ artifact.title }}</small>
        </div>
      </template>
      <template #actions>
          <div class="artifact-viewport-control" role="group" aria-label="预览宽度">
            <button type="button" :aria-pressed="!mobile" title="桌面宽度" aria-label="桌面宽度" @click="mobile = false">
              <Monitor :size="14" />
            </button>
            <button type="button" :aria-pressed="mobile" title="手机宽度 (390px)" aria-label="手机宽度" @click="mobile = true">
              <Smartphone :size="14" />
            </button>
          </div>
          <button type="button" class="icon-button-mini" :disabled="loading" title="重新读取文件" aria-label="重新读取文件" @click="load">
            <RefreshCw :size="14" :class="{ spin: loading }" />
          </button>
      </template>
      <div class="artifact-preview-canvas" :class="{ mobile }" :aria-busy="loading">
        <div v-if="loading" class="artifact-preview-state" role="status">
          <LoaderCircle :size="22" class="spin" />
          <p>正在加载预览…</p>
        </div>
        <div v-else-if="error" class="artifact-preview-state" role="alert">
          <Code2 :size="26" />
          <strong>暂时无法预览</strong>
          <p>{{ error }}</p>
          <button type="button" class="widget-button" @click="load">重新加载</button>
        </div>
        <iframe
          v-else-if="previewHtml"
          :key="frameVersion"
          :srcdoc="previewHtml"
          :title="artifact.title"
          sandbox="allow-scripts"
          referrerpolicy="no-referrer"
        />
      </div>
    </WorkspaceSidePanel>
  </Transition>
</template>
