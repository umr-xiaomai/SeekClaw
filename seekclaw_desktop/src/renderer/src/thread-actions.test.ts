import { beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import type { DaemonState } from '../../shared/ipc'
import { saveTaskDraft, taskDrafts } from './composer-drafts'
import { createThreadActions } from './thread-actions'
import type { ProjectItem, ThreadItem } from './types'

const confirmAction = vi.hoisted(() => vi.fn())

vi.mock('./confirmation', () => ({ confirmAction }))

const project: ProjectItem = {
  id: 'project-a',
  name: 'Project A',
  path: 'C:\\work\\project-a',
  loaded: true
}

function thread(overrides: Partial<ThreadItem> = {}): ThreadItem {
  return {
    id: 'thread-a',
    title: 'Thread A',
    projectId: project.id,
    updatedAt: 1,
    messages: [],
    sessionId: 'session-a',
    ...overrides
  }
}

function setup(projectThreads: ThreadItem[]) {
  const request = vi.fn().mockResolvedValue({ data: project.id })
  vi.stubGlobal('window', { seekclaw: { daemon: { request } } })

  const projects = ref<ProjectItem[]>([project])
  const threads = ref<ThreadItem[]>(projectThreads)
  const activeThreadId = ref(projectThreads[0]?.id ?? '')
  const selectedProjectId = ref(project.id)
  const taskSettingsThreadId = ref(projectThreads[0]?.id ?? '')
  const daemonState = ref<DaemonState>({ connected: true, endpoint: 'test' })
  const refreshProjectSessions = vi.fn().mockResolvedValue(undefined)

  const actions = createThreadActions({
    projects,
    threads,
    activeThreadId,
    selectedProjectId,
    taskSettingsThreadId,
    daemonState,
    conversationLoading: ref(false),
    conversationLoadError: ref(''),
    conversationSelectionToken: { value: 0 },
    selectThread: vi.fn(),
    refreshProjectSessions,
    reconnectDaemon: vi.fn().mockResolvedValue(undefined)
  })

  return { actions, projects, threads, activeThreadId, request, refreshProjectSessions }
}

beforeEach(() => {
  confirmAction.mockReset()
  taskDrafts.clear()
})

describe('permanent deletion', () => {
  const deletionOptions = { timeoutMs: 300_000 }

  it('keeps failed archives and their drafts, continues across scopes and retries only remaining archives', async () => {
    const first = thread({ archived: true })
    const global = thread({ id: 'global', sessionId: 'session-g', projectId: undefined, archived: true })
    const active = thread({ id: 'active', sessionId: 'session-c' })
    const { actions, threads, request, activeThreadId } = setup([first, global, active])
    confirmAction.mockResolvedValue(true)
    saveTaskDraft(first.id, 'preserve', [], [])
    saveTaskDraft(global.id, 'remove', [], [])
    request.mockRejectedValueOnce(new Error("Error invoking remote method 'daemon:request': Error: 项目暂不可用"))

    await actions.deleteArchivedTasks()

    expect(confirmAction).toHaveBeenCalledWith(expect.objectContaining({
      message: expect.stringMatching(/全部 2 个已归档任务.*工作树.*未提交.*快照.*无法撤销/),
      confirmLabel: '全部强制删除',
      danger: true
    }))
    expect(request.mock.calls).toEqual([
      ['session.delete', { id: first.sessionId, requireArchived: true, workspace: project.path }, deletionOptions],
      ['session.delete', { id: global.sessionId, requireArchived: true, global: true }, deletionOptions]
    ])
    expect(threads.value).toEqual([first, active])
    expect(activeThreadId.value).toBe(first.id)
    expect(taskDrafts.has(first.id)).toBe(true)
    expect(taskDrafts.has(global.id)).toBe(false)
    expect(actions.archiveDeletion.failures.get(first.id)).toBe('项目暂不可用')
    expect(actions.archiveDeletion.phase).toBe('idle')

    await actions.deleteArchivedTasks()
    expect(request).toHaveBeenCalledTimes(3)
    expect(request).toHaveBeenLastCalledWith('session.delete', { id: first.sessionId, requireArchived: true, workspace: project.path }, deletionOptions)
    expect(threads.value).toEqual([active])
    expect(actions.archiveDeletion.failures.size).toBe(0)
  })

  it('prevents overlapping confirmations and duplicate requests while deleting', async () => {
    const target = thread({ archived: true })
    const { actions, request } = setup([target])
    let finish!: () => void
    request.mockImplementationOnce(() => new Promise<void>(resolve => { finish = resolve }))
    confirmAction.mockResolvedValue(true)
    const pending = actions.deleteArchivedTasks()
    expect(actions.archiveDeletion.phase).toBe('confirming')
    await actions.deleteArchivedTasks()
    expect(actions.archiveDeletion.phase).toBe('deleting')
    await actions.deleteTask(target)
    expect(confirmAction).toHaveBeenCalledTimes(1)
    expect(request).toHaveBeenCalledTimes(1)
    finish()
    await pending
    expect(actions.archiveDeletion.phase).toBe('idle')
  })

  it('keeps running and missing-project tasks without blocking deletions or falling back to global', async () => {
    const running = thread({ archived: true, running: true })
    const orphan = thread({ id: 'orphan', sessionId: 'orphan', projectId: 'missing', archived: true })
    const ready = thread({ id: 'ready', sessionId: 'ready', archived: true })
    const { actions, request, threads } = setup([running, orphan, ready])
    confirmAction.mockResolvedValue(true)
    await actions.deleteArchivedTasks()
    expect(request.mock.calls).toEqual([['session.delete', { id: ready.sessionId, requireArchived: true, workspace: project.path }, deletionOptions]])
    expect(threads.value).toEqual([running, orphan])
    expect(actions.archiveDeletion.failures.get(running.id)).toContain('停止')
    expect(actions.archiveDeletion.failures.get(orphan.id)).toContain('项目')
  })

  it('shows single deletion failures until the task is restored or deleted', async () => {
    const target = thread({ archived: true })
    const { actions, request, threads } = setup([target])
    confirmAction.mockResolvedValue(true)
    request.mockRejectedValueOnce(new Error("Archive this task's worktree before deleting the conversation so its files remain recoverable."))
    await actions.deleteTask(target)
    expect(actions.archiveDeletion.failures.get(target.id)).toContain('工作树')
    expect(threads.value).toEqual([target])
    await actions.restoreTask(target)
    expect(actions.archiveDeletion.failures.size).toBe(0)
    expect(threads.value[0]?.archived).toBe(false)
  })

  it('rejects an archived snapshot when the current task is unarchived', async () => {
    const target = thread({ archived: true })
    const { actions, threads, request } = setup([{ ...target, archived: false }])

    await actions.deleteTask(target)

    expect(confirmAction).not.toHaveBeenCalled()
    expect(request).not.toHaveBeenCalled()
    expect(threads.value).toEqual([{ ...target, archived: false }])
  })

  it('permanently deletes a confirmed archived task and clears its draft', async () => {
    const target = thread({ archived: true })
    const { actions, threads, request } = setup([target])
    saveTaskDraft(target.id, 'draft', [], [])
    confirmAction.mockResolvedValue(true)

    await actions.deleteTask(target)

    expect(confirmAction).toHaveBeenCalledWith(expect.objectContaining({
      message: expect.stringMatching(/Thread A.*工作树.*未提交.*快照.*无法撤销/),
      confirmLabel: '强制删除',
      danger: true
    }))
    expect(request).toHaveBeenCalledWith('session.delete', { id: target.sessionId, requireArchived: true, workspace: project.path }, deletionOptions)
    expect(threads.value).toEqual([])
    expect(taskDrafts.has(target.id)).toBe(false)
  })

  it('preserves a task restored while the single-delete confirmation is open', async () => {
    const target = thread({ archived: true })
    const { actions, threads, request } = setup([target])
    saveTaskDraft(target.id, 'draft', [], [])
    confirmAction.mockImplementation(async () => {
      threads.value = [{ ...target }]
      await actions.restoreTask(target)
      return true
    })

    await actions.deleteTask(target)

    expect(request).toHaveBeenCalledTimes(1)
    expect(request).toHaveBeenCalledWith('session.archive', { id: target.sessionId, workspace: project.path, archived: false })
    expect(threads.value[0]?.archived).toBe(false)
    expect(taskDrafts.has(target.id)).toBe(true)
  })

  it('skips deletion when a restore request is still in flight', async () => {
    const target = thread({ archived: true })
    const { actions, threads, request } = setup([target])
    let finishRestore!: () => void
    request.mockImplementationOnce(() => new Promise<void>((resolve) => { finishRestore = resolve }))
    let restore!: Promise<void>
    confirmAction.mockImplementation(async () => {
      restore = actions.restoreTask(target)
      return true
    })

    await actions.deleteTask(target)
    expect(request).toHaveBeenCalledTimes(1)
    expect(request).toHaveBeenCalledWith('session.archive', { id: target.sessionId, workspace: project.path, archived: false })

    finishRestore()
    await restore
    expect(threads.value[0]?.archived).toBe(false)
  })

  it('rechecks each batch target before deleting and leaves newly archived tasks alone', async () => {
    const first = thread({ archived: true })
    const second = thread({ id: 'thread-b', sessionId: 'session-b', archived: true })
    const third = thread({ id: 'thread-c', sessionId: 'session-c' })
    const { actions, threads, request } = setup([first, second, third])
    confirmAction.mockImplementation(async () => {
      third.archived = true
      return true
    })
    request.mockImplementationOnce(async () => {
      threads.value = [first, { ...second, archived: false }, third]
      return { data: first.sessionId }
    })

    await actions.deleteArchivedTasks()

    expect(request).toHaveBeenCalledTimes(1)
    expect(request).toHaveBeenCalledWith('session.delete', { id: first.sessionId, requireArchived: true, workspace: project.path }, deletionOptions)
    expect(threads.value).toEqual([{ ...second, archived: false }, third])
  })
})

describe('project removal', () => {

  it('removes only the project registration and preserves its sessions, memory, and drafts', async () => {
    const projectThread = thread()
    const { actions, projects, threads, request, refreshProjectSessions } = setup([projectThread])
    saveTaskDraft(projectThread.id, 'unfinished message', [], [])
    confirmAction.mockResolvedValue(true)

    await actions.deleteProject(project)

    expect(refreshProjectSessions).toHaveBeenCalledWith(project)
    expect(confirmAction).toHaveBeenCalledWith({
      title: '移除项目',
      message: '从 SeekClaw 中移除项目“Project A”？本地项目文件、会话和记忆都会保留。',
      confirmLabel: '移除项目',
      danger: true
    })
    expect(request).toHaveBeenCalledTimes(1)
    expect(request).toHaveBeenCalledWith('project.remove', {
      id: project.id,
      keepSessions: true
    })
    expect(projects.value).toEqual([])
    expect(threads.value).toEqual([])
    expect(taskDrafts.get(projectThread.id)?.value).toBe('unfinished message')
  })

  it('rechecks running threads after confirmation before removing the project', async () => {
    const projectThread = thread()
    const { actions, projects, request } = setup([projectThread])
    confirmAction.mockImplementation(async () => {
      projectThread.running = true
      return true
    })

    await expect(actions.deleteProject(project)).rejects.toThrow(
      '请先停止该项目中正在运行的任务，再移除项目。'
    )

    expect(request).not.toHaveBeenCalled()
    expect(projects.value).toEqual([project])
  })
})
