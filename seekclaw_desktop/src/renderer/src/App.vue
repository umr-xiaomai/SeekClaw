<script setup lang="ts">
import {
  ArrowDown,
  ArrowUp,
  Bug,
  ChevronDown,
  ChevronUp,
  CornerDownLeft,
  Database,
  Folder,
  Gauge,
  GitBranch,
  Hammer,
  Pencil,
  PanelLeft,
  Play,
  RefreshCw,
  Telescope,
  Trash2,
  X
} from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, shallowReactive, shallowRef, watch } from 'vue'
import type { AppearanceTheme, AppInfo, DaemonMessage, DaemonState, WindowMaterial } from '../../shared/ipc'
import { setInputSessionTitle, showsSessionTitleSkeleton } from './session-title'
import AppOverlay from './components/AppOverlay.vue'
import {
  acpModeChoices, decodeAcpHistoryPreview, decodeAcpSession, decodeAcpStatus, decodeAcpUsage,
  isAcpHistoryConfirmationRequired, isAcpMode, resolveAcpMode,
  type AcpContextUsage, type AcpMode, type AcpSessionOptions, type AcpStatus
} from '../../shared/acp'
import { finishesQuestionTurn, parseQuestionResolved } from '../../shared/user-questions'
import { receivePendingUserQuestion, type PendingUserQuestion } from './pending-user-questions'
import AppTitleBar from './components/AppTitleBar.vue'
import WorkspaceSearchDialog from './components/WorkspaceSearchDialog.vue'
import WorkspaceSearchTrigger from './components/WorkspaceSearchTrigger.vue'
import { adjacentSearchIndex, searchMessages, searchTasks, type SearchScope, type TaskSearchFilter } from './workspace-search'
import ActivityBar from './components/ActivityBar.vue'
import AboutDialog from './components/AboutDialog.vue'
import Composer from './components/Composer.vue'
import { useAcpQuota } from './optional-acp'
import ComposerProjectSelector from './components/ComposerProjectSelector.vue'
import ConfigAnomalyDialog from './components/ConfigAnomalyDialog.vue'
import ContextWindowPopover from './components/ContextWindowPopover.vue'
import CreateProjectDialog from './components/CreateProjectDialog.vue'
import InlineApprovalCard from './components/InlineApprovalCard.vue'
import InlineQuestionCard from './components/InlineQuestionCard.vue'

import ConfirmDialog from './components/ConfirmDialog.vue'
import AcpHistoryPreview from './components/AcpHistoryPreview.vue'
import { restoreAcpHistoryDraft, useAcpHistoryConsent, type AcpHistoryConsent } from './acp-history-consent'
import ConversationProcess from './components/ConversationProcess.vue'
import BackgroundTasksBar from './components/BackgroundTasksBar.vue'
import SubAgentConversationPanel from './components/SubAgentConversationPanel.vue'
import SubAgentConcurrencyControl from './components/SubAgentConcurrencyControl.vue'
import ConversationBrowserPanel from './components/ConversationBrowserPanel.vue'
import BrowserApprovalDialog from './components/BrowserApprovalDialog.vue'
import BrowserResultPanel from './components/BrowserResultPanel.vue'
import ArtifactPreviewDialog from './components/ArtifactPreviewDialog.vue'
import { ARTIFACT_PREVIEW_REQUEST, type ArtifactPreviewRequest } from './artifact-preview'
import ImagePreviewPanel from './components/ImagePreviewPanel.vue'
import {
  DEFAULT_IMAGE_PREVIEW_WIDTH,
  IMAGE_PREVIEW_REQUEST,
  MAX_IMAGE_PREVIEW_WIDTH,
  MIN_IMAGE_PREVIEW_WIDTH,
  isImagePreviewSource,
  type ImagePreviewRequest
} from './image-preview'
import FileViewerPanel from './components/FileViewerPanel.vue'
import WorkspaceSidePanel from './components/WorkspaceSidePanel.vue'
import type { DockResizePhase } from './workspace-dock-resize'
import { createConversationSidePanels, type SidePanel, type SidePanelWidthKind } from './conversation-side-panel'
import { SIDE_LINK_OPEN_REQUEST, type SideLinkOpenRequest } from './side-link-preview'
import { resolveMarkdownLinkTarget } from '../../shared/markdown-links'
import { computeThreePaneLayout, DESKTOP_SIDEBAR_WIDTH, loadDesktopSidebarWidth } from './three-pane-layout'
import ConversationToolbar from './components/ConversationToolbar.vue'
import { livePanelTarget } from './browser-result'
import type { BrowserApprovalDecision, BrowserApprovalRequest, ConversationBrowserState } from '../../shared/browser'
import EditMessageDialog from './components/EditMessageDialog.vue'
import GitWorkspacePanel from './components/GitWorkspacePanel.vue'
import { createToolDiffPreview, type ToolDiffPreview } from './conversation-diffs'
import ConversationTimeline from './components/ConversationTimeline.vue'
import ConversationCompactionNotice from './components/ConversationCompactionNotice.vue'
import { clearTaskDraft, getTaskDraft, saveTaskDraft, taskDrafts, type ComposerDraft } from './composer-drafts'
import { clearLocalInputs, copyQueuedMessage, inputKey, openLocalInputs, saveInput, saveQueue } from './local-inputs'
import { createTurnRecovery, holdQueue, restoreQueue, type TurnSnapshot } from './turn-recovery'
import { parseSteerStatus, settleSteer, steerConfirmationParams } from './steer-recovery'
import { extractConversationTurns, findConversationTurn, type ConversationTurn } from './components/conversation-turns'

import ProjectPropertiesDialog from './components/ProjectPropertiesDialog.vue'
import ServerFilePickerDialog from './components/ServerFilePickerDialog.vue'
import SettingsDialog from './components/SettingsDialog.vue'
import SshConnectionDialog from './components/SshConnectionDialog.vue'
import Sidebar from './components/Sidebar.vue'
import { parseSshWorkspacePath, type SshConnectionInfo } from '../../shared/ssh'
import TaskSettingsDialog from './components/TaskSettingsDialog.vue'
import TaskStepList from './components/TaskStepList.vue'
import { toolPlan } from './components/tool-presentation'
import ConversationGoal from './components/ConversationGoal.vue'
import { createSessionGoalSync, type SessionGoal } from './session-goal'
import { computeTurnTaskSteps, type TaskStep } from './task-planner'
import { confirmAction } from './confirmation'
import { finalizeAssistantBubbles } from './conversation-state'
import { isHiddenSystemUserMessage, isInternalUserMessage } from './internal-messages'
import { collectThreadSubAgents, type ThreadSubAgentEntry } from './subagent-activity'
import { isForbiddenProjectPath } from './project-paths'
import { retryRuntimeConnection, RUNTIME_RECONNECT_ATTEMPTS } from './runtime-reconnect'
import { ReasoningLevel } from './types'
import type { ChatMessage, ConversationWidget, FileAttachment, ImageAttachment, ProjectItem, QueuedMessage, SettingsSection, SubAgentActivity, ThreadItem, ThreadStats, ToolActivity } from './types'
import {
  formatModelName,
  formatPromptWithFiles,
  makeId,
  MIN_SIDEBAR_WIDTH,
  normalizePath,
  normalizeReasoningLevel,
  pathName,
  plainImages,
  plainWorkspaceFolders,
  projectContainsPath,
  projectWorkspaceFolders,
  daemonErrorDetail,
  queuedImageUrl,
  queuedMessagePreview,
  samePath,
  sessionScope,
  SIDEBAR_WIDTH_STORAGE_KEY
} from './app-helpers'
import type { RuntimeModelCatalogItem, RuntimeProject, RuntimeSession, RuntimeSessionHeader, RuntimeWorkspace } from './app-helpers'
import {
  applySessionMode,
  hasOlderThreadHistory,
  invalidateThreadHistory,
  moveThreadWorkspace,
  loadOlderThreadHistory,
  loadThreadHistoryDiffs,
  readAllThreadHistory,
  syncThreadSession,
  refreshAllProjectSessions as refreshAllProjectSessionsFromStore,
  refreshGlobalSessions as refreshGlobalSessionsFromStore,
  refreshProjectSessions as refreshProjectSessionsFromStore,
  reloadThreadSession as reloadThreadSessionFromStore
} from './session-sync'
import { expandSubAgentHistory } from './subagent-history'
import { loadMessageHistoryImages } from './history-details'
import { effectiveReasoningLevel, supportedReasoningLevels } from './model-reasoning'
import { buildContextWindowView, findContextWindowCapacity, readContextUsage, type ContextWindowView } from './context-window'
import { createThreadActions } from './thread-actions'
import { createDaemonEventHandler } from './daemon-event-handler'
import type { ComposerCommandId } from './composer-triggers'
import {
  describeSessionApprovalRule,
  enqueuePendingApproval,
  matchesSessionApprovalRule,
  removeFinishedApprovals,
  removePendingApprovalById,
  type PendingToolApproval
} from './tool-approval'
import { useSidebarVisibility } from './sidebar-expansion'
import {
  approachingHistoryStart,
  captureHistoryPosition,
  createConversationScroller,
  historyStartInput,
  restoreHistoryScrollTop
} from './conversation-scroll'
import {
  collectMessageImageSources,
  projectConversationItems,
  projectConversationTurns
} from './conversation-process'
import { conversationSubAgentEmblemIndices } from './subagent-groups'
import {
  computeConversationVirtualWindow,
  conversationItemOffset,
  correctConversationMeasurement
} from './conversation-virtual'
import { isTurnExecuting } from './background-tasks'

const PROJECTS_STORAGE_KEY = 'seekclaw-projects-v2'
const IMPLICIT_DOCUMENTS_MIGRATION_KEY = 'seekclaw-projects-remove-implicit-documents-v2'
const FORBIDDEN_PROJECT_FOLDER = '用户主目录本身及 SeekClaw 数据目录不能用作项目。请选择具体的项目文件夹。'
// The daemon starts a chat turn within milliseconds of receiving the request,
// so a request that produces no event at all within this window is stuck (for
// example the payload never reached the daemon). Reject it instead of leaving
// the task loading forever; once the first event arrives the turn is confirmed
// running and may legitimately take minutes.
const CHAT_FIRST_EVENT_TIMEOUT_MS = 30_000
const starterPrompts = [
  { label: '探索并理解代码', icon: Telescope, tone: 'blue' },
  { label: '构建新功能、应用或工具', icon: Hammer, tone: 'purple' },
  { label: '审查代码并提出修改建议', icon: RefreshCw, tone: 'green' },
  { label: '修复问题和失败', icon: Bug, tone: 'orange' }
] as const
const appInfo = ref<AppInfo>({
  version: '',
  platform: 'win32',
  supportsMica: false,
  defaultWorkspace: '',
  documentsPath: '',
  userProfilePath: ''
})
type AppPage = 'main' | 'settings'

const sidebarOpen = useSidebarVisibility()
const activePage = ref<AppPage>('main')

const sidebarShowButton = ref<HTMLButtonElement | null>(null)

function handleToggleSidebar(): void {
  if (sidebarOpen.value && threePaneLayout.value.autoCollapseSidebar) {
    closeConversationSidePanels()
    return
  }
  sidebarOpen.value = !sidebarOpen.value
  if (sidebarOpen.value && sidebarWidth.value < MIN_SIDEBAR_WIDTH) {
    sidebarWidth.value = DESKTOP_SIDEBAR_WIDTH
    localStorage.setItem(SIDEBAR_WIDTH_STORAGE_KEY, String(DESKTOP_SIDEBAR_WIDTH))
  }
}

function showSidebarFromToolbar(): void {
  handleToggleSidebar()
  void nextTick(() => appBodyRef.value?.querySelector<HTMLButtonElement>('.sidebar-toggle')?.focus())
}

function hideSidebarFromControl(): void {
  sidebarOpen.value = false
  void nextTick(() => sidebarShowButton.value?.focus())
}

const sidebarWidth = ref(loadDesktopSidebarWidth())

function handleSidebarResize(width: number): void {
  sidebarWidth.value = width
  localStorage.setItem(SIDEBAR_WIDTH_STORAGE_KEY, String(width))
}

function handleSidebarResetWidth(): void {
  sidebarWidth.value = DESKTOP_SIDEBAR_WIDTH
  localStorage.setItem(SIDEBAR_WIDTH_STORAGE_KEY, String(DESKTOP_SIDEBAR_WIDTH))
}
const aboutOpen = ref(false)
const sidePanels = createConversationSidePanels()
const browserState = shallowRef<ConversationBrowserState | null>(null)
const browserScopesWithPanelTabs = new Set<string>()
const imagePreviews = shallowReactive(new Map<string, ImagePreviewRequest>())
const imagePreviewPanel = ref<InstanceType<typeof ImagePreviewPanel> | null>(null)
const panelWidths: Record<SidePanelWidthKind, { storageKey: string; width: number; min: number; max?: number }> = {
  browser: { storageKey: 'seekclaw-browser-panel-width-v1', width: 520, min: 320 },
  file: { storageKey: 'seekclaw-file-viewer-width-v1', width: 560, min: 340 },
  artifact: { storageKey: 'seekclaw-artifact-panel-width-v1', width: 560, min: 320 },
  image: { storageKey: 'seekclaw-image-preview-width-v1', width: DEFAULT_IMAGE_PREVIEW_WIDTH,
    min: MIN_IMAGE_PREVIEW_WIDTH, max: MAX_IMAGE_PREVIEW_WIDTH },
  git: { storageKey: 'seekclaw-git-panel-width-v2', width: 390, min: 180 },
  subagent: { storageKey: 'seekclaw-subagent-panel-width-v1', width: 520, min: 320 }
}

for (const panel of Object.values(panelWidths)) {
  try {
    const width = Number(localStorage.getItem(panel.storageKey))
    if (width >= panel.min && width <= (panel.max ?? 1400)) panel.width = width
  } catch { }
}

const sidePanelWidthPreview = shallowRef<{ key: string; kind: SidePanelWidthKind; width: number } | null>(null)
const filePanelMaximized = ref(false)

function resizeSidePanel(key: string, kind: SidePanelWidthKind, width: number, phase: DockResizePhase): void {
  if (key !== sidePanelKey.value || kind !== activeRightPanelMeta.value?.kind) return
  if (phase === 'cancel') {
    sidePanelWidthPreview.value = null
    return
  }
  if (!Number.isFinite(width)) return
  const panel = panelWidths[kind]
  const next = Math.min(panel.max ?? 1400, Math.max(panel.min, Math.round(width)))
  if (phase === 'preview') {
    sidePanelWidthPreview.value = { key, kind, width: next }
    return
  }
  if (kind === 'file') filePanelMaximized.value = false
  const widths = sidePanels.get(key).widths
  if (next !== widths[kind]) sidePanels.update(key, { widths: { ...widths, [kind]: next } })
  sidePanelWidthPreview.value = null
}
const browserError = ref('')
const browserApprovalQueue = ref<BrowserApprovalRequest[]>([])
const activeBrowserApproval = computed(() => browserApprovalQueue.value[0] ?? null)
let unsubscribeBrowser: (() => void) | undefined
let unsubscribeBrowserApproval: (() => void) | undefined
let browserStateSequence = 0
let browserOpenSequence = 0

function handleBrowserApprovalRequest(req: BrowserApprovalRequest): void {
  browserApprovalQueue.value = [...browserApprovalQueue.value, req]
}

async function decideBrowserApproval(decision: BrowserApprovalDecision): Promise<void> {
  browserApprovalQueue.value = browserApprovalQueue.value.filter((item) => item.id !== decision.id)
  await window.seekclaw.browser.decideApproval?.(decision).catch(() => undefined)
}
function closeConversationBrowser(key = sidePanelKey.value): void {
  if (sidePanels.get(key).panel?.kind !== 'browser') return
  if (key === sidePanelKey.value && !imagePreview.value) {
    closeConversationSidePanels()
  } else {
    sidePanels.close(key)
  }
}

function handleBrowserState(state: ConversationBrowserState): void {
  // Track panel tabs per browser scope so a close can land after switching conversations.
  if (state.tabs.length) {
    browserScopesWithPanelTabs.add(state.scope)
  } else if (browserScopesWithPanelTabs.delete(state.scope)) {
    closeConversationBrowser(`session:${state.sessionId}`)
  }
  if (state.sessionId !== activeThread.value?.sessionId) return
  ++browserStateSequence
  browserState.value = state
}

function handleBrowserChange(state: ConversationBrowserState): void {
  handleBrowserState(state)
  if (!state.agentInvocation) return
  const key = `session:${state.sessionId}`
  if (sidePanels.get(key).browserHandled) return
  if (key === sidePanelKey.value) ++browserOpenSequence
  sidePanels.agentInvoked(key)
}

function showConversationBrowser(state: ConversationBrowserState): void {
  if (state.sessionId !== activeThread.value?.sessionId) return
  const panel = activeSidePanel.value
  handleBrowserState(state)
  openSidePanel({ kind: 'browser', expanded: panel?.kind === 'browser' && panel.expanded })
}

function openBrowserResult(tool: ToolActivity, sessionId: string | null | undefined = activeThread.value?.sessionId): void {
  openSidePanel({ kind: 'browser-result', tool, toolId: tool.callId ?? tool.id, sessionId })
}

const liveBrowserResult = computed(() => livePanelTarget(browserState.value, browserResult.value))

async function openLiveBrowserFromResult(): Promise<void> {
  const live = liveBrowserResult.value
  const result = browserResult.value
  if (!live) return
  const sequence = ++browserOpenSequence
  let { state } = live
  if (live.tabId && live.tabId !== state.activeTabId) {
    try {
      state = await window.seekclaw.browser.command(state.scope, { action: 'select', tab_id: live.tabId })
    } catch {
      return
    }
    if (state.activeTabId !== live.tabId) return
  }
  if (sequence !== browserOpenSequence || result !== browserResult.value || activePage.value !== 'main') return
  showConversationBrowser(state)
}

async function toggleConversationBrowser(): Promise<void> {
  const panel = activeSidePanel.value
  if (!imagePreview.value && (panel?.kind === 'browser' || panel?.kind === 'browser-result')) {
    closeConversationSidePanels()
    return
  }
  await openConversationBrowser()
}

async function openConversationBrowser(): Promise<void> {
  const thread = activeThread.value
  if (!thread) return
  const sequence = ++browserOpenSequence
  browserError.value = ''
  try {
    const project = projects.value.find(project => project.id === thread.projectId)
    if (project) await ensureRuntimeProject(project)
    const scope = sessionScope(thread, project)
    const sessionId = await prepareDraftSession(thread, scope)
    if (!sessionId) return
    const state = await window.seekclaw.browser.open({ ...scope, sessionId })
    if (sequence !== browserOpenSequence || thread !== activeThread.value || activePage.value !== 'main') return
    showConversationBrowser(state)
  } catch (reason) {
    if (sequence === browserOpenSequence && thread === activeThread.value) {
      browserError.value = reason instanceof Error ? reason.message : String(reason)
    }
  }
}

const settingsSection = ref<SettingsSection>('general')
const titleBarPage = computed(() => {
  if (activePage.value !== 'settings') return activePage.value
  const section = settingsSection.value
  return section === 'customization' || section === 'scheduled' || section === 'archived' ? section : 'settings'
})
const taskSettingsThreadId = ref('')
const worktreeBusy = ref(false)
const worktreeError = ref('')
const activePropertiesProject = ref<ProjectItem | null>(null)
const projectNameSaving = ref(false)
const projectNameError = ref('')
const storedAccentColor = localStorage.getItem('seekclaw-accent-color') || 'default'
const accentColor = ref<string>(storedAccentColor)
const storedMonoFontFamily = localStorage.getItem('seekclaw-mono-font-family') || ''
const monoFontFamily = ref<string>(storedMonoFontFamily)
const storedZoom = localStorage.getItem('seekclaw-zoom-factor')
const zoomFactor = ref<number>(
  storedZoom ? Math.max(0.75, Math.min(1.5, parseFloat(storedZoom) || 1.0)) : 1.0
)
const SESSION_STATS_STORAGE_KEY = 'seekclaw-show-session-stats'
const showSessionStats = ref(localStorage.getItem(SESSION_STATS_STORAGE_KEY) !== 'false')
const keepRunning = ref(localStorage.getItem('seekclaw-keep-running') === 'true')
const worktreesEnabled = ref(true)
const turnRecoverySupported = ref(false)
const steerReceiptsSupported = ref(false)
const steerRequests = new Set<string>()
const concurrencySupported = ref(false)

function changeKeepRunning(enabled: boolean): void {
  keepRunning.value = enabled
  localStorage.setItem('seekclaw-keep-running', String(enabled))
}

function resetLocalInputs(): void {
  recovery.stop()
  taskDrafts.clear()
  clearLocalInputs()
  changeKeepRunning(false)
  if (activeThread.value) composer.value?.clearSubmittedDraft(inputKey(activeThread.value))
}
const storedTheme = localStorage.getItem('seekclaw-theme')
const theme = ref<AppearanceTheme>(
  storedTheme === 'light' || storedTheme === 'dark' || storedTheme === 'system' ? storedTheme : 'system')
const storedWindowMaterial = localStorage.getItem('seekclaw-window-material')
const windowMaterial = ref<WindowMaterial>(storedWindowMaterial === 'mica' ? 'mica' : 'acrylic')
const daemonState = ref<DaemonState>({ connected: false, endpoint: '' })
const localAcp = __SEEKCLAW_ENABLE_ACP__ && Boolean(window.seekclaw.acp)
const acpStatus = ref<AcpStatus>()
const acpEnabled = computed(() => localAcp && acpStatus.value?.enabled === true)
const acpSwitching = computed(() => localAcp && acpStatus.value?.switching === true)
const acpPreflight = ref(false)
const acpHistoryRetry = reactive(new Set<string>())
const { historyReview, reviewHistory, settleHistoryReview, toggleHistoryOption, refreshHistoryReview } = useAcpHistoryConsent()
const acpHistoryDialog = { title: '将以下历史发送给 Antigravity？', message: '', confirmLabel: '发送历史并继续' }
const acpHistoryRetryNotice = 'Antigravity 会话绑定已中断或历史已变化，本轮消息已退回草稿。请再次点击发送，核对最新历史预览。'
const acpQuotaScope = computed(() => {
  const status = acpStatus.value
  if (!acpEnabled.value || !daemonState.value.connected || !status?.available || acpSwitching.value) return
  return JSON.stringify([daemonState.value.endpoint, status.executablePath, status.resolvedExecutablePath, status.version])
})
const { snapshot: acpQuotaSnapshot, loading: acpQuotaLoading, error: acpQuotaError, updatedAt: acpQuotaUpdatedAt,
  refresh: refreshAcpQuota, invalidate: invalidateAcpQuota } = useAcpQuota(() => acpQuotaScope.value)

function applyAcpSettingsStatus(status: AcpStatus): void {
  // Rechecking the CLI also invalidates data from a previous external sign-in.
  const previousScope = acpQuotaScope.value
  applyAcpStatus(status)
  if (previousScope && previousScope === acpQuotaScope.value) invalidateAcpQuota()
}
const acpNotice = ref('')
let acpStatusSequence = 0
const acpUsage = reactive(new Map<string, AcpContextUsage>())
const acpCapabilities = reactive(new Map<string, AcpSessionOptions>())
// Undefined follows the session, null clears an override back to the CLI default.
const acpSelections = reactive(new Map<string, {
  mode?: AcpMode; model?: string | null; reasoning?: string | null; reasoningModelId?: string
}>())
const acpDiscoveredOptions = reactive(new Map<string, AcpSessionOptions>())
const acpDiscoveryFailure = ref<{ key: string; message: string }>()
let acpBackendRevision = 0

function clearAcpOptions(): void {
  acpBackendRevision++
  acpDiscoveredOptions.clear()
  acpDiscoveryFailure.value = undefined
  acpCapabilities.clear()
}

function applyAcpStatus(status: AcpStatus): void {
  acpStatusSequence++
  if (status.enabled !== acpStatus.value?.enabled || status.available !== acpStatus.value?.available
    || status.executablePath !== acpStatus.value?.executablePath
    || status.resolvedExecutablePath !== acpStatus.value?.resolvedExecutablePath) clearAcpOptions()
  acpStatus.value = status
  acpNotice.value = ''
}

async function refreshAcpStatus(): Promise<void> {
  if (!localAcp) return
  const sequence = ++acpStatusSequence
  try {
    const response = await window.seekclaw.daemon.request('acp.status', undefined, { timeoutMs: 4_000 })
    const status = decodeAcpStatus(response.details) ?? decodeAcpStatus(JSON.parse(response.data))
    if (status && sequence === acpStatusSequence) applyAcpStatus(status)
  } catch { /* Runtimes without ACP support retain the native composer. */ }
}
const reconnecting = ref(false)
const reconnectAttempt = ref(0)
const configAnomaly = ref<{
  hasAnomaly: boolean
  detail?: string
  configFile?: string
  backupFile?: string
} | null>(null)
const rebuildingConfig = ref(false)
const projects = ref<ProjectItem[]>([])
const projectsReady = ref(false)
const threads = ref<ThreadItem[]>([])
const activeThreadId = ref('')
const selectedProjectId = ref('')
const runtimeWorkspacePath = ref('')
let lastOpenedProjectPath = ''
const models = ref<string[]>([])
const modelCatalog = ref<RuntimeModelCatalogItem[]>([])
const defaultModel = ref('')
const savingDefaultModel = ref(false)
const pendingModelChanges = reactive(new Set<string>())
const savingReasoningLevels = shallowReactive(new Map<string, ReasoningLevel>())
const nextTurnReasoning = shallowReactive(new Map<string, ReasoningLevel>())
const sessionEdits = reactive(new Set<string>())
const modelChangeCompletions = new Map<string, Promise<void>>()
let defaultModelChangeCompletion: Promise<void> | undefined
const preparingSessions = new Map<string, Promise<string>>()
const REASONING_DEFAULTS_STORAGE_KEY = 'seekclaw-model-reasoning-defaults'
let reasoningDefaultsImport: Promise<RuntimeModelCatalogItem[] | undefined> | undefined
let modelSelectionRevision = 0

function loadModelReasoningDefaults(): Map<string, ReasoningLevel> {
  const defaults = new Map<string, ReasoningLevel>()
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(REASONING_DEFAULTS_STORAGE_KEY) ?? '{}')
    if (typeof stored !== 'object' || stored === null || Array.isArray(stored)) return defaults
    for (const [model, level] of Object.entries(stored)) {
      if (model) defaults.set(model, normalizeReasoningLevel(level))
    }
  } catch { /* A missing or malformed preference leaves the catalog defaults in effect. */ }
  return defaults
}

function importLegacyReasoningDefaults(): Promise<RuntimeModelCatalogItem[] | undefined> {
  const legacy = loadModelReasoningDefaults()
  if (!legacy.size) return Promise.resolve(undefined)
  reasoningDefaultsImport ??= (async () => {
    try {
      const response = await window.seekclaw.daemon.request('model.defaults.import', {
        preferences: Object.fromEntries(legacy)
      })
      const catalog = JSON.parse(response.data) as RuntimeModelCatalogItem[]
      try { localStorage.removeItem(REASONING_DEFAULTS_STORAGE_KEY) } catch { /* Import remains idempotent. */ }
      return catalog
    } catch {
      return undefined
    } finally {
      reasoningDefaultsImport = undefined
    }
  })()
  return reasoningDefaultsImport
}
const approvalModeChanges = shallowReactive(new Map<string, Promise<void>>())
const draftApprovalModes = shallowReactive(new WeakMap<ThreadItem, { scope: string; mode: string }>())
const busy = computed(() => Boolean(activeThread.value?.running))
const scrollArea = ref<HTMLElement | null>(null)
const conversationContent = ref<HTMLElement | null>(null)
let conversationResizeObserver: ResizeObserver | undefined
const composer = ref<InstanceType<typeof Composer> | null>(null)
const autoFollowConversation = ref(true)
const conversationLoading = ref(false)
const conversationLoadError = ref('')
const conversationQuery = ref('')
const searchHitId = ref('')
const searchDialog = ref<InstanceType<typeof WorkspaceSearchDialog> | null>(null)
const searchOpen = ref(false)
const searchOverlayOpen = ref(false)
const searchScope = ref<SearchScope>('global')
const searchQuery = ref('')
const taskSearchFilter = ref<TaskSearchFilter>('active')
const searchPinnedIds = shallowRef<ReadonlySet<string>>(new Set())
const searchRestorePending = ref('')
const searchRestoreError = ref('')
let searchReturnFocus: HTMLElement | null = null
let searchSelection: { scope: SearchScope; id: string; query: string; threadId: string } | null = null
const turnHeights = shallowReactive(new Map<string, number>())
const expandedProcesses = shallowReactive(new Map<string, boolean>())
const emptyActivityDisclosures: ReadonlySet<string> = new Set()
const turnActivityDisclosures = shallowReactive(new Map<string, ReadonlySet<string>>())
const turnSubAgentDisclosures = shallowReactive(new Map<string, ReadonlyMap<string, boolean>>())

