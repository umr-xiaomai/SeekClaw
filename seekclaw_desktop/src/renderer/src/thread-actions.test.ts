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

  return { actions, projects, threads, request, refreshProjectSessions }
}

beforeEach(() => {
  confirmAction.mockReset()
  taskDrafts.clear()
})

describe('permanent deletion', () => {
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

    expect(confirmAction).toHaveBeenCalledWith(expect.objectContaining({ danger: true }))
    expect(request).toHaveBeenCalledWith('session.delete', { id: target.sessionId, workspace: project.path })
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
    expect(request).toHaveBeenCalledWith('session.delete', { id: first.sessionId, workspace: project.path })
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
