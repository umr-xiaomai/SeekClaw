<script setup lang="ts">
import {
  Archive,
  ArrowLeft,
  Folder,
  Globe2,
  RotateCcw,
  Search,
  Trash2
} from '@lucide/vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { ProjectItem, ThreadItem } from '../types'
import type { ArchiveDeletion } from '../thread-actions'
import SelectMenu from './SelectMenu.vue'
import TwoPaneLayout from './TwoPaneLayout.vue'

const props = withDefaults(defineProps<{
  open: boolean
  embedded?: boolean
  active?: boolean
  backLabel?: string
  projects: ProjectItem[]
  threads: ThreadItem[]
  archiveDeletion: ArchiveDeletion
}>(), { active: true })

const emit = defineEmits<{
  close: []
  selectThread: [id: string]
  restoreTask: [thread: ThreadItem]
  deleteTask: [thread: ThreadItem]
  deleteAll: []
}>()

type TaskFilter = 'all' | 'global' | 'project'

const query = ref('')
const taskFilter = ref<TaskFilter>('all')
const projectFilter = ref('all')
const projectScopePrefix = 'project:'
const archiveScope = computed<string>({
  get: () => taskFilter.value === 'project' ? `${projectScopePrefix}${projectFilter.value}` : taskFilter.value,
  set: (value) => {
    if (value === 'all' || value === 'global') {
      taskFilter.value = value
      projectFilter.value = 'all'
    } else if (value.startsWith(projectScopePrefix)) {
      taskFilter.value = 'project'
      projectFilter.value = value.slice(projectScopePrefix.length)
    }
  }
})

const archivedThreads = computed(() => {
  const normalized = query.value.trim().toLocaleLowerCase()
  return props.threads
    .filter((thread) => thread.archived)
    .filter((thread) => {
      if (taskFilter.value === 'global' && thread.projectId) return false
      if (taskFilter.value === 'project' && !thread.projectId) return false
      if (projectFilter.value !== 'all' && thread.projectId !== projectFilter.value) return false
      return !normalized || thread.title.toLocaleLowerCase().includes(normalized)
    })
    .sort((left, right) => right.updatedAt - left.updatedAt)
})

const archiveGroups = computed(() => {
  const groups = new Map<string, { id: string; name: string; path?: string; threads: ThreadItem[] }>()
  archivedThreads.value.forEach((thread) => {
    const project = props.projects.find((item) => item.id === thread.projectId)
    const id = project?.id ?? 'global'
    const existing = groups.get(id)
    if (existing) {
      existing.threads.push(thread)
      return
    }
    groups.set(id, {
      id,
      name: project?.name ?? '任务 · 未绑定项目',
      path: project?.path,
      threads: [thread]
    })
  })
  return [...groups.values()]
})

const archivedCount = computed(() => props.threads.filter((thread) => thread.archived).length)
const deletionPending = computed(() => props.archiveDeletion.phase !== 'idle')
const deletionFailures = computed(() => props.threads.flatMap(thread => {
  const reason = thread.archived && props.archiveDeletion.failures.get(thread.id)
  return reason ? [reason] : []
}))
const globalArchivedCount = computed(() => props.threads.filter((thread) => thread.archived && !thread.projectId).length)

const projectGroupsWithCount = computed(() => {
  return props.projects.map((project) => {
    const count = props.threads.filter((thread) => thread.archived && thread.projectId === project.id).length
    return {
      id: project.id,
      name: project.name,
      path: project.path,
      count
    }
  }).filter((item) => item.count > 0 || (props.embedded && archiveScope.value === `${projectScopePrefix}${item.id}`))
})

const archiveScopeOptions = computed(() => [
  { value: 'all', label: `全部任务（${archivedCount.value}）` },
  { value: 'global', label: `未绑定项目（${globalArchivedCount.value}）` },
  ...projectGroupsWithCount.value.map((item) => ({
    value: `${projectScopePrefix}${item.id}`,
    label: `${item.name}（${item.count}）`
  }))
])

