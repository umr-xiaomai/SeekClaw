<script setup lang="ts">
import { useWorkspaceDockResize, type DockResizePhase } from '../workspace-dock-resize'
import { browserOverlayMoves, browserOverlayOccludes, browserOverlaySurfaces } from '../browser-overlay'
import { appOverlayAttribute } from '../app-overlay'
import BrowserTabIcon from './BrowserTabIcon.vue'
import ContextMenu from './ContextMenu.vue'
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'
import type { ContextMenuAnchor, ContextMenuEntry } from './context-menu'
import { ChevronLeft, ChevronRight, CircleAlert, ExternalLink, Globe2, Maximize2, Minimize2, Plus, RotateCw, Send, X } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import type { BrowserCommand, BrowserOverlayPreview, BrowserPanelLayout, ConversationBrowserApi, ConversationBrowserState } from '../../../shared/browser'
import type { RemoteBrowserFrame, RemoteBrowserInput } from '../../../shared/web-server'

const props = withDefaults(defineProps<{
  state: ConversationBrowserState
  width?: number
  suspended?: boolean
  approval?: { overlayPreview?: BrowserOverlayPreview } | null
  expanded?: boolean
  conversationRunning?: boolean
  standalone?: boolean
  browser?: Pick<ConversationBrowserApi, 'command' | 'layout' | 'overlay' | 'subscribeStream' | 'sendRemoteInput' | 'captureOverlayFrame'>
  openLink?: (url: string) => Promise<unknown>
}>(), {
  width: 520,
  suspended: false,
  expanded: false
})
const emit = defineEmits<{
  close: []
  toggleExpand: []
  changed: [state: ConversationBrowserState]
  resize: [width: number, phase?: DockResizePhase]
}>()

const MIN_PANEL_WIDTH = 320
const DEFAULT_PANEL_WIDTH = 520

