<script setup lang="ts">
import { Archive, FolderOpen, RotateCcw, Save, X } from '@lucide/vue'
import { nextTick, onMounted, ref, watch } from 'vue'
import type { ProjectItem, ThreadItem } from '../types'
import AppOverlay from './AppOverlay.vue'

const props = withDefaults(defineProps<{
  open: boolean
  thread?: ThreadItem
  project?: ProjectItem
  worktreeBusy?: boolean
  worktreeError?: string
  worktreesEnabled?: boolean
  renameOnly?: boolean
}>(), { renameOnly: false, worktreesEnabled: true })

const emit = defineEmits<{
  close: []
  saveTitle: [title: string]
  archive: []
  restore: []
  worktree: [action: 'create' | 'archive' | 'restore', baseRef: string]
}>()

const title = ref('')
const titleInput = ref<HTMLInputElement | null>(null)
const baseRef = ref('HEAD')

function focusTitle(): void {
  if (!props.open || !props.renameOnly) return
  void nextTick(() => {
    if (!props.open || !props.renameOnly) return
    titleInput.value?.focus({ preventScroll: true })
    titleInput.value?.select()
  })
}

watch(() => [props.open, props.thread?.id, props.renameOnly] as const, () => {
  if (props.open) {
    title.value = props.thread?.title ?? ''
    focusTitle()
  }
}, { immediate: true })
onMounted(focusTitle)

function save(): void {
  const value = title.value.trim()
  if (!value) return
  emit('saveTitle', value)
}

function showWorkspace(): void {
  const path = props.thread?.executionWorkspace || props.project?.path
  if (path) void window.seekclaw.showItemInFolder(path)
}

function handleTitleKeydown(event: KeyboardEvent): void {
  if (event.key !== 'Enter' || event.isComposing) return
  event.preventDefault()
  save()
}

function handleDialogKeydown(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || event.isComposing) return
  event.preventDefault()
  event.stopPropagation()
  emit('close')
}
</script>

<template>
  <Transition name="modal-fade">
    <AppOverlay kind="modal" v-if="open && thread" class="modal-backdrop task-settings-backdrop" @mousedown.self="emit('close')">
      <section class="task-settings-dialog" :class="{ 'rename-only': renameOnly }" role="dialog" aria-modal="true" aria-labelledby="task-settings-title" @keydown="handleDialogKeydown">
      <header class="task-settings-header">
        <div>
          <h2 id="task-settings-title">{{ renameOnly ? '重命名任务' : '任务设置' }}</h2>
        </div>
        <button class="icon-button" title="关闭" aria-label="关闭" @click="emit('close')"><X :size="18" /></button>
      </header>

      <div class="task-settings-body">
        <label class="task-settings-field">
          <span>标题</span>
          <input ref="titleInput" v-model="title" aria-label="任务标题" maxlength="120" @keydown="handleTitleKeydown" />
        </label>

        <template v-if="!renameOnly">
        <div class="task-settings-field">
          <span>工作目录</span>
          <div class="workspace-path-control">
            <input aria-label="工作目录" :value="thread.executionWorkspace || project?.path || '无工作目录（任务）'" readonly />
            <button v-if="project" class="secondary-button" @click="showWorkspace">
              <FolderOpen :size="16" />打开
            </button>
          </div>
          <small>{{ project ? '工作目录由所属项目决定，避免任务在项目之间意外漂移。' : '任务不绑定项目，但可以正常读写文件和运行终端，只是没有固定的项目工作目录。' }}</small>
        </div>
        <div v-if="project" class="task-settings-field">
          <span>Git worktree 隔离</span>
          <template v-if="!thread.worktree">
            <template v-if="worktreesEnabled">
              <input v-model="baseRef" aria-label="起始 Git 引用" placeholder="HEAD 或分支名" :disabled="worktreeBusy || thread.running" />
              <small>从指定提交创建独立工作目录。项目中的未提交改动不会复制。</small>
              <button class="secondary-button" :disabled="worktreeBusy || thread.running || !baseRef.trim()" @click="emit('worktree', 'create', baseRef.trim())">创建隔离工作目录</button>
            </template>
            <small v-else>Git worktree 已在高级设置中禁用。</small>
          </template>
          <template v-else>
            <small>{{ thread.worktree.status === 'active' ? '正在使用独立工作目录' : '隔离工作目录已归档或不可用' }}</small>
            <button class="secondary-button" :disabled="worktreeBusy || thread.running || (thread.worktree.status !== 'active' && !worktreesEnabled)" @click="emit('worktree', thread.worktree.status === 'active' ? 'archive' : 'restore', baseRef)">
              {{ worktreeBusy ? '处理中…' : thread.worktree.status === 'active' ? '保存快照并归档工作目录' : '恢复工作目录' }}
            </button>
            <small v-if="thread.worktree.status !== 'active' && !worktreesEnabled">Git worktree 已在高级设置中禁用，启用后可恢复。</small>
          </template>
          <small v-if="worktreeError" role="alert">{{ worktreeError }}</small>
        </div>
        </template>
      </div>

      <footer class="task-settings-footer">
        <div v-if="!renameOnly" class="task-danger-actions">
          <button v-if="thread.archived" class="secondary-button" @click="emit('restore')"><RotateCcw :size="16" />恢复</button>
          <button v-else class="secondary-button" @click="emit('archive')"><Archive :size="16" />归档</button>
        </div>
        <button v-else class="secondary-button" @click="emit('close')">取消</button>
        <button class="secondary-button primary-action" :disabled="!title.trim()" @click="save"><Save v-if="!renameOnly" :size="16" />{{ renameOnly ? '保存' : '保存标题' }}</button>
      </footer>
      </section>
    </AppOverlay>
  </Transition>
</template>

<style scoped>
.task-settings-dialog.rename-only { width: min(420px, calc(100vw - 32px)); }
.rename-only .task-settings-footer { justify-content: flex-end; gap: 8px; }
</style>