const activeCategoryTitle = computed(() => {
  if (taskFilter.value === 'global') return '未绑定项目任务'
  if (taskFilter.value === 'project' && projectFilter.value !== 'all') {
    const proj = props.projects.find((p) => p.id === projectFilter.value)
    return proj ? `${proj.name} 任务` : '项目任务'
  }
  return '全部已归档任务'
})

function formatDate(timestamp: number): string {
  const date = new Date(timestamp)
  const pad = (value: number): string => String(value).padStart(2, '0')
  return `${date.getFullYear()}年${date.getMonth() + 1}月${date.getDate()}日，${pad(date.getHours())}:${pad(date.getMinutes())}`
}

function closeOnEscape(event: KeyboardEvent): void {
  if (props.open && props.active && !event.defaultPrevented && event.key === 'Escape') emit('close')
}

watch(() => props.open, (open) => {
  if (open) {
    query.value = ''
    taskFilter.value = 'all'
    projectFilter.value = 'all'
  }
})

onMounted(() => document.addEventListener('keydown', closeOnEscape))
onBeforeUnmount(() => document.removeEventListener('keydown', closeOnEscape))
</script>

<template>
  <div v-show="open" class="archived-tasks-workbench embedded-page workspace-destination"
    :class="{ 'is-embedded': embedded }" role="region" :aria-label="embedded ? '归档任务' : undefined"
    :aria-labelledby="embedded ? undefined : 'archived-title'">
    <TwoPaneLayout
      v-if="open"
      :embedded="embedded"
      storage-key="seekclaw-archived-sidebar-width"
      :default-width="275"
      :min-width="200"
      :max-width="480"
      :can-collapse="false"
      aria-label="已归档导航"
    >
      <template #back>
        <div class="archived-nav-header workspace-page-back-control">
          <button class="page-back-button" type="button" :title="backLabel ?? '返回应用'" :aria-label="backLabel ?? '返回应用'" @click="emit('close')">
            <ArrowLeft :size="16" />
            <span>{{ backLabel ?? '返回应用' }}</span>
          </button>
        </div>
      </template>

      <template #sidebar>
        <div class="archived-nav">
          <div id="archived-title" class="archived-nav-group-title">
            已归档
          </div>

          <div class="archived-sidebar-search">
            <Search :size="15" />
            <input v-model="query" placeholder="搜索已归档..." aria-label="搜索已归档" />
          </div>

          <div class="archived-nav-list">
            <button
              class="archived-nav-item"
              :class="{ active: taskFilter === 'all' && projectFilter === 'all' }"
              :aria-pressed="taskFilter === 'all' && projectFilter === 'all'"
              @click="taskFilter = 'all'; projectFilter = 'all'"
            >
              <Archive :size="16" />
              <span class="nav-item-title">全部任务</span>
              <span class="nav-item-badge">{{ archivedCount }}</span>
            </button>

            <button
              class="archived-nav-item"
              :class="{ active: taskFilter === 'global' }" :aria-pressed="taskFilter === 'global'"
              @click="taskFilter = 'global'; projectFilter = 'all'"
            >
              <Globe2 :size="16" />
              <span class="nav-item-title">未绑定项目</span>
              <span class="nav-item-badge">{{ globalArchivedCount }}</span>
            </button>

            <template v-if="projectGroupsWithCount.length > 0">
              <div class="archived-nav-section-label">
                项目分类
              </div>

              <button
                v-for="item in projectGroupsWithCount"
                :key="item.id"
                class="archived-nav-item"
                :class="{ active: taskFilter === 'project' && projectFilter === item.id }"
                :aria-pressed="taskFilter === 'project' && projectFilter === item.id"
                @click="taskFilter = 'project'; projectFilter = item.id"
              >
                <Folder :size="16" />
                <span class="nav-item-title" :title="item.name">{{ item.name }}</span>
                <span class="nav-item-badge">{{ item.count }}</span>
              </button>
            </template>
          </div>

          <div class="archived-nav-footer">
            <button
              class="archived-delete-all-btn"
              :disabled="archivedCount === 0 || deletionPending"
              title="强制删除全部归档任务及关联工作树"
              @click="emit('deleteAll')"
            >
              <Trash2 :size="15" />
              <span>全部删除</span>
            </button>
          </div>
        </div>
      </template>

      <template #heading>
        <h3 class="workspace-page-title" :title="activeCategoryTitle">{{ activeCategoryTitle }}</h3>
        <span class="archived-count-tag">{{ archivedThreads.length }} 个任务</span>
      </template>

      <template #embedded-controls>
        <div class="archived-embedded-controls">
          <SelectMenu
            v-model="archiveScope"
            class="archived-scope-select"
            label="按项目筛选归档任务"
            :options="archiveScopeOptions"
            :disabled="!active"
          />
          <div class="archived-sidebar-search">
            <Search :size="15" />
            <input v-model="query" type="search" placeholder="搜索已归档..." aria-label="搜索已归档" />
          </div>
          <button type="button" class="archived-delete-all-btn" :disabled="archivedCount === 0 || deletionPending"
            title="强制删除全部归档任务及关联工作树" @click="emit('deleteAll')">
            <Trash2 :size="15" />
            <span>全部删除</span>
          </button>
        </div>
      </template>

      <div class="archived-main">
        <div v-if="archiveDeletion.phase === 'deleting'" class="archive-status" role="status">正在删除归档任务…</div>
        <div v-else-if="deletionFailures.length" class="archive-status" role="alert">
          {{ deletionFailures.length }} 个任务未删除。{{ deletionFailures.length === 1 ? deletionFailures[0] : '' }}
        </div>
        <div class="archived-list-scroll">
          <div v-if="archiveGroups.length === 0" class="archived-empty">
            <Archive :size="32" />
            <strong>{{ archivedCount === 0 ? '还没有已归档任务' : '没有匹配的任务' }}</strong>
            <span>{{ archivedCount === 0 ? '归档后的任务会出现在这里。' : '试试其他搜索词或筛选条件。' }}</span>
          </div>

          <section v-for="group in archiveGroups" :key="group.id" class="archive-group">
            <header class="archive-group-header">
              <div class="archive-group-title">
                <Globe2 v-if="group.id === 'global'" :size="16" />
                <Folder v-else :size="16" />
                <div>
                  <strong>{{ group.name }}</strong>
                  <small v-if="group.path">{{ group.path }}</small>
                </div>
              </div>
              <div class="archive-group-meta">
                <span>{{ group.threads.length }} 个任务</span>
              </div>
            </header>

            <div class="archive-task-card">
              <article v-for="thread in group.threads" :key="thread.id" class="archive-task-row">
                <button class="archive-task-main" :title="thread.title" @click="emit('selectThread', thread.id)">
                  <strong>{{ thread.title }}</strong>
                  <time>{{ formatDate(thread.updatedAt) }}</time>
                  <span v-if="deletionFailures.length > 1 && archiveDeletion.failures.has(thread.id)" class="archive-row-error">
                    {{ archiveDeletion.failures.get(thread.id) }}
                  </span>
                </button>
                <div class="archive-task-actions">
                  <button class="icon-button compact archive-row-delete" :title="`强制删除任务“${thread.title}”及关联工作树`" :aria-label="`强制删除任务“${thread.title}”及关联工作树`"
                    :disabled="deletionPending" @click.stop="emit('deleteTask', thread)">
                    <Trash2 :size="16" />
                  </button>
                  <button class="archive-restore-button" :disabled="deletionPending" @click.stop="emit('restoreTask', thread)">
                    <RotateCcw :size="15" />恢复任务
                  </button>
                </div>
              </article>
            </div>
          </section>
        </div>
      </div>
    </TwoPaneLayout>
  </div>