const panelShell = ref<InstanceType<typeof WorkspaceSidePanel> | null>(null)
const panelRef = computed(() => panelShell.value?.element)
const tabStrip = ref<HTMLElement | null>(null)
const tabMenuKey = ref<string | null>(null)
const tabMenuAnchor = shallowRef<ContextMenuAnchor>({ x: 0, y: 0 })
const viewport = ref<HTMLElement | null>(null)
const remoteCanvas = ref<HTMLCanvasElement | null>(null)
const browser = props.browser ?? window.seekclaw.browser
const openLink = props.openLink ?? window.seekclaw?.openLink
const isRemoteStream = computed(() => Boolean(browser.subscribeStream))
const remoteTextDraft = ref('')
const address = ref('')
const error = ref('')
const frameSize = ref({ width: 520, height: 680 })
let stopRemoteStream: (() => void) | null = null
let streamResizeTimer: number | null = null
let lastStreamKey = ''
const tab = computed(() => props.state.tabs.find(tab => tab.id === props.state.activeTabId))
const showAgentTabIcon = computed(() => props.conversationRunning || props.state.conversationRunning === true)
const expandLabel = computed(() => props.expanded ? '还原浏览器分栏' : '放大会话浏览器')
const externalUrl = computed(() => tab.value && /^https?:\/\//i.test(tab.value.url) ? tab.value.url : '')
const activeError = computed(() => tab.value?.error || error.value || '')
const overlayFrame = ref<{ source: string | null } | null>(null)
let pendingOverlayCapture: AbortController | undefined
let restoringOverlay: symbol | undefined

function cancelOverlayCapture(): boolean {
  if (!pendingOverlayCapture) return false
  pendingOverlayCapture.abort()
  pendingOverlayCapture = undefined
  return true
}

async function captureOverlayFrame(scope: string, tabId: string, capture: AbortController): Promise<void> {
  const signal = AbortSignal.any([capture.signal, AbortSignal.timeout(200)])
  const decodeFrame = async (): Promise<string | null> => {
    const source = await browser.captureOverlayFrame?.(scope, tabId)
    if (!source || signal.aborted) return null
    const image = new Image()
    image.src = source
    await image.decode()
    return source
  }
  const source = await Promise.race([
    decodeFrame().catch(() => null),
    new Promise<null>(resolve => signal.addEventListener('abort', () => resolve(null), { once: true }))
  ])
  if (pendingOverlayCapture !== capture) return
  pendingOverlayCapture = undefined
  overlayFrame.value = { source }
  await nextTick()
  updateLayout()
}

function discardOverlayImage(event: Event): void {
  const image = event.currentTarget as HTMLImageElement
  if (overlayFrame.value?.source === image.getAttribute('src')) overlayFrame.value = { source: null }
}

const panelStyle = computed(() => ({
  '--browser-panel-width': `${props.width}px`
}))
const parsedError = computed(() => {
  const raw = activeError.value
  const stripped = raw
    .replace(/^Error invoking remote method '[^']+':\s*/i, '')
    .replace(/^Error:\s*/i, '')
    .trim()
  const codeMatch = stripped.match(/\b(ERR_[A-Z0-9_]+)\b/)
  const code = codeMatch?.[1]

  if (code === 'ERR_NAME_NOT_RESOLVED') {
    return {
      title: '无法访问此网站',
      description: '找不到服务器 IP 地址，请检查域名拼写是否正确或网络连接是否正常。',
      code
    }
  }
  if (code === 'ERR_CONNECTION_REFUSED') {
    return {
      title: '连接被拒绝',
      description: '目标服务器拒绝了连接请求，请确认对应服务已启动并监听端口。',
      code
    }
  }
  if (code === 'ERR_CONNECTION_TIMED_OUT' || code === 'ERR_TIMED_OUT') {
    return {
      title: '连接超时',
      description: '服务器响应时间过长，请检查网络状况或稍后重试。',
      code
    }
  }
  if (code === 'ERR_INTERNET_DISCONNECTED' || code === 'ERR_NAME_RESOLUTION_FAILED') {
    return {
      title: '未连接到网络',
      description: '当前设备似乎已断开网络连接，请检查网络后重试。',
      code
    }
  }
  if (code === 'ERR_ADDRESS_UNREACHABLE' || code === 'ERR_CONNECTION_RESET' || code === 'ERR_CONNECTION_CLOSED') {
    return {
      title: '无法连接到服务器',
      description: '目标地址当前不可达或连接被中断，请稍后重试。',
      code
    }
  }
  if (code?.startsWith('ERR_CERT_') || code === 'ERR_SSL_PROTOCOL_ERROR') {
    return {
      title: '安全连接失败',
      description: '该站点的 SSL/TLS 证书无效或握手失败，出于安全原因未能建立连接。',
      code
    }
  }
  if (stripped.includes('HTTP(S)') || stripped.includes('Invalid URL')) {
    return {
      title: '网址格式无效',
      description: '请输入有效的 HTTP(S) 网址或本地开发地址（例如 localhost:3000）。',
      code
    }
  }
  return {
    title: '页面加载失败',
    description: stripped || '加载目标页面时发生未知错误，请检查网址后重试。',
    code
  }
})

let resizeObserver: ResizeObserver | undefined
let mutationObserver: MutationObserver | undefined
let sidebarTransition: Animation | undefined
let frame = 0
let disposed = false
let overlayVisible = false
let lastNativeLayout: BrowserPanelLayout | null | undefined
const observedOverlays = new Set<HTMLElement>()
async function command(cmd: BrowserCommand): Promise<void> {
  error.value = ''
  try {
    const nextState = await browser.command(props.state.scope, cmd)
    if (!disposed) emit('changed', nextState)
  } catch (reason) {
    if (!disposed) error.value = reason instanceof Error ? reason.message : String(reason)
  }
}

function openExternally(): void {
  if (externalUrl.value) void openLink?.(externalUrl.value).catch(() => undefined)
}

function hasOtherTabs(itemId: string): boolean {
  return props.state.tabs.some(item => item.id !== itemId)
}

const tabMenuItems = computed<ContextMenuEntry[]>(() => {
  const target = props.state.tabs.find(item => item.id === tabMenuKey.value)
  if (!target) return []
  return [
    { id: 'close-tab', label: '关闭', disabled: props.state.busy },
    { id: 'close-all-tabs', label: '关闭所有标签页', disabled: props.state.busy || props.state.tabs.length === 0 },
    { id: 'close-other-tabs', label: '关闭其他所有标签页', disabled: props.state.busy || !hasOtherTabs(target.id) }
  ]
})

function openTabMenu(itemId: string, event: MouseEvent): void {
  if (props.state.busy) return
  event.preventDefault()
  tabMenuKey.value = itemId
  tabMenuAnchor.value = { x: event.clientX, y: event.clientY }
}

function selectTabMenuAction(id: string): void {
  const targetId = tabMenuKey.value
  tabMenuKey.value = null
  if (!targetId) return
  if (id === 'close-tab') void command({ action: 'close', tab_id: targetId })
  else if (id === 'close-all-tabs') void command({ action: 'close_all' })
  else if (id === 'close-other-tabs') void command({ action: 'close_others', tab_id: targetId })
}

watch(() => props.state.tabs.map(item => item.id).join('\u0000'), () => {
  if (tabMenuKey.value && !props.state.tabs.some(item => item.id === tabMenuKey.value)) tabMenuKey.value = null
})

function revealActiveTab(): void {
  const strip = tabStrip.value
  const active = strip?.querySelector('.browser-tab.active')
  if (!strip || !active) return
  const visible = strip.getBoundingClientRect()
  const selected = active.getBoundingClientRect()
  if (selected.left < visible.left) strip.scrollLeft += selected.left - visible.left
  else if (selected.right > visible.right) strip.scrollLeft += selected.right - visible.right
}

function scrollTabs(event: WheelEvent): void {
  const strip = tabStrip.value
  if (!strip || strip.scrollWidth <= strip.clientWidth || Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return
  strip.scrollLeft += event.deltaY
  event.preventDefault()
}

function navigate(): void {
  const url = address.value.trim()
  if (url) void command({ action: tab.value ? 'navigate' : 'open', url: /^https?:\/\//i.test(url) ? url : `https://${url}` })
}
function retryCurrentPage(): void {
  error.value = ''
  if (address.value.trim()) {
    navigate()
  } else {
    void command({ action: 'reload' })
  }
}
function sendNativeLayout(layout: BrowserPanelLayout | null): void {
  const previous = lastNativeLayout
  if (layout === previous || (layout && previous && layout.scope === previous.scope && layout.visible === previous.visible &&
      layout.bounds.x === previous.bounds.x && layout.bounds.y === previous.bounds.y &&
      layout.bounds.width === previous.bounds.width && layout.bounds.height === previous.bounds.height)) return
  lastNativeLayout = layout
  void browser.layout(layout).catch(() => {
    if (lastNativeLayout === layout) lastNativeLayout = undefined
  })
}

function hideNativeView(): void {
  if (!isRemoteStream.value) sendNativeLayout(null)
}

function toggleExpand(): void {
  hideNativeView()
  emit('toggleExpand')
}

const { resizing, startResize, resetPanelWidth, cancel: cancelResize } = useWorkspaceDockResize({
  element: () => panelRef.value,
  defaultWidth: DEFAULT_PANEL_WIDTH,
  closeBelow: MIN_PANEL_WIDTH - 40,
  close: () => emit('close'),
  canStart: () => !props.expanded && !props.suspended,
  resize(width, phase) {
    emit('resize', width, phase)
    if (isRemoteStream.value) {
      updateLayout()
      return
    }
    void nextTick(() => {
      if (frame) cancelAnimationFrame(frame)
      frame = 0
      syncLayout()
    })
  }
})

function deferNativeLayoutForSidebar(): boolean {
  if (!props.expanded) return false
  // The expanded viewport follows the sidebar edge. An IPC update can only
  // apply after the layout frame, so keep the native view off the moving sidebar.
  const transition = panelRef.value?.closest('.app-body')?.getAnimations().find(
    animation => animation instanceof CSSTransition && animation.transitionProperty === 'grid-template-columns' &&
      animation.playState !== 'finished'
  )
  if (!transition) return false
  if (sidebarTransition !== transition) {
    sidebarTransition = transition
    hideNativeView()
    const resumeLayout = () => {
      if (sidebarTransition !== transition) return
      sidebarTransition = undefined
      updateLayout()
    }
    void transition.finished.then(resumeLayout, resumeLayout)
  }
  return true
}

function deferNativeLayoutForPanelTransition(): boolean {
  const panel = panelRef.value
  if (!panel || ![
    'side-panel-enter-from', 'side-panel-enter-active',
    'side-panel-leave-active', 'side-panel-leave-to'
  ].some(className => panel.classList.contains(className))) return false
  hideNativeView()
  return true
}

function syncLayout(): void {
  if (disposed || props.suspended) return
  if (isRemoteStream.value) {
    syncRemoteStream()
    return
  }
  const rect = viewport.value?.getBoundingClientRect()
  const surfaces = new Set(browserOverlaySurfaces(document))
  for (const surface of observedOverlays) {
    if (surfaces.has(surface)) continue
    resizeObserver?.unobserve(surface)
    observedOverlays.delete(surface)
  }
  let overlay = Boolean(props.approval)
  let moving = false
  for (const surface of surfaces) {
    if (!observedOverlays.has(surface)) {
      observedOverlays.add(surface)
      resizeObserver?.observe(surface)
    }
    if (!overlay && rect) overlay = browserOverlayOccludes(surface, rect)
    if (!moving) moving = browserOverlayMoves(surface)
  }
  if (moving) updateLayout()
  const current = tab.value
  const hasPage = Boolean(current && current.url !== 'about:blank' && !activeError.value && rect && rect.width > 0 && rect.height > 0)
  if (overlay) {
    restoringOverlay = undefined
    if (props.approval) cancelOverlayCapture()
    if (!overlayFrame.value && hasPage && current) {
      if (!props.approval && !overlayVisible && lastNativeLayout?.visible && browser.captureOverlayFrame) {
        if (!pendingOverlayCapture) {
          const capture = new AbortController()
          pendingOverlayCapture = capture
          void captureOverlayFrame(props.state.scope, current.id, capture)
        }
        return
      }
      const preview = props.approval?.overlayPreview
      const matches = preview?.scope === props.state.scope && preview.tabId === current.id && preview.url === current.url
      overlayFrame.value = { source: matches ? preview.source : null }
    }
    if (!overlayVisible) {
      overlayVisible = true
      void browser.overlay(true).catch(() => undefined)
    }
  }
  const captureCancelled = !overlay && cancelOverlayCapture()
  if (deferNativeLayoutForSidebar() || deferNativeLayoutForPanelTransition()) return
  sendNativeLayout(rect ? { scope: props.state.scope,
    bounds: { x: rect.x, y: rect.y, width: rect.width, height: rect.height },
    visible: hasPage && !overlay } : null)
  if (!overlay && !restoringOverlay && (overlayVisible || captureCancelled || overlayFrame.value)) {
    overlayVisible = false
    const restore = Symbol()
    restoringOverlay = restore
    const frameToClear = overlayFrame.value
    void browser.overlay(false).then(() => {
      if (restoringOverlay === restore && overlayFrame.value === frameToClear) overlayFrame.value = null
    }, () => undefined).finally(() => {
      if (restoringOverlay === restore) restoringOverlay = undefined
    })
  }
}

function updateLayout(): void {
  if (disposed || props.suspended || frame) return
  frame = requestAnimationFrame(() => {
    frame = 0
    syncLayout()
  })
}

function drawRemoteFrame(payload: RemoteBrowserFrame): void {
  const canvas = remoteCanvas.value
  if (props.suspended || !canvas || payload.scope !== props.state.scope) return
  frameSize.value = { width: payload.width, height: payload.height }
  const img = new Image()
  img.onload = () => {
    if (disposed || props.suspended || !remoteCanvas.value) return
    if (remoteCanvas.value.width !== img.naturalWidth || remoteCanvas.value.height !== img.naturalHeight) {
      remoteCanvas.value.width = img.naturalWidth
      remoteCanvas.value.height = img.naturalHeight
    }
    const ctx = remoteCanvas.value.getContext('2d')
    if (ctx) {
      ctx.drawImage(img, 0, 0)
    }
  }
  img.src = `data:image/jpeg;base64,${payload.data}`
}

function stopCurrentRemoteStream(): void {
  if (streamResizeTimer !== null) {
    window.clearTimeout(streamResizeTimer)
    streamResizeTimer = null
  }
  if (stopRemoteStream) {
    stopRemoteStream()
    stopRemoteStream = null
  }
  lastStreamKey = ''
}

function syncRemoteStream(): void {
  if (!isRemoteStream.value || !browser.subscribeStream) return
  const rect = viewport.value?.getBoundingClientRect()
  const shouldStream = Boolean(rect?.width && rect.height && tab.value && tab.value.url !== 'about:blank' && !activeError.value)
  if (!shouldStream) {
    stopCurrentRemoteStream()
    return
  }
  const width = Math.max(280, Math.round(rect?.width ?? 0))
  const height = Math.max(220, Math.round(rect?.height ?? 0))
  const key = `${props.state.scope}:${width}x${height}`
  if (stopRemoteStream && key === lastStreamKey) return

  const subscribe = (): void => {
    if (disposed || props.suspended || !browser.subscribeStream) return
    stopCurrentRemoteStream()
    lastStreamKey = key
    stopRemoteStream = browser.subscribeStream(props.state.scope, { width, height }, drawRemoteFrame)
  }

  if (stopRemoteStream) {
    if (streamResizeTimer !== null) window.clearTimeout(streamResizeTimer)
    streamResizeTimer = window.setTimeout(() => {
      streamResizeTimer = null
      subscribe()
    }, 150)
    return
  }

  subscribe()
}

function mapRemoteCoords(clientX: number, clientY: number): { x: number; y: number } | null {
  const canvas = remoteCanvas.value
  if (!canvas) return null
  const rect = canvas.getBoundingClientRect()
  if (rect.width <= 0 || rect.height <= 0) return null
  const scaleX = (frameSize.value.width || rect.width) / rect.width
  const scaleY = (frameSize.value.height || rect.height) / rect.height
  return {
    x: Math.max(0, Math.round((clientX - rect.left) * scaleX)),
    y: Math.max(0, Math.round((clientY - rect.top) * scaleY))
  }
}

function sendRemoteInput(input: RemoteBrowserInput): void {
  void browser.sendRemoteInput?.(props.state.scope, input).catch(() => undefined)
}

function pointerButtonName(button: number): 'left' | 'right' | 'middle' {
  if (button === 2) return 'right'
  if (button === 1) return 'middle'
  return 'left'
}

function onCanvasPointerDown(event: PointerEvent): void {
  remoteCanvas.value?.focus({ preventScroll: true })
  const coords = mapRemoteCoords(event.clientX, event.clientY)
  if (!coords) return
  sendRemoteInput({
    type: 'mousePressed',
    x: coords.x,
    y: coords.y,
    button: pointerButtonName(event.button),
    clickCount: Math.max(1, event.detail || 1)
  })
}

function onCanvasPointerMove(event: PointerEvent): void {
  const coords = mapRemoteCoords(event.clientX, event.clientY)
  if (!coords) return
  sendRemoteInput({
    type: 'mouseMoved',
    x: coords.x,
    y: coords.y,
    button: (event.buttons & 1) ? 'left' : (event.buttons & 2) ? 'right' : 'none'
  })
}

function onCanvasPointerUp(event: PointerEvent): void {
  const coords = mapRemoteCoords(event.clientX, event.clientY)
  if (!coords) return
  sendRemoteInput({
    type: 'mouseReleased',
    x: coords.x,
    y: coords.y,
    button: pointerButtonName(event.button),
    clickCount: 1
  })
}

function onCanvasWheel(event: WheelEvent): void {
  const coords = mapRemoteCoords(event.clientX, event.clientY)
  if (!coords) return
  sendRemoteInput({
    type: 'mouseWheel',
    x: coords.x,
    y: coords.y,
    deltaX: Math.round(event.deltaX),
    deltaY: Math.round(event.deltaY)
  })
}

function onCanvasKeyDown(event: KeyboardEvent): void {
  if (event.isComposing) return
  const modifiers = (event.altKey ? 1 : 0) | (event.ctrlKey ? 2 : 0) | (event.metaKey ? 4 : 0) | (event.shiftKey ? 8 : 0)
  const text = event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey
    ? event.key
    : event.key === 'Enter'
      ? '\r'
      : undefined
  if (['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Backspace', 'Tab', ' ', 'Enter'].includes(event.key)) {
    event.preventDefault()
  }
  sendRemoteInput({
    type: 'keyDown',
    key: event.key,
    code: event.code,
    keyCode: event.keyCode || 0,
    text,
    modifiers
  })
}

function onCanvasKeyUp(event: KeyboardEvent): void {
  if (event.isComposing) return
  const modifiers = (event.altKey ? 1 : 0) | (event.ctrlKey ? 2 : 0) | (event.metaKey ? 4 : 0) | (event.shiftKey ? 8 : 0)
  sendRemoteInput({
    type: 'keyUp',
    key: event.key,
    code: event.code,
    keyCode: event.keyCode || 0,
    modifiers
  })
}

function sendRemoteTextInput(): void {
  const text = remoteTextDraft.value
  if (!text) return
  remoteTextDraft.value = ''
  sendRemoteInput({ type: 'insertText', text })
}
watch([() => props.state.activeTabId, () => tab.value?.url], ([, url]) => {
  address.value = url === 'about:blank' ? '' : url || ''
}, { immediate: true })
watch(() => props.state.activeTabId, revealActiveTab, { flush: 'post' })
watch([() => props.state.scope, () => props.state.activeTabId, () => tab.value?.url, activeError], () => {
  if (cancelOverlayCapture()) void browser.overlay(false).catch(() => undefined)
  overlayFrame.value = overlayVisible ? { source: null } : null
}, { flush: 'sync' })
watch([() => props.width, () => props.expanded, () => props.approval, () => props.state.activeTabId, () => tab.value?.url, activeError],
  updateLayout, { flush: 'post' })
watch(() => props.suspended, (suspended) => {
  if (!suspended) {
    updateLayout()
    return
  }
  cancelResize()
  cancelOverlayCapture()
  overlayFrame.value = null
  stopCurrentRemoteStream()
  hideNativeView()
}, { flush: 'sync' })
onMounted(() => {
  resizeObserver = new ResizeObserver(() => {
    revealActiveTab()
    updateLayout()
  })
  if (viewport.value) resizeObserver.observe(viewport.value)
  if (tabStrip.value) resizeObserver.observe(tabStrip.value)
  if (!isRemoteStream.value) {
    mutationObserver = new MutationObserver(updateLayout)
    mutationObserver.observe(document.body, { childList: true, subtree: true, attributes: true,
      attributeFilter: ['class', 'style', 'hidden', 'open', 'role', 'aria-modal', 'popover', appOverlayAttribute] })
    document.addEventListener('toggle', updateLayout, true)
    document.addEventListener('scroll', updateLayout, true)
    document.addEventListener('transitionrun', updateLayout, true)
    document.addEventListener('animationstart', updateLayout, true)
  }
  window.addEventListener('resize', updateLayout)
  updateLayout()
})
onBeforeUnmount(() => {
  disposed = true
  cancelOverlayCapture()
  stopCurrentRemoteStream()
  cancelAnimationFrame(frame)
  resizeObserver?.disconnect()
  mutationObserver?.disconnect()
  document.removeEventListener('toggle', updateLayout, true)
  document.removeEventListener('scroll', updateLayout, true)
  document.removeEventListener('transitionrun', updateLayout, true)
  document.removeEventListener('animationstart', updateLayout, true)
  window.removeEventListener('resize', updateLayout)
  hideNativeView()
  if (overlayVisible) void browser.overlay(false).catch(() => undefined)
})
</script>

<template>
  <WorkspaceSidePanel ref="panelShell" class="conversation-browser-panel"
    :class="{ 'is-resizing': resizing, 'is-suspended': suspended, 'is-expanded': expanded || standalone }"
    :style="panelStyle" :aria-label="standalone ? '独立浏览器' : '会话浏览器'"
    :collapse-label="standalone ? undefined : '收起会话浏览器面板'"
    :resize-label="expanded || standalone ? undefined : '调整浏览器面板宽度'"
    @collapse="emit('close')" @resize-start="startResize" @resize-reset="resetPanelWidth">
    <template #header>
      <slot name="leading" />
      <div ref="tabStrip" class="browser-tab-strip" role="tablist" aria-label="浏览器标签页" @wheel="scrollTabs">
        <div v-for="item in state.tabs" :key="item.id" class="browser-tab" :class="{ active: item.id === state.activeTabId }"
          @contextmenu="openTabMenu(item.id, $event)">
          <button type="button" role="tab" class="browser-tab-button" :aria-selected="item.id === state.activeTabId"
            :aria-label="showAgentTabIcon ? `${item.title}（AI 正在执行）` : undefined" :title="item.title"
            @click="command({ action: 'select', tab_id: item.id })" @contextmenu="openTabMenu(item.id, $event)">
            <BrowserTabIcon :agent-controlled="showAgentTabIcon" :favicon-url="item.faviconUrl" />
            <span class="browser-tab-label">{{ item.title }}</span>
          </button>
          <button type="button" class="browser-tab-close" :title="`关闭 ${item.title}`" :aria-label="`关闭标签页：${item.title}`"
            @click="command({ action: 'close', tab_id: item.id })">
            <X :size="12" aria-hidden="true" />
          </button>
        </div>
      </div>
      <span class="sr-only" role="status">{{ state.busy ? 'Agent 正在操作' : '' }}</span>
    </template>
    <template #actions>
      <button type="button" class="icon-button" title="新标签页" aria-label="新标签页" :disabled="(state.tabCount ?? state.tabs.length) >= 6"
        @click="command({ action: 'open' })"><Plus :size="16" aria-hidden="true" /></button>
      <button v-if="!standalone" type="button" class="icon-button" :title="expandLabel" :aria-label="expandLabel" :aria-pressed="expanded" @click="toggleExpand">
        <Minimize2 v-if="expanded" :size="15" aria-hidden="true" />
        <Maximize2 v-else :size="15" aria-hidden="true" />
      </button>
    </template>
    <div class="browser-navigation" role="group" aria-label="网页导航">
      <button type="button" class="icon-button" title="后退" aria-label="后退" :disabled="!tab?.canGoBack"
        @click="command({ action: 'back' })"><ChevronLeft :size="15" aria-hidden="true" /></button>
      <button type="button" class="icon-button" title="前进" aria-label="前进" :disabled="!tab?.canGoForward"
        @click="command({ action: 'forward' })"><ChevronRight :size="15" aria-hidden="true" /></button>
      <button type="button" class="icon-button" title="刷新" aria-label="刷新页面" :disabled="!tab"
        @click="command({ action: 'reload' })"><RotateCw :size="14" :class="{ spin: tab?.loading }" aria-hidden="true" /></button>
      <form class="browser-address" @submit.prevent="navigate">
        <input v-model="address" aria-label="浏览器地址" placeholder="输入网址或 localhost 地址" inputmode="url"
          spellcheck="false" autocomplete="off" autocapitalize="off" @focus="($event.target as HTMLInputElement).select()">
      </form>
      <button type="button" class="icon-button" title="在外部浏览器中打开" aria-label="在外部浏览器中打开" :disabled="!externalUrl"
        @click="openExternally"><ExternalLink :size="14" aria-hidden="true" /></button>
    </div>
    <div ref="viewport" class="browser-viewport">
      <div v-if="activeError" class="browser-error-page" role="alert">
        <div class="browser-error-icon"><CircleAlert :size="28" /></div>
        <strong>{{ parsedError.title }}</strong>
        <p>{{ parsedError.description }}</p>
        <code v-if="tab?.url && tab.url !== 'about:blank'" class="browser-error-url">{{ tab.url }}</code>
        <span v-if="parsedError.code" class="browser-error-code">{{ parsedError.code }}</span>
        <button type="button" class="browser-retry-btn" @click="retryCurrentPage"><RotateCw :size="13" /><span>重新加载</span></button>
      </div>
      <div v-else-if="!tab || tab.url === 'about:blank'" class="browser-empty"><Globe2 :size="30" /><strong>未打开页面</strong><span>输入网址，或让 Agent 打开页面</span></div>
      <template v-else-if="overlayFrame">
        <div class="browser-empty browser-overlay-fallback" :data-browser-overlay-fallback="!overlayFrame.source ? '' : undefined">
          <Globe2 :size="24" aria-hidden="true" />
          <strong>网页暂时隐藏</strong>
          <span>关闭弹层后继续查看当前网页</span>
        </div>
        <img v-if="overlayFrame.source" :src="overlayFrame.source" class="browser-overlay-frame" alt="" aria-hidden="true"
          draggable="false" @error="discardOverlayImage" />
      </template>
      <canvas
        v-else-if="isRemoteStream"
        ref="remoteCanvas"
        class="browser-remote-canvas"
        tabindex="0"
        @pointerdown="onCanvasPointerDown"
        @pointermove="onCanvasPointerMove"
        @pointerup="onCanvasPointerUp"
        @wheel.prevent="onCanvasWheel"
        @keydown="onCanvasKeyDown"
        @keyup="onCanvasKeyUp"
        @contextmenu.prevent
      />
    </div>
    <form v-if="isRemoteStream && tab && tab.url !== 'about:blank' && !activeError" class="browser-remote-ime-bar" @submit.prevent="sendRemoteTextInput">
      <input v-model="remoteTextDraft" type="text" placeholder="在此输入文本并发送至远程页面（支持中文输入法）" />
      <button type="submit" class="icon-button" title="发送文本到页面" :disabled="!remoteTextDraft">
        <Send :size="13" />
      </button>
    </form>
    <ContextMenu v-if="tabMenuKey" :key="tabMenuKey" :items="tabMenuItems" :anchor="tabMenuAnchor" label="标签页菜单"
      @select="selectTabMenuAction" @close="tabMenuKey = null" />
  </WorkspaceSidePanel>
</template>

<style scoped>
.conversation-browser-panel {
  --workspace-panel-width: var(--browser-panel-width, 520px);
}
/* Resize and expand geometry stays instantaneous outside the entrance/exit animation. */
.conversation-browser-panel:not(.side-panel-enter-active, .side-panel-leave-active) {
  transition-property: none;
}
.conversation-browser-panel.is-expanded { width: 100%; }
.conversation-browser-panel.is-suspended { display: none; }
.conversation-browser-panel.is-resizing, .conversation-browser-panel.is-resizing * { user-select: none; transition: none !important; }
.conversation-browser-panel :deep(.workspace-side-panel-header) {
  gap: 4px;
  border-bottom: 0;
  /* Keep the caption clearance in sync when the toolbar changes rows. */
  transition-property: none;
}
/* The blank part of the tab row is a drag region, clear of the reserved
   space for the app menu and native window controls. */
.conversation-browser-panel :deep(.workspace-side-panel-heading) { -webkit-app-region: drag; }
.conversation-browser-panel :deep(.shell-sidebar-show) { -webkit-app-region: no-drag; }

.browser-tab-strip {
  display: flex;
  align-items: center;
  gap: 6px;
  max-width: 100%;
  min-width: 0;
  height: 32px;
  overflow: auto hidden;
  overscroll-behavior-inline: contain;
  scrollbar-width: none;
  -webkit-app-region: no-drag;
}
.browser-tab {
  display: flex;
  align-items: center;
  flex: 0 0 auto;
  min-width: 92px;
  max-width: 180px;
  height: 28px;
  padding-inline-end: 2px;
  border-radius: 8px;
  color: var(--text-secondary);
}
.browser-tab:is(:hover, .active) { background: var(--surface-hover); color: var(--text); }
.browser-tab-button {
  display: flex;
  align-items: center;
  flex: 1 1 auto;
  gap: 6px;
  min-width: 0;
  height: 100%;
  padding: 0 2px 0 10px;
  border-radius: 8px;
  background: transparent;
  color: inherit;
  font: var(--font-weight-medium, 550) 12px var(--font-sans);
  text-align: start;
  cursor: pointer;
}
.browser-tab-label { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.browser-tab-close {
  display: grid;
  place-items: center;
  flex: none;
  width: 24px;
  height: 24px;
  padding: 0;
  border-radius: 6px;
  color: var(--text-muted);
  background: transparent;
  cursor: pointer;
}
.browser-tab-close:hover { background: var(--surface-active); color: var(--text); }
@media (hover: hover) and (pointer: fine) {
  .browser-tab:not(:is(.active, :hover, :has(> :focus-visible))) > .browser-tab-close {
    opacity: 0;
    pointer-events: none;
  }
}

.browser-navigation {
  display: flex;
  align-items: center;
  flex: none;
  gap: 4px;
  min-height: 36px;
  padding: 4px 8px;
  border-bottom: 1px solid var(--ui-border-subtle, var(--border));
  background: var(--workspace-canvas, var(--surface));
}
.browser-address { display: flex; flex: 1 1 auto; min-width: 0; }
.browser-address input {
  width: 100%;
  min-width: 0;
  height: 28px;
  padding: 0 10px;
  border: 1px solid var(--ui-border-subtle, var(--border));
  border-radius: 999px;
  background: color-mix(in oklab, var(--text) 4%, transparent);
  color: var(--text);
  font: 12px var(--font-sans);
}
.browser-address input::placeholder { color: var(--text-muted); }
.browser-viewport { position: relative; flex: 1; min-height: 0; background: white; }
.browser-overlay-frame { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: fill; pointer-events: none; user-select: none; }
.browser-remote-canvas { display: block; width: 100%; height: 100%; object-fit: contain; background: #ffffff; cursor: default; outline: none; touch-action: none; }
.browser-remote-ime-bar { display: flex; align-items: center; gap: 6px; padding: 6px 10px; border-top: 1px solid var(--border); background: var(--surface-subtle); }
.browser-remote-ime-bar input { flex: 1; min-width: 0; height: 28px; padding: 4px 8px; border: 1px solid var(--border); border-radius: 6px; background: var(--surface); color: var(--text); font-size: 12px; }
.browser-empty, .browser-error-page { height: 100%; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 10px; padding: 28px; font-size: 12px; line-height: 1.65; text-align: center; color: var(--text-muted); background: var(--surface); }
.browser-empty > strong, .browser-error-page > strong { margin-top: 2px; color: var(--text); font-size: 15px; font-weight: 600; }
.browser-error-page > p { margin: 0; max-width: 340px; color: var(--text-secondary); font-size: 12.5px; overflow-wrap: anywhere; }
.browser-error-icon { display: grid; place-items: center; width: 48px; height: 48px; border-radius: 12px; color: var(--danger); background: color-mix(in srgb, var(--danger) 12%, transparent); }
.browser-error-url { max-width: min(100%, 360px); padding: 4px 10px; border-radius: 6px; background: var(--surface-subtle); border: 1px solid var(--border); color: var(--text-secondary); font-size: 11px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.browser-error-code { font-size: 11px; color: var(--text-muted); letter-spacing: 0.02em; }
.browser-retry-btn { display: inline-flex; align-items: center; gap: 6px; margin-top: 6px; min-height: 32px; padding: 6px 14px; border-radius: 8px; border: 1px solid var(--border); background: var(--surface-raised); color: var(--text); font-size: 12px; font-weight: 500; cursor: pointer; transition: background 140ms ease, border-color 140ms ease; }
.browser-retry-btn:hover { background: var(--surface-hover); border-color: var(--border-strong); }
.conversation-browser-panel .icon-button { width: 28px; height: 28px; border-radius: 6px; }
.conversation-browser-panel :is(button, input):focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
.conversation-browser-panel button:disabled { opacity: .35; cursor: default; }
</style>
