<script setup lang="ts">
import {
  Archive,
  ChevronRight,
  FolderClosed,
  FolderOpen,
  Copy,
  FileText,
  GitFork,
  Globe,
  Info,
  Pencil,
  LoaderCircle,
  MoreHorizontal,
  PanelLeft,
  Pin,
  PinOff,
  Plus,
  Settings,
  SlidersHorizontal,
  SquarePen,
  X
} from '@lucide/vue'
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import ContextMenu from './ContextMenu.vue'
import type { ContextMenuAnchor, ContextMenuEntry } from './context-menu'
import logoUrl from '../../../../resources/logo.png?url'
import { projectWorkspaceFolders } from '../app-helpers'
import type { ProjectItem, ThreadItem } from '../types'
import { showsSessionTitleSkeleton as showsTitleSkeleton } from '../session-title'
import { isSshWorkspacePath } from '../../../shared/ssh'
import { useSidebarExpansion } from '../sidebar-expansion'
import { taskListKey, taskOrderKey, useSidebarOrder } from '../sidebar-order'
import { inputKey } from '../local-inputs'
import { DESKTOP_SIDEBAR_WIDTH } from '../three-pane-layout'

const props = withDefaults(defineProps<{
  projects: ProjectItem[]
  projectsReady: boolean
  threads: ThreadItem[]
  activeThreadId: string
  moveThread?: (thread: ThreadItem, projectId?: string) => Promise<boolean>
  movingThreadId?: string
  isManuallyCompacting?: (threadId: string) => boolean
  width?: number
}>(), {
  width: DESKTOP_SIDEBAR_WIDTH
})

const emit = defineEmits<{
  newTask: [projectId?: string]
  openWorkspace: []
  selectThread: [id: string]
  taskSettings: [thread: ThreadItem]
  renameTask: [thread: ThreadItem]
  forkTask: [thread: ThreadItem]
  copyTask: [thread: ThreadItem, format: 'text' | 'id']
  archiveTask: [thread: ThreadItem]
  openProjectProperties: [project: ProjectItem, view?: 'edit' | 'details']
  deleteProject: [project: ProjectItem]
  archiveProjectTasks: [project: ProjectItem]
  archiveGlobalTasks: []
  resize: [width: number]
  collapse: []
  resetWidth: []
  toggleSidebar: []
}>()

const MIN_SIDEBAR_WIDTH = 180
const COLLAPSE_THRESHOLD = 140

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

function maxSidebarWidth(): number {
  const viewport = typeof window === 'undefined' ? 1200 : window.innerWidth
  return Math.min(600, Math.max(MIN_SIDEBAR_WIDTH, Math.floor(viewport * 0.55)))
}

function handleResizeKey(event: KeyboardEvent): void {
  if (event.key === 'Home') {
    event.preventDefault()
    emit('resetWidth')
  } else if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
    event.preventDefault()
    const delta = event.key === 'ArrowLeft' ? -10 : 10
    emit('resize', Math.min(maxSidebarWidth(), Math.max(MIN_SIDEBAR_WIDTH, props.width + delta)))
  }
}

function handleResize(event: PointerEvent): void {
  if (!resizing.value) return
  const delta = event.clientX - resizeStartX
  const nextWidth = resizeStartWidth + delta
  if (nextWidth < COLLAPSE_THRESHOLD) {
    stopResize()
    emit('collapse')
    return
  }
  emit('resize', Math.min(maxSidebarWidth(), Math.max(MIN_SIDEBAR_WIDTH, Math.round(nextWidth))))
}

function startResize(event: PointerEvent): void {
  if (event.button !== 0) return
  event.preventDefault()
  resizing.value = true
  resizeStartX = event.clientX
  resizeStartWidth = props.width
  document.body.classList.add('is-resizing-sidebar')
  window.addEventListener('pointermove', handleResize)
  window.addEventListener('pointerup', stopResize)
  window.addEventListener('pointercancel', stopResize)
}

const PINNED_THREADS_STORAGE_KEY = 'seekclaw-pinned-threads'
const PINNED_PROJECTS_STORAGE_KEY = 'seekclaw-pinned-projects'

const { taskSectionExpanded, projectSectionExpanded, expandedProjects, toggleProject } = useSidebarExpansion({
  projectIds: () => props.projects.map((project) => project.id),
  projectsReady: () => props.projectsReady
})
const menuKey = ref('')
const menuAnchor = shallowRef<ContextMenuAnchor>({ x: 8, y: 8 })
const menuReturnFocus = shallowRef<HTMLElement | null>(null)

