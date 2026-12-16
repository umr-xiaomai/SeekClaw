<script setup lang="ts">
import { ArrowUp, Eraser, FileDiff, FileText, GitFork, Hand, History, Image as ImageIcon, LoaderCircle, Minimize2, Paperclip, Plus, Settings, ShieldAlert, ShieldCheck, Sparkles, Square, X } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch, type Component } from 'vue'
import type { FileAttachment, ImageAttachment, ReasoningLevel } from '../types'
import type { WorkspaceFileItem } from '../../../shared/ipc'
import { confirmAction } from '../confirmation'
import { fileBadgeText, fileExtClass, getFileExtension } from '../app-helpers'
import { observeChatPopoverBounds, placeChatPopover } from '../chat-popover-bounds'
import { vAppOverlay } from '../app-overlay'
import { clearTaskDraft, getTaskDraft, saveTaskDraft, type ComposerDraft } from '../composer-drafts'
import {
  applyMentionReplacement,
  isTypedCompactCommand,
  removeCompactCommandToken,
  detectComposerTrigger,
  filterSlashCommands,
  type ComposerCommandId,
  type ComposerTriggerMatch,
  type SlashCommandItem
} from '../composer-triggers'
import { requestImagePreview } from '../image-preview'
import ApprovalModeMenu from './ApprovalModeMenu.vue'
import ModelReasoningMenu from './ModelReasoningMenu.vue'
import { AcpQuotaPopover } from '../optional-acp'
import type { AcpQuotaSnapshot } from '@shared/acp-quota'
import SelectMenu from './SelectMenu.vue'
import { acpModeChoices, resolveAcpMode, type AcpChoice, type AcpMode, type AcpSessionOptions } from '../../../shared/acp'

const props = defineProps<{
  busy: boolean
  obscured?: boolean
  disabled?: boolean
  modelChangePending?: boolean
  disabledPlaceholder?: string
  taskId?: string
  offline?: boolean
  recovering?: boolean
  queueHeld?: boolean
  approvalPending?: boolean
  workspacePath?: string
  hasActiveSession?: boolean
  compactionStop?: 'manual' | 'cancelling' | 'automatic'
  model: string
  models: string[]
  modelLabels?: ReadonlyMap<string, { id: string; name: string }>
  mode: string
  reasoningLevel: ReasoningLevel
  reasoningLevels?: ReasoningLevel[]
  defaultReasoningLevel?: ReasoningLevel
  supportsImages: boolean
  networkEnabled?: boolean
  acp?: boolean
  acpSendBlocked?: boolean
  acpQuotaScope?: string
  acpQuotaSnapshot?: AcpQuotaSnapshot
  acpQuotaLoading?: boolean
  acpQuotaError?: string
  acpQuotaUpdatedAt?: number
  acpCapabilities?: AcpSessionOptions
  acpSelection?: { mode?: AcpMode; model?: string | null; reasoning?: string | null }
  optimizePrompt?: (text: string) => Promise<string>
}>()

const composerControlsDisabled = computed(() => props.disabled || props.modelChangePending)
const acpReasoningDisabled = computed(() => composerControlsDisabled.value || props.obscured || props.acpSendBlocked)
const acpOptionsDisabled = computed(() => acpReasoningDisabled.value || props.busy)
const acpModeDescriptions: Record<AcpMode, string> = {
  plan: '先分析并制定计划',
  default: '按 Antigravity 的权限设置请求确认',
  'accept-edits': '自动批准工作区内的文件编辑',
  auto: '自动批准编辑与安全命令，不可逆操作仍需确认'
}
const acpModes = computed(() => acpModeChoices(props.acpCapabilities).map(({ id, name }) => ({
  value: id, label: name, description: acpModeDescriptions[id]
})))
const acpMode = computed(() => resolveAcpMode(props.acpCapabilities, props.acpSelection?.mode))

function acpOptions(choices: AcpChoice[], defaultId: string | undefined) {
  return choices.map(({ id, name }) => ({ value: id, label: name, badge: id === defaultId ? '默认' : undefined }))
}

function effectiveAcpChoice(choices: ReturnType<typeof acpOptions>, selected: string | null | undefined,
  current: string | undefined, fallback: string | undefined): string {
  const id = selected === null ? fallback : selected ?? current
  return choices.some((option) => option.value === id) ? id ?? '' : ''
}

const acpModels = computed(() => acpOptions(props.acpCapabilities?.models ?? [], props.acpCapabilities?.defaultModelId))
const acpReasoning = computed(() => acpOptions(props.acpCapabilities?.reasoning ?? [], props.acpCapabilities?.defaultReasoningId))
const acpModel = computed(() => effectiveAcpChoice(acpModels.value, props.acpSelection?.model,
  props.acpCapabilities?.currentModelId, props.acpCapabilities?.defaultModelId))
const acpModelLabel = computed(() => acpModels.value.find((option) => option.value === acpModel.value)?.label)
const acpReasoningLevel = computed(() => effectiveAcpChoice(acpReasoning.value, props.acpSelection?.reasoning,
  props.acpCapabilities?.currentReasoningId, props.acpCapabilities?.defaultReasoningId))
const stopLabel = computed(() => props.compactionStop === 'cancelling' ? '正在取消压缩'
  : props.compactionStop === 'manual' ? '停止压缩' : '停止生成')
const hasDraft = computed(() => Boolean(value.value.trim() || images.value.length || attachedFiles.value.length))
const sendDisabled = computed(() => props.offline || props.approvalPending || (props.acp && (props.busy || props.acpSendBlocked)) || composerControlsDisabled.value || Boolean(props.compactionStop) || !isTypedCompactCommand(value.value) && (
  !hasDraft.value
  || (images.value.length > 0 && !props.supportsImages)
))

const emit = defineEmits<{
  send: [message: string, images: ImageAttachment[], files?: FileAttachment[]]
  stop: []
  changeModel: [model: string]
  changeMode: [mode: string]
  refreshAcpQuota: []
  changeAcpSelection: [key: 'mode' | 'model' | 'reasoning', value: string]
  changeReasoningLevel: [level: ReasoningLevel]
  changeNetwork: [enabled: boolean]
  command: [commandId: ComposerCommandId]
}>()