function setTurnSubAgentDisclosure(turnId: string, id: string, expanded: boolean): void {
  const key = turnViewKey(turnId)
  const next = new Map(turnSubAgentDisclosures.get(key))
  next.set(id, expanded)
  turnSubAgentDisclosures.set(key, next)
}

function turnViewKey(turnId: string): string {
  return `${activeThreadId.value}:${turnId}`
}

function setTurnActivityDisclosure(turnId: string, id: string, expanded: boolean): void {
  const key = turnViewKey(turnId)
  const current = turnActivityDisclosures.get(key) ?? emptyActivityDisclosures
  if (current.has(id) === expanded) return
  const next = new Set(current)
  if (expanded) next.add(id)
  else next.delete(id)
  if (next.size) turnActivityDisclosures.set(key, next)
  else turnActivityDisclosures.delete(key)
}
const conversationScrollTop = ref(0)
const conversationViewportHeight = ref(600)
const conversationContentOffset = ref(0)
const conversationSelectionToken = { value: 0 }

const activeThread = computed(() => threads.value.find((thread) => thread.id === activeThreadId.value))
const activeDraftScope = computed(() => {
  const thread = activeThread.value
  if (!thread || thread.sessionId) return undefined
  return JSON.stringify(sessionScope(thread, projects.value.find(project => project.id === thread.projectId)))
})
const draftDefaultApprovalMode = ref<{ scope: string; mode: string }>()
const mode = computed(() => {
  const thread = activeThread.value
  if (thread?.sessionId) return thread.approvalMode ?? ''
  const scope = activeDraftScope.value
  const selected = thread && draftApprovalModes.get(thread)
  if (selected && selected.scope === scope) return selected.mode
  const fallback = draftDefaultApprovalMode.value
  return fallback && fallback.scope === scope ? fallback.mode : ''
})

watch([activeDraftScope, () => daemonState.value.connected], async ([scope, connected], _, onCleanup) => {
  draftDefaultApprovalMode.value = undefined
  if (!scope || !connected) return
  let current = true
  onCleanup(() => { current = false })
  try {
    const response = await window.seekclaw.daemon.request('agent.mode.get', JSON.parse(scope))
    if (current) draftDefaultApprovalMode.value = { scope, mode: response.data }
  } catch { /* Session creation resolves the authoritative default. */ }
}, { immediate: true })

function draftApprovalMode(thread: ThreadItem, scope: Record<string, unknown>): string | undefined {
  const selected = draftApprovalModes.get(thread)
  return selected?.scope === JSON.stringify(scope) ? selected.mode : undefined
}

function threadSidePanelKey(thread: ThreadItem): string {
  return thread.sessionId ? `session:${thread.sessionId}` : `draft:${thread.id}:${thread.projectId ?? ''}`
}

const sidePanelKey = computed(() => activeThread.value
  ? threadSidePanelKey(activeThread.value) : `workspace:${selectedProjectId.value}`)
const activeSidePanel = computed(() => sidePanels.get(sidePanelKey.value).panel)
const panelResize = computed(() => {
  const key = sidePanelKey.value
  const resize = (kind: SidePanelWidthKind) => (width: number, phase: DockResizePhase = 'commit') =>
    resizeSidePanel(key, kind, width, phase)
  return {
    browser: resize('browser'),
    subagent: resize('subagent'),
    artifact: resize('artifact'),
    file: resize('file'),
    image: resize('image'),
    git: resize('git')
  }
})
const imagePreview = computed(() => imagePreviews.get(sidePanelKey.value))
const gitPanel = computed(() => activeSidePanel.value?.kind === 'git' ? activeSidePanel.value : null)
const filePanel = computed(() => activeSidePanel.value?.kind === 'files' ? activeSidePanel.value : null)
const artifactPreview = computed(() => {
  const panel = activeSidePanel.value
  return panel?.kind === 'artifact' ? panel.request : null
})
const browserResult = computed(() => {
  const panel = activeSidePanel.value
  if (panel?.kind !== 'browser-result') return null
  const tool = panel.tool ?? (panel.sessionId === activeThread.value?.sessionId
    ? activeThread.value?.messages.flatMap(message => message.tools ?? []).find(item => item.callId === panel.toolId)
    : undefined)
  return tool ? { tool, sessionId: panel.sessionId } : null
})
const activeThreadSubAgents = computed<ThreadSubAgentEntry[]>(() => {
  return collectThreadSubAgents(activeThread.value?.messages ?? [])
})
const activeSubAgent = computed(() => {
  const panel = activeSidePanel.value
  if (panel?.kind !== 'subagent') return null
  return activeThreadSubAgents.value.find(({ agent }) => agent.id === panel.id)?.agent ?? panel.agent ?? null
})

function bindSidePanelSession(thread: ThreadItem, sessionId: string): void {
  const draftKey = inputKey(thread)
  const previousKey = threadSidePanelKey(thread)
  const nextKey = `session:${sessionId}`
  if (!thread.sessionId) {
    sidePanels.migrate(previousKey, nextKey)
    const image = imagePreviews.get(previousKey)
    if (image) {
      imagePreviews.set(nextKey, image)
      imagePreviews.delete(previousKey)
    }
  }
  thread.sessionId = sessionId
  if (draftKey !== inputKey(thread)) {
    const draft = getTaskDraft(draftKey)
    if (draft) {
      saveTaskDraft(inputKey(thread), draft.value, draft.images, draft.files)
      clearTaskDraft(draftKey)
    }
    if (thread.queuedMessages?.length) {
      saveQueue(thread)
      void saveInput('queue', draftKey)
    }
  }
}

function openSubAgent(agent: SubAgentActivity): void {
  if (!activeThread.value?.sessionId) return
  openSidePanel({ kind: 'subagent', id: agent.id, agent })
}

watch(activeThreadId, () => { ++browserOpenSequence }, { flush: 'sync' })
watch(() => [activeThread.value?.sessionId, daemonState.value.connected] as const, async ([id, connected], previous) => {
  const sequence = ++browserStateSequence
  if (id !== previous?.[0]) {
    if (browserState.value?.sessionId !== id) browserState.value = null
    browserError.value = ''
  }
  if (id && connected) {
    const state = await window.seekclaw.browser.state(id).catch(() => null)
    if (sequence === browserStateSequence) {
      if (state) handleBrowserState(state)
      else browserState.value = null
    }
  }
})
const activeModel = computed(() => activeThread.value?.modelRef ?? defaultModel.value)
const projectPropertiesModel = computed(() => {
  const thread = activeThread.value
  if (thread?.sessionId && thread.modelRef && thread.projectId === activePropertiesProject.value?.id) {
    return activeModel.value
  }
  return undefined
})
const composerContextWindow = computed(() => activeThread.value && activeModel.value
  ? buildContextWindowView(activeThread.value, activeModel.value,
    findContextWindowCapacity(modelCatalog.value, activeModel.value))
  : undefined)
function reasoningLevelsFor(modelRef: string): ReasoningLevel[] {
  return supportedReasoningLevels(modelCatalog.value.find((model) => model.ref === modelRef)?.reasoning)
}

function defaultReasoningFor(modelRef: string): ReasoningLevel {
  const model = modelCatalog.value.find((item) => item.ref === modelRef)
  return effectiveReasoningLevel(normalizeReasoningLevel(model?.requestDefaultReasoningLevel), reasoningLevelsFor(modelRef))
}

function isUnstartedThread(thread: ThreadItem): boolean {
  if (thread.sessionId) return thread.hasStarted === false && !thread.running
  return !thread.hasStarted && !thread.running && thread.messages.length === 0
}

function pendingModelChangeFor(thread: ThreadItem): Promise<void> | undefined {
  return modelChangeCompletions.get(thread.id)
    ?? (!thread.modelRef && isUnstartedThread(thread) ? defaultModelChangeCompletion : undefined)
}

function modelSettingsFor(thread: ThreadItem): { modelRef?: string; reasoningLevel: ReasoningLevel } {
  const modelRef = thread.modelRef ?? (defaultModel.value || undefined)
  const reasoningLevel = nextTurnReasoning.get(thread.id) ?? reasoningForThread(thread, modelRef ?? '')
  return { modelRef, reasoningLevel }
}

async function prepareDraftSession(thread: ThreadItem, scope: Record<string, unknown>): Promise<string | undefined> {
  let pending: Promise<void> | undefined
  while ((pending = pendingModelChangeFor(thread))) await pending
  if (thread.sessionId) return thread.sessionId
  if (thread.running || thread.archived) return undefined
  const inFlight = preparingSessions.get(thread.id)
  if (inFlight) return inFlight
  const selection = modelSettingsFor(thread)
  const prepare = (async () => {
    const response = await window.seekclaw.daemon.request('session.new', {
      ...scope, ...selection, networkEnabled: thread.networkEnabled ?? true,
      approvalMode: draftApprovalMode(thread, scope)
    })
    const sessionId = response.data
    bindSidePanelSession(thread, sessionId)
    if (typeof response.details?.approvalMode === 'string') thread.approvalMode = response.details.approvalMode
    thread.modelRef = selection.modelRef
    thread.reasoningLevel ??= selection.reasoningLevel
    thread.sessionLoaded = true
    thread.hasStarted = false
    if (thread.titleSource === 'manual') {
      await window.seekclaw.daemon.request('session.update', { ...scope, id: sessionId, title: thread.title })
    }
    return sessionId
  })()
  preparingSessions.set(thread.id, prepare)
  try {
    return await prepare
  } finally {
    preparingSessions.delete(thread.id)
  }
}

function reasoningForThread(thread: ThreadItem | undefined, modelRef: string): ReasoningLevel {
  const fallback = defaultReasoningFor(modelRef)
  return effectiveReasoningLevel(thread?.sessionId ? thread.reasoningLevel ?? fallback : fallback,
    reasoningLevelsFor(modelRef))
}

const activeDefaultReasoningLevel = computed(() => defaultReasoningFor(activeModel.value))
const activeReasoningLevel = computed(() => {
  const thread = activeThread.value
  const selected = thread ? savingReasoningLevels.get(thread.id) ?? nextTurnReasoning.get(thread.id) : undefined
  return selected ?? reasoningForThread(thread, activeModel.value)
})
const composerModelChangePending = computed(() => Boolean(activeThread.value && (
  pendingModelChanges.has(activeThread.value.id) || (savingDefaultModel.value && isUnstartedThread(activeThread.value))
)))
const activeModelCatalogItem = computed(() =>
  modelCatalog.value.find((model) => model.ref === activeModel.value)
)
const composerModels = computed(() => {
  const separator = defaultModel.value.indexOf('/')
  if (separator < 1) return []
  const providerPrefix = defaultModel.value.slice(0, separator + 1)
  return models.value.filter((model) => model.startsWith(providerPrefix))
})
const activeModelSupportsImages = computed(() =>
  activeModelCatalogItem.value?.capabilities?.vision === true)
const activeModelReasoningLevels = computed(() => reasoningLevelsFor(activeModel.value))
const composerModelLabels = computed(() => new Map(modelCatalog.value.map((model) => [model.ref, {
  id: model.id?.trim() || formatModelName(model.ref),
  name: model.displayName?.trim() || model.alias?.trim() || formatModelName(model.ref)
}])))
const activeImageSources = computed<Record<string, string>>(() =>
  collectMessageImageSources(activeThread.value?.messages ?? [])
)
const activeProject = computed(() => {
  const projectId = activeThread.value ? activeThread.value.projectId : selectedProjectId.value
  return projects.value.find((project) => project.id === projectId)
})
let cachedGitPanelProject: { source?: ProjectItem; workspace?: string; resolved?: ProjectItem } = {}
const gitPanelProject = computed<ProjectItem | undefined>(() => {
  const project = activeProject.value
  const workspace = activeThread.value?.executionWorkspace || ''
  if (!project || !workspace || project.path === workspace) {
    cachedGitPanelProject = {}
    return project
  }
  if (cachedGitPanelProject.source === project && cachedGitPanelProject.workspace === workspace && cachedGitPanelProject.resolved) {
    return cachedGitPanelProject.resolved
  }
  const resolved = { ...project, path: workspace }
  cachedGitPanelProject = { source: project, workspace, resolved }
  return resolved
})
const globalTaskActive = computed(() => activeThread.value ? !activeThread.value.projectId : !selectedProjectId.value)
const currentWorkspacePath = computed(() => activeProject.value?.path || runtimeWorkspacePath.value || '')

const isGlobalExplicit = ref(false)
const sshConnections = ref<SshConnectionInfo[]>([])
const selectedSshConnectionId = ref<string | null>(null)
const createProjectOpen = ref(false)
const createProjectInitialSshId = ref<string | null>(null)
const sshDialogOpen = ref(false)
const sshDialogSource = ref<'composer' | 'createProject' | null>(null)

const activeSshConnectionId = computed(() => {
  if (activeProject.value) {
    return parseSshWorkspacePath(activeProject.value.path)?.connectionId ?? null
  }
  if (activeThread.value?.sshConnectionId) {
    return activeThread.value.sshConnectionId
  }
  return selectedSshConnectionId.value
})

const showComposerProjectSelector = computed(() => {
  if (activePage.value !== 'main') return false
  if (conversationLoading.value) return false
  if (!activeThread.value) return true
  return activeThread.value.messages.length === 0 && !activeThread.value.running
})

const showWelcomeProjectSelector = computed(() =>
  showComposerProjectSelector.value && Boolean(activeThread.value) && !conversationLoadError.value
)

async function loadSshConnections(): Promise<void> {
  if (!daemonState.value.connected) return
  try {
    const res = await window.seekclaw.daemon.request('ssh.list')
    const parsed = JSON.parse(res.data) as { connections?: SshConnectionInfo[] }
    sshConnections.value = Array.isArray(parsed.connections) ? parsed.connections : []
    if (selectedSshConnectionId.value && !sshConnections.value.some((c) => c.id === selectedSshConnectionId.value)) {
      selectedSshConnectionId.value = null
    }
  } catch {
    // ignore if daemon does not support ssh yet
  }
}

function onSelectProjectFromComposer(project: ProjectItem): void {
  isGlobalExplicit.value = false
  selectedProjectId.value = project.id
  const ssh = parseSshWorkspacePath(project.path)
  selectedSshConnectionId.value = ssh?.connectionId ?? null
  if (activeThread.value && activeThread.value.messages.length === 0) {
    activeThread.value.projectId = project.id
    activeThread.value.sshConnectionId = ssh?.connectionId
  } else if (!activeThread.value) {
    newTask(project.id)
  }
}

function onSelectGlobalFromComposer(): void {
  isGlobalExplicit.value = true
  selectedProjectId.value = ''
  if (activeThread.value && activeThread.value.messages.length === 0) {
    activeThread.value.projectId = undefined
    activeThread.value.sshConnectionId = selectedSshConnectionId.value ?? undefined
  } else if (!activeThread.value) {
    newTask(undefined)
  }
}

function onSelectSshFromComposer(connectionId: string | null): void {
  selectedSshConnectionId.value = connectionId
  if (activeProject.value) {
    const projSshId = parseSshWorkspacePath(activeProject.value.path)?.connectionId ?? null
    if (projSshId !== connectionId) {
      selectedProjectId.value = ''
      isGlobalExplicit.value = true
      if (activeThread.value && activeThread.value.messages.length === 0) {
        activeThread.value.projectId = undefined
      }
    }
  }
  if (activeThread.value && activeThread.value.messages.length === 0) {
    activeThread.value.sshConnectionId = connectionId ?? undefined
  }
}

function openSshDialogFrom(source: 'composer' | 'createProject'): void {
  sshDialogSource.value = source
  sshDialogOpen.value = true
}

function handleSshSavedFromModal(connection: SshConnectionInfo, allConnections: SshConnectionInfo[]): void {
  sshConnections.value = allConnections
  sshDialogOpen.value = false
  const source = sshDialogSource.value
  sshDialogSource.value = null
  if (source === 'composer') {
    onSelectSshFromComposer(connection.id)
  } else if (source === 'createProject') {
    createProjectInitialSshId.value = connection.id
  }
}

function handleCreateProjectFromComposer(): void {
  createProjectInitialSshId.value = activeSshConnectionId.value
  createProjectOpen.value = true
}

const activeBranch = ref('')
const branchRevision = ref(0)

const activeWorkspaceForBranch = computed(() =>
  activeThread.value?.executionWorkspace || activeProject.value?.path || ''
)

watch([activeWorkspaceForBranch, branchRevision], async ([workspacePath], _, onCleanup) => {
  activeBranch.value = ''
  if (!workspacePath || parseSshWorkspacePath(workspacePath) || !window.seekclaw?.project?.gitBranch) return
  let current = true
  onCleanup(() => { current = false })
  try {
    const branch = await window.seekclaw.project.gitBranch(workspacePath)
    if (current) activeBranch.value = branch
  } catch {
    if (current) activeBranch.value = ''
  }
}, { immediate: true })

function refreshActiveBranch(workspacePath: string): void {
  if (workspacePath === activeWorkspaceForBranch.value) branchRevision.value++
}

const composerCaption = computed(() => {
  if (conversationLoading.value) return '正在读取会话历史…'
  if (!activeThread.value) return '选择一个任务，或新建任务开始。'
  if (activeThread.value.archived) return '此任务已归档，恢复后可继续。'
  return ''
})
const composerBranch = computed(() => !acpEnabled.value && !acpSwitching.value && !composerCaption.value
  ? activeBranch.value : '')
const concurrencyScope = computed(() => {
  const thread = activeThread.value
  if (!concurrencySupported.value || !thread?.sessionId || !daemonState.value.connected
    || acpEnabled.value || acpSwitching.value || composerCaption.value || activeQuestion.value
    || (thread.projectId && !activeProject.value)) return
  return sessionScope(thread, activeProject.value)
})
const backgroundTasksTarget = computed(() => {
  const thread = activeThread.value
  if (!thread?.sessionId || thread.archived || conversationLoading.value
    || acpEnabled.value || acpSwitching.value || (thread.projectId && !activeProject.value)) return undefined
  return { sessionId: thread.sessionId, scope: sessionScope(thread, activeProject.value), contextKey: thread.id }
})
const backgroundTasksTurnExecuting = computed(() => isTurnExecuting(activeThread.value))
const compactSessionTokens = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 1 })
const sessionSpeedFormatter = new Intl.NumberFormat('en', { maximumFractionDigits: 1, useGrouping: false })
const composerSessionStats = computed(() => {
  if (acpEnabled.value || acpSwitching.value || composerCaption.value || !showSessionStats.value) return undefined
  const stats = activeThread.value?.stats
  const rounds = stats?.llmRounds ?? 0
  const steps = stats?.executionSteps ?? 0
  const inputTokens = stats?.inputTokens ?? 0
  const outputTokens = stats?.outputTokens ?? 0
  const totalInputTokens = stats?.totalInputTokens ?? 0
  const cachedInputTokens = stats?.cachedInputTokens ?? 0
  const outputElapsedMs = stats?.outputElapsedMs ?? 0

  // Total input already includes cached tokens. Older sessions may only have raw input.
  const input = totalInputTokens || inputTokens
  const total = input + outputTokens
  if (!rounds && !steps && !total) return undefined

  let activity = `${rounds.toLocaleString()} 轮`
  if (steps > 0) activity += ` ${steps.toLocaleString()} 步`
  const sessionSpeed = composerContextWindow.value?.sessionTokensPerSecond
    ?? (outputTokens > 0 && outputElapsedMs > 0 ? outputTokens * 1000 / outputElapsedMs : undefined)
  if (sessionSpeed !== undefined) {
    const speed = sessionSpeedFormatter.format(sessionSpeed)
    activity += ` · ${speed} tok/s`
  }

  const cache = totalInputTokens > 0
    ? `会话缓存命中 ${Math.min(100, Math.round(cachedInputTokens / totalInputTokens * 100))}%`
    : ''
  const tokenDetail = [
    `合计 ${total.toLocaleString()} tok`,
    `输入 ${input.toLocaleString()}`,
    `输出 ${outputTokens.toLocaleString()}`
  ]
  if (input !== inputTokens) tokenDetail.push(`原始输入 ${inputTokens.toLocaleString()}`)
  if (totalInputTokens > 0 || cachedInputTokens > 0) tokenDetail.push(`缓存读取 ${cachedInputTokens.toLocaleString()}`)
  if (cache) tokenDetail.push(cache)

  return {
    activity,
    tokens: total > 0 ? [`${compactSessionTokens.format(total)} tok`, cache].filter(Boolean).join(' · ') : '',
    tokenDetail: tokenDetail.join(' · ')
  }
})
const settingsThread = computed(() => threads.value.find((thread) => thread.id === taskSettingsThreadId.value))
const settingsProject = computed(() => projects.value.find((project) => project.id === settingsThread.value?.projectId))
const conversationTitle = computed(() =>
  activeThread.value?.title || activeProject.value?.name || '任务')
const conversationProjectName = computed(() => activeThread.value ? activeProject.value?.name : undefined)
const conversationFullTitle = computed(() => conversationProjectName.value
  ? `${conversationProjectName.value} / ${conversationTitle.value}`
  : conversationTitle.value)
const runtimeConnectionLabel = computed(() => {
  if (reconnecting.value) return `正在重连 ${reconnectAttempt.value}/${RUNTIME_RECONNECT_ATTEMPTS}`
  return 'Runtime 离线'
})

const sessionSyncContext = { daemonState, threads }
const recovery = createTurnRecovery({
  connected: () => daemonState.value.connected,
  owns: thread => threads.value.includes(thread),
  read: async (thread, clientTurnId, revision) => {
    const project = projects.value.find(item => item.id === thread.projectId)
    if (thread.projectId && !project) throw new Error('找不到原项目')
    const reply = await window.seekclaw.daemon.request('agent.turnStatus', {
      ...sessionScope(thread, project), sessionId: thread.sessionId, clientTurnId, revision
    }, { timeoutMs: 5000 })
    const snapshot = JSON.parse(reply.data) as TurnSnapshot
    if (!['running', 'done', 'error', 'cancelled', 'paused', 'unknown', 'interrupted'].includes(snapshot.status))
      throw new Error('无法确认执行状态')
    return snapshot
  },
  reload: async thread => {
    const project = projects.value.find(item => item.id === thread.projectId)
    if (thread.projectId && !project || !await syncThreadSession(thread, sessionScope(thread, project)))
      throw new Error('未能同步任务历史')
  }
})

let unsubscribeEvent: (() => void) | undefined
let unsubscribeState: (() => void) | undefined
let reconnectTask: Promise<boolean> | null = null
let appReadyForRecovery = false

function loadStoredProjects(): ProjectItem[] {
  try {
    const saved = JSON.parse(localStorage.getItem(PROJECTS_STORAGE_KEY) ?? '[]') as ProjectItem[]
    return saved.filter((project) => project?.id && project?.path).map((project) => ({
      id: project.id,
      name: project.name || pathName(project.path),
      path: project.path,
      workspaceFolders: project.workspaceFolders ?? [],
      loaded: false
    }))
  } catch {
    return []
  }
}

async function saveProject(project: ProjectItem, name = project.name,
  workspaceFolders = project.workspaceFolders ?? []): Promise<ProjectItem> {
  const oldId = project.id
  const folders = plainWorkspaceFolders(workspaceFolders)
  let saved: RuntimeProject
  try {
    const response = await window.seekclaw.daemon.request('project.upsert', {
      id: oldId, path: project.path, name, workspaceFolders: folders
    })
    saved = JSON.parse(response.data) as RuntimeProject
  } catch (error) {
    throw new Error(`无法保存项目文件夹“${project.path}”。${daemonErrorDetail(error)}`)
  }
  const savedFolders = saved.workspaceFolders ?? folders
  const duplicate = projects.value.find((item) => item !== project && item.id === saved.id)
  if (duplicate) {
    duplicate.path = saved.path
    duplicate.name = saved.name
    duplicate.workspaceFolders = savedFolders
    threads.value.forEach((thread) => {
      if (thread.projectId === oldId) thread.projectId = duplicate.id
    })
    if (selectedProjectId.value === oldId) selectedProjectId.value = duplicate.id
    projects.value = projects.value.filter((item) => item !== project)
    return duplicate
  }
  project.id = saved.id
  project.path = saved.path
  project.name = saved.name
  project.workspaceFolders = savedFolders
  if (oldId !== saved.id) {
    threads.value.forEach((thread) => {
      if (thread.projectId === oldId) thread.projectId = saved.id
    })
    if (selectedProjectId.value === oldId) selectedProjectId.value = saved.id
  }
  return project
}

async function migrateStoredProjects(): Promise<void> {
  if (localStorage.getItem(PROJECTS_STORAGE_KEY) === null) return
  const stored = loadStoredProjects()
  for (const project of stored) {
    if (isForbiddenProjectPath(project.path, appInfo.value.userProfilePath)) continue
    await window.seekclaw.daemon.request('project.upsert', {
      id: project.id,
      path: project.path,
      name: project.name,
      workspaceFolders: plainWorkspaceFolders(project.workspaceFolders)
    })
  }
  localStorage.removeItem(PROJECTS_STORAGE_KEY)
}

async function removeInvalidProjectRows(): Promise<void> {
  // Older builds could register the user profile (or ~/.seekclaw) as a project, which
  // made every plain folder under the profile share one session scope. Drop those rows
  // now; sessions are preserved in the database instead of being deleted with them.
  const invalid = projects.value.filter((project) =>
    isForbiddenProjectPath(project.path, appInfo.value.userProfilePath))
  for (const project of invalid) {
    try {
      await window.seekclaw.daemon.request('project.remove', { id: project.id, keepSessions: true })
    } catch {
      continue // leave the row in place; the next launch retries the cleanup
    }
    projects.value = projects.value.filter((item) => item.id !== project.id)
    if (selectedProjectId.value === project.id) selectedProjectId.value = ''
  }
}

function showActiveProject(): void {
  const path = activeThread.value?.executionWorkspace || activeProject.value?.path
  if (path) void window.seekclaw.showItemInFolder(path)
}

function openGitPanel(tab: 'diff' | 'history'): void {
  if (activeProject.value) openSidePanel({ kind: 'git', tab })
}

function openDevTools(): void {
  void window.seekclaw.openDevTools()
}

function openDiffPreview(preview: ToolDiffPreview, trigger?: HTMLButtonElement): void {
  openSidePanel({ kind: 'git', tab: 'diff', diff: preview, trigger })
}

function openToolDiff(path: string, diff: string): void {
  openDiffPreview(createToolDiffPreview([{ path, diff }]))
}

function dismissGitPanel(): void {
  const trigger = gitPanel.value?.trigger
  const key = sidePanelKey.value
  closeConversationSidePanels()
  if (trigger) void nextTick(() => {
    if (key === sidePanelKey.value && trigger.isConnected) trigger.focus({ preventScroll: true })
  })
}

function selectGitPanelTab(tab: 'diff' | 'history'): void {
  if (gitPanel.value && gitPanel.value.tab !== tab) openSidePanel({ ...gitPanel.value, tab })
}

