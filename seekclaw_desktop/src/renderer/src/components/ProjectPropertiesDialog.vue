<script setup lang="ts">
import { Folder, FolderOpen, FolderPlus, Globe, LoaderCircle, Monitor, Star, X } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { isSshWorkspacePath } from '../../../shared/ssh'
import { pathName, samePath } from '../app-helpers'
import { isForbiddenProjectPath } from '../project-paths'
import type { ProjectItem } from '../types'
import AppOverlay from './AppOverlay.vue'
import ProjectContextUsage from './ProjectContextUsage.vue'

const props = defineProps<{
  open: boolean
  project?: ProjectItem
  model?: string
  saving?: boolean
  saveError?: string
  userProfilePath?: string
}>()

const emit = defineEmits<{
  close: []
  save: [payload: { name: string; workspaceFolders: string[] }]
}>()

const maxNameLength = 80
const visible = computed(() => props.open && Boolean(props.project))
const dialog = ref<HTMLElement | null>(null)
const nameInput = ref<HTMLInputElement | null>(null)
const projectName = ref('')
const workspaceFolders = ref<string[]>([])
const folderError = ref('')
const openingFolder = ref(false)
const addingFolder = ref(false)
let previousFocus: HTMLElement | null = null
let workspaceRevision = 0

const workspacePath = computed(() => props.project?.path ?? '')
const workspaceLocation = computed(() => {
  if (isSshWorkspacePath(workspacePath.value)) return 'ssh'
  if (/^(?:[a-z]:[\\/]|\\\\|\/)/i.test(workspacePath.value)) return 'local'
  return null
})
const canOpenFolder = computed(() => workspaceLocation.value === 'local' && typeof window !== 'undefined'
  && Boolean(window.seekclaw?.openLink))
const canAddFolder = computed(() => workspaceLocation.value === 'local' && typeof window !== 'undefined'
  && Boolean(window.seekclaw?.selectWorkspace))
const normalizedName = computed(() => projectName.value.trim())
const nameTooLong = computed(() => projectName.value.length > maxNameLength)
const additionalFolders = computed(() => workspaceFolders.value.slice(1))
const foldersChanged = computed(() => {
  const original = props.project?.workspaceFolders ?? []
  return additionalFolders.value.length !== original.length
    || additionalFolders.value.some((folder, index) => !samePath(folder, original[index]))
})
const canSave = computed(() => visible.value && !props.saving && !nameTooLong.value
  && Boolean(normalizedName.value)
  && (normalizedName.value !== props.project?.name || foldersChanged.value))

function submit(event: KeyboardEvent | SubmitEvent): void {
  if ('isComposing' in event && event.isComposing) return
  event.preventDefault()
  if (canSave.value) emit('save', { name: normalizedName.value, workspaceFolders: [...additionalFolders.value] })
}

function addFolderPath(path: string): void {
  if (!path.trim()) return
  if (isForbiddenProjectPath(path, props.userProfilePath)) {
    folderError.value = '用户主目录和 SeekClaw 数据目录不能用作项目工作区。'
    return
  }
  if (workspaceFolders.value.some((folder) => samePath(folder, path))) {
    folderError.value = '该文件夹已在项目工作区中。'
    return
  }
  folderError.value = ''
  workspaceFolders.value = [...workspaceFolders.value, path]
}

async function addWorkspaceFolder(): Promise<void> {
  if (!visible.value || props.saving || addingFolder.value || !canAddFolder.value) return
  folderError.value = ''
  addingFolder.value = true
  try {
    const picked = await window.seekclaw.selectWorkspace()
    if (picked && visible.value) addFolderPath(picked)
  } catch {
    if (visible.value) folderError.value = '无法选择文件夹。'
  } finally {
    addingFolder.value = false
  }
}

function removeWorkspaceFolder(folder: string): void {
  if (samePath(folder, workspaceFolders.value[0])) return
  folderError.value = ''
  workspaceFolders.value = workspaceFolders.value.filter((item) => !samePath(item, folder))
}

