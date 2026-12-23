interface ScrollTarget {
  scrollHeight: number
  scrollTop: number
  scrollTo(options: ScrollToOptions): void
}

export const HISTORY_LOAD_THRESHOLD = 160

export function approachingHistoryStart(top: number, previousTop: number): boolean {
  return top <= HISTORY_LOAD_THRESHOLD && top < previousTop
}

export function restoreHistoryScrollTop(scrollHeight: number, distanceFromEnd: number): number {
  if (!Number.isFinite(scrollHeight) || !Number.isFinite(distanceFromEnd)) return 0
  return Math.max(0, scrollHeight - Math.max(0, distanceFromEnd))
}

/** The virtual list can unmount the visible message while it measures an older page. */
export function captureHistoryPosition(area: HTMLElement) {
  const distanceFromEnd = area.scrollHeight - area.scrollTop
  const viewport = area.getBoundingClientRect()
  const message = Array.from(area.querySelectorAll<HTMLElement>('.message[id]')).find(item => {
    const rect = item.getBoundingClientRect()
    return rect.bottom > viewport.top && rect.top < viewport.bottom && rect.height > 0
  })
  const id = message?.id
  const turnId = message?.closest<HTMLElement>('.virtual-message')?.dataset.turnId
  const offset = message ? message.getBoundingClientRect().top - viewport.top : 0
  return {
    distanceFromEnd,
    anchor: id ? { id, turnId, offset } : undefined,
    alignMessage() {
      if (!id) return false
      const target = area.querySelector<HTMLElement>('#' + CSS.escape(id))
      if (!target?.getClientRects().length) return false
      area.scrollTop += target.getBoundingClientRect().top - area.getBoundingClientRect().top - offset
      return true
    }
  }
}

// At the upper edge (including a page shorter than the viewport) there is no scroll event.
export function historyStartInput(load: () => void, threshold = HISTORY_LOAD_THRESHOLD) {
  let touchY: number | undefined
  return {
    wheelPassive(event: WheelEvent) {
      if (event.deltaY < 0 && !event.ctrlKey && (event.currentTarget as HTMLElement).scrollTop <= threshold) load()
    },
    keydown(event: KeyboardEvent) {
      if (event.target === event.currentTarget && ['ArrowUp', 'PageUp', 'Home'].includes(event.key)
        && (event.currentTarget as HTMLElement).scrollTop <= threshold) load()
    },
    touchstartPassive(event: TouchEvent) {
      touchY = event.touches.length === 1 ? event.touches[0]?.clientY : undefined
    },
    touchmovePassive(event: TouchEvent) {
      if (touchY === undefined || event.touches.length !== 1 || event.touches[0]!.clientY - touchY < 24) return
      touchY = undefined
      if ((event.currentTarget as HTMLElement).scrollTop <= threshold) load()
    }
  }
}

interface ConversationScrollOptions {
  element: () => ScrollTarget | null
  shouldFollow: () => boolean
  onPosition: (top: number) => void
  afterRender: () => Promise<unknown>
  requestFrame: (callback: FrameRequestCallback) => number
  cancelFrame: (handle: number) => void
}

/** Batches stream updates into one scroll after rendering, using the latest layout. */
export function createConversationScroller(options: ConversationScrollOptions) {
  let pending: Promise<void> | null = null
  let settle: (() => void) | undefined
  let frame: number | undefined
  let forced = false
  let smooth = true
  let disposed = false

  function finish(): void {
    pending = null
    forced = false
    smooth = true
    const resolve = settle
    settle = undefined
    resolve?.()
  }

  function applyBottomScroll(animate: boolean, force: boolean): void {
    if (disposed || (!force && !options.shouldFollow())) return
    const element = options.element()
    if (!element) return
    element.scrollTo({ top: element.scrollHeight, behavior: animate ? 'smooth' : 'instant' })
    // A user scroll can be coalesced with the pending native scroll event.
    if (!animate) options.onPosition(element.scrollTop)
  }

  function maintainBottomOnResize(): void {
    applyBottomScroll(false, false)
  }

  function scrollToBottom(animate = false, force = false): Promise<void> {
    if (disposed) return Promise.resolve()
    forced ||= force
    smooth &&= animate
    if (pending) return pending
    pending = new Promise<void>((resolve) => { settle = resolve })
    const completion = pending
    void options.afterRender().then(() => {
      if (disposed) return
      frame = options.requestFrame(() => {
        frame = undefined
        applyBottomScroll(smooth, forced)
        finish()
      })
    })
    return completion
  }

  function dispose(): void {
    disposed = true
    if (frame !== undefined) options.cancelFrame(frame)
    finish()
  }

  return { scrollToBottom, maintainBottomOnResize, dispose }
}
