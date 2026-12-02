function getWorkspaceMain(anchor: HTMLElement): HTMLElement | null {
  return anchor.closest<HTMLElement>('.workspace-main')
}

function getDockedChatBounds(anchor: HTMLElement): { left: number; right: number } | undefined {
  const workspace = getWorkspaceMain(anchor)
  if (!workspace?.parentElement) return

  const chat = workspace.getBoundingClientRect()
  if (!chat.width || !chat.height) return

  const panels = workspace.parentElement.querySelectorAll<HTMLElement>(
    ':scope > .conversation-browser-panel:not(.is-expanded):not(.is-suspended)'
  )
  for (const panel of panels) {
    const dock = panel.getBoundingClientRect()
    if (!dock.width || !dock.height || dock.left < chat.right - 1 || dock.left >= window.innerWidth) continue
    if (dock.bottom <= chat.top || dock.top >= chat.bottom) continue
    if (getComputedStyle(panel).visibility !== 'visible') continue

    return { left: Math.max(0, chat.left), right: Math.min(window.innerWidth, chat.right, dock.left) }
  }
}

export function placeChatPopover(
  anchor: HTMLElement,
  anchorLeft: number,
  preferredWidth: number,
  edge: number,
  minWidth = preferredWidth
): { left: number; width: number; docked: boolean } {
  const chat = getDockedChatBounds(anchor)
  if (!chat) {
    const width = Math.max(0, preferredWidth)
    const left = Math.max(edge, Math.min(anchorLeft, window.innerWidth - width - edge))
    return { left, width, docked: false }
  }

  const availableWidth = chat.right - chat.left
  const inset = Math.min(edge, Math.max(0, (availableWidth - minWidth) / 2))
  const width = Math.max(0, Math.min(preferredWidth, availableWidth - inset * 2))
  const left = Math.max(chat.left + inset, Math.min(anchorLeft, chat.right - inset - width))
  return { left, width, docked: true }
}

export function observeChatPopoverBounds(anchor: HTMLElement, reposition: () => void): (() => void) | undefined {
  const workspace = getWorkspaceMain(anchor)
  if (!workspace) return

  const observer = new ResizeObserver(reposition)
  observer.observe(workspace)
  return () => observer.disconnect()
}