function folderLocationLabel(folder: string): string {
  return isSshWorkspacePath(folder) ? 'SSH' : '此电脑'
}

async function openWorkspaceFolder(): Promise<void> {
  if (!visible.value || props.saving || !canOpenFolder.value || openingFolder.value) return
  const revision = workspaceRevision
  folderError.value = ''
  openingFolder.value = true
  try {
    const result = await window.seekclaw.openLink?.('.', workspacePath.value)
    if (revision === workspaceRevision && result && !result.ok) folderError.value = result.error || '无法打开工作区文件夹。'
  } catch {
    if (revision === workspaceRevision) folderError.value = '无法打开工作区文件夹。'
  } finally {
    if (revision === workspaceRevision) openingFolder.value = false
  }
}

function closeDialog(): void {
  if (visible.value && !props.saving) emit('close')
}

function restoreFocus(): void {
  const target = previousFocus
  const closingDialog = dialog.value
  previousFocus = null
  if (!target) return
  void nextTick(() => {
    const focused = document.activeElement
    if (!previousFocus && target.isConnected
      && (focused === document.body || !focused?.isConnected || closingDialog?.contains(focused))) {
      target.focus({ preventScroll: true })
    }
  })
}

function handleDialogKeydown(event: KeyboardEvent): void {
  if (event.isComposing) return
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    closeDialog()
    return
  }
  if (event.key !== 'Tab' || !dialog.value) return
  const controls = Array.from(dialog.value.querySelectorAll<HTMLElement>('button:not(:disabled), input:not(:disabled)'))
  const index = controls.indexOf(document.activeElement as HTMLElement)
  const last = controls.length - 1
  if (index === -1 || (event.shiftKey ? index === 0 : index === last)) {
    event.preventDefault()
    const target = controls[event.shiftKey ? last : 0] ?? dialog.value
    target.focus()
  }
}

function handleUnfocusedKeydown(event: KeyboardEvent): void {
  if (visible.value && document.activeElement === document.body) handleDialogKeydown(event)
}

watch(visible, (isVisible, _previous, onCleanup) => {
  if (typeof document === 'undefined') return
  if (isVisible) {
    const focused = document.activeElement
    previousFocus = focused instanceof HTMLElement && focused !== document.body ? focused : null
    document.addEventListener('keydown', handleUnfocusedKeydown)
    onCleanup(() => document.removeEventListener('keydown', handleUnfocusedKeydown))
  } else {
    restoreFocus()
  }
}, { immediate: true })
onBeforeUnmount(restoreFocus)

watch([visible, () => props.project?.id], ([isVisible], _previous, onCleanup) => {
  if (!isVisible) return
  projectName.value = props.project?.name ?? ''
  const folders = props.project ? [props.project.path, ...(props.project.workspaceFolders ?? [])] : []
  workspaceFolders.value = folders.filter((folder, index) => Boolean(folder)
    && folders.findIndex((item) => samePath(item, folder)) === index)
  addingFolder.value = false
  let current = true
  onCleanup(() => { current = false })
  void nextTick(() => {
    if (!current) return
    nameInput.value?.focus({ preventScroll: true })
    nameInput.value?.select()
  })
}, { immediate: true })

watch([visible, () => props.project?.id, workspacePath], (_values, _previous, onCleanup) => {
  folderError.value = ''
  openingFolder.value = false
  onCleanup(() => { workspaceRevision++ })
}, { immediate: true })
</script>

