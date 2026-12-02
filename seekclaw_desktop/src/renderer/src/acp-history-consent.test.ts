import { describe, expect, it, vi } from 'vitest'
import { MAX_ACP_HISTORY_SELECTION, type AcpHistoryPreview } from '../../shared/acp'
import { restoreAcpHistoryDraft, useAcpHistoryConsent } from './acp-history-consent'

const initialPreview = {
  required: true,
  text: '默认历史',
  revision: 'default-revision',
  options: Array.from({ length: 10 }, (_, index) => ({ messageId: index + 1, preview: '旧轮次 ' + (index + 1) }))
} satisfies AcpHistoryPreview

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((settle) => { resolve = settle })
  return { promise, resolve }
}

describe('ACP history confirmation', () => {
  it('sends only the IDs and revision belonging to the displayed preview', async () => {
    const refreshed = deferred<AcpHistoryPreview>()
    const read = vi.fn<(_ids: number[]) => Promise<AcpHistoryPreview>>()
      .mockResolvedValueOnce(initialPreview)
      .mockReturnValueOnce(refreshed.promise)
    const controller = useAcpHistoryConsent()
    const consent = controller.reviewHistory(read, () => true)
    await Promise.resolve()
    expect(controller.historyReview.value?.preview).toEqual(initialPreview)

    controller.toggleHistoryOption(3)
    expect(controller.historyReview.value).toMatchObject({ selected: [3], loading: true, preview: undefined })
    controller.settleHistoryReview(true)
    expect(controller.historyReview.value).toBeDefined()

    refreshed.resolve({ ...initialPreview, text: '请求的确切历史\n用户：旧轮次 3', revision: 'selected-revision' })
    await Promise.resolve()
    expect(controller.historyReview.value?.preview?.text).toBe('请求的确切历史\n用户：旧轮次 3')
    controller.settleHistoryReview(true)
    expect(read.mock.calls).toEqual([[[]], [[3]]])
    expect(await consent).toEqual({ acpHistoryMessageIds: [3], acpHistoryRevision: 'selected-revision' })
  })

  it('ignores a refreshed preview that arrives after cancellation', async () => {
    const refreshed = deferred<AcpHistoryPreview>()
    const read = vi.fn<(_ids: number[]) => Promise<AcpHistoryPreview>>()
      .mockResolvedValueOnce(initialPreview)
      .mockReturnValueOnce(refreshed.promise)
    const controller = useAcpHistoryConsent()
    const consent = controller.reviewHistory(read, () => true)
    await Promise.resolve()
    controller.toggleHistoryOption(3)
    controller.settleHistoryReview(false)
    expect(await consent).toBeUndefined()
    refreshed.resolve(initialPreview)
    await Promise.resolve()
    expect(controller.historyReview.value).toBeUndefined()
  })

  it('blocks unavailable IDs and a ninth selection and refetches when a selection is removed', async () => {
    const read = vi.fn(async (ids: number[]) => ({ ...initialPreview, revision: ids.join(',') || 'default' }))
    const controller = useAcpHistoryConsent()
    const consent = controller.reviewHistory(read, () => true)
    await Promise.resolve()
    for (let id = MAX_ACP_HISTORY_SELECTION; id > 0; id--) {
      controller.toggleHistoryOption(id)
      await Promise.resolve()
    }
    controller.toggleHistoryOption(9)
    controller.toggleHistoryOption(500)
    const eight = Array.from({ length: MAX_ACP_HISTORY_SELECTION }, (_, index) => index + 1)
    expect(controller.historyReview.value?.selected).toEqual(eight)
    expect(read).toHaveBeenCalledTimes(MAX_ACP_HISTORY_SELECTION + 1)
    controller.toggleHistoryOption(2)
    await Promise.resolve()
    const selected = eight.filter((id) => id !== 2)
    expect(read).toHaveBeenLastCalledWith(selected)
    controller.settleHistoryReview(true)
    expect(await consent).toEqual({ acpHistoryMessageIds: selected, acpHistoryRevision: selected.join(',') })
  })

  it('submits no consent for a session that requires no history and binds an empty selection for default history', async () => {
    const controller = useAcpHistoryConsent()
    expect(await controller.reviewHistory(async () => ({ required: false }), () => true)).toEqual({})
    expect(controller.historyReview.value).toBeUndefined()
    const consent = controller.reviewHistory(async () => ({ ...initialPreview, options: [] }), () => true)
    await Promise.resolve()
    controller.settleHistoryReview(true)
    expect(await consent).toEqual({ acpHistoryMessageIds: [], acpHistoryRevision: initialPreview.revision })
  })

  it('restores the original draft and keeps work typed while the request was pending', () => {
    const image = { id: 'image', name: 'capture.png', mediaType: 'image/png', data: 'AA==', sizeBytes: 1 }
    const file = { id: 'file', name: 'notes.txt', path: '/draft/notes.txt', sizeBytes: 10, extension: '.txt' }
    const submitted = { value: '  原始草稿  \n', images: [image], files: [file] }
    expect(restoreAcpHistoryDraft(submitted)).toEqual(submitted)
    const newerImage = { ...image, id: 'new-image' }
    expect(restoreAcpHistoryDraft(submitted, { value: '新的内容', images: [image, newerImage], files: [] })).toEqual({
      value: submitted.value + '\n\n新的内容', images: [image, newerImage], files: [file]
    })
  })
})
