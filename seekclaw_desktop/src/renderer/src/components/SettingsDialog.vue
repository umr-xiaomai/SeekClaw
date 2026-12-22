<script setup lang="ts">
import type { AcpStatus } from '../../../shared/acp'
import type { WindowMaterial } from '../../../shared/ipc'
import { AntigravitySettings } from '../optional-acp'
import {
  Activity,
  Archive,
  ArrowLeft,
  Blocks,
  Bot,
  CalendarClock,
  Check,
  ChevronRight,
  Copy,
  Eye,
  EyeOff,
  Folder,
  FolderOpen,
  Globe,
  Globe2,
  GripVertical,
  KeyRound,
  Layers,
  LoaderCircle,
  Monitor,
  Moon,
  Palette,
  Pencil,
  PlugZap,
  Plus,
  QrCode,
  RefreshCw,
  RotateCcw,
  Save,
  Search,
  Settings2,
  SlidersHorizontal,
  Sun,
  Trash2,
  Unplug,
  Upload,
  Wifi,
  Wrench,
  X,
  ZoomIn,
  ZoomOut
} from "@lucide/vue"
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { confirmAction } from '../confirmation'
import {
  buildMcpTogglePayload,
  mcpStatusText,
  transportLabel,
  type McpScope,
  type McpServerSummary
} from '../mcp-form'
import { buildProviderUpsertPayload } from '../provider-form'
import McpEditorDialog from './McpEditorDialog.vue'
import type { ModelDetailConfig } from './ModelConfigModal.vue'
import ProviderEditorDialog, { type ProviderFormValue } from './ProviderEditorDialog.vue'
import SelectMenu from './SelectMenu.vue'
import {
  filterMemories,
  groupMemories,
  loadActiveMemoryGroupKey,
  resolveProjectInfo,
  saveActiveMemoryGroupKey,
  type MemoryGroup
} from './memory-groups'
import type { ProjectItem, SettingsSection, SettingsWorkspacePage, ThreadItem } from '../types'
import type { ArchiveDeletion } from '../thread-actions'
import ArchivedTasksDialog from './ArchivedTasksDialog.vue'
import CustomizationPage from './CustomizationPage.vue'
import ScheduledTasksDialog from './ScheduledTasksDialog.vue'
import TwoPaneLayout from './TwoPaneLayout.vue'
import UsageDashboard from './UsageDashboard.vue'
import type {
  UsageDailyAggregate,
  UsageDashboardData,
  UsageDashboardQuery,
  UsageModelAggregate
} from '../../../shared/usage-dashboard'
import type { WebServerConfig, WebServerHost, WebServerStatus } from '@shared/web-server'
import type { SshConnectionInfo, SshTestResult } from '../../../shared/ssh'
import { renderQrData } from '../qr-svg'
import SshConnectionDialog from './SshConnectionDialog.vue'

interface ProviderInfo {
  id: string
  name: string
  kind: 'openai' | 'anthropic'
  baseUrl: string
  modelListUrl?: string
  apiKey?: string
  apiKeyConfigured: boolean
  models: string[]
  modelDetails?: ModelDetailConfig[]
  enabled: boolean
  priority: number
  timeoutSeconds: number
  proxy?: string
  promptCaching: boolean
  isOpenCode?: boolean | null
  headers?: Record<string, string> | null
  active: boolean
}

interface ModelInfo {
  ref: string
  active: boolean
  provider: string
  providerEnabled: boolean
  id: string
  alias?: string
  contextWindow: number
  maxOutput: number
  contextWindowSource?: string
  maxOutputSource?: string
  tags: string[]
  capabilities: Record<string, boolean | string>
}

type McpServerInfo = McpServerSummary

interface SkillInfo {
  name: string
  description?: string
  version?: string
  enabled: boolean
  directory: string
  scope: 'workspace' | 'global'
}

interface LegacyUsageCounts {
  calls: number
  failures: number
  inputTokens: number
  totalInputTokens?: number
  cachedInputTokens?: number
  cacheCreationInputTokens?: number
  outputTokens: number
  totalTokens?: number
  avgLatencyMs: number
}

interface LegacyUsageAggregate extends LegacyUsageCounts {
  provider: string
  model: string
  successRate: number
}

interface LegacyUsageDay extends LegacyUsageCounts {
  date: string
}

interface CrossSessionMemoryInfo {
  id: string
  content: string
  sourceWorkspace?: string | null
  sourceSessionId?: string | null
  createdAt: string
}

const props = defineProps<{
  open: boolean
  page?: 'settings' | 'extensions'
  theme: 'system' | 'light' | 'dark'
  windowMaterial?: WindowMaterial
  supportsWindowMaterial?: boolean
  accentColor?: string
  fontFamily?: string
  monoFontFamily?: string
  zoomFactor?: number
  showSessionStats: boolean
  hideSessionStatsToggle?: boolean
  keepRunning?: boolean
  worktreesEnabled?: boolean
  daemonConnected: boolean
  acpStatus?: AcpStatus
  activeSection: SettingsSection
  workspacePath?: string
  projects: ProjectItem[]
  threads: ThreadItem[]
  archiveDeletion: ArchiveDeletion
}>()

const emit = defineEmits<{
  close: []
  changeTheme: [theme: 'system' | 'light' | 'dark']
  changeWindowMaterial: [material: WindowMaterial]
  changeAccentColor: [color: string]
  changeFontFamily: [font: string]
  changeMonoFontFamily: [font: string]
  changeZoomFactor: [factor: number]
  changeShowSessionStats: [visible: boolean]
  changeKeepRunning: [enabled: boolean]
  changeWorktreesEnabled: [enabled: boolean]
  factoryReset: []
  openWorkspace: []
  selectSection: [section: SettingsSection]
  selectThread: [id: string]
  restoreTask: [thread: ThreadItem]
  deleteTask: [thread: ThreadItem]
  deleteArchivedTasks: []
  runtimeChanged: []
  sshChanged: []
  acpChanged: [status: AcpStatus]
}>()

const localAcpSettings = __SEEKCLAW_ENABLE_ACP__ && Boolean(window.seekclaw.acp)
const activeWindowMaterial = computed<WindowMaterial>(() => props.windowMaterial === 'mica' ? 'mica' : 'acrylic')
const section = computed(() => normalizedSection(props.activeSection))
const workspaceExpanded = ref(true)
const visitedWorkspacePages = ref(new Set<SettingsWorkspacePage>())
const loading = ref(false)
const networkEnabled = ref(true)
const crossSessionMemoryEnabled = ref(false)
const crossSessionMemories = ref<CrossSessionMemoryInfo[]>([])
const failoverEnabled = ref(true)
const deepSeekOptimizationEnabled = ref(false)
const computerUseEnabled = ref(false)
const computerUseDriver = ref('auto')
const worktreesEnabled = ref(props.worktreesEnabled ?? true)

const action = ref('')
const error = ref('')
const notice = ref('')
const providers = ref<ProviderInfo[]>([])
const models = ref<ModelInfo[]>([])
const mcpServers = ref<McpServerInfo[]>([])
const skills = ref<SkillInfo[]>([])
const LEGACY_USAGE_DAYS = 90
const usageDashboard = ref<UsageDashboardData>({ records: [], aggregates: [], days: [], requestCount: 0 })
const usageQuery = ref<UsageDashboardQuery>({})
const loadedUsageQuery = ref<UsageDashboardQuery>({})
const usageFiltersMatch = computed(() =>
  (loadedUsageQuery.value.status ?? 'all') === (usageQuery.value.status ?? 'all') &&
  loadedUsageQuery.value.date === usageQuery.value.date)
// Keep summaries during a query change and show log rows only for the selected page and filters.
const usageRecords = computed(() => {
  const loaded = loadedUsageQuery.value
  const current = usageQuery.value
  const samePage = (loaded.page ?? 1) === (current.page ?? 1) &&
    (loaded.pageSize ?? 50) === (current.pageSize ?? 50)
  return usageFiltersMatch.value && samePage ? usageDashboard.value.records : []
})
const usageRequestCount = computed(() =>
  usageFiltersMatch.value ? usageDashboard.value.requestCount : 0)
const requestLogsAvailable = Boolean(window.seekclaw?.usage?.dashboard)
const usageLoading = ref(false)
const usageError = ref<string>()
const diagnosticsActive = computed(() => props.open && props.page !== 'extensions' && section.value === 'diagnostics')
let usageFetchSequence = 0
const providerEditorOpen = ref(false)
const mcpEditorOpen = ref(false)
const editingMcpServer = ref<McpServerSummary | null>(null)
const mcpDialogError = ref('')
const editingProviderId = ref<string | null>(null)

const providerForm = reactive<ProviderFormValue>({
  id: '', name: '', kind: 'openai', baseUrl: '',
  apiKey: '', models: '', modelDetails: [], enabled: true, priority: 0,
  modelListUrl: '', timeoutSeconds: 120, proxy: '', promptCaching: true,
  isOpenCode: false, headers: {}
})

const activeModel = computed(() => models.value.find((model) => model.active))

const sections: Array<{ id: SettingsSection; label: string; icon: typeof Settings2 }> = [
  { id: 'general', label: '常规', icon: Settings2 },
  { id: 'appearance', label: '外观', icon: Palette },
  { id: 'models', label: '模型与提供商', icon: Bot },
  { id: 'mcp', label: 'MCP', icon: Blocks },
  { id: 'skills', label: '技能', icon: Wrench },
  { id: 'diagnostics', label: '诊断与用量', icon: Activity },
  { id: 'connections', label: '连接', icon: Globe },
  { id: 'remote', label: '局域网访问', icon: Wifi },
  { id: 'advanced', label: '高级设置', icon: SlidersHorizontal }
]

const workspacePages = [
  { id: 'customization', label: '自定义', icon: SlidersHorizontal },
  { id: 'scheduled', label: '计划任务', icon: CalendarClock },
  { id: 'archived', label: '归档任务', icon: Archive }
] as const satisfies ReadonlyArray<{ id: SettingsWorkspacePage; label: string; icon: typeof Settings2 }>
const workspacePage = computed(() => workspacePages.find(item => item.id === section.value)?.id)

// --- SSH Connections State & Logic ---
const sshConnections = ref<SshConnectionInfo[]>([])
const sshEditorOpen = ref(false)
const editingSshConnection = ref<SshConnectionInfo | null>(null)
const testingSshId = ref('')
const sshTestFeedback = reactive<Record<string, SshTestResult>>({})

async function loadConnectionsSection(): Promise<void> {
  const data = await requestJson<{ connections: SshConnectionInfo[] }>('ssh.list')
  sshConnections.value = Array.isArray(data.connections) ? data.connections : []
}

function openAddSshDialog(): void {
  editingSshConnection.value = null
  sshEditorOpen.value = true
}

function openEditSshDialog(conn: SshConnectionInfo): void {
  editingSshConnection.value = conn
  sshEditorOpen.value = true
}

function handleSshEditorSaved(_saved: SshConnectionInfo, allConnections: SshConnectionInfo[]): void {
  sshConnections.value = allConnections
  sshEditorOpen.value = false
  notice.value = '已保存 SSH 连接配置'
  emit('sshChanged')
}

async function testSavedSshConnection(conn: SshConnectionInfo): Promise<void> {
  testingSshId.value = conn.id
  error.value = ''
  try {
    const res = await requestJson<SshTestResult>('ssh.test', { id: conn.id }, 25_000)
    sshTestFeedback[conn.id] = res
    if (res.ok) notice.value = `${conn.name} 连接正常`
    else error.value = res.message
  } catch (reason) {
    fail(reason)
  } finally {
    testingSshId.value = ''
  }
}