<template>
  <Transition name="modal-fade">
    <AppOverlay kind="modal" v-if="visible && project" class="modal-backdrop project-edit-backdrop" @mousedown.self.prevent="closeDialog">
      <form ref="dialog" class="project-properties-dialog project-edit-dialog" role="dialog" aria-modal="true"
        aria-labelledby="project-properties-title"
        :aria-busy="saving || undefined" tabindex="-1" @submit="submit" @keydown="handleDialogKeydown">
        <header class="project-edit-header">
          <div>
            <h2 id="project-properties-title">编辑项目</h2>
            <p>修改名称会保留原工作区和对话。</p>
          </div>
          <button type="button" class="project-edit-close" aria-label="关闭" :disabled="saving" @click="closeDialog">
            <X :size="18" aria-hidden="true" />
          </button>
        </header>

        <div class="project-edit-body">
          <div>
            <div class="project-edit-row">
              <label for="project-display-name">项目名称</label>
              <span id="project-name-count" class="project-edit-count">{{ projectName.length }}/{{ maxNameLength }}</span>
            </div>
            <input id="project-display-name" ref="nameInput" v-model="projectName" type="text" class="project-edit-name"
              :maxlength="maxNameLength" autocomplete="off" :readonly="saving" :aria-invalid="nameTooLong || undefined"
              :aria-describedby="nameTooLong ? 'project-name-count project-name-error' : 'project-name-count'"
              @keydown.enter="submit" />
            <p v-if="nameTooLong" id="project-name-error" class="project-edit-error" role="alert">项目名称最多 {{ maxNameLength }} 字。</p>
          </div>

          <section aria-labelledby="project-edit-workspace-title">
            <div class="project-edit-row project-edit-workspace-heading">
              <h3 id="project-edit-workspace-title" class="project-edit-workspace-label">
                工作区 <span v-if="workspaceFolders.length" class="project-edit-workspace-count">{{ workspaceFolders.length }}</span>
              </h3>
              <span v-if="workspaceLocation" class="project-edit-location">
                <Globe v-if="workspaceLocation === 'ssh'" :size="16" aria-hidden="true" />
                <Monitor v-else :size="16" aria-hidden="true" />
                {{ workspaceLocation === 'ssh' ? 'SSH' : '此电脑' }}
              </span>
            </div>
            <div v-if="workspaceFolders.length" class="project-edit-workspace">
              <div v-for="(folder, index) in workspaceFolders" :key="folder" class="project-edit-workspace-card">
                <Globe v-if="isSshWorkspacePath(folder)" :size="21" aria-hidden="true" />
                <Folder v-else :size="21" aria-hidden="true" />
                <div class="project-edit-folder">
                  <span class="project-edit-folder-name">{{ pathName(folder) }}</span>
                  <span class="project-edit-folder-path" :title="folder">{{ folder }}</span>
                </div>
                <span v-if="index === 0" class="project-edit-primary"><Star :size="13" fill="currentColor" aria-hidden="true" />主要</span>
                <template v-else>
                  <span class="project-edit-folder-location">{{ folderLocationLabel(folder) }}</span>
                  <button type="button" class="project-edit-remove-folder" :title="'移除文件夹'"
                    :aria-label="`移除文件夹：${pathName(folder)}`" :disabled="saving || addingFolder"
                    @click="removeWorkspaceFolder(folder)">
                    <X :size="15" aria-hidden="true" />
                  </button>
                </template>
              </div>
              <button type="button" class="project-edit-add-folder" :disabled="saving || addingFolder || !canAddFolder"
                :title="!canAddFolder && workspaceLocation === 'ssh' ? '远程项目暂不支持添加文件夹' : undefined"
                @click="addWorkspaceFolder">
                <LoaderCircle v-if="addingFolder" :size="15" class="spin" aria-hidden="true" />
                <FolderPlus v-else :size="16" aria-hidden="true" />
                {{ addingFolder ? '正在选择…' : '添加文件夹' }}
              </button>
            </div>
            <p v-else class="project-edit-hint">暂无主工作区。</p>
            <button v-if="canOpenFolder" type="button" class="project-edit-open-folder" :disabled="saving || openingFolder"
              @click="openWorkspaceFolder">
              <LoaderCircle v-if="openingFolder" :size="15" class="spin" aria-hidden="true" />
              <FolderOpen v-else :size="15" aria-hidden="true" />
              {{ openingFolder ? '正在打开…' : '打开文件夹' }}
            </button>
            <p v-if="folderError" class="project-edit-error" role="alert">{{ folderError }}</p>
          </section>

          <ProjectContextUsage :key="`${project.id}:${project.path}:${(project.workspaceFolders ?? []).join('|')}`"
            :project-id="project.id" :model="model" />
        </div>

        <footer class="project-edit-footer">
          <p v-if="saveError" class="project-edit-error project-edit-save-error" role="alert">{{ saveError }}</p>
          <button type="button" class="project-edit-cancel" :disabled="saving" @click="closeDialog">取消</button>
          <button type="submit" class="project-edit-save" :disabled="!canSave">
            <LoaderCircle v-if="saving" :size="14" class="spin" aria-hidden="true" />
            {{ saving ? '保存中…' : '保存更改' }}
          </button>
        </footer>
      </form>
    </AppOverlay>
  </Transition>
