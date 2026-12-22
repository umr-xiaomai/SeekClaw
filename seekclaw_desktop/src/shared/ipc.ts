import type { ConversationBrowserApi } from './browser.js'
import type { DesktopUpdateApi } from './desktop-update.js'
import type { UsageDashboardData, UsageDashboardQuery } from './usage-dashboard.js'
import type { FilePreviewDirectoryEntry, FilePreviewPayload, OpenLinkResult } from './markdown-links.js'
import type {
  ServerFilePickerKind,
  ServerFsListResult,
  ServerFsRoot,
  WebServerConfig,
  WebServerStatus
} from './web-server.js'
export type { FilePreviewDirectoryEntry, FilePreviewPayload, OpenLinkResult }
export type DaemonEventName =
  | 'session.title'
  | 'acp.changed'
  | 'acp.session'
  | 'acp.usage'
  | 'browser.request'
  | 'browser.cancel'
  | 'provider_retry'
  | 'stream_reset'
  | 'pong'
  | 'delta'
  | 'thinking'
  | 'thinking_done'
  | 'steer'
  | 'image_view'
  | 'status'
  | 'tool_start'
  | 'tool_done'
  | 'file_diff'
  | 'model_start'
  | 'usage'
  | 'workflow'
  | 'plan_update'
  | 'goal.updated'
  | 'approval_request'
  | 'question_request'
  | 'question_resolved'
  | 'subagent_start'
  | 'subagent_progress'
  | 'subagent_done'
  | 'computer_step'
  | 'result'

  | 'done'
  | 'cancelled'
  | 'error'
  | 'warning'
  | 'bye'
  | 'schedule.updated'
  | 'schedule.changed'
  | 'schedule.run'
  | 'subagent.updated'
  | 'subagent.concurrency.changed'
  | 'schedule.upcoming'
  | 'mcp.updated'

export interface DaemonMessage {
  id: number
  event: DaemonEventName
  data: string
  /** Structured metadata for tool and file-diff events. */
  details?: Record<string, unknown>
  /** Session that owns a streamed agent event. Present for chat turn events. */
  sessionId?: string
  requestMethod?: string
}

export interface DaemonState {
  connected: boolean
  endpoint: string
  error?: string
}

/** Optional per-request controls passed from the renderer to the daemon client. */
export interface DaemonRequestOptions {
  /** Rejects the request when no event or terminal response arrives within this window. */
  timeoutMs?: number
}

export interface AppInfo {
  version: string
  platform: 'aix' | 'darwin' | 'freebsd' | 'linux' | 'openbsd' | 'sunos' | 'win32' | 'android'
  supportsMica: boolean
  defaultWorkspace: string
  /** Used only to migrate the legacy project that Desktop implicitly created here. */
  documentsPath: string
  /** Home profile used to reject non-project paths (user profile / SeekClaw state dir). */
  userProfilePath: string
  /** 'desktop' when running inside Electron, 'web' when served via the LAN web server. */
  runtimeMode?: 'desktop' | 'web'
}

export type AppearanceTheme = 'system' | 'light' | 'dark'
export type WindowMaterial = 'acrylic' | 'mica'

export interface GitOverview {
  isRepository: boolean
  root: string
  branch: string
  upstream?: string
  status: string[]
  diff: string
  error?: string
}

export interface GitCommit {
  hash: string
  shortHash: string
  author: string
  authoredAt: string
  subject: string
}


export interface GitBranchInfo {
  name: string
  current: boolean
  isRemote: boolean
  upstream?: string
}

export interface CheckoutBranchResult {
  success: boolean
  branch?: string
  error?: string
}

export interface CreateBranchResult {
  success: boolean
  branch?: string
  error?: string
}

export interface GitHistory {
  commits: GitCommit[]
  error?: string
}

export interface DesktopImageFile {
  name: string
  mediaType: string
  data: string
  sizeBytes: number
}

export interface DesktopImageSelection {
  images: DesktopImageFile[]
  warning?: string
}

export interface DesktopSkillFileSelection {
  paths: string[]
  warning?: string
}

export interface RevertDiffItem {
  filePath: string
  diff: string
}

export interface RevertDiffsResult {
  reverted: string[]
  failed: Array<{ filePath: string; reason: string }>
}