async function openProjectTerminal(): Promise<void> {
  const targetPath = activeThread.value?.executionWorkspace || activeProject.value?.path || runtimeWorkspacePath.value || ''
  if (!targetPath) {
    await window.seekclaw.notify('无法打开终端', '当前未选定有效的工作区或项目目录')
    return
  }
  try {
    await window.seekclaw.project.openTerminal(targetPath)
  } catch (error) {
    await window.seekclaw.notify('打开终端失败', error instanceof Error ? error.message : String(error))
  }
}

function applyTheme(value: AppearanceTheme): void {
  theme.value = value
  document.documentElement.dataset.theme = value
  localStorage.setItem('seekclaw-theme', value)
  void window.seekclaw.setTheme(value)
  applyAccentColor(accentColor.value)
}

function applyWindowMaterial(value: WindowMaterial): void {
  windowMaterial.value = value
  localStorage.setItem('seekclaw-window-material', value)
  document.documentElement.dataset.windowMaterial = value
  void window.seekclaw.setWindowMaterial?.(value)
}

function applyAccentColor(color: string): void {
  accentColor.value = color
  localStorage.setItem('seekclaw-accent-color', color)
  if (!color || color === 'default') {
    document.documentElement.style.removeProperty('--accent')
    document.documentElement.style.removeProperty('--accent-soft')
  } else {
    document.documentElement.style.setProperty('--accent', color)
    document.documentElement.style.setProperty(
      '--accent-soft',
      `color-mix(in srgb, ${color} 16%, var(--surface-raised))`
    )
  }
}

function applyShowSessionStats(visible: boolean): void {
  showSessionStats.value = visible
  localStorage.setItem(SESSION_STATS_STORAGE_KEY, String(visible))
}

function applyMonoFontFamily(font: string): void {
  monoFontFamily.value = font
  localStorage.setItem('seekclaw-mono-font-family', font)
  if (!font) {
    document.documentElement.style.removeProperty('--font-mono')
  } else {
    document.documentElement.style.setProperty('--font-mono', font)
  }
}

function applyZoomFactor(factor: number): void {
  const clamped = Math.max(0.75, Math.min(1.5, Math.round(factor * 100) / 100))
  zoomFactor.value = clamped
  localStorage.setItem('seekclaw-zoom-factor', String(clamped))
  if (window.seekclaw?.setZoomFactor) {
    window.seekclaw.setZoomFactor(clamped)
  } else {
    (document.documentElement.style as unknown as { zoom: string }).zoom = String(clamped)
  }
}

function isNearConversationBottom(element: HTMLElement, threshold = 48): boolean {
  return element.scrollHeight - element.scrollTop - element.clientHeight <= threshold
}

let viewportMeasureRafId: number | null = null

function measureConversationViewport(): void {
  if (scrollArea.value) conversationViewportHeight.value = scrollArea.value.clientHeight
  if (scrollArea.value && conversationContent.value) {
    conversationContentOffset.value = conversationContent.value.getBoundingClientRect().top
      - scrollArea.value.getBoundingClientRect().top + scrollArea.value.scrollTop
      + (parseFloat(getComputedStyle(conversationContent.value).paddingTop) || 0)
  }
}

function scheduleConversationViewportMeasure(): void {
  if (viewportMeasureRafId !== null) return
  viewportMeasureRafId = requestAnimationFrame(() => {
    viewportMeasureRafId = null
    measureConversationViewport()
  })
}

const userTurns = computed<ConversationTurn[]>(() => {
  const thread = activeThread.value
  return extractConversationTurns(thread?.messages, thread?.earlierTurns)
})

const activeTurnId = ref<string>('')
type TimelineJump = { threadId: string; turn?: ConversationTurn; scrollTop?: number }
let timelineJump: TimelineJump | null = null

function atTimelineJump(container: HTMLElement): boolean {
  return timelineJump !== null && timelineJump.threadId === activeThreadId.value
    && (timelineJump.scrollTop === undefined || Math.abs(container.scrollTop - timelineJump.scrollTop) < 2)
}

function updateActiveTurn(): void {
  const container = scrollArea.value
  const turns = userTurns.value
  if (!container || !turns.length || atTimelineJump(container)) return
  timelineJump = null

  if (isNearConversationBottom(container, 80)) {
    activeTurnId.value = turns.at(-1)?.id ?? ''
    return
  }

  const triggerY = container.getBoundingClientRect().top + 160
  let currentId = activeThread.value?.earlierTurns?.at(-1)?.id ?? turns[0]?.id ?? ''
  for (const item of virtualWindow.value.items) {
    const user = item.user?.message
    if (!user || isInternalUserMessage(user)) continue
    const el = document.getElementById('message-' + user.id)
    if (!el || !container.contains(el)) continue
    if (el.getBoundingClientRect().top > triggerY) break
    currentId = user.id
  }
  activeTurnId.value = currentId
}

watch(
  () => userTurns.value.map((t) => t.id).join(','),
  () => {
    if (timelineJump?.turn) {
      const current = findConversationTurn(userTurns.value, timelineJump.turn)
      if (!current) {
        timelineJump = null
      } else {
        timelineJump.turn = current
        activeTurnId.value = current.id
      }
    }
    void nextTick(updateActiveTurn)
  },
  { immediate: true }
)

function triggerMessagePulse(el: HTMLElement): void {
  el.classList.remove('target-highlight-flash')
  void el.offsetWidth
  el.classList.add('target-highlight-flash')
  setTimeout(() => {
    el.classList.remove('target-highlight-flash')
  }, 1600)
}

async function handleTimelineNavigate(turn: ConversationTurn): Promise<void> {
  const container = scrollArea.value
  const thread = activeThread.value
  if (!container || !thread || conversationLoading.value) return

  let targetTurn = findConversationTurn(userTurns.value, turn) ?? turn
  const jump: TimelineJump = { threadId: activeThreadId.value, turn: targetTurn }
  timelineJump = jump
  activeTurnId.value = targetTurn.id
  autoFollowConversation.value = false

  // A preview can precede the loaded transcript. Only fetch as far as the chosen turn.
  while (true) {
    const current = findConversationTurn(userTurns.value, targetTurn)
    if (!current) break
    targetTurn = current
    jump.turn = current
    activeTurnId.value = current.id
    if (current.index > (thread.earlierTurns?.length ?? 0)) break
    const loaded = await loadOlderMessages(thread)
    if (timelineJump !== jump || scrollArea.value !== container || thread !== activeThread.value) return
    if (!loaded) {
      timelineJump = null
      handleConversationScroll()
      return
    }
  }

  const resolved = findConversationTurn(userTurns.value, targetTurn)
  if (resolved) {
    targetTurn = resolved
    jump.turn = resolved
    activeTurnId.value = resolved.id
  }
  const targetId = 'message-' + targetTurn.id
  let target = document.getElementById(targetId)
  if (!target || !container.contains(target)) {
    const projected = conversationTurns.value
    const index = projected.findIndex((item) => item.user?.message.id === targetTurn.id)
    if (index < 0) {
      timelineJump = null
      updateActiveTurn()
      return
    }
    measureConversationViewport()
    // Update the virtual window immediately. Once its items mount and report their
    // heights, use the exact bubble position instead of the estimated offset.
    for (let attempt = 0; attempt < 3 && (!target || !container.contains(target)); attempt++) {
      const top = conversationItemOffset({
        items: projected,
        getHeight: (item) => turnHeights.get(turnViewKey(item.id)),
        index,
        contentOffsetTop: conversationContentOffset.value,
        estimatedHeight: VIRTUAL_ESTIMATED_HEIGHT
      })
      container.scrollTo({ top, behavior: 'instant' })
      conversationScrollTop.value = container.scrollTop
      await nextTick()
      if (timelineJump !== jump || scrollArea.value !== container || activeThreadId.value !== jump.threadId) return
      target = document.getElementById(targetId)
    }
  }

  if (!target || !container.contains(target)) {
    timelineJump = null
    updateActiveTurn()
    return
  }
  const top = container.scrollTop + target.getBoundingClientRect().top - container.getBoundingClientRect().top
  container.scrollTo({ top, behavior: 'instant' })
  conversationScrollTop.value = container.scrollTop
  jump.scrollTop = container.scrollTop
  triggerMessagePulse(target)
}

function handleConversationScroll(): void {
  const container = scrollArea.value
  if (!container) return
  const previousTop = conversationScrollTop.value
  conversationScrollTop.value = container.scrollTop
  if (!atTimelineJump(container)) {
    autoFollowConversation.value = isNearConversationBottom(container)
    if (approachingHistoryStart(container.scrollTop, previousTop)) requestOlderMessages()
  }
  void nextTick(updateActiveTurn)
}

const conversationScroller = createConversationScroller({
  element: () => scrollArea.value,
  shouldFollow: () => autoFollowConversation.value,
  onPosition: (top) => { conversationScrollTop.value = top },
  afterRender: nextTick,
  requestFrame: (callback) => requestAnimationFrame(callback),
  cancelFrame: (handle) => cancelAnimationFrame(handle)
})
const scrollToBottom = conversationScroller.scrollToBottom

function jumpToLatest(): void {
  timelineJump = null
  autoFollowConversation.value = true
  void scrollToBottom(false, true)
}

watch([scrollArea, conversationContent], () => {
  conversationResizeObserver?.disconnect()
  conversationResizeObserver = new ResizeObserver((entries) => {
    scheduleConversationViewportMeasure()
    if (entries.some((entry) => entry.target === scrollArea.value)) {
      conversationScroller.maintainBottomOnResize()
    } else if (autoFollowConversation.value) {
      void scrollToBottom()
    }
  })
  if (scrollArea.value) conversationResizeObserver.observe(scrollArea.value)
  if (conversationContent.value) conversationResizeObserver.observe(conversationContent.value)
}, { flush: 'post' })

async function handleScheduleUpdated(): Promise<void> {
  if (!daemonState.value.connected) return
  await refreshAllProjectSessions().catch(() => undefined)
}

async function handleScheduleRun(event: DaemonMessage): Promise<void> {
  if (!daemonState.value.connected) return
  const details = event.details ?? {}
  const sessionId = typeof details.sessionId === 'string' ? details.sessionId : ''
  const phase = typeof details.phase === 'string' ? details.phase : ''
  const name = typeof details.name === 'string' ? details.name : ''
  if (!sessionId) return
  if (phase === 'started') {
    let thread = threads.value.find((item) => item.sessionId === sessionId)
    if (!thread) {
      // Independent schedules create their conversation right before the first run.
      await refreshAllProjectSessions().catch(() => undefined)
      thread = threads.value.find((item) => item.sessionId === sessionId)
    }
    if (thread) {
      thread.scheduledRunning = true
      thread.scheduledRunName = name || undefined
    }
    return
  }
  if (phase !== 'finished') return
  const thread = threads.value.find((item) => item.sessionId === sessionId)
  if (thread) {
    thread.scheduledRunning = false
    thread.scheduledRunName = undefined
    if (thread.sessionLoaded && !thread.running) {
      await reloadThreadSession(thread, projects.value.find((project) => project.id === thread.projectId))
    }
  }
  await refreshAllProjectSessions().catch(() => undefined)
}

async function refreshProjectSessions(project: ProjectItem): Promise<void> {
  await refreshProjectSessionsFromStore(sessionSyncContext, project)
}

async function refreshGlobalSessions(): Promise<void> {
  await refreshGlobalSessionsFromStore(sessionSyncContext)
}

async function refreshAllProjectSessions(): Promise<void> {
  await refreshAllProjectSessionsFromStore(sessionSyncContext, projects.value)
}

async function migrateImplicitDocumentsProject(): Promise<void> {
  if (localStorage.getItem(IMPLICIT_DOCUMENTS_MIGRATION_KEY) === '1') return
  if (!appInfo.value.documentsPath) return

  const project = projects.value.find((item) => samePath(item.path, appInfo.value.documentsPath))
  if (!project) {
    localStorage.setItem(IMPLICIT_DOCUMENTS_MIGRATION_KEY, '1')
    return
  }

  // Only remove the legacy entry after the Runtime has confirmed that it owns no sessions.
  // A failed request leaves the migration pending so a later reconnect can retry safely.
  try {
    await refreshProjectSessions(project)
  } catch {
    return
  }

  if (!threads.value.some((thread) => thread.projectId === project.id)) {
    await window.seekclaw.daemon.request('project.remove', { id: project.id, keepSessions: true })
    projects.value = projects.value.filter((item) => item.id !== project.id)
    if (selectedProjectId.value === project.id) selectedProjectId.value = ''
    if (activeThread.value?.projectId === project.id) activeThreadId.value = ''
  }
  localStorage.setItem(IMPLICIT_DOCUMENTS_MIGRATION_KEY, '1')
}

async function loadRuntimeState(): Promise<void> {
  void refreshAcpStatus()
  const previousDefaultModel = defaultModel.value
  const selectionRevision = modelSelectionRevision
  try {
    await migrateStoredProjects()
    const [projectResponse, modelResponse, workspaceResponse, catalogResponse, configStatusResponse, protocol, advancedResponse] = await Promise.all([
      window.seekclaw.daemon.request('project.list'),
      window.seekclaw.daemon.request('model.list'),
      window.seekclaw.daemon.request('workspace.get'),
      window.seekclaw.daemon.request('model.catalog'),
      window.seekclaw.daemon.request('config.status').catch(() => null),
      window.seekclaw.daemon.request('protocol.info').catch(() => null),
      window.seekclaw.daemon.request('advanced.get').catch(() => null)
    ])
    if (advancedResponse) {
      try {
        const advanced = JSON.parse(advancedResponse.data) as { worktreesEnabled?: boolean }
        worktreesEnabled.value = advanced.worktreesEnabled ?? true
      } catch { /* Older runtimes keep worktree creation enabled by default. */ }
    }
    let info: { capabilities?: string[]; methods?: string[] } | undefined
    try { if (protocol) info = JSON.parse(protocol.data) } catch { /* Old runtimes omit capabilities. */ }
    turnRecoverySupported.value = info?.capabilities?.includes('turn-recovery') === true
    steerReceiptsSupported.value = info?.capabilities?.includes('agent.steer-receipts') === true
    concurrencySupported.value = info?.methods?.includes('subagent.concurrency.get') === true
    if (configStatusResponse) {
      try {
        const status = JSON.parse(configStatusResponse.data) as {
          hasAnomaly: boolean
          detail?: string
          configFile?: string
          backupFile?: string
        }
        if (status.hasAnomaly) {
          configAnomaly.value = status
        } else {
          configAnomaly.value = null
        }
      } catch { /* ignore parse error */ }
    }
    projects.value = (JSON.parse(projectResponse.data) as RuntimeProject[]).map((project) => ({
      id: project.id,
      name: project.name || pathName(project.path),
      path: project.path,
      workspaceFolders: project.workspaceFolders ?? [],
      loaded: false
    }))
    projectsReady.value = true
    await removeInvalidProjectRows()
    const available = JSON.parse(modelResponse.data) as string[]
    const catalog = await importLegacyReasoningDefaults()
      ?? JSON.parse(catalogResponse.data) as RuntimeModelCatalogItem[]
    const workspace = JSON.parse(workspaceResponse.data) as RuntimeWorkspace
    const currentProject = projects.value.find((project) => projectContainsPath(project, workspace.path))
    runtimeWorkspacePath.value = workspace.path
    lastOpenedProjectPath = ''
    if (!projects.value.some((project) => project.id === selectedProjectId.value))
      selectedProjectId.value = currentProject?.id ?? ''
    models.value = available
    if (selectionRevision === modelSelectionRevision) modelCatalog.value = catalog
    if (selectionRevision === modelSelectionRevision && !savingDefaultModel.value && defaultModel.value === previousDefaultModel) {
      defaultModel.value = catalog.find((model) => model.configuredDefault)?.ref
        ?? catalog.find((model) => model.active)?.ref
        ?? (available.includes(previousDefaultModel) ? previousDefaultModel : available[0] ?? '')
    }
    await loadSshConnections()
    await refreshAllProjectSessions()
    await migrateImplicitDocumentsProject()

    // 清理可能由于先前未加锁保存残留的无消息未启动草稿
    threads.value = threads.value.filter((thread) =>
      thread.sessionId || thread.messages.length > 0 || thread.running || getTaskDraft(inputKey(thread)) || thread.queuedMessages?.length
    )

    if (!activeThread.value) {
      const recent = threads.value
        .filter((thread) => !thread.archived && Boolean(thread.sessionId || thread.messages.length > 0 || thread.running))
        .sort((left, right) => right.updatedAt - left.updatedAt)[0]
      if (recent) {
        activeThreadId.value = recent.id
        selectedProjectId.value = recent.projectId ?? ''
        await selectThread(recent.id)
      }
    } else if (activeThread.value && (!activeThread.value.sessionLoaded || conversationLoadError.value)) {
      await selectThread(activeThread.value.id)
    }
    for (const thread of threads.value) {
      restoreQueue(thread)
      if (turnRecoverySupported.value) recovery.reconcile(thread)
      for (const item of thread.queuedMessages ?? []) {
        if (item.pendingSteer) void confirmQueuedSteer(thread, item)
      }
    }
  } catch {
    models.value = []
    modelCatalog.value = []
  }
}

async function handleRebuildConfig(): Promise<void> {
  rebuildingConfig.value = true
  try {
    await window.seekclaw.daemon.request('config.rebuild')
    configAnomaly.value = null
    await loadRuntimeState()
  } catch (err) {
    console.error('Failed to rebuild config:', err)
  } finally {
    rebuildingConfig.value = false
  }
}

function handleDaemonState(state: DaemonState): void {
  daemonState.value = state
  if (!state.connected) {
    recovery.stop()
    threads.value.forEach((thread) => {
      thread.titleGenerating = false
      holdQueue(thread)
      if (thread.recoveringTurn) thread.recoveryNotice = '连接已中断'
    })
  }
  if (state.connected) {
    return
  }
  pendingQuestions.value = []
  pendingApprovals.value = pendingApprovals.value.filter((approval) => !approval.acp)
  if (conversationLoading.value) {
    conversationLoading.value = false
    conversationLoadError.value = '已与 SeekClaw Runtime 断开连接，正在尝试重连…'
  }
  if (!appReadyForRecovery || reconnecting.value || reconnectTask) return
  void runReconnectCycle()
}

async function runReconnectCycle(): Promise<boolean> {
  if (reconnectTask) return reconnectTask
  reconnectTask = (async () => {
    reconnecting.value = true
    const state = await retryRuntimeConnection(
      () => window.seekclaw.daemon.connect(),
      { onAttempt: (attempt) => { reconnectAttempt.value = attempt } })
    daemonState.value = state
    if (state.connected) {
      await loadRuntimeState()
      return true
    }
    conversationLoadError.value = '未连接到 SeekClaw Runtime，请重试连接。'
    return false
  })().finally(() => {
    reconnecting.value = false
    reconnectAttempt.value = 0
    reconnectTask = null
  })
  return reconnectTask
}

async function reconnectDaemon(): Promise<void> {
  if (daemonState.value.connected) {
    await loadRuntimeState()
    return
  }
  await runReconnectCycle()
}

async function refreshRuntimeState(): Promise<void> {
  if (daemonState.value.connected) await loadRuntimeState()
  else await reconnectDaemon()
}

function openWorkspace(): void {
  createProjectInitialSshId.value = activeSshConnectionId.value
  createProjectOpen.value = true
}

let creatingProject = false
async function handleCreateProjectSubmitted(payload: { name: string; path: string }): Promise<void> {
  const path = payload.path
  if (!path || creatingProject) return
  if (isForbiddenProjectPath(path, appInfo.value.userProfilePath)) {
    window.alert(`无法添加项目文件夹“${path}”。${FORBIDDEN_PROJECT_FOLDER}`)
    return
  }
  const item = projects.value.find((project) => projectContainsPath(project, path))
    ?? reactive<ProjectItem>({ id: makeId(), name: pathName(path), path, workspaceFolders: [], loaded: false })
  creatingProject = true
  let project: ProjectItem
  try {
    project = await saveProject(item, payload.name.trim() || item.name)
  } catch (error) {
    window.alert(daemonErrorDetail(error))
    return
  } finally {
    creatingProject = false
  }
  if (!projects.value.includes(project)) projects.value.push(project)
  createProjectOpen.value = false
  isGlobalExplicit.value = false
  selectedProjectId.value = project.id
  const ssh = parseSshWorkspacePath(project.path)
  selectedSshConnectionId.value = ssh?.connectionId ?? null
  if (activeThread.value && activeThread.value.messages.length === 0) {
    activeThread.value.projectId = project.id
    activeThread.value.sshConnectionId = ssh?.connectionId
  } else {
    activeThreadId.value = ''
    conversationSelectionToken.value++
    conversationLoading.value = false
    conversationLoadError.value = ''
  }
  await refreshProjectSessions(project).catch(() => undefined)
}

function openSettings(section: SettingsSection = 'general'): void {
  activePropertiesProject.value = null
  taskSettingsThreadId.value = ''
  settingsSection.value = section
  activePage.value = 'settings'
}

function closePage(): void {
  activePage.value = 'main'
}

function selectArchivedThread(id: string): void {
  closePage()
  void selectThread(id)
}

function newTask(projectId?: string): void {
  const project = projectId ? projects.value.find((item) => item.id === projectId) : undefined
  if (projectId && !project) return

  // 1. 如果当前已经在未开启的空会话中，不重复新建，直接复用当前会话页面并更新作用域
  const current = activeThread.value
  if (current && !current.sessionId && current.messages.length === 0 && !current.running) {
    const previousKey = inputKey(current)
    current.projectId = project?.id
    const projSsh = project ? parseSshWorkspacePath(project.path)?.connectionId : undefined
    current.sshConnectionId = projSsh ?? (project ? undefined : (selectedSshConnectionId.value ?? undefined))
    if (inputKey(current) !== previousKey) {
      current.queuedMessages = undefined
      current.queueHeld = false
      current.recoveryNotice = undefined
    }
    restoreQueue(current)
    if (project) selectedSshConnectionId.value = projSsh ?? null
    selectedProjectId.value = project?.id ?? ''
    isGlobalExplicit.value = !project
    conversationSelectionToken.value++
    conversationLoading.value = false
    conversationLoadError.value = ''
    void nextTick(() => composer.value?.focus())
    return
  }

  // 2. 清理之前遗留的未发送消息的空会话草稿，避免内存中堆积
  threads.value = threads.value.filter((t) => t.sessionId || t.messages.length > 0 || t.running)

  // 3. 创建单例的空会话草稿
  const newProjSsh = project ? parseSshWorkspacePath(project.path)?.connectionId : undefined
  if (project) selectedSshConnectionId.value = newProjSsh ?? null
  const thread: ThreadItem = {
    id: makeId(),
    title: '新任务',
    projectId: project?.id,
    sshConnectionId: newProjSsh ?? (project ? undefined : (selectedSshConnectionId.value ?? undefined)),
    updatedAt: Date.now(),
    messages: [],
    networkEnabled: true,
    archived: false,
    stats: {
      llmRounds: 0,
      executionSteps: 0,
      inputTokens: 0,
      outputTokens: 0,
      totalInputTokens: 0,
      cachedInputTokens: 0,
      outputElapsedMs: 0
    }
  }
  restoreQueue(thread)
  threads.value.unshift(thread)
  isGlobalExplicit.value = !project
  selectedProjectId.value = project?.id ?? ''
  activeThreadId.value = thread.id
  // Invalidate an in-flight session read for the previously selected task.
  conversationSelectionToken.value++
  conversationLoading.value = false
  conversationLoadError.value = ''
  void nextTick(() => composer.value?.focus())
}

async function branchFromMessage(message: ChatMessage): Promise<void> {
  const currentThread = activeThread.value
  if (!currentThread) return
  const selectedAtStart = conversationSelectionToken.value
  if (currentThread.sessionId && !daemonState.value.connected) {
    void window.seekclaw.notify?.('无法分叉会话', '请重新连接运行时后重试。')
    return
  }
  const messageIndex = currentThread.messages.findIndex((m) => m.id === message.id)
  if (messageIndex < 0) return

  const project = projects.value.find((item) => item.id === currentThread.projectId)
  const slicedMessages = currentThread.messages.slice(0, messageIndex + 1)
  const branchTitle = currentThread.title.includes('分支')
    ? currentThread.title
    : `${currentThread.title} (分支)`

  let newSessionId: string | undefined
  let approvalMode: string | undefined
  if (currentThread.sessionId && daemonState.value.connected) {
    try {
      const index = currentThread.messages[messageIndex]!.transcriptIndex
      const keepCount = index === undefined ? 0 : index + 1
      const response = await window.seekclaw.daemon.request('session.fork', {
        id: currentThread.sessionId,
        ...sessionScope(currentThread, project),
        keepCount,
        title: branchTitle
      })
      const data = JSON.parse(response.data) as { id: string; approvalMode?: string }
      newSessionId = data.id
      approvalMode = data.approvalMode
    } catch (err) {
      console.error('Failed to fork session on daemon:', err)
      return
    }
  }

  // Persisted forks have their own message references and history cursors.
  const clonedMessages: ChatMessage[] = newSessionId ? [] : slicedMessages.map((m) => ({
    ...m,
    id: makeId(),
    transcriptIndex: undefined,
    historyMessageId: undefined,
    tools: m.tools?.map((t) => ({ ...t })),
    images: m.images ? [...m.images] : undefined,
    files: m.files ? [...m.files] : undefined
  }))

  const newThreadId = newSessionId
    ? (project ? `${project.id}:session:${newSessionId}` : `global:session:${newSessionId}`)
    : makeId()

  const newThread: ThreadItem = {
    id: newThreadId,
    title: branchTitle,
    projectId: project?.id,
    updatedAt: Date.now(),
    messages: clonedMessages,
    sessionId: newSessionId,
    sessionLoaded: !newSessionId,
    approvalMode,
    modelRef: currentThread.modelRef,
    hasStarted: currentThread.hasStarted ?? clonedMessages.some(message => message.role === 'user'),
    reasoningLevel: currentThread.reasoningLevel ?? ReasoningLevel.Auto,
    networkEnabled: currentThread.networkEnabled ?? true,
    archived: false,
    stats: {
      llmRounds: 0,
      executionSteps: 0,
      inputTokens: 0,
      outputTokens: 0,
      totalInputTokens: 0,
      cachedInputTokens: 0,
      outputElapsedMs: 0
    }
  }

  threads.value.unshift(newThread)
  if (conversationSelectionToken.value !== selectedAtStart || activeThread.value !== currentThread) return
  await selectThread(newThread.id)
  void nextTick(() => composer.value?.focus())
}

const editingUserMessage = ref<ChatMessage | null>(null)
const editMessageModifiedFiles = ref<string[]>([])
const editMessagePatches = ref<Array<{ filePath: string; diff: string }>>([])
const editMessageDialogOpen = ref(false)

async function onEditUserMessage(message: ChatMessage): Promise<void> {
  if (acpEnabled.value || acpSwitching.value) {
    acpNotice.value = 'ACP 模式下无法编辑已发送的消息。'
    return
  }
  const thread = activeThread.value
  if (!thread || thread.archived) return
  if (thread.queuedMessages?.some(item => item.pendingSteer?.steerId === message.id)) return
  if (thread.running || thread.queueDraining || pendingManualCompaction(thread.id)) {
    void window.seekclaw?.notify?.('无法编辑', '当前回合正在执行，请先等待或停止生成后再进行编辑。')
    return
  }

  const promptIndex = thread.messages.findIndex((item) => item.id === message.id)
  if (promptIndex < 0) return

  try {
    const [patches, images] = await Promise.all([
      loadThreadHistoryDiffs(thread, message), loadMessageHistoryImages(message)
    ])
    if (thread !== activeThread.value || thread.running || thread.messages[promptIndex]?.id !== message.id) return
    editingUserMessage.value = { ...message, images }
    editMessageModifiedFiles.value = [...new Set(patches.map(patch => patch.filePath))]
    editMessagePatches.value = patches
    editMessageDialogOpen.value = true
  } catch {
    void window.seekclaw.notify?.('无法编辑', '未能读取原始附件或文件变更，请重新加载会话后重试。')
  }
}