</template>

<style scoped>
.project-edit-backdrop { padding: clamp(10px, 3vw, 20px); }

.project-edit-dialog {
  --edit-padding: clamp(16px, 4vw, 24px);
  display: flex;
  flex-direction: column;
  width: min(100%, 640px);
  max-height: 100%;
  min-height: 0;
  overflow: hidden;
  border: 1px solid var(--border);
  border-radius: calc(var(--radius-dialog) + 6px);
  background: var(--surface-raised);
  box-shadow: var(--dialog-shadow);
  color: var(--text);
  font-family: var(--font-sans);
  font-size: var(--text-base);
  line-height: 1.4;
}

.project-edit-header,
.project-edit-footer,
.project-edit-row { display: flex; gap: 8px; align-items: center; }

.project-edit-header {
  flex: none;
  align-items: flex-start;
  justify-content: space-between;
  padding: var(--edit-padding) var(--edit-padding) 14px;
}

.project-edit-header h2 { margin: 0; font-size: var(--text-xl); font-weight: var(--font-weight-bold); line-height: 1.25; }
.project-edit-header p, .project-edit-hint { margin: 5px 0 0; color: var(--text-muted); font-size: var(--text-sm-plus); }
.project-edit-dialog button { border: 0; font: inherit; }
.project-edit-dialog button:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
.project-edit-dialog svg { flex-shrink: 0; }

.project-edit-close {
  display: grid;
  flex: none;
  place-items: center;
  width: 32px;
  height: 32px;
  margin: -4px -4px 0 0;
  padding: 0;
  border-radius: var(--radius-control);
  background: transparent;
  color: var(--text-muted);
}

.project-edit-close:hover:not(:disabled), .project-edit-cancel:hover:not(:disabled) { background: var(--surface-hover); color: var(--text); }

.project-edit-body {
  display: grid;
  gap: 16px;
  min-height: 0;
  padding: 2px var(--edit-padding) 6px;
  overflow-y: auto;
  overscroll-behavior: contain;
}

.project-edit-body > * { min-width: 0; }
.project-edit-row { justify-content: space-between; margin-bottom: 6px; font-weight: var(--font-weight-medium); }
.project-edit-count { color: var(--text-muted); font-size: var(--text-sm); font-weight: var(--font-weight-normal); font-variant-numeric: tabular-nums; }

.project-edit-name {
  display: block;
  width: 100%;
  min-width: 0;
  padding: 9px 13px;
  border: 0;
  border-radius: var(--radius-popover);
  background: var(--ui-inset);
  color: var(--text);
  font: inherit;
  font-size: var(--text-lg);
}

.project-edit-name:focus-visible { outline: 2px solid color-mix(in oklab, var(--accent) 55%, transparent); outline-offset: -2px; }
.project-edit-name[aria-invalid='true'] { outline: 1px solid var(--danger-text); outline-offset: -1px; }
.project-edit-error { margin: 7px 0 0; color: var(--danger-text); font-size: var(--text-sm-plus); overflow-wrap: anywhere; }

