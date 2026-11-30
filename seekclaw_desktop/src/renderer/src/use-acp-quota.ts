import { onScopeDispose, ref, shallowRef, watch } from 'vue'
import type { AcpQuotaGroup, AcpQuotaLimit, AcpQuotaSnapshot } from '@shared/acp-quota'
import type { AcpQuotaState } from './optional-acp'

const freshForMs = 45_000
const retryAfterMs = 10_000
const unavailableMessage = '暂时无法读取模型额度。稍后重新打开可重试。'
// Display only diagnostics produced by the quota RPC itself. Never expose CLI output.
const quotaDetails = new Map([
  ['Antigravity 额度暂不可用', 'Antigravity 额度暂不可用'],
  ['Antigravity quota is unavailable.', 'Antigravity 额度暂不可用'],
  ['Antigravity CLI or its workspace is unavailable.', 'Antigravity CLI 或工作目录暂不可用。'],
  ['This Antigravity CLI version does not support quota lookup.', '当前 Antigravity CLI 版本不支持查询额度。'],
  ['Antigravity CLI could not report quota.', 'Antigravity CLI 未能上报额度。'],
  ['Antigravity CLI returned no supported quota data.', 'Antigravity CLI 未返回可读取的额度。'],
  ['Antigravity quota lookup timed out.', '读取 Antigravity 额度超时。稍后重新打开可重试。']
])

function record(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function decodeQuota(value: unknown): AcpQuotaSnapshot {
  if (!record(value) || !Array.isArray(value.groups)) throw new Error(unavailableMessage)
  const groups: AcpQuotaGroup[] = []
  for (const group of value.groups) {
    if (!record(group) || typeof group.label !== 'string' || !Array.isArray(group.models) || !Array.isArray(group.limits)) continue
    const limits: AcpQuotaLimit[] = []
    for (const limit of group.limits) {
      if (!record(limit) || (limit.kind !== 'weekly' && limit.kind !== 'fiveHour')) continue
      limits.push({
        kind: limit.kind,
        remainingPercent: typeof limit.remainingPercent === 'number' && Number.isFinite(limit.remainingPercent)
          && limit.remainingPercent >= 0 && limit.remainingPercent <= 100 ? limit.remainingPercent : undefined,
        resetsAt: typeof limit.resetsAt === 'number' && Number.isSafeInteger(limit.resetsAt) ? limit.resetsAt : undefined,
        disabled: limit.disabled === true
      })
    }
    groups.push({ label: group.label, models: group.models.filter((model): model is string => typeof model === 'string'), limits })
  }
  if (!groups.length) throw new QuotaUnavailable(typeof value.detail === 'string' ? quotaDetails.get(value.detail) : undefined)
  return { groups }
}

class QuotaUnavailable extends Error {}

export function useAcpQuota(getScope: () => string | undefined): AcpQuotaState {
  const snapshot = shallowRef<AcpQuotaSnapshot>()
  const loading = ref(false)
  const error = ref<string>()
  const updatedAt = ref<number>()
  let generation = 0
  let freshUntil = 0
  let request: Promise<void> | undefined

  function clear(): void {
    generation++
    freshUntil = 0
    request = undefined
    snapshot.value = undefined
    updatedAt.value = undefined
    loading.value = false
    error.value = undefined
  }

  function refresh(): Promise<void> | undefined {
    const scope = getScope()
    if (!scope || Date.now() < freshUntil) return
    if (request) return request
    const current = generation
    const accepts = () => current === generation && getScope() === scope
    loading.value = true
    error.value = undefined
    request = Promise.resolve().then(async () => {
      if (!accepts()) return
      const response = await window.seekclaw.daemon.request('acp.quota', { global: true }, { timeoutMs: 20_000 })
      if (!accepts()) return
      snapshot.value = decodeQuota(Array.isArray(response.details?.groups) ? response.details : JSON.parse(response.data))
      updatedAt.value = Date.now()
      freshUntil = updatedAt.value + freshForMs
    }).catch((failure: unknown) => {
      if (!accepts()) return
      error.value = failure instanceof QuotaUnavailable && failure.message ? failure.message : unavailableMessage
      freshUntil = Date.now() + retryAfterMs
    }).finally(() => {
      if (!accepts()) return
      request = undefined
      loading.value = false
    })
    return request
  }

  function invalidate(): void {
    clear()
    void refresh()
  }

  watch(getScope, invalidate, { immediate: true, flush: 'sync' })
  onScopeDispose(clear)
  return { snapshot, loading, error, updatedAt, refresh, invalidate }
}