async function truncateConversation(thread: ThreadItem, messageId: string): Promise<boolean> {
  if (thread.running || thread.recoveringTurn || thread.queueDraining || thread.archived || pendingManualCompaction(thread.id)
    || sessionEdits.has(thread.id)) return false
  if (thread.queuedMessages?.some(item => item.pendingSteer?.steerId === messageId)) return false
  const promptIndex = thread.messages.findIndex((message) => message.id === messageId)
  if (promptIndex < 0) return false
  const target = thread.messages[promptIndex]!
  const persisted = target.transcriptIndex !== undefined
  if (!persisted && thread.messages.slice(promptIndex).some(item => item.transcriptIndex !== undefined)) return false
  const project = projects.value.find((item) => item.id === thread.projectId)
  if (thread.projectId && !project) return false
  const sessionId = thread.sessionId
  sessionEdits.add(thread.id)
  try {
    if (sessionId && persisted) {
      await window.seekclaw.daemon.request('session.truncate', {
        ...sessionScope(thread, project), id: sessionId, keepCount: target.transcriptIndex,
        ...(target.historyMessageId ? { messageId: target.historyMessageId } : {})
      })
      if (thread.sessionId !== sessionId) return false
      invalidateThreadHistory(thread, target.transcriptIndex)
      thread.contextUsage = undefined
      thread.turnUsage = undefined
    }
    if (!persisted && thread.queuedMessages?.some(item => item.id === target.id)) removeQueuedMessage(thread, target.id)
    thread.messages = thread.messages.slice(0, promptIndex)
    thread.phase = undefined
    thread.assistantId = undefined
    if (sessionId && persisted) {
      // Start after removing the old tail and snapshots. The reload guard
      // rejects responses superseded by a new turn, model, or session.
      void reloadThreadSession(thread, project)
      if (thread === activeThread.value) void refreshActiveGoal(thread)
    }
    return true
  } catch (error) {
    console.error('Failed to truncate session:', error)
    void window.seekclaw.notify?.('无法更新会话', '请重新加载会话后重试。')
    return false
  } finally {
    sessionEdits.delete(thread.id)
  }
}

async function handleEditConfirm(revertFiles: boolean): Promise<void> {
  const thread = activeThread.value
  const message = editingUserMessage.value
  const patches = editMessagePatches.value
  editMessageDialogOpen.value = false
  if (!thread || !message || acpEnabled.value || acpSwitching.value) return

  const promptIndex = thread.messages.findIndex((item) => item.id === message.id)
  if (promptIndex < 0) return

  const project = projects.value.find((item) => item.id === thread.projectId)
  const workspace = project?.path || appInfo.value.defaultWorkspace

  // Step 1: If reverting file modifications, apply diffs in reverse
  if (revertFiles && patches.length > 0) {
    try {
      const res = await window.seekclaw.project.revertFileDiffs(workspace, patches)
      if (res.failed.length > 0) {
        const failedSummary = res.failed
          .map((f) => `• ${f.filePath} (${f.reason})`)
          .join('\n')
        await confirmAction({
          title: '部分文件撤销失败',
          message: `以下文件未能成功自动撤回（可能已被外部修改或存在冲突），建议您手动检查：\n${failedSummary}`,
          confirmLabel: '我知道了',
          danger: true
        })
      }
    } catch (err) {
      await confirmAction({
        title: '撤销文件修改失败',
        message: `撤回文件修改时出错：${err instanceof Error ? err.message : String(err)}`,
        confirmLabel: '我知道了',
        danger: true
      })
    }
  }

  if (!await truncateConversation(thread, message.id)) return
  if (thread !== activeThread.value) {
    saveTaskDraft(inputKey(thread), message.content || '', message.images ?? [], message.files ?? [])
    return
  }

  if (typeof composer.value?.populate === 'function') {
    composer.value.populate(message.content || '', message.images, message.files)
  } else {
    composer.value?.setValue(message.content || '')
    composer.value?.focus()
  }
}

async function ensureRuntimeProject(project: ProjectItem): Promise<void> {
  const path = project.path
  const profile = appInfo.value.userProfilePath
  const message = `无法打开项目文件夹“${path}”。`
  if (isForbiddenProjectPath(path, profile)) {
    throw new Error(`${message}${FORBIDDEN_PROJECT_FOLDER}`)
  }
  for (const folder of projectWorkspaceFolders(project)) {
    if (isForbiddenProjectPath(folder, profile)) {
      throw new Error(`无法打开项目文件夹“${folder}”。${FORBIDDEN_PROJECT_FOLDER}`)
    }
  }
  if (samePath(runtimeWorkspacePath.value, path) || samePath(lastOpenedProjectPath, path)) return
  let opened: RuntimeWorkspace
  try {
    const response = await window.seekclaw.daemon.request('workspace.open', { path })
    opened = JSON.parse(response.data) as RuntimeWorkspace
  } catch (error) {
    throw new Error(`${message}${daemonErrorDetail(error)}`)
  }
  if (isForbiddenProjectPath(opened.path, profile)) {
    runtimeWorkspacePath.value = ''
    lastOpenedProjectPath = ''
    throw new Error(`${message}运行时将其识别为受保护目录“${opened.path}”。`)
  }
  lastOpenedProjectPath = path
  runtimeWorkspacePath.value = opened.path
}

async function reloadThreadSession(thread: ThreadItem, project?: ProjectItem): Promise<void> {
  await reloadThreadSessionFromStore(sessionSyncContext, thread, project)
}

const loadingOlder = shallowReactive(new Map<ThreadItem, Promise<boolean>>())
const historyInput = historyStartInput(requestOlderMessages)
let restoringHistoryPosition = false

function canLoadOlderMessages(thread: ThreadItem | undefined): thread is ThreadItem {
  return Boolean(thread && !thread.running && hasOlderThreadHistory(thread))
}

function requestOlderMessages(): void {
  const thread = activeThread.value
  if (!canLoadOlderMessages(thread) || !conversationContent.value || conversationLoading.value
    || sessionEdits.has(thread.id) || !daemonState.value.connected) return
  void loadOlderMessages(thread)
}

async function loadOlderMessages(thread: ThreadItem): Promise<boolean> {
  if (!canLoadOlderMessages(thread)) return false
  const pending = loadingOlder.get(thread)
  if (pending) return pending
  const project = projects.value.find(item => item.id === thread.projectId)
  if (thread.projectId && !project) return false
  const page = prependOlderMessages(thread, project)
  loadingOlder.set(thread, page)
  try {
    return await page
  } finally {
    loadingOlder.delete(thread)
  }
}

async function prependOlderMessages(thread: ThreadItem, project?: ProjectItem): Promise<boolean> {
  const area = scrollArea.value
  const selection = conversationSelectionToken.value
  const current = () => area === scrollArea.value && thread === activeThread.value && selection === conversationSelectionToken.value
  let position: ReturnType<typeof captureHistoryPosition> | undefined
  let restoring = false
  try {
    const loaded = await loadOlderThreadHistory(thread, sessionScope(thread, project), () => {
      // The user can keep scrolling while the page is in flight.
      if (area && current()) {
        position = captureHistoryPosition(area)
        restoringHistoryPosition = true
        restoring = true
      }
    })
    await nextTick()
    if (loaded && area && current() && position) {
      area.scrollTop = restoreHistoryScrollTop(area.scrollHeight, position.distanceFromEnd)
      conversationScrollTop.value = area.scrollTop
      await nextTick()
      if (!current()) return loaded
      const aligned = position.alignMessage()
      const anchor = position.anchor
      if (!aligned && anchor?.turnId) {
        const index = conversationTurns.value.findIndex((turn) => turn.id === anchor.turnId)
        if (index >= 0) {
          const top = conversationItemOffset({
            items: conversationTurns.value,
            getHeight: (turn) => turnHeights.get(turnViewKey(turn.id)),
            index,
            contentOffsetTop: conversationContentOffset.value,
            estimatedHeight: VIRTUAL_ESTIMATED_HEIGHT
          })
          area.scrollTo({ top: Math.max(0, top - anchor.offset), behavior: 'instant' })
          conversationScrollTop.value = area.scrollTop
          await nextTick()
          if (!current()) return loaded
          position.alignMessage()
        }
      }
      conversationScrollTop.value = area.scrollTop
      restoringHistoryPosition = false
      restoring = false
      handleConversationScroll()
    }
    return loaded
  } catch {
    if (current()) void window.seekclaw.notify?.('无法加载更早的消息', '请检查运行时连接后重试。')
    return false
  } finally {
    if (restoring) restoringHistoryPosition = false
  }
}

function loadSubAgentHistory(agent: SubAgentActivity): void {
  const thread = activeThread.value
  if (thread && daemonState.value.connected) void expandSubAgentHistory(thread, agent)
}

async function selectThread(id: string): Promise<void> {
  // 切换离开未开始的空草稿会话时，自动清理该草稿
  const current = activeThread.value
  if (current && current.id !== id && !current.sessionId && current.messages.length === 0 && !current.running) {
    threads.value = threads.value.filter((t) => t.id !== current.id)
  }

  const thread = threads.value.find((item) => item.id === id)
  if (!thread) return
  const project = projects.value.find((item) => item.id === thread.projectId)
  if (thread.projectId && !project) return
  const selectionToken = ++conversationSelectionToken.value
  const needsLoad = Boolean(thread.sessionId && (!thread.sessionLoaded || !thread.running))
  activeThreadId.value = id
  isGlobalExplicit.value = false
  selectedProjectId.value = project?.id ?? ''
  conversationLoadError.value = ''

  if (needsLoad && !daemonState.value.connected) {
    conversationLoading.value = false
    conversationLoadError.value = '未连接到 SeekClaw Runtime，请检查运行时状态或点击重试。'
    return
  }

  conversationLoading.value = needsLoad
  try {
    if (project) await ensureRuntimeProject(project)
    const scope = sessionScope(thread, project)
    if (thread.sessionId && !thread.running) {
      await new Promise((resolve) => setTimeout(resolve, 0))
      if (selectionToken !== conversationSelectionToken.value) return
      await syncThreadSession(thread, scope)
      if (!thread.approvalMode && thread.sessionId && selectionToken === conversationSelectionToken.value) {
        const sessionId = thread.sessionId
        const fallback = await window.seekclaw.daemon.request('agent.mode.get', { ...scope, sessionId }).catch(() => null)
        if (fallback && sessionId === thread.sessionId && !thread.approvalMode) applySessionMode(thread, fallback.data)
      }
    }
  } catch (error) {
    thread.sessionLoaded = false
    if (selectionToken === conversationSelectionToken.value) {
      conversationLoadError.value = error instanceof Error
        ? error.message
        : '无法读取此会话，请检查 Runtime 连接后重试。'
    }
  } finally {
    if (selectionToken === conversationSelectionToken.value) {
      conversationLoading.value = false
    }
  }
  if (selectionToken !== conversationSelectionToken.value) return
  autoFollowConversation.value = true
  await scrollToBottom(false, true)
}

const timelineEmblemIndices = computed(() => conversationSubAgentEmblemIndices(activeThread.value?.messages ?? []))
const conversationItems = computed(() => {
  const thread = activeThread.value
  return projectConversationItems(thread?.messages ?? [], {
    running: thread?.running === true,
    activeTurnStartId: thread?.activeTurnStartId
  })
})

// Keep standalone plan events accessible when the associated tool call is missing.
const fallbackTurnPlan = computed<TaskStep[]>(() => {
  const thread = activeThread.value
  if (!thread?.customPlan?.length) return []

  const messages = thread.messages ?? []
  const lastUserIndex = messages.findLastIndex((m) => m.role === 'user' && !isInternalUserMessage(m))
  const turnAssistants = (lastUserIndex >= 0 ? messages.slice(lastUserIndex + 1) : messages)
    .filter((m) => m.role === 'assistant')

  const planCall = turnAssistants.flatMap((message) => message.tools ?? [])
    .findLast((tool) => tool.name === 'update_plan' && tool.state !== 'error')
  if (planCall && toolPlan(planCall)) return []

  return computeTurnTaskSteps({
    turnAssistants,
    isTurnRunning: thread.running === true,
    customPlan: thread.customPlan
  })
})

const VIRTUAL_THRESHOLD = 60
const VIRTUAL_OVERSCAN = 12
const VIRTUAL_ESTIMATED_HEIGHT = 120

const conversationTurns = computed(() => projectConversationTurns(conversationItems.value, {
  running: activeThread.value?.running,
  assistantId: activeThread.value?.assistantId,
  activeTurnStartId: activeThread.value?.activeTurnStartId
}))

const canSearchConversation = computed(() => Boolean(activeThread.value && (
  activeThread.value.sessionId || activeThread.value.messages.length || conversationLoading.value
)))
const searchResults = computed(() => {
  if (!searchOverlayOpen.value) return []
  if (searchScope.value === 'global') {
    return searchTasks(threads.value, projects.value, searchQuery.value, taskSearchFilter.value, searchPinnedIds.value)
  }
  if (conversationLoading.value || conversationLoadError.value) return []
  return searchMessages(conversationTurns.value, searchQuery.value)
})
const conversationHits = computed(() => searchMessages(conversationTurns.value, conversationQuery.value))
const searchHitIndex = computed(() => conversationHits.value.findIndex(result => result.id === searchHitId.value))
const selectedSearchHitId = computed(() => searchQuery.value.trim() === conversationQuery.value ? searchHitId.value : '')

function openSearch(scope: SearchScope, trigger?: HTMLElement): void {
  if (searchOpen.value) {
    searchScope.value = scope
    searchDialog.value?.focusInput()
    return
  }
  searchReturnFocus = trigger ?? (document.activeElement instanceof HTMLElement ? document.activeElement : null)
  searchSelection = null
  searchQuery.value = scope === 'conversation' ? conversationQuery.value : ''
  searchScope.value = scope
  taskSearchFilter.value = 'active'
  searchRestoreError.value = ''
  try {
    const pinned: unknown = JSON.parse(localStorage.getItem('seekclaw-pinned-threads') ?? '[]')
    searchPinnedIds.value = new Set(Array.isArray(pinned) ? pinned.filter((id): id is string => typeof id === 'string') : [])
  } catch {
    searchPinnedIds.value = new Set()
  }
  searchOverlayOpen.value = true
  searchOpen.value = true
}

function openGlobalSearch(event: MouseEvent): void {
  openSearch('global', event.currentTarget as HTMLElement)
}