function loadPinnedIds(storageKey: string): Set<string> {
  try {
    const raw = localStorage.getItem(storageKey)
    if (!raw) return new Set()
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? new Set(parsed.filter((item): item is string => typeof item === 'string')) : new Set()
  } catch {
    return new Set()
  }
}

function savePinnedIds(storageKey: string, ids: Set<string>): void {
  try {
    localStorage.setItem(storageKey, JSON.stringify(Array.from(ids)))
  } catch {
    // ignore
  }
}

const pinnedThreadIds = ref(loadPinnedIds(PINNED_THREADS_STORAGE_KEY))
const pinnedProjectIds = ref(loadPinnedIds(PINNED_PROJECTS_STORAGE_KEY))

const order = useSidebarOrder()
const orderedProjects = computed(() => order.sort('projects', [...props.projects],
  project => project.id, project => pinnedProjectIds.value.has(project.id)))

function toggleProjectPin(projectId: string): void {
  const next = new Set(pinnedProjectIds.value)
  if (next.has(projectId)) next.delete(projectId)
  else next.add(projectId)
  pinnedProjectIds.value = next
  savePinnedIds(PINNED_PROJECTS_STORAGE_KEY, next)
}

function pinKey(thread: ThreadItem): string {
  return thread.sessionId ? inputKey(thread) : thread.id
}

function isPinned(thread: ThreadItem): boolean {
  return thread.pinned === true || pinnedThreadIds.value.has(pinKey(thread)) || pinnedThreadIds.value.has(thread.id)
}

function togglePin(thread: ThreadItem): void {
  const next = new Set(pinnedThreadIds.value)
  if (isPinned(thread)) {
    next.delete(thread.id)
    next.delete(pinKey(thread))
    thread.pinned = false
  } else {
    next.add(pinKey(thread))
    thread.pinned = true
  }
  pinnedThreadIds.value = next
  savePinnedIds(PINNED_THREADS_STORAGE_KEY, next)
}

watch(() => props.threads, (items) => {
  let changed = false
  const next = new Set(pinnedThreadIds.value)
  items.forEach((thread) => {
    if (next.has(pinKey(thread)) || next.has(thread.id)) {
      thread.pinned = true
    } else if (thread.pinned) {
      next.add(pinKey(thread))
      changed = true
    }
  })
  if (changed) {
    pinnedThreadIds.value = next
    savePinnedIds(PINNED_THREADS_STORAGE_KEY, next)
  }
}, { immediate: true })

function isRealThread(thread: ThreadItem): boolean {
  return Boolean(thread.sessionId || thread.messages.length > 0 || thread.running)
}

const groupedThreads = computed(() => {
  const lists = new Map<string | undefined, ThreadItem[]>()
  for (const thread of props.threads) {
    if (thread.archived || !isRealThread(thread)) continue
    const group = thread.projectId || undefined
    const list = lists.get(group) ?? []
    list.push(thread)
    lists.set(group, list)
  }
  for (const [group, list] of lists)
    order.sort(taskListKey(group), list, taskOrderKey, isPinned, (a, b) => b.updatedAt - a.updatedAt)
  return lists
})

function visibleThreads(projectId?: string): ThreadItem[] {
  return groupedThreads.value.get(projectId) ?? []
}

function displayTitle(thread: ThreadItem): string {
  return thread.title
}

function threadIsBusy(thread: ThreadItem): boolean {
  return thread.running === true || thread.scheduledRunning === true
}

function showsTaskRunningIndicator(thread: ThreadItem): boolean {
  return threadIsBusy(thread) || props.isManuallyCompacting?.(thread.id) === true
}

function projectHasRunningTask(projectId: string): boolean {
  return props.threads.some((thread) => thread.projectId === projectId && !thread.archived && showsTaskRunningIndicator(thread))
}

function createTask(projectId?: string): void {
  emit('newTask', projectId)
}

const visibleGlobalThreads = computed(() => visibleThreads())

type DragSource = { project: ProjectItem } | { thread: ThreadItem }
type DropTarget = { row: HTMLElement; projectId?: string; anchor?: string; after?: boolean }
let dragging: DragSource | undefined
let marker: HTMLElement | undefined

