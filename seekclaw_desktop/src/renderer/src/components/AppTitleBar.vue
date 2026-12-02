<script setup lang="ts">
import { Archive, CalendarClock, Check, Download, Info, LoaderCircle, Menu, MessageSquare, RotateCw, Settings, SlidersHorizontal, X } from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { DesktopUpdateCheckResult, DesktopUpdateState } from '../../../shared/desktop-update'
import ContextMenu from './ContextMenu.vue'
import type { ContextMenuAnchor, ContextMenuEntry } from './context-menu'

type MenuName = 'file' | 'edit' | 'view' | 'help'
type MenuAction =
  | 'newTask'
  | 'openWorkspace'
  | 'showProject'
  | 'openSettings'
  | 'focusComposer'
  | 'toggleSidebar'
  | 'openTerminal'
  | 'openGitChanges'
  | 'openGitHistory'
  | 'zoomIn'
  | 'zoomOut'
  | 'resetZoom'
  | 'openDiagnostics'
  | 'openDevTools'
  | 'checkUpdate'
  | 'openAbout'

interface MenuItem {
  label?: string
  shortcut?: string
  action?: MenuAction
  href?: string
  separator?: boolean
  requiresProject?: boolean
}

const props = defineProps<{
  compactNavigation: boolean
  currentPage: string
  projectPath?: string
  zoomFactor: number
  prepareBrowserFrame?: (signal: AbortSignal) => Promise<((retainUntil?: AbortSignal) => void) | undefined> | undefined
}>()
const emit = defineEmits<{
  changeZoomFactor: [factor: number]
  toggleSidebar: []
  newTask: []
  openWorkspace: []
  showProject: []
  openSettings: []
  focusComposer: []
  openTerminal: []
  openGitChanges: []
  openGitHistory: []
  openDiagnostics: []
  openDevTools: []
  openAbout: []
  openChat: []
  openArchived: []
  openScheduledTasks: []
  openCustomization: []
}>()

const trigger = ref<HTMLButtonElement | null>(null)
const menuAnchor = ref<ContextMenuAnchor | null>(null)
let menuLifetime: AbortController | undefined
const updateState = ref<DesktopUpdateState>('hidden')
const installPending = ref(false)
type UpdateFeedback = DesktopUpdateCheckResult | 'checking'
const updateFeedback = ref<UpdateFeedback>()
const updateFeedbackLabels: Record<UpdateFeedback, string> = {
  checking: '正在检查更新…',
  available: '发现新版本，点击标题栏更新图标安装',
  current: '未发现可用更新',
  failed: '检查更新失败，请稍后重试',
  unsupported: '当前版本不支持应用内更新，仅支持 Windows x64 安装版',
  busy: '正在下载或安装更新'
}
let updateFeedbackTimer: number | undefined
const updateLabels: Record<DesktopUpdateState, string> = {
  hidden: '',
  available: '更新并重启',
  downloading: '正在下载更新',
  installing: '正在安装更新',
  failed: '更新失败，点击重试'
}
const updateLabel = computed(() => updateLabels[updateState.value])
const updateBusy = computed(() => updateState.value === 'downloading' || updateState.value === 'installing')
let updateApi: Window['seekclaw']['desktopUpdate']
let unsubscribeUpdate: (() => void) | undefined

async function observeDesktopUpdates(): Promise<void> {
  const api = window.seekclaw?.desktopUpdate
  if (!api) return

  updateApi = api
  let receivedState = false
  try {
    unsubscribeUpdate = api.onState((state) => {
      if (updateApi !== api) return
      receivedState = true
      updateState.value = state
    })
    const snapshot = await api.status()
    if (updateApi === api && !receivedState) updateState.value = snapshot
  } catch {
    // A failed snapshot leaves the event subscription active.
  }
}

function showUpdateFeedback(feedback: UpdateFeedback): void {
  window.clearTimeout(updateFeedbackTimer)
  updateFeedback.value = feedback
  if (feedback !== 'checking') {
    updateFeedbackTimer = window.setTimeout(() => { updateFeedback.value = undefined }, 4_000)
  }
}

async function checkUpdate(): Promise<void> {
  if (updateFeedback.value === 'checking') return
  const api = updateApi
  if (!api) {
    showUpdateFeedback('unsupported')
    return
  }

  showUpdateFeedback('checking')
  try {
    const result = await api.check()
    if (updateApi === api) showUpdateFeedback(result)
  } catch {
    if (updateApi === api) showUpdateFeedback('failed')
  }
}

async function installUpdate(): Promise<void> {
  const api = updateApi
  if (!api || installPending.value || (updateState.value !== 'available' && updateState.value !== 'failed')) return

  installPending.value = true
  updateState.value = 'downloading'
  try {
    await api.install()
  } catch {
    if (updateApi === api && updateState.value === 'downloading') updateState.value = 'failed'
  } finally {
    installPending.value = false
  }
}

