export type SettingsWorkspacePage = 'customization' | 'scheduled' | 'archived'
export type SettingsSection = 'general' | 'appearance' | 'models' | 'mcp' | 'skills' | 'diagnostics' | 'connections' | 'remote' | 'advanced' | SettingsWorkspacePage

export interface ProjectItem {
  id: string
  name: string
  path: string
  workspaceFolders?: string[]
  loaded?: boolean
}

/** Provider-neutral reasoning depth. Runtime wire clients perform API-specific mapping. */
export enum ReasoningLevel {
  Auto = 'auto',
  None = 'none',
  Minimal = 'minimal',
  Low = 'low',
  Medium = 'medium',
  High = 'high',
  Max = 'max',
  XHigh = 'xhigh',
  Ultra = 'ultra'
}

export interface ToolActivity {
  id: string
  callId?: string
  batchId?: string
  startedAt?: number
  finishedAt?: number
  name: string
  detail?: string
  input?: string
  output?: string
  filePath?: string
  diff?: string
  addedLines?: number
  removedLines?: number
  state: 'running' | 'done' | 'error' | 'interrupted'
  content?: Array<Record<string, unknown>>
  structuredContent?: unknown
  metadata?: Record<string, unknown>
  widgets?: ConversationWidget[]
  historyInput?: HistoryDetailReference
  historyResult?: HistoryDetailReference
  historyDiff?: HistoryDetailReference
}

export interface HistoryDetailReference {
  read(): Promise<Record<string, unknown>>
}

/** Display state from the existing sub-agent lifecycle events and task records. */
export interface SubAgentActivity {
  id: string
  role: string
  name?: string
  status: 'starting' | 'running' | 'completed' | 'failed' | 'cancelled' | 'interrupted' | 'unknown'
  task?: string
  progress?: string
  detail?: string
  model?: string
  batchId?: string
  startedAt?: number
  finishedAt?: number
  elapsedMs?: number
  steps?: ToolActivity[]
  output?: string
  sourceToolId?: string
  /** Real persisted child session, when supplied by the runtime. */
  childSessionId?: string
  workspace?: string
  /** UI identity for one instruction to a persistent child; never a child task id. */
  runId?: string
  /** Parent request that emitted this instruction's lifecycle. */
  requestId?: number
  /** Historical running snapshots establish that work started, not that it is still live. */
  live?: boolean
}

/** Immutable lifecycle entries retained where the parent received the event. */
export interface SubAgentLifecycleEvent {
  id: string
  agentId: string
  kind: 'started' | 'completed' | 'failed' | 'cancelled' | 'interrupted'
  agent: SubAgentActivity
  createdAt: number
  contentOffset: number
  /** Most recent tool started in this message when the event was received. */
  afterToolId?: string | null
}

export interface ImageAttachment {
  id: string
  name: string
  mediaType: string
  data: string
  sizeBytes: number
  path?: string
  historyData?: HistoryDetailReference
}

export interface FileAttachment {
  id: string
  name: string
  path: string
  sizeBytes: number
  extension: string
}

export interface ChatMessage {
  id: string
  /** Zero-based position in the saved transcript, including tool and internal messages. */
  transcriptIndex?: number
  historyMessageId?: string
  role: 'user' | 'assistant'
  content: string
  images?: ImageAttachment[]
  files?: FileAttachment[]
  thinking?: string
  /** "provider/model" that produced this assistant message. */
  modelRef?: string
  /** A context checkpoint was saved before this assistant message. */
  contextCompacted?: boolean
  finishReason?: string
  state?: 'thinking' | 'streaming' | 'done' | 'error'
  /** Transient runtime flag while thinking deltas are actively arriving on this step. */
  thinkingActive?: boolean
  /** Transient tool name while tool-call JSON arguments are streaming before tool_start fires. */
  preparingTool?: string
  tools?: ToolActivity[]
  subAgents?: SubAgentActivity[]
  subAgentEvents?: SubAgentLifecycleEvent[]
  createdAt: number
  errorMessage?: string
}

export interface ScheduledTaskInfo {
  id: string
  name: string
  workspace?: string
  prompt: string
  cron: string
  enabled: boolean
  sessionId?: string
  runInWorktree?: boolean
  notificationPolicy?: 'changes' | 'failures' | 'always'
  lastRunAt?: string
  nextRunAt?: string
  lastStatus?: string
  lastError?: string
  lastOutput?: string
  createdAt: string
  updatedAt: string
}

interface ConversationWidgetBase {
  version: 1
  id: string
  title: string
}

export interface ScheduleWidget extends ConversationWidgetBase {
  kind: 'schedule'
  task: ScheduledTaskInfo
  deleted?: boolean
}

export interface ArtifactWidget extends ConversationWidgetBase {
  kind: 'artifact'
  path: string
  mediaType: string
  description?: string
}