</template>

<style scoped>
.archived-tasks-workbench.embedded-page {
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 0;
  border: 0;
  border-radius: 0;
  box-shadow: none;
  background: transparent;
  overflow: hidden;
}

.archived-tasks-workbench.is-embedded {
  container: workbench-content / inline-size;
  display: flex;
  flex: 1 1 auto;
  flex-direction: column;
  min-height: 0;
}

.is-embedded :deep(.two-pane-embedded),
.is-embedded .archived-main {
  flex: 1 1 0;
  min-height: 0;
}

.archived-embedded-controls {
  display: flex;
  flex: 0 0 auto;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  padding: 4px var(--workspace-inset) 12px;
}

.archived-scope-select {
  flex: 0 1 auto;
  max-width: min(100%, 240px);
}

.archived-embedded-controls .archived-sidebar-search {
  flex: 1 1 180px;
  min-width: 0;
  margin: 0;
}

.archived-embedded-controls .archived-delete-all-btn {
  width: auto;
  margin-inline-start: auto;
}

.archived-nav {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  padding: 12px 12px 16px;
  overflow-y: auto;
  user-select: none;
  box-sizing: border-box;
}

.archived-nav-header {
  margin-bottom: 8px;
}

.archived-nav .page-back-button {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  height: 34px;
  padding: 0 10px;
  color: var(--text-secondary);
  font-size: 13px;
  font-weight: 500;
  background: transparent;
  border: none;
  border-radius: 8px;
  box-sizing: border-box;
  cursor: pointer;
  transition: background-color 140ms ease, color 140ms ease;
}