function startDrag(event: DragEvent, source: DragSource): void {
  if (!event.dataTransfer || props.movingThreadId) {
    event.preventDefault()
    return
  }
  menuKey.value = ''
  dragging = source
  event.dataTransfer.effectAllowed = 'move'
  event.dataTransfer.setData('application/x-seekclaw-sidebar', 'project' in source ? 'project' : 'thread')
}

function clearMarker(): void {
  if (marker) delete marker.dataset.drop
  marker = undefined
}

function endDrag(): void {
  clearMarker()
  dragging = undefined
}

function dropTarget(event: DragEvent, source: DragSource): DropTarget | undefined {
  const hit = event.target
  if (!(hit instanceof Element)) return
  const group = hit.closest<HTMLElement>('.project-group')
  const projectId = group?.dataset.projectId
  const projectDrag = 'project' in source
  if (projectDrag && !group) return
  const container = projectDrag ? group?.parentElement : group ?? hit.closest<HTMLElement>('.tasks-section')
  if (!container) return
  let row = projectDrag ? group : hit.closest<HTMLElement>('.thread-heading-row')
  if (!row && !hit.closest('.section-heading, .project-heading-row')) {
    const last = container.querySelector<HTMLElement>('.thread-heading-row:last-child')
    if (last && event.clientY >= last.getBoundingClientRect().bottom) row = last
  }
  if (!row) return { row: container, projectId }
  const bounds = (projectDrag ? row.querySelector('.project-heading-row')! : row).getBoundingClientRect()
  let after = event.clientY >= bounds.top + bounds.height / 2
  const pinned = projectDrag ? pinnedProjectIds.value.has(source.project.id) : isPinned(source.thread)
  if (pinned !== (row.dataset.pinned === 'true')) {
    // Clamp the line to the boundary between pinned and ordinary entries.
    const selector = projectDrag ? '.project-group' : '.thread-heading-row'
    const rows = container.querySelectorAll<HTMLElement>(selector)
    const firstNormal = Array.from(rows).find(item => item.dataset.pinned !== 'true')
    row = firstNormal ?? rows[rows.length - 1]!
    after = !firstNormal
  }
  return { row, projectId, anchor: projectDrag ? row.dataset.projectId : row.dataset.taskKey, after }
}

function dragOver(event: DragEvent): void {
  if (!dragging) return
  if (!projectSectionExpanded.value && event.target instanceof Element && event.target.closest('.project-section'))
    projectSectionExpanded.value = true
  const target = dropTarget(event, dragging)
  if (target?.row !== marker) clearMarker()
  if (!target) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  marker = target.row
  marker.dataset.drop = !target.anchor ? 'inside' : target.after ? 'after' : 'before'
}

function dragLeave(event: DragEvent): void {
  if (!(event.relatedTarget instanceof Node) || !(event.currentTarget as HTMLElement).contains(event.relatedTarget))
    clearMarker()
}

async function drop(event: DragEvent): Promise<void> {
  const source = dragging
  if (!source) return
  event.preventDefault()
  const target = dropTarget(event, source)
  endDrag()
  if (!target) return
  const { projectId, anchor, after } = target
  if ('project' in source) {
    order.place('projects', orderedProjects.value.map(item => item.id), source.project.id, anchor, after)
    return
  }
  const { thread } = source
  const previous = thread.projectId
  const previousPin = pinKey(thread)
  const pinned = isPinned(thread)
  if (previous !== projectId) {
    if (!await props.moveThread?.(thread, projectId)) return
    if (pinned) {
      const next = new Set(pinnedThreadIds.value)
      next.delete(previousPin)
      next.delete(thread.id)
      next.add(pinKey(thread))
      pinnedThreadIds.value = next
      savePinnedIds(PINNED_THREADS_STORAGE_KEY, next)
    }
  }
  order.place(taskListKey(projectId), visibleThreads(projectId).map(taskOrderKey),
    taskOrderKey(thread), anchor, after, taskListKey(previous))
  if (!projectId) taskSectionExpanded.value = true
  else if (!expandedProjects.value.has(projectId)) toggleProject(projectId)
}

function toggleMenu(key: string, event: MouseEvent): void {
  if (menuKey.value === key) { menuKey.value = ''; return }
  const trigger = event.currentTarget instanceof HTMLElement ? event.currentTarget : null
  if (!trigger) return
  menuReturnFocus.value = trigger
  menuAnchor.value = { rect: trigger.getBoundingClientRect(), align: 'end' }
  menuKey.value = key
}

