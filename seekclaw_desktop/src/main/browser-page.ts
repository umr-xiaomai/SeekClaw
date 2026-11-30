/** Fixed code in an isolated JS world; no arbitrary app bridge is exposed. */
export function browserPageScript(command: Record<string, unknown>, snapshotId: string): string {
  return `(() => { try { return (${pageCommand.toString()})(${JSON.stringify(command)}, ${JSON.stringify(snapshotId)}) } catch (error) { return { browser_error: error instanceof Error ? error.message : String(error) } } })()`
}

function pageCommand(command: Record<string, unknown>, snapshotId: string) {
  if (command.action === 'favicon_links') {
    return Array.from(document.querySelectorAll<HTMLLinkElement>('link[rel~=icon i][href]'), link => link.href)
  }
  if (command.action === 'favicon_png') {
    // Decode untrusted raster data in the sandbox and only hand a tiny PNG to
    // the app renderer. A raster signature check also excludes active SVG.
    const bytes = Uint8Array.from(atob(String(command.bytes)), char => char.charCodeAt(0))
    const header = String.fromCharCode(...bytes.subarray(0, 12))
    const isRaster = header.startsWith('\x89PNG\r\n\x1a\n') || header.startsWith('\xff\xd8\xff') ||
      header.startsWith('GIF87a') || header.startsWith('GIF89a') ||
      (header.startsWith('RIFF') && header.endsWith('WEBP')) || header.startsWith('\x00\x00\x01\x00')
    if (!isRaster) return null
    return (async () => {
      const bitmap = await createImageBitmap(new Blob([bytes]), { resizeWidth: 32, resizeHeight: 32 })
      try {
        const canvas = document.createElement('canvas')
        canvas.width = canvas.height = 32
        canvas.getContext('2d')?.drawImage(bitmap, 0, 0)
        return canvas.toDataURL('image/png')
      } finally {
        bitmap.close()
      }
    })()
  }

  const root = globalThis as typeof globalThis & { seekclawPage?: { snapshot: string; elements: Map<string, Element> } }
  const previous = root.seekclawPage

  const selectOption = (element: HTMLSelectElement, rawTarget: string) => {
    const target = rawTarget.trim()
    const options = Array.from(element.options)
    let matched = options.find((opt) => opt.value === rawTarget || opt.value === target)
      ?? options.find((opt) => (opt.textContent ?? '').trim() === target)
      ?? options.find((opt) => opt.value.toLowerCase() === target.toLowerCase() || (opt.textContent ?? '').trim().toLowerCase() === target.toLowerCase())
    if (!matched) {
      throw new Error(`下拉框中找不到匹配选项: ${rawTarget}`)
    }
    if (matched.disabled || matched.closest('optgroup')?.disabled) {
      throw new Error(`目标选项已禁用: ${rawTarget}`)
    }
    element.focus({ preventScroll: true })
    element.value = matched.value
    matched.selected = true
    element.dispatchEvent(new Event('input', { bubbles: true }))
    element.dispatchEvent(new Event('change', { bubbles: true }))
  }

  const resolveElement = (elementId: unknown): Element => {
    if (!previous || previous.snapshot !== command.snapshot_id) {
      throw new Error('页面快照已过期，请重新读取 snapshot')
    }
    const element = previous.elements.get(String(elementId))
    if (!element?.isConnected) {
      throw new Error('页面元素已变化，请重新读取 snapshot')
    }
    return element
  }

  if (command.action === 'locate' && command.element_id) {
    const element = resolveElement(command.element_id)
    if (command.scroll !== false) element.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' })
    const rect = element.getBoundingClientRect()
    const left = Math.max(0, rect.left)
    const right = Math.min(innerWidth, rect.right)
    const top = Math.max(0, rect.top)
    const bottom = Math.min(innerHeight, rect.bottom)
    const x = Math.floor((left + right) / 2)
    const y = Math.floor((top + bottom) / 2)
    const hit = document.elementFromPoint(x, y)
    if (right <= left || bottom <= top || !hit || (hit !== element && !element.contains(hit))) {
      throw new Error('目标元素不可见或被遮挡，请重新读取页面')
    }
    return { x, y }
  }

  if (command.element_id && (command.action === 'select_option' || command.action === 'fill')) {
    const element = resolveElement(command.element_id)
    if (element.matches(':disabled')) throw new Error('目标元素已禁用')
    if (element instanceof HTMLSelectElement) {
      element.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' })
      selectOption(element, String(command.value ?? command.text ?? ''))
    } else {
      if (command.action === 'select_option') throw new Error('请选择 <select> 下拉框元素')
      if (element instanceof HTMLInputElement && element.type === 'file') throw new Error('不支持自动文件选择')
      if (element.matches('[readonly]')) throw new Error('目标元素为只读')
      if (element instanceof HTMLInputElement && ['date', 'datetime-local', 'time', 'month', 'week', 'color', 'range'].includes(element.type)) {
        element.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' })
        element.focus({ preventScroll: true })
        element.value = String(command.text ?? '')
        element.dispatchEvent(new Event('input', { bubbles: true }))
        element.dispatchEvent(new Event('change', { bubbles: true }))
        return { action: 'fill' }
      }
      const textInput = element instanceof HTMLInputElement &&
        ['text', 'search', 'tel', 'url', 'email', 'password', 'number'].includes(element.type)
      if (!textInput && !(element instanceof HTMLTextAreaElement) && !(element instanceof HTMLElement && element.isContentEditable)) {
        throw new Error('请选择可编辑的输入框或下拉框')
      }
      element.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' })
      const editable = element as HTMLElement
      editable.focus({ preventScroll: true })
      if (document.activeElement !== element && !element.contains(document.activeElement)) {
        throw new Error('无法聚焦目标输入框')
      }
      return { insertText: true }
    }
  }
  if (command.actionOnly) return { action: command.action }

  const elements = new Map<string, Element>()
  const lines: string[] = []
  let count = 0
  const visible = (element: Element) => {
    const style = getComputedStyle(element)
    return style.display !== 'none' && style.visibility !== 'hidden' && element.getClientRects().length > 0
  }
  const label = (element: Element) => (element.getAttribute('aria-label')
    || (element as HTMLInputElement).labels?.[0]?.textContent || element.getAttribute('placeholder')
    || element.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 180)
  const candidates = document.querySelectorAll('h1,h2,h3,button,a[href],input,textarea,select,[role="button"],[role="link"],[role="checkbox"],[contenteditable="true"],iframe')
  for (const element of candidates) {
    if (!visible(element) || count >= 250) continue
    const id = String(++count)
    elements.set(id, element)
    const tag = element.tagName.toLowerCase()
    const type = element.getAttribute('type') ?? ''
    const role = element.getAttribute('role')
    const password = type === 'password'
    const nativeCheckable = element instanceof HTMLInputElement && (element.type === 'checkbox' || element.type === 'radio')
    const value = !password && (!nativeCheckable || element.hasAttribute('value')) &&
      (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement)
      ? ` value=${JSON.stringify(element.value.slice(0, 160))}` : ''
    let checked = ''
    if (nativeCheckable) {
      const state = element.type === 'checkbox' && element.indeterminate ? 'mixed' : String(element.checked)
      checked = ` checked=${state}`
    } else if (role === 'checkbox') {
      const state = element.getAttribute('aria-checked')
      checked = ` checked=${state === 'true' || state === 'false' || state === 'mixed' ? state : 'unknown'}`
    }
    let selectOptions = ''
    if (element instanceof HTMLSelectElement) {
      const opts = Array.from(element.options).slice(0, 15).map((opt) => {
        const optText = (opt.textContent ?? '').trim().slice(0, 40)
        return optText && optText !== opt.value ? `${opt.value}:${optText}` : opt.value
      })
      if (opts.length) selectOptions = ` options=${JSON.stringify(opts)}`
    }
    lines.push('[' + id + '] ' + (role || tag) + (type ? ':' + type : '') + ' ' + label(element) + value + selectOptions + checked
      + (element.hasAttribute('disabled') ? ' [disabled]' : '')
      + (tag === 'iframe' ? ' [use screenshot coordinates for frame contents]' : ''))
  }
  root.seekclawPage = { snapshot: snapshotId, elements }
  return { snapshot_id: snapshotId, title: document.title, url: location.href,
    viewport: { width: innerWidth, height: innerHeight },
    text: (document.body?.innerText ?? '').slice(0, 16000), elements: lines }
}
