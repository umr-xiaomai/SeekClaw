import { describe, expect, it } from 'vitest'
import {
  backgroundTasksBarVisible,
  backgroundTasksLabel,
  formatCountdown,
  formatRemaining,
  isTurnExecuting,
  nextScheduleRun,
  sessionRunningCommands,
  sessionSchedules,
  type BackgroundCommandInfo
} from './background-tasks'
import type { ScheduledTaskInfo } from './types'

const now = new Date('2026-12-22T12:00:00Z').getTime()

function task(overrides: Partial<ScheduledTaskInfo> = {}): ScheduledTaskInfo {
  return {
    id: 'task-1', name: '巡检', prompt: '检查构建', cron: '0 * * * *', enabled: true,
    sessionId: 'session-1', nextRunAt: new Date(now + 37 * 60_000).toISOString(),
    createdAt: new Date(now).toISOString(), updatedAt: new Date(now).toISOString(),
    ...overrides
  }
}

function command(overrides: Partial<BackgroundCommandInfo> = {}): BackgroundCommandInfo {
  return { sessionId: 'cmd-1', command: 'pnpm run dev', status: 'running', ...overrides }
}

describe('background tasks helpers', () => {
  it('keeps only enabled schedules bound to this conversation', () => {
    const tasks = [
      task(),
      task({ id: 'paused', enabled: false }),
      task({ id: 'other', sessionId: 'session-2' }),
      task({ id: 'standalone', sessionId: undefined })
    ]
    expect(sessionSchedules(tasks, 'session-1').map((item) => item.id)).toEqual(['task-1'])
    expect(sessionSchedules(tasks)).toEqual([])
  })

  it('keeps only running background command sessions', () => {
    expect(sessionRunningCommands([
      command(),
      command({ sessionId: 'cmd-2', status: 'exited' }),
      command({ sessionId: 'cmd-3', status: 'cancelled' })
    ]).map((item) => item.sessionId)).toEqual(['cmd-1'])
  })

  it('treats active, recovering and draining turns as executing', () => {
    expect(isTurnExecuting()).toBe(false)
    expect(isTurnExecuting({})).toBe(false)
    expect(isTurnExecuting({ running: false, recoveringTurn: '', queueDraining: false })).toBe(false)
    expect(isTurnExecuting({ running: true })).toBe(true)
    expect(isTurnExecuting({ recoveringTurn: 'turn-1' })).toBe(true)
    expect(isTurnExecuting({ queueDraining: true })).toBe(true)
  })

  it('hides the background tasks bar while a turn is executing, including scheduled state', () => {
    expect(backgroundTasksBarVisible({})).toBe(false)
    expect(backgroundTasksBarVisible({ loaded: false, hasTasks: true })).toBe(false)
    expect(backgroundTasksBarVisible({ scheduledRunning: true })).toBe(true)
    expect(backgroundTasksBarVisible({ loaded: true, hasTasks: true })).toBe(true)
    expect(backgroundTasksBarVisible({
      turnExecuting: true, scheduledRunning: true, loaded: true, hasTasks: true
    })).toBe(false)
    expect(backgroundTasksBarVisible({
      turnExecuting: false, scheduledRunning: true, loaded: false, hasTasks: false
    })).toBe(true)
  })

  it('picks the earliest valid next run time', () => {
    expect(nextScheduleRun([
      task({ id: 'late', nextRunAt: new Date(now + 120 * 60_000).toISOString() }),
      task({ id: 'missing', nextRunAt: undefined }),
      task({ id: 'invalid', nextRunAt: 'not-a-date' }),
      task({ id: 'soon', nextRunAt: new Date(now + 5 * 60_000).toISOString() })
    ])).toBe(now + 5 * 60_000)
    expect(nextScheduleRun([])).toBeUndefined()
  })

  it('formats countdowns compactly across minute, hour and day ranges', () => {
    expect(formatCountdown(0)).toBe('即将')
    expect(formatCountdown(-5000)).toBe('即将')
    expect(formatCountdown(20_000)).toBe('不到 1 分钟')
    expect(formatCountdown(37 * 60_000)).toBe('37 分钟')
    expect(formatCountdown(60 * 60_000)).toBe('1 小时')
    expect(formatCountdown(125 * 60_000)).toBe('2 小时 5 分钟')
    expect(formatCountdown(26 * 3_600_000)).toBe('1 天 2 小时')
    expect(formatRemaining(now + 37 * 60_000, now)).toBe('37 分钟后')
    expect(formatRemaining(now - 1, now)).toBe('即将执行')
  })

  it('builds the conversation footer status for timers and background commands', () => {
    expect(backgroundTasksLabel([], [], now)).toBe('')
    expect(backgroundTasksLabel([task()], [], now)).toBe('等待 1 个定时任务 · 37 分钟后')
    expect(backgroundTasksLabel([], [command(), command({ sessionId: 'cmd-2' })], now))
      .toBe('2 个后台命令运行中')
    expect(backgroundTasksLabel(
      [task(), task({ id: 'hourly', nextRunAt: new Date(now + 10 * 60_000).toISOString() })],
      [command()], now))
      .toBe('1 个后台命令运行中 · 等待 2 个定时任务 · 10 分钟后')
    expect(backgroundTasksLabel([task()], [command()], now, '巡检构建'))
      .toBe('定时任务「巡检构建」正在运行… · 1 个后台命令运行中')
    expect(backgroundTasksLabel([task()], [], now, ''))
      .toBe('定时任务正在运行…')
  })
})