async function deleteSshConnection(conn: SshConnectionInfo): Promise<void> {
  if (!(await confirmAction({
    title: '删除 SSH 连接',
    message: `确定删除 SSH 连接「${conn.name || conn.host}」吗？关联的远程项目不会自动删除，但无法再访问远端目录。`,
    confirmLabel: '删除'
  }))) return
  beginAction(`ssh.remove:${conn.id}`)
  try {
    const data = await requestJson<{ connections: SshConnectionInfo[] }>('ssh.remove', { id: conn.id })
    sshConnections.value = Array.isArray(data.connections) ? data.connections : []
    delete sshTestFeedback[conn.id]
    notice.value = '已删除 SSH 连接'
    emit('sshChanged')
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

function sshAuthLabel(conn: SshConnectionInfo): string {
  if (conn.authMode === 'identityFile') return '身份文件'
  if (conn.authMode === 'password') return '密码登录'
  return '无身份验证 / 默认密钥'
}

// --- LAN Web Server State & Logic ---
const webStatus = ref<WebServerStatus | null>(null)
const webEnabled = ref(false)
const webAutoStart = ref(false)
const webHost = ref<WebServerHost>('0.0.0.0')
const webPort = ref(19420)
const webToken = ref('')
const showWebToken = ref(false)
const showWebQr = ref(true)
const copiedWebKey = ref('')

const webDirectUrl = computed(() => {
  if (!webStatus.value) return ''
  return `${webStatus.value.primaryUrl}/?token=${encodeURIComponent(webStatus.value.config.token)}`
})

const webQrData = computed(() => {
  if (!webStatus.value?.running || !webDirectUrl.value) return null
  try {
    return renderQrData(webDirectUrl.value, 2)
  } catch {
    return null
  }
})

function syncWebStatusFields(status: WebServerStatus): void {
  webStatus.value = status
  webEnabled.value = status.running
  webAutoStart.value = status.config.autoStart
  webHost.value = status.config.host
  webPort.value = status.config.port
  webToken.value = status.config.token
}

async function loadRemoteSection(): Promise<void> {
  const status = await window.seekclaw.webServer.status()
  syncWebStatusFields(status)
  if (status.error) {
    error.value = status.error
  }
}

async function applyWebServerPatch(
  patch: Partial<WebServerConfig>,
  successNotice: string,
  actionName: string
): Promise<void> {
  beginAction(actionName)
  try {
    const status = await window.seekclaw.webServer.update(patch)
    syncWebStatusFields(status)
    if (status.error) {
      error.value = status.error
    } else {
      notice.value = successNotice
    }
  } catch (reason) {
    fail(reason)
    await loadRemoteSection().catch(() => undefined)
  } finally {
    endAction()
  }
}

async function toggleWebEnabled(): Promise<void> {
  await applyWebServerPatch(
    { enabled: webEnabled.value },
    webEnabled.value ? '已启动局域网 Web 服务' : '已关闭局域网 Web 服务',
    'webServer.enabled'
  )
}

async function toggleWebAutoStart(): Promise<void> {
  await applyWebServerPatch(
    { autoStart: webAutoStart.value },
    webAutoStart.value ? '已开启随桌面端自动启动' : '已关闭自动启动',
    'webServer.autoStart'
  )
}

async function changeWebHost(host: WebServerHost): Promise<void> {
  webHost.value = host
  await applyWebServerPatch({ host }, '监听范围已更新', 'webServer.host')
}

async function saveWebPort(): Promise<void> {
  await applyWebServerPatch({ port: Number(webPort.value) }, '服务端口已更新', 'webServer.port')
}

async function saveWebToken(): Promise<void> {
  await applyWebServerPatch({ token: webToken.value }, '访问口令已更新（旧设备需重新登录）', 'webServer.token')
}

async function regenerateWebToken(): Promise<void> {
  beginAction('webServer.regenerateToken')
  try {
    const status = await window.seekclaw.webServer.regenerateToken()
    syncWebStatusFields(status)
    notice.value = '已重置访问口令，所有外部设备需重新验证'
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function disconnectWebClients(): Promise<void> {
  beginAction('webServer.disconnectClients')
  try {
    const status = await window.seekclaw.webServer.disconnectClients()
    syncWebStatusFields(status)
    notice.value = '已断开所有已连接的远程设备'
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function copyWebValue(text: string, key: string, message: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(text)
    copiedWebKey.value = key
    notice.value = message
    window.setTimeout(() => {
      if (copiedWebKey.value === key) copiedWebKey.value = ''
    }, 1800)
  } catch {
    error.value = '复制到剪贴板失败'
  }
}


// --- Appearance Section State & Logic ---
const presetColors = [
  { value: 'default', label: '跟随主题', hex: 'var(--text)' },
  { value: '#7c3aed', label: '极光紫', hex: '#7c3aed' },
  { value: '#0284c7', label: '天穹蓝', hex: '#0284c7' },
  { value: '#10b981', label: '翡翠绿', hex: '#10b981' },
  { value: '#f59e0b', label: '暖阳橙', hex: '#f59e0b' },
  { value: '#f43f5e', label: '珊瑚红', hex: '#f43f5e' },
  { value: '#ec4899', label: '霓虹粉', hex: '#ec4899' },
  { value: '#0d9488', label: '皓石青', hex: '#0d9488' },
  { value: '#6366f1', label: '幽晶紫', hex: '#6366f1' }
]

const currentAccentColor = computed(() => props.accentColor || 'default')
const isCustomColor = computed(() => {
  const current = currentAccentColor.value
  return current !== 'default' && !presetColors.some((c) => c.value === current)
})
const customColorHex = ref('')
const defaultAccentSwatch = ref<HTMLElement | null>(null)

watch(currentAccentColor, (color) => {
  if (isCustomColor.value && /^#[\da-f]{6}$/i.test(color)) customColorHex.value = color
}, { immediate: true })

function seedCustomColor(event: FocusEvent): void {
  if (customColorHex.value || !defaultAccentSwatch.value) return
  const neutral = getComputedStyle(defaultAccentSwatch.value).backgroundColor
  const channels = neutral.match(/^rgb\((\d+), (\d+), (\d+)\)$/)?.slice(1)
  if (!channels) return
  // A native color input needs a concrete hex value when its picker opens.
  const input = event.currentTarget as HTMLInputElement
  input.value = `#${channels.map((channel) => Number(channel).toString(16).padStart(2, '0')).join('')}`
}

function selectAccent(color: string): void {
  emit('changeAccentColor', color)
}

function handleCustomColorChange(event: Event): void {
  const val = (event.target as HTMLInputElement).value
  customColorHex.value = val
  emit('changeAccentColor', val)
}

const fontPresets = [
  {
    value: 'default',
    label: '默认：HarmonyOS Sans SC（华为）',
    description: '使用华为提供的内置 HarmonyOS Sans SC，缺字时回退到系统字体',
    font: ''
  },
  { value: 'modern', label: '苹方 / 微软雅黑', description: '现代平滑的中西文无衬线', font: '"PingFang SC", "Microsoft YaHei", sans-serif' },
  { value: 'harmony', label: 'HarmonyOS Sans SC / MiSans', description: '指定字体顺序，缺字时依次回退到 MiSans 和微软雅黑', font: '"HarmonyOS Sans SC", "MiSans", "Microsoft YaHei", sans-serif' },
  { value: 'inter', label: 'Inter / 现代无衬线', description: '流行国际化 UI 字体与中文混排', font: 'Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "PingFang SC", "Microsoft YaHei", sans-serif' },
  { value: 'serif', label: '宋体 / 典雅衬线', description: '古典文雅的书卷衬线字体', font: '"Songti SC", "SimSun", "Noto Serif CJK SC", Georgia, serif' },
  { value: 'custom', label: '自定义字体...', description: '手动指定已安装的字体名称', font: '__custom__' }
]

const monoFontPresets = [
  { value: 'default', label: '默认等宽字体', description: 'Cascadia Code / Consolas', font: '' },
  { value: 'jetbrains', label: 'JetBrains Mono', description: '专为代码阅读优化的等宽字体', font: '"JetBrains Mono", Consolas, monospace' },
  { value: 'fira', label: 'Fira Code', description: '带连字符特性的经典编程字体', font: '"Fira Code", Consolas, monospace' },
  { value: 'cascadia', label: 'Cascadia Code', description: '微软现代化终端与开发字体', font: '"Cascadia Code", Consolas, monospace' },
  { value: 'source', label: 'Source Code Pro', description: 'Adobe 优雅可读的等宽字体', font: '"Source Code Pro", Consolas, monospace' },
  { value: 'consolas', label: 'Consolas', description: '经典 Windows 等宽系统字体', font: 'Consolas, monospace' },
  { value: 'custom', label: '自定义等宽字体...', description: '手动指定已安装的等宽字体名称', font: '__custom__' }
]

const selectedFontKey = ref('default')
const customFontValue = ref('')
const selectedMonoFontKey = ref('default')
const customMonoFontValue = ref('')

function initFontKeys(): void {
  const currentFont = props.fontFamily || ''
  const matched = fontPresets.find((p) => p.value !== 'custom' && p.font === currentFont)
  if (matched) {
    selectedFontKey.value = matched.value
    customFontValue.value = ''
  } else if (currentFont) {
    selectedFontKey.value = 'custom'
    customFontValue.value = currentFont
  } else {
    selectedFontKey.value = 'default'
    customFontValue.value = ''
  }

  const currentMono = props.monoFontFamily || ''
  const matchedMono = monoFontPresets.find((p) => p.value !== 'custom' && p.font === currentMono)
  if (matchedMono) {
    selectedMonoFontKey.value = matchedMono.value
    customMonoFontValue.value = ''
  } else if (currentMono) {
    selectedMonoFontKey.value = 'custom'
    customMonoFontValue.value = currentMono
  } else {
    selectedMonoFontKey.value = 'default'
    customMonoFontValue.value = ''
  }
}

watch(() => props.open, (val) => {
  if (val) initFontKeys()
}, { immediate: true })

watch(() => [props.fontFamily, props.monoFontFamily], () => {
  initFontKeys()
})

function onSelectFontKey(key: string): void {
  selectedFontKey.value = key
  if (key === 'custom') {
    if (customFontValue.value) {
      emit('changeFontFamily', customFontValue.value)
    }
  } else {
    const item = fontPresets.find((p) => p.value === key)
    emit('changeFontFamily', item ? item.font : '')
  }
}

function onCustomFontInput(event: Event): void {
  const val = (event.target as HTMLInputElement).value.trim()
  customFontValue.value = val
  if (selectedFontKey.value === 'custom') {
    emit('changeFontFamily', val)
  }
}

function onSelectMonoFontKey(key: string): void {
  selectedMonoFontKey.value = key
  if (key === 'custom') {
    if (customMonoFontValue.value) {
      emit('changeMonoFontFamily', customMonoFontValue.value)
    }
  } else {
    const item = monoFontPresets.find((p) => p.value === key)
    emit('changeMonoFontFamily', item ? item.font : '')
  }
}

function onCustomMonoFontInput(event: Event): void {
  const val = (event.target as HTMLInputElement).value.trim()
  customMonoFontValue.value = val
  if (selectedMonoFontKey.value === 'custom') {
    emit('changeMonoFontFamily', val)
  }
}

const currentZoom = computed(() => props.zoomFactor ?? 1.0)
const zoomPresets = [0.8, 0.9, 1.0, 1.1, 1.25, 1.5]

function setZoom(factor: number): void {
  emit('changeZoomFactor', factor)
}

function stepZoom(direction: 1 | -1): void {
  const cur = currentZoom.value
  const next = Math.round((cur + direction * 0.05) * 100) / 100
  setZoom(Math.max(0.75, Math.min(1.5, next)))
}

const pageTitle = computed(() => props.page === 'extensions' ? 'MCP 与技能' : '设置')
const sectionTitle = computed(() =>
  section.value === 'mcp' ? 'MCP 服务器'
    : sections.find(item => item.id === section.value)?.label ?? workspacePages.find(item => item.id === section.value)?.label ?? pageTitle.value
)
const visibleSections = computed(() =>
  props.page === 'extensions'
    ? sections.filter((item) => item.id === 'mcp' || item.id === 'skills')
    : sections.filter((item) => item.id !== 'mcp' && item.id !== 'skills'))

async function requestJson<T>(
  method: string,
  params: Record<string, unknown> = {},
  timeoutMs?: number
): Promise<T> {
  const response = await window.seekclaw.daemon.request(method, params, timeoutMs ? { timeoutMs } : undefined)
  return JSON.parse(response.data) as T
}

function beginAction(name: string): void {
  action.value = name
  error.value = ''
  notice.value = ''
}

function endAction(): void {
  action.value = ''
}

function fail(reason: unknown): void {
  error.value = reason instanceof Error ? reason.message : String(reason)
}

function showPath(path: string): void {
  void window.seekclaw.showItemInFolder(path)
}

async function loadCurrentSection(): Promise<void> {
  if (!props.open || workspacePage.value || section.value === 'diagnostics') return
  if (section.value === 'remote') {
    loading.value = true
    error.value = ''
    notice.value = ''
    try {
      await loadRemoteSection()
    } catch (reason) {
      fail(reason)
    } finally {
      loading.value = false
    }
    return
  }
  if (!props.daemonConnected) return
  loading.value = true
  error.value = ''
  notice.value = ''
  try {
    if (section.value === 'general') await loadGeneral()
    if (section.value === 'models') await loadModels()
    if (section.value === 'mcp') mcpServers.value = await requestJson<McpServerInfo[]>('mcp.list')
    if (section.value === 'skills') skills.value = await requestJson<SkillInfo[]>('skill.list')
    if (section.value === 'connections') await loadConnectionsSection()
    if (section.value === 'advanced') await loadAdvanced()
  } catch (reason) {
    fail(reason)
  } finally {
    loading.value = false
  }
}

async function loadGeneral(): Promise<void> {
  const routing = await requestJson<{ failoverEnabled: boolean; deepSeekOptimizationEnabled: boolean }>('routing.get')
  failoverEnabled.value = routing.failoverEnabled
  deepSeekOptimizationEnabled.value = routing.deepSeekOptimizationEnabled
}

async function loadAdvanced(): Promise<void> {
  const [config, memories] = await Promise.all([
    requestJson<{
      networkEnabled: boolean
      crossSessionMemoryEnabled?: boolean
      failoverEnabled: boolean
      deepSeekOptimizationEnabled: boolean
      computerUseEnabled?: boolean
      computerUseDriver?: string
      worktreesEnabled?: boolean
    }>('advanced.get'),
    loadCrossSessionMemories()
  ])
  networkEnabled.value = config.networkEnabled
  crossSessionMemoryEnabled.value = config.crossSessionMemoryEnabled ?? false
  crossSessionMemories.value = memories
  failoverEnabled.value = config.failoverEnabled
  deepSeekOptimizationEnabled.value = config.deepSeekOptimizationEnabled
  computerUseEnabled.value = config.computerUseEnabled ?? false
  computerUseDriver.value = config.computerUseDriver ?? 'auto'
  worktreesEnabled.value = config.worktreesEnabled ?? props.worktreesEnabled ?? true
  emit('changeWorktreesEnabled', worktreesEnabled.value)
}

async function toggleWorktrees(): Promise<void> {
  beginAction('advanced.set:worktrees')
  try {
    const config = await requestJson<{ worktreesEnabled: boolean }>('advanced.set', {
      worktreesEnabled: worktreesEnabled.value
    })
    worktreesEnabled.value = config.worktreesEnabled
    emit('changeWorktreesEnabled', config.worktreesEnabled)
    notice.value = config.worktreesEnabled
      ? '已启用 Git worktree 隔离'
      : '已禁用新建和恢复 Git worktree；已有工作树仍可继续执行和归档'
  } catch (reason) {
    fail(reason)
    try {
      const config = await requestJson<{ worktreesEnabled: boolean }>('advanced.get')
      worktreesEnabled.value = config.worktreesEnabled ?? true
      emit('changeWorktreesEnabled', worktreesEnabled.value)
    } catch { /* keep last known state */ }
  } finally {
    endAction()
  }
}

async function loadCrossSessionMemories(): Promise<CrossSessionMemoryInfo[]> {
  try {
    return await requestJson<CrossSessionMemoryInfo[]>('memory.list')
  } catch {
    // Older daemons without the memory methods must not break the settings page.
    return []
  }
}

async function toggleCrossSessionMemory(): Promise<void> {
  beginAction('advanced.set:memory')
  try {
    const config = await requestJson<{ crossSessionMemoryEnabled: boolean }>('advanced.set', {
      crossSessionMemoryEnabled: crossSessionMemoryEnabled.value
    })
    crossSessionMemoryEnabled.value = config.crossSessionMemoryEnabled
    notice.value = crossSessionMemoryEnabled.value
      ? '已启用跨对话记忆；成功对话后会提炼长期信息，并在后续新对话中自动召回'
      : '已关闭跨对话记忆；已保存的条目仍会保留，可单独删除或清空'
  } catch (reason) {
    fail(reason)
    crossSessionMemoryEnabled.value = !crossSessionMemoryEnabled.value
  } finally {
    endAction()
  }
}

async function removeMemory(id: string): Promise<void> {
  await window.seekclaw.daemon.request('memory.delete', { id })
  crossSessionMemories.value = crossSessionMemories.value.filter(item => item.id !== id)
}

async function deleteCrossSessionMemory(id: string): Promise<void> {
  beginAction(`memory.delete:${id}`)
  try {
    await removeMemory(id)
    notice.value = '已删除该条记忆'
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function clearCrossSessionMemories(): Promise<void> {
  if (!await confirmAction({
    title: '清空跨对话记忆',
    message: `将永久删除已保存的 ${crossSessionMemories.value.length} 条记忆，此操作无法撤销。`,
    confirmLabel: '全部清空',
    danger: true
  })) return

  beginAction('memory.clear')
  try {
    await requestJson<{ deleted: number }>('memory.clear')
    crossSessionMemories.value = []
    notice.value = '已清空全部跨对话记忆'
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

function formatMemoryTime(value: string): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString()
}

const selectedMemoryGroupKey = ref<string>(loadActiveMemoryGroupKey())
const memorySearchQuery = ref<string>('')

const memoryGroups = computed<MemoryGroup[]>(() => {
  return groupMemories(crossSessionMemories.value, props.projects)
})

watch(selectedMemoryGroupKey, (val) => {
  saveActiveMemoryGroupKey(val)
})

function selectMemoryGroup(key: string): void {
  selectedMemoryGroupKey.value = key
}

const selectedGroup = computed<MemoryGroup | undefined>(() => {
  if (selectedMemoryGroupKey.value === '__all__') return undefined
  return memoryGroups.value.find((g) => g.key === selectedMemoryGroupKey.value)
})

const currentGroupTitle = computed<string>(() => {
  if (selectedMemoryGroupKey.value === '__all__') {
    return '全部记忆'
  }
  return selectedGroup.value?.title ?? '全部记忆'
})

const currentGroupPath = computed<string>(() => {
  return selectedGroup.value?.path ?? ''
})

const displayedMemories = computed<CrossSessionMemoryInfo[]>(() => {
  let base: CrossSessionMemoryInfo[]
  if (selectedMemoryGroupKey.value === '__all__' || !selectedGroup.value) {
    base = crossSessionMemories.value
  } else {
    base = selectedGroup.value.items
  }
  return filterMemories(base, memorySearchQuery.value)
})

function resolveMemoryWorkspaceName(workspace?: string | null): string {
  return resolveProjectInfo(workspace, props.projects).name
}

function isGlobalWorkspace(workspace?: string | null): boolean {
  return resolveProjectInfo(workspace, props.projects).isGlobal
}

async function clearGroupMemories(group: MemoryGroup): Promise<void> {
  if (!await confirmAction({
    title: `清空“${group.title}”记忆`,
    message: `将永久删除“${group.title}”分类下的全部 ${group.items.length} 条记忆，此操作无法撤销。`,
    confirmLabel: '清空分类记忆',
    danger: true
  })) return

  beginAction(`memory.clearGroup:${group.key}`)
  try {
    if (group.path) {
      await requestJson<{ deleted: number }>('memory.deleteByWorkspace', { workspace: group.path })
    } else {
      for (const item of group.items) {
        await removeMemory(item.id)
      }
    }
    crossSessionMemories.value = crossSessionMemories.value.filter(
      (item) => !group.items.some((gItem) => gItem.id === item.id)
    )
    notice.value = `已清空“${group.title}”下的全部记忆`
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function toggleComputerUse(): Promise<void> {
  beginAction('advanced.set:computerUse')
  try {
    const config = await requestJson<{
      networkEnabled: boolean
      failoverEnabled: boolean
      deepSeekOptimizationEnabled: boolean
      computerUseEnabled: boolean
      computerUseDriver: string
    }>('advanced.set', {
      networkEnabled: networkEnabled.value,
      failoverEnabled: failoverEnabled.value,
      deepSeekOptimizationEnabled: deepSeekOptimizationEnabled.value,
      computerUseEnabled: computerUseEnabled.value,
      computerUseDriver: computerUseDriver.value
    })
    computerUseEnabled.value = config.computerUseEnabled
    notice.value = computerUseEnabled.value
      ? '已启用电脑操作智能体 (Computer Use)，Agent 获得直接操作桌面能力'
      : '已禁用电脑操作智能体，所有相关驱动与工具已注销并保持零开销'
  } catch (reason) {
    fail(reason)
    try {
      const config = await requestJson<{ computerUseEnabled: boolean }>('advanced.get')
      computerUseEnabled.value = config.computerUseEnabled ?? false
    } catch { /* keep last known state */ }
  } finally {
    endAction()
  }
}

async function toggleNetworkEnabled(): Promise<void> {

  beginAction('advanced.set:network')
  try {
    const config = await requestJson<{
      networkEnabled: boolean
      failoverEnabled: boolean
      deepSeekOptimizationEnabled: boolean
    }>('advanced.set', {
      networkEnabled: networkEnabled.value,
      failoverEnabled: failoverEnabled.value,
      deepSeekOptimizationEnabled: deepSeekOptimizationEnabled.value
    })
    networkEnabled.value = config.networkEnabled
    notice.value = networkEnabled.value
      ? '已开启全局网络访问（所有任务与项目可用网页搜索与抓取）'
      : '已关闭全局网络访问（强制处于离线模式，禁止外网请求）'
  } catch (reason) {
    fail(reason)
    try {
      const config = await requestJson<{ networkEnabled: boolean }>('advanced.get')
      networkEnabled.value = config.networkEnabled
    } catch { /* keep last known state */ }
  } finally {
    endAction()
  }
}

async function factoryReset(): Promise<void> {
  if (!props.daemonConnected) return
  if (!await confirmAction({
    title: '恢复出厂设置',
    message: '将删除全局配置、会话、计划任务、项目记录、用量日志、日志、全局技能与提示词，并重建数据库。项目源码文件不会删除，此操作无法撤销。',
    confirmLabel: '继续',
    danger: true
  })) return
  if (!await confirmAction({
    title: '再次确认恢复出厂设置',
    message: '这是最后一次确认。确认后将清空 SeekClaw 的全部用户数据，并恢复默认设置。',
    confirmLabel: '恢复出厂设置',
    danger: true
  })) return

  beginAction('factory.reset')
  try {
    await requestJson<{ ok: boolean; home: string }>('factory.reset')
    emit('factoryReset')
    emit('runtimeChanged')
    emit('close')
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function toggleFailover(): Promise<void> {
  beginAction('routing.set')
  try {
    const routing = await requestJson<{ failoverEnabled: boolean; deepSeekOptimizationEnabled: boolean }>('routing.set', {
      failoverEnabled: failoverEnabled.value,
      deepSeekOptimizationEnabled: deepSeekOptimizationEnabled.value
    })
    failoverEnabled.value = routing.failoverEnabled
    deepSeekOptimizationEnabled.value = routing.deepSeekOptimizationEnabled
    notice.value = failoverEnabled.value ? '已开启自动切换其他模型' : '已关闭自动切换，失败即停止'
  } catch (reason) {
    fail(reason)
    try {
      const routing = await requestJson<{ failoverEnabled: boolean; deepSeekOptimizationEnabled: boolean }>('routing.get')
      failoverEnabled.value = routing.failoverEnabled
      deepSeekOptimizationEnabled.value = routing.deepSeekOptimizationEnabled
    } catch { /* keep the last known state */ }
  } finally {
    endAction()
  }
}

async function toggleDeepSeekOptimization(): Promise<void> {
  beginAction('routing.set:deepseek')
  try {
    const routing = await requestJson<{ failoverEnabled: boolean; deepSeekOptimizationEnabled: boolean }>('routing.set', {
      failoverEnabled: failoverEnabled.value,
      deepSeekOptimizationEnabled: deepSeekOptimizationEnabled.value
    })
    failoverEnabled.value = routing.failoverEnabled
    deepSeekOptimizationEnabled.value = routing.deepSeekOptimizationEnabled
    notice.value = deepSeekOptimizationEnabled.value
      ? '已开启 DeepSeek 模型优化'
      : '已关闭 DeepSeek 模型优化'
  } catch (reason) {
    fail(reason)
    try {
      const routing = await requestJson<{ failoverEnabled: boolean; deepSeekOptimizationEnabled: boolean }>('routing.get')
      failoverEnabled.value = routing.failoverEnabled
      deepSeekOptimizationEnabled.value = routing.deepSeekOptimizationEnabled
    } catch { /* keep the last known state */ }
  } finally {
    endAction()
  }
}

async function loadModels(): Promise<void> {
  const [providerData, modelData] = await Promise.all([
    requestJson<ProviderInfo[]>('provider.list'),
    requestJson<ModelInfo[]>('model.catalog')
  ])
  providers.value = providerData
  models.value = modelData
}

function normalizeLegacyUsageCounts(item: LegacyUsageCounts) {
  const totalInputTokens = item.totalInputTokens ||
    Math.max(item.inputTokens, (item.totalTokens ?? 0) - item.outputTokens)
  return {
    calls: item.calls,
    failures: item.failures,
    inputTokens: item.inputTokens,
    totalInputTokens,
    cachedInputTokens: item.cachedInputTokens ?? 0,
    cacheCreationInputTokens: item.cacheCreationInputTokens ?? 0,
    outputTokens: item.outputTokens,
    totalTokens: totalInputTokens + item.outputTokens,
    avgLatencyMs: item.avgLatencyMs
  }
}

async function loadLegacyUsageDashboard(): Promise<UsageDashboardData> {
  const params = { days: LEGACY_USAGE_DAYS }
  const [legacyAggregates, legacyDays] = await Promise.all([
    requestJson<LegacyUsageAggregate[]>('usage.get', params),
    requestJson<LegacyUsageDay[]>('usage.timeline', params)
  ])
  const aggregates = legacyAggregates.map((item): UsageModelAggregate => ({
    ...normalizeLegacyUsageCounts(item),
    provider: item.provider,
    model: item.model,
    successRate: item.successRate
  }))
  return {
    records: [],
    aggregates,
    days: legacyDays.map((item): UsageDailyAggregate => ({ ...normalizeLegacyUsageCounts(item), date: item.date })),
    requestCount: aggregates.reduce((total, item) => total + item.calls, 0)
  }
}

async function loadUsageOnly(query = usageQuery.value): Promise<void> {
  if (!diagnosticsActive.value) return
  // Electron contextBridge needs a plain object rather than a Vue proxy.
  const querySnapshot = { ...query }
  const sequence = ++usageFetchSequence
  usageLoading.value = true
  usageError.value = undefined
  try {
    const usageApi = window.seekclaw?.usage
    const data = usageApi?.dashboard ? await usageApi.dashboard(querySnapshot) : await loadLegacyUsageDashboard()
    if (sequence === usageFetchSequence && diagnosticsActive.value) {
      usageDashboard.value = data
      loadedUsageQuery.value = querySnapshot
    }
  } catch (reason) {
    if (sequence === usageFetchSequence && diagnosticsActive.value) {
      usageError.value = reason instanceof Error ? reason.message : String(reason)
    }
  } finally {
    if (sequence === usageFetchSequence && diagnosticsActive.value) usageLoading.value = false
  }
}

function invalidateUsage(): void {
  usageFetchSequence++
  usageLoading.value = false
}

function changeUsageQuery(query: UsageDashboardQuery): void {
  if (!diagnosticsActive.value || !requestLogsAvailable) return
  usageQuery.value = { ...query }
  void loadUsageOnly()
}

function newProvider(): void {
  error.value = ''
  editingProviderId.value = null
  Object.assign(providerForm, {
    id: '', name: '', kind: 'openai', baseUrl: '', apiKey: '',
    models: '', modelDetails: [], enabled: true, priority: 0, modelListUrl: '', timeoutSeconds: 120, proxy: '', promptCaching: true,
    isOpenCode: false, headers: {}
  })
  providerEditorOpen.value = true
}

function editProvider(provider: ProviderInfo): void {
  error.value = ''
  editingProviderId.value = provider.id
  Object.assign(providerForm, {
    id: provider.id,
    name: provider.name === provider.id ? '' : provider.name,
    kind: provider.kind,
    baseUrl: provider.baseUrl,
    modelListUrl: provider.modelListUrl ?? '',
    apiKey: provider.apiKey ?? '',
    models: provider.models.join('\n'),
    modelDetails: provider.modelDetails ? provider.modelDetails.map((m) => ({ ...m })) : [],
    enabled: provider.enabled,
    priority: provider.priority,
    timeoutSeconds: provider.timeoutSeconds,
    proxy: provider.proxy ?? '',
    promptCaching: provider.promptCaching ?? true,
    isOpenCode: provider.isOpenCode ?? false,
    headers: { ...provider.headers }
  })
  providerEditorOpen.value = true
}

async function saveProvider(value: ProviderFormValue): Promise<void> {
  beginAction('provider.save')
  try {
    const parameters = buildProviderUpsertPayload(value, editingProviderId.value)
    await window.seekclaw.daemon.request('provider.upsert', parameters)
    providerEditorOpen.value = false
    await loadModels()
    emit('runtimeChanged')
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function fetchProviderModels(provider: ProviderInfo): Promise<void> {
  beginAction(`provider.models.fetch:${provider.id}`)
  try {
    const ids = await requestJson<string[]>('provider.models.fetch', { id: provider.id })
    notice.value = `${provider.id} 已获取 ${ids.length} 个模型`
    await loadModels()
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function useProvider(provider: ProviderInfo): Promise<void> {
  beginAction(`provider.use:${provider.id}`)
  try {
    await window.seekclaw.daemon.request('provider.use', { id: provider.id })
    await loadModels()
    emit('runtimeChanged')
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function testProvider(provider: ProviderInfo): Promise<void> {
  beginAction(`provider.test:${provider.id}`)
  try {
    const [result] = await requestJson<Array<{ online: boolean; latencyMs: number; detail: string }>>('provider.test', { id: provider.id })
    const message = result
      ? `${provider.id}: ${result.online ? '在线' : '离线'} · ${Math.round(result.latencyMs)} ms · ${result.detail}`
      : '模型提供商测试没有返回结果'
    if (result?.online) notice.value = message
    else error.value = message
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function removeProvider(provider: ProviderInfo): Promise<void> {
  if (!await confirmAction({
    title: '删除模型提供商', message: `删除模型提供商 “${provider.id}”？`, confirmLabel: '删除', danger: true
  })) return
  beginAction('provider.remove')
  try {
    await window.seekclaw.daemon.request('provider.remove', { id: provider.id })
    await loadModels()
    emit('runtimeChanged')
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

// Saving or toggling an MCP server reconnects every enabled server, so allow
// headroom for slow servers while still guaranteeing the UI never waits forever.
const MCP_ADMIN_TIMEOUT_MS = 120_000

/** Rows whose toggle request is still in flight; the switch shows progress at once. */
const pendingMcpToggles = ref<string[]>([])

function mcpServerKey(server: { scope: string; name: string }): string {
  return `${server.scope}:${server.name}`
}

function mcpServerPending(server: { scope: string; name: string; connecting?: boolean }): boolean {
  return server.connecting === true || pendingMcpToggles.value.includes(mcpServerKey(server))
}

function newMcpServer(): void {
  editingMcpServer.value = null
  mcpDialogError.value = ''
  mcpEditorOpen.value = true
}

function editMcpServer(server: McpServerInfo): void {
  editingMcpServer.value = server
  mcpDialogError.value = ''
  mcpEditorOpen.value = true
}

function closeMcpEditor(): void {
  mcpEditorOpen.value = false
  editingMcpServer.value = null
  mcpDialogError.value = ''
}

async function saveMcpServer(payload: { name: string; scope: McpScope; server: Record<string, unknown> }): Promise<void> {
  beginAction('mcp.save')
  mcpDialogError.value = ''
  try {
    mcpServers.value = await requestJson<McpServerInfo[]>('mcp.upsert', payload, MCP_ADMIN_TIMEOUT_MS)
    closeMcpEditor()
    notice.value = 'MCP 配置已保存并重载'
  } catch (reason) {
    mcpDialogError.value = reason instanceof Error ? reason.message : String(reason)
  } finally {
    endAction()
  }
}

async function toggleMcp(server: McpServerInfo): Promise<void> {
  const key = mcpServerKey(server)
  beginAction(`mcp.toggle:${server.name}`)
  pendingMcpToggles.value = [...pendingMcpToggles.value, key]
  try {
    mcpServers.value = await requestJson<McpServerInfo[]>('mcp.upsert', {
      name: server.name,
      scope: server.scope,
      server: buildMcpTogglePayload(server)
    }, MCP_ADMIN_TIMEOUT_MS)
  } catch (reason) {
    fail(reason)
  } finally {
    pendingMcpToggles.value = pendingMcpToggles.value.filter((entry) => entry !== key)
    endAction()
  }
}

async function removeMcp(server: McpServerInfo): Promise<void> {
  if (!await confirmAction({
    title: '删除 MCP 服务器', message: `删除 MCP 服务器 “${server.name}”？`, confirmLabel: '删除', danger: true
  })) return
  beginAction('mcp.remove')
  try {
    mcpServers.value = await requestJson<McpServerInfo[]>(
      'mcp.remove', { name: server.name, scope: server.scope }, MCP_ADMIN_TIMEOUT_MS)
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function reloadMcp(): Promise<void> {
  beginAction('mcp.reload')
  try {
    mcpServers.value = await requestJson<McpServerInfo[]>('mcp.reload', {}, MCP_ADMIN_TIMEOUT_MS)
    notice.value = mcpServers.value.some((server) => server.connecting) ? 'MCP 正在重新加载…' : 'MCP 已重新加载'
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function toggleSkill(skill: SkillInfo): Promise<void> {
  beginAction(`skill.toggle:${skill.name}`)
  try {
    skills.value = await requestJson<SkillInfo[]>('skill.toggle', { name: skill.name, enabled: !skill.enabled })
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

async function importSkills(): Promise<void> {
  if (!props.daemonConnected) return
  const selection = await window.seekclaw.selectSkillFiles()
  if (selection.paths.length === 0) return

  beginAction('skill.import')
  try {
    for (const path of selection.paths)
      skills.value = await requestJson<SkillInfo[]>('skill.import', { path })
    notice.value = `已导入 ${selection.paths.length} 个全局技能`
  } catch (reason) {
    fail(reason)
  } finally {
    endAction()
  }
}

function normalizedSection(value?: SettingsSection): SettingsSection {
  if (props.page === 'extensions') return value === 'skills' ? 'skills' : 'mcp'
  if (value === 'mcp' || value === 'skills') return 'general'
  return value ?? 'general'
}

watch([() => props.open, section], ([open]) => {
  if (!open) {
    visitedWorkspacePages.value.clear()
    return
  }
  if (workspacePage.value) {
    workspaceExpanded.value = true
    visitedWorkspacePages.value.add(workspacePage.value)
    return
  }
  void loadCurrentSection()
}, { immediate: true })
watch([diagnosticsActive, () => props.daemonConnected], ([active, connected], [wasActive]) => {
  if (!active || (wasActive && !connected)) {
    invalidateUsage()
    return
  }
  if (!wasActive) {
    error.value = ''
    notice.value = ''
  }
  void loadUsageOnly()
}, { immediate: true })

/**
 * Enabling a server returns immediately and connects in the background, so the
 * runtime broadcasts `mcp.updated` once the real status is known.
 */
async function refreshMcpServers(): Promise<void> {
  if (!props.open || section.value !== 'mcp') return
  if (action.value.startsWith('mcp.')) return // never clobber an in-flight mutation
  try {
    mcpServers.value = await requestJson<McpServerInfo[]>('mcp.list')
    if (notice.value === 'MCP 正在重新加载…' && !mcpServers.value.some((server) => server.connecting)) {
      notice.value = 'MCP 已重新加载'
    }
  } catch {
    // Transient failure: the list keeps its previous content.
  }
}

let unsubscribeMcpEvents: (() => void) | null = null
let unsubscribeWebServerStatus: (() => void) | null = null

onMounted(() => {
  unsubscribeMcpEvents = window.seekclaw.daemon.onEvent((message) => {
    if (message.event !== 'mcp.updated') return
    void refreshMcpServers()
  })
  unsubscribeWebServerStatus = window.seekclaw.webServer.onStatus((status) => {
    syncWebStatusFields(status)
  })
})

onBeforeUnmount(() => {
  invalidateUsage()
  unsubscribeMcpEvents?.()
  unsubscribeMcpEvents = null
  unsubscribeWebServerStatus?.()
  unsubscribeWebServerStatus = null
})
</script>

<template>
  <div v-if="open" class="settings-dialog settings-workbench embedded-page workspace-destination" role="region" :aria-label="pageTitle">
    <TwoPaneLayout
      storage-key="seekclaw-settings-sidebar-width"
      :default-width="275"
      :min-width="200"
      :max-width="480"
      :can-collapse="false"
      :aria-label="pageTitle"
    >
      <template #back>
        <div class="settings-nav-header workspace-page-back-control">
          <button class="page-back-button" type="button" title="返回应用" @click="emit('close')">
            <ArrowLeft :size="16" />
            <span>返回应用</span>
          </button>
        </div>
      </template>

      <template #sidebar>
        <nav class="settings-nav" aria-label="页面导航">
          <div class="settings-nav-group-title">
            {{ pageTitle }}
          </div>

          <div class="settings-nav-list">
            <button v-for="item in visibleSections" :key="item.id" class="settings-nav-item"
              :class="{ active: section === item.id }" :title="item.label" :aria-label="item.label"
              :aria-current="section === item.id ? 'page' : undefined" @click="emit('selectSection', item.id)">
              <component :is="item.icon" :size="17" />
              <span>{{ item.label }}</span>
            </button>
            <template v-if="page !== 'extensions'">
              <button class="settings-nav-item settings-workspace-toggle" type="button" aria-controls="settings-workspace-pages"
                :aria-expanded="workspaceExpanded" @click="workspaceExpanded = !workspaceExpanded">
                <Folder :size="17" aria-hidden="true" />
                <span>工作区</span>
                <ChevronRight class="settings-workspace-chevron" :size="14" aria-hidden="true" />
              </button>
              <div v-show="workspaceExpanded" id="settings-workspace-pages" class="settings-workspace-pages">
                <button v-for="item in workspacePages" :key="item.id" class="settings-nav-item" type="button"
                  :class="{ active: section === item.id }" :aria-current="section === item.id ? 'page' : undefined"
                  @click="emit('selectSection', item.id)">
                  <component :is="item.icon" :size="17" aria-hidden="true" />
                  <span>{{ item.label }}</span>
                </button>
              </div>
            </template>
          </div>
        </nav>
      </template>

      <template #heading>
        <h3 class="workspace-page-title">{{ sectionTitle }}</h3>
      </template>

      <div class="settings-main">
      <div v-show="workspacePage" class="settings-workspace-content">
        <CustomizationPage v-if="visitedWorkspacePages.has('customization')" v-show="workspacePage === 'customization'"
          :open="true" embedded :active="workspacePage === 'customization'" :daemon-connected="daemonConnected" :workspace-path="workspacePath" />
        <ScheduledTasksDialog v-if="visitedWorkspacePages.has('scheduled')" v-show="workspacePage === 'scheduled'"
          :open="true" embedded :active="workspacePage === 'scheduled'" :projects="projects" :threads="threads"
          :worktrees-enabled="worktreesEnabled"
          @close="emit('close')" />
        <ArchivedTasksDialog v-if="visitedWorkspacePages.has('archived')" v-show="workspacePage === 'archived'"
          :open="true" embedded :active="workspacePage === 'archived'" :projects="projects" :threads="threads"
          :archive-deletion="archiveDeletion"
          @close="emit('close')" @select-thread="emit('selectThread', $event)" @restore-task="emit('restoreTask', $event)"
          @delete-task="emit('deleteTask', $event)" @delete-all="emit('deleteArchivedTasks')" />
      </div>
      <div v-if="!workspacePage" class="settings-content">
        <div v-if="loading" class="settings-loading">
          <LoaderCircle class="spin" :size="20" /> 正在加载
        </div>

        <template v-else-if="section === 'general'">
          <section v-if="keepRunning !== undefined && !hideSessionStatsToggle" class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>断线后继续执行</strong>
                <small>仅限本机原生会话。运行时退出后任务结束，断线期间需要确认的操作会被拒绝。</small>
              </span>
              <input class="sr-only" type="checkbox" aria-label="断线后继续执行" :checked="keepRunning"
                @change="emit('changeKeepRunning', ($event.target as HTMLInputElement).checked)" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>
          <section class="settings-group">
            <div class="settings-row">
              <div><strong>外观</strong><small>界面主题</small></div>
              <div class="segmented-control">
                <button type="button" :class="{ active: theme === 'system' }" :aria-pressed="theme === 'system'" aria-label="跟随系统" title="跟随系统" @click="emit('changeTheme', 'system')">
                  <Monitor :size="16" />
                </button>
                <button type="button" :class="{ active: theme === 'light' }" :aria-pressed="theme === 'light'" aria-label="浅色" title="浅色" @click="emit('changeTheme', 'light')">
                  <Sun :size="16" />
                </button>
                <button type="button" :class="{ active: theme === 'dark' }" :aria-pressed="theme === 'dark'" aria-label="深色" title="深色" @click="emit('changeTheme', 'dark')">
                  <Moon :size="16" />
                </button>
              </div>
            </div>
          </section>

          <section class="settings-group">
            <div class="settings-row">
              <div>
                <strong>恢复出厂设置</strong>
                <small>清空全局配置、会话数据并重建数据库；不会删除项目源码文件</small>
              </div>
              <button class="danger-button" :disabled="action === 'factory.reset'" @click="factoryReset">
                <LoaderCircle v-if="action === 'factory.reset'" class="spin" :size="15" />
                <RotateCcw v-else :size="15" /> 恢复出厂设置
              </button>
            </div>
          </section>
        </template>

        <template v-else-if="section === 'appearance'">
          <div class="settings-section-heading">
            <p>定制界面主题模式、主题色彩、字体与显示缩放</p>
          </div>

          <!-- 界面主题 -->
          <section class="settings-group">
            <div class="settings-row">
              <div>
                <strong>界面主题</strong>
                <small>选择界面的明暗显示风格，可跟随系统自动切换</small>
              </div>
              <div class="theme-mode-segmented">
                <button
                  type="button"
                  class="theme-mode-pill"
                  :class="{ active: theme === 'system' }"
                  :aria-pressed="theme === 'system'"
                  title="跟随系统设置"
                  @click="emit('changeTheme', 'system')"
                >
                  <Monitor :size="15" />
                  <span>跟随系统</span>
                </button>
                <button
                  type="button"
                  class="theme-mode-pill"
                  :class="{ active: theme === 'light' }"
                  :aria-pressed="theme === 'light'"
                  title="浅色模式"
                  @click="emit('changeTheme', 'light')"
                >
                  <Sun :size="15" />
                  <span>浅色</span>
                </button>
                <button
                  type="button"
                  class="theme-mode-pill"
                  :class="{ active: theme === 'dark' }"
                  :aria-pressed="theme === 'dark'"
                  title="深色模式"
                  @click="emit('changeTheme', 'dark')"
                >
                  <Moon :size="15" />
                  <span>深色</span>
                </button>
              </div>
            </div>
          </section>

          <section v-if="supportsWindowMaterial" class="settings-group">
            <div class="settings-row">
              <div>
                <strong>窗口材质</strong>
                <small>亚克力更清晰，云母更克制；材质应用于所有左侧导航栏</small>
              </div>
              <div class="theme-mode-segmented">
                <button
                  type="button"
                  class="theme-mode-pill"
                  :class="{ active: activeWindowMaterial === 'acrylic' }"
                  :aria-pressed="activeWindowMaterial === 'acrylic'"
                  title="亚克力材质"
                  @click="emit('changeWindowMaterial', 'acrylic')"
                >
                  <Layers :size="15" />
                  <span>亚克力</span>
                </button>
                <button
                  type="button"
                  class="theme-mode-pill"
                  :class="{ active: activeWindowMaterial === 'mica' }"
                  :aria-pressed="activeWindowMaterial === 'mica'"
                  title="云母材质"
                  @click="emit('changeWindowMaterial', 'mica')"
                >
                  <Palette :size="15" />
                  <span>云母</span>
                </button>
              </div>
            </div>
          </section>

          <!-- 主题色 -->
          <section class="settings-group">
            <div class="settings-row">
              <div>
                <strong>主题色</strong>
                <small>自定义按钮、高亮选中态、滑块与重点边框的强调色彩</small>
              </div>
              <div class="theme-accent-palette-wrapper">
                <div class="theme-accent-swatches">
                  <button
                    v-for="color in presetColors"
                    :key="color.value"
                    type="button"
                    class="accent-swatch"
                    :class="{ active: currentAccentColor === color.value }"
                    :aria-pressed="currentAccentColor === color.value"
                    :title="color.label"
                    @click="selectAccent(color.value)"
                  >
                    <span
                      :ref="(element) => { if (color.value === 'default') defaultAccentSwatch = element as HTMLElement | null }"
                      class="accent-swatch-circle"
                      :style="{ backgroundColor: color.hex }"
                    />
                    <span class="accent-swatch-name">{{ color.label }}</span>
                    <Check v-if="currentAccentColor === color.value" :size="12" class="accent-check" />
                  </button>
                </div>

                <div class="theme-accent-custom-row">
                  <label class="custom-color-picker-chip" :class="{ active: isCustomColor }" title="选取任意自定义颜色">
                    <input
                      type="color"
                      class="native-color-picker-input"
                      :value="customColorHex || '#000000'"
                      aria-label="自定义主题色"
                      @focus="seedCustomColor"
                      @input="handleCustomColorChange"
                    />
                    <span class="custom-color-swatch-preview" :style="{ backgroundColor: customColorHex || 'var(--text)' }" />
                    <span>{{ isCustomColor ? customColorHex.toUpperCase() : '自定义颜色' }}</span>
                  </label>

                  <button
                    v-if="currentAccentColor !== 'default'"
                    type="button"
                    class="secondary-button compact-reset-btn"
                    title="恢复随主题变化的强调色"
                    @click="selectAccent('default')"
                  >
                    <RotateCcw :size="13" /> 恢复默认颜色
                  </button>
                </div>
              </div>
            </div>
          </section>

          <!-- 字体设置 -->
          <section class="settings-group">
            <div class="settings-row">
              <div>
                <strong>界面字体</strong>
                <small>SeekClaw 默认使用华为提供的 HarmonyOS Sans SC。Copyright 2021 Huawei Device Co., Ltd.</small>
              </div>
              <div class="font-setting-control">
                <SelectMenu
                  :model-value="selectedFontKey"
                  class="settings-select font-select"
                  :options="fontPresets.map(p => ({ value: p.value, label: p.label, description: p.description }))"
                  label="界面字体"
                  :menu-min-width="260"
                  @update:model-value="onSelectFontKey"
                />
                <input
                  v-if="selectedFontKey === 'custom'"
                  type="text"
                  class="custom-font-input"
                  placeholder="例如: 'LXGW WenKai', Inter, sans-serif"
                  :value="customFontValue"
                  @input="onCustomFontInput"
                />
              </div>
            </div>

            <!-- 界面字体预览条 -->
            <div class="font-preview-card" :style="{ fontFamily: props.fontFamily || 'inherit' }">
              <span class="font-preview-label">界面字体效果预览：</span>
              <span class="font-preview-text">Seeking clarity in code and thoughts. 探索无界，灵动高效。</span>
            </div>

            <div class="settings-row">
              <div>
                <strong>代码与等宽字体</strong>
                <small>调整代码块、Diff 对比面板、行号与终端所采用的等宽字体</small>
              </div>
              <div class="font-setting-control">
                <SelectMenu
                  :model-value="selectedMonoFontKey"
                  class="settings-select font-select"
                  :options="monoFontPresets.map(p => ({ value: p.value, label: p.label, description: p.description }))"
                  label="代码字体"
                  :menu-min-width="260"
                  @update:model-value="onSelectMonoFontKey"
                />
                <input
                  v-if="selectedMonoFontKey === 'custom'"
                  type="text"
                  class="custom-font-input mono-input"
                  placeholder="例如: 'JetBrains Mono', 'Fira Code', monospace"
                  :value="customMonoFontValue"
                  @input="onCustomMonoFontInput"
                />
              </div>
            </div>

            <!-- 代码字体预览条 -->
            <div class="font-preview-card mono-card" :style="{ fontFamily: props.monoFontFamily || 'var(--font-mono)' }">
              <span class="font-preview-label">代码字体效果预览：</span>
              <span class="font-preview-text">const isReady = status === &quot;active&quot; &amp;&amp; count &gt;= 42; // -&gt; != ==</span>
            </div>
          </section>

          <!-- 缩放设置 -->
          <section class="settings-group">
            <div class="settings-row">
              <div>
                <strong>界面缩放</strong>
                <small>整体放大或缩小应用界面尺寸（当前比例：{{ Math.round(currentZoom * 100) }}%）</small>
              </div>
              <div class="zoom-controls-wrapper">
                <div class="zoom-preset-chips">
                  <button
                    v-for="preset in zoomPresets"
                    :key="preset"
                    type="button"
                    class="filter-chip zoom-chip"
                    :class="{ active: Math.round(currentZoom * 100) === Math.round(preset * 100) }"
                    @click="setZoom(preset)"
                  >
                    {{ Math.round(preset * 100) }}%
                  </button>
                </div>

                <div class="zoom-slider-row">
                  <button
                    type="button"
                    class="icon-button-subtle"
                    title="缩小 5%"
                    :disabled="currentZoom <= 0.75"
                    @click="stepZoom(-1)"
                  >
                    <ZoomOut :size="15" />
                  </button>

                  <input
                    type="range"
                    class="zoom-range-slider"
                    min="75"
                    max="150"
                    step="5"
                    :value="Math.round(currentZoom * 100)"
                    @input="setZoom(Number(($event.target as HTMLInputElement).value) / 100)"
                  />

                  <button
                    type="button"
                    class="icon-button-subtle"
                    title="放大 5%"
                    :disabled="currentZoom >= 1.5"
                    @click="stepZoom(1)"
                  >
                    <ZoomIn :size="15" />
                  </button>

                  <span class="zoom-badge-pill">{{ Math.round(currentZoom * 100) }}%</span>

                  <button
                    v-if="Math.round(currentZoom * 100) !== 100"
                    type="button"
                    class="secondary-button compact-reset-btn"
                    title="恢复 100% 默认缩放"
                    @click="setZoom(1.0)"
                  >
                    <RotateCcw :size="13" /> 重置
                  </button>
                </div>
              </div>
            </div>
          </section>

          <section v-if="!hideSessionStatsToggle" class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>显示会话统计</strong>
                <small>在输入框下方显示轮次、步数、生成速度、token 总量和缓存命中率，悬停可查看详细用量</small>
              </span>
              <input class="sr-only" type="checkbox" aria-label="显示会话统计"
                :checked="showSessionStats"
                @change="emit('changeShowSessionStats', ($event.target as HTMLInputElement).checked)" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>
        </template>

        <template v-else-if="section === 'models'">
          <div class="settings-section-heading">
            <p>{{ activeModel?.ref || '未选择模型' }}</p>
            <button class="secondary-button" @click="newProvider">
              <Plus :size="15" /> 模型提供商
            </button>
          </div>

          <section class="provider-switch-list" aria-label="提供商列表">
            <div v-if="providers.length === 0" class="empty-settings">尚未配置提供商</div>
            <div v-for="provider in providers" :key="provider.id" class="provider-switch-card"
              :class="{ active: provider.active, disabled: !provider.enabled }"
              @click="!provider.active && useProvider(provider)">
              <div class="provider-card-left">
                <GripVertical class="provider-drag-handle" :size="15" />
                <div class="provider-card-content">
                  <div class="provider-card-header">
                    <strong class="provider-card-title">{{ provider.name }}</strong>
                    <span v-if="provider.active" class="inline-badge active-provider-badge">活动</span>
                    <span v-if="!provider.enabled" class="inline-badge disabled-provider-badge">已禁用</span>
                  </div>
                  <div class="provider-card-sub">
                    <span class="provider-url" :title="provider.baseUrl">{{ provider.baseUrl }}</span>
                    <span class="provider-bullet">·</span>
                    <span class="provider-meta-tag">{{ provider.models.length }} 个模型</span>
                    <span class="provider-bullet">·</span>
                    <span class="provider-meta-tag">{{ provider.kind === 'anthropic' ? 'Anthropic' : 'OpenAI' }}</span>
                  </div>
                </div>
              </div>

              <div class="provider-card-actions" @click.stop>
                <span class="key-indicator" :title="provider.apiKeyConfigured ? '已配置 API Key' : '未配置 API Key'">
                  <KeyRound :size="15" :class="provider.apiKeyConfigured ? 'key-set' : 'key-missing'" />
                </span>
                <button class="secondary-button compact-button" :disabled="action === `provider.test:${provider.id}`"
                  @click="testProvider(provider)">
                  <LoaderCircle v-if="action === `provider.test:${provider.id}`" class="spin" :size="13" />
                  <template v-else>测试</template>
                </button>
                <button class="secondary-button compact-button"
                  :disabled="action === `provider.models.fetch:${provider.id}`" @click="fetchProviderModels(provider)">
                  <RefreshCw :size="13" :class="{ spin: action === `provider.models.fetch:${provider.id}` }" /> 获取模型
                </button>
                <button v-if="!provider.active" class="secondary-button compact-button primary-action"
                  @click="useProvider(provider)">使用</button>
                <button class="icon-button compact" title="编辑提供商与模型" @click="editProvider(provider)">
                  <Settings2 :size="15" />
                </button>
                <button class="icon-button compact danger-icon" title="删除提供商" @click="removeProvider(provider)">
                  <Trash2 :size="15" />
                </button>
              </div>
            </div>
          </section>
        </template>

        <template v-else-if="section === 'mcp'">
          <div class="settings-section-heading">
            <p>{{mcpServers.filter((server) => server.connected).length}} / {{ mcpServers.length }} 已连接 · {{
              mcpServers.reduce((sum, server) => sum + server.toolCount, 0)}} 个工具</p>
            <div class="row-actions">
              <button class="icon-button" title="重新加载" :disabled="action === 'mcp.reload'" @click="reloadMcp">
                <RefreshCw :class="{ spin: action === 'mcp.reload' }" :size="17" />
              </button>
              <button class="secondary-button" @click="newMcpServer">
                <Plus :size="15" /> 服务器
              </button>
            </div>
          </div>

          <section class="settings-list">
            <div v-if="mcpServers.length === 0" class="empty-settings">尚未配置 MCP 服务器</div>
            <div v-for="server in mcpServers" :key="`${server.scope}:${server.name}`" class="settings-list-row">
              <span class="status-dot" :class="{ online: server.connected }" />
              <div class="list-main">
                <div><strong>{{ server.name }}</strong><span class="inline-badge">{{ server.scope === 'workspace' ?
                  '工作区' : '全局' }}</span></div>
                <small :title="server.error">{{ mcpStatusText(server) }} · {{ transportLabel(server.transport)
                }}</small>
              </div>
              <button class="switch-control" :class="{ active: server.enabled, pending: mcpServerPending(server) }"
                :disabled="mcpServerPending(server)"
                :aria-label="mcpServerPending(server) ? '正在连接' : (server.enabled ? '禁用' : '启用')"
                @click="toggleMcp(server)">
                <LoaderCircle v-if="mcpServerPending(server)" class="spin" :size="12" /><span v-else />
              </button>
              <button class="icon-button compact" title="编辑" @click="editMcpServer(server)">
                <Settings2 :size="15" />
              </button>
              <button class="icon-button compact danger-icon" title="删除" @click="removeMcp(server)">
                <Trash2 :size="15" />
              </button>
            </div>
          </section>

          <McpEditorDialog :open="mcpEditorOpen" :server="editingMcpServer" :saving="action === 'mcp.save'"
            :workspace-path="workspacePath"
            :error="mcpDialogError" @close="closeMcpEditor" @save="saveMcpServer" />
        </template>

        <template v-else-if="section === 'skills'">
          <div class="settings-section-heading">
            <p>{{skills.filter((skill) => skill.enabled).length}} 已启用</p>
            <div class="row-actions">
              <button class="icon-button" title="刷新" @click="loadCurrentSection">
                <RefreshCw :size="17" />
              </button>
              <button class="secondary-button" :disabled="action === 'skill.import'" @click="importSkills">
                <LoaderCircle v-if="action === 'skill.import'" class="spin" :size="15" />
                <Upload v-else :size="15" /><span>导入技能</span>
              </button>
            </div>
          </div>
          <section class="settings-list">
            <div v-if="skills.length === 0" class="empty-settings">尚未发现技能，可导入 .md 或 .zip 文件</div>
            <div v-for="skill in skills" :key="skill.name" class="settings-list-row skill-row">
              <Wrench :size="17" />
              <div class="list-main">
                <div><strong>{{ skill.name }}</strong><span class="inline-badge">{{ skill.scope === 'workspace' ? '工作区'
                  : '全局' }}</span><span v-if="skill.version" class="version-text">v{{ skill.version }}</span></div>
                <small>{{ skill.description || skill.directory }}</small>
              </div>
              <button class="icon-button compact" title="打开位置" @click="showPath(skill.directory)">
                <FolderOpen :size="15" />
              </button>
              <button class="switch-control" :class="{ active: skill.enabled }"
                :aria-label="skill.enabled ? '禁用' : '启用'" @click="toggleSkill(skill)"><span /></button>
            </div>
          </section>
        </template>

        <template v-else-if="section === 'diagnostics'">
          <UsageDashboard
            :records="usageRecords"
            :aggregates="usageDashboard.aggregates"
            :days="usageDashboard.days"
            :request-count="usageRequestCount"
            :query="usageQuery"
            :request-logs-available="requestLogsAvailable"
            :loading="usageLoading"
            :error="usageError"
            @change-query="changeUsageQuery"
          />
          <div v-if="!requestLogsAvailable" class="settings-section-heading">
            <p>用量汇总仅覆盖最近 {{ LEGACY_USAGE_DAYS }} 天。</p>
          </div>
        </template>

        <template v-else-if="section === 'connections'">
          <AntigravitySettings v-if="localAcpSettings && AntigravitySettings" :status="acpStatus" :connected="daemonConnected"
            @change="emit('acpChanged', $event)" />
          <div class="settings-section-heading">
            <button type="button" class="secondary-button compact-button" @click="openAddSshDialog">
              <Plus :size="14" />
              添加 SSH 连接
            </button>
          </div>

          <section class="settings-group">
            <div class="ssh-settings-subtitle">来自此电脑的 SSH 连接</div>

            <div v-if="sshConnections.length === 0" class="ssh-settings-empty">
              <Globe :size="24" />
              <strong>尚未添加 SSH 远程连接</strong>
              <p>添加服务器后，可在输入框上方「工作位置」或「创建项目」中直接选择远程服务器目录并在远端执行命令和编辑代码，无需在服务器安装任何程序。</p>
              <button type="button" class="ssh-dark-primary-btn" @click="openAddSshDialog">
                + 添加 SSH 连接
              </button>
            </div>

            <div v-else class="ssh-connection-list">
              <article v-for="conn in sshConnections" :key="conn.id" class="ssh-connection-card">
                <div class="ssh-connection-icon">
                  <Globe :size="18" />
                </div>
                <div class="ssh-connection-main">
                  <div class="ssh-connection-title-row">
                    <strong>{{ conn.name || conn.host }}</strong>
                    <span class="ssh-connection-auth-tag">{{ sshAuthLabel(conn) }}</span>
                  </div>
                  <div class="ssh-connection-meta">
                    <code>{{ conn.host }}{{ conn.port && conn.port !== 22 ? `:${conn.port}` : '' }}</code>
                    <span v-if="conn.identityFile" class="ssh-connection-sub">{{ conn.identityFile }}</span>
                  </div>
                  <div
                    v-if="sshTestFeedback[conn.id]"
                    class="ssh-connection-test-note"
                    :class="{ ok: sshTestFeedback[conn.id]!.ok, err: !sshTestFeedback[conn.id]!.ok }"
                  >
                    {{ sshTestFeedback[conn.id]!.ok ? `连接正常 · ${sshTestFeedback[conn.id]!.remoteOs || ''}` : sshTestFeedback[conn.id]!.message }}
                  </div>
                </div>
                <div class="ssh-connection-actions">
                  <button
                    type="button"
                    class="secondary-button compact-button"
                    :disabled="testingSshId === conn.id"
                    @click="testSavedSshConnection(conn)"
                  >
                    <LoaderCircle v-if="testingSshId === conn.id" :size="13" class="spin" />
                    <PlugZap v-else :size="13" />
                    测试
                  </button>
                  <button
                    type="button"
                    class="secondary-button compact-button"
                    @click="openEditSshDialog(conn)"
                  >
                    <Pencil :size="13" />
                    编辑
                  </button>
                  <button
                    type="button"
                    class="icon-button-subtle danger-hover"
                    title="删除连接"
                    :disabled="action === `ssh.remove:${conn.id}`"
                    @click="deleteSshConnection(conn)"
                  >
                    <Trash2 :size="14" />
                  </button>
                </div>
              </article>
            </div>
          </section>
        </template>

        <template v-else-if="section === 'remote'">
          <div class="settings-section-heading">
            <span class="remote-status-badge" :class="{ active: webStatus?.running }">
              <span class="remote-status-dot" />
              {{ webStatus?.running ? `运行中 · ${webStatus.clientCount} 台设备已连接` : '未开启' }}
            </span>
          </div>

          <section class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>启用局域网 Web 服务</strong>
                <small>在本地同步启动 HTTP 与 WebSocket 服务，同一局域网下的手机、平板或电脑打开浏览器即可直接访问和控制当前 SeekClaw，权限与桌面端完全一致。</small>
              </span>
              <input v-model="webEnabled" class="sr-only" type="checkbox"
                :disabled="action === 'webServer.enabled'" @change="toggleWebEnabled" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>

            <label class="provider-enabled-row">
              <span>
                <strong>随桌面端启动自动开启</strong>
                <small>下次启动 SeekClaw 桌面应用时自动开启局域网访问服务；关闭主窗口最小化到系统托盘时，Web 服务也会继续保持运行。</small>
              </span>
              <input v-model="webAutoStart" class="sr-only" type="checkbox"
                :disabled="action === 'webServer.autoStart'" @change="toggleWebAutoStart" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>

          <section v-if="webStatus?.running && webStatus.urls.length" class="settings-group remote-access-card">
            <div class="remote-access-grid">
              <div class="remote-access-urls">
                <div class="remote-card-label">可用访问地址</div>
                <div v-for="url in webStatus.urls" :key="url" class="remote-url-row">
                  <code>{{ url }}</code>
                  <button
                    type="button"
                    class="secondary-button compact-button"
                    @click="copyWebValue(url, `url:${url}`, '已复制访问地址')"
                  >
                    <Check v-if="copiedWebKey === `url:${url}`" :size="13" />
                    <Copy v-else :size="13" />
                    复制
                  </button>
                </div>
                <div class="remote-quick-actions">
                  <button
                    type="button"
                    class="secondary-button compact-button"
                    @click="copyWebValue(webDirectUrl, 'directUrl', '已复制免输口令直达链接（注意妥善保管）')"
                  >
                    <Check v-if="copiedWebKey === 'directUrl'" :size="13" />
                    <Copy v-else :size="13" />
                    复制带口令直达链接
                  </button>
                  <button
                    type="button"
                    class="secondary-button compact-button"
                    @click="showWebQr = !showWebQr"
                  >
                    <QrCode :size="13" />
                    {{ showWebQr ? '隐藏二维码' : '显示二维码' }}
                  </button>
                  <button
                    type="button"
                    class="secondary-button compact-button danger-hover"
                    :disabled="!webStatus.clientCount || action === 'webServer.disconnectClients'"
                    @click="disconnectWebClients"
                  >
                    <Unplug :size="13" />
                    断开所有设备 ({{ webStatus.clientCount }})
                  </button>
                </div>
              </div>

              <div v-if="showWebQr && webQrData" class="remote-qr-card">
                <svg
                  class="remote-qr-svg"
                  :viewBox="webQrData.viewBox"
                  shape-rendering="crispEdges"
                  aria-label="局域网访问二维码"
                >
                  <rect :width="webQrData.size" :height="webQrData.size" fill="#ffffff" />
                  <path :d="webQrData.path" fill="#111827" />
                </svg>
                <small>手机扫码免密直达</small>
              </div>
            </div>
          </section>

          <section class="settings-group">
            <div class="settings-row">
              <div>
                <strong>监听范围</strong>
                <small>选择“局域网所有设备”可从手机或其他电脑访问；选择“仅本机”仅允许本机浏览器访问。</small>
              </div>
              <div class="segmented-control segmented-control-text">
                <button
                  type="button"
                  :class="{ active: webHost === '0.0.0.0' }"
                  :disabled="action === 'webServer.host'"
                  @click="changeWebHost('0.0.0.0')"
                >
                  局域网所有设备
                </button>
                <button
                  type="button"
                  :class="{ active: webHost === '127.0.0.1' }"
                  :disabled="action === 'webServer.host'"
                  @click="changeWebHost('127.0.0.1')"
                >
                  仅本机
                </button>
              </div>
            </div>

            <div class="settings-row">
              <div>
                <strong>服务端口</strong>
                <small>支持 1024–65535 之间未被占用的端口（默认 19420）</small>
              </div>
              <div class="remote-inline-input">
                <input
                  v-model.number="webPort"
                  type="number"
                  min="1024"
                  max="65535"
                  class="remote-port-input"
                  @keydown.enter.prevent="saveWebPort"
                />
                <button
                  type="button"
                  class="secondary-button compact-button"
                  :disabled="action === 'webServer.port' || webPort === webStatus?.config.port"
                  @click="saveWebPort"
                >
                  <Save :size="13" />
                  应用
                </button>
              </div>
            </div>

            <div class="settings-row remote-token-row">
              <div>
                <strong>访问口令 (Access Token)</strong>
                <small>外部设备首次连接需要输入口令；支持自定义（至少 6 位）或随时重置使旧会话全部失效。</small>
              </div>
              <div class="remote-inline-input remote-token-controls">
                <div class="remote-token-input-wrap">
                  <input
                    v-model="webToken"
                    :type="showWebToken ? 'text' : 'password'"
                    class="remote-token-input"
                    @keydown.enter.prevent="saveWebToken"
                  />
                  <button
                    type="button"
                    class="icon-button-subtle"
                    :title="showWebToken ? '隐藏口令' : '显示口令'"
                    @click="showWebToken = !showWebToken"
                  >
                    <EyeOff v-if="showWebToken" :size="14" />
                    <Eye v-else :size="14" />
                  </button>
                </div>
                <button
                  type="button"
                  class="secondary-button compact-button"
                  :disabled="action === 'webServer.token' || webToken === webStatus?.config.token"
                  @click="saveWebToken"
                >
                  <Save :size="13" />
                  保存
                </button>
                <button
                  type="button"
                  class="secondary-button compact-button"
                  @click="copyWebValue(webToken, 'token', '已复制访问口令')"
                >
                  <Check v-if="copiedWebKey === 'token'" :size="13" />
                  <Copy v-else :size="13" />
                  复制
                </button>
                <button
                  type="button"
                  class="secondary-button compact-button"
                  :disabled="action === 'webServer.regenerateToken'"
                  @click="regenerateWebToken"
                >
                  <RefreshCw :size="13" />
                  重新生成
                </button>
              </div>
            </div>
          </section>

          <p class="remote-footnote">
            提示：首次开启局域网监听时，若 Windows 防火墙弹出安全警报，请勾选「专用网络」并允许访问；否则同局域网设备可能无法连入。在 Web 端选择工作区、文件、图片或技能时，会直接浏览并选择当前宿主机的文件目录。
          </p>
        </template>

        <template v-else-if="section === 'advanced'">
          <section class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>Git worktree 隔离</strong>
                <small>关闭后禁止新建或恢复隔离工作目录。已有活动工作树仍可继续执行并可归档；依赖新建工作树的计划任务会失败并报告原因。</small>
              </span>
              <input v-model="worktreesEnabled" class="sr-only" type="checkbox" aria-label="Git worktree 隔离"
                :disabled="action === 'advanced.set:worktrees'" @change="toggleWorktrees" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>

          <section class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>全局网络访问（联网搜索与抓取）</strong>
                <small>允许 Agent 使用网络搜索 (web_search) 与网页抓取 (web_fetch)
                  等网络工具。默认对所有项目开启；若关闭，所有项目和任务将强制处于离线模式，禁止外部网络请求。</small>
              </span>
              <input v-model="networkEnabled" class="sr-only" type="checkbox"
                :disabled="action === 'advanced.set:network'" @change="toggleNetworkEnabled" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>

          <section class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>跨对话记忆</strong>
                <small>从成功对话中提炼长期偏好、明确纠正和稳定技术约定，在后续新对话中自动召回。默认关闭；开启后每轮可能增加一次模型调用。不会复制完整旧聊天。</small>
              </span>
              <input v-model="crossSessionMemoryEnabled" class="sr-only" type="checkbox"
                :disabled="action === 'advanced.set:memory'" @change="toggleCrossSessionMemory" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
            <div v-if="crossSessionMemories.length" class="memory-manager">
              <!-- Left Sidebar: Categories Navigation -->
              <aside class="memory-manager-sidebar">
                <div class="memory-sidebar-header">
                  <span class="memory-sidebar-title">记忆分类</span>
                  <span class="memory-sidebar-count">{{ memoryGroups.length }} 个分类</span>
                </div>
                <div class="memory-sidebar-list">
                  <!-- All memories option -->
                  <button
                    type="button"
                    class="memory-nav-item"
                    :class="{ active: selectedMemoryGroupKey === '__all__' }"
                    @click="selectMemoryGroup('__all__')"
                  >
                    <Layers :size="14" class="memory-nav-icon layers" />
                    <span class="memory-nav-name">全部记忆</span>
                    <span class="memory-nav-badge">{{ crossSessionMemories.length }}</span>
                  </button>

                  <!-- Category / Project options -->
                  <button
                    v-for="group in memoryGroups"
                    :key="group.key"
                    type="button"
                    class="memory-nav-item"
                    :class="{ active: selectedMemoryGroupKey === group.key }"
                    :title="group.path ? `${group.title}\n${group.path}` : group.title"
                    @click="selectMemoryGroup(group.key)"
                  >
                    <Globe2 v-if="group.isGlobal" :size="14" class="memory-nav-icon global" />
                    <Folder v-else :size="14" class="memory-nav-icon folder" />
                    <span class="memory-nav-name">{{ group.title }}</span>
                    <span class="memory-nav-badge">{{ group.items.length }}</span>
                  </button>
                </div>
              </aside>

              <!-- Right Content Area: Items & Actions -->
              <section class="memory-manager-content">
                <header class="memory-content-header">
                  <div class="memory-content-title-wrap">
                    <h4 class="memory-content-title">{{ currentGroupTitle }}</h4>
                    <span class="memory-content-badge">{{ displayedMemories.length }} 条</span>
                    <span v-if="currentGroupPath" class="memory-content-path" :title="currentGroupPath">
                      {{ currentGroupPath }}
                    </span>
                  </div>
                  <div class="memory-content-actions">
                    <!-- Keyword search filter -->
                    <div class="memory-search-wrap">
                      <Search :size="12" class="memory-search-icon" />
                      <input
                        v-model="memorySearchQuery"
                        type="text"
                        class="memory-search-input"
                        placeholder="搜索记忆..."
                      />
                      <button
                        v-if="memorySearchQuery"
                        type="button"
                        class="memory-search-clear"
                        title="清空搜索"
                        @click="memorySearchQuery = ''"
                      >
                        <X :size="12" />
                      </button>
                    </div>

                    <!-- Clear category button (visible if a specific category with items is active) -->
                    <button
                      v-if="selectedGroup && selectedMemoryGroupKey !== '__all__'"
                      type="button"
                      class="secondary-button compact-button danger-hover"
                      :title="`清空“${selectedGroup.title}”分类下的全部记忆`"
                      :disabled="!selectedGroup.items.length || action === `memory.clearGroup:${selectedGroup.key}`"
                      @click="clearGroupMemories(selectedGroup)"
                    >
                      <LoaderCircle v-if="action === `memory.clearGroup:${selectedGroup.key}`" class="spin" :size="12" />
                      <Trash2 v-else :size="12" />
                      清空分类
                    </button>

                    <!-- Clear all memories button -->
                    <button
                      type="button"
                      class="secondary-button compact-button danger-hover"
                      title="清空全部跨对话记忆"
                      :disabled="!crossSessionMemories.length || action === 'memory.clear'"
                      @click="clearCrossSessionMemories"
                    >
                      <LoaderCircle v-if="action === 'memory.clear'" class="spin" :size="12" />
                      <Trash2 v-else :size="12" />
                      清空全部
                    </button>
                  </div>
                </header>

                <!-- Scrollable Memory Items List -->
                <div class="memory-items-scroll">
                  <div v-if="displayedMemories.length === 0" class="memory-list-empty">
                    <span v-if="memorySearchQuery">未找到匹配“{{ memorySearchQuery }}”的记忆</span>
                    <span v-else>当前分类下暂无记忆</span>
                  </div>

                  <article
                    v-for="item in displayedMemories"
                    :key="item.id"
                    class="memory-item"
                  >
                    <div class="memory-item-body">
                      <p>{{ item.content }}</p>
                      <div class="memory-item-meta">
                        <span class="memory-item-time">{{ formatMemoryTime(item.createdAt) }}</span>
                        <span
                          v-if="selectedMemoryGroupKey === '__all__'"
                          class="memory-item-scope-tag"
                          :class="{ global: isGlobalWorkspace(item.sourceWorkspace) }"
                        >
                          <Globe2 v-if="isGlobalWorkspace(item.sourceWorkspace)" :size="10" />
                          <Folder v-else :size="10" />
                          {{ resolveMemoryWorkspaceName(item.sourceWorkspace) }}
                        </span>
                      </div>
                    </div>
                    <button
                      class="icon-button-subtle memory-delete"
                      title="删除这条记忆"
                      :disabled="action === `memory.delete:${item.id}`"
                      @click="deleteCrossSessionMemory(item.id)"
                    >
                      <Trash2 :size="14" />
                    </button>
                  </article>
                </div>
              </section>
            </div>
            <p v-else class="memory-empty">暂无记忆。启用后，可在对话中直接说“记住我的偏好……”。</p>
          </section>

          <section class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>电脑操作智能体 (Computer Use)</strong>
                <small>允许 Agent 获得跨平台桌面直接操作能力（点击、输入、移动、滚动、快捷键与原生窗口UI元素解析）。内置双层故障沙盒与熔断防护，安全解耦，零残留。</small>
              </span>
              <input v-model="computerUseEnabled" class="sr-only" type="checkbox"
                :disabled="action === 'advanced.set:computerUse'" @change="toggleComputerUse" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>


          <section class="settings-group">
            <label class="provider-enabled-row">
              <span>
                <strong>自动切换其他模型（故障转移）</strong>
                <small>激活模型请求失败时自动尝试路由链中的其他模型；关闭后失败即停止，并显示真实错误</small>
              </span>
              <input v-model="failoverEnabled" class="sr-only" type="checkbox" :disabled="action === 'routing.set'"
                @change="toggleFailover" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
            <label class="provider-enabled-row">
              <span>
                <strong>优化 DeepSeek 模型</strong>
                <small>面向 DeepSeek 协议的专项优化（Anthropic Messages 思考链与跨模型签名清理、OpenAI tool_calls 思维链选择性回传、两阶段压缩与重复调用护栏）</small>
              </span>
              <input v-model="deepSeekOptimizationEnabled" class="sr-only" type="checkbox"
                :disabled="action === 'routing.set:deepseek'" @change="toggleDeepSeekOptimization" />
              <span class="toggle-switch" aria-hidden="true"><span /></span>
            </label>
          </section>
        </template>

      </div>
    </div>
    </TwoPaneLayout>
  </div>
  <Teleport to="body">
    <Transition name="global-toast">
      <div v-if="open && (error || notice)" class="global-toast-layer" role="status"
        :aria-live="error ? 'assertive' : 'polite'">
        <div class="global-toast" :class="{ error: error, success: !error && notice }">
          <X v-if="error" :size="15" />
          <Check v-else :size="15" />
          <span>{{ error || notice }}</span>
        </div>
      </div>
    </Transition>
  </Teleport>
  <ProviderEditorDialog :open="providerEditorOpen" :editing-id="editingProviderId" :value="providerForm"
    :saving="action === 'provider.save'" :error="providerEditorOpen ? error : ''" @close="providerEditorOpen = false"
    @save="saveProvider" />
  <SshConnectionDialog :open="sshEditorOpen" :editing="editingSshConnection"
    @close="sshEditorOpen = false" @saved="handleSshEditorSaved" />
</template>

<style scoped>
.settings-nav .settings-workspace-toggle {
  margin-block-start: 8px;
}

.settings-workspace-chevron {
  margin-inline-start: auto;
}

.settings-workspace-toggle[aria-expanded='true'] .settings-workspace-chevron {
  transform: rotate(90deg);
}

.settings-workspace-pages {
  display: grid;
  gap: 3px;
  margin-inline-start: 17px;
  padding-inline-start: 8px;
  border-inline-start: 1px solid var(--workspace-divider);
}

.settings-workspace-content {
  display: flex;
  flex: 1 1 auto;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  overflow: hidden;
}

.settings-dialog .settings-group.remote-access-card {
  padding: 10px 16px;
}

@container workbench-content (max-width: 420px) {
  .settings-dialog .settings-group.remote-access-card {
    padding-inline: 12px;
  }
}
</style>
