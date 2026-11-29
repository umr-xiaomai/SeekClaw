<script setup lang="ts">
import { Archive, CalendarClock, Menu, MessageSquare, Settings, SlidersHorizontal } from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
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

function openMenu(): void {
  if (trigger.value) menuAnchor.value = { rect: trigger.value.getBoundingClientRect(), align: 'end' }
}

function toggleMenu(): void {
  if (menuAnchor.value) menuAnchor.value = null
  else openMenu()
}

function closeMenuFromTrigger(event: KeyboardEvent): void {
  if (!menuAnchor.value) return
  event.preventDefault()
  event.stopPropagation()
  menuAnchor.value = null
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
  if (action === 'zoomIn') return props.zoomFactor >= maxZoom
  if (action === 'zoomOut') return props.zoomFactor <= minZoom
  return action === 'resetZoom' && props.zoomFactor === 1
}

function runAction(action?: MenuAction): void {
  if (isActionDisabled(action)) return
  menuAnchor.value = null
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
    case 'openAbout': emit('openAbout'); break
  }
}

function activateItem(item: MenuItem): void {
  if (item.requiresProject && !props.projectPath) return
  menuAnchor.value = null
  if (item.href) {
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
})

onBeforeUnmount(() => {
  document.removeEventListener('keydown', handleKeydown)
})
watch(() => props.currentPage, () => { menuAnchor.value = null })
</script>

<template>
  <div class="app-chrome-menu">
    <button ref="trigger" class="icon-button shell-icon-button no-drag" type="button" aria-label="应用菜单" title="应用菜单"
      aria-haspopup="menu" :aria-expanded="Boolean(menuAnchor)" @click="toggleMenu" @keydown.down.prevent="openMenu"
      @keydown.esc="closeMenuFromTrigger">
      <Menu :size="16" :stroke-width="1.7" aria-hidden="true" />
    </button>
    <ContextMenu v-if="menuAnchor" :anchor="menuAnchor" :return-focus="trigger" :items="menuItems" label="应用菜单"
      @select="selectMenuItem" @close="menuAnchor = null" />
  </div>
</template>