.archived-nav .page-back-button:hover {
  color: var(--text);
  background: color-mix(in srgb, var(--surface-hover) 76%, transparent);
}

.archived-nav-group-title {
  padding: 8px 10px 6px;
  color: var(--text-muted);
  font-size: 11.5px;
  font-weight: 600;
  letter-spacing: 0.02em;
}

.archived-sidebar-search {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 34px;
  padding: 0 10px;
  margin: 4px 0 10px;
  background: transparent;
  border: 1px solid var(--border);
  border-radius: var(--radius-control, 8px);
  color: var(--text-secondary);
}

.archived-sidebar-search input {
  flex: 1;
  min-width: 0;
  border: none;
  background: transparent;
  color: var(--text);
  font-size: 13px;
  outline: none;
}

.archived-nav-list {
  display: flex;
  flex-direction: column;
  gap: 3px;
  flex: 1 1 auto;
  overflow-y: auto;
}

.archived-nav-item {
  display: flex;
  align-items: center;
  width: 100%;
  min-height: 36px;
  gap: 10px;
  padding: 0 10px;
  color: var(--text-secondary);
  font-size: 13px;
  font-weight: 450;
  text-align: left;
  background: transparent;
  border: none;
  border-radius: 8px;
  box-sizing: border-box;
  cursor: pointer;
  transition: background-color 140ms ease, color 140ms ease;
}

.archived-nav-item:hover {
  color: var(--text);
  background: color-mix(in srgb, var(--surface-hover) 75%, transparent);
}

.archived-nav-item.active {
  color: var(--text);
  background: var(--surface-active);
}

.nav-item-title {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.nav-item-badge {
  flex: 0 0 auto;
  padding: 2px 7px;
  border-radius: 10px;
  background: color-mix(in srgb, var(--text) 8%, transparent);
  color: var(--text-secondary);
  font-size: 11px;
  font-weight: 550;
}

.archived-nav-section-label {
  padding: 12px 10px 4px;
  color: var(--text-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.02em;
}

.archived-nav-footer {
  padding-top: 10px;
  margin-top: auto;
  border-top: 1px solid color-mix(in srgb, var(--border) 60%, transparent);
}

.archived-delete-all-btn {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  width: 100%;
  height: 32px;
  padding: 0 10px;
  color: var(--danger);
  font-size: 12.5px;
  font-weight: 500;
  background: transparent;
  border: 1px solid color-mix(in srgb, var(--danger) 30%, transparent);
  border-radius: 7px;
  cursor: pointer;
  transition: background-color 140ms ease;
}

.archived-delete-all-btn:hover:not(:disabled) {
  background: color-mix(in srgb, var(--danger) 10%, transparent);
}

.archived-delete-all-btn:disabled,
.archive-task-actions button:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

.archived-main {
  min-width: 0;
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  overflow: hidden;
  background: var(--surface);
}

.archive-status {
  margin: 0 var(--workspace-inset, 28px) 8px;
  color: var(--text-secondary);
  font-size: 13px;
  line-height: 1.5;
  overflow-wrap: anywhere;
}

.archive-status[role="alert"],
.archive-row-error {
  color: var(--danger);
  overflow-wrap: anywhere;
}

.archive-row-error {
  font-size: 12px;
}

.archived-content-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 12px 16px;
  padding: 20px 28px;
  border-bottom: 1px solid var(--border);
}

.archived-content-title {
  min-width: 0;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
}

.archived-content-title h3 {
  min-width: 0;
  overflow-wrap: anywhere;
  margin: 0;
  font-size: 18px;
  font-weight: 600;
  letter-spacing: -0.01em;
}

.archived-count-tag {
  padding: 3px 8px;
  border-radius: 12px;
  background: color-mix(in srgb, var(--text) 7%, transparent);
  color: var(--text-secondary);
  font-size: 12px;
}

.archived-list-scroll {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  padding: 20px 28px 40px;
}

.archived-empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  min-height: 260px;
  padding: 48px 16px;
  color: var(--text-secondary);
  text-align: center;
  line-height: 1.6;
}

