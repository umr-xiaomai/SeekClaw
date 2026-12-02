<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { Check, ChevronDown, Folder, FolderPlus, Globe, Monitor, Plus, X } from '@lucide/vue'
import { formatSshWorkspacePath, type SshConnectionInfo } from '../../../shared/ssh'
import { pathName } from '../app-helpers'
import AppOverlay from './AppOverlay.vue'
import SshFolderPickerDialog from './SshFolderPickerDialog.vue'

const props = defineProps<{
  open: boolean
  sshConnections: SshConnectionInfo[]
  initialSshId?: string | null
  sshDialogOpen?: boolean
}>()

const emit = defineEmits<{
  close: []
  create: [payload: { name: string; path: string }]
  addSsh: []
}>()

type ProjectSource = 'local' | 'remote'

const maxNameLength = 80
const projectName = ref('')
const source = ref<ProjectSource>('local')
const selectedHostId = ref<string | null>(null)
const selectedFolderPath = ref('')
const hostMenuOpen = ref(false)
const nameInput = ref<HTMLInputElement | null>(null)
const hostSelector = ref<HTMLElement | null>(null)
const hostTrigger = ref<HTMLButtonElement | null>(null)
const folderButton = ref<HTMLButtonElement | null>(null)
const sshFolderPickerOpen = ref(false)
const otherDialogOpen = computed(() => sshFolderPickerOpen.value || props.sshDialogOpen)
let previousFocus: HTMLElement | null = null

const activeSsh = computed(() => props.sshConnections.find((item) => item.id === selectedHostId.value) ?? null)
const hostDisplayName = computed(() => activeSsh.value?.name || activeSsh.value?.host || '选择远程主机')

watch(
  () => props.open,
  async (open) => {
    hostMenuOpen.value = false
    if (!open) {
      sshFolderPickerOpen.value = false
      restoreFocus()
      return
    }
    previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    projectName.value = ''
    selectedFolderPath.value = ''
    selectedHostId.value = props.initialSshId ?? null
    source.value = selectedHostId.value ? 'remote' : 'local'
    await nextTick()
    nameInput.value?.focus()
  },
  { immediate: true }
)

// The caller updates the preselection after its existing Add SSH dialog saves.
watch(
  () => [props.open, props.initialSshId] as const,
  ([open, id], [wasOpen, previousId]) => {
    if (!open || !wasOpen || !id || id === previousId) return
    selectSource('remote')
    selectHost(id)
  }
)

watch(() => props.sshDialogOpen, (open, wasOpen) => {
  if (wasOpen && !open && props.open) hostTrigger.value?.focus()
}, { flush: 'post' })

watch(activeSsh, (connection) => {
  if (connection || !selectedHostId.value) return
  selectedHostId.value = null
  selectedFolderPath.value = ''
  sshFolderPickerOpen.value = false
})

function selectSource(nextSource: ProjectSource): void {
  if (source.value === nextSource) return
  source.value = nextSource
  selectedHostId.value = null
  selectedFolderPath.value = ''
  hostMenuOpen.value = false
}

function selectHost(id: string): void {
  if (selectedHostId.value !== id) {
    selectedHostId.value = id
    selectedFolderPath.value = ''
  }
  closeHostMenu()
}

function closeHostMenu(): void {
  hostMenuOpen.value = false
  hostTrigger.value?.focus()
}

function addHost(): void {
  hostMenuOpen.value = false
  emit('addSsh')
}

function handleOutsidePointer(event: PointerEvent): void {
  if (event.target instanceof Node && !hostSelector.value?.contains(event.target)) {
    hostMenuOpen.value = false
  }
}

watch(hostMenuOpen, (open) => {
  if (open) window.addEventListener('pointerdown', handleOutsidePointer)
  else window.removeEventListener('pointerdown', handleOutsidePointer)
})

function restoreFocus(): void {
  if (previousFocus?.isConnected) previousFocus.focus()
  previousFocus = null
}

onBeforeUnmount(() => {
  window.removeEventListener('pointerdown', handleOutsidePointer)
  restoreFocus()
})

function handleDialogKeydown(event: KeyboardEvent): void {
  if (event.isComposing) return
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    if (hostMenuOpen.value) closeHostMenu()
    else emit('close')
    return
  }
  if (event.key !== 'Tab') return
  const dialog = event.currentTarget as HTMLElement
  const focusable = dialog.querySelectorAll<HTMLElement>('button:not(:disabled), input:not(:disabled)')
  const first = focusable[0]
  const last = focusable[focusable.length - 1]
  if (event.shiftKey ? document.activeElement === first : document.activeElement === last) {
    event.preventDefault()
    if (event.shiftKey) last?.focus()
    else first?.focus()
  }
}