const maxImageCount = 10
const maxImageBytes = 10 * 1024 * 1024
const maxTotalImageBytes = 40 * 1024 * 1024
const supportedImageTypes = new Set(['image/png', 'image/jpeg', 'image/webp', 'image/gif'])
const value = ref('')
const images = ref<ImageAttachment[]>([])
const attachedFiles = ref<FileAttachment[]>([])
const isDragOver = ref(false)
const selectingFiles = ref(false)
const imageNotice = ref('')
const optimizing = ref(false)
const textarea = ref<HTMLTextAreaElement | null>(null)

function imageUrl(image: ImageAttachment): string {
  return `data:${image.mediaType};base64,${image.data}`
}

function resizeTextareaFallback(): void {
  const input = textarea.value
  if (!input || CSS.supports('field-sizing', 'content') || !input.clientWidth) return

  const measure = input.cloneNode() as HTMLTextAreaElement
  measure.value = input.value
  measure.setAttribute('aria-hidden', 'true')
  measure.tabIndex = -1
  Object.assign(measure.style, {
    position: 'absolute',
    visibility: 'hidden',
    inset: '0 auto auto 0',
    width: `${input.clientWidth}px`,
    minHeight: '0',
    height: '0'
  })
  input.after(measure)
  const height = Math.min(176, Math.max(30, measure.scrollHeight))
  measure.remove()
  input.style.height = `${height}px`
}

async function optimizeCurrentPrompt(): Promise<void> {
  const text = value.value.trim()
  if (composerControlsDisabled.value || props.busy || optimizing.value || !text || !props.optimizePrompt) return
  if (!props.model) {
    imageNotice.value = '尚未配置模型，请先在设置中新建 Provider 和模型。'
    return
  }
  optimizing.value = true
  imageNotice.value = '正在使用当前模型优化提示词…'
  try {
    const optimized = (await props.optimizePrompt(text)).trim()
    if (!optimized) {
      imageNotice.value = '模型没有返回优化结果，请重试。'
      return
    }

    const confirmed = await confirmAction({
      title: '确认替换提示词',
      message: `优化后的提示词：\n\n${optimized}\n\n是否替换当前输入框内容？`,
      confirmLabel: '替换'
    })
    if (!confirmed) {
      imageNotice.value = '已取消替换，输入框内容未改变。'
      return
    }

    value.value = optimized
    imageNotice.value = '提示词已优化。'
    void nextTick(focus)
  } catch (reason) {
    imageNotice.value = reason instanceof Error ? reason.message : '优化提示词失败，请重试。'
  } finally {
    optimizing.value = false
  }
}

function isImageFile(name: string, mediaType?: string): boolean {
  if (mediaType && mediaType.startsWith('image/')) return true
  const ext = getFileExtension(name).toLowerCase()
  return ['png', 'jpg', 'jpeg', 'webp', 'gif', 'bmp', 'svg'].includes(ext)
}

function addImages(candidates: Array<Omit<ImageAttachment, 'id'>>): string {
  const warnings: string[] = []
  let totalBytes = images.value.reduce((total, image) => total + image.sizeBytes, 0)
  for (const candidate of candidates) {
    // 联动互斥：如果在 attachedFiles 里存在，立即移除，绝不重复展示
    if (candidate.path) {
      attachedFiles.value = attachedFiles.value.filter(
        (f) => f.path.toLowerCase() !== candidate.path!.toLowerCase()
      )
    } else {
      attachedFiles.value = attachedFiles.value.filter(
        (f) => f.name.toLowerCase() !== candidate.name.toLowerCase()
      )
    }

    const isDup = images.value.some((img) =>
      (candidate.path && img.path && img.path.toLowerCase() === candidate.path.toLowerCase()) ||
      img.name === candidate.name
    )
    if (isDup) continue

    if (images.value.length >= maxImageCount) {
      warnings.push(`每条消息最多添加 ${maxImageCount} 张图片。`)
      break
    }
    if (!supportedImageTypes.has(candidate.mediaType)) {
      warnings.push(`${candidate.name} 的格式暂不支持。`)
      continue
    }
    if (candidate.sizeBytes > maxImageBytes) {
      warnings.push(`${candidate.name} 超过 10 MB，未添加。`)
      continue
    }
    if (totalBytes + candidate.sizeBytes > maxTotalImageBytes) {
      warnings.push(`图片合计不能超过 40 MB，${candidate.name} 未添加。`)
      continue
    }
    images.value.push({ id: crypto.randomUUID(), ...candidate })
    totalBytes += candidate.sizeBytes
  }
  return [...new Set(warnings)].join(' ')
}

function readClipboardFile(file: File): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onerror = () => reject(reader.error ?? new Error('无法读取剪贴板图片。'))
    reader.onload = () => {
      const result = typeof reader.result === 'string' ? reader.result : ''
      const comma = result.indexOf(',')
      if (comma < 0) reject(new Error('剪贴板图片格式无效。'))
      else resolve(result.slice(comma + 1))
    }
    reader.readAsDataURL(file)
  })
}

function clipboardImageName(mediaType: string, index: number): string {
  const extension = mediaType === 'image/jpeg' ? 'jpg' : mediaType.split('/')[1] || 'png'
  return `截图-${new Date().toLocaleString('sv-SE').replace(/[\s:]/g, '-')}-${index + 1}.${extension}`
}

function addFileByPath(filePath: string, sizeBytes = 0): boolean {
  const path = filePath.trim()
  if (!path) return false
  const name = path.split(/[/\\]/).pop() || 'file'

  // 联动互斥：如果已在图片预览列表中，绝不重复作为文件展示
  if (images.value.some((img) => img.path?.toLowerCase() === path.toLowerCase() || img.name.toLowerCase() === name.toLowerCase())) {
    return false
  }

  if (attachedFiles.value.some((f) => f.path.toLowerCase() === path.toLowerCase())) return false
  const extension = getFileExtension(name)
  attachedFiles.value.push({
    id: crypto.randomUUID(),
    name,
    path,
    sizeBytes,
    extension
  })
  return true
}

function removeAttachedFile(id: string): void {
  attachedFiles.value = attachedFiles.value.filter((file) => file.id !== id)
}