.archive-group {
  margin-bottom: 24px;
}

.archive-group-header {
  min-width: 0;
  gap: 12px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 10px;
}

.archive-group-title {
  min-width: 0;
  flex: 1;
  display: flex;
  align-items: center;
  gap: 8px;
  color: var(--text);
}

.archive-group-title strong {
  font-size: 13px;
  font-weight: 600;
  display: block;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.archive-group-title small {
  color: var(--text-muted);
  display: block;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 11px;
  margin-top: 3px;
}

.archive-group-meta {
  color: var(--text-muted);
  font-size: 12px;
}

.archive-task-card {
  display: flex;
  flex-direction: column;
  background: transparent;
  border: 1px solid var(--border);
  border-radius: var(--radius-popover, 12px);
  overflow: hidden;
}

.archive-task-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  padding: 12px 16px;
  border-bottom: 1px solid var(--border);
  transition: background-color 140ms ease;
}

.archive-task-row:last-child {
  border-bottom: none;
}

.archive-task-row:hover {
  background: color-mix(in srgb, var(--surface-hover) 50%, transparent);
}

.archive-task-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 4px;
  background: transparent;
  border: none;
  padding: 0;
  cursor: pointer;
  text-align: left;
}

.archive-task-main strong {
  color: var(--text);
  font-size: 14px;
  font-weight: 550;
  max-width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.archive-task-main time {
  color: var(--text-muted);
  font-size: 12px;
}

.archive-task-actions {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: 0 0 auto;
}

.archive-restore-button {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 32px;
  padding: 0 10px;
  color: var(--text);
  font-size: 12px;
  background: transparent;
  border: 1px solid var(--border);
  border-radius: 6px;
  cursor: pointer;
  transition: background-color 140ms ease, border-color 140ms ease;
}

.archive-restore-button:hover {
  background: var(--surface-hover);
  border-color: var(--border-strong);
}

.archive-row-delete {
  color: var(--text-muted);
}

.archive-row-delete:hover {
  color: var(--danger);
  background: color-mix(in srgb, var(--danger) 10%, transparent);
}

.archived-sidebar-search:focus-within {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px var(--accent-soft);
}

.archive-group-title > div { min-width: 0; }
.archive-group-title > svg, .archived-nav-item > svg { flex-shrink: 0; }
.archive-group-meta { flex-shrink: 0; white-space: nowrap; }
.archived-count-tag { white-space: nowrap; }
.archived-empty strong { color: var(--text); font-size: 15px; font-weight: 600; }

@container workbench-content (max-width: 560px) {
  .archived-content-header { padding: 18px; }
  .archived-list-scroll { padding: 18px 18px 32px; }
  .archive-task-row { align-items: stretch; flex-direction: column; gap: 12px; padding: 14px; }
  .archive-task-actions { justify-content: flex-end; }
  .archive-group-header { align-items: flex-start; }
}

@container workbench-layout (max-width: 580px) {
  .archived-nav { padding-inline: 8px; }
  .archived-nav-item { gap: 6px; padding-inline: 8px; }
  .nav-item-badge { padding-inline: 5px; }
}
</style>