const menus: Array<{ id: MenuName; label: string; items: MenuItem[] }> = [
  {
    id: 'file',
    label: '文件',
    items: [
      { label: '新建任务', shortcut: 'Ctrl+N', action: 'newTask' },
      { label: '打开文件夹…', shortcut: 'Ctrl+O', action: 'openWorkspace' },
      { separator: true },
      { label: '在资源管理器中显示', action: 'showProject', requiresProject: true },
      { separator: true },
      { label: '设置', shortcut: 'Ctrl+,', action: 'openSettings' }
    ]
  },
  {
    id: 'edit',
    label: '编辑',
    items: [
      { label: '聚焦输入框', shortcut: 'Ctrl+L', action: 'focusComposer' }
    ]
  },
  {
    id: 'view',
    label: '视图',
    items: [
      { label: '切换侧栏', shortcut: 'Ctrl+B', action: 'toggleSidebar' },
      { label: '打开终端', shortcut: 'Ctrl+`', action: 'openTerminal', requiresProject: true },
      { separator: true },
      { label: 'Git 变更', action: 'openGitChanges', requiresProject: true },
      { label: 'Git 历史', action: 'openGitHistory', requiresProject: true },
      { separator: true },
      { label: '放大', shortcut: 'Ctrl+=', action: 'zoomIn' },
      { label: '缩小', shortcut: 'Ctrl+-', action: 'zoomOut' },
      { label: '重置缩放', shortcut: 'Ctrl+0', action: 'resetZoom' }
    ]
  },
  {
    id: 'help',
    label: '帮助',
    items: [
      { label: '文档', href: 'https://seekclaw.hoilai.com/doc/' },
      { label: '故障排查', action: 'openDiagnostics' },
      { label: '开发者工具', shortcut: 'F12', action: 'openDevTools' },
      { label: '检查更新', action: 'checkUpdate' },
      { separator: true },
      { label: '关于 SeekClaw', action: 'openAbout' }
    ]
  }
]

const pageItems = [
  { id: 'chat', label: '返回对话', icon: MessageSquare, page: 'main', run: () => emit('openChat') },
  { id: 'settings', label: '设置', icon: Settings, page: 'settings', run: () => emit('openSettings') },
  { id: 'customization', label: '自定义', icon: SlidersHorizontal, page: 'customization', run: () => emit('openCustomization') },
  { id: 'scheduled', label: '计划任务', icon: CalendarClock, page: 'scheduled', run: () => emit('openScheduledTasks') },
  { id: 'archived', label: '归档任务', icon: Archive, page: 'archived', run: () => emit('openArchived') }
]

const menuItems = computed<ContextMenuEntry[]>(() => [
  ...(props.compactNavigation ? pageItems.filter(item => item.page !== props.currentPage) : []),
  ...(props.compactNavigation ? [{ type: 'separator' } as const] : []),
  ...menus.map(menu => ({
    id: menu.id,
    label: menu.label,
    children: menu.items.map((item, index): ContextMenuEntry => item.separator
      ? { type: 'separator', id: `${menu.id}-${index}` }
      : { id: item.action ?? 'documentation', label: item.label ?? '', shortcut: item.shortcut,
        disabled: Boolean((item.requiresProject && !props.projectPath) || isActionDisabled(item.action)) })
  }))
])

async function openMenu(): Promise<void> {
  const anchor = trigger.value
  if (!anchor || menuLifetime) return
  const lifetime = new AbortController()
  menuLifetime = lifetime
  const preparation = props.prepareBrowserFrame?.(lifetime.signal)
  if (preparation) {
    document.addEventListener('pointerdown', cancelPendingMenu, { capture: true, signal: lifetime.signal })
    window.addEventListener('blur', closeMenu, { once: true, signal: lifetime.signal })
    const showFrame = await preparation
    if (lifetime.signal.aborted) return
    showFrame?.(lifetime.signal)
  }
  menuAnchor.value = { rect: anchor.getBoundingClientRect(), align: 'end' }
}

function cancelPendingMenu(event: PointerEvent): void {
  if (!menuAnchor.value && event.target instanceof Node && !trigger.value?.contains(event.target)) closeMenu()
}

function closeMenu(): void {
  menuAnchor.value = null
  menuLifetime?.abort()
  menuLifetime = undefined
}

function toggleMenu(): void {
  if (menuLifetime) closeMenu()
  else void openMenu()
}

function closeMenuFromTrigger(event: KeyboardEvent): void {
  if (!menuLifetime) return
  event.preventDefault()
  event.stopPropagation()
  closeMenu()
}

function selectMenuItem(id: string): void {
  const page = pageItems.find(item => item.id === id)
  if (page) page.run()
  else {
    const item = menus.flatMap(menu => menu.items).find(item => item.action === id || (item.href && id === 'documentation'))
    if (item) activateItem(item)
  }
}

const zoomStep = 0.05
const minZoom = 0.75
const maxZoom = 1.5

function isActionDisabled(action?: MenuAction): boolean {
  if (action === 'checkUpdate') return updateFeedback.value === 'checking'
  if (action === 'zoomIn') return props.zoomFactor >= maxZoom
  if (action === 'zoomOut') return props.zoomFactor <= minZoom
  return action === 'resetZoom' && props.zoomFactor === 1
}