export interface WorkspaceFileItem {
  name: string
  relativePath: string
  path: string
  sizeBytes: number
}

export interface DesktopApi {
  desktopUpdate?: DesktopUpdateApi
  /** Available only from the primary local Electron window. */
  acp?: {
    setEnabledAndRestart(enabled: boolean): Promise<void>
    selectPath(kind: 'file' | 'directory'): Promise<string | undefined>
    install(): Promise<void>
    openOfficialPage(page: 'login' | 'download'): Promise<void>
  }
  browser: ConversationBrowserApi
  getAppInfo(): Promise<AppInfo>
  selectWorkspace(): Promise<string | null>
  selectImages(): Promise<DesktopImageSelection>
  selectFiles(): Promise<string[]>
  readFileBase64(path: string): Promise<{ data: string; mediaType: string; sizeBytes: number } | null>
  getPathForFile(file: File): string
  selectSkillFiles(): Promise<DesktopSkillFileSelection>
  showItemInFolder(path: string): Promise<void>
  openLink?(href: string, workspace?: string): Promise<OpenLinkResult>
  readLinkPreview?(href: string, workspace?: string): Promise<FilePreviewPayload>
  closeApp(): Promise<void>
  exitApp(): Promise<void>
  openDevTools(): Promise<void>
  setTheme(theme: AppearanceTheme): Promise<void>
  setWindowMaterial?(material: WindowMaterial): Promise<void>
  setZoomFactor?(factor: number): void
  getZoomFactor?(): number
  notify(title: string, body: string): Promise<void>
  usage?: {
    dashboard(query?: UsageDashboardQuery): Promise<UsageDashboardData>
  }
  project: {
    openTerminal(path: string): Promise<void>
    gitBranch(path: string): Promise<string>
    gitOverview(path: string): Promise<GitOverview>
    gitHistory(path: string): Promise<GitHistory>
    gitBranches(path: string): Promise<GitBranchInfo[]>
    checkoutBranch(path: string, branch: string): Promise<CheckoutBranchResult>
    createBranch(path: string, branch: string): Promise<CreateBranchResult>
    revertFileDiffs(workspace: string, patches: RevertDiffItem[]): Promise<RevertDiffsResult>
    gitCommitDiff(path: string, commitHash: string): Promise<string>
    listFiles(path: string, query?: string): Promise<WorkspaceFileItem[]>
  }
  daemon: {
    connect(): Promise<DaemonState>
    disconnect(): Promise<void>
    request(
      method: string,
      params?: Record<string, unknown>,
      options?: DaemonRequestOptions
    ): Promise<DaemonMessage>
    onEvent(listener: (message: DaemonMessage) => void): () => void
    onState(listener: (state: DaemonState) => void): () => void
  }
  webServer: {
    status(): Promise<WebServerStatus>
    update(patch: Partial<WebServerConfig>): Promise<WebServerStatus>
    regenerateToken(): Promise<WebServerStatus>
    disconnectClients(): Promise<WebServerStatus>
    onStatus(listener: (status: WebServerStatus) => void): () => void
  }
  onSyncRefresh?: (listener: (reason?: string) => void) => () => void
  serverFs?: {
    roots(): Promise<ServerFsRoot[]>
    list(params: { path?: string; kind?: ServerFilePickerKind; showHidden?: boolean }): Promise<ServerFsListResult>
    mkdir(parentPath: string, name: string): Promise<{ path: string; name: string }>
    readImages(paths: string[]): Promise<DesktopImageSelection>
    uploadFile(params: { name: string; dataBase64: string; targetDir?: string }): Promise<{ path: string; name: string; sizeBytes: number }>
  }
}

/**
 * Normalizes a renderer payload into cloneable JSON before it crosses the
 * Electron IPC boundary. Vue `reactive()` values are Proxy objects, and the
 * structured clone algorithm rejects them with
 * "An object could not be cloned." — daemon requests are JSON on the wire, so
 * round-tripping through JSON both fixes that and drops `undefined` fields.
 */
export function toIpcPayload<T>(value: T): T {
  if (value === null || typeof value !== 'object') return value
  return JSON.parse(JSON.stringify(value)) as T
}
