import { appOverlayAttribute } from './app-overlay'

const nativeModalSelector = 'dialog:modal, [aria-modal="true"]'
const surfaceSelector = [
  `[${appOverlayAttribute}]`, nativeModalSelector, 'dialog[open]', '[role="dialog"]', '[role="alertdialog"]',
  '[role="menu"]', '[role="listbox"]', '[popover]:popover-open'
].join(', ')

export function browserOverlaySurfaces(document: Document): NodeListOf<HTMLElement> {
  return document.querySelectorAll<HTMLElement>(surfaceSelector)
}

export function browserOverlayOccludes(surface: HTMLElement, viewport: DOMRectReadOnly): boolean {
  if (!surface.checkVisibility({ visibilityProperty: true })) return false
  const bounds = surface.getBoundingClientRect()
  if (bounds.width <= 0 || bounds.height <= 0) return false
  const kind = surface.getAttribute(appOverlayAttribute)
  if (kind === 'modal' || surface.matches(nativeModalSelector)) return true
  return bounds.left < viewport.right && bounds.right > viewport.left && bounds.top < viewport.bottom && bounds.bottom > viewport.top
}

export function browserOverlayMoves(surface: HTMLElement): boolean {
  return surface.getAnimations().some(animation => (animation.playState === 'running' || animation.pending) &&
    Number.isFinite(animation.effect?.getComputedTiming().endTime))
}