function handleSearchShortcut(event: KeyboardEvent): void {
  if (event.defaultPrevented || event.isComposing || event.keyCode === 229 || event.altKey || event.shiftKey
    || !(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== 'f' || activePage.value !== 'main'
    || (!searchOpen.value && document.querySelector('dialog[open], [aria-modal="true"]'))) return
  event.preventDefault()
  openSearch(canSearchConversation.value ? 'conversation' : 'global')
}

function closeSearch(): void {
  searchOpen.value = false
}

watch([searchOpen, searchScope, () => Boolean(searchQuery.value.trim())], async ([open, scope, hasQuery]) => {
  if (!open || scope !== 'conversation' || !hasQuery) return
  const thread = activeThread.value
  while (thread && thread === activeThread.value && searchOpen.value && searchScope.value === 'conversation'
    && searchQuery.value.trim() && canLoadOlderMessages(thread)) {
    if (!await loadOlderMessages(thread)) break
  }
})

function selectSearchResult(id: string): void {
  if (!searchOpen.value) return
  searchSelection = { scope: searchScope.value, id, query: searchQuery.value.trim(), threadId: activeThreadId.value }
  closeSearch()
}

async function restoreSearchResult(id: string): Promise<void> {
  if (!searchOpen.value || searchScope.value !== 'global' || searchRestorePending.value) return
  const thread = threads.value.find(item => item.id === id && item.archived)
  if (!thread?.sessionId || thread.running) return
  searchRestorePending.value = id
  searchRestoreError.value = ''
  try {
    await restoreTask(thread)
    await nextTick()
    if (searchOpen.value && (!document.activeElement || document.activeElement === document.body || document.activeElement.matches('[data-search-dialog]'))) {
      searchDialog.value?.focusInput()
    }
  } catch (error) {
    searchRestoreError.value = error instanceof Error ? error.message : String(error)
  } finally {
    searchRestorePending.value = ''
  }
}

function restoreSearchFocus(): void {
  const visible = (element: HTMLElement | null): element is HTMLElement => Boolean(
    element?.isConnected && element.getClientRects().length && getComputedStyle(element).visibility !== 'hidden'
  )
  const target = visible(searchReturnFocus) ? searchReturnFocus
    : [...document.querySelectorAll<HTMLElement>('[data-search-trigger]')].find(visible)
  target?.focus({ preventScroll: true })
  searchReturnFocus = null
}

async function finishSearchClose(): Promise<void> {
  if (searchOpen.value) return
  searchOverlayOpen.value = false
  const selection = searchSelection
  searchSelection = null
  restoreSearchFocus()
  if (!selection) return
  if (selection.scope === 'global') {
    if (selection.id === activeThreadId.value) {
      if (browserOccupiesChat.value) toggleBrowserExpanded()
    } else {
      await selectThread(selection.id)
      if (selection.id === activeThreadId.value && browserOccupiesChat.value) toggleBrowserExpanded()
    }
  } else if (selection.threadId === activeThreadId.value) {
    if (browserOccupiesChat.value) toggleBrowserExpanded()
    conversationQuery.value = selection.query
    await jumpToSearchHit(selection.id, true)
  }
}

async function jumpToSearchHit(id: string, focus = false): Promise<void> {
  const threadId = activeThreadId.value
  const container = scrollArea.value
  const hit = conversationHits.value.find(result => result.id === id)
  if (!container || !hit) return
  searchHitId.value = id
  timelineJump = null
  autoFollowConversation.value = false
  await nextTick()
  if (threadId !== activeThreadId.value || searchHitId.value !== id || scrollArea.value !== container) return
  const target = container.querySelector<HTMLElement>('[data-search-current-hit]')
  if (!target) return
  const rect = target.getBoundingClientRect()
  const offset = Math.max(12, (container.clientHeight - rect.height) / 2)
  container.scrollTo({ top: container.scrollTop + rect.top - container.getBoundingClientRect().top - offset, behavior: 'instant' })
  conversationScrollTop.value = container.scrollTop
  activeTurnId.value = hit.turnId
  timelineJump = { threadId, scrollTop: container.scrollTop }
  if (focus) target.focus({ preventScroll: true })
  triggerMessagePulse(target)
}

function navigateSearchHits(direction: -1 | 1): void {
  const index = adjacentSearchIndex(searchHitIndex.value, conversationHits.value.length, direction)
  const hit = conversationHits.value[index]
  if (hit) void jumpToSearchHit(hit.id)
}

function clearConversationSearch(): void {
  conversationQuery.value = ''
  searchHitId.value = ''
}

watch(activeThreadId, () => {
  timelineJump = null
  clearConversationSearch()
  if (searchOpen.value && searchScope.value === 'conversation') closeSearch()
})
watch(activePage, (page) => { if (page !== 'main') closeSearch() })

/** Measure the same turn units that are rendered, including their disclosure state. */
const virtualWindow = computed(() => computeConversationVirtualWindow({
  items: conversationTurns.value,
  getHeight: (turn) => turnHeights.get(turnViewKey(turn.id)),
  scrollTop: conversationScrollTop.value,
  viewportHeight: conversationViewportHeight.value,
  contentOffsetTop: conversationContentOffset.value,
  enabled: !conversationQuery.value.trim(),
  threshold: VIRTUAL_THRESHOLD,
  overscan: VIRTUAL_OVERSCAN,
  estimatedHeight: VIRTUAL_ESTIMATED_HEIGHT
}))

const vMeasure = {
  mounted(el: HTMLElement & { __heightObserver?: ResizeObserver; __heightFrame?: number }, binding: { value: string }): void {
    const report = (): void => {
      const height = el.getBoundingClientRect().height
      const prev = turnHeights.get(binding.value)
      if (height <= 0 || (prev !== undefined && Math.abs(prev - height) < 0.5)) return
      const container = scrollArea.value
      if (container && virtualWindow.value.active && !restoringHistoryPosition) {
        const top = correctConversationMeasurement({
          items: conversationTurns.value,
          getHeight: (turn) => turnHeights.get(turnViewKey(turn.id)),
          scrollTop: conversationScrollTop.value,
          following: autoFollowConversation.value,
          measuredIndex: conversationTurns.value.findIndex((turn) => turnViewKey(turn.id) === binding.value),
          height,
          contentOffsetTop: conversationContentOffset.value,
          estimatedHeight: VIRTUAL_ESTIMATED_HEIGHT
        })
        // Publish the corrected viewport before the new height can change its window.
        if (top !== conversationScrollTop.value) {
          conversationScrollTop.value = top
          container.scrollTop = top
        }
      }
      turnHeights.set(binding.value, height)
    }
    report()
    const scheduleReport = (): void => {
      if (el.__heightFrame !== undefined) return
      el.__heightFrame = requestAnimationFrame(() => {
        el.__heightFrame = undefined
        report()
      })
    }
    const observer = new ResizeObserver(scheduleReport)
    el.__heightObserver = observer
    observer.observe(el)
  },
  unmounted(el: HTMLElement & { __heightObserver?: ResizeObserver; __heightFrame?: number }): void {
    if (el.__heightFrame !== undefined) {
      cancelAnimationFrame(el.__heightFrame)
      el.__heightFrame = undefined
    }
    el.__heightObserver?.disconnect()
  }
}

function continueAssistant(): void {
  const thread = activeThread.value
  if (!thread || thread.running || thread.archived) return
  void sendMessage('继续', [])
}

async function regenerateMessage(message: ChatMessage): Promise<void> {
  if (acpEnabled.value || acpSwitching.value) {
    acpNotice.value = 'ACP 模式下无法重新生成历史回复。'
    return
  }
  const thread = activeThread.value
  if (!thread || thread.running || thread.archived || pendingManualCompaction(thread.id)
    || (!thread.sessionId && !message.errorMessage)) return
  // A page boundary can fall between the original prompt and its final reply.
  let promptIndex: number
  for (;;) {
    const index = thread.messages.findIndex((item) => item.id === message.id)
    if (index < 0) return
    promptIndex = thread.messages.slice(0, index + 1).findLastIndex(
      candidate => candidate.role === 'user' && !isInternalUserMessage(candidate))
    if (promptIndex >= 0) break
    if (!canLoadOlderMessages(thread) || !await loadOlderMessages(thread) || thread !== activeThread.value) return
  }
  const promptMessage = thread.messages[promptIndex]!
  let images: ImageAttachment[]
  try { images = await loadMessageHistoryImages(promptMessage) }
  catch {
    void window.seekclaw.notify?.('无法重新生成', '未能读取原始附件，请重新加载会话后重试。')
    return
  }
  if (thread !== activeThread.value || thread.messages[promptIndex]?.id !== promptMessage.id) return
  if (!await truncateConversation(thread, promptMessage.id)) return
  composer.value?.clearDraft(inputKey(thread))
  await runMessageTurn(thread, promptMessage.content, images, promptMessage.files)
}

interface AcpTurnOptions extends AcpHistoryConsent {
  acpMode: AcpMode
  acpModel?: string
  acpReasoning?: string
}

interface PreparedAcpTurn {
  options: AcpTurnOptions
  isCurrent: () => boolean
}

function acpScopeKey(thread: ThreadItem, project?: ProjectItem): string {
  return JSON.stringify([thread.id, thread.projectId, sessionScope(thread, project), thread.executionWorkspace])
}

function acpModelOptions(thread: ThreadItem, project?: ProjectItem): AcpSessionOptions | undefined {
  const attached = acpCapabilities.get(thread.sessionId ?? '')
  const discovered = acpDiscoveredOptions.get(acpScopeKey(thread, project))
  if (!discovered) return attached
  if (!attached) {
    if (isUnstartedThread(thread)) return discovered
    return { ...discovered, currentModelId: undefined, currentReasoningId: undefined }
  }
  return { ...attached, defaultModelId: attached.defaultModelId ?? discovered.defaultModelId }
}

function acpModelFor(thread: ThreadItem, options?: AcpSessionOptions): string | undefined {
  const selected = acpSelections.get(thread.id)?.model
  return selected === null ? options?.defaultModelId : selected ?? options?.currentModelId
}

function acpModelProbeKey(scopeKey: string, modelId: string): string {
  return JSON.stringify([scopeKey, modelId])
}

function acpOptionsFor(thread: ThreadItem, project?: ProjectItem): AcpSessionOptions | undefined {
  const base = acpModelOptions(thread, project)
  if (!base) return
  const modelId = acpModelFor(thread, base)
  if (!modelId) return { ...base, reasoning: [], currentReasoningId: undefined, defaultReasoningId: undefined }
  const scopeKey = acpScopeKey(thread, project)
  const discovered = acpDiscoveredOptions.get(scopeKey)
  const probed = acpDiscoveredOptions.get(acpModelProbeKey(scopeKey, modelId))
  const modelDefaults = probed ?? (discovered?.currentModelId === modelId ? discovered : undefined)
  const reasoning = base.currentModelId === modelId ? base : modelDefaults
  const defaultReasoningId = modelDefaults?.currentReasoningId
    ?? (modelId === base.defaultModelId ? base.defaultReasoningId : undefined)
  return {
    ...base,
    reasoning: reasoning?.reasoning ?? [],
    currentReasoningId: reasoning?.currentReasoningId,
    defaultReasoningId
  }
}

const activeAcpScope = computed(() => activeThread.value ? acpScopeKey(activeThread.value, activeProject.value) : '')
const activeAcpCapabilities = computed(() => activeThread.value ? acpOptionsFor(activeThread.value, activeProject.value) : undefined)
const acpDiscoveryRequest = computed(() => {
  const thread = activeThread.value
  const project = activeProject.value
  if (!acpEnabled.value || !acpStatus.value?.available || acpSwitching.value || !daemonState.value.connected
    || !thread || thread.archived || thread.running || acpPreflight.value || conversationLoading.value
    || (thread.projectId && !project) || thread.sshConnectionId || project?.path.startsWith('ssh://')) return
  const key = activeAcpScope.value
  const params = { ...sessionScope(thread, project), ...(thread.sessionId ? { sessionId: thread.sessionId } : {}) }
  const base = acpModelOptions(thread, project)
  if (!base?.defaultModelId && !acpDiscoveredOptions.has(key)) return { key, params }
  const modelId = acpModelFor(thread, base)
  if (!modelId || base?.currentModelId === modelId || acpDiscoveredOptions.get(key)?.currentModelId === modelId) return
  return { key: acpModelProbeKey(key, modelId), params: { ...params, acpModel: modelId }, modelId }
})
const acpDiscoveryError = computed(() => {
  const key = acpDiscoveryRequest.value?.key ?? activeAcpScope.value
  return acpDiscoveryFailure.value?.key === key ? acpDiscoveryFailure.value.message : undefined
})

watch(acpDiscoveryRequest, async (request, _, onCleanup) => {
  if (!request || acpDiscoveredOptions.has(request.key)) return
  acpDiscoveryFailure.value = undefined
  let invalidated = false
  const backendRevision = acpBackendRevision
  onCleanup(() => { invalidated = true })
  const acceptsResult = () => !invalidated && backendRevision === acpBackendRevision && acpDiscoveryRequest.value === request
  try {
    const response = await window.seekclaw.daemon.request('acp.options', request.params, { timeoutMs: 22_000 })
    if (!acceptsResult()) return
    const options = decodeAcpSession(response.details ?? JSON.parse(response.data))
    if (request.modelId && request.modelId !== options.currentModelId)
      throw new Error('未能读取所选模型的思考强度。')
    acpDiscoveredOptions.set(request.key, options)
    if (acpDiscoveredOptions.size > 16) acpDiscoveredOptions.delete(acpDiscoveredOptions.keys().next().value!)
  } catch (error) {
    if (!acceptsResult()) return
    acpDiscoveryFailure.value = { key: request.key, message: error instanceof Error ? error.message : String(error) }
  }
}, { immediate: true })

watch(() => daemonState.value.connected, (connected) => {
  if (!connected) clearAcpOptions()
})
const acpContextWindow = computed<ContextWindowView>(() => {
  const usage = acpUsage.get(activeThread.value?.sessionId ?? '')
  const modelRef = activeAcpCapabilities.value?.currentModelId ?? ''
  const turnScope = busy.value ? 'current' : 'recent'
  if (!usage) return { modelRef, turnScope }
  const remainingTokens = Math.max(0, usage.size - usage.used)
  return {
    modelRef, turnScope, capacity: usage.size, usedTokens: usage.used,
    remainingTokens, remainingPercent: 100 * remainingTokens / usage.size
  }
})
const activeAcpSelection = computed(() => acpSelections.get(activeThread.value?.id ?? ''))

function changeAcpSelection(key: 'mode' | 'model' | 'reasoning', value: string): void {
  const thread = activeThread.value
  if (!acpEnabled.value || !thread || (thread.running && key !== 'reasoning') || thread.archived || activeQuestion.value
    || acpPreflight.value || acpSwitching.value || conversationLoading.value || sessionEdits.has(thread.id)) return
  const selection = { ...acpSelections.get(thread.id) }
  const options = activeAcpCapabilities.value
  if (key === 'mode') {
    if (!isAcpMode(value) || !acpModeChoices(options).some((choice) => choice.id === value)) return
    selection.mode = value
  }
  if (key === 'model') {
    if (acpModelFor(thread, options) !== value) {
      selection.reasoning = undefined
      selection.reasoningModelId = undefined
    }
    selection.model = value === options?.defaultModelId ? null : value
  }
  if (key === 'reasoning') {
    if (!options?.reasoning.some((choice) => choice.id === value)) return
    selection.reasoning = value === options.defaultReasoningId ? null : value
    selection.reasoningModelId = acpModelFor(thread, options)
  }
  acpSelections.set(thread.id, selection)
}

async function prepareAcpTurn(thread: ThreadItem, project?: ProjectItem): Promise<PreparedAcpTurn | undefined> {
  if (!daemonState.value.connected) throw new Error('请先连接 SeekClaw Runtime。')
  const sessionId = thread.sessionId
  const scope = sessionScope(thread, project)
  const scopeKey = acpScopeKey(thread, project)
  const backendRevision = acpBackendRevision
  const selectionToken = conversationSelectionToken.value
  const isCurrent = () => selectionToken === conversationSelectionToken.value && thread === activeThread.value
    && sessionId === thread.sessionId && !thread.archived && !thread.running
    && scopeKey === activeAcpScope.value && backendRevision === acpBackendRevision
    && acpEnabled.value && !acpSwitching.value && daemonState.value.connected

  const consent = sessionId ? await reviewHistory(async (messageIds) => {
    const response = await window.seekclaw.daemon.request('acp.historyPreview', {
      ...scope, sessionId, acpHistoryMessageIds: messageIds
    }, { timeoutMs: 20_000 })
    const preview = decodeAcpHistoryPreview(typeof response.details?.required === 'boolean'
      ? response.details : JSON.parse(response.data))
    if (!preview) throw new Error('Runtime 返回了无效的历史预览。')
    return preview
  }, isCurrent) : {}
  if (!consent || !isCurrent()) return
  const selection = acpSelections.get(thread.id)
  const capabilities = acpOptionsFor(thread, project)
  // A loaded remote session may still have the old override. Restore the
  // requested default when needed, and let a fresh session use its own default.
  const model = selection?.model === null
    ? capabilities?.defaultModelId || undefined : selection?.model
  const selectedReasoning = selection?.reasoning === null ? capabilities?.defaultReasoningId : selection?.reasoning
  const selectedModelId = acpModelFor(thread, capabilities)
  const reasoning = selectedModelId && selection?.reasoningModelId === selectedModelId
    && capabilities?.reasoning.some((choice) => choice.id === selectedReasoning) ? selectedReasoning : undefined
  const fresh = isUnstartedThread(thread)
  const mode = resolveAcpMode(capabilities, selection?.mode)
  if (!mode) throw new Error('请选择一个可用的 Antigravity 执行模式。')
  return {
    isCurrent,
    options: {
      acpMode: mode,
      ...(model && (selection?.model !== null || !fresh) ? { acpModel: model } : {}),
      ...(reasoning && (selection?.reasoning !== null || !fresh || (model && selection?.model !== null)) ? { acpReasoning: reasoning } : {}),
      ...consent
    }
  }
}

async function sendMessage(content: string, images: ImageAttachment[], files?: FileAttachment[]): Promise<void> {
  const thread = activeThread.value
  const project = thread ? projects.value.find((item) => item.id === thread.projectId) : undefined
  if (!thread || (thread.projectId && !project) || thread.archived || activeQuestion.value
    || sessionEdits.has(thread.id) || pendingManualCompaction(thread.id)) return
  if (!content.trim() && images.length === 0 && (!files || files.length === 0)) return
  if (acpSwitching.value || acpPreflight.value) return
  if (acpEnabled.value) {
    if (thread.running || thread.queueDraining) return
    acpNotice.value = ''
    if (thread.sshConnectionId || project?.path.startsWith('ssh://')) {
      acpNotice.value = 'Antigravity ACP 仅支持本机工作目录。'
      return
    }
    const draft = composer.value?.getDraft() ?? { value: content, images, files: files ?? [] }
    acpPreflight.value = true
    let prepared: PreparedAcpTurn | undefined
    try { prepared = await prepareAcpTurn(thread, project) }
    catch (error) { acpNotice.value = error instanceof Error ? error.message : String(error) }
    finally { acpPreflight.value = false }
    if (!prepared) return
    await runMessageTurn(thread, content, images, files, false, { ...prepared, draft })
    return
  }
  if (thread.running || thread.queueDraining || thread.queueHeld || thread.recoveringTurn) {
    thread.queuedMessages ??= []
    thread.queuedMessages.push({ id: makeId(), content, images, files, createdAt: Date.now() })
    if (thread.recoveringTurn) holdQueue(thread)
    saveQueue(thread)
    return
  }
  composer.value?.clearDraft(inputKey(thread))
  await runMessageTurn(thread, content, images, files)
}

function rememberFinishedRequest(thread: ThreadItem, requestId: number): void {
  if (!Number.isFinite(requestId)) return
  thread.finishedRequestIds ??= []
  if (thread.finishedRequestIds.includes(requestId)) return
  thread.finishedRequestIds.push(requestId)
  // Keep this bounded; it only protects against delayed events from recent turns.
  if (thread.finishedRequestIds.length > 12) thread.finishedRequestIds.splice(0, thread.finishedRequestIds.length - 12)
}

function isFinishedRequest(thread: ThreadItem, requestId: number): boolean {
  return thread.finishedRequestIds?.includes(requestId) === true
}

const pendingQuestions = ref<PendingUserQuestion[]>([])
const activeQuestion = computed(() => daemonState.value.connected
  ? pendingQuestions.value.find((item) => item.sessionId === activeThread.value?.sessionId)
  : undefined)
const composerStatusContext = computed(() => {
  if (activeQuestion.value) return undefined
  return acpEnabled.value ? acpContextWindow.value : composerContextWindow.value
})

async function submitQuestionAnswer(question: PendingUserQuestion | undefined, answer: string): Promise<void> {
  if (!question || question !== activeQuestion.value || question.submitting || question.submitted || !answer.trim()) return
  question.submitting = true
  question.error = ''
  try {
    const response = await window.seekclaw.daemon.request('agent.answer', { questionId: question.questionId, answer })
    if (response.event === 'cancelled') throw new Error('发送已取消')
    question.submitted = true
  } catch (error) {
    question.error = `发送回答失败：${error instanceof Error ? error.message : String(error)}`
  } finally {
    question.submitting = false
  }
}

async function cancelPendingQuestion(): Promise<void> {
  const question = activeQuestion.value
  if (!question) return
  try {
    await window.seekclaw.daemon.request('agent.cancel', { requestId: question.turnId })
  } catch { /* The turn may have settled before cancellation. */ }
}

const pendingApprovals = ref<PendingToolApproval[]>([])
const sessionApprovalRules = new Map<string, Set<string>>()

const activeThreadApprovals = computed(() =>
  pendingApprovals.value.filter((item) => item.threadId === activeThreadId.value)
)
const activePendingApproval = computed(() => activeThreadApprovals.value[0] ?? null)
const approvalCallIds = computed(() => new Set(activeThreadApprovals.value.map((approval) => approval.callId)))
const backgroundPendingApprovals = computed(() => {
  const counts = new Map<string, { threadId: string; title: string; count: number }>()
  for (const item of pendingApprovals.value) {
    if (item.threadId === activeThreadId.value) continue
    const owner = threads.value.find((t) => t.id === item.threadId)
    const existing = counts.get(item.threadId)
    if (existing) {
      existing.count += 1
    } else {
      counts.set(item.threadId, {
        threadId: item.threadId,
        title: owner?.title || '未命名任务',
        count: 1
      })
    }
  }
  return Array.from(counts.values())
})

async function submitApprovalDecision(
  approvalId: string,
  approved: boolean,
  reason?: string
): Promise<void> {
  try {
    await window.seekclaw.daemon.request('agent.approve', {
      approvalId,
      approved,
      ...(reason ? { reason } : {})
    })
  } catch { /* The runtime rejects approvals that already timed out. */ }
}

async function resolveToolApproval(payload: {
  approvalId: string
  approved: boolean
  rememberSession?: boolean
  reason?: string
}): Promise<void> {
  const target = pendingApprovals.value.find((item) => item.approvalId === payload.approvalId)
  pendingApprovals.value = removePendingApprovalById(pendingApprovals.value, payload.approvalId)

  await submitApprovalDecision(payload.approvalId, payload.approved, payload.reason)

  if (payload.approved && payload.rememberSession && target && !target.acp && !target.singleUse) {
    let rules = sessionApprovalRules.get(target.threadId)
    if (!rules) {
      rules = new Set<string>()
      sessionApprovalRules.set(target.threadId, rules)
    }
    const descriptor = describeSessionApprovalRule(target)
    rules.add(descriptor.signature)

    // Auto-approve any other queued approvals in the same thread matching the new rule.
    const autoMatched = pendingApprovals.value.filter((item) =>
      item.threadId === target.threadId && !item.acp && matchesSessionApprovalRule(rules, item)
    )
    for (const item of autoMatched) {
      pendingApprovals.value = removePendingApprovalById(pendingApprovals.value, item.approvalId)
      void submitApprovalDecision(item.approvalId, true)
    }
  }
}

async function handleApprovalRequest(event: DaemonMessage): Promise<void> {
  const approvalId = typeof event.details?.approvalId === 'string' ? event.details.approvalId : ''
  if (!approvalId) return

  const thread = (event.sessionId
    ? threads.value.find((item) => item.sessionId === event.sessionId)
    : undefined)
    ?? threads.value.find((item) => item.requestId === event.id)
  if (thread && event.details?.background !== true && isFinishedRequest(thread, event.id)) {
    // The originating turn timed out or was cancelled while the approval was in
    // flight. Deny it immediately instead of leaving the runtime blocked.
    await submitApprovalDecision(approvalId, false)
    return
  }

  const targetThreadId = thread?.id || activeThreadId.value
  const toolName = typeof event.details?.toolName === 'string' ? event.details.toolName : event.data
  const summary = typeof event.details?.summary === 'string' ? event.details.summary : ''
  const rawArguments = typeof event.details?.arguments === 'string' ? event.details.arguments : ''
  const requestRecord: PendingToolApproval = {
    approvalId,
    acp: event.details?.backend === 'acp',
    callId: typeof event.details?.callId === 'string' ? event.details.callId : approvalId,
    sessionId: event.sessionId || thread?.sessionId,
    threadId: targetThreadId,
    requestId: typeof event.details?.requestId === 'number' ? event.details.requestId : event.id,
    toolName: toolName || 'unknown',
    summary,
    argumentsText: rawArguments,
    mode: typeof event.details?.mode === 'string' ? event.details.mode : undefined,
    mutating: event.details?.mutating === true,
    requiresNetwork: event.details?.requiresNetwork === true,
    isMcp: event.details?.isMcp === true,
    singleUse: event.details?.singleUse === true,
    background: event.details?.background === true,
    childSessionId: typeof event.details?.childSessionId === 'string' ? event.details.childSessionId : undefined,
    createdAt: Date.now()
  }

  const rules = sessionApprovalRules.get(targetThreadId)
  if (!requestRecord.acp && matchesSessionApprovalRule(rules, requestRecord)) {
    await submitApprovalDecision(approvalId, true)
    return
  }

  pendingApprovals.value = enqueuePendingApproval(pendingApprovals.value, requestRecord)

  // Notify cleanly without modal hijack when a background task waits on approval.
  if (targetThreadId && targetThreadId !== activeThreadId.value) {
    const title = thread?.title || '后台任务'
    void window.seekclaw?.notify?.(`任务「${title}」需要批准`, `工具 ${requestRecord.toolName} 等待你的确认。`)
  }
}

function scheduleQueuedDrain(thread: ThreadItem): void {
  if (thread.queueHeld || thread.recoveringTurn || !daemonState.value.connected || approvalModeChanges.has(thread.id)) return
  if (acpEnabled.value || acpSwitching.value) return
  if (!thread.running && !thread.queueDraining && !thread.archived && !pendingModelChanges.has(thread.id)
    && !sessionEdits.has(thread.id) && !pendingManualCompaction(thread.id) && thread.queuedMessages?.length)
    void drainQueuedMessages(thread)
}

async function drainQueuedMessages(thread: ThreadItem): Promise<void> {
  if (thread.queuedMessages?.some(item => item.pendingSteer)) return
  if (thread.queueHeld || thread.recoveringTurn || !daemonState.value.connected || approvalModeChanges.has(thread.id)) return
  if (acpEnabled.value || acpSwitching.value) return
  if (thread.running || thread.queueDraining || thread.archived || pendingModelChanges.has(thread.id)
    || sessionEdits.has(thread.id) || pendingManualCompaction(thread.id)) return
  const next = thread.queuedMessages?.shift()
  if (!next) return
  thread.queueDraining = true
  try {
    await runMessageTurn(thread, next.content, next.images, next.files, false, undefined, next.id)
  } finally {
    saveQueue(thread)
    thread.queueDraining = false
    scheduleQueuedDrain(thread)
    reloadBackgroundThreadIfIdle(thread)
  }
}

function removeQueuedMessage(thread: ThreadItem, id: string): void {
  if (!thread.queuedMessages || thread.queuedMessages.some(item => item.id === id && item.pendingSteer)) return
  thread.queuedMessages = thread.queuedMessages.filter((item) => item.id !== id)
  if (!thread.queuedMessages.length) thread.queueHeld = false
  saveQueue(thread)
}

function resumeQueuedMessages(thread: ThreadItem): void {
  if (!daemonState.value.connected || thread.recoveringTurn || acpEnabled.value) return
  if (thread.queuedMessages?.some(item => item.pendingSteer)) return
  thread.queueHeld = false
  thread.recoveryNotice = undefined
  scheduleQueuedDrain(thread)
}

function moveQueuedMessage(thread: ThreadItem, id: string, delta: -1 | 1): void {
  const list = thread.queuedMessages
  if (!list || list.length < 2) return
  const idx = list.findIndex((item) => item.id === id)
  const targetIdx = idx + delta
  if (idx < 0 || targetIdx < 0 || targetIdx >= list.length) return
  const [moved] = list.splice(idx, 1)
  if (moved) list.splice(targetIdx, 0, moved)
  saveQueue(thread)
}

function editQueuedMessage(thread: ThreadItem, queued: QueuedMessage): void {
  if (queued.pendingSteer) return
  removeQueuedMessage(thread, queued.id)
  composer.value?.populate(queued.content, queued.images, queued.files)
}

function applySteerReceipt(thread: ThreadItem, steerId: string, data: string): void {
  const status = parseSteerStatus(data)
  if (!settleSteer(thread, steerId, status)) return
  if (status === 'notAccepted') {
    thread.recoveryNotice = '引导未接收，已放回待发队列'
  }
  saveQueue(thread)
  scheduleQueuedDrain(thread)
}

function discardPendingSteer(thread: ThreadItem, queued: QueuedMessage): void {
  const steerId = queued.pendingSteer?.steerId
  if (!steerId || steerRequests.has(steerId) || !settleSteer(thread, steerId, 'discarded')) return
  saveQueue(thread)
  scheduleQueuedDrain(thread)
}

async function confirmQueuedSteer(thread: ThreadItem, queued: QueuedMessage): Promise<void> {
  const pending = queued.pendingSteer
  if (!pending || !steerReceiptsSupported.value || !daemonState.value.connected || steerRequests.has(pending.steerId)) return
  if (!thread.sessionId) return
  steerRequests.add(pending.steerId)
  try {
    const reply = await window.seekclaw.daemon.request(
      'agent.steer', steerConfirmationParams(thread.sessionId, pending), { timeoutMs: 5000 }
    )
    if (threads.value.includes(thread)) applySteerReceipt(thread, pending.steerId, reply.data)
  } catch {
    // The item stays available for confirmation on reconnect or manual refresh.
  } finally {
    steerRequests.delete(pending.steerId)
  }
}

async function steerQueuedMessage(thread: ThreadItem, queued: QueuedMessage): Promise<void> {
  if (queued.pendingSteer || !thread.running || !thread.sessionId || !daemonState.value.connected
    || pendingQuestions.value.some((question) => question.sessionId === thread.sessionId)) return
  const index = thread.queuedMessages?.findIndex((item) => item.id === queued.id) ?? -1
  if (index < 0) return
  const project = projects.value.find((item) => item.id === thread.projectId)
  if (thread.projectId && !project) return
  const turnId = thread.recoveringTurn ?? thread.activeTurnToken
  const scope = sessionScope(thread, project)
  const pending = steerReceiptsSupported.value && turnId ? { turnId, steerId: makeId(), scope } : undefined
  if (steerReceiptsSupported.value && !pending) return
  const params = {
    ...scope,
    message: formatPromptWithFiles(queued.content, queued.files),
    images: plainImages(queued.images),
    sessionId: thread.sessionId,
    requestId: thread.requestId,
    ...(pending ? { clientTurnId: pending.turnId, steerId: pending.steerId }
      : thread.recoveringTurn ? { clientTurnId: thread.recoveringTurn } : {})
  }
  const guidanceMessage: ChatMessage = {
    id: pending?.steerId ?? makeId(),
    role: 'user',
    content: queued.content,
    images: queued.images,
    files: queued.files,
    createdAt: Date.now()
  }
  if (pending) {
    steerRequests.add(pending.steerId)
    queued.pendingSteer = pending
    try {
      await saveInput('queue', inputKey(thread), thread.queuedMessages?.map(copyQueuedMessage), appInfo.value.runtimeMode !== 'web')
    } catch {
      steerRequests.delete(pending.steerId)
      delete queued.pendingSteer
      holdQueue(thread)
      thread.recoveryNotice = '无法保存引导确认状态，消息仍在待发队列'
      saveQueue(thread)
      return
    }
    if (!threads.value.includes(thread) || thread.sessionId !== params.sessionId
      || !thread.running || !daemonState.value.connected || !steerReceiptsSupported.value
      || pending.turnId !== (thread.recoveringTurn ?? thread.activeTurnToken)
      || pendingQuestions.value.some(question => question.sessionId === thread.sessionId)) {
      steerRequests.delete(pending.steerId)
      if (threads.value.includes(thread) && thread.sessionId === params.sessionId)
        applySteerReceipt(thread, pending.steerId, 'notAccepted')
      return
    }
  } else {
    thread.queuedMessages?.splice(index, 1)
  }
  thread.messages.push(guidanceMessage)
  thread.updatedAt = Date.now()
  thread.pendingGuidance = (thread.pendingGuidance ?? 0) + 1
  if (thread.id === activeThreadId.value) void scrollToBottom(false, true)
  try {
    const reply = await window.seekclaw.daemon.request('agent.steer', params, {
      timeoutMs: pending ? 5000 : CHAT_FIRST_EVENT_TIMEOUT_MS
    })
    if (pending && threads.value.includes(thread)) applySteerReceipt(thread, pending.steerId, reply.data)
  } catch {
    if (pending) return
    const messageIndex = thread.messages.findIndex((item) => item.id === guidanceMessage.id)
    if (messageIndex >= 0) thread.messages.splice(messageIndex, 1)
    thread.queuedMessages ??= []
    if (!thread.queuedMessages.some((item) => item.id === queued.id))
      thread.queuedMessages.splice(Math.min(index, thread.queuedMessages.length), 0, queued)
    thread.pendingGuidance = Math.max(0, (thread.pendingGuidance ?? 1) - 1)
    if (!daemonState.value.connected) holdQueue(thread)
  } finally {
    if (pending) {
      steerRequests.delete(pending.steerId)
      if (threads.value.includes(thread) && queued.pendingSteer?.steerId === pending.steerId
        && thread.queuedMessages?.some(item => item.pendingSteer?.steerId === pending.steerId))
        void confirmQueuedSteer(thread, queued)
    } else {
      saveQueue(thread)
    }
  }
}

async function runMessageTurn(
  thread: ThreadItem,
  content: string,
  images: ImageAttachment[],
  files?: FileAttachment[],
  resumeGoal = false,
  acpTurn?: PreparedAcpTurn & { draft: ComposerDraft },
  queuedId?: string
): Promise<void> {
  const acpOptions = acpTurn?.options
  // A browser/worktree preparation can begin as a pending model change resolves.
  // Recheck both operations after every wait before claiming the first turn.
  let pending: Promise<void> | Promise<string> | undefined
  while ((pending = preparingSessions.get(thread.id) ?? pendingModelChangeFor(thread))) {
    await pending.catch(() => undefined)
  }
  const savingMode = approvalModeChanges.get(thread.id)
  if (savingMode) {
    try { await savingMode }
    catch {
      if (!resumeGoal) {
        thread.queuedMessages ??= []
        thread.queuedMessages.unshift({ id: queuedId ?? makeId(), content, images, files, createdAt: Date.now() })
        holdQueue(thread)
        saveQueue(thread)
      }
      return
    }
  }

  const project = projects.value.find((item) => item.id === thread.projectId)
  if ((thread.projectId && !project) || thread.archived || thread.running || thread.recoveringTurn
    || sessionEdits.has(thread.id) || pendingManualCompaction(thread.id) || (resumeGoal && !thread.sessionId)) return
  if (acpSwitching.value || acpEnabled.value !== Boolean(acpOptions)) {
    if (!resumeGoal && thread.id === activeThreadId.value) {
      await nextTick()
      if (thread.id === activeThreadId.value) composer.value?.restoreSubmittedDraft(content, images, files)
    }
    return
  }
  if (acpTurn) {
    if (!acpTurn.isCurrent()) return
    composer.value?.clearSubmittedDraft(inputKey(thread))
    acpHistoryRetry.delete(thread.id)
  }
  const previousUpdatedAt = thread.updatedAt
  const previousTurnUsage = thread.turnUsage
  const previousAcpUsage = acpTurn && thread.sessionId ? acpUsage.get(thread.sessionId) : undefined
  const { modelRef, reasoningLevel } = modelSettingsFor(thread)
  const shouldSendReasoning = !acpOptions && (nextTurnReasoning.has(thread.id)
    || (thread.reasoningLevel !== undefined && thread.reasoningLevel !== reasoningLevel))
  if (!acpOptions) {
    thread.reasoningLevel = reasoningLevel
    if (!thread.sessionId) thread.modelRef = modelRef
  }
  const turnToken = makeId()
  const tracked = !acpOptions && turnRecoverySupported.value
  let submitted = false
  let uncertain = false
  thread.recoveryNotice = undefined
  const turnStartIndex = thread.messages.length

  const userMessage: ChatMessage = {
    id: makeId(),
    role: 'user',
    content: resumeGoal ? '>>> [System Directive: Resumed the conversation goal.]' : content,
    images,
    files,
    createdAt: Date.now()
  }
  const assistant: ChatMessage = {
    id: makeId(), role: 'assistant', content: '', thinking: '', tools: [], state: 'thinking', thinkingActive: false, createdAt: Date.now()
  }
  thread.messages.push(userMessage, assistant)
  thread.updatedAt = Date.now()
  if (acpOptions) thread.titleGenerating = false
  if (!acpOptions && !resumeGoal && (thread.titleSource === 'pending' || thread.titleSource === 'input'
    || (turnStartIndex === 0 && thread.title === '新任务'))) {
    if (thread.titleSource !== 'input') {
      thread.titleSource = 'pending'
      thread.title = '未命名任务'
    }
    setInputSessionTitle(thread)
    thread.titleGenerating = true
  }
  thread.running = true
  thread.turnUsage = undefined
  thread.activeTurnToken = turnToken
  thread.activeTurnStartId = userMessage.id
  thread.assistantId = assistant.id
  thread.requestId = undefined
  let terminalAssistant = assistant
  let backendMismatch = false
  let acpHistoryRejected = false
  autoFollowConversation.value = true
  await scrollToBottom(false, true)

  try {
    if (project) await ensureRuntimeProject(project)
    const scope = sessionScope(thread, project)
    let sessionCreated = false
    if (!thread.sessionId) {
      const sessionResponse = await window.seekclaw.daemon.request('session.new', {
        ...scope,
        ...(acpOptions ? {} : { modelRef, reasoningLevel }),
        networkEnabled: thread.networkEnabled ?? true,
        approvalMode: acpOptions ? undefined : draftApprovalMode(thread, scope)
      })
      bindSidePanelSession(thread, sessionResponse.data)
      if (typeof sessionResponse.details?.approvalMode === 'string') thread.approvalMode = sessionResponse.details.approvalMode
      if (!acpOptions) thread.modelRef = modelRef
      thread.sessionLoaded = true
      thread.hasStarted = false
      sessionCreated = true
    }
    const saveInitialTitle = acpOptions ? thread.titleSource === 'manual'
      : thread.titleSource !== 'pending' && thread.titleSource !== 'input'
    if (sessionCreated && saveInitialTitle) {
      await window.seekclaw.daemon.request('session.update', {
        id: thread.sessionId,
        ...scope,
        title: thread.title
      })
    }
    const daemonPrompt = formatPromptWithFiles(content, files)
    if (tracked) {
      await saveInput('pending', inputKey(thread), {
        clientTurnId: turnToken,
        message: resumeGoal ? undefined : copyQueuedMessage({ id: queuedId ?? userMessage.id, content, images, files, createdAt: userMessage.createdAt })
      })
      if (queuedId) saveQueue(thread)
    }
    submitted = true
    const response = await window.seekclaw.daemon.request('chat', {
      ...(tracked ? { clientTurnId: turnToken, keepRunning: keepRunning.value && appInfo.value.runtimeMode !== 'web' } : {}),
      message: daemonPrompt,
      images: plainImages(images),
      sessionId: thread.sessionId,
      supportsUserQuestions: !acpOptions,
      ...(shouldSendReasoning ? { reasoningLevel } : {}),
      ...(localAcp ? { expectedBackend: acpOptions ? 'acp' : 'native' } : {}),
      ...acpOptions,
      ...(resumeGoal ? { resumeGoal: true } : {}),
      ...scope
    }, { timeoutMs: CHAT_FIRST_EVENT_TIMEOUT_MS })
    rememberFinishedRequest(thread, response.id)
    if (acpTurn && isAcpHistoryConfirmationRequired(response)) {
      acpHistoryRejected = true
      return
    }
    if (!resumeGoal) thread.hasStarted = true
    pendingQuestions.value = pendingQuestions.value.filter((question) => !finishesQuestionTurn(response, question))
    const turnAssistantBubbles = thread.messages.slice(turnStartIndex).filter((item) => item.role === 'assistant')
    const finalAssistant = turnAssistantBubbles[turnAssistantBubbles.length - 1] ?? assistant
    terminalAssistant = finalAssistant
    if (finalAssistant.state !== 'error') {
      finalAssistant.state = 'done'
      // Streamed delta events can lose the IPC race to the request's terminal
      // response, leaving the bubble empty even though the daemon finished.
      // Fall back to the latest assistant bubble: a mid-turn model step or steer
      // may have superseded the original placeholder captured above.
      if (!finalAssistant.content && response.data) finalAssistant.content = response.data
    }
  } catch (error) {
    thread.titleGenerating = false
    const detail = daemonErrorDetail(error)
    uncertain = tracked && submitted && (!daemonState.value.connected || /daemon (?:disconnected|connection|request timed out)|socket closed|connection (?:lost|closed)|ECONNRESET|EPIPE|already accepted|请求超时：Runtime/i.test(detail))
    if (uncertain) {
      thread.recoveringTurn = turnToken
      thread.recoveryNotice = '等待确认上次提交'
      holdQueue(thread)
      return
    }
    if (!submitted && !resumeGoal && !acpTurn) {
      thread.queuedMessages ??= []
      thread.queuedMessages.unshift({ id: queuedId ?? userMessage.id, content, images, files, createdAt: Date.now() })
      holdQueue(thread)
      saveQueue(thread)
    }
    backendMismatch = localAcp && detail.includes('The selected conversation backend is ')
    if (acpOptions) acpNotice.value = `Antigravity ACP 未完成本轮。${detail}`
    const requestId = error instanceof Error
      ? (error as Error & { requestId?: unknown }).requestId
      : undefined
    if (typeof requestId === 'number' && Number.isFinite(requestId))
      rememberFinishedRequest(thread, requestId)
    const turnAssistantBubbles = thread.messages.slice(turnStartIndex).filter((item) => item.role === 'assistant')
    const failedAssistant = turnAssistantBubbles[turnAssistantBubbles.length - 1] ?? assistant
    terminalAssistant = failedAssistant
    failedAssistant.state = 'error'
    if (!failedAssistant.content && !failedAssistant.errorMessage) {
      failedAssistant.errorMessage = acpOptions ? `Antigravity ACP 未完成本轮。${detail}`
        : resumeGoal ? `继续目标失败。${detail}` : `发送消息失败。${detail}`
    }
  } finally {
    // A terminal event may already have started the next queued turn. Do not let
    // this older request clear that newer turn's state.
    if (thread.activeTurnToken !== turnToken) return
    if (tracked && submitted && !uncertain) void saveInput('pending', inputKey(thread))
    if (uncertain) {
      thread.activeTurnToken = undefined
      thread.requestId = undefined
      thread.activeTurnStartId = undefined
      thread.assistantId = undefined
      thread.running = false
      thread.phase = undefined
      recovery.reconcile(thread)
      return
    }
    if (acpHistoryRejected) {
      // The worker rejected this request before storing the user message or prompting.
      thread.messages.splice(turnStartIndex)
      thread.updatedAt = previousUpdatedAt
      thread.turnUsage = previousTurnUsage
      if (thread.sessionId && previousAcpUsage) acpUsage.set(thread.sessionId, previousAcpUsage)
    }
    if (acpOptions) {
      thread.titleGenerating = false
      if (!acpHistoryRejected && (thread.requestId !== undefined || terminalAssistant.state !== 'error')) void refreshAcpQuota()
    }
    if (acpOptions && thread.sessionId) {
      pendingApprovals.value = removeFinishedApprovals(pendingApprovals.value, {
        sessionId: thread.sessionId,
        requestId: thread.requestId
      })
    }
    if (thread.requestId !== undefined) {
      pendingQuestions.value = pendingQuestions.value.filter((question) =>
        question.turnId !== thread.requestId || question.sessionId !== thread.sessionId)
    }
    // Belt-and-braces: finalize every leftover "..." placeholder when this turn
    // settles. The captured assistant can be a stale bubble (a mid-turn steer
    // created a fresh one) and the terminal event itself may have been dropped
    // by the finished-request guard, so walk all messages of this turn.
    const turnAssistantBubbles = thread.messages.slice(turnStartIndex).filter((item) => item.role === 'assistant')
    finalizeAssistantBubbles(turnAssistantBubbles, terminalAssistant.state === 'error' ? 'error' : 'done')
    if (!acpOptions && nextTurnReasoning.has(thread.id)) await saveNextTurnReasoning(thread, project)
    thread.activeTurnToken = undefined
    thread.activeTurnStartId = undefined
    thread.running = false
    thread.requestId = undefined
    thread.assistantId = undefined
    thread.phase = undefined
    if (acpTurn && acpHistoryRejected) {
      const targetComposer = thread.id === activeThreadId.value ? composer.value : undefined
      const newer = targetComposer?.getDraft() ?? getTaskDraft(inputKey(thread))
      const restored = restoreAcpHistoryDraft(acpTurn.draft, newer)
      if (targetComposer) targetComposer.populate(restored.value, restored.images, restored.files)
      else saveTaskDraft(inputKey(thread), restored.value, restored.images, restored.files)
      acpHistoryRetry.add(thread.id)
      return
    }
    if (thread.sessionId && terminalAssistant.state === 'error' && submitted && !acpTurn && !backendMismatch) {
      const localTurn = thread.messages.slice(turnStartIndex)
      const previousIndex = thread.messages[turnStartIndex - 1]?.transcriptIndex ?? -1
      try {
        if (await syncThreadSession(thread, sessionScope(thread, project))) {
          const tail = thread.messages.at(-1)
          if ((tail?.transcriptIndex ?? -1) <= previousIndex) thread.messages.push(...localTurn)
          else if (tail?.state !== 'error') thread.messages.push(terminalAssistant)
        }
      } catch { /* Keep the local error and its prompt if the session cannot be read. */ }
    } else if (thread.sessionId && terminalAssistant.state !== 'error') {
      await reloadThreadSession(thread, project).catch(() => undefined)
    } else if (thread.sessionId && !thread.hasStarted) {
      // The server records first acceptance before invoking the model. Keep any local error bubble.
      try {
        const response = await window.seekclaw.daemon.request('session.get', {
          ...sessionScope(thread, project), id: thread.sessionId, history: { limit: 1 }
        })
        const saved = JSON.parse(response.data) as RuntimeSession
        thread.hasStarted ||= saved.hasStarted
      } catch { /* Session refresh will recover the persisted state on reconnect. */ }
    }
    if (thread.id === activeThreadId.value) {
      if (terminalAssistant.state === 'error' && !resumeGoal && (acpOptions || backendMismatch)) {
        // Preserve any new draft typed during the failed turn.
        composer.value?.restoreSubmittedDraft(content, images, files)
        void refreshAcpStatus()
      }
      if (resumeGoal) void refreshActiveGoal(thread)
      await scrollToBottom()
    }
    scheduleQueuedDrain(thread)
  }
}

function reloadBackgroundThreadIfIdle(thread: ThreadItem): void {
  if (thread.id === activeThreadId.value
    || thread.running
    || thread.queueDraining
    || thread.queuedMessages?.length
    || thread.pendingGuidance)
    return
  void reloadThreadSession(thread, projects.value.find((project) => project.id === thread.projectId))
}

function openTaskSettings(thread: ThreadItem = activeThread.value!): void {
  taskRenameOnly.value = false
  worktreeError.value = ''
  if (thread) taskSettingsThreadId.value = thread.id
}

const taskRenameOnly = ref(false)
const sidebarActionError = ref('')
const movingThreadId = ref('')

async function moveSidebarThread(thread: ThreadItem, projectId?: string): Promise<boolean> {
  if (movingThreadId.value) return false
  const source = projects.value.find(project => project.id === thread.projectId)
  const target = projects.value.find(project => project.id === projectId)
  sidebarActionError.value = ''
  if ((projectId && !target) || (thread.projectId && !source)) {
    sidebarActionError.value = '找不到项目，请刷新后重试。'
    return false
  }
  if (sessionEdits.has(thread.id) || pendingManualCompaction(thread.id) || preparingSessions.has(thread.id)
    || pendingModelChangeFor(thread) || approvalModeChanges.has(thread.id)
    || (thread === activeThread.value && (acpPreflight.value || conversationLoading.value))) {
    sidebarActionError.value = '会话正在更新，请稍后再移动。'
    return false
  }
  movingThreadId.value = thread.id
  sessionEdits.add(thread.id)
  try {
    await moveThreadWorkspace(sessionSyncContext, thread, source, target)
    const key = threadSidePanelKey(thread)
    imagePreviews.delete(key)
    sidePanels.close(key)
    if (thread === activeThread.value) {
      ++browserOpenSequence
      selectedSshConnectionId.value = thread.sshConnectionId ?? null
      void selectThread(thread.id)
    }
    return true
  } catch (error) {
    const detail = daemonErrorDetail(error)
    sidebarActionError.value = /unknown method|method not found/i.test(detail)
      ? '当前后台版本不支持移动会话，请更新并重启 SeekClaw。' : detail
    return false
  } finally {
    sessionEdits.delete(thread.id)
    movingThreadId.value = ''
  }
}

function renameTask(thread: ThreadItem): void {
  openTaskSettings(thread)
  taskRenameOnly.value = true
}

async function runSidebarAction(action: () => Promise<unknown>): Promise<void> {
  sidebarActionError.value = ''
  try { await action() }
  catch (error) { sidebarActionError.value = error instanceof Error ? error.message : String(error) }
}

async function copyTask(thread: ThreadItem, format: 'text' | 'id'): Promise<void> {
  await runSidebarAction(async () => {
    if (format === 'id') {
      if (thread.sessionId) await navigator.clipboard.writeText(thread.sessionId)
      return
    }
    const project = projects.value.find((item) => item.id === thread.projectId)
    if (thread.projectId && !project) return
    let messages = thread.messages
    if (thread.sessionId && (thread.running || !thread.sessionLoaded || thread.historyHasOlder
      || hasOlderThreadHistory(thread)))
      messages = await readAllThreadHistory(thread, sessionScope(thread, project))
    await navigator.clipboard.writeText(messages.filter((message) => !isHiddenSystemUserMessage(message) && message.content.trim())
      .map((message) => `${message.role === 'user' ? '用户' : 'SeekClaw'}\n${message.content}`).join('\n\n'))
  })
}

async function forkTask(thread: ThreadItem): Promise<void> {
  if (!thread.sessionId || thread.running) return
  const selectedAtStart = conversationSelectionToken.value
  await runSidebarAction(async () => {
    const project = projects.value.find((item) => item.id === thread.projectId)
    if (thread.projectId && !project) return
    const response = await window.seekclaw.daemon.request('session.fork', {
      id: thread.sessionId, ...sessionScope(thread, project), keepCount: 0,
      title: `${thread.title} (分支)`
    })
    const saved = JSON.parse(response.data) as { id: string }
    if (project) await refreshProjectSessions(project)
    else await refreshGlobalSessions()
    const fork = threads.value.find((item) => item.sessionId === saved.id && item.projectId === thread.projectId)
    if (fork && selectedAtStart === conversationSelectionToken.value) await selectThread(fork.id)
  })
}

async function manageTaskWorktree(action: 'create' | 'archive' | 'restore', baseRef: string): Promise<void> {
  const thread = settingsThread.value
  const project = settingsProject.value
  if (!thread || !project || thread.running || worktreeBusy.value) return
  worktreeBusy.value = true
  worktreeError.value = ''
  try {
    if (action === 'create') {
      if (!baseRef.trim() || thread.worktree || !await confirmAction({
        title: '确认创建隔离工作目录',
        message: `为任务「${thread.title}」从 Git 引用「${baseRef}」创建隔离工作目录？此任务后续将在新目录中执行，项目中的未提交改动不会复制。`,
        confirmLabel: '确认创建'
      })) return
      if (settingsThread.value !== thread || settingsProject.value !== project || thread.running || thread.worktree) return
    }
    const scope = sessionScope(thread, project)
    if (!await prepareDraftSession(thread, scope)) return
    await window.seekclaw.daemon.request(`worktree.${action}`, { ...scope, sessionId: thread.sessionId, baseRef }, { timeoutMs: 150_000 })
    await reloadThreadSession(thread, project)
  } catch (reason) {
    worktreeError.value = reason instanceof Error ? reason.message : String(reason)
  } finally {
    worktreeBusy.value = false
  }
}

function openProjectProperties(project: ProjectItem): void {
  projectNameError.value = ''
  activePropertiesProject.value = project
}

async function saveProjectChanges(payload: { name: string; workspaceFolders: string[] }): Promise<void> {
  const project = activePropertiesProject.value
  const value = payload.name.trim()
  if (!project || !value || projectNameSaving.value) return
  projectNameSaving.value = true
  projectNameError.value = ''
  try {
    await saveProject(project, value, payload.workspaceFolders)
    activePropertiesProject.value = null
  } catch (reason) {
    projectNameError.value = reason instanceof Error ? reason.message : String(reason)
  } finally {
    projectNameSaving.value = false
  }
}

async function saveTaskTitle(title: string): Promise<void> {
  const thread = settingsThread.value
  const project = settingsProject.value
  if (!thread || (thread.projectId && !project)) return
  if (thread.sessionId) {
    await window.seekclaw.daemon.request('session.update', {
      id: thread.sessionId,
      ...sessionScope(thread, project),
      title
    })
  }
  thread.title = title
  thread.titleSource = 'manual'
  thread.titleGenerating = false
  taskSettingsThreadId.value = ''
}

const {
  chooseAfterRemoval,
  archiveTask,
  restoreTask,
  archiveProjectTasks,
  archiveGlobalTasks,
  archiveDeletion,
  deleteTask,
  deleteArchivedTasks,
  deleteProject
} = createThreadActions({
  projects,
  threads,
  activeThreadId,
  selectedProjectId,
  taskSettingsThreadId,
  daemonState,
  conversationLoading,
  conversationLoadError,
  conversationSelectionToken,
  selectThread,
  refreshProjectSessions,
  reconnectDaemon
})

const handleDaemonEvent = createDaemonEventHandler({
  threads,
  activeThreadId,
  projects,
  readSubAgentStatus: async (thread, taskId) => {
    const project = projects.value.find((item) => item.id === thread.projectId)
    if (!thread.sessionId || (thread.projectId && !project)) throw new Error('找不到父会话')
    const response = await window.seekclaw.daemon.request('subagent.status', {
      ...sessionScope(thread, project), sessionId: thread.sessionId, taskId
    })
    const record = JSON.parse(response.data) as { status: SubAgentActivity['status']; output?: string; error?: string; sessionId?: string }
    return { status: record.status, output: record.error || record.output, childSessionId: record.sessionId }
  },
  handleScheduleUpdated,
  handleScheduleRun,
  scrollToBottom,
  reloadThreadSession,
  rememberFinishedRequest,
  isFinishedRequest,
  scheduleQueuedDrain,
  reloadBackgroundThreadIfIdle
})

const activeGoal = ref<SessionGoal | null>(null)
const goalActionPending = ref(false)
const goalSync = createSessionGoalSync<ThreadItem>({
  activeOwner: () => daemonState.value.connected ? activeThread.value : undefined,
  read: async (thread) => {
    const project = projects.value.find((item) => item.id === thread.projectId)
    const response = await window.seekclaw.daemon.request('goal.get', {
      sessionId: thread.sessionId,
      ...sessionScope(thread, project)
    })
    return JSON.parse(response.data)
  },
  changed: (goal) => { activeGoal.value = goal }
})

function refreshActiveGoal(thread = activeThread.value): Promise<void> {
  return goalSync.refresh(thread)
}

watch([() => activeThread.value?.id, () => activeThread.value?.sessionId, () => daemonState.value.connected],
  () => {
    goalSync.clear()
    void refreshActiveGoal()
  })

async function pauseActiveGoal(): Promise<void> {
  const thread = activeThread.value
  const goal = activeGoal.value
  if (!thread?.sessionId || !goal || goalActionPending.value) return
  goalActionPending.value = true
  try {
    const project = projects.value.find((item) => item.id === thread.projectId)
    await goalSync.mutate(thread, () => window.seekclaw.daemon.request('goal.pause', {
      sessionId: thread.sessionId,
      goalId: goal.id,
      ...sessionScope(thread, project)
    }))
  } catch (error) {
    await window.seekclaw.notify('暂停目标失败', error instanceof Error ? error.message : String(error))
  } finally {
    goalActionPending.value = false
  }
}

async function resumeActiveGoal(): Promise<void> {
  const thread = activeThread.value
  if (!thread?.sessionId || !activeGoal.value || goalActionPending.value || thread.running || thread.recoveringTurn
    || conversationLoading.value || approvalModeChanges.has(thread.id)) return
  await runMessageTurn(thread, '', [], undefined, true)
}

watch([acpEnabled, acpSwitching], ([enabled, switching]) => {
  if (!enabled && !switching) threads.value.forEach(scheduleQueuedDrain)
})

function handleDaemonMessage(event: DaemonMessage): void {
  // The matching chat response owns rollback. Keep this event out of the generic error bubble path.
  if (localAcp && isAcpHistoryConfirmationRequired(event)) return
  if (event.event === 'acp.changed') {
    if (localAcp) {
      const status = decodeAcpStatus(event.details)
      if (status) applyAcpStatus(status)
      else void refreshAcpStatus()
    }
    return
  }
  if (event.event === 'acp.usage') {
    const usage = decodeAcpUsage(event.details)
    if (localAcp && event.sessionId) {
      if (usage) acpUsage.set(event.sessionId, usage)
      else if (event.details?.used === null && event.details?.size === null) acpUsage.delete(event.sessionId)
    }
    return
  }
  if (event.event === 'acp.session') {
    if (acpEnabled.value && !acpSwitching.value && event.sessionId && event.details) {
      const options = decodeAcpSession(event.details)
      const previous = acpCapabilities.get(event.sessionId)
      acpCapabilities.set(event.sessionId, {
        ...options,
        defaultModelId: options.defaultModelId ?? previous?.defaultModelId,
        defaultReasoningId: options.defaultReasoningId ?? previous?.defaultReasoningId
      })
      const thread = threads.value.find((item) => item.sessionId === event.sessionId)
      const selection = thread && acpSelections.get(thread.id)
      if (thread && selection?.mode && !acpModeChoices(options).some((choice) => choice.id === selection.mode)) {
        acpSelections.set(thread.id, { ...selection, mode: undefined })
      }
    }
    return
  }
  if (event.event === 'goal.updated') {
    void goalSync.changed(event.sessionId)
    return
  }
  if (event.event === 'question_request') {
    receivePendingUserQuestion(pendingQuestions.value, event,
      threads.value.find((item) => item.sessionId === event.sessionId),
      daemonState.value.connected, appInfo.value.runtimeMode !== 'web')
    return
  }
  if (event.event === 'question_resolved') {
    const resolved = parseQuestionResolved(event)
    if (resolved) {
      pendingQuestions.value = pendingQuestions.value.filter((item) =>
        item.sessionId !== resolved.sessionId || item.questionId !== resolved.questionId)
    }
    return
  }
  if (event.requestMethod === 'agent.answer') return
  if (event.event === 'done' || event.event === 'cancelled' || event.event === 'error' || event.event === 'result') {
    pendingQuestions.value = pendingQuestions.value.filter((question) => !finishesQuestionTurn(event, question))
  }
  if (event.event === 'approval_request') {
    void handleApprovalRequest(event)
    return
  }
  if (event.event === 'done' || event.event === 'cancelled' || event.event === 'error') {
    pendingApprovals.value = removeFinishedApprovals(pendingApprovals.value, {
      sessionId: event.sessionId,
      requestId: event.id
    })
  }
  handleDaemonEvent(event)
}

function stopComposerWork(): void {
  if (activeManualCompaction.value) void cancelActiveCompaction()
  else void stopTurn()
}

async function stopTurn(): Promise<void> {
  const thread = activeThread.value
  if (!thread?.running) return
  const params = thread.recoveringTurn
    ? { ...sessionScope(thread, activeProject.value), sessionId: thread.sessionId, clientTurnId: thread.recoveringTurn }
    : thread.requestId
    ? { requestId: thread.requestId }
    : thread.sessionId
      ? { sessionId: thread.sessionId }
      : null
  if (!params) return
  try {
    await window.seekclaw.daemon.request('agent.cancel', params)
  } catch { /* sendMessage owns the final state */ }
}

async function changeNetwork(enabled: boolean): Promise<void> {
  const thread = activeThread.value
  if (!thread || thread.archived) return
  thread.networkEnabled = enabled
  const project = projects.value.find((item) => item.id === thread.projectId)
  if (!thread.sessionId || !daemonState.value.connected || (thread.projectId && !project)) return
  try {
    await window.seekclaw.daemon.request('session.update', {
      id: thread.sessionId,
      ...sessionScope(thread, project),
      networkEnabled: enabled
    })
  } catch { /* The in-memory toggle is still applied to the next turn. */ }
}

async function updateComposerModel(modelRef: string, reasoningLevel?: ReasoningLevel): Promise<void> {
  const thread = activeThread.value
  if (!thread || thread.archived || thread.running || !modelRef || conversationLoading.value
    || composerModelChangePending.value || sessionEdits.has(thread.id) || pendingManualCompaction(thread.id)) return
  const preparingSession = preparingSessions.get(thread.id)
  if (preparingSession) await preparingSession.catch(() => undefined)
  if (thread !== activeThread.value || thread.archived || thread.running || conversationLoading.value
    || composerModelChangePending.value || sessionEdits.has(thread.id) || pendingManualCompaction(thread.id)) return
  const changesModel = modelRef !== (thread.modelRef ?? defaultModel.value)
  if (!changesModel && (reasoningLevel === undefined || reasoningLevel === reasoningForThread(thread, modelRef))) return
  const project = projects.value.find((item) => item.id === thread.projectId)
  if (thread.projectId && !project) return

  const mayChangeDefault = isUnstartedThread(thread)
  let complete!: () => void
  const completion = new Promise<void>(resolve => { complete = resolve })
  modelChangeCompletions.set(thread.id, completion)
  pendingModelChanges.add(thread.id)
  if (reasoningLevel !== undefined) savingReasoningLevels.set(thread.id, reasoningLevel)
  if (mayChangeDefault) {
    savingDefaultModel.value = true
    defaultModelChangeCompletion = completion
  }
  try {
    let changedDefault = mayChangeDefault
    if (thread.sessionId) {
      const response = await window.seekclaw.daemon.request('session.update', {
        ...sessionScope(thread, project), id: thread.sessionId,
        ...(changesModel ? { modelRef } : {}), ...(reasoningLevel !== undefined ? { reasoningLevel } : {})
      })
      const saved = JSON.parse(response.data) as RuntimeSessionHeader
      thread.hasStarted ||= saved.hasStarted
      const previousModelRef = thread.modelRef ?? defaultModel.value
      thread.modelRef = saved.modelRef ?? undefined
      if (changesModel && previousModelRef !== (thread.modelRef ?? defaultModel.value)) thread.contextUsage = undefined
      thread.reasoningLevel = normalizeReasoningLevel(saved.reasoningLevel)
      changedDefault = saved.hasStarted === false
    } else {
      await window.seekclaw.daemon.request('model.switch', {
        model: modelRef, ...(reasoningLevel !== undefined ? { reasoningLevel } : {})
      })
    }
    nextTurnReasoning.delete(thread.id)
    if (changedDefault) {
      modelSelectionRevision++
      defaultModel.value = modelRef
      if (reasoningLevel !== undefined) {
        const model = modelCatalog.value.find(item => item.ref === modelRef)
        if (model) model.requestDefaultReasoningLevel = reasoningLevel
      }
    }
  } catch (error) {
    await window.seekclaw.notify('保存模型设置失败', error instanceof Error ? error.message : String(error))
  } finally {
    if (mayChangeDefault) {
      savingDefaultModel.value = false
      defaultModelChangeCompletion = undefined
    }
    savingReasoningLevels.delete(thread.id)
    pendingModelChanges.delete(thread.id)
    modelChangeCompletions.delete(thread.id)
    complete()
    scheduleQueuedDrain(thread)
  }
}

function changeModel(model: string): Promise<void> {
  return updateComposerModel(model)
}

async function changeMode(nextMode: string): Promise<void> {
  const thread = activeThread.value
  if (!thread || thread.running || thread.archived || conversationLoading.value || acpEnabled.value
    || acpSwitching.value || !daemonState.value.connected || approvalModeChanges.has(thread.id) || nextMode === mode.value) return
  const project = projects.value.find(item => item.id === thread.projectId)
  if (thread.projectId && !project) return
  const scope = sessionScope(thread, project)
  const prepare = preparingSessions.get(thread.id)
  if (!thread.sessionId && !prepare) {
    draftApprovalModes.set(thread, { scope: JSON.stringify(scope), mode: nextMode })
    return
  }
  const save = (async () => {
    if (prepare) await prepare
    if (!thread.sessionId || thread.running || thread.archived
      || JSON.stringify(sessionScope(thread, projects.value.find(item => item.id === thread.projectId))) !== JSON.stringify(scope)) return
    const response = await window.seekclaw.daemon.request('agent.mode.switch', { ...scope, sessionId: thread.sessionId, mode: nextMode })
    applySessionMode(thread, response.data)
  })()
  approvalModeChanges.set(thread.id, save)
  try {
    await save
  } catch (error) {
    holdQueue(thread)
    if (thread.sessionId) {
      try {
        const current = await window.seekclaw.daemon.request('agent.mode.get', { ...scope, sessionId: thread.sessionId })
        applySessionMode(thread, current.data)
      } catch { applySessionMode(thread, undefined) }
    }
    await window.seekclaw.notify('保存会话权限失败', daemonErrorDetail(error))
  } finally {
    approvalModeChanges.delete(thread.id)
    scheduleQueuedDrain(thread)
  }
}

async function saveNextTurnReasoning(thread: ThreadItem, project?: ProjectItem): Promise<void> {
  const sessionId = thread.sessionId
  if (!sessionId) return

  let level = nextTurnReasoning.get(thread.id)
  while (level !== undefined) {
    try {
      const response = await window.seekclaw.daemon.request('session.update', {
        ...sessionScope(thread, project), id: sessionId, reasoningLevel: level
      })
      if (thread.sessionId !== sessionId) return
      const saved = JSON.parse(response.data) as RuntimeSessionHeader
      thread.reasoningLevel = normalizeReasoningLevel(saved.reasoningLevel)
      if (nextTurnReasoning.get(thread.id) === level) nextTurnReasoning.delete(thread.id)
      level = nextTurnReasoning.get(thread.id)
    } catch (error) {
      void window.seekclaw.notify('保存下轮思考强度失败', error instanceof Error ? error.message : String(error))
      return
    }
  }
}

async function changeReasoningLevel(level: ReasoningLevel): Promise<void> {
  const thread = activeThread.value
  if (thread?.running) {
    if (thread.archived || conversationLoading.value || !activeModel.value
      || !activeModelReasoningLevels.value.includes(level)) return
    nextTurnReasoning.set(thread.id, level)
    return
  }
  await updateComposerModel(activeModel.value, level)
}

type CompactionResultStatus = 'busy' | 'cancelled' | 'noop' | 'compacted' | 'failed'
type CompactionStatus = CompactionResultStatus | 'running' | 'cancelling'
interface ManualCompaction {
  id: string
  afterTurnId?: string
  turnCount: number
  status: CompactionStatus
  message: string
  detail?: string
}

// UI entries are scoped to the task and anchored beside real turns. They never
// enter the message array or the runtime's persisted transcript.
const manualCompactions = reactive(new Map<string, ManualCompaction[]>())
const activeManualCompactions = computed(() => manualCompactions.get(activeThreadId.value) ?? [])
function pendingManualCompaction(threadId: string): ManualCompaction | undefined {
  const row = manualCompactions.get(threadId)?.at(-1)
  return row?.status === 'running' || row?.status === 'cancelling' ? row : undefined
}
const activeManualCompaction = computed(() => pendingManualCompaction(activeThreadId.value))
const automaticCompaction = computed<'running' | 'resuming' | undefined>(() => {
  const thread = activeThread.value
  if (!thread?.running || (thread.phase !== '压缩记忆' && thread.phase !== '正在压缩并重试')) return
  // Overflow recovery retains its phase until model output resumes. The
  // compaction itself is complete as soon as the workflow emits its marker.
  const assistant = thread.messages.findLast((message) => message.id === thread.assistantId)
  return assistant?.contextCompacted ? 'resuming' : 'running'
})
const hiddenCompactionFooterId = computed(() => {
  if (!activeManualCompaction.value && automaticCompaction.value !== 'running') return
  return conversationItems.value.findLast(({ message, showFooter }) => message.role === 'assistant' && showFooter)?.message.id
})
const composerCompactionStop = computed(() => {
  if (activeManualCompaction.value) return activeManualCompaction.value.status === 'cancelling' ? 'cancelling' : 'manual'
  if (automaticCompaction.value) return 'automatic'
})

const compactionsByTurn = computed(() => {
  const rows = new Map<string | undefined, ManualCompaction[]>()
  const turns = conversationTurns.value
  const turnIds = new Set(turns.map((turn) => turn.id))
  for (const row of activeManualCompactions.value) {
    // Reloaded transcripts may replace local message IDs. Preserve position by
    // ordinal when the original turn no longer has the same ID.
    const anchor = row.afterTurnId && turnIds.has(row.afterTurnId) ? row.afterTurnId
      : turns[Math.min(row.turnCount, turns.length) - 1]?.id
    const entries = rows.get(anchor)
    if (entries) entries.push(row)
    else rows.set(anchor, [row])
  }
  return rows
})
const compactionMessages: Record<CompactionResultStatus, string> = {
  busy: '会话正在运行，请在本轮结束后压缩',
  cancelled: '已取消上下文压缩',
  noop: '当前没有需要压缩的历史',
  compacted: '上下文已压缩',
  failed: '上下文压缩失败'
}

function addManualCompaction(thread: ThreadItem, status: 'running' | 'busy' | 'noop'): ManualCompaction {
  const row = reactive<ManualCompaction>({
    id: makeId(),
    afterTurnId: conversationTurns.value.at(-1)?.id,
    turnCount: conversationTurns.value.length,
    status,
    message: status === 'running' ? '正在压缩上下文' : compactionMessages[status]
  })
  const entries = manualCompactions.get(thread.id)
  if (entries) entries.push(row)
  else manualCompactions.set(thread.id, [row])
  return row
}

async function compactActiveSession(): Promise<void> {
  if (acpEnabled.value || acpSwitching.value) {
    acpNotice.value = 'Antigravity 管理上下文，ACP 模式下无法使用 /compact。'
    return
  }
  const thread = activeThread.value
  if (!thread || thread.archived || conversationLoading.value || composerModelChangePending.value
    || sessionEdits.has(thread.id) || pendingManualCompaction(thread.id) || automaticCompaction.value) return
  if (thread.running || thread.queueDraining) {
    addManualCompaction(thread, 'busy')
    return
  }
  if (!thread.sessionId) {
    addManualCompaction(thread, 'noop')
    return
  }
  const project = projects.value.find(item => item.id === thread.projectId)
  if (thread.projectId && !project) return
  const sessionId = thread.sessionId
  const contextModel = thread.modelRef ?? defaultModel.value
  const previousSnapshot = thread.contextUsage
  const previousTurn = thread.turnUsage
  const row = addManualCompaction(thread, 'running')
  try {
    const response = await window.seekclaw.daemon.request('session.compact', {
      ...sessionScope(thread, project), id: sessionId
    }, { timeoutMs: 10 * 60_000 })
    const result = JSON.parse(response.data) as { status: CompactionResultStatus; detail?: string; contextUsage?: unknown }
    if ((result.status === 'compacted' || result.status === 'noop') && thread.hasStarted !== false && !thread.running
      && thread.sessionId === sessionId && (thread.modelRef ?? defaultModel.value) === contextModel
      && thread.contextUsage === previousSnapshot && thread.turnUsage === previousTurn) {
      const snapshot = readContextUsage(result.contextUsage, contextModel)
      if (snapshot) thread.contextUsage = snapshot
    }
    const message = compactionMessages[result.status]
    if (!message) throw new Error('Runtime 返回了未知的压缩状态')
    row.status = result.status
    row.message = message
    const detail = result.detail?.trim()
    row.detail = detail && detail.replace(/。$/, '') !== message.replace(/。$/, '') ? detail : undefined
  } catch (error) {
    row.status = 'failed'
    row.message = compactionMessages.failed
    row.detail = error instanceof Error ? error.message : String(error)
  } finally {
    scheduleQueuedDrain(thread)
  }
}

async function cancelActiveCompaction(): Promise<void> {
  const thread = activeThread.value
  const row = activeManualCompaction.value
  if (!thread?.sessionId || row?.status !== 'running') return
  const project = projects.value.find(item => item.id === thread.projectId)
  if (thread.projectId && !project) return
  row.status = 'cancelling'
  row.message = '正在取消压缩…'
  try {
    const response = await window.seekclaw.daemon.request('session.compact', {
      ...sessionScope(thread, project), id: thread.sessionId, cancel: true
    })
    const result = JSON.parse(response.data) as { status: string }
    if (result.status !== 'cancelling' && row.status === 'cancelling') {
      row.status = 'running'
      row.message = '正在等待压缩结果…'
    }
  } catch {
    if (row.status === 'cancelling') {
      row.status = 'running'
      row.message = '未能取消，压缩仍在进行。'
    }
  }
}

function handleComposerCommand(commandId: ComposerCommandId): void {
  if ((acpEnabled.value || acpSwitching.value)
    && (commandId === 'compact' || commandId === 'optimize' || commandId.startsWith('mode:'))) return
  switch (commandId) {
    case 'compact':
      void compactActiveSession()
      break
    case 'new':
      newTask(selectedProjectId.value || undefined)
      break
    case 'diff':
      openGitPanel('diff')
      break
    case 'history':
      openGitPanel('history')
      break
    case 'fork':
      if (activeThread.value) void forkTask(activeThread.value)
      break
    case 'settings':
      openSettings('general')
      break
    case 'mode:manual':
      void changeMode('manual')
      break
    case 'mode:guardrail':
      void changeMode('guardrail')
      break
    case 'mode:full':
      void changeMode('full')
      break
    default:
      break
  }
}

async function optimizePrompt(text: string): Promise<string> {
  if (acpEnabled.value || acpSwitching.value) throw new Error('ACP 模式下无法优化提示词。')
  if (!daemonState.value.connected) throw new Error('Runtime 未连接，无法优化提示词。')
  if (!activeModel.value) throw new Error('尚未配置模型，请先在设置中新建 Provider 和模型。')
  const params: Record<string, unknown> = { text }
  params.model = activeModel.value
  const response = await window.seekclaw.daemon.request('prompt.optimize', params)
  return response.data
}

function useStarterPrompt(prompt: string): void {
  composer.value?.setValue(prompt)
}

function openSidePanel(panel: SidePanel): void {
  ++browserOpenSequence
  imagePreviews.delete(sidePanelKey.value)
  sidePanels.update(sidePanelKey.value, { panel })
}

function closeConversationSidePanels(): void {
  ++browserOpenSequence
  imagePreviews.delete(sidePanelKey.value)
  sidePanels.close(sidePanelKey.value)
}

function toggleBrowserExpanded(): void {
  const panel = activeSidePanel.value
  if (panel?.kind === 'browser') sidePanels.update(sidePanelKey.value, { panel: { ...panel, expanded: !panel.expanded } })
}

function fileLabelFromTarget(targetPath: string, fallback?: string): string {
  const clean = targetPath.trim().replace(/[\\/]+$/, '')
  const lastSep = Math.max(clean.lastIndexOf('/'), clean.lastIndexOf('\\'))
  const base = lastSep >= 0 ? clean.slice(lastSep + 1) : clean
  return base || fallback || clean || '文件预览'
}

async function openUrlInSideBrowser(url: string): Promise<void> {
  const thread = activeThread.value
  if (!thread) {
    await window.seekclaw.openLink?.(url)
    return
  }
  const sequence = ++browserOpenSequence
  browserError.value = ''
  try {
    const project = projects.value.find(p => p.id === thread.projectId)
    if (project) await ensureRuntimeProject(project)
    const scope = sessionScope(thread, project)
    const sessionId = await prepareDraftSession(thread, scope)
    if (!sessionId) return
    const state = await window.seekclaw.browser.open({ ...scope, sessionId })
    if (sequence !== browserOpenSequence || thread !== activeThread.value || activePage.value !== 'main') return
    showConversationBrowser(state)
    const currentTab = state.tabs.find(t => t.id === state.activeTabId) ?? state.tabs[0]
    const isBlankTab = Boolean(
      currentTab && (!currentTab.url || currentTab.url === 'about:blank' || currentTab.url.startsWith('about:'))
    )
    const nextState = await window.seekclaw.browser.command(
      state.scope,
      isBlankTab ? { action: 'navigate', url } : { action: 'open', url }
    )
    if (thread === activeThread.value) {
      handleBrowserState(nextState)
    }
  } catch {
    await window.seekclaw.openLink?.(url)
  }
}

function openFileInSideViewer(href: string, workspace?: string, label?: string): void {
  if (activePage.value !== 'main') return
  const effectiveWorkspace = workspace ?? activeProject.value?.path
  const resolved = resolveMarkdownLinkTarget(href, effectiveWorkspace, appInfo.value?.platform || 'win32')
  const tabId = resolved.kind === 'local'
    ? (appInfo.value?.platform === 'win32' ? resolved.path.toLowerCase() : resolved.path)
    : href.trim()
  const line = resolved.kind === 'local' ? resolved.line : undefined
  const endLine = resolved.kind === 'local' ? resolved.endLine : undefined
  const tabLabel = resolved.kind === 'local'
    ? fileLabelFromTarget(resolved.path, label)
    : (label || fileLabelFromTarget(href))

  const tabs = [...(filePanel.value?.tabs ?? [])]
  const existingIdx = tabs.findIndex(tab => tab.id === tabId)
  const previous = tabs[existingIdx]
  const tab = {
    id: tabId, href, label: previous?.label ?? tabLabel,
    workspace: effectiveWorkspace ?? previous?.workspace, line, endLine,
    focusNonce: (previous?.focusNonce ?? 0) + 1
  }
  if (existingIdx < 0) tabs.push(tab)
  else tabs[existingIdx] = tab
  openSidePanel({ kind: 'files', tabs, activeTabId: tabId })
}

function closeFileViewerTab(tabId: string): void {
  const panel = filePanel.value
  if (!panel) return
  const index = panel.tabs.findIndex(tab => tab.id === tabId)
  if (index < 0) return
  const tabs = panel.tabs.filter(tab => tab.id !== tabId)
  if (!tabs.length) {
    closeConversationSidePanels()
    return
  }
  const activeTabId = panel.activeTabId === tabId ? tabs[Math.min(index, tabs.length - 1)]!.id : panel.activeTabId
  openSidePanel({ kind: 'files', tabs, activeTabId })
}

function selectFileViewerTab(tabId: string): void {
  const panel = filePanel.value
  if (panel && panel.activeTabId !== tabId && panel.tabs.some(tab => tab.id === tabId)) {
    openSidePanel({ ...panel, activeTabId: tabId })
  }
}

function onSideLinkOpenRequest(event: Event): void {
  const request = (event as CustomEvent<SideLinkOpenRequest>).detail
  if (!request?.href || activePage.value !== 'main') return
  const effectiveWorkspace = request.workspace ?? activeProject.value?.path
  const resolved = resolveMarkdownLinkTarget(request.href, effectiveWorkspace, appInfo.value?.platform || 'win32')
  if (resolved.kind === 'external') {
    if (/^mailto:/i.test(resolved.url)) {
      void window.seekclaw.openLink?.(resolved.url)
    } else {
      void openUrlInSideBrowser(resolved.url)
    }
    return
  }
  openFileInSideViewer(request.href, effectiveWorkspace, request.label)
}

function onArtifactPreviewRequest(event: Event): void {
  const request = (event as CustomEvent<ArtifactPreviewRequest>).detail
  if (!request?.artifact || activePage.value !== 'main') return
  if (request.sessionId !== activeThread.value?.sessionId) return
  openSidePanel({ kind: 'artifact', request })
}

function closeArtifactPreview(): void {
  const trigger = artifactPreview.value?.trigger
  const key = sidePanelKey.value
  closeConversationSidePanels()
  if (trigger) void nextTick(() => {
    if (key === sidePanelKey.value && trigger.isConnected) trigger.focus({ preventScroll: true })
  })
}

function onImagePreviewRequest(event: Event): void {
  const request = (event as CustomEvent<ImagePreviewRequest>).detail
  if (activePage.value !== 'main' || !isImagePreviewSource(request?.src)) return
  ++browserOpenSequence
  const key = sidePanelKey.value
  imagePreviews.set(key, request)
  void nextTick(() => {
    if (key === sidePanelKey.value && imagePreview.value === request) imagePreviewPanel.value?.focus()
  })
}

function closeImagePreview(): void {
  const trigger = imagePreview.value?.trigger
  const key = sidePanelKey.value
  imagePreviews.delete(key)
  void nextTick(() => {
    if (imagePreview.value || activePage.value !== 'main' || key !== sidePanelKey.value) return
    if (trigger?.isConnected && trigger.getClientRects().length) trigger.focus({ preventScroll: true })
    else composer.value?.focus()
  })
}

let unsubscribeSyncRefresh: (() => void) | undefined
let syncRefreshTimer: number | null = null
let syncRefreshInFlight = false

const appBodyRef = ref<HTMLElement | null>(null)
const appBodyWidth = ref(typeof window !== 'undefined' ? Math.max(320, window.innerWidth) : 1200)
let appBodyResizeObserver: ResizeObserver | null = null

function measureAppBodyWidth(): void {
  const width = appBodyRef.value?.clientWidth ?? 0
  if (width > 0) appBodyWidth.value = width
}

const browserPanelOpen = computed(() => activePage.value === 'main' && activeSidePanel.value?.kind === 'browser')
const visibleBrowserState = computed(() => {
  const state = browserState.value
  return browserPanelOpen.value && state?.sessionId === activeThread.value?.sessionId ? state : null
})
const browserOccupiesChat = computed(() => activeSidePanel.value?.kind === 'browser' && activeSidePanel.value.expanded
  && Boolean(visibleBrowserState.value) && !imagePreview.value)

const activeRightPanelMeta = computed(() => {
  if (activePage.value !== 'main') return null
  let kind: SidePanelWidthKind
  if (imagePreview.value) kind = 'image'
  else if (browserPanelOpen.value || browserResult.value) kind = 'browser'
  else if (activeSubAgent.value && activeThread.value?.sessionId) kind = 'subagent'
  else if (artifactPreview.value) kind = 'artifact'
  else if (filePanel.value) kind = 'file'
  else if (gitPanel.value && (gitPanel.value.diff || activeProject.value)) kind = 'git'
  else return null
  return { kind, min: kind === 'git' ? 200 : panelWidths[kind].min }
})

const preferredRightPanelWidth = computed(() => {
  const kind = activeRightPanelMeta.value?.kind
  if (!kind) return 0
  const key = sidePanelKey.value
  const preview = sidePanelWidthPreview.value
  if (preview?.key === key && preview.kind === kind) return preview.width
  return sidePanels.get(key).widths[kind] ?? panelWidths[kind].width
})

watch([sidePanelKey, () => activeSidePanel.value?.kind, () => artifactPreview.value?.artifact.id,
  () => activeRightPanelMeta.value?.kind, browserOccupiesChat], () => {
  sidePanelWidthPreview.value = null
}, { flush: 'sync' })
watch([sidePanelKey, () => Boolean(filePanel.value)], () => {
  filePanelMaximized.value = false
}, { flush: 'sync' })

const threePaneLayout = computed(() =>
  computeThreePaneLayout({
    availableWidth: appBodyWidth.value,
    sidebarOpen: sidebarOpen.value,
    preferredSidebarWidth: sidebarWidth.value,
    rightPanelOpen: Boolean(activeRightPanelMeta.value) && !browserOccupiesChat.value,
    preferredRightWidth: preferredRightPanelWidth.value,
    widenRightPanel: activeRightPanelMeta.value?.kind === 'file' && filePanelMaximized.value && !sidePanelWidthPreview.value,
    minRightWidth: activeRightPanelMeta.value?.min ?? 300
  })
)

const effectiveSidebarOpen = computed(() => sidebarOpen.value && !threePaneLayout.value.autoCollapseSidebar)
const effectiveSidebarWidth = computed(() => threePaneLayout.value.sidebarWidth)
const effectiveRightPanelWidth = computed(() => browserOccupiesChat.value
  ? threePaneLayout.value.mainWidth
  : threePaneLayout.value.rightPanelWidth)

watch(activePage, () => {
  ++browserOpenSequence
  void nextTick(measureAppBodyWidth)
}, { flush: 'sync' })

onMounted(async () => {
  document.addEventListener('keydown', handleSearchShortcut)
  applyTheme(theme.value)
  applyWindowMaterial(windowMaterial.value)
  applyAccentColor(accentColor.value)
  applyMonoFontFamily(monoFontFamily.value)
  applyZoomFactor(zoomFactor.value)
  appInfo.value = await window.seekclaw.getAppInfo()
  if (appInfo.value.runtimeMode !== 'web') await openLocalInputs()
  document.documentElement.dataset.platform = appInfo.value.platform
  document.documentElement.dataset.material = appInfo.value.supportsMica ? 'mica' : 'solid'
  document.documentElement.dataset.runtimeMode = appInfo.value.runtimeMode || 'desktop'
  projects.value = loadStoredProjects()
  window.addEventListener(ARTIFACT_PREVIEW_REQUEST, onArtifactPreviewRequest)
  window.addEventListener(IMAGE_PREVIEW_REQUEST, onImagePreviewRequest)
  window.addEventListener(SIDE_LINK_OPEN_REQUEST, onSideLinkOpenRequest)
  unsubscribeBrowser = window.seekclaw.browser.onChanged(handleBrowserChange)
  unsubscribeBrowserApproval = window.seekclaw.browser.onApprovalRequest?.(handleBrowserApprovalRequest)
  unsubscribeEvent = window.seekclaw.daemon.onEvent(handleDaemonMessage)
  unsubscribeState = window.seekclaw.daemon.onState(handleDaemonState)
  unsubscribeSyncRefresh = window.seekclaw.onSyncRefresh?.(() => {
    if (syncRefreshTimer !== null) window.clearTimeout(syncRefreshTimer)
    syncRefreshTimer = window.setTimeout(() => {
      syncRefreshTimer = null
      if (syncRefreshInFlight || conversationLoading.value || activeThread.value?.running) return
      syncRefreshInFlight = true
      void refreshRuntimeState().finally(() => {
        syncRefreshInFlight = false
      })
    }, 400)
  })
  appReadyForRecovery = true
  await runReconnectCycle()
  measureAppBodyWidth()
  if (typeof ResizeObserver !== 'undefined' && appBodyRef.value) {
    appBodyResizeObserver = new ResizeObserver(measureAppBodyWidth)
    appBodyResizeObserver.observe(appBodyRef.value)
  }
  window.addEventListener('resize', measureAppBodyWidth)
  measureConversationViewport()
  window.addEventListener('resize', scheduleConversationViewportMeasure)
  if (!daemonState.value.connected) projects.value.forEach((project) => { project.loaded = true })
  if (activeThread.value && !searchOverlayOpen.value && !imagePreview.value && !activePropertiesProject.value && !createProjectOpen.value) {
    composer.value?.focus()
  }
})

onBeforeUnmount(() => {
  recovery.stop()
  settleHistoryReview(false)
  document.removeEventListener('keydown', handleSearchShortcut)
  appReadyForRecovery = false
  if (viewportMeasureRafId !== null) {
    cancelAnimationFrame(viewportMeasureRafId)
    viewportMeasureRafId = null
  }
  if (syncRefreshTimer !== null) {
    window.clearTimeout(syncRefreshTimer)
    syncRefreshTimer = null
  }
  conversationScroller.dispose()
  conversationResizeObserver?.disconnect()
  appBodyResizeObserver?.disconnect()
  appBodyResizeObserver = null
  window.removeEventListener('resize', measureAppBodyWidth)
  window.removeEventListener('resize', scheduleConversationViewportMeasure)
  window.removeEventListener(ARTIFACT_PREVIEW_REQUEST, onArtifactPreviewRequest)
  window.removeEventListener(IMAGE_PREVIEW_REQUEST, onImagePreviewRequest)
  window.removeEventListener(SIDE_LINK_OPEN_REQUEST, onSideLinkOpenRequest)
  unsubscribeBrowser?.()
  unsubscribeBrowserApproval?.()
  unsubscribeEvent?.()
  unsubscribeState?.()
  unsubscribeSyncRefresh?.()
})

watch(theme, applyTheme)
</script>

<template>
  <div class="app-shell" :class="{ 'app-shell--standalone': activePage !== 'main', 'app-shell--dock-open': Boolean(activeRightPanelMeta) }">
    <AppTitleBar :compact-navigation="activePage !== 'main' || !effectiveSidebarOpen"
      :current-page="titleBarPage" :project-path="globalTaskActive ? undefined : activeProject?.path"
      :zoom-factor="zoomFactor" @change-zoom-factor="applyZoomFactor"
      @open-chat="closePage" @open-archived="openSettings('archived')" @open-scheduled-tasks="openSettings('scheduled')"
      @open-customization="openSettings('customization')"
      @toggle-sidebar="handleToggleSidebar" @new-task="newTask(selectedProjectId || undefined)"
      @open-workspace="openWorkspace" @show-project="showActiveProject" @open-settings="openSettings('general')"
      @focus-composer="composer?.focus()" @open-terminal="openProjectTerminal" @open-git-changes="openGitPanel('diff')"
      @open-git-history="openGitPanel('history')" @open-diagnostics="openSettings('diagnostics')"
      @open-dev-tools="openDevTools" @open-about="aboutOpen = true" />

    <div class="app-main-layout">
      <div class="app-workspace-container">
        <div
          ref="appBodyRef"
          class="app-body"
          v-show="activePage === 'main'"
          :class="{ 'sidebar-collapsed': !effectiveSidebarOpen }"
          :style="{ '--sidebar-width': `${effectiveSidebarWidth}px`, '--active-dock-width': `${effectiveRightPanelWidth}px` }"
        >
          <Transition name="sidebar-slide">
            <Sidebar
              v-if="effectiveSidebarOpen"
              :projects="projects"
              :projects-ready="projectsReady"
              :threads="threads"
              :active-thread-id="activeThreadId"
              :move-thread="moveSidebarThread"
              :moving-thread-id="movingThreadId"
              :is-manually-compacting="threadId => Boolean(pendingManualCompaction(threadId))"
              :width="effectiveSidebarWidth"
              @new-task="newTask"
              @open-workspace="openWorkspace"
              @select-thread="selectThread"
              @task-settings="openTaskSettings"
              @rename-task="renameTask"
              @copy-task="copyTask"
              @fork-task="forkTask"
              @archive-task="archiveTask"
              @delete-project="runSidebarAction(() => deleteProject($event))"
              @archive-project-tasks="runSidebarAction(() => archiveProjectTasks($event))"
              @open-project-properties="openProjectProperties"
              @archive-global-tasks="archiveGlobalTasks"
              @resize="handleSidebarResize"
              @collapse="sidebarOpen = false"
              @reset-width="handleSidebarResetWidth"
              @toggle-sidebar="hideSidebarFromControl"
            >
              <template #search>
                <WorkspaceSearchTrigger :expanded="searchOpen" @open="openGlobalSearch" />
              </template>
              <template #footer>
                <ActivityBar
                  :version="appInfo.version"
                  @open-settings="openSettings('general')"
                />
              </template>
            </Sidebar>
          </Transition>
      <Transition name="scrim-fade">
        <AppOverlay v-if="effectiveSidebarOpen" as="button" kind="scrim" class="sidebar-scrim" type="button"
          title="关闭侧栏" aria-label="关闭侧栏" tabindex="-1" @click="hideSidebarFromControl" />
      </Transition>

      <div class="workspace-content" :class="{ 'workspace-content--image-preview': imagePreview }">
        <main class="workspace-main" v-show="activePage === 'main' && !browserOccupiesChat">
          <header class="conversation-header">
            <button v-if="!effectiveSidebarOpen" ref="sidebarShowButton" class="icon-button shell-sidebar-show"
              type="button" title="显示侧栏 (Ctrl+B)" aria-label="显示侧栏" aria-expanded="false"
              @click="showSidebarFromToolbar">
              <PanelLeft :size="16" :stroke-width="1.7" aria-hidden="true" />
            </button>
            <WorkspaceSearchTrigger v-if="!effectiveSidebarOpen && !browserOccupiesChat" :expanded="searchOpen" @open="openGlobalSearch" />
            <div class="conversation-title" :title="conversationFullTitle">
              <span v-if="conversationProjectName" class="conversation-title-project">
                <Folder :size="12" aria-hidden="true" />
                <span class="conversation-title-project-name">{{ conversationProjectName }}</span>
                <span class="conversation-title-separator" aria-hidden="true">/</span>
              </span>
              <span v-if="!acpEnabled && activeThread && showsSessionTitleSkeleton(activeThread)" class="task-title-skeleton" role="status" aria-label="正在生成任务标题" />
              <strong v-else>{{ conversationTitle }}</strong>
            </div>
            <ConversationToolbar
              :context-key="`${activePage}:${activeThreadId}:${activeProject?.id || ''}`"
              :has-project="Boolean(activeProject)"
              :has-workspace="Boolean(activeProject || runtimeWorkspacePath)"
              :has-thread="Boolean(activeThread)"
              :connected="daemonState.connected"
              :reconnecting="reconnecting"
              :connection-title="daemonState.error || daemonState.endpoint"
              :connection-label="runtimeConnectionLabel"
              :changes-open="!imagePreview && gitPanel?.tab === 'diff'"
              :history-open="!imagePreview && gitPanel?.tab === 'history'"
              :browser-open="!imagePreview && (browserPanelOpen || Boolean(browserResult))"
              :sidebar-open="effectiveSidebarOpen"
              @new-task="newTask(selectedProjectId || undefined)"
              @show-project="activeProject && openProjectProperties(activeProject)"
              @open-terminal="openProjectTerminal"
              @open-changes="openGitPanel('diff')"
              @open-history="openGitPanel('history')"
              @open-browser="toggleConversationBrowser"
              @open-task-settings="openTaskSettings()"
              @toggle-sidebar="handleToggleSidebar"
              @reconnect="reconnectDaemon"
            />
          </header>

          <p v-if="browserError" class="inline-error" role="alert">{{ browserError }}</p>
          <div v-if="conversationQuery && !conversationLoading" class="conversation-search-navigation" role="group" aria-label="会话搜索结果">
            <span class="conversation-search-query" :title="conversationQuery">{{ conversationQuery }}</span>
            <span data-search-position role="status">{{ searchHitIndex + 1 }} / {{ conversationHits.length }}</span>
            <button type="button" class="icon-button" aria-label="上一个匹配" title="上一个匹配" data-search-previous
              :disabled="!conversationHits.length" @click="navigateSearchHits(-1)"><ChevronUp :size="15" aria-hidden="true" /></button>
            <button type="button" class="icon-button" aria-label="下一个匹配" title="下一个匹配" data-search-next
              :disabled="!conversationHits.length" @click="navigateSearchHits(1)"><ChevronDown :size="15" aria-hidden="true" /></button>
            <button type="button" class="icon-button" aria-label="退出会话搜索" title="退出会话搜索"
              @click="clearConversationSearch"><X :size="15" aria-hidden="true" /></button>
          </div>
          <p v-if="sidebarActionError" class="inline-error" role="alert">{{ sidebarActionError }}</p>
          <ConversationTimeline
            v-if="userTurns.length > 0"
            :turns="userTurns"
            :active-turn-id="activeTurnId"
            @select-turn="handleTimelineNavigate"
          />

          <section ref="scrollArea" class="conversation-scroll" :class="{ following: autoFollowConversation, virtualized: virtualWindow.active }"
            v-on="historyInput" @scroll="handleConversationScroll">
            <div v-if="conversationLoading" class="conversation-content conversation-skeleton" role="status" aria-label="正在加载会话">
              <div class="skeleton-bubble user" style="width: 130px;" />
              <div class="skeleton-bubble assistant" style="width: 240px;" />
              <div class="skeleton-bubble user" style="width: 85px;" />
              <div class="skeleton-bubble assistant" style="width: 190px;" />
            </div>
            <div v-else-if="conversationLoadError" class="empty-state conversation-load-error">
              <h1>会话加载失败</h1>
              <p>{{ conversationLoadError }}</p>
              <div style="display: flex; gap: 8px; justify-content: center; margin-top: 12px;">
                <button v-if="!daemonState.connected" class="primary-button empty-state-action" @click="reconnectDaemon">连接运行时</button>
                <button class="secondary-button empty-state-action" @click="selectThread(activeThreadId)">重新加载</button>
              </div>
            </div>
            <div v-else-if="activeThread && (activeThread.messages.length > 0 || activeThread.historyHasOlder
              || hasOlderThreadHistory(activeThread))"
              ref="conversationContent" class="conversation-content" :aria-busy="loadingOlder.has(activeThread)">
              <div v-if="virtualWindow.active" class="virtual-pad" :style="{ height: `${virtualWindow.topPad}px` }" />
              <div v-for="turn in virtualWindow.items" :key="turnViewKey(turn.id)" :data-turn-id="turn.id"
                v-measure="turnViewKey(turn.id)" class="virtual-message">
                <template v-if="turn.id === conversationTurns[0]?.id">
                  <ConversationCompactionNotice v-for="row in compactionsByTurn.get(undefined)" :key="row.id"
                    :message="row.message" :detail="row.detail" :pending="row.status === 'running' || row.status === 'cancelling'"
                    data-compaction-source="manual" />
                </template>
                <ConversationProcess :turn="turn" :image-sources="activeImageSources" :emblem-indices="timelineEmblemIndices"
                  :context-compaction="automaticCompaction" :hidden-footer-message-id="hiddenCompactionFooterId"
                  :session-id="activeThread.sessionId" :workspace="activeProject?.path"
                  :execution-workspace="activeThread.executionWorkspace"
                  :phase="activeThread.phase" :awaiting-user="Boolean(activeQuestion || activePendingApproval)"
                  :approval-call-ids="approvalCallIds" :active-approval-call-id="activePendingApproval?.callId"
                  :assistant-id="activeThread.assistantId" :query="conversationQuery" :search-hit-id="searchHitId"
                  :expanded="expandedProcesses.get(turnViewKey(turn.id)) ?? false"
                  :activity-disclosures="turnActivityDisclosures.get(turnViewKey(turn.id)) ?? emptyActivityDisclosures"
                  :sub-agent-disclosures="turnSubAgentDisclosures.get(turnViewKey(turn.id))"
                  @set-sub-agent-disclosure="(id, open) => setTurnSubAgentDisclosure(turn.id, id, open)"
                  @update:expanded="expandedProcesses.set(turnViewKey(turn.id), $event)"
                  @set-activity-disclosure="(id, expanded) => setTurnActivityDisclosure(turn.id, id, expanded)"
                  @open-sub-agent="openSubAgent"
                  @load-sub-agent="loadSubAgentHistory"
                  @open-browser-result="openBrowserResult"
                  @open-diff-preview="openDiffPreview"
                  @open-diff="openToolDiff" @branch="branchFromMessage" @retry="regenerateMessage" @edit="onEditUserMessage" />
                <ConversationCompactionNotice v-for="row in compactionsByTurn.get(turn.id)" :key="row.id"
                  :message="row.message" :detail="row.detail" :pending="row.status === 'running' || row.status === 'cancelling'"
                  data-compaction-source="manual" />
              </div>
              <div v-if="virtualWindow.active" class="virtual-pad" :style="{ height: `${virtualWindow.bottomPad}px` }" />
              <BackgroundTasksBar v-if="conversationTurns.length && backgroundTasksTarget"
                :session-id="backgroundTasksTarget.sessionId" :scope="backgroundTasksTarget.scope"
                :context-key="backgroundTasksTarget.contextKey"
                :scheduled-running="activeThread?.scheduledRunning === true"
                :running-name="activeThread?.scheduledRunName"
                :turn-executing="backgroundTasksTurnExecuting" />
            </div>
            <div v-else-if="activeThread" class="empty-state home-welcome">
              <h1>今天从哪里开始？</h1>
              <ComposerProjectSelector
                v-if="showWelcomeProjectSelector"
                mode="welcome"
                :projects="projects"
                :active-project="activeProject"
                :active-ssh-id="activeSshConnectionId"
                :is-global-explicit="isGlobalExplicit"
                :disabled="activeThread.archived"
                @select-project="onSelectProjectFromComposer"
                @select-global="onSelectGlobalFromComposer"
                @create-project="handleCreateProjectFromComposer"
              />
              <p v-else>{{ activeProject?.name || '任务 · 无工作目录' }}</p>
              <div v-if="!activeThread?.archived" class="starter-prompts" aria-label="快速开始">
                <button v-for="prompt in starterPrompts" :key="prompt.label" type="button" class="starter-prompt-card"
                  :data-tone="prompt.tone" @click="useStarterPrompt(prompt.label)">
                  <component :is="prompt.icon" :size="20" aria-hidden="true" />
                  <span>{{ prompt.label }}</span>
                </button>
              </div>
            </div>
            <div v-else class="empty-state home-welcome no-task-state">
              <h1>还没有任务</h1>
              <p>新建一个任务以开始使用 SeekClaw</p>
              <button class="secondary-button empty-state-action" @click="newTask(selectedProjectId || undefined)">
                新建任务
              </button>
            </div>
            <div v-if="activeThread && !activeThread.messages.length && !conversationLoading && !conversationLoadError
              && activeManualCompactions.length" ref="conversationContent" class="conversation-content empty-compaction">
              <ConversationCompactionNotice v-for="row in activeManualCompactions" :key="row.id"
                :message="row.message" :detail="row.detail" :pending="row.status === 'running' || row.status === 'cancelling'"
                data-compaction-source="manual" />
            </div>
          </section>

          <footer class="composer-region">
            <button v-if="activeThread?.messages.length && !conversationLoading && !autoFollowConversation"
              type="button" class="icon-button conversation-jump-latest" title="跳到最新消息" aria-label="跳到最新消息"
              @click="jumpToLatest">
              <ArrowDown :size="16" aria-hidden="true" />
            </button>
            <div class="sr-only" role="status">{{ activeQuestion ? '有问题等待回答' : '' }}</div>
            <div v-if="activeThread && (activeThread.recoveryNotice || activeThread.queueHeld || !daemonState.connected)"
              class="turn-recovery composer-frame" role="status">
              <span>{{ !daemonState.connected ? '运行时已断开' : activeThread.recoveryNotice || '待发消息已暂停' }}</span>
              <button v-if="!daemonState.connected" class="icon-button" type="button" :disabled="reconnecting"
                title="重新连接" aria-label="重新连接" @click="reconnectDaemon"><RefreshCw :size="14" /></button>
              <button v-else-if="activeThread.recoveringTurn" class="icon-button" type="button"
                title="刷新执行状态" aria-label="刷新执行状态" @click="recovery.reconcile(activeThread)"><RefreshCw :size="14" /></button>
              <button v-else-if="activeThread.queueHeld && activeThread.queuedMessages?.length" class="icon-button" type="button"
                title="继续发送队列" aria-label="继续发送队列"
                :disabled="acpEnabled || activeThread.archived || activeThread.queuedMessages.some(item => item.pendingSteer)"
                @click="resumeQueuedMessages(activeThread)"><Play :size="14" /></button>
              <button v-else class="icon-button" type="button" title="关闭提示" aria-label="关闭提示"
                @click="activeThread.recoveryNotice = undefined"><X :size="14" /></button>
            </div>
            <InlineApprovalCard
              :approval="activePendingApproval"
              :queue-count="activeThreadApprovals.length"
              :background-pending="backgroundPendingApprovals"
              @decide="resolveToolApproval"
              @switch-thread="selectThread"
            />
            <TransitionGroup
              v-if="activeThread?.queuedMessages?.length"
              name="queue-card"
              tag="div"
              class="pending-message-stack"
              aria-label="等待发送的消息"
            >
              <div v-for="(queued, qIdx) in activeThread.queuedMessages" :key="queued.id" class="pending-message-card">
                <div class="pending-message-main">
                  <CornerDownLeft :size="15" aria-hidden="true" />
                  <img v-if="queued.images.length" class="pending-message-image" :src="queuedImageUrl(queued.images[0])"
                    :alt="queued.images[0]?.name || '图片'">
                  <span class="pending-message-text">{{ queuedMessagePreview(queued) }}</span>
                </div>
                <div v-if="queued.pendingSteer" class="pending-message-actions">
                  <button type="button" class="pending-message-action" :disabled="!daemonState.connected || !steerReceiptsSupported"
                    title="查询引导接收状态" @click="confirmQueuedSteer(activeThread, queued)">
                    <RefreshCw :size="14" /> 待确认
                  </button>
                  <button type="button" class="pending-message-action icon-only"
                    title="移除本地待确认项" aria-label="移除本地待确认项" @click="discardPendingSteer(activeThread, queued)">
                    <Trash2 :size="14" />
                  </button>
                </div>
                <div v-else class="pending-message-actions">
                  <button
                    v-if="(activeThread.queuedMessages?.length ?? 0) > 1"
                    type="button"
                    class="pending-message-action icon-only"
                    :disabled="qIdx === 0"
                    title="上移队列顺序"
                    aria-label="上移等待中的消息"
                    @click="moveQueuedMessage(activeThread, queued.id, -1)"
                  >
                    <ArrowUp :size="13" />
                  </button>
                  <button
                    v-if="(activeThread.queuedMessages?.length ?? 0) > 1"
                    type="button"
                    class="pending-message-action icon-only"
                    :disabled="qIdx === (activeThread.queuedMessages?.length ?? 0) - 1"
                    title="下移队列顺序"
                    aria-label="下移等待中的消息"
                    @click="moveQueuedMessage(activeThread, queued.id, 1)"
                  >
                    <ArrowDown :size="13" />
                  </button>
                  <button
                    type="button"
                    class="pending-message-action icon-only"
                    title="放回输入框编辑"
                    aria-label="编辑等待中的消息"
                    @click="editQueuedMessage(activeThread, queued)"
                  >
                    <Pencil :size="13" />
                  </button>
                  <button type="button" class="pending-message-action"
                    :disabled="acpEnabled || acpSwitching || !activeThread.running || !activeThread.sessionId || !daemonState.connected"
                    title="作为附加指导发送，不打断当前 AI 回合" @click="steerQueuedMessage(activeThread, queued)">
                    <CornerDownLeft :size="14" /> 引导
                  </button>
                  <button type="button" class="pending-message-action icon-only" title="删除等待中的消息"
                    aria-label="删除等待中的消息" @click="removeQueuedMessage(activeThread, queued.id)">
                    <Trash2 :size="14" />
                  </button>
                </div>
              </div>
            </TransitionGroup>

            <ConversationGoal v-if="activeGoal && !acpEnabled" :key="activeGoal.id" :goal="activeGoal" :running="busy"
              :disabled="goalActionPending || conversationLoading || !daemonState.connected || activeThread?.archived
                || Boolean(activeThread?.recoveringTurn) || Boolean(activeThread && approvalModeChanges.has(activeThread.id))"
              @pause="pauseActiveGoal" @resume="resumeActiveGoal" />
            <TaskStepList :steps="fallbackTurnPlan" :running="activeThread?.running"
              :phase="activeThread?.phase" />
            <InlineQuestionCard
              v-if="activeQuestion"
              class="composer-frame"
              :key="activeQuestion.turnId + ':' + activeQuestion.questionId"
              v-model:draft="activeQuestion.draft"
              :request="activeQuestion"
              :submitting="activeQuestion.submitting"
              :submitted="activeQuestion.submitted"
              :error="activeQuestion.error"
              @answer="submitQuestionAnswer(activeQuestion, $event)"
              @cancel="cancelPendingQuestion"
            />
            <Composer ref="composer" :busy="busy" :obscured="Boolean(activeQuestion)"
              :acp="acpEnabled" :acp-send-blocked="acpPreflight || acpSwitching"
              :acp-capabilities="activeAcpCapabilities" :acp-selection="activeAcpSelection"
              :acp-quota-scope="acpQuotaScope" :acp-quota-snapshot="acpQuotaSnapshot"
              :acp-quota-loading="acpQuotaLoading" :acp-quota-error="acpQuotaError" :acp-quota-updated-at="acpQuotaUpdatedAt"
              @change-acp-selection="changeAcpSelection" @refresh-acp-quota="refreshAcpQuota"
              :disabled="acpPreflight || acpSwitching || !activeThread || activeThread.archived || conversationLoading || sessionEdits.has(activeThread.id)"
              :model-change-pending="!acpEnabled && composerModelChangePending"
              :disabled-placeholder="!activeThread ? '请选择或新建一个任务开始对话' : conversationLoading ? '正在加载会话…' : sessionEdits.has(activeThread.id) ? '正在更新对话…' : '恢复任务后可继续对话'"
              :workspace-path="activeThread?.executionWorkspace || activeProject?.path"
              :has-active-session="Boolean(activeThread?.sessionId)"
              :compaction-stop="composerCompactionStop"
              :model="activeModel"
              :models="composerModels" :model-labels="composerModelLabels" :mode="mode" :task-id="activeThread && inputKey(activeThread)"
              :offline="!daemonState.connected"
              :recovering="Boolean(activeThread?.recoveringTurn)"
              :queue-held="activeThread?.queueHeld"
              :approval-pending="Boolean(activeThread && approvalModeChanges.has(activeThread.id))"
              :supports-images="acpEnabled ? activeAcpCapabilities?.supportsImages !== false : activeModelSupportsImages"
              :reasoning-level="activeReasoningLevel" :reasoning-levels="activeModelReasoningLevels"
              :default-reasoning-level="activeDefaultReasoningLevel"
              :network-enabled="activeThread?.networkEnabled ?? true"
              :optimize-prompt="acpEnabled ? undefined : optimizePrompt" @send="sendMessage" @stop="stopComposerWork" @change-model="changeModel"
              @change-mode="changeMode" @change-reasoning-level="changeReasoningLevel"
              @change-network="changeNetwork" @command="handleComposerCommand">
              <template v-if="showComposerProjectSelector" #context>
                <ComposerProjectSelector
                  :mode="showWelcomeProjectSelector ? 'environment' : 'both'"
                  :projects="showWelcomeProjectSelector ? undefined : projects"
                  :active-project="activeProject"
                  :ssh-connections="sshConnections"
                  :active-ssh-id="activeSshConnectionId"
                  :is-global-explicit="isGlobalExplicit"
                  :disabled="activeThread?.archived"
                  @select-project="onSelectProjectFromComposer"
                  @select-global="onSelectGlobalFromComposer"
                  @create-project="handleCreateProjectFromComposer"
                  @select-ssh="onSelectSshFromComposer"
                  @add-ssh="openSshDialogFrom('composer')"
                />
              </template>
            </Composer>
            <p v-if="acpEnabled || acpSwitching" class="composer-caption" role="status">
              {{ acpSwitching ? '正在切换对话后端…' : acpPreflight ? '正在确认发送内容…' : acpNotice || (activeThread && acpHistoryRetry.has(activeThread.id) ? acpHistoryRetryNotice : acpDiscoveryError) || 'Antigravity ACP · 原生审批模式、目标、提示词优化和 /compact 不可用' }}
            </p>
            <p v-else-if="composerCaption" class="composer-caption">{{ composerCaption }}</p>
            <div v-if="composerBranch || composerSessionStats || composerStatusContext || concurrencyScope" class="composer-status-row">
              <span v-if="composerBranch" class="composer-status-group composer-status-branch" :title="`分支 ${composerBranch}`">
                <GitBranch :size="14" :stroke-width="1.65" aria-hidden="true" />
                <span class="sr-only">分支 </span>
                <span class="composer-status-branch-name">{{ composerBranch }}</span>
              </span>
              <span v-if="composerSessionStats" class="composer-status-group composer-status-activity">
                <Gauge :size="14" :stroke-width="1.65" aria-hidden="true" />
                <span>{{ composerSessionStats.activity }}</span>
              </span>
              <span v-if="composerSessionStats?.tokens" class="composer-status-group composer-status-tokens"
                :title="composerSessionStats.tokenDetail">
                <Database :size="14" :stroke-width="1.65" aria-hidden="true" />
                <span aria-hidden="true">{{ composerSessionStats.tokens }}</span>
                <span class="sr-only">{{ composerSessionStats.tokenDetail }}</span>
              </span>
              <SubAgentConcurrencyControl v-if="concurrencyScope && activeThread?.sessionId" :session-id="activeThread.sessionId"
                :scope="concurrencyScope" :ultra="activeReasoningLevel === ReasoningLevel.Ultra" />
              <ContextWindowPopover v-if="composerStatusContext" :acp="acpEnabled" :context="composerStatusContext"
                :context-key="activeThread?.id" :disabled="acpEnabled && (acpPreflight || acpSwitching)" />
            </div>
          </footer>
        </main>

        <Transition name="side-panel">
          <SubAgentConversationPanel
            v-if="activePage === 'main' && activeSubAgent && activeThread?.sessionId"
            :key="sidePanelKey"
            :agent="activeSubAgent"
            :agents="activeThreadSubAgents"
            :parent-emblem-indices="timelineEmblemIndices"
            :session-id="activeThread.sessionId"
            :workspace="activeProject?.path"
            :width="effectiveRightPanelWidth"
            @resize="panelResize.subagent"
            @select-agent="openSubAgent"
            @close="closeConversationSidePanels"
            @open-browser-result="(tool, sessionId) => openBrowserResult(tool, sessionId ?? null)"
            @open-diff="openToolDiff"
            @open-diff-preview="openDiffPreview"
          />
        </Transition>
        <Transition name="side-panel">
          <ConversationBrowserPanel v-if="visibleBrowserState" :key="visibleBrowserState.scope"
            :state="visibleBrowserState" :width="effectiveRightPanelWidth" :expanded="browserOccupiesChat" :approval="activeBrowserApproval"
            :conversation-running="busy" :suspended="Boolean(imagePreview)" @changed="handleBrowserState" @resize="panelResize.browser"
            @toggle-expand="toggleBrowserExpanded" @close="closeConversationBrowser">
            <template #leading>
              <button v-if="browserOccupiesChat && !effectiveSidebarOpen" class="icon-button shell-sidebar-show"
                type="button" title="显示侧栏 (Ctrl+B)" aria-label="显示侧栏" aria-expanded="false" @click="showSidebarFromToolbar">
                <PanelLeft :size="16" :stroke-width="1.7" aria-hidden="true" />
              </button>
              <WorkspaceSearchTrigger v-if="browserOccupiesChat && !effectiveSidebarOpen" :expanded="searchOpen" @open="openGlobalSearch" />
            </template>
          </ConversationBrowserPanel>
          <WorkspaceSidePanel v-else-if="browserPanelOpen && !imagePreview" title="会话浏览器" aria-label="会话浏览器"
            collapse-label="收起会话浏览器面板" :style="{ '--workspace-panel-width': `${effectiveRightPanelWidth}px` }"
            @collapse="closeConversationBrowser">
            <div class="browser-dock-empty"><strong>未打开页面</strong><span>使用工具栏打开浏览器，或让 Agent 打开页面</span></div>
          </WorkspaceSidePanel>
        </Transition>
        <Transition name="side-panel">
          <BrowserResultPanel v-if="activePage === 'main' && browserResult" :key="sidePanelKey"
            :tool="browserResult.tool" :width="effectiveRightPanelWidth" :live-available="Boolean(liveBrowserResult)"
            @resize="panelResize.browser" @close="closeConversationSidePanels" @open-live="openLiveBrowserFromResult" />
        </Transition>
        <Transition name="side-panel">
          <ArtifactPreviewDialog v-if="activePage === 'main' && artifactPreview"
            :key="`${sidePanelKey}:${artifactPreview.sessionId}:${artifactPreview.artifact.id}`" :artifact="artifactPreview.artifact"
            :session-id="artifactPreview.sessionId" :workspace="artifactPreview.workspace" :width="effectiveRightPanelWidth"
            @resize="panelResize.artifact" @close="closeArtifactPreview" />
        </Transition>
        <Transition name="side-panel">
          <FileViewerPanel v-if="activePage === 'main' && filePanel" :key="sidePanelKey"
            :tabs="filePanel.tabs"
            :active-tab-id="filePanel.activeTabId"
            :workspace="activeProject?.path"
            :width="effectiveRightPanelWidth"
            :maximized="filePanelMaximized"
            @update:maximized="filePanelMaximized = $event"
            @resize="panelResize.file"
            @select-tab="selectFileViewerTab"
            @close-tab="closeFileViewerTab"
            @open-path="(href, ws) => openFileInSideViewer(href, ws)"
            @close="closeConversationSidePanels"
          />
        </Transition>
        <Transition name="side-panel">
          <ImagePreviewPanel v-if="activePage === 'main' && imagePreview" ref="imagePreviewPanel" :key="sidePanelKey"
            :src="imagePreview.src" :name="imagePreview.name" :width="effectiveRightPanelWidth"
            @resize="panelResize.image" @close="closeImagePreview" />
        </Transition>
        <Transition name="side-panel">
          <GitWorkspacePanel v-if="activePage === 'main' && gitPanel && (gitPanel.diff || gitPanelProject)" :key="sidePanelKey"
            :open="true" :project="gitPanelProject" :initial-tab="gitPanel.tab" :diff-override="gitPanel.diff"
            :width="effectiveRightPanelWidth" @close="dismissGitPanel" @select-tab="selectGitPanelTab"
            :on-branch-change="refreshActiveBranch" @resize="panelResize.git" @open-terminal="openProjectTerminal" />
        </Transition>
      </div>
    </div>


    <SettingsDialog :open="activePage === 'settings'" :theme="theme"
      :worktrees-enabled="worktreesEnabled" @change-worktrees-enabled="worktreesEnabled = $event"
      :window-material="windowMaterial" :supports-window-material="appInfo.supportsMica && appInfo.runtimeMode !== 'web'"
      :accent-color="accentColor"
      :mono-font-family="monoFontFamily"
      :zoom-factor="zoomFactor"
      :show-session-stats="showSessionStats" :hide-session-stats-toggle="acpEnabled"
      :keep-running="turnRecoverySupported && appInfo.runtimeMode !== 'web' ? keepRunning : undefined"
      @change-keep-running="changeKeepRunning" @factory-reset="resetLocalInputs"
      :acp-status="acpStatus" @acp-changed="applyAcpSettingsStatus"
      :daemon-connected="daemonState.connected"
      :active-section="settingsSection"
      :workspace-path="currentWorkspacePath"
      :projects="projects" :threads="threads" :archive-deletion="archiveDeletion"
      @close="closePage"
      @select-section="settingsSection = $event"
      @select-thread="selectArchivedThread" @restore-task="restoreTask" @delete-task="deleteTask"
      @delete-archived-tasks="deleteArchivedTasks"
      @change-theme="applyTheme"
      @change-window-material="applyWindowMaterial"
      @change-accent-color="applyAccentColor"
      @change-mono-font-family="applyMonoFontFamily"
      @change-zoom-factor="applyZoomFactor"
      @change-show-session-stats="applyShowSessionStats"
      @open-workspace="openWorkspace"
      @runtime-changed="refreshRuntimeState"
      @ssh-changed="loadSshConnections" />
      </div>
    </div>

    <WorkspaceSearchDialog :open="searchOpen" v-model:scope="searchScope" v-model:query="searchQuery" v-model:task-filter="taskSearchFilter"
      :results="searchResults" :can-search-conversation="canSearchConversation" :conversation-loading="conversationLoading"
      :selected-hit-id="selectedSearchHitId" :restore-pending="searchRestorePending" :restore-error="searchRestoreError"
      @close="closeSearch" @closed="finishSearchClose" @select="selectSearchResult" @restore="restoreSearchResult" />

    <AboutDialog :open="aboutOpen" :app-info="appInfo" @close="aboutOpen = false" />


    <TaskSettingsDialog :open="Boolean(taskSettingsThreadId)" :thread="settingsThread" :project="settingsProject"
      :rename-only="taskRenameOnly"
      :worktrees-enabled="worktreesEnabled"
      :worktree-busy="worktreeBusy" :worktree-error="worktreeError" @worktree="manageTaskWorktree"
      @close="taskSettingsThreadId = ''" @save-title="saveTaskTitle"
      @archive="settingsThread && archiveTask(settingsThread)" @restore="settingsThread && restoreTask(settingsThread)" />

    <ProjectPropertiesDialog :open="Boolean(activePropertiesProject)" :project="activePropertiesProject ?? undefined"
      :model="projectPropertiesModel" :saving="projectNameSaving" :save-error="projectNameError"
      :user-profile-path="appInfo.userProfilePath"
      @close="activePropertiesProject = null" @save="saveProjectChanges" />



    <ConfigAnomalyDialog v-if="configAnomaly && configAnomaly.hasAnomaly" :open="true" :detail="configAnomaly.detail"
      :config-file="configAnomaly.configFile" :backup-file="configAnomaly.backupFile" :rebuilding="rebuildingConfig"
      @close="configAnomaly = null" @rebuild="handleRebuildConfig" />

    <EditMessageDialog :open="editMessageDialogOpen" :message="editingUserMessage"
      :modified-files="editMessageModifiedFiles" @close="editMessageDialogOpen = false"
      @confirm="handleEditConfirm" />

    <CreateProjectDialog
      :open="createProjectOpen"
      :ssh-connections="sshConnections"
      :initial-ssh-id="createProjectInitialSshId"
      :ssh-dialog-open="sshDialogOpen && sshDialogSource === 'createProject'"
      @close="createProjectOpen = false"
      @create="handleCreateProjectSubmitted"
      @add-ssh="openSshDialogFrom('createProject')"
    />

    <SshConnectionDialog
      :open="sshDialogOpen"
      @close="sshDialogOpen = false"
      @saved="handleSshSavedFromModal"
    />

    <ServerFilePickerDialog :projects="projects" />

    <BrowserApprovalDialog
      :request="activeBrowserApproval"
      :queue-count="browserApprovalQueue.length"
      @decide="decideBrowserApproval"
    />

    <ConfirmDialog :options="historyReview ? acpHistoryDialog : undefined"
      :confirm-disabled="historyReview && !historyReview.preview" @decide="settleHistoryReview">
      <template v-if="historyReview" #message="{ descriptionId }">
        <AcpHistoryPreview :description-id="descriptionId" :options="historyReview.options"
          :selected="historyReview.selected" :text="historyReview.preview?.text"
          :loading="historyReview.loading" :error="historyReview.error"
          @toggle="toggleHistoryOption" @retry="refreshHistoryReview" />
      </template>
    </ConfirmDialog>
  </div>