export type ConversationWidget = ScheduleWidget | ArtifactWidget

export interface QueuedMessage {
  id: string
  pendingSteer?: { turnId: string; steerId: string; scope: Record<string, unknown> }
  content: string
  images: ImageAttachment[]
  files?: FileAttachment[]
  createdAt: number
  errorMessage?: string
}

/** Per-session runtime statistics accumulated from daemon events. */
export interface ThreadStats {
  llmRounds?: number
  executionSteps?: number
  inputTokens?: number
  outputTokens?: number
  totalInputTokens?: number
  cachedInputTokens?: number
  outputElapsedMs?: number
}

export type ContextImageOmissionReason = 'model' | 'recency' | 'budget' | 'checkpoint' | 'other'

/** Counts from the messages actually sent in one native model request. */
export interface ContextRequestHistory {
  originalMessages?: number
  summaries?: number
  toolResults?: number
  images?: number
  omittedImages?: number
  imageOmissions?: { reason: ContextImageOmissionReason; count: number }[]
}

/** Input window for the latest individual model request. */
export interface ContextUsageSnapshot {
  modelRef: string
  /** Model selected for the turn that produced this snapshot. */
  boundModelRef?: string
  contextWindow?: number
  safeInputBudget?: number
  outputReserve?: number
  usedTokens: number
  estimated: boolean
  history?: ContextRequestHistory
  toolContext?: {
    toolCount?: number
    callCount?: number
    tokens?: number
  }
}

/** Totals for one user turn, including its model follow-ups. */
export interface TurnUsageMetrics {
  inputTokens?: number
  totalInputTokens?: number
  outputTokens?: number
  cachedInputTokens?: number
  cacheCreationInputTokens?: number
  reasoningTokens?: number
  elapsedMs?: number
  outputElapsedMs?: number
  ttftMs?: number
}

export interface ThreadTurnUsage {
  requestId?: number
  turnToken?: string
  /** Structured main-model steps, excluding retries, compaction and auxiliary calls. */
  steps?: number[]
  metrics: TurnUsageMetrics
}

export interface ThreadItem {
  id: string
  title: string
  titleSource?: 'pending' | 'input' | 'generated' | 'manual'
  titleGenerating?: boolean
  projectId?: string
  sshConnectionId?: string
  updatedAt: number
  messages: ChatMessage[]
  sessionId?: string
  sessionLoaded?: boolean
  historyHasOlder?: boolean
  /** Timeline entries for the prefix whose full messages have not been fetched. */
  earlierTurns?: Array<{ id: string; userText: string; timestamp: number }>
  executionWorkspace?: string
  worktree?: { path: string; status: string; baseCommit?: string }
  archived?: boolean
  pinned?: boolean
  /** True while this task has an agent turn running, independent of the selected task. */
  running?: boolean
  /** True while a scheduled run is executing (or waiting to execute) in this task. */
  scheduledRunning?: boolean
  /** Name of the scheduled task currently running in this task. */
  scheduledRunName?: string
  /** Local request id used to cancel this task without affecting other tasks. */
  requestId?: number
  /** Request ids whose terminal events have already been applied. Used to ignore
   * delayed events from a previous turn when the next queued turn has started. */
  finishedRequestIds?: number[]
  /** Local generation marker so an older request cannot clean up a newer turn. */
  activeTurnToken?: string
  /** First user bubble of the active turn, retained across mid-turn guidance. */
  activeTurnStartId?: string
  /** Current work phase shown in the header (thinking/tool/verify…). */
  phase?: string
  /** Custom high-level plan steps emitted explicitly by update_plan. */
  customPlan?: Array<{ id: string; step: number; title: string; detail?: string; state: 'running' | 'done' | 'error' | 'pending' }>
  /** Assistant placeholder receiving streamed output for the active turn. */
  assistantId?: string
  /** Per-task reasoning depth, independent from other concurrent tasks. */
  hasStarted?: boolean
  reasoningLevel?: ReasoningLevel
  modelRef?: string
  approvalMode?: string
  /** Per-task "联网" toggle; controls web_search + web_fetch together. */
  networkEnabled?: boolean
  /** Messages waiting for the current agent turn to finish. */
  queuedMessages?: QueuedMessage[]
  /** Prevents multiple queued messages from starting at the same time. */
  queueDraining?: boolean
  /** Restored input is never sent until the user resumes the queue. */
  queueHeld?: boolean
  recoveringTurn?: string
  recoveryNotice?: string
  /** Locally displayed guidance messages waiting to be persisted by the Agent. */
  pendingGuidance?: number
  /** Live per-session model/token statistics, populated from daemon events. */
  stats?: ThreadStats
  contextUsage?: ContextUsageSnapshot
  turnUsage?: ThreadTurnUsage
  /** Tracks the highest execution step seen in the current turn (workflow events). */
  turnStepHighWater?: number
}