.project-edit-workspace-heading { flex-wrap: wrap; }
.project-edit-workspace-label, .project-edit-location, .project-edit-primary { display: inline-flex; align-items: center; gap: 6px; }
.project-edit-workspace-label { margin: 0; font: inherit; }
.project-edit-workspace-count, .project-edit-location, .project-edit-primary { color: var(--text-secondary); font-size: var(--text-sm-plus); font-weight: var(--font-weight-normal); }
.project-edit-workspace-count, .project-edit-location { border-radius: 999px; }
.project-edit-workspace-count { display: grid; place-items: center; min-width: 21px; min-height: 21px; padding: 0 4px; background: var(--surface-active); }
.project-edit-location { min-width: 0; max-width: 100%; padding: 5px 9px; background: var(--surface-hover); }

.project-edit-workspace { display: grid; gap: 4px; padding: 4px; border-radius: calc(var(--radius-popover) + 4px); background: var(--surface-subtle); }
.project-edit-workspace-card { display: flex; align-items: center; gap: 12px; padding: 9px 11px; border-radius: var(--radius-popover); background: var(--ui-inset); }
.project-edit-workspace-card + .project-edit-workspace-card { border-top-left-radius: 0; border-top-right-radius: 0; border-top: 1px solid var(--ui-border-subtle, var(--border)); }
.project-edit-folder { display: grid; flex: 1; gap: 2px; min-width: 0; }
.project-edit-folder-name { font-weight: var(--font-weight-medium); }
.project-edit-folder-path, .project-edit-folder-name { overflow-wrap: anywhere; }
.project-edit-folder-path { color: var(--text-muted); font-size: var(--text-sm-plus); }
.project-edit-primary { flex: none; }
.project-edit-folder-location { flex: none; color: var(--text-muted); font-size: var(--text-sm-plus); }
.project-edit-remove-folder {
  display: grid;
  flex: none;
  place-items: center;
  width: 28px;
  height: 28px;
  padding: 0;
  border-radius: var(--radius-control);
  background: transparent;
  color: var(--text-muted);
}
.project-edit-remove-folder:hover:not(:disabled) { background: var(--surface-hover); color: var(--text); }
.project-edit-add-folder {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  min-height: 36px;
  padding: 7px 11px;
  border-radius: var(--radius-popover);
  background: transparent;
  color: var(--text-secondary);
  text-align: start;
}
.project-edit-add-folder:hover:not(:disabled) { background: var(--surface-hover); color: var(--text); }
.project-edit-add-folder:disabled { opacity: .6; }

.project-edit-open-folder {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 28px;
  margin-top: 4px;
  padding: 3px 7px;
  border-radius: var(--radius-control);
  background: transparent;
  color: var(--text-secondary);
}

.project-edit-open-folder:hover:not(:disabled) { background: var(--surface-hover); color: var(--text); }
.project-edit-open-folder:disabled, .project-edit-close:disabled, .project-edit-cancel:disabled { opacity: .6; }

.project-edit-footer { flex: none; justify-content: flex-end; flex-wrap: wrap; padding: 10px var(--edit-padding) var(--edit-padding); }
.project-edit-save-error { margin: 0; flex: 0 0 100%; }
.project-edit-cancel, .project-edit-save { display: inline-flex; align-items: center; justify-content: center; gap: 6px; min-height: 38px; padding: 8px 14px; border-radius: var(--radius-popover); }
.project-edit-cancel { background: transparent; color: var(--text-muted); }
.project-edit-save { background: var(--accent); color: var(--accent-foreground); }
.project-edit-save:hover:not(:disabled) { background: color-mix(in oklab, var(--accent) 86%, var(--surface-raised)); }
.project-edit-save:disabled { background: var(--surface-active); color: var(--text-muted); }

@media (max-height: 500px) {
  .project-edit-dialog { --edit-padding: 14px; }
  .project-edit-header { padding-bottom: 10px; }
  .project-edit-body { gap: 12px; }
  .project-edit-footer { padding-top: 8px; }
}
</style>