async function selectFiles(): Promise<void> {
  if (composerControlsDisabled.value || selectingFiles.value) return
  selectingFiles.value = true
  try {
    const paths = await window.seekclaw.selectFiles()
    for (const path of paths) {
      const name = path.split(/[/\\]/).pop() || 'file'
      const isImg = isImageFile(name)
      if (isImg && props.supportsImages) {
        const fileData = await window.seekclaw.readFileBase64?.(path)
        if (fileData) {
          addImages([{
            name,
            mediaType: fileData.mediaType,
            data: fileData.data,
            sizeBytes: fileData.sizeBytes,
            path
          }])
          continue
        }
      }
      addFileByPath(path)
    }
  } finally {
    selectingFiles.value = false
  }
}

async function selectImages(): Promise<void> {
  if (composerControlsDisabled.value || selectingFiles.value) return
  selectingFiles.value = true
  try {
    const selection = await window.seekclaw.selectImages()
    if (selection) {
      if (selection.images && selection.images.length > 0) {
        addImages(selection.images)
      }
      if (selection.warning) {
        imageNotice.value = selection.warning
      }
    }
  } catch (error) {
    imageNotice.value = error instanceof Error ? error.message : '选择图片失败。'
  } finally {
    selectingFiles.value = false
  }
}

const plusMenuOpen = ref(false)
const plusTrigger = ref<HTMLButtonElement | null>(null)
const plusMenu = ref<HTMLElement | null>(null)
const plusMenuStyle = ref<Record<string, string>>({})
const plusPlacedAbove = ref(true)
const plusDocked = ref(false)
let stopObservingPlusBounds: (() => void) | undefined

function positionPlusMenu(): void {
  const anchor = plusTrigger.value
  if (!anchor || !plusMenuOpen.value) return
  const rect = anchor.getBoundingClientRect()
  const edge = 10
  const gap = 8
  const { width, left, docked } = placeChatPopover(anchor, rect.left, 160, edge)
  const placeAbove = window.innerHeight - rect.bottom < 170
  plusPlacedAbove.value = placeAbove
  plusDocked.value = docked
  const offset = placeAbove ? window.innerHeight - rect.top + gap : rect.bottom + gap
  plusMenuStyle.value = {
    width: `${width}px`,
    left: `${left}px`,
    [placeAbove ? 'bottom' : 'top']: `${offset}px`,
    '--chat-popover-available-height': `${Math.max(0, window.innerHeight - offset - edge)}px`
  }
}

function togglePlusMenu(): void {
  if (plusMenuOpen.value) {
    plusMenuOpen.value = false
  } else {
    plusMenuOpen.value = true
    void nextTick(() => {
      positionPlusMenu()
      plusMenu.value?.querySelector<HTMLButtonElement>('.plus-popover-item:not(:disabled)')?.focus({ preventScroll: true })
    })
  }
}

function handlePlusMenuKeydown(event: KeyboardEvent): void {
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    plusMenuOpen.value = false
    void nextTick(() => plusTrigger.value?.focus())
    return
  }
  const items = Array.from(plusMenu.value?.querySelectorAll<HTMLButtonElement>('.plus-popover-item:not(:disabled)') ?? [])
  if (items.length === 0) return
  const currentIndex = items.findIndex((el) => el === document.activeElement)
  if (event.key === 'ArrowDown') {
    event.preventDefault()
    items[(currentIndex + 1 + items.length) % items.length]?.focus()
  } else if (event.key === 'ArrowUp') {
    event.preventDefault()
    items[(currentIndex - 1 + items.length) % items.length]?.focus()
  } else if (event.key === 'Home') {
    event.preventDefault()
    items[0]?.focus()
  } else if (event.key === 'End') {
    event.preventDefault()
    items[items.length - 1]?.focus()
  }
}

function handlePlusSelectFiles(): void {
  plusMenuOpen.value = false
  void selectFiles()
}

function handlePlusSelectImages(): void {
  plusMenuOpen.value = false
  void selectImages()
}

function handlePlusOutsidePointer(event: MouseEvent): void {
  const target = event.target as Node | null
  if (!target) return
  if (plusTrigger.value?.contains(target)) return
  if (plusMenu.value?.contains(target)) return
  plusMenuOpen.value = false
}

function addPlusListeners(): void {
  document.addEventListener('mousedown', handlePlusOutsidePointer, true)
  window.addEventListener('resize', positionPlusMenu)
  window.addEventListener('scroll', positionPlusMenu, true)
  if (plusTrigger.value) stopObservingPlusBounds = observeChatPopoverBounds(plusTrigger.value, positionPlusMenu)
}

function removePlusListeners(): void {
  document.removeEventListener('mousedown', handlePlusOutsidePointer, true)
  window.removeEventListener('resize', positionPlusMenu)
  window.removeEventListener('scroll', positionPlusMenu, true)
  stopObservingPlusBounds?.()
  stopObservingPlusBounds = undefined
}

watch(plusMenuOpen, (isOpen) => isOpen ? addPlusListeners() : removePlusListeners())
onBeforeUnmount(removePlusListeners)

