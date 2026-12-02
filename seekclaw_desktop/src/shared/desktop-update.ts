export type DesktopUpdateState = 'hidden' | 'available' | 'downloading' | 'installing' | 'failed'

export type DesktopUpdateCheckResult = 'available' | 'current' | 'failed' | 'unsupported' | 'busy'

export interface DesktopUpdateApi {
  status(): Promise<DesktopUpdateState>
  check(): Promise<DesktopUpdateCheckResult>
  install(): Promise<void>
  onState(listener: (state: DesktopUpdateState) => void): () => void
}
