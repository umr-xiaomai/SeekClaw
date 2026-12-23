import { describe, expect, it, vi } from 'vitest'
import {
  approachingHistoryStart,
  createConversationScroller,
  HISTORY_LOAD_THRESHOLD,
  historyStartInput,
  restoreHistoryScrollTop
} from './conversation-scroll'

function setup() {
  let follow = true
  let nextFrame: FrameRequestCallback | undefined
  const target = { scrollHeight: 100, scrollTop: 0, scrollTo: vi.fn() }
  const onPosition = vi.fn()
  const cancelFrame = vi.fn()
  const scroller = createConversationScroller({
    element: () => target,
    shouldFollow: () => follow,
    onPosition,
    afterRender: () => Promise.resolve(),
    requestFrame: (callback) => { nextFrame = callback; return 1 },
    cancelFrame
  })
  return {
    ...scroller, target, cancelFrame, onPosition,
    setFollow: (value: boolean) => { follow = value },
    flush: async () => { await Promise.resolve(); nextFrame?.(0); nextFrame = undefined }
  }
}

describe('older history loading', () => {
  it('only requests a page on an upward movement near the start', () => {
    expect(approachingHistoryStart(161, 300)).toBe(false)
    expect(approachingHistoryStart(160, 300)).toBe(true)
    expect(approachingHistoryStart(0, 20)).toBe(true)
    expect(approachingHistoryStart(0, 0)).toBe(false)
    expect(approachingHistoryStart(48, 0)).toBe(false)
  })

  it('accepts upward input near the start even when the current page does not scroll', () => {
    const load = vi.fn()
    const input = historyStartInput(load)
    const area = { scrollTop: 0 }
    const wheel = (deltaY: number, ctrlKey = false) => input.wheelPassive({ currentTarget: area, deltaY, ctrlKey } as unknown as WheelEvent)
    wheel(12)
    wheel(-12, true)
    expect(load).not.toHaveBeenCalled()
    wheel(-12)
    input.keydown({ currentTarget: area, target: area, key: 'PageUp' } as unknown as KeyboardEvent)
    const touch = (clientY: number) => ({ currentTarget: area, touches: [{ clientY }] }) as unknown as TouchEvent
    input.touchstartPassive(touch(50))
    input.touchmovePassive(touch(80))
    input.touchmovePassive(touch(100))
    expect(load).toHaveBeenCalledTimes(3)
    area.scrollTop = 80
    wheel(-12)
    expect(load).toHaveBeenCalledTimes(4)
    area.scrollTop = HISTORY_LOAD_THRESHOLD + 1
    wheel(-12)
    expect(load).toHaveBeenCalledTimes(4)
  })

  it('restores distance from the end without allowing a negative scroll offset', () => {
    expect(restoreHistoryScrollTop(5000, 800)).toBe(4200)
    expect(restoreHistoryScrollTop(500, 800)).toBe(0)
    expect(restoreHistoryScrollTop(Number.NaN, 800)).toBe(0)
  })
})

describe('conversation scroll scheduling', () => {
  it('coalesces a burst of tokens and reads the final rendered height', async () => {
    const scroll = setup()
    const first = scroll.scrollToBottom()
    const second = scroll.scrollToBottom()
    expect(first).toBe(second)
    scroll.target.scrollHeight = 240
    await scroll.flush()
    await first
    expect(scroll.target.scrollTo).toHaveBeenCalledExactlyOnceWith({ top: 240, behavior: 'instant' })
  })

  it('keeps a following viewport at the bottom immediately when its height changes', () => {
    const scroll = setup()
    scroll.target.scrollHeight = 380
    scroll.target.scrollTo.mockImplementation(() => { scroll.target.scrollTop = 180 })
    scroll.maintainBottomOnResize()
    expect(scroll.target.scrollTo).toHaveBeenCalledExactlyOnceWith({ top: 380, behavior: 'instant' })
    expect(scroll.onPosition).toHaveBeenCalledExactlyOnceWith(180)
  })

  it('preserves the current reading position if the viewport resizes while viewing history', () => {
    const scroll = setup()
    scroll.setFollow(false)
    scroll.maintainBottomOnResize()
    expect(scroll.target.scrollTo).not.toHaveBeenCalled()
  })

  it('does not pull the user back down if they stop following before the frame', async () => {
    const scroll = setup()
    const pending = scroll.scrollToBottom()
    scroll.setFollow(false)
    await scroll.flush()
    await pending
    expect(scroll.target.scrollTo).not.toHaveBeenCalled()
  })

  it('allows explicit navigation to force following while stream updates remain instant', async () => {
    const scroll = setup()
    scroll.setFollow(false)
    const pending = scroll.scrollToBottom(true, true)
    scroll.scrollToBottom()
    await scroll.flush()
    await pending
    expect(scroll.target.scrollTo).toHaveBeenCalledExactlyOnceWith({ top: 100, behavior: 'instant' })
  })

  it('cancels a queued scroll on unmount and releases its caller', async () => {
    const scroll = setup()
    const pending = scroll.scrollToBottom()
    await Promise.resolve()
    scroll.dispose()
    await pending
    expect(scroll.cancelFrame).toHaveBeenCalledWith(1)
    expect(scroll.target.scrollTo).not.toHaveBeenCalled()
    await scroll.scrollToBottom()
  })
})