function openContextMenu(key: string, event: MouseEvent): void {
  const row = event.currentTarget instanceof HTMLElement ? event.currentTarget : null
  menuReturnFocus.value = row?.querySelector<HTMLElement>('button') ?? null
  menuAnchor.value = { x: event.clientX, y: event.clientY }
  menuKey.value = key
}

const menuThread = computed(() => menuKey.value.startsWith('thread:')
  ? props.threads.find((thread) => thread.id === menuKey.value.slice(7)) : undefined)
const menuProject = computed(() => menuKey.value.startsWith('project:')
  ? props.projects.find((project) => project.id === menuKey.value.slice(8)) : undefined)
const menuItems = computed<ContextMenuEntry[]>(() => {
  const thread = menuThread.value
  if (thread) return [
    { id: 'pin', label: isPinned(thread) ? '取消置顶' : '置顶任务', icon: isPinned(thread) ? PinOff : Pin },
    { id: 'rename', label: '重命名…', icon: Pencil },
    { id: 'settings', label: '任务设置…', icon: SlidersHorizontal },
    { type: 'separator' },
    { id: 'fork', label: '分叉任务', icon: GitFork, disabled: !thread.sessionId || threadIsBusy(thread) },
    { id: 'copy', label: '复制', icon: Copy, children: [
      { id: 'copy-text', label: '复制会话内容', icon: FileText, disabled: !thread.sessionId && !thread.messages.length },
      { id: 'copy-id', label: '复制会话 ID', icon: Copy, disabled: !thread.sessionId }
    ] },
    { type: 'separator' },
    { id: 'archive', label: '归档任务', icon: Archive, disabled: threadIsBusy(thread) }
  ]
  const project = menuProject.value
  if (project) {
    const items = props.threads.filter((thread) => thread.projectId === project.id && isRealThread(thread))
    const running = items.some((thread) => threadIsBusy(thread))
    const pinned = pinnedProjectIds.value.has(project.id)
    return [
      { id: 'pin-project', label: pinned ? '取消置顶' : '置顶', icon: pinned ? PinOff : Pin, shortcut: 'P' },
      { id: 'edit', label: '编辑', icon: Settings, shortcut: 'E' },
      { id: 'details', label: '项目详情', icon: Info },
      { type: 'separator' },
      { id: 'archive-all', label: '归档聊天', icon: Archive, shortcut: 'A', disabled: running || (project.loaded && items.every((thread) => thread.archived)) },
      { type: 'separator' },
      { id: 'delete-project', label: '移除项目', icon: X, disabled: running }
    ]
  }
  const items = props.threads.filter((thread) => !thread.projectId)
  return [
    { id: 'new', label: '新建任务', icon: SquarePen },
    { type: 'separator' },
    { id: 'archive-all', label: '归档全部任务…', icon: Archive, disabled: !items.length || items.some((thread) => threadIsBusy(thread)) }
  ]
})

function selectMenuAction(id: string): void {
  const thread = menuThread.value
  const project = menuProject.value
  menuKey.value = ''
  if (thread) {
    if (id === 'pin') togglePin(thread)
    else if (id === 'rename') emit('renameTask', thread)
    else if (id === 'settings') emit('taskSettings', thread)
    else if (id === 'fork') emit('forkTask', thread)
    else if (id === 'copy-text' || id === 'copy-id') emit('copyTask', thread, id === 'copy-id' ? 'id' : 'text')
    else if (id === 'archive') emit('archiveTask', thread)
  } else if (project) {
    if (id === 'pin-project') toggleProjectPin(project.id)
    else if (id === 'edit' || id === 'details') emit('openProjectProperties', project, id)
    else if (id === 'archive-all') emit('archiveProjectTasks', project)
    else if (id === 'delete-project') emit('deleteProject', project)
  } else {
    if (id === 'new') createTask()
    else if (id === 'archive-all') emit('archiveGlobalTasks')
  }
}

onBeforeUnmount(stopResize)
onBeforeUnmount(endDrag)

</script>

