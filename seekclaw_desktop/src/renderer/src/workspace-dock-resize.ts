import { onBeforeUnmount, ref } from 'vue'

export type DockResizePhase = 'preview' | 'commit' | 'cancel'

type DockResizeOptions = {
  element: () => HTMLElement | null | undefined
  defaultWidth: number
  resize: (width: number, phase: DockResizePhase) => void
  canStart?: () => boolean
  closeBelow?: number
  close?: () => void
}

export function useWorkspaceDockResize(options: DockResizeOptions) {
  const resizing = ref(false)
  let drag: {
    handle: HTMLElement
    pointerId: number
    startX: number
    startWidth: number
    width: number | null
  } | null = null
  let frame: number | null = null

  function cleanUp(): void {
    if (!drag) return
    const { handle, pointerId } = drag
    drag = null
    resizing.value = false
    if (frame !== null) cancelAnimationFrame(frame)
    frame = null
    window.removeEventListener('pointermove', move)
    window.removeEventListener('pointerup', finish)
    window.removeEventListener('pointercancel', cancel)
    handle.removeEventListener('lostpointercapture', cancel)
    if (handle.hasPointerCapture(pointerId)) handle.releasePointerCapture(pointerId)
    document.body.classList.remove('is-resizing-git-panel')
  }

  function cancel(event?: PointerEvent): void {
    if (!drag || (event && event.pointerId !== drag.pointerId)) return
    const width = drag.width
    cleanUp()
    if (width !== null) options.resize(width, 'cancel')
  }

  function move(event: PointerEvent): void {
    if (!drag || event.pointerId !== drag.pointerId) return
    const width = Math.round(drag.startWidth + drag.startX - event.clientX)
    if (width === drag.width || (drag.width === null && width === drag.startWidth)) return
    if (options.closeBelow !== undefined && width <= options.closeBelow) {
      cancel()
      options.close?.()
      return
    }
    drag.width = width
    if (frame !== null) return
    frame = requestAnimationFrame(() => {
      frame = null
      if (drag?.width != null) options.resize(drag.width, 'preview')
    })
  }

  function finish(event: PointerEvent): void {
    if (!drag || event.pointerId !== drag.pointerId) return
    move(event)
    const width = drag?.width
    cleanUp()
    if (width != null) options.resize(width, 'commit')
  }

  function startResize(event: PointerEvent): void {
    if (event.button !== 0 || drag || options.canStart?.() === false) return
    const element = options.element()
    if (!element) return
    event.preventDefault()
    const handle = event.currentTarget as HTMLElement
    drag = {
      handle,
      pointerId: event.pointerId,
      startX: event.clientX,
      startWidth: Math.round(element.getBoundingClientRect().width),
      width: null
    }
    handle.setPointerCapture(event.pointerId)
    handle.addEventListener('lostpointercapture', cancel)
    window.addEventListener('pointermove', move)
    window.addEventListener('pointerup', finish)
    window.addEventListener('pointercancel', cancel)
    resizing.value = true
    document.body.classList.add('is-resizing-git-panel')
  }

  function resetPanelWidth(): void {
    options.resize(options.defaultWidth, 'commit')
  }

  // A keyed replacement may already be rendering a different conversation.
  // Its owner clears the preview on key changes; unmount must not emit a resize.
  onBeforeUnmount(cleanUp)
  return { resizing, startResize, resetPanelWidth, cancel }
}