// Match the native input's UTF-16 limit, without splitting a surrogate pair.
function clampName(name: string): string {
  return name.slice(0, maxNameLength).replace(/[\uD800-\uDBFF]$/, '')
}

async function handlePickFolder(): Promise<void> {
  if (source.value === 'remote') {
    if (activeSsh.value) sshFolderPickerOpen.value = true
    return
  }
  const picked = await window.seekclaw.selectWorkspace()
  if (!picked || !props.open || source.value !== 'local') return
  selectedFolderPath.value = picked
  if (!projectName.value.trim()) {
    projectName.value = clampName(pathName(picked))
  }
}

async function closeSshFolderPicker(): Promise<void> {
  sshFolderPickerOpen.value = false
  await nextTick()
  folderButton.value?.focus()
}

function handleSshFolderPicked(remotePath: string): void {
  void closeSshFolderPicker()
  if (!activeSsh.value) return
  const uri = formatSshWorkspacePath(activeSsh.value.id, remotePath)
  selectedFolderPath.value = uri
  if (!projectName.value.trim()) {
    const inferred = pathName(uri)
    projectName.value = clampName(inferred === '~' || inferred === '/' ? activeSsh.value.name : inferred)
  }
}

function submitProject(): void {
  if (!selectedFolderPath.value) return
  const finalName = projectName.value.trim() || clampName(pathName(selectedFolderPath.value))
  emit('create', { name: finalName, path: selectedFolderPath.value })
}
</script>

<template>
  <Teleport to="body">
    <AppOverlay kind="modal" v-if="open" class="project-create-overlay" @click.self="emit('close')">
      <form
        class="project-create-dialog"
        role="dialog"
        :aria-modal="otherDialogOpen ? undefined : 'true'"
        :aria-hidden="otherDialogOpen || undefined"
        :inert="otherDialogOpen"
        aria-labelledby="project-create-title"
        @submit.prevent="submitProject"
        @keydown="handleDialogKeydown"
      >
        <header class="project-create-header">
          <h2 id="project-create-title">创建项目</h2>
          <button type="button" class="project-create-close" aria-label="关闭" @click="emit('close')">
            <X :size="17" aria-hidden="true" />
          </button>
        </header>

        <div class="project-create-content">
          <section>
            <div class="project-create-section-head">
              <label for="project-create-name">项目名称</label>
              <span class="project-create-name-count">{{ projectName.length }}/{{ maxNameLength }}</span>
            </div>
            <input
              id="project-create-name"
              ref="nameInput"
              v-model="projectName"
              class="project-create-name"
              type="text"
              :maxlength="maxNameLength"
              autocomplete="off"
            />
          </section>

          <section aria-labelledby="project-create-source-title">
            <h3 id="project-create-source-title" class="project-create-section-head">来源</h3>
            <div class="project-create-sources" role="group" aria-labelledby="project-create-source-title">
              <button type="button" :aria-pressed="source === 'local'" @click="selectSource('local')">
                <Monitor :size="15" aria-hidden="true" />
                此电脑
              </button>
              <button type="button" :aria-pressed="source === 'remote'" @click="selectSource('remote')">
                <Monitor :size="15" aria-hidden="true" />
                远程
              </button>
            </div>
          </section>

          <section aria-labelledby="project-create-workspace-title">
            <div ref="hostSelector" class="project-create-host-selector">
              <div class="project-create-section-head">
                <h3 id="project-create-workspace-title">工作区</h3>
                <span v-if="source === 'local'" class="project-create-host-chip">
                  <Monitor :size="15" aria-hidden="true" />
                  此电脑
                </span>
                <button
                  v-else
                  ref="hostTrigger"
                  type="button"
                  class="project-create-host-chip"
                  :aria-expanded="hostMenuOpen"
                  aria-controls="project-create-host-options"
                  @click="hostMenuOpen = !hostMenuOpen"
                >
                  <Globe :size="15" aria-hidden="true" />
                  <span :title="hostDisplayName">{{ hostDisplayName }}</span>
                  <ChevronDown :size="12" aria-hidden="true" />
                </button>
              </div>

              <div
                v-if="source === 'remote'"
                v-show="hostMenuOpen"
                id="project-create-host-options"
                class="project-create-host-options"
                role="group"
                aria-label="远程主机"
              >
                <p v-if="sshConnections.length === 0" class="project-create-host-empty">未连接任何远程主机</p>
                <button
                  v-for="conn in sshConnections"
                  :key="conn.id"
                  type="button"
                  :aria-pressed="selectedHostId === conn.id"
                  @click="selectHost(conn.id)"
                >
                  <Globe :size="15" aria-hidden="true" />
                  <span :title="conn.name || conn.host">{{ conn.name || conn.host }}</span>
                  <Check v-if="selectedHostId === conn.id" :size="14" aria-hidden="true" />
                </button>
                <button type="button" @click="addHost">
                  <Plus :size="15" aria-hidden="true" />
                  <span>添加远程主机</span>
                </button>
              </div>
            </div>

            <button
              ref="folderButton"
              type="button"
              class="project-create-folder"
              :disabled="source === 'remote' && !activeSsh"
              :aria-label="selectedFolderPath ? '更换文件夹' : undefined"
              @click="handlePickFolder"
            >
              <span class="project-create-folder-icon" aria-hidden="true">
                <Folder v-if="selectedFolderPath" :size="18" />
                <FolderPlus v-else :size="18" />
              </span>
              <span v-if="selectedFolderPath" class="project-create-folder-copy" :title="selectedFolderPath">
                <strong>{{ pathName(selectedFolderPath) }}</strong>
                <span>{{ selectedFolderPath }}</span>
              </span>
              <span v-else>添加文件夹</span>
              <span v-if="selectedFolderPath" class="project-create-folder-change">更换</span>
            </button>
          </section>
        </div>

        <footer class="project-create-footer">
          <button type="button" @click="emit('close')">取消</button>
          <button type="submit" class="project-create-submit" :disabled="!selectedFolderPath">创建项目</button>
        </footer>
      </form>
    </AppOverlay>

    <SshFolderPickerDialog
      :open="sshFolderPickerOpen"
      :connection="activeSsh"
      @close="closeSshFolderPicker"
      @select="handleSshFolderPicked"
    />
  </Teleport>
