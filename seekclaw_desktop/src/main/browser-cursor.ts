export type VirtualCursorEffect = 'none' | 'click' | 'right_click' | 'scroll_up' | 'scroll_down' | 'drag'

const arrow = `<svg style="display:block" width="27" height="32" viewBox="0 0 27 32" xmlns="http://www.w3.org/2000/svg"><path d="M3 2.5 3 24l5.4-5.3 4.4 9 4.6-2.3-4.4-8.6 8.4-1.1Z" fill="#151a24" stroke="#f1f5ff" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"/></svg>`

export function browserCursorMoveScript(x: number, y: number, effect: VirtualCursorEffect = 'none'): string {
  return `(${renderCursor.toString()})(${JSON.stringify({ x, y, effect, arrow })})`
}

export function browserCursorHideScript(): string {
  return `(${renderCursor.toString()})(null)`
}

// Cosmetic only. The main process drives both this overlay and Chromium input
// from the same points. No animation promise can hold up a browser command.
function renderCursor(input: { x: number; y: number; effect: VirtualCursorEffect; arrow: string } | null): void {
  const world = globalThis as typeof globalThis & {
    __seekclawCursor?: {
      host: HTMLElement
      icon: HTMLElement
      point: { x: number; y: number }
      place: () => void
      animation?: Animation
    }
  }
  let cursor = world.__seekclawCursor
  if (!input || !cursor?.host.isConnected) {
    if (cursor) {
      removeEventListener('resize', cursor.place)
      cursor.animation?.cancel()
      cursor.host.remove()
      delete world.__seekclawCursor
    }
    if (!input || !document.documentElement) return
    const host = document.createElement('div')
    host.id = '__seekclaw_ai_cursor_host__'
    host.setAttribute('aria-hidden', 'true')
    host.style.cssText = 'all:initial!important;position:fixed!important;inset:0 auto auto 0!important;' +
      'width:0!important;height:0!important;z-index:2147483647!important;pointer-events:none!important;'
    const icon = document.createElement('span')
    icon.innerHTML = input.arrow
    const tipX = 3, tipY = 2.5, width = 27, height = 32
    icon.style.cssText = `position:absolute;left:${-tipX}px;top:${-tipY}px;width:${width}px;height:${height}px;` +
      `pointer-events:none;transform-origin:${tipX}px ${tipY}px;` +
      'filter:drop-shadow(0 1px 2px #0f172a70) drop-shadow(0 0 5px #8ec5fff0) drop-shadow(0 0 8px #b6dcff);'
    host.attachShadow({ mode: 'closed' }).append(icon)
    document.documentElement.append(host)

    const point = { x: input.x, y: input.y }
    const place = () => {
      const viewport = document.compatMode === 'BackCompat' ? document.body : document.documentElement
      const viewportWidth = viewport?.clientWidth || innerWidth
      const viewportHeight = viewport?.clientHeight || innerHeight
      // Clamp only an out-of-bounds hotspot, then turn the arrow inward around it.
      const x = Math.min(Math.max(0, point.x), Math.max(0, viewportWidth - 1))
      const y = Math.min(Math.max(0, point.y), Math.max(0, viewportHeight - 1))
      const flipX = x > Math.max(viewportWidth / 2, viewportWidth - width + tipX)
      const flipY = y > Math.max(viewportHeight / 2, viewportHeight - height + tipY)
      host.style.setProperty('transform', `translate(${x}px, ${y}px)`, 'important')
      icon.style.scale = `${flipX ? -1 : 1} ${flipY ? -1 : 1}`
    }
    addEventListener('resize', place)
    cursor = world.__seekclawCursor = { host, icon, point, place }
  }
  cursor.point.x = input.x
  cursor.point.y = input.y
  cursor.place()
  if (input.effect !== 'none') {
    cursor.animation?.cancel()
    const transform = input.effect === 'scroll_up' ? 'scaleY(0.84)' : input.effect === 'scroll_down' ? 'scaleY(1.16)' :
      input.effect === 'drag' ? 'scale(1.08)' : 'scale(0.8)'
    cursor.animation = cursor.icon.animate([
      { transform: 'none' }, { transform }, { transform: 'none' }
    ], { duration: 200, easing: 'ease-out' })
  }
}
