import { ref, type Component, type Ref } from 'vue'
import type { AcpStatus } from '@shared/acp'
import type { AcpQuotaSnapshot } from '@shared/acp-quota'

export interface AcpSettingsProps {
  status?: AcpStatus
  connected: boolean
}

export interface AcpQuotaPopoverProps {
  snapshot?: AcpQuotaSnapshot
  selectedModelId?: string
  selectedModelName?: string
  loading?: boolean
  disabled?: boolean
  error?: string
  updatedAt?: number
  contextKey?: string
}

export interface AcpQuotaState {
  snapshot: Ref<AcpQuotaSnapshot | undefined>
  loading: Ref<boolean>
  error: Ref<string | undefined>
  updatedAt: Ref<number | undefined>
  refresh(): Promise<void> | undefined
  invalidate(): void
}

// An exact glob match is optional even when the implementation file is absent.
export const AntigravitySettings = __SEEKCLAW_ENABLE_ACP__
  ? import.meta.glob<Component<AcpSettingsProps & { onChange?: (status: AcpStatus) => void }>>(
    './components/AntigravitySettings.vue', { eager: true, import: 'default' }
  )['./components/AntigravitySettings.vue']
  : undefined

export const AcpQuotaPopover = __SEEKCLAW_ENABLE_ACP__
  ? import.meta.glob<Component<AcpQuotaPopoverProps & { onRefresh?: () => void }>>(
    './components/AcpQuotaPopover.vue', { eager: true, import: 'default' }
  )['./components/AcpQuotaPopover.vue']
  : undefined

const createQuotaState = __SEEKCLAW_ENABLE_ACP__
  ? import.meta.glob<(getScope: () => string | undefined) => AcpQuotaState>(
    './use-acp-quota.ts', { eager: true, import: 'useAcpQuota' }
  )['./use-acp-quota.ts']
  : undefined

export function useAcpQuota(getScope: () => string | undefined): AcpQuotaState {
  return createQuotaState?.(getScope) ?? {
    snapshot: ref<AcpQuotaSnapshot>(),
    loading: ref(false),
    error: ref<string>(),
    updatedAt: ref<number>(),
    refresh: () => undefined,
    invalidate: () => {}
  }
}
