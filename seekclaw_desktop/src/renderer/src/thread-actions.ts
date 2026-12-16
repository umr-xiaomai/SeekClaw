import { reactive, type Ref } from 'vue'
import type { DaemonState } from '../../shared/ipc'
import type { ProjectItem, ThreadItem } from './types'
import { confirmAction } from './confirmation'
import { daemonErrorDetail, sessionScope } from './app-helpers'
import { taskDrafts } from './composer-drafts'
import { forgetInputs, inputKey } from './local-inputs'

export interface ThreadActionsContext {
  projects: Ref<ProjectItem[]>
  threads: Ref<ThreadItem[]>
  activeThreadId: Ref<string>
  selectedProjectId: Ref<string>
  taskSettingsThreadId: Ref<string>
  daemonState: Ref<DaemonState>
  conversationLoading: Ref<boolean>
  conversationLoadError: Ref<string>
  conversationSelectionToken: { value: number }
  selectThread: (id: string) => Promise<void> | void
  refreshProjectSessions: (project: ProjectItem) => Promise<void>
  reconnectDaemon: () => Promise<void>
}

type TaskIdentity = Pick<ThreadItem, 'id' | 'sessionId' | 'projectId'>

export interface ArchiveDeletion {
  phase: 'idle' | 'confirming' | 'deleting'
  failures: Map<string, string>
}

function deletionError(error: unknown): string {
  const message = daemonErrorDetail(error)
  if (message.startsWith("Archive this task's worktree")) return '当前后台版本不支持强制删除工作树，请更新并重启 SeekClaw。'
  if (message.startsWith('Stop active command sessions')) return '请先停止该任务正在运行的命令和子代理。'
  return message || '删除失败，请重试。'
}