async function handlePaste(event: ClipboardEvent): Promise<void> {
  const clipboardFiles = Array.from(event.clipboardData?.files ?? [])
  const clipboardItems = Array.from(event.clipboardData?.items ?? [])

  // 1. 优先提取剪贴板图片（截图或复制的图片对象）
  const imageItemFiles = clipboardItems
    .filter((item) => item.kind === 'file' && item.type.startsWith('image/'))
    .map((item) => item.getAsFile())
    .filter((file): file is File => file !== null)

  let handledImage = false

  if (imageItemFiles.length > 0 && props.supportsImages) {
    event.preventDefault()
    try {
      const candidates = await Promise.all(imageItemFiles.map(async (file, index) => {
        const nativePath = window.seekclaw?.getPathForFile?.(file) || (file as unknown as { path?: string }).path || ''
        return {
          name: file.name && file.name !== 'image.png' ? file.name : clipboardImageName(file.type, index),
          mediaType: file.type,
          data: await readClipboardFile(file),
          sizeBytes: file.size,
          path: nativePath || undefined
        }
      }))
      imageNotice.value = addImages(candidates)
      handledImage = true
    } catch (error) {
      imageNotice.value = error instanceof Error ? error.message : '无法读取剪贴板图片。'
    }
  }

  // 2. 提取剪贴板中的文件列表（如在文件管理器中复制的文件）
  for (const file of clipboardFiles) {
    const isImg = isImageFile(file.name, file.type)

    // 如果此图片在步骤 1 中已经作为图片处理过，绝不重复作为文件添加
    if (isImg && props.supportsImages && handledImage) {
      continue
    }

    const nativePath = window.seekclaw?.getPathForFile?.(file) || (file as unknown as { path?: string }).path || ''
    if (nativePath) {
      if (isImg && props.supportsImages) {
        event.preventDefault()
        try {
          const data = await readClipboardFile(file)
          const warning = addImages([{
            name: file.name,
            mediaType: file.type || 'image/png',
            data,
            sizeBytes: file.size,
            path: nativePath
          }])
          if (warning) imageNotice.value = warning
          handledImage = true
        } catch {
          addFileByPath(nativePath, file.size)
        }
      } else if (addFileByPath(nativePath, file.size)) {
        event.preventDefault()
      }
    }
  }
}

const shellRef = ref<HTMLElement | null>(null)

function handleDragEnter(event: DragEvent): void {
  if (composerControlsDisabled.value) return
  isDragOver.value = true
}

function handleDragOver(event: DragEvent): void {
  if (composerControlsDisabled.value) return
  event.preventDefault()
  isDragOver.value = true
}

function handleDragLeave(event: DragEvent): void {
  const related = event.relatedTarget as Node | null
  if (!related || !(event.currentTarget as Node)?.contains(related)) {
    isDragOver.value = false
  }
}

async function handleDrop(event: DragEvent): Promise<void> {
  event.preventDefault()
  isDragOver.value = false
  if (composerControlsDisabled.value) return
  const droppedFiles = Array.from(event.dataTransfer?.files ?? [])
  if (droppedFiles.length === 0) return

  for (const file of droppedFiles) {
    const nativePath = window.seekclaw?.getPathForFile?.(file) || (file as unknown as { path?: string }).path || ''
    const isImg = isImageFile(file.name, file.type)

    if (isImg && props.supportsImages) {
      // 图片格式且当前模型支持视觉：只作为图片卡片添加，绝不添加到文件附件列表
      try {
        const data = await readClipboardFile(file)
        const mediaType = file.type || (file.name.toLowerCase().endsWith('.jpg') || file.name.toLowerCase().endsWith('.jpeg') ? 'image/jpeg' : 'image/png')
        const warning = addImages([{
          name: file.name,
          mediaType,
          data,
          sizeBytes: file.size,
          path: nativePath || undefined
        }])
        if (warning) imageNotice.value = warning
      } catch {
        // 读取图片内容失败时回退为普通文件
        if (nativePath) addFileByPath(nativePath, file.size)
      }
    } else if (nativePath) {
      // 非图片文件，或模型不支持图片理解时作为普通文件附件
      addFileByPath(nativePath, file.size)
    }
  }
}

function removeImage(id: string): void {
  images.value = images.value.filter((image) => image.id !== id)
  imageNotice.value = ''
}

export type { ComposerDraft }

function submit(): void {
  const message = value.value.trim()
  if (props.offline || props.approvalPending || composerControlsDisabled.value || props.compactionStop
    || (props.acp && (props.busy || props.acpSendBlocked))) return
  if (isTypedCompactCommand(message)) {
    submitCompactCommand()
    return
  }
  if (!hasDraft.value) return
  if (images.value.length > 0 && !props.supportsImages) {
    imageNotice.value = '当前模型不支持图片理解，请切换支持视觉的模型。'
    return
  }
  const outgoingImages = images.value.map((image) => ({
    id: image.id,
    name: image.name,
    mediaType: image.mediaType,
    data: image.data,
    sizeBytes: image.sizeBytes,
    path: image.path
  }))
  const outgoingFiles = attachedFiles.value.map((file) => ({ ...file }))
  emit('send', message, outgoingImages, outgoingFiles)
  // ACP preflight may require consent. Keep the draft until the caller confirms.
  if (props.acp) return
  triggerMatch.value = null
  triggerDismissed.value = false
  if (props.taskId) clearTaskDraft(props.taskId)
  value.value = ''
  images.value = []
  attachedFiles.value = []
  imageNotice.value = ''
}

// ---- @ mentions and / slash command palette ----
const triggerMatch = ref<ComposerTriggerMatch | null>(null)
const triggerDismissed = ref(false)
const mentionFiles = ref<WorkspaceFileItem[]>([])
const mentionLoading = ref(false)
const triggerHighlighted = ref(0)
const triggerMenu = ref<HTMLElement | null>(null)
const triggerStyle = ref<Record<string, string>>({})
let mentionSearchSeq = 0
let mentionDebounceTimer: ReturnType<typeof setTimeout> | undefined

const filteredCommands = computed<SlashCommandItem[]>(() => {
  if (triggerMatch.value?.kind !== 'command') return []
  return filterSlashCommands(triggerMatch.value.query, {
    hasProject: Boolean(props.workspacePath),
    hasActiveSession: Boolean(props.hasActiveSession)
  }).filter((command) => !props.acp || (command.id !== 'compact' && command.id !== 'optimize' && !command.id.startsWith('mode:')))
})

const commandIcons: Record<ComposerCommandId, Component> = {
  new: Plus,
  diff: FileDiff,
  history: History,
  compact: Minimize2,
  fork: GitFork,
  optimize: Sparkles,
  clear: Eraser,
  'mode:manual': Hand,
  'mode:guardrail': ShieldCheck,
  'mode:full': ShieldAlert,
  settings: Settings
}

const triggerItemsCount = computed(() => {
  if (!triggerMatch.value || triggerDismissed.value) return 0
  return triggerMatch.value.kind === 'command' ? filteredCommands.value.length : mentionFiles.value.length
})

const showTriggerPopover = computed(() => {
  if (composerControlsDisabled.value || !triggerMatch.value || triggerDismissed.value) return false
  return true
})

const triggerDocked = ref(false)
let stopObservingTriggerBounds: (() => void) | undefined