</template>

<style scoped>
.project-create-overlay {
  position: fixed;
  z-index: 1200;
  inset: 0;
  display: grid;
  place-items: center;
  padding: 24px;
  background: light-dark(rgb(0 0 0 / 28%), rgb(0 0 0 / 48%));
}

.project-create-dialog {
  --project-tile: color-mix(in oklab, var(--text) 3.5%, transparent);
  --project-tile-hover: color-mix(in oklab, var(--text) 6%, transparent);
  --project-tile-selected: color-mix(in oklab, var(--text) 8%, transparent);
  --project-focus: color-mix(in oklab, var(--text) 55%, transparent);
  display: flex;
  flex-direction: column;
  width: min(100%, 480px);
  min-width: 0;
  max-height: min(640px, calc(100dvh - 48px));
  overflow: hidden;
  border-radius: 18px;
  background: var(--surface-raised);
  box-shadow: var(--dialog-shadow);
  color: var(--text);
}

.project-create-dialog button:focus-visible {
  outline: 2px solid var(--project-focus);
  outline-offset: 2px;
}

.project-create-dialog svg {
  flex-shrink: 0;
}

.project-create-header {
  display: flex;
  flex: none;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  padding: 18px 18px 14px;
}

.project-create-header h2 {
  margin: 0;
  font-size: var(--text-lg);
  font-weight: var(--font-weight-medium);
  line-height: 1.15;
}

.project-create-close {
  display: inline-grid;
  flex: none;
  place-items: center;
  width: 28px;
  height: 28px;
  margin: -2px -2px 0 0;
  padding: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--text-muted);
}

.project-create-close:hover,
.project-create-footer button[type='button']:hover {
  background: var(--project-tile-hover);
  color: var(--text);
}

.project-create-content {
  display: flex;
  flex-direction: column;
  min-height: 0;
  gap: 16px;
  overflow-y: auto;
  overscroll-behavior: contain;
  padding: 0 18px 4px;
  scrollbar-gutter: stable;
}

.project-create-content section {
  flex: none;
  min-width: 0;
}

.project-create-section-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  margin: 0 0 6px;
  font-size: 12.5px;
  font-weight: 500;
  line-height: 1.35;
}