function runAction(action?: MenuAction): void {
  if (isActionDisabled(action)) return
  closeMenu()
  switch (action) {
    case 'newTask': emit('newTask'); break
    case 'openWorkspace': emit('openWorkspace'); break
    case 'showProject': emit('showProject'); break
    case 'openSettings': emit('openSettings'); break
    case 'focusComposer': emit('focusComposer'); break
    case 'toggleSidebar': emit('toggleSidebar'); break
    case 'openTerminal': emit('openTerminal'); break
    case 'openGitChanges': emit('openGitChanges'); break
    case 'openGitHistory': emit('openGitHistory'); break
    case 'zoomIn': emit('changeZoomFactor', Math.min(maxZoom, props.zoomFactor + zoomStep)); break
    case 'zoomOut': emit('changeZoomFactor', Math.max(minZoom, props.zoomFactor - zoomStep)); break
    case 'resetZoom': emit('changeZoomFactor', 1); break
    case 'openDiagnostics': emit('openDiagnostics'); break
    case 'openDevTools': emit('openDevTools'); break
    case 'checkUpdate': void checkUpdate(); break
    case 'openAbout': emit('openAbout'); break
  }
}

function activateItem(item: MenuItem): void {
  if (item.requiresProject && !props.projectPath) return
  if (item.href) {
    closeMenu()
    window.open(item.href, '_blank', 'noopener,noreferrer')
    return
  }
  runAction(item.action)
}

function handleKeydown(event: KeyboardEvent): void {
  if (event.defaultPrevented || event.isComposing || document.querySelector('[aria-modal="true"]')) return
  if (event.key === 'F12') {
    event.preventDefault()
    runAction('openDevTools')
    return
  }
  if (!(event.ctrlKey || event.metaKey) || event.altKey) return

  const shortcuts: Record<string, MenuAction> = {
    n: 'newTask',
    o: 'openWorkspace',
    ',': 'openSettings',
    l: 'focusComposer',
    b: 'toggleSidebar',
    '`': 'openTerminal',
    '=': 'zoomIn',
    '+': 'zoomIn',
    '-': 'zoomOut',
    '0': 'resetZoom'
  }
  const action = shortcuts[event.key.toLocaleLowerCase()]
  if (!action || (action === 'openTerminal' && !props.projectPath)) return
  event.preventDefault()
  runAction(action)
}

onMounted(() => {
  document.addEventListener('keydown', handleKeydown)
  void observeDesktopUpdates()
})

onBeforeUnmount(() => {
  closeMenu()
  document.removeEventListener('keydown', handleKeydown)
  updateApi = undefined
  unsubscribeUpdate?.()
  window.clearTimeout(updateFeedbackTimer)
})
watch(() => props.currentPage, closeMenu)
</script>

<template>
  <div class="app-chrome-menu">
    <div v-if="updateLabel" class="app-update-control">
      <button class="icon-button shell-icon-button no-drag" type="button" :aria-label="updateLabel"
        :aria-disabled="updateBusy || installPending || undefined" @click="installUpdate">
        <LoaderCircle v-if="updateBusy" class="app-update-spinner spin" :size="16" :stroke-width="1.7" aria-hidden="true" />
        <RotateCw v-else-if="updateState === 'failed'" :size="16" :stroke-width="1.7" aria-hidden="true" />
        <Download v-else :size="16" :stroke-width="1.7" aria-hidden="true" />
      </button>
      <span class="app-update-tooltip" role="tooltip">{{ updateLabel }}</span>
    </div>
    <button ref="trigger" class="icon-button shell-icon-button no-drag" type="button" aria-label="应用菜单" title="应用菜单"
      aria-haspopup="menu" :aria-expanded="Boolean(menuAnchor)" @click="toggleMenu" @keydown.down.prevent="openMenu"
      @keydown.esc="closeMenuFromTrigger">
      <Menu :size="16" :stroke-width="1.7" aria-hidden="true" />
    </button>
    <ContextMenu v-if="menuAnchor" :anchor="menuAnchor" :return-focus="trigger" :items="menuItems" label="应用菜单"
      @select="selectMenuItem" @close="closeMenu" />
  </div>
  <Teleport to="body">
    <Transition name="global-toast">
      <div v-if="updateFeedback" class="global-toast-layer" role="status" aria-live="polite">
        <div class="global-toast" :class="{
          error: updateFeedback === 'failed',
          success: updateFeedback === 'available' || updateFeedback === 'current'
        }">
          <LoaderCircle v-if="updateFeedback === 'checking'" :size="15" class="spin" aria-hidden="true" />
          <X v-else-if="updateFeedback === 'failed'" :size="15" aria-hidden="true" />
          <Check v-else-if="updateFeedback === 'available' || updateFeedback === 'current'" :size="15" aria-hidden="true" />
          <Info v-else :size="15" aria-hidden="true" />
          <span>{{ updateFeedbackLabels[updateFeedback] }}</span>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>
