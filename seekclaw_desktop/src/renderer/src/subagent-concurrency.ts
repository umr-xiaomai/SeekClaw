import { ref } from 'vue'
import type { DaemonMessage } from '../../shared/ipc'

export interface SubAgentConcurrencySnapshot {
  sessionLimit: number | null
  defaultLimit: number
  maxLimit: number
  running: number
  starting: number
  waiting?: number
  turnStarted: number | null
  turnStartLimit: number
}

type Request = (method: string, params: Record<string, unknown>) => Promise<Pick<DaemonMessage, 'data'>>

export function createSubAgentConcurrency(request: Request) {
  const snapshot = ref<SubAgentConcurrencySnapshot>()
  const saving = ref(false)
  const error = ref('')
  const loadError = ref('')
  let current: { params: Record<string, unknown>; refreshing: boolean; invalidated: boolean; revision: number } | undefined

  function setSession(id?: string, scope?: Record<string, unknown>): void {
    current = id ? { params: { ...scope, id }, refreshing: false, invalidated: false, revision: 0 } : undefined
    snapshot.value = undefined
    saving.value = false
    error.value = ''
    loadError.value = ''
  }

  async function refresh(): Promise<void> {
    const target = current
    if (!target) return
    if (target.refreshing || saving.value) {
      target.invalidated = true
      return
    }
    target.refreshing = true
    try {
      do {
        target.invalidated = false
        const revision = target.revision
        try {
          const result = await request('subagent.concurrency.get', target.params)
          if (current === target && revision === target.revision) {
            snapshot.value = JSON.parse(result.data) as SubAgentConcurrencySnapshot
            loadError.value = ''
          }
        } catch (err) {
          if (current === target && revision === target.revision) loadError.value = errorText(err)
        }
      } while (current === target && target.invalidated && !saving.value)
    } finally {
      target.refreshing = false
    }
  }

  async function setLimit(limit: number | null): Promise<void> {
    const target = current
    if (!target || !snapshot.value || saving.value || limit === snapshot.value.sessionLimit) return
    if (limit !== null && (!Number.isInteger(limit) || limit < 1 || limit > snapshot.value.maxLimit)) {
      error.value = `请输入 1 到 ${snapshot.value.maxLimit} 的整数`
      return
    }
    saving.value = true
    error.value = ''
    target.revision++
    try {
      const result = await request('subagent.concurrency.set', { ...target.params, limit })
      if (current === target) snapshot.value = JSON.parse(result.data) as SubAgentConcurrencySnapshot
    } catch (err) {
      if (current === target) error.value = errorText(err)
    } finally {
      if (current === target) {
        saving.value = false
        if (target.invalidated || error.value) void refresh()
      }
    }
  }

  function clearError(): void { error.value = '' }

  return { snapshot, saving, error, loadError, setSession, refresh, setLimit, clearError }
}

function errorText(error: unknown): string {
  return (error instanceof Error ? error.message : String(error))
    .replace(/^Error invoking remote method 'daemon:request': (?:Error: )?/, '')
}