</template>

<style scoped>
.sidebar-slide-leave-active :deep([data-search-trigger]) {
  visibility: hidden;
}

.conversation-search-navigation {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 4px;
  flex: none;
  min-width: 0;
  padding: 2px 16px;
  border-bottom: 1px solid var(--border);
  color: var(--text-secondary);
  font-size: 12px;
}

.conversation-search-query {
  margin-inline-end: 6px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.conversation-search-navigation > [role='status'] { white-space: nowrap; }
.conversation-scroll :deep([data-search-current-hit]) {
  outline: 1px solid color-mix(in srgb, var(--accent) 60%, transparent);
  outline-offset: 2px;
  border-radius: var(--radius-control);
}

.browser-dock-empty {
  flex: 1;
  display: grid;
  place-content: center;
  gap: 8px;
  padding: 24px;
  color: var(--text-muted);
  text-align: center;
}

.browser-dock-empty strong {
  color: var(--text);
}

.conversation-scroll:has(> .empty-compaction) {
  display: flex;
  flex-direction: column;
}

.conversation-scroll:has(> .empty-compaction)>.home-welcome {
  flex: 1 0 auto;
  min-height: 0;
}

.conversation-content.empty-compaction {
  flex: none;
  min-height: 0;
  padding-top: 0;
}
</style>