export function createThreadActions(context: ThreadActionsContext) {
  const {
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
  } = context
  const pendingArchiveActions = new Set<string>()
  const archiveDeletion = reactive<ArchiveDeletion>({ phase: 'idle', failures: new Map() })

  function chooseAfterRemoval(projectId?: string): void {
    // The selected task is about to change; stale session reads must not update
    // the loading state for the replacement task.
    conversationSelectionToken.value++
    conversationLoading.value = false
    conversationLoadError.value = ''
    const fallback = threads.value
      .filter((thread) => thread.projectId === projectId && !thread.archived && Boolean(thread.sessionId || thread.messages.length > 0 || thread.running))
      .sort((left, right) => right.updatedAt - left.updatedAt)[0]
    if (fallback) {
      void selectThread(fallback.id)
      return
    }
    activeThreadId.value = ''
    selectedProjectId.value = projectId ?? ''
  }

  async function archiveTask(thread: ThreadItem): Promise<void> {
    const project = projects.value.find((item) => item.id === thread.projectId)
    if ((thread.projectId && !project) || thread.running) return
    if (thread.sessionId) {
      await window.seekclaw.daemon.request('session.archive', {
        id: thread.sessionId,
        ...sessionScope(thread, project),
        archived: true
      })
      thread.archived = true
    } else {
      threads.value = threads.value.filter((item) => item.id !== thread.id)
    }
    taskSettingsThreadId.value = ''
    if (activeThreadId.value === thread.id) chooseAfterRemoval(project?.id)
  }

  function findCurrentTask(target: TaskIdentity): ThreadItem | undefined {
    return threads.value.find((thread) =>
      thread.id === target.id && thread.sessionId === target.sessionId && thread.projectId === target.projectId)
  }

  function getArchivedTask(target: TaskIdentity) {
    const thread = findCurrentTask(target)
    if (!thread?.archived || thread.running || pendingArchiveActions.has(thread.id)) return
    const project = projects.value.find((item) => item.id === thread.projectId)
    if (thread.projectId && !project) return
    return { thread, project }
  }

  async function restoreTask(target: ThreadItem): Promise<void> {
    const current = getArchivedTask(target)
    if (!current?.thread.sessionId) return
    const { thread, project } = current
    const { id, sessionId, projectId } = thread
    pendingArchiveActions.add(id)
    try {
      await window.seekclaw.daemon.request('session.archive', {
        id: sessionId,
        ...sessionScope(thread, project),
        archived: false
      })
      const restored = findCurrentTask({ id, sessionId, projectId })
      if (restored) {
        restored.archived = false
        restored.updatedAt = Date.now()
        archiveDeletion.failures.delete(id)
      }
      taskSettingsThreadId.value = ''
    } finally {
      pendingArchiveActions.delete(id)
    }
  }

  async function archiveProjectTasks(project: ProjectItem): Promise<void> {
    if (!project.loaded) await refreshProjectSessions(project).catch(() => undefined)
    const targets = threads.value.filter((thread) => thread.projectId === project.id && !thread.archived)
    if (targets.length === 0 || targets.some((thread) => thread.running)) return
    if (!await confirmAction({
      title: '归档聊天',
      message: `归档项目“${project.name}”的全部 ${targets.length} 个会话？`,
      confirmLabel: '全部归档'
    })) return

    const activeAffected = targets.some((thread) => thread.id === activeThreadId.value)
    for (const thread of targets) {
      if (thread.sessionId) {
        await window.seekclaw.daemon.request('session.archive', {
          id: thread.sessionId,
          workspace: project.path,
          archived: true
        })
        thread.archived = true
      } else {
        threads.value = threads.value.filter((item) => item.id !== thread.id)
      }
    }
    if (activeAffected) chooseAfterRemoval(project.id)
  }

  async function archiveGlobalTasks(): Promise<void> {
    const targets = threads.value.filter((thread) => !thread.projectId && !thread.archived)
    if (targets.length === 0 || targets.some((thread) => thread.running)) return
    if (!await confirmAction({
      title: '归档任务',
      message: `归档全部 ${targets.length} 个任务？`,
      confirmLabel: '全部归档'
    })) return

    const activeAffected = targets.some((thread) => thread.id === activeThreadId.value)
    for (const thread of targets) {
      if (thread.sessionId) {
        await window.seekclaw.daemon.request('session.archive', {
          id: thread.sessionId,
          global: true,
          archived: true
        })
        thread.archived = true
      } else {
        threads.value = threads.value.filter((item) => item.id !== thread.id)
      }
    }
    if (activeAffected) chooseAfterRemoval()
  }

  async function removeArchivedTask(target: TaskIdentity): Promise<boolean> {
    // Confirmation and earlier deletes in a batch can outlive the archived state.
    const current = getArchivedTask(target)
    if (!current) {
      const thread = findCurrentTask(target)
      if (!thread?.archived || pendingArchiveActions.has(target.id)) return false
      throw new Error(thread.running ? '请先停止正在运行的任务。' : '找不到该任务所属的项目。')
    }
    const { thread, project } = current
    pendingArchiveActions.add(thread.id)
    try {
      if (thread.sessionId) {
        await window.seekclaw.daemon.request('session.delete', {
          id: thread.sessionId,
          requireArchived: true,
          ...sessionScope(thread, project)
        }, { timeoutMs: 5 * 60_000 })
      }
      for (const key of new Set([thread.id, inputKey(thread)])) {
        taskDrafts.delete(key)
        forgetInputs(key)
      }
      threads.value = threads.value.filter((item) => item.id !== thread.id)
      if (taskSettingsThreadId.value === thread.id) taskSettingsThreadId.value = ''
      return true
    } finally {
      pendingArchiveActions.delete(thread.id)
    }
  }

  async function confirmDeletion(targets: TaskIdentity[], subject: string, bulk: boolean): Promise<void> {
    if (archiveDeletion.phase !== 'idle') return
    archiveDeletion.phase = 'confirming'
    let removedActive: TaskIdentity | undefined
    try {
      if (!await confirmAction({
        title: bulk ? '清空已归档任务' : '删除任务',
        message: `永久删除${subject}？关联工作树及其未提交的更改和快照也会一并删除，无法撤销。`,
        confirmLabel: bulk ? '全部强制删除' : '强制删除',
        danger: true
      })) return
      archiveDeletion.phase = 'deleting'
      for (const target of targets) {
        archiveDeletion.failures.delete(target.id)
        try {
          if (await removeArchivedTask(target) && target.id === activeThreadId.value) removedActive = target
        } catch (error) {
          archiveDeletion.failures.set(target.id, deletionError(error))
        }
      }
    } finally {
      archiveDeletion.phase = 'idle'
      if (removedActive && activeThreadId.value === removedActive.id) {
        activeThreadId.value = ''
        chooseAfterRemoval(removedActive.projectId)
      }
    }
  }

  async function deleteTask({ id, sessionId, projectId }: ThreadItem): Promise<void> {
    const target = { id, sessionId, projectId }
    const current = findCurrentTask(target)
    if (!current?.archived || pendingArchiveActions.has(id)) return
    await confirmDeletion([target], `任务“${current.title}”`, false)
  }

  async function deleteArchivedTasks(): Promise<void> {
    const archived = threads.value.filter((thread) => thread.archived)
    if (archived.length === 0) return
    const targets = archived.map(({ id, sessionId, projectId }) => ({ id, sessionId, projectId }))
    await confirmDeletion(targets, `全部 ${targets.length} 个已归档任务`, true)
  }

  async function deleteProject(project: ProjectItem): Promise<void> {
    const runningError = '请先停止该项目中正在运行的任务，再移除项目。'
    if (threads.value.some((thread) => thread.projectId === project.id && thread.running)) {
      throw new Error(runningError)
    }
    if (!daemonState.value.connected) {
      await reconnectDaemon()
      if (!daemonState.value.connected) {
        throw new Error(daemonState.value.error || '无法连接 SeekClaw Runtime，请重新连接后再移除项目。')
      }
    }
    await refreshProjectSessions(project)
    const targets = threads.value.filter((thread) => thread.projectId === project.id)
    if (targets.some((thread) => thread.running)) {
      throw new Error(runningError)
    }
    if (!await confirmAction({
      title: '移除项目',
      message: `从 SeekClaw 中移除项目“${project.name}”？本地项目文件、会话和记忆都会保留。`,
      confirmLabel: '移除项目',
      danger: true
    })) return
    if (threads.value.some((thread) => thread.projectId === project.id && thread.running)) {
      throw new Error(runningError)
    }

    try {
      await window.seekclaw.daemon.request('project.remove', { id: project.id, keepSessions: true })
    } catch (error) {
      await refreshProjectSessions(project).catch(() => undefined)
      throw error
    }

    const removedThreads = threads.value.filter((thread) => thread.projectId === project.id)
    const activeAffected = removedThreads.some((thread) => thread.id === activeThreadId.value)
    projects.value = projects.value.filter((item) => item.id !== project.id)
    threads.value = threads.value.filter((thread) => thread.projectId !== project.id)
    if (removedThreads.some((thread) => thread.id === taskSettingsThreadId.value)) taskSettingsThreadId.value = ''
    if (activeAffected) activeThreadId.value = ''
    if (selectedProjectId.value === project.id) selectedProjectId.value = projects.value[0]?.id ?? ''
    if (!threads.value.some((thread) => thread.id === activeThreadId.value)) {
      activeThreadId.value = ''
      chooseAfterRemoval(selectedProjectId.value || undefined)
    }
  }

  return {
    chooseAfterRemoval,
    archiveTask,
    restoreTask,
    archiveProjectTasks,
    archiveGlobalTasks,
    archiveDeletion,
    deleteTask,
    deleteArchivedTasks,
    deleteProject
  }
}
