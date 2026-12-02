import { ref } from 'vue'
import { MAX_ACP_HISTORY_SELECTION, type AcpHistoryOption, type AcpHistoryPreview } from '../../shared/acp'
import type { ComposerDraft } from './composer-drafts'

export interface AcpHistoryConsent {
  acpHistoryMessageIds?: number[]
  acpHistoryRevision?: string
}

type RequiredPreview = Extract<AcpHistoryPreview, { required: true }>
type ReadPreview = (messageIds: number[]) => Promise<AcpHistoryPreview>

interface HistoryReview {
  options: AcpHistoryOption[]
  selected: number[]
  preview?: RequiredPreview
  loading: boolean
  error: string
}

interface PendingReview {
  read: ReadPreview
  isCurrent: () => boolean
  resolve: (consent?: AcpHistoryConsent) => void
}

export function useAcpHistoryConsent() {
  const historyReview = ref<HistoryReview>()
  let pending: PendingReview | undefined

  async function reviewHistory(read: ReadPreview, isCurrent: () => boolean): Promise<AcpHistoryConsent | undefined> {
    const preview = await read([])
    if (!isCurrent()) return
    if (!preview.required) return {}
    return new Promise((resolve) => {
      pending = { read, isCurrent, resolve }
      historyReview.value = { options: preview.options, selected: [], preview, loading: false, error: '' }
    })
  }

  function settleHistoryReview(confirmed: boolean): void {
    const review = historyReview.value
    const request = pending
    if (!review || !request || (confirmed && (!review.preview || review.loading))) return
    const consent = confirmed && review.preview && request.isCurrent() ? {
      acpHistoryMessageIds: [...review.selected], acpHistoryRevision: review.preview.revision
    } : undefined
    pending = undefined
    historyReview.value = undefined
    request.resolve(consent)
  }

  async function refreshHistoryReview(): Promise<void> {
    const review = historyReview.value
    const request = pending
    if (!review || !request || review.loading) return
    if (!request.isCurrent()) {
      settleHistoryReview(false)
      return
    }
    review.preview = undefined
    review.loading = true
    review.error = ''
    try {
      const preview = await request.read([...review.selected])
      if (pending !== request) return
      if (!request.isCurrent()) {
        settleHistoryReview(false)
        return
      }
      if (!preview.required) {
        review.error = 'Antigravity 会话状态已变化。请取消后重新发送。'
        return
      }
      review.preview = preview
    } catch (error) {
      if (pending === request) review.error = error instanceof Error ? error.message : String(error)
    } finally {
      review.loading = false
    }
  }

  function toggleHistoryOption(messageId: number): void {
    const review = historyReview.value
    if (!review || review.loading || !review.options.some((option) => option.messageId === messageId)) return
    if (review.selected.includes(messageId)) {
      review.selected = review.selected.filter((id) => id !== messageId)
    } else {
      if (review.selected.length === MAX_ACP_HISTORY_SELECTION) return
      review.selected = [...review.selected, messageId].sort((left, right) => left - right)
    }
    void refreshHistoryReview()
  }

  return { historyReview, reviewHistory, settleHistoryReview, toggleHistoryOption, refreshHistoryReview }
}

/** Keep text and attachments typed while the rejected ACP request was in flight. */
export function restoreAcpHistoryDraft(submitted: ComposerDraft, newer?: ComposerDraft): ComposerDraft {
  if (!newer) return submitted
  const texts = [submitted.value]
  if (newer.value.trim() && newer.value !== submitted.value) texts.push(newer.value)
  return {
    value: texts.filter((value) => value.trim()).join('\n\n'),
    images: [...submitted.images, ...newer.images.filter((image) => !submitted.images.some(({ id }) => id === image.id))],
    files: [...submitted.files, ...newer.files.filter((file) => !submitted.files.some(({ id }) => id === file.id))]
  }
}