<template>
  <aside class="sidebar" aria-label="任务与项目">
    <div class="sidebar-brand-row">
      <div class="brand-lockup">
        <img :src="logoUrl" alt="" />
        <span>SeekClaw</span>
      </div>
      <div class="sidebar-header-actions">
        <slot name="search" />
        <button class="icon-button sidebar-toggle" type="button" title="隐藏侧栏 (Ctrl+B)" aria-label="隐藏侧栏"
          aria-expanded="true" @click="emit('toggleSidebar')">
          <PanelLeft :size="16" :stroke-width="1.7" aria-hidden="true" />
        </button>
      </div>
    </div>

    <div class="sidebar-scroll" @dragover="dragOver" @dragleave="dragLeave" @drop="drop" @dragend="endDrag">
      <section class="sidebar-section tasks-section">
        <div class="section-heading task-section-heading">
          <button class="task-section-toggle" type="button"
            aria-controls="sidebar-global-tasks" :aria-expanded="taskSectionExpanded" @click="taskSectionExpanded = !taskSectionExpanded">
            <ChevronRight class="section-disclosure" :class="{ expanded: taskSectionExpanded }" :size="14" />
            <span>任务</span>
          </button>
          <div class="section-heading-actions">
            <button class="icon-button compact" title="新建任务" @click="createTask()">
              <Plus :size="15" />
            </button>
            <button class="icon-button compact" data-sidebar-menu-trigger aria-label="任务菜单" :aria-expanded="menuKey === 'global'" @click.stop="toggleMenu('global', $event)">
              <MoreHorizontal :size="16" />
            </button>
          </div>
        </div>

        <div v-if="taskSectionExpanded" id="sidebar-global-tasks" class="task-list">
          <div v-for="thread in visibleGlobalThreads" :key="thread.id" class="thread-heading-row"
            :data-task-key="taskOrderKey(thread)" :data-pinned="isPinned(thread)" :aria-busy="movingThreadId === thread.id || undefined"
            :class="{ active: thread.id === activeThreadId, 'has-menu': menuKey === `thread:${thread.id}` }"
            @contextmenu.prevent="openContextMenu(`thread:${thread.id}`, $event)">
            <button class="thread-row" :title="showsTitleSkeleton(thread) ? '正在生成任务标题' : displayTitle(thread)"
              draggable="true" @dragstart="startDrag($event, { thread })"
              :aria-busy="showsTitleSkeleton(thread) || undefined" :aria-current="thread.id === activeThreadId ? 'page' : undefined"
              @click="emit('selectThread', thread.id)">
              <span v-if="showsTitleSkeleton(thread)" class="task-title-skeleton" role="status" aria-label="正在生成任务标题" />
              <span v-else class="thread-row-title">{{ displayTitle(thread) }}</span>
              <LoaderCircle v-if="showsTaskRunningIndicator(thread)" class="thread-running-spinner" :size="15" aria-label="运行中" />
            </button>
            <div class="thread-row-actions">
              <button class="icon-button compact thread-row-action"
                title="归档任务"
                aria-label="归档任务"
                @click.stop="emit('archiveTask', thread)">
                <Archive :size="14" />
              </button>
              <button class="icon-button compact thread-row-action"
                :class="{ 'pinned-active': isPinned(thread) }"
                :title="isPinned(thread) ? '取消置顶' : '置顶'"
                :aria-label="isPinned(thread) ? '取消置顶' : '置顶'"
                :aria-pressed="isPinned(thread)"
                @click.stop="togglePin(thread)">
                <Pin :size="14" />
              </button>
            </div>
          </div>
          <p v-if="visibleGlobalThreads.length === 0" class="project-empty">无任务</p>
        </div>
      </section>

      <section class="sidebar-section project-section">
        <div class="section-heading">
          <button class="task-section-toggle" type="button" aria-controls="sidebar-projects"
            :aria-expanded="projectSectionExpanded" @click="projectSectionExpanded = !projectSectionExpanded">
            <ChevronRight class="section-disclosure" :class="{ expanded: projectSectionExpanded }" :size="14" />
            <span>项目</span>
          </button>
          <button class="icon-button compact" title="添加项目" @click="emit('openWorkspace')">
            <Plus :size="15" />
          </button>
        </div>

        <div v-if="projectSectionExpanded" id="sidebar-projects" class="project-list">
          <div v-for="project in orderedProjects" :key="project.id" class="project-group"
            :data-project-id="project.id" :data-pinned="pinnedProjectIds.has(project.id)">
            <div class="project-heading-row" :class="{ 'has-menu': menuKey === `project:${project.id}` }"
              @contextmenu.prevent="openContextMenu(`project:${project.id}`, $event)">
              <button class="project-row" :title="projectWorkspaceFolders(project).join('\n')" :aria-expanded="expandedProjects.has(project.id)" :aria-controls="`project-tasks-${project.id}`"
                draggable="true" @dragstart="startDrag($event, { project })"
                @click="toggleProject(project.id)">
                <span class="project-row-icon" aria-hidden="true">
                  <Globe v-if="isSshWorkspacePath(project.path)" :size="16" />
                  <FolderOpen v-else-if="expandedProjects.has(project.id)" :size="17" />
                  <FolderClosed v-else :size="17" />
                </span>
                <span>{{ project.name }}</span>
                <LoaderCircle v-if="!expandedProjects.has(project.id) && projectHasRunningTask(project.id)"
                  class="thread-running-spinner" :size="15" aria-label="项目中有任务正在运行" />
              </button>
              <div class="project-row-actions">
                <button class="icon-button compact" :aria-label="`${project.name} 项目菜单`"
                  data-sidebar-menu-trigger
                  :aria-expanded="menuKey === `project:${project.id}`"
                  @click.stop="toggleMenu(`project:${project.id}`, $event)">
                  <MoreHorizontal :size="16" />
                </button>
                <button type="button" class="icon-button compact" title="新建会话"
                  :aria-label="`在 ${project.name} 中新建会话`" @click.stop="createTask(project.id)">
                  <SquarePen :size="15" />
                </button>
              </div>
            </div>

            <Transition name="project-collapse">
              <div v-if="expandedProjects.has(project.id)" :id="`project-tasks-${project.id}`" class="project-tasks">
                <div v-for="thread in visibleThreads(project.id)" :key="thread.id" class="thread-heading-row"
                  :data-task-key="taskOrderKey(thread)" :data-pinned="isPinned(thread)" :aria-busy="movingThreadId === thread.id || undefined"
                  :class="{ active: thread.id === activeThreadId, 'has-menu': menuKey === `thread:${thread.id}` }"
                  @contextmenu.prevent="openContextMenu(`thread:${thread.id}`, $event)">
                  <button class="thread-row" :title="showsTitleSkeleton(thread) ? '正在生成任务标题' : displayTitle(thread)"
                    draggable="true" @dragstart="startDrag($event, { thread })"
                    :aria-busy="showsTitleSkeleton(thread) || undefined" :aria-current="thread.id === activeThreadId ? 'page' : undefined"
                    @click="emit('selectThread', thread.id)">
                    <span v-if="showsTitleSkeleton(thread)" class="task-title-skeleton" role="status" aria-label="正在生成任务标题" />
                    <span v-else class="thread-row-title">{{ displayTitle(thread) }}</span>
                    <LoaderCircle v-if="showsTaskRunningIndicator(thread)" class="thread-running-spinner" :size="15" aria-label="运行中" />
                  </button>
                  <div class="thread-row-actions">
                    <button class="icon-button compact thread-row-action"
                      title="归档任务"
                      aria-label="归档任务"
                      @click.stop="emit('archiveTask', thread)">
                      <Archive :size="14" />
                    </button>
                    <button class="icon-button compact thread-row-action"
                      :class="{ 'pinned-active': isPinned(thread) }"
                      :title="isPinned(thread) ? '取消置顶' : '置顶'"
                      :aria-label="isPinned(thread) ? '取消置顶' : '置顶'"
                      :aria-pressed="isPinned(thread)"
                      @click.stop="togglePin(thread)">
                      <Pin :size="14" />
                    </button>
                  </div>
                </div>
                <p v-if="visibleThreads(project.id).length === 0" class="project-empty">
                  {{ project.loaded === false ? '正在读取任务…' : '无任务' }}
                </p>
              </div>
            </Transition>
          </div>

          <p v-if="projects.length === 0" class="empty-recent">添加一个项目以开始任务</p>
        </div>
      </section>
    </div>

    <slot name="footer" />

    <div
      class="sidebar-resize-handle"
      role="separator"
      aria-label="调整侧边栏宽度"
      aria-orientation="vertical"
      :aria-valuenow="width"
      :aria-valuemin="MIN_SIDEBAR_WIDTH"
      tabindex="0"
      title="拖拽调节侧边栏宽度，拖至最小时隐藏，双击重置"
      @pointerdown="startResize"
      @dblclick="emit('resetWidth')"
      @keydown="handleResizeKey"
    />
    <ContextMenu v-if="menuKey" :key="menuKey" :items="menuItems" :anchor="menuAnchor"
      :return-focus="menuReturnFocus" :label="menuThread ? '任务菜单' : menuProject ? '项目菜单' : '任务分组菜单'"
      @select="selectMenuAction" @close="menuKey = ''" />
  </aside>
</template>
