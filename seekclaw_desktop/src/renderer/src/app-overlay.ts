import type { ObjectDirective } from 'vue'

export type AppOverlayKind = 'floating' | 'modal' | 'scrim'

export const appOverlayAttribute = 'data-app-overlay'

export const vAppOverlay: ObjectDirective<HTMLElement, AppOverlayKind> = {
  beforeMount(element, { value }) {
    element.setAttribute(appOverlayAttribute, value)
  },
  updated(element, { value, oldValue }) {
    if (value !== oldValue) element.setAttribute(appOverlayAttribute, value)
  },
  getSSRProps({ value }) {
    return { [appOverlayAttribute]: value }
  }
}