.project-create-section-head h3 {
  flex: none;
  margin: 0;
  font: inherit;
}

.project-create-name-count {
  color: var(--text-muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.project-create-name {
  display: block;
  width: 100%;
  min-width: 0;
  min-height: 32px;
  padding: 6px 12px;
  border: 0;
  border-radius: 10px;
  background: var(--project-tile-hover);
  font-size: var(--text-base);
  line-height: 1.4;
}

.project-create-name:focus {
  outline: 2px solid color-mix(in oklab, var(--text) 24%, transparent);
  outline-offset: 0;
  background: var(--surface-raised);
}

.project-create-sources {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px;
}

.project-create-sources button {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  min-height: 34px;
  padding: 6px;
  border-radius: 12px;
  background: var(--project-tile);
  color: var(--text-secondary);
  font-size: 12.5px;
  font-weight: 500;
  line-height: 1.35;
}

.project-create-sources button:hover,
button.project-create-host-chip:hover,
.project-create-host-options button:hover {
  background: var(--project-tile-hover);
  color: var(--text);
}

.project-create-sources button[aria-pressed='true'],
.project-create-host-options button[aria-pressed='true'] {
  background: var(--project-tile-selected);
  color: var(--text);
}

.project-create-host-chip {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  min-width: 0;
  max-width: 75%;
  padding: 4px 8px;
  border-radius: 999px;
  background: var(--project-tile);
  color: var(--text-muted);
  font-size: 11.5px;
  font-weight: 400;
  line-height: 1.3;
  white-space: nowrap;
}

.project-create-host-chip span,
.project-create-host-options button span,
.project-create-folder-copy > * {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.project-create-host-options {
  display: grid;
  gap: 2px;
  max-height: 150px;
  overflow: auto;
  margin-bottom: 6px;
  padding: 5px;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: var(--project-tile);
  color: var(--text-secondary);
}

.project-create-host-options button {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  padding: 6px 8px;
  border-radius: 6px;
  background: transparent;
  text-align: left;
  font-size: 12.5px;
}

.project-create-host-options button span {
  flex: 1;
}

.project-create-host-empty {
  margin: 0;
  padding: 6px 8px;
  color: var(--text-muted);
  font-size: 12px;
}

.project-create-folder {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  min-height: 48px;
  padding: 8px 10px;
  border-radius: 10px;
  background: var(--project-tile-hover);
  color: var(--text-secondary);
  text-align: left;
  font-size: 13px;
  font-weight: 500;
  line-height: 1.35;
}

.project-create-folder:hover:not(:disabled) {
  background: var(--project-tile-selected);
  color: var(--text);
}

.project-create-folder:disabled {
  opacity: 0.58;
}

.project-create-folder-icon {
  display: inline-grid;
  flex: 0 0 28px;
  place-items: center;
  height: 28px;
  color: var(--text);
}

.project-create-folder-copy {
  display: grid;
  flex: 1;
  min-width: 0;
  gap: 2px;
}

.project-create-folder-copy strong {
  color: var(--text);
  font-weight: 500;
}

.project-create-folder-copy > span,
.project-create-folder-change {
  color: var(--text-muted);
  font-size: 11.5px;
}

.project-create-folder-change {
  flex: none;
  padding: 0 2px 0 4px;
}

.project-create-footer {
  display: flex;
  flex: none;
  justify-content: flex-end;
  gap: 8px;
  padding: 14px 18px 18px;
}

.project-create-footer button {
  min-height: 33px;
  padding: 7px 12px;
  border-radius: 10px;
  background: transparent;
  color: var(--text-secondary);
  font-size: 13px;
  line-height: 1.35;
}

.project-create-footer .project-create-submit {
  background: var(--accent);
  color: var(--accent-foreground);
  font-weight: 500;
}

.project-create-submit:hover:not(:disabled) {
  opacity: 0.86;
}

.project-create-submit:disabled {
  opacity: 0.48;
}

@media (max-width: 520px) {
  .project-create-overlay {
    align-items: end;
    padding: 10px;
  }

  .project-create-dialog {
    width: 100%;
    max-height: calc(100dvh - 20px);
  }

  .project-create-header {
    padding: 16px 16px 12px;
  }

  .project-create-content {
    padding-inline: 16px;
  }

  .project-create-footer {
    padding: 12px 16px 16px;
  }

  .project-create-footer button {
    flex: 1 1 0;
  }
}
</style>
