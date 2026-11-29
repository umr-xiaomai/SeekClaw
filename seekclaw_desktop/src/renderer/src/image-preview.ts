export const DEFAULT_IMAGE_PREVIEW_WIDTH = 560
export const MIN_IMAGE_PREVIEW_WIDTH = 280
export const MAX_IMAGE_PREVIEW_WIDTH = 1400

export const IMAGE_PREVIEW_REQUEST = 'seekclaw:image-preview-open'

export interface ImagePreviewRequest {
  src: string
  name: string
  trigger?: HTMLElement
}

export function isImagePreviewSource(src: unknown): src is string {
  return typeof src === 'string' && /^data:image\/[a-z0-9.+-]+;base64,/i.test(src)
}

export function requestImagePreview(src: string | undefined, name: string, event: Event): void {
  if (!isImagePreviewSource(src)) return
  const trigger = event.currentTarget instanceof HTMLElement ? event.currentTarget : undefined
  window.dispatchEvent(new CustomEvent<ImagePreviewRequest>(IMAGE_PREVIEW_REQUEST, {
    detail: { src, name, trigger }
  }))
}