function positionTriggerPopover(): void {
  const anchor = shellRef.value
  if (!anchor || !showTriggerPopover.value) return
  const rect = anchor.getBoundingClientRect()
  const edge = 12
  const gap = 8
  const minWidth = 280
  const preferredWidth = Math.min(520, Math.max(minWidth, rect.width - 16), window.innerWidth - edge * 2)
  const { width, left, docked } = placeChatPopover(anchor, rect.left + 8, preferredWidth, edge, minWidth)
  triggerDocked.value = docked
  triggerStyle.value = {
    width: `${width}px`,
    left: `${left}px`,
    bottom: `${window.innerHeight - rect.top + gap}px`,
    '--chat-popover-available-height': `${Math.max(0, rect.top - gap - edge)}px`
  }
}

async function fetchMentionFiles(query: string): Promise<void> {
  const workspace = props.workspacePath
  const seq = ++mentionSearchSeq
  if (!workspace || !window.seekclaw?.project?.listFiles) {
    mentionFiles.value = []
    mentionLoading.value = false
    return
  }
  mentionLoading.value = true
  try {
    const items = await window.seekclaw.project.listFiles(workspace, query)
    if (seq !== mentionSearchSeq) return
    mentionFiles.value = items
    triggerHighlighted.value = 0
  } catch {
    if (seq !== mentionSearchSeq) return
    mentionFiles.value = []
  } finally {
    if (seq === mentionSearchSeq) mentionLoading.value = false
  }
}

function evaluateTriggers(resetDismiss = false): void {
  if (resetDismiss) triggerDismissed.value = false
  if (composerControlsDisabled.value) {
    triggerMatch.value = null
    return
  }
  const cursor = textarea.value?.selectionStart ?? value.value.length
  const next = detectComposerTrigger(value.value, cursor)
  const prev = triggerMatch.value
  triggerMatch.value = next
  if (!next) {
    triggerDismissed.value = false
    mentionFiles.value = []
    if (mentionDebounceTimer) clearTimeout(mentionDebounceTimer)
    return
  }
  if (!prev || prev.kind !== next.kind || prev.query !== next.query) {
    triggerHighlighted.value = 0
  }
  if (next.kind === 'mention') {
    if (mentionDebounceTimer) clearTimeout(mentionDebounceTimer)
    mentionDebounceTimer = setTimeout(() => void fetchMentionFiles(next.query), 70)
  }
  void nextTick(positionTriggerPopover)
}

function selectMentionFile(item: WorkspaceFileItem): void {
  if (!triggerMatch.value || triggerMatch.value.kind !== 'mention') return
  const applied = applyMentionReplacement(value.value, triggerMatch.value, item.relativePath)
  value.value = applied.nextText
  addFileByPath(item.path, item.sizeBytes)
  triggerMatch.value = null
  triggerDismissed.value = false
  void nextTick(() => {
    if (textarea.value) {
      textarea.value.focus()
      textarea.value.setSelectionRange(applied.nextCursor, applied.nextCursor)
    }
  })
}

function submitCompactCommand(): void {
  if (composerControlsDisabled.value || props.compactionStop) return
  if (props.acp) {
    imageNotice.value = 'Antigravity 管理上下文，ACP 模式下无法使用 /compact。'
    return
  }
  value.value = removeCompactCommandToken(value.value)
  triggerMatch.value = null
  triggerDismissed.value = false
  emit('command', 'compact')
  void nextTick(focus)
}

function selectSlashCommand(item: SlashCommandItem): void {
  if (item.id === 'compact') {
    submitCompactCommand()
    return
  }
  triggerMatch.value = null
  triggerDismissed.value = false
  if (item.id === 'clear') {
    value.value = ''
    images.value = []
    attachedFiles.value = []
    imageNotice.value = ''
    triggerMatch.value = null
  triggerDismissed.value = false
  if (props.taskId) clearTaskDraft(props.taskId)
    void nextTick(focus)
    return
  }
  if (item.id === 'optimize') {
    value.value = value.value.replace(/^\s*\/\S*\s*/, '').trim()
    void nextTick(() => {
      focus()
      void optimizeCurrentPrompt()
    })
    return
  }
  value.value = ''
  triggerMatch.value = null
  triggerDismissed.value = false
  if (props.taskId) clearTaskDraft(props.taskId)
  emit('command', item.id)
}

const slashMenuOpen = computed(() =>
  showTriggerPopover.value && !props.obscured && triggerMatch.value?.kind === 'command'
)

// The menu is teleported to body, so it has its own DOM boundary.
function isInsideSlashMenuBoundary(target: EventTarget | null): boolean {
  return target instanceof Node && (target === textarea.value || Boolean(triggerMenu.value?.contains(target)))
}

function handleSlashMenuOutsidePointer(event: MouseEvent): void {
  if (slashMenuOpen.value && !isInsideSlashMenuBoundary(event.target)) triggerDismissed.value = true
}

function handleSlashMenuFocusOut(event: FocusEvent): void {
  if (slashMenuOpen.value && !isInsideSlashMenuBoundary(event.relatedTarget)) triggerDismissed.value = true
}

function handleSlashMenuWindowBlur(): void {
  if (slashMenuOpen.value) triggerDismissed.value = true
}

function removeSlashMenuListeners(): void {
  document.removeEventListener('mousedown', handleSlashMenuOutsidePointer, true)
  window.removeEventListener('blur', handleSlashMenuWindowBlur)
}

watch(slashMenuOpen, (open) => {
  if (open) {
    document.addEventListener('mousedown', handleSlashMenuOutsidePointer, true)
    window.addEventListener('blur', handleSlashMenuWindowBlur)
  } else {
    removeSlashMenuListeners()
  }
})

function scrollTriggerHighlighted(): void {
  void nextTick(() => {
    triggerMenu.value?.querySelector<HTMLElement>(`[data-trigger-index="${triggerHighlighted.value}"]`)?.scrollIntoView({ block: 'nearest' })
  })
}

function removeTriggerPopoverListeners(): void {
  window.removeEventListener('resize', positionTriggerPopover)
  stopObservingTriggerBounds?.()
  stopObservingTriggerBounds = undefined
}

