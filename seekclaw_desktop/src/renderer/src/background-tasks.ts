import type { ScheduledTaskInfo } from './types'

/** Live handle from `command.list` for the current conversation. */
export interface BackgroundCommandInfo {
  sessionId: string
  command: string
  status: string
  pty?: boolean
  exitCode?: number
  error?: string
}

export interface BackgroundTaskTurnState {
  running?: boolean
  recoveringTurn?: string
  queueDraining?: boolean
}

/** True while the conversation still owns an executing or recovering model turn. */
export function isTurnExecuting(thread?: BackgroundTaskTurnState | null): boolean {
  return Boolean(thread && (thread.running === true || thread.recoveringTurn || thread.queueDraining === true))
}

export interface BackgroundTasksBarVisibility {
  turnExecuting?: boolean
  scheduledRunning?: boolean
  loaded?: boolean
  hasTasks?: boolean
}

/** Scheduled runs and task data share one gate: no bar while a turn is executing. */
export function backgroundTasksBarVisible(options: BackgroundTasksBarVisibility): boolean {
  if (options.turnExecuting === true) return false
  return options.scheduledRunning === true || (options.loaded === true && options.hasTasks === true)
}

/** Enabled schedules bound to this conversation; standalone schedules run in their own conversation. */
export function sessionSchedules(tasks: readonly ScheduledTaskInfo[], sessionId?: string): ScheduledTaskInfo[] {
  if (!sessionId) return []
  return tasks.filter((task) => task.sessionId === sessionId && task.enabled)
}

/** Running background command sessions, such as a preview dev server left alive across turns. */
export function sessionRunningCommands(commands: readonly BackgroundCommandInfo[]): BackgroundCommandInfo[] {
  return commands.filter((command) => command.status === 'running')
}

export function nextScheduleRun(tasks: readonly ScheduledTaskInfo[]): number | undefined {
  let earliest: number | undefined
  for (const task of tasks) {
    if (!task.nextRunAt) continue
    const value = new Date(task.nextRunAt).getTime()
    if (!Number.isFinite(value)) continue
    if (earliest === undefined || value < earliest) earliest = value
  }
  return earliest
}

/** Compact duration: "不到 1 分钟" / "37 分钟" / "2 小时 5 分钟" / "3 天". */
export function formatCountdown(milliseconds: number): string {
  if (!Number.isFinite(milliseconds)) return ''
  if (milliseconds <= 0) return '即将'
  if (milliseconds < 60_000) return '不到 1 分钟'
  const minutes = Math.ceil(milliseconds / 60_000)
  if (minutes < 60) return `${minutes} 分钟`
  const hours = Math.floor(minutes / 60)
  const restMinutes = minutes % 60
  if (hours < 24) return restMinutes ? `${hours} 小时 ${restMinutes} 分钟` : `${hours} 小时`
  const days = Math.floor(hours / 24)
  const restHours = hours % 24
  return restHours ? `${days} 天 ${restHours} 小时` : `${days} 天`
}

/** "37 分钟后" for a future instant, or "即将执行" when it is due. */
export function formatRemaining(runAt: number, now: number): string {
  const countdown = formatCountdown(runAt - now)
  if (!countdown) return ''
  return countdown === '即将' ? '即将执行' : `${countdown}后`
}

/**
 * Short status line shown under the last turn, mirroring Antigravity's "Waiting for N timers".
 * While a scheduled run is active it leads with that state instead of the waiting countdown.
 */
export function backgroundTasksLabel(
  schedules: readonly ScheduledTaskInfo[],
  commands: readonly BackgroundCommandInfo[],
  now: number,
  runningName?: string
): string {
  const parts: string[] = []
  if (runningName !== undefined) {
    parts.push(`定时任务${runningName ? `「${runningName}」` : ''}正在运行…`)
    if (commands.length) parts.push(`${commands.length} 个后台命令运行中`)
    return parts.join(' · ')
  }
  if (commands.length) parts.push(`${commands.length} 个后台命令运行中`)
  if (schedules.length) parts.push(`等待 ${schedules.length} 个定时任务`)
  const next = nextScheduleRun(schedules)
  if (next !== undefined) {
    const remaining = formatRemaining(next, now)
    if (remaining) parts.push(remaining)
  }
  return parts.join(' · ')
}