watch(showTriggerPopover, (open) => {
  if (open) {
    window.addEventListener('resize', positionTriggerPopover)
    if (shellRef.value) stopObservingTriggerBounds = observeChatPopoverBounds(shellRef.value, positionTriggerPopover)
    void nextTick(positionTriggerPopover)
  } else {
    removeTriggerPopoverListeners()
  }
})

onBeforeUnmount(() => {
  removeSlashMenuListeners()
  removeTriggerPopoverListeners()
  if (mentionDebounceTimer) clearTimeout(mentionDebounceTimer)
})

function handleKeydown(event: KeyboardEvent): void {
  if (event.isComposing) return
  if (event.key === 'Enter' && !event.shiftKey && isTypedCompactCommand(value.value)) {
    event.preventDefault()
    submit()
    return
  }
  if (showTriggerPopover.value) {
    const count = triggerItemsCount.value
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      triggerDismissed.value = true
      return
    }
    if (count > 0) {
      if (event.key === 'ArrowDown') {
        event.preventDefault()
        triggerHighlighted.value = (triggerHighlighted.value + 1) % count
        scrollTriggerHighlighted()
        return
      }
      if (event.key === 'ArrowUp') {
        event.preventDefault()
        triggerHighlighted.value = (triggerHighlighted.value - 1 + count) % count
        scrollTriggerHighlighted()
        return
      }
      if ((event.key === 'Enter' && !event.shiftKey) || (event.key === 'Tab' && triggerMatch.value?.kind === 'mention')) {
        event.preventDefault()
        if (triggerMatch.value?.kind === 'command') {
          const cmd = filteredCommands.value[triggerHighlighted.value]
          if (cmd) selectSlashCommand(cmd)
        } else if (triggerMatch.value?.kind === 'mention') {
          const file = mentionFiles.value[triggerHighlighted.value]
          if (file) selectMentionFile(file)
        }
        return
      }
    }
  }
  if (event.key !== 'Enter' || event.shiftKey) return
  event.preventDefault()
  submit()
}

function focus(): void {
  textarea.value?.focus()
}

function setValue(nextValue: string): void {
  value.value = nextValue
  if (props.taskId) {
    saveTaskDraft(props.taskId, nextValue, images.value, attachedFiles.value)
  }
  void nextTick(focus)
}

function getValue(): string {
  return value.value
}

function getDraft(): ComposerDraft {
  return { value: value.value, images: [...images.value], files: [...attachedFiles.value] }
}

function populate(nextValue: string, nextImages?: ImageAttachment[], nextFiles?: FileAttachment[]): void {
  value.value = nextValue
  images.value = nextImages ? [...nextImages] : []
  attachedFiles.value = nextFiles ? [...nextFiles] : []
  triggerMatch.value = null
  triggerDismissed.value = false
  if (props.taskId) {
    saveTaskDraft(props.taskId, nextValue, images.value, attachedFiles.value)
  }
  void nextTick(focus)
}

function clearDraft(taskId?: string): void {
  const targetId = taskId || props.taskId
  if (targetId) clearTaskDraft(targetId)
}

function clearSubmittedDraft(taskId: string): void {
  clearDraft(taskId)
  if (props.taskId !== taskId) return
  value.value = ''
  images.value = []
  attachedFiles.value = []
  imageNotice.value = ''
  triggerMatch.value = null
  triggerDismissed.value = false
}

function restoreSubmittedDraft(text: string, nextImages: ImageAttachment[], nextFiles?: FileAttachment[]): void {
  if (!hasDraft.value) populate(text, nextImages, nextFiles)
}

defineExpose({ focus, setValue, getValue, getDraft, populate, clearDraft, clearSubmittedDraft, restoreSubmittedDraft })
watch([value, () => props.obscured], resizeTextareaFallback, { flush: 'post' })

let textareaResizeObserver: ResizeObserver | undefined
onMounted(() => {
  const input = textarea.value
  if (!input || CSS.supports('field-sizing', 'content')) return
  let width = input.clientWidth
  resizeTextareaFallback()
  textareaResizeObserver = new ResizeObserver(() => {
    if (input.clientWidth === width) return
    width = input.clientWidth
    resizeTextareaFallback()
  })
  textareaResizeObserver.observe(input)
})
onBeforeUnmount(() => textareaResizeObserver?.disconnect())

watch(() => props.taskId, (newTaskId) => {
  const draft = newTaskId ? getTaskDraft(newTaskId) : undefined
  if (draft) {
    value.value = draft.value
    images.value = [...draft.images]
    attachedFiles.value = [...draft.files]
  } else {
    value.value = ''
    images.value = []
    attachedFiles.value = []
  }

  imageNotice.value = ''
  triggerMatch.value = null
  triggerDismissed.value = false
  void nextTick(focus)
}, { immediate: true })

watch([value, images, attachedFiles], () => {
  if (props.taskId) saveTaskDraft(props.taskId, value.value, images.value, attachedFiles.value)
}, { deep: true, flush: 'post' })

watch(() => props.supportsImages, async (supported) => {
  if (!supported) {
    // 切换为不支持图片的模型：将已附带本地路径的图片自动平滑转换为文件附件
    if (images.value.length > 0) {
      const remainingImages: ImageAttachment[] = []
      for (const img of images.value) {
        if (img.path) {
          addFileByPath(img.path, img.sizeBytes)
        } else {
          remainingImages.push(img)
        }
      }
      images.value = remainingImages
      if (remainingImages.length > 0) {
        imageNotice.value = '当前模型不支持图片理解，请切换支持视觉的模型或移除纯截图。'
      } else {
        imageNotice.value = '当前模型不支持视觉理解，已自动将图片转为文件附件供模型调用处理。'
        window.setTimeout(() => { if (imageNotice.value.startsWith('当前模型不支持视觉理解')) imageNotice.value = '' }, 3500)
      }
    }
  } else {
    // 切换为支持视觉的模型：检查文件附件中是否有图片，如有则自动升格为图片卡片
    if (attachedFiles.value.length > 0) {
      const remainingFiles: FileAttachment[] = []
      for (const file of attachedFiles.value) {
        if (isImageFile(file.name)) {
          const fileData = await window.seekclaw?.readFileBase64?.(file.path)
          if (fileData) {
            addImages([{
              name: file.name,
              mediaType: fileData.mediaType,
              data: fileData.data,
              sizeBytes: fileData.sizeBytes,
              path: file.path
            }])
            continue
          }
        }
        remainingFiles.push(file)
      }
      attachedFiles.value = remainingFiles
    }
    if (imageNotice.value.startsWith('当前模型不支持图片理解')) {
      imageNotice.value = ''
    }
  }
})
</script>

<template>
  <div v-show="!obscured" class="composer-frame">
    <div ref="shellRef" class="composer-shell" :class="{ 'drag-over': isDragOver }" @dragenter="handleDragEnter"
      @dragover="handleDragOver" @dragleave="handleDragLeave" @drop="handleDrop">
      <div v-if="attachedFiles.length" class="composer-files-strip" aria-label="待发送文件附件">
        <div v-for="file in attachedFiles" :key="file.id" class="composer-file-chip" :title="file.path">
          <span class="file-ext-badge" :class="fileExtClass(file.extension)">
            {{ fileBadgeText(file.extension) }}
          </span>
          <span class="file-chip-name">{{ file.name }}</span>
          <button type="button" class="file-chip-remove" :title="`移除 ${file.name}`" @click="removeAttachedFile(file.id)">
            <X :size="12" />
          </button>
        </div>
      </div>
      <div v-if="images.length" class="composer-image-strip" aria-label="待发送图片">
        <div v-for="image in images" :key="image.id" class="composer-image-card">
          <button type="button" class="composer-image-preview" :title="`预览 ${image.name}`" @click="requestImagePreview(imageUrl(image), image.name, $event)">
            <img :src="imageUrl(image)" :alt="image.name">
          </button>
          <button type="button" class="composer-image-remove"
            :title="`移除 ${image.name}`" :aria-label="`移除图片 ${image.name}`" @click="removeImage(image.id)">
            <X :size="12" aria-hidden="true" />
          </button>
        </div>
      </div>
      <p v-if="imageNotice" class="composer-image-notice" role="status">{{ imageNotice }}</p>
      <textarea ref="textarea" v-model="value" :disabled="composerControlsDisabled" rows="1"
        :placeholder="disabled ? (disabledPlaceholder || '恢复任务后可继续对话') : '随心输入（支持 @ 引用文件，/ 快捷命令）'"
        aria-label="消息" @input="evaluateTriggers(true)" @click="evaluateTriggers(false)"
        @keydown="handleKeydown" @focusout="handleSlashMenuFocusOut" @paste="handlePaste" />
      <div class="composer-toolbar" :class="{ 'composer-toolbar-acp': acp }">
        <div class="composer-toolbar-left">
          <!-- + Action Button -->
          <button
            ref="plusTrigger"
            class="composer-plus-btn"
            type="button"
            title="添加附件"
            aria-label="添加附件"
            aria-haspopup="menu"
            :aria-expanded="plusMenuOpen"
            :disabled="composerControlsDisabled || selectingFiles"
            @click="togglePlusMenu"
            @keydown="handlePlusMenuKeydown"
          >
            <Plus :size="18" />
          </button>

          <!-- Approval Mode Selector -->
          <SelectMenu
            v-if="acp"
            :key="taskId"
            class="acp-mode-menu"
            variant="composer"
            label="Antigravity 执行模式"
            :model-value="acpMode ?? ''"
            :options="acpModes"
            :disabled="acpOptionsDisabled || !acpModes.length"
            :menu-min-width="220"
            @change="emit('changeAcpSelection', 'mode', $event)"
          />
          <ApprovalModeMenu
            v-else
            :key="taskId"
            :model-value="mode"
            :disabled="composerControlsDisabled || obscured || busy || offline || approvalPending"
            @update:model-value="emit('changeMode', $event)"
          />
          <div v-if="$slots.context" class="composer-toolbar-context">
            <slot name="context" />
          </div>
        </div>

        <div class="composer-toolbar-right">
          <button
            v-if="optimizePrompt"
            type="button"
            class="composer-optimize-btn"
            :title="optimizing ? '正在优化提示词…' : '优化提示词'"
            :aria-label="optimizing ? '正在优化提示词' : '优化提示词'"
            :aria-busy="optimizing"
            :disabled="composerControlsDisabled || busy || optimizing || !value.trim()"
            @click="optimizeCurrentPrompt"
          >
            <LoaderCircle v-if="optimizing" class="spin" :size="15" aria-hidden="true" />
            <Sparkles v-else :size="15" aria-hidden="true" />
          </button>

          <template v-if="acp">
            <SelectMenu
              v-if="acpModels.length"
              :key="`acp-model-${taskId}`"
              class="acp-model-menu"
              variant="composer"
              label="Antigravity 模型"
              :model-value="acpModel"
              :title="acpModelLabel"
              :options="acpModels"
              :disabled="acpOptionsDisabled"
              :menu-min-width="224"
              :searchable="acpModels.length > 8"
              @change="emit('changeAcpSelection', 'model', $event)"
            />
            <SelectMenu
              v-if="acpReasoning.length"
              :key="`acp-reasoning-${taskId}`"
              class="acp-reasoning-menu"
              variant="composer"
              label="Antigravity 思考强度"
              :model-value="acpReasoningLevel"
              :options="acpReasoning"
              :disabled="acpReasoningDisabled"
              @change="emit('changeAcpSelection', 'reasoning', $event)"
            />
          </template>

          <AcpQuotaPopover
            v-if="acp && acpQuotaScope && AcpQuotaPopover"
            :snapshot="acpQuotaSnapshot"
            :selected-model-id="acpModel"
            :selected-model-name="acpModelLabel"
            :loading="acpQuotaLoading"
            :error="acpQuotaError"
            :updated-at="acpQuotaUpdatedAt"
            :context-key="`${acpQuotaScope}:${taskId ?? ''}`"
            :disabled="obscured || acpSendBlocked"
            @refresh="emit('refreshAcpQuota')"
          />

          <!-- Unified Model & Reasoning Depth Menu -->
          <ModelReasoningMenu
            v-if="!acp"
            :model="model"
            :models="models"
            :model-labels="modelLabels"
            :reasoning-level="reasoningLevel"
            :reasoning-levels="reasoningLevels"
            :default-reasoning-level="defaultReasoningLevel"
            :context-key="taskId"
            :model-change-pending="modelChangePending"
            :model-selection-locked="busy || Boolean(compactionStop)"
            :disabled="disabled || obscured"
            @update:model="emit('changeModel', $event)"
            @update:reasoning-level="emit('changeReasoningLevel', $event)"
          />

          <!-- Send / Stop Button -->
          <button
            v-if="compactionStop || (busy && (acp || recovering || !hasDraft))"
            class="send-button active"
            type="button"
            :title="compactionStop ? stopLabel : '停止'"
            :aria-label="stopLabel"
            :disabled="offline || (Boolean(compactionStop) && (disabled || compactionStop === 'cancelling'))"
            @click="emit('stop')"
          >
            <Square :size="13" fill="currentColor" />
          </button>
          <button
            v-if="!compactionStop && (!busy || (!acp && hasDraft))"
            class="send-button"
            type="button"
            :class="{ active: hasDraft }"
            :title="queueHeld || recovering ? '加入待发队列' : busy ? '排队发送（本轮结束后自动发送）' : '发送'"
            :aria-label="busy || queueHeld || recovering ? '排队发送消息' : '发送消息'"
            :disabled="sendDisabled"
            @click="submit"
          >
            <ArrowUp :size="18" />
          </button>
        </div>
      </div>
    </div>
  </div>

  <!-- Plus Context Popover -->
  <Teleport to="body">
    <Transition name="select-popover">
      <section
        v-if="plusMenuOpen && !obscured"
        v-app-overlay="'floating'"
        ref="plusMenu"
        class="composer-plus-popover"
        :class="{ 'chat-docked': plusDocked }"
        :data-placement="plusPlacedAbove ? 'above' : 'below'"
        role="menu"
        aria-label="添加附件与操作"
        :style="plusMenuStyle"
        @keydown="handlePlusMenuKeydown"
      >
        <button
          type="button"
          class="plus-popover-item"
          role="menuitem"
          @click="handlePlusSelectFiles"
        >
          <Paperclip :size="15" />
          <span>附加文件</span>
        </button>
        <button
          type="button"
          class="plus-popover-item"
          role="menuitem"
          @click="handlePlusSelectImages"
        >
          <ImageIcon :size="15" />
          <span>添加图片</span>
        </button>
      </section>
    </Transition>
  </Teleport>

  <Teleport to="body">
    <Transition name="select-popover">
      <section
        v-if="showTriggerPopover && !obscured"
        v-app-overlay="'floating'"
        ref="triggerMenu"
        class="composer-trigger-popover"
        :class="{ 'chat-docked': triggerDocked }"
        data-placement="above"
        role="listbox"
        :aria-label="triggerMatch?.kind === 'command' ? '快捷斜杠命令' : '引用工作区文件'"
        :style="triggerStyle"
        @focusout="handleSlashMenuFocusOut"
      >
        <template v-if="triggerMatch?.kind === 'command'">
          <div v-if="filteredCommands.length === 0" class="composer-trigger-empty">
            没有匹配的命令
          </div>
          <button
            v-for="(cmd, idx) in filteredCommands"
            :key="cmd.id"
            type="button"
            class="composer-trigger-item"
            :class="{ highlighted: idx === triggerHighlighted }"
            :data-trigger-index="idx"
            role="option"
            :aria-selected="idx === triggerHighlighted"
            @mouseenter="triggerHighlighted = idx"
            @mousedown.prevent="selectSlashCommand(cmd)"
          >
            <component :is="commandIcons[cmd.id]" :size="16" class="composer-trigger-icon" aria-hidden="true" />
            <span class="composer-trigger-label">
              <span class="composer-trigger-title">{{ cmd.title }}</span>
              <code class="composer-trigger-cmd">{{ cmd.command }}</code>
            </span>
            <span class="composer-trigger-desc">{{ cmd.description }}</span>
          </button>
        </template>

        <template v-else-if="triggerMatch?.kind === 'mention'">
          <header class="composer-trigger-header">
            <FileText :size="13" aria-hidden="true" />
            <span>工作区文件</span>
            <small v-if="workspacePath">↑↓ 选择 · Enter 引用并附加</small>
          </header>
          <div v-if="!workspacePath" class="composer-trigger-empty">
            请先选择项目工作目录，以检索文件
          </div>
          <div v-else-if="mentionLoading && mentionFiles.length === 0" class="composer-trigger-empty">
            正在索引工作区文件…
          </div>
          <div v-else-if="mentionFiles.length === 0" class="composer-trigger-empty">
            未找到匹配的工作区文件
          </div>
          <button
            v-for="(file, idx) in mentionFiles"
            :key="file.path"
            type="button"
            class="composer-trigger-item"
            :class="{ highlighted: idx === triggerHighlighted }"
            :data-trigger-index="idx"
            role="option"
            :aria-selected="idx === triggerHighlighted"
            :title="file.relativePath"
            @mouseenter="triggerHighlighted = idx"
            @mousedown.prevent="selectMentionFile(file)"
          >
            <span class="composer-trigger-title">{{ file.name }}</span>
            <span class="composer-trigger-desc">{{ file.relativePath }}</span>
          </button>
        </template>
      </section>
    </Transition>
  </Teleport>

</template>

<style scoped>
.composer-plus-popover.chat-docked {
  max-height: var(--chat-popover-available-height);
  overflow: auto;
}

.chat-docked .plus-popover-item {
  overflow-wrap: anywhere;
}

.composer-trigger-popover.chat-docked {
  max-height: min(380px, 50dvh, var(--chat-popover-available-height));
}

.chat-docked .composer-trigger-header,
.chat-docked .composer-trigger-item {
  flex-wrap: wrap;
  overflow-wrap: anywhere;
}

.chat-docked .composer-trigger-cmd {
  flex: 0 1 auto;
  min-width: 0;
}

.chat-docked .composer-trigger-item :is(.composer-trigger-title, .composer-trigger-cmd, .composer-trigger-desc) {
  overflow: visible;
  white-space: normal;
}
</style>
