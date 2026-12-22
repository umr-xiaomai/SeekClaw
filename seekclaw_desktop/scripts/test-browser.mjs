// Run against real Electron/Chromium without a daemon or the user's browser profile.
// Pass --standalone-only to run the two-presentation regression without the full panel suite.
import { mkdtemp, readFile, writeFile, rm, realpath } from 'node:fs/promises'
import { join, dirname } from 'node:path'
import { tmpdir } from 'node:os'
import { fileURLToPath } from 'node:url'
import { spawn } from 'node:child_process'
import electron from 'electron'
import ts from 'typescript'

const root = dirname(dirname(fileURLToPath(import.meta.url)))
const standaloneOnly = process.argv.includes('--standalone-only')
try {
  await readFile(join(root, 'out/preload/browser-window.cjs'))
  await readFile(join(root, 'out/renderer/index.html'))
} catch {
  throw new Error('Run pnpm build before pnpm test:browser to test the production browser window chrome')
}
const temporaryParent = await realpath(tmpdir())
const temporary = await mkdtemp(join(temporaryParent, 'seekclaw-browser-native-'))
if (dirname(await realpath(temporary)) !== temporaryParent) throw new Error('Unexpected temporary browser directory')
try {
  await writeFile(join(temporary, 'package.json'), '{"type":"module"}')
  for (const name of ['browser-policy', 'browser-page', 'browser-cursor', 'browser-window', 'conversation-browser']) {
    const source = await readFile(join(root, 'src', 'main', `${name}.ts`), 'utf8')
    const { outputText } = ts.transpileModule(source, { compilerOptions: {
      target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ESNext,
    } })
    await writeFile(join(temporary, `${name}.js`), outputText)
  }
  await writeFile(join(temporary, 'runner.mjs'), String.raw`
import { app, BrowserWindow, nativeImage, screen, session } from 'electron'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import { ConversationBrowser } from './conversation-browser.js'

app.setPath('userData', fileURLToPath(new URL('./profile', import.meta.url)))
app.commandLine.appendSwitch('disable-background-networking')
const timeout = setTimeout(() => { console.error('Browser integration test timed out'); app.exit(1) }, 45000)
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))
async function waitFor(check, message) {
  const deadline = Date.now() + 4000
  while (!await check()) {
    assert.ok(Date.now() < deadline, message)
    await delay(24)
  }
}
const pngA = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGMQlVIBAACbAFSo0dzGAAAAAElFTkSuQmCC', 'base64')
const pngB = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNw2pAIAAKLAVTXtgjzAAAAAElFTkSuQmCC', 'base64')
const iconRequests = []
const fixture = '<style>body{margin:16px;background:white;min-height:1800px}' +
  '#hover{margin-top:20px;width:110px;height:38px;background:#ddd}#hover:hover{background:rgb(0,128,0)}' +
  '#drag,#drop,#slider{display:inline-block;width:100px;height:40px;margin:12px;background:#ddd;user-select:none}' +
  '#corner{position:fixed;right:0;bottom:0;width:12px;height:12px;padding:0;border:0;z-index:1}</style>' +
  '<h1>Isolated page</h1><form id="form"><input id="name" aria-label="Name"><button id="apply">Apply</button></form>' +
  '<p id="result"></p><label><input id="check" type="checkbox"> Checked</label>' +
  '<label><input name="fixture-radio" type="radio" value="first" checked> Radio first</label>' +
  '<label><input name="fixture-radio" type="radio" value="second"> Radio second</label>' +
  '<span id="ariaCheck" role="checkbox" aria-checked="mixed" tabindex="0"> Custom checkbox</span>' +
  '<select id="choose" aria-label="Choose"><option value="a">One</option><option value="b">Two</option></select>' +
  '<textarea id="notes" aria-label="Notes"></textarea><input type="file" aria-label="Upload">' +
  '<div id="hover"><button id="pointerlock">Pointer lock</button></div>' +
  '<button id="drag" draggable="true">Drag me</button><button id="drop">Drop here</button><div id="slider" aria-label="Pointer drag"></div>' +
  '<button id="corner" aria-label="Viewport corner"></button>' +
  '<a id="next" href="/next">Next page</a> <a href="/popup" target="_blank">New tab link</a>' +
  '<iframe id="editorFrame" src="/editor" style="display:block;border:0;width:270px;height:40px"></iframe><script>' +
  'const events=window.fixtureEvents=[];' +
  'for(const type of ["mouseover","mousemove","mousedown","mouseup","click","dblclick","contextmenu","wheel","keydown","input","change","dragstart","dragenter","dragover","drop","dragend"])' +
  'addEventListener(type,e=>events.push({type,id:e.target.id,trusted:e.isTrusted,x:e.clientX,y:e.clientY,key:e.key,ctrl:e.ctrlKey,buttons:e.buttons}),true);' +
  'form.onsubmit=e=>{e.preventDefault();result.textContent=document.getElementById("name").value};' +
  'hover.oncontextmenu=e=>e.preventDefault();' +
  'ariaCheck.onclick=()=>ariaCheck.setAttribute("aria-checked",ariaCheck.getAttribute("aria-checked")==="true"?"false":"true");' +
  'notes.addEventListener("keydown",e=>{if(e.ctrlKey&&e.key==="v")e.preventDefault()});' +
  'drag.ondragstart=e=>e.dataTransfer.setData("text/plain","fixture-payload");' +
  'drop.ondragover=e=>e.preventDefault();drop.ondrop=e=>{e.preventDefault();window.dropped=e.dataTransfer.getData("text/plain")};' +
  'slider.onpointerdown=e=>slider.setPointerCapture(e.pointerId);' +
  'pointerlock.onclick=async()=>{try{await pointerlock.requestPointerLock();window.lockResult="granted"}catch{window.lockResult="denied"}};' +
  'console.warn("fixture-console-message");</script>'
const server = createServer((req, res) => {
  if (req.url.endsWith('.png')) {
    const cookie = req.headers.cookie || ''
    iconRequests.push({ path: req.url, cookie })
    const reply = () => {
      if (res.destroyed) return
      res.setHeader('Content-Type', 'image/png')
      res.end(req.url === '/b.png' ? pngB : pngA)
    }
    if (req.url === '/slow.png') setTimeout(reply, 350)
    else reply()
    return
  }
  if (req.url === '/editor') {
    res.setHeader('Content-Type', 'text/html; charset=utf-8')
    res.end('<!doctype html><style>body{margin:0}#editor{min-height:100vh;white-space:pre-wrap}</style>' +
      '<div id="editor" contenteditable>prefix尾文</div>' +
      '<script>document.getElementById("editor").oninput=e=>{window.editorInputTrusted=e.isTrusted}</script>')
    return
  }
  const icon = req.url === '/slow' ? '/slow.png' : req.url === '/next' ? '/b.png' : '/a.png'
  const title = req.url === '/next' ? 'Next fixture' : 'Browser integration'
  res.setHeader('Content-Type', 'text/html; charset=utf-8')
  res.end('<!doctype html><title>' + title + '</title><link rel="icon" href="' + icon + '">' + fixture)
})
let browser, host, cursorInterval
async function run() {
try {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  await app.whenReady()
  const pointer = screen.getCursorScreenPoint()
  const { workArea } = screen.getDisplayNearestPoint(pointer)
  const width = Math.min(1000, workArea.width)
  const height = Math.min(760, workArea.height)
  const x = pointer.x < workArea.x + workArea.width / 2 ? workArea.x + workArea.width - width : workArea.x
  const y = pointer.y < workArea.y + workArea.height / 2 ? workArea.y + workArea.height - height : workArea.y
  host = new BrowserWindow({ show: false, x, y, width, height, webPreferences: { sandbox: true } })
  const activations = []
  let stage = 'host setup'
  host.on('focus', () => activations.push(stage))
  await host.loadURL('data:text/html,<title>Isolated browser test host</title><textarea autofocus>Conversation input</textarea>')
  const initialCursor = screen.getCursorScreenPoint()
  let cursorSamples = 0, previousCursor = initialCursor
  const observedCursorChanges = new Set()
  cursorInterval = setInterval(() => {
    const point = screen.getCursorScreenPoint()
    cursorSamples++
    if (point.x !== previousCursor.x || point.y !== previousCursor.y) observedCursorChanges.add(stage)
    previousCursor = point
  }, 5)
  const assertInactive = () => {
    assert.deepEqual(activations, [], 'Browser test host must never activate')
    assert.equal(host.isFocused(), false, 'Browser test host must remain inactive')
  }
  const approvals = []
  let onChanged = () => {}
  browser = new ConversationBrowser(host, state => onChanged(state), async request => {
    approvals.push(request)
    return { id: request.id, approved: true, rememberSession: true }
  }, {
    preload: join(process.cwd(), 'out/preload/browser-window.cjs'),
    rendererFile: join(process.cwd(), 'out/renderer/index.html')
  })
  const scope = 'a'.repeat(64), other = 'b'.repeat(64)
  const url = 'http://127.0.0.1:' + server.address().port
  let id = 0
  const manual = (action, args) => browser.execute(scope, 'session-a', { action, ...args })
  const agent = (action, args) => {
    stage = action === 'drag' ? (args?.element_id ? 'HTML drag' : 'pointer drag') : action
    return browser.execute(scope, 'session-a', { action, ...args }, 'fixture-' + ++id)
  }
  const tab = (tabId = browser.state(scope).activeTabId) => browser.state(scope).tabs.find(tab => tab.id === tabId)
  const partition = session.fromPartition('persist:seekclaw-browser-' + scope)
  await partition.cookies.set({ url, name: 'owner', value: 'a' })
  let snap = await manual('open', { url })
  const firstId = snap.tab_id
  const page = host.contentView.children[0].webContents
  const pageValue = code => page.executeJavaScript(code)
  const cursor = () => pageValue('document.getElementById("__seekclaw_ai_cursor_host__")?.style.transform || null')
  const events = (type, target) => pageValue('fixtureEvents.filter(e=>e.type===' + JSON.stringify(type) + '&&e.id===' + JSON.stringify(target) + ')')
  const elementLine = (label, snapshot = snap) => {
    const line = snapshot.elements.find(line => line.includes(label))
    assert.ok(line, 'Missing element ' + label)
    return line
  }
  const target = (label, snapshot = snap) => ({
    snapshot_id: snapshot.snapshot_id,
    element_id: elementLine(label, snapshot).match(/^\[(\d+)\]/)[1]
  })
  const center = async name => pageValue('(() => {const r=document.getElementById(' + JSON.stringify(name) + ').getBoundingClientRect();return {x:Math.floor(r.x+r.width/2),y:Math.floor(r.y+r.height/2)}})()')
  async function exercisePanel() {
  const firstSnapshot = snap
  assert.match(snap.text, /Isolated page/)
  assert.equal(tab().agentControlled, false)
  assert.equal(await cursor(), null)
  await waitFor(() => tab().faviconUrl?.startsWith('data:image/png;base64,'), 'Manual tab must publish only normalized PNG')
  const firstIcon = tab().faviconUrl
  assert.ok(iconRequests.some(req => req.path === '/a.png' && req.cookie.includes('owner=a')), 'Icon request must use the tab partition')
  snap = await agent('snapshot')
  assert.equal(tab().agentControlled, true)
  assert.equal(browser.state(scope).busy, false)
  assert.ok(await cursor(), 'First AI observation must leave a cursor while idle')
  assert.equal(host.isVisible(), false, 'Agent must not show the window')
  assertInactive()
  snap = await agent('fill', { ...target('Name'), text: 'Hidden viewport input' })
  snap = await agent('click', target('Apply'))
  assert.match(snap.text, /Hidden viewport input/)
  assert.equal(host.isVisible(), false)
  assertInactive()
  stage = 'showInactive / setLayout'
  host.showInactive()
  const layout = { scope, visible: true, bounds: { x: 0, y: 48, width: 940, height: 650 } }
  browser.setLayout(layout)
  assertInactive()
  let overlayFrame
  await waitFor(async () => {
    overlayFrame = await browser.captureOverlayFrame(scope, firstId)
    return Boolean(overlayFrame)
  }, 'Capture a first frame from the visible native tab')
  assert.match(overlayFrame, /^data:image\/jpeg;base64,/)
  assert.ok(nativeImage.createFromDataURL(overlayFrame).getSize().width > 0)
  browser.setModalVisible(true)
  assert.equal(await browser.captureOverlayFrame(scope, firstId), null)
  browser.setModalVisible(false)
  assert.equal(tab().url, url + '/')
  assertInactive()

  const viewportCorner = () => pageValue('({x:document.documentElement.clientWidth-1,y:document.documentElement.clientHeight-1})')
  const cursorAtCorner = async ({ x, y }) => {
    const tip = await page.executeJavaScriptInIsolatedWorld(999, [{ code: '(() => {' +
      'const path=globalThis.__seekclawCursor?.icon.querySelector("path");' +
      'if(!path)return null;' +
      'const matrix=path.getScreenCTM();' +
      'const point=path.getPointAtLength(0).matrixTransform(matrix);' +
      'return {x:point.x,y:point.y,inward:matrix.a<0&&matrix.d<0};' +
      '})()' }])
    return tip?.inward && Math.abs(tip.x - x) < 0.05 && Math.abs(tip.y - y) < 0.05
  }
  const corner = await viewportCorner()
  snap = await agent('click', corner)
  assert.deepEqual((await events('click', 'corner')).map(({ x, y, trusted }) => ({ x, y, trusted })), [{ ...corner, trusted: true }])
  assert.ok(await cursorAtCorner(corner), 'Arrow tip must align with the actual corner click')
  browser.setLayout({ ...layout, bounds: { ...layout.bounds, width: 700, height: 510 } })
  await waitFor(async () => {
    const smallerCorner = await viewportCorner()
    return smallerCorner.x < corner.x && smallerCorner.y < corner.y && await cursorAtCorner(smallerCorner)
  }, 'Arrow tip must stay visible when the stored position is outside the resized viewport')
  browser.setLayout(layout)
  await waitFor(async () => {
    const restoredCorner = await viewportCorner()
    return restoredCorner.x === corner.x && restoredCorner.y === corner.y && await cursorAtCorner(corner)
  }, 'Arrow tip must return to the stored position when the viewport grows again')

  snap = await agent('fill', { ...target('Name'), text: 'SeekClaw Ω 中文' })
  await assert.rejects(agent('fill', { ...target('Name', firstSnapshot), text: 'stale' }), /快照已过期/)
  assert.equal(await pageValue('document.getElementById("name").value'), 'SeekClaw Ω 中文')
  assert.ok((await events('input', 'name')).some(e => e.trusted))
  snap = await agent('click', target('Apply'))
  assert.match(snap.text, /SeekClaw Ω 中文/)
  assert.equal((await events('click', 'apply')).filter(e => e.trusted).length, 2)
  await assert.rejects(agent('fill', { ...target('Upload'), text: 'private.txt' }), /不支持自动文件选择/)
  snap = await agent('fill', { ...target('Notes'), text: 'replace me' })
  await agent('press', { key: 'Ctrl+A' })
  await agent('press', { key: 'Ctrl+V' })
  assert.ok((await events('keydown', 'notes')).some(e => e.trusted && e.ctrl && e.key === 'v'))
  await browser.dispatchRemoteInput(scope, { type: 'insertText', text: 'Line 一\nLine 二' })
  assert.equal(await pageValue('notes.value'), 'Line 一\nLine 二')
  snap = await agent('press', { key: 'Backspace' })
  assert.equal(await pageValue('notes.value'), 'Line 一\nLine ')
  // Focus the iframe's editor by viewport coordinates, then place a caret inside its existing text.
  await agent('click', await center('editorFrame'))
  await agent('press', { key: 'End' })
  await agent('press', { key: 'ArrowLeft' })
  await agent('press', { key: 'ArrowLeft' })
  const editorFrame = 'document.getElementById("editorFrame").contentWindow'
  const editorText = () => pageValue(editorFrame + '.document.getElementById("editor").textContent')
  assert.equal(await pageValue('document.activeElement.id'), 'editorFrame')
  assert.equal(await pageValue(editorFrame + '.getSelection().anchorOffset'), 'prefix'.length)
  const cancelledType = agent('type', { text: 'Cancelled' })
  browser.cancel('fixture-' + id)
  await assert.rejects(cancelledType, /取消/)
  assert.equal(await editorText(), 'prefix尾文')
  const insertedText = ' 中文🙂 Ω '
  snap = await agent('type', { text: insertedText })
  assert.equal(snap.tab_id, firstId)
  assert.equal(await editorText(), 'prefix' + insertedText + '尾文')
  assert.equal(await pageValue(editorFrame + '.editorInputTrusted'), true)
  assert.match(elementLine('Checked'), / checked=false$/)
  assert.doesNotMatch(elementLine('Checked'), / value="on"/)
  snap = await agent('click', await center('check'))
  assert.equal(await pageValue('check.checked'), true)
  assert.ok((await events('change', 'check')).some(e => e.trusted))
  assert.match(elementLine('Checked'), / checked=true$/)
  assert.match(elementLine('Radio first'), / value="first" checked=true$/)
  assert.match(elementLine('Radio second'), / checked=false$/)
  snap = await agent('click', target('Radio second'))
  assert.match(elementLine('Radio first'), / checked=false$/)
  assert.match(elementLine('Radio second'), / checked=true$/)
  assert.match(elementLine('Custom checkbox'), / checked=mixed$/)
  snap = await agent('click', target('Custom checkbox'))
  assert.match(elementLine('Custom checkbox'), / checked=true$/)
  snap = await agent('click', target('Custom checkbox'))
  assert.match(elementLine('Custom checkbox'), / checked=false$/)
  snap = await agent('select_option', { ...target('Choose'), value: 'Two' })
  assert.equal(await pageValue('choose.value'), 'b')
  assert.equal((await events('change', 'choose')).length, 1)
  // Check CSS hover and intermediate positions, not only CDP replies.
  const hoverPoint = await center('hover')
  hoverPoint.y += 8
  await agent('hover', { x: 850, y: 370 })
  await pageValue('fixtureEvents.length=0')
  snap = await agent('hover', hoverPoint)
  assert.equal(await pageValue('getComputedStyle(hover).backgroundColor'), 'rgb(0, 128, 0)')
  assert.ok(await pageValue('fixtureEvents.filter(e=>e.type==="mousemove"&&e.trusted).length') > 2)
  await agent('right_click', hoverPoint)
  assert.ok((await events('contextmenu', 'hover')).some(e => e.trusted))
  await agent('double_click', hoverPoint)
  assert.equal((await events('dblclick', 'hover')).filter(e => e.trusted).length, 1)
  const lock = await agent('request_permission', { permission: 'pointerLock' })
  assert.equal(lock.granted, false)
  await agent('click', await center('pointerlock'))
  await waitFor(async () => await pageValue('window.lockResult') === 'denied', 'Page pointer lock must be denied')
  assert.equal(approvals.length, 0)

  snap = await agent('snapshot')
  snap = await agent('drag', { ...target('Drag me'), target_element_id: target('Drop here').element_id })
  assert.equal(await pageValue('window.dropped'), 'fixture-payload')
  assert.equal((await events('drop', 'drop')).filter(e => e.trusted).length, 1)
  const slider = await center('slider')
  await pageValue('fixtureEvents.length=0;getSelection().removeAllRanges()')
  await agent('drag', { ...slider, to_x: slider.x + 90, to_y: slider.y + 20, steps: 8 })
  assert.ok((await events('mousemove', 'slider')).filter(e => e.trusted && e.buttons === 1).length > 2, 'Pointer capture should receive a sequence of pressed moves')
  await agent('scroll', { x: 520, y: 490, delta_y: 500 })
  await waitFor(async () => await pageValue('scrollY') > 300, 'Wheel must scroll the page')
  const stableCursor = await cursor()
  const screenshot = await agent('screenshot')
  const image = nativeImage.createFromBuffer(Buffer.from(screenshot.image.data, 'base64'))
  const bitmap = image.toBitmap()
  assert.ok(image.getSize().width > 500 && image.getSize().height > 400)
  assert.ok(bitmap.some((b, i) => i % 4 === 0 && b === 36 && bitmap[i+1] === 26 && bitmap[i+2] === 21), 'Screenshot should include the virtual arrow fill')
  assert.equal(await cursor(), stableCursor)
  assertInactive()

  snap = await agent('snapshot')
  snap = await agent('click', target('Next page'))
  assert.equal(snap.title, 'Next fixture')
  await agent('scroll', { x: 520, y: 490, delta_y: 0 })
  await agent('navigate', { url: url + '/slow' })
  await waitFor(() => iconRequests.some(req => req.path === '/slow.png'), 'Slow favicon request must start')
  snap = await agent('navigate', { url: url + '/next' })
  assert.equal(snap.title, 'Next fixture')
  assert.equal(await cursor(), stableCursor)
  await waitFor(() => tab().faviconUrl && tab().faviconUrl !== firstIcon, 'Next document must publish its own PNG')
  const nextIcon = tab().faviconUrl
  await delay(450)
  assert.equal(tab().faviconUrl, nextIcon, 'Superseded document must not overwrite favicon')
  snap = await agent('reload')
  assert.equal(snap.title, 'Next fixture')
  assert.equal(await cursor(), stableCursor)
  await waitFor(() => tab().faviconUrl === nextIcon, 'Reload must restore the icon')
  assert.match((await agent('back')).url, /\/slow$/)
  assert.match((await agent('forward')).url, /\/next$/)
  const logs = await agent('console', { level: 'warning', filter: 'fixture-console-message' })
  assert.ok(logs.logs.some(log => log.message === 'fixture-console-message' && log.source.startsWith(url) && log.line > 0))

  const second = await manual('open', { url })
  assert.equal(tab(firstId).agentControlled, true)
  assert.equal(tab(second.tab_id).agentControlled, false)
  await waitFor(() => tab(second.tab_id).faviconUrl === firstIcon, 'Manual tab retains its website icon')
  const secondPage = host.contentView.children.find(view => view.webContents !== page).webContents
  const secondCursor = () => secondPage.executeJavaScript('document.getElementById("__seekclaw_ai_cursor_host__")?.style.transform || null')
  assert.equal(await secondCursor(), null)
  await manual('select', { tab_id: firstId })
  assert.equal(await cursor(), stableCursor)
  await agent('select', { tab_id: second.tab_id })
  assert.notEqual(await secondCursor(), stableCursor)
  await agent('hover', { x: 260, y: 200 })
  const secondPosition = await secondCursor()
  onChanged = state => {
    if (state.scope === scope && state.busy) {
      onChanged = () => {}
      browser.pause(scope, true)
    }
  }
  const inFlight = agent('hover', { x: 850, y: 600 }).catch(error => error)
  assert.match((await inFlight).message, /取消|暂停/)
  assert.ok(browser.state(scope).tabs.every(tab => !tab.agentControlled && tab.faviconUrl?.startsWith('data:image/png;base64,')))
  await waitFor(async () => !await cursor() && !await secondCursor(), 'Pause must hide both tab cursors')
  await manual('select', { tab_id: firstId })
  await assert.rejects(agent('snapshot'), /用户已暂停/)
  await assert.rejects(agent('type', { text: 'Paused' }), /用户已暂停/)
  browser.pause(scope, false)
  await waitFor(async () => await cursor() === stableCursor && !!await secondCursor(), 'Resume restores independent cursor positions')
  assert.equal(await secondCursor(), secondPosition)

  const popup = async (execute, sourceId) => {
    const before = new Set(browser.state(scope).tabs.map(tab => tab.id))
    const sourceSnapshot = await manual('select', { tab_id: sourceId })
    await execute('click', { tab_id: sourceId, ...target('New tab link', sourceSnapshot) })
    let child
    await waitFor(() => {
      child = browser.state(scope).tabs.find(tab => !before.has(tab.id) && tab.url === url + '/popup' && !tab.loading)
      return child
    }, 'Expected target=_blank to open an isolated tab')
    return child
  }
  const manualSource = await manual('open', { url })
  const manualChild = await popup(manual, manualSource.tab_id)
  assert.equal(tab(manualSource.tab_id).agentControlled, false)
  assert.equal(manualChild.agentControlled, false)
  await manual('close', { tab_id: manualChild.id })
  const agentChild = await popup(agent, manualSource.tab_id)
  assert.equal(tab(manualSource.tab_id).agentControlled, true)
  assert.equal(agentChild.agentControlled, true)
  await manual('close', { tab_id: agentChild.id })
  const idleChild = await popup(manual, manualSource.tab_id)
  assert.equal(idleChild.agentControlled, false, 'A previously controlled source must attribute its idle popup to the user')
  await manual('close', { tab_id: idleChild.id })
  browser.pause(scope, true)
  const takeoverChild = await popup(manual, manualSource.tab_id)
  await manual('close', { tab_id: takeoverChild.id })
  browser.pause(scope, false)
  assert.equal(tab(manualSource.tab_id).agentControlled, true)

  await browser.execute(other, 'session-b', { action: 'open', url })
  assert.equal((await session.fromPartition('persist:seekclaw-browser-' + other).cookies.get({ url, name: 'owner' })).length, 0)
  await assert.rejects(manual('open', { url: 'file:///private.txt' }), /HTTP/)
  assertInactive()
  console.log('PASS: offline Chromium input, trusted mouse/key/drag, Unicode at an iframe caret, corner and resized cursor, checked form snapshots, scroll, screenshot, navigation, tab and popup ownership, favicon, pause, permissions, cookie isolation and no host activation')
  }
  if (process.env.SEEKCLAW_TEST_STANDALONE_ONLY === '1') host.showInactive()
  else await exercisePanel()

  stage = 'standalone window'
  const windowOnlyScope = 'c'.repeat(64)
  const windowOnlySession = 'session-c'
  const standaloneFocus = []
  app.on('browser-window-created', (_event, created) => {
    if (created !== host) created.on('focus', () => standaloneFocus.push(created.id))
  })
  const call = (owner, sessionId, action, args) => browser.execute(owner, sessionId, { action, ...args }, 'fixture-' + ++id)
  const detached = (action, args) => call(windowOnlyScope, windowOnlySession, action, args)
  const mainWindowFocus = host.isFocused()
  const winOpen = await detached('open', { presentation: 'window', url })
  assert.equal(winOpen.presentation, 'window')
  const standalone = BrowserWindow.getAllWindows().find(candidate => candidate.getTitle().includes('独立浏览器'))
  assert.ok(standalone)
  const windowView = standalone.contentView.children.find(view => view.webContents?.getURL() === url + '/')
  assert.ok(windowView, 'Page WebContentsView must belong to the production standalone window')
  const windowPage = windowView.webContents
  const windowEval = js => standalone.webContents.executeJavaScript(js)
  const pageEval = js => windowPage.executeJavaScript(js)
  await waitFor(() => standalone.isVisible() && windowView.getVisible(), 'Standalone shell must compose the visible page view')
  assert.deepEqual(await windowEval('[typeof seekclaw, typeof seekclawBrowserWindow, document.querySelectorAll(".browser-tab").length]'), ['undefined', 'object', 1])
  assert.deepEqual(await pageEval('[typeof seekclaw, typeof seekclawBrowserWindow, typeof require]'), ['undefined', 'undefined', 'undefined'])
  assert.equal(browser.state(windowOnlyScope, 'panel').tabs.length, 0)
  const panel = await browser.openPanel(windowOnlyScope, windowOnlySession)
  assert.equal(panel.tabs.length, 1, 'Opening the panel must create its own tab when only the window exists')
  const panelId = panel.activeTabId
  const panelOpen = await detached('navigate', { tab_id: panelId, url: url + '/next' })
  assert.equal(panelOpen.presentation, 'panel')
  assert.equal(panelOpen.title, 'Next fixture')
  await detached('select', { tab_id: winOpen.tab_id })
  assert.equal((await detached('tabs')).activeTabId, winOpen.tab_id)
  assert.deepEqual((await detached('tabs')).tabs.map(item => item.presentation).sort(), ['panel', 'window'])
  assert.equal(browser.state(windowOnlyScope, 'panel').activeTabId, panelId)
  assert.equal(browser.stateForSession(windowOnlySession, 'panel').activeTabId, panelId)
  await assert.rejects(browser.execute(windowOnlyScope, windowOnlySession, { action: 'snapshot', tab_id: winOpen.tab_id }), /标签页不存在/)
  await assert.rejects(browser.execute(windowOnlyScope, windowOnlySession, { action: 'open', presentation: 'window' }), /其他浏览器宿主/)
  await assert.rejects(windowEval('seekclawBrowserWindow.command("ignored", ' + JSON.stringify({ action: 'select', tab_id: panelId }) + ')'), /标签页不存在/)
  await assert.rejects(agent('select', { tab_id: winOpen.tab_id }), /标签页不存在/)
  assert.equal((await session.fromPartition('persist:seekclaw-browser-' + windowOnlyScope).cookies.get({ url, name: 'owner' })).length, 0)
  const visibleCursor = () => pageEval('Boolean(document.getElementById("__seekclaw_ai_cursor_host__"))')
  assert.equal(await visibleCursor(), true, 'Agent-opened standalone tab shows a cursor before clicking')
  const windowSnap = await detached('snapshot')
  assert.equal(windowSnap.tab_id, winOpen.tab_id, 'Opening or selecting panel tabs must not steal the agent target')
  await detached('fill', { ...target('Notes', windowSnap), text: 'Standalone input' })
  assert.equal(await pageEval('document.querySelector("#notes").value'), 'Standalone input')
  const initialViewBounds = windowView.getBounds()
  standalone.setSize(850, 640)
  await waitFor(() => windowView.getBounds().width < initialViewBounds.width, 'Standalone view must follow window resize')
  const standaloneImage = await detached('screenshot')
  assert.ok(nativeImage.createFromBuffer(Buffer.from(standaloneImage.image.data, 'base64')).getSize().width >= 800)

  // LAN streams and coordinate input resolve only the panel selection, while the Agent stays on the window.
  let remoteFrame
  const stopStream = browser.startRemoteStream(windowOnlyScope, { width: 500, height: 550 }, frame => { remoteFrame = frame })
  const backing = BrowserWindow.getAllWindows().find(candidate => candidate !== host && candidate !== standalone &&
    candidate.contentView.children.some(view => view.webContents?.getURL() === url + '/next'))
  assert.ok(backing, 'LAN must mount only the panel tab in its backing window')
  const remotePage = backing.contentView.children.find(view => view.webContents?.getURL() === url + '/next').webContents
  await remotePage.executeJavaScript('document.querySelector("#notes").focus()')
  await browser.dispatchRemoteInput(windowOnlyScope, { type: 'insertText', text: 'LAN' })
  assert.equal(await remotePage.executeJavaScript('document.querySelector("#notes").value'), 'LAN')
  // A hidden backing window may not paint on every Chromium/platform combination.
  if (remoteFrame) assert.equal(remoteFrame.tabId, panelId)
  assert.ok(standalone.contentView.children.includes(windowView))
  assert.equal(await pageEval('document.querySelector("#notes").value'), 'Standalone input')
  stopStream()

  const currentStandalone = await detached('snapshot')
  await detached('click', target('New tab link', currentStandalone))
  await waitFor(() => browser.state(windowOnlyScope, 'window').tabs.some(item => item.url === url + '/popup' && !item.loading), 'Popup must inherit standalone presentation')
  assert.equal(browser.state(windowOnlyScope, 'panel').tabs.length, 1)
  assert.equal(BrowserWindow.getAllWindows().filter(candidate => candidate.getTitle().includes('独立浏览器')).length, 1)
  assert.equal(standalone.isFocused(), false)
  assert.deepEqual(standaloneFocus, [], 'Agent window and browser input must never activate a window')
  assert.equal(host.isFocused(), mainWindowFocus)
  standalone.close()
  await waitFor(() => standalone.isDestroyed() && windowPage.isDestroyed(), 'Closing the window must release all window WebContents')
  assert.deepEqual(browser.state(windowOnlyScope, 'window').tabs, [])
  await assert.rejects(detached('snapshot'), /标签页不存在/, 'Closed agent target must not silently switch to the panel')
  assert.equal((await detached('snapshot', { tab_id: panelId })).title, 'Next fixture')
  const reopened = await detached('open', { presentation: 'window', url })
  assert.notEqual(reopened.tab_id, winOpen.tab_id)
  const reopenedHost = BrowserWindow.getAllWindows().find(candidate => candidate.getTitle().includes('独立浏览器'))
  assert.ok(reopenedHost)
  await detached('close', { tab_id: reopened.tab_id })
  assert.equal(reopenedHost.isDestroyed(), true, 'Closing the final standalone tab must close its window')
  const autoOpen = await detached('open', { presentation: 'window', url })
  assert.equal(autoOpen.autoClose, true, 'Agent-opened standalone windows default to auto-close')
  const autoHost = BrowserWindow.getAllWindows().find(candidate => candidate.getTitle().includes('独立浏览器'))
  assert.ok(autoHost)
  await waitFor(() => autoHost.isVisible(), 'Auto-close standalone window must be visible before the turn ends')
  browser.publishConversationActivity([windowOnlySession], true)
  await waitFor(() => autoHost.isDestroyed(), 'Agent-opened standalone window must close when the turn finishes')
  const keepOpen = await detached('open', { presentation: 'window', url, auto_close: false })
  assert.equal(keepOpen.autoClose, false)
  const keepHost = BrowserWindow.getAllWindows().find(candidate => candidate.getTitle().includes('独立浏览器'))
  assert.ok(keepHost)
  await waitFor(() => keepHost.isVisible(), 'Keep-open standalone window must be visible')
  browser.publishConversationActivity([windowOnlySession], true)
  assert.equal(keepHost.isDestroyed(), false, 'auto_close=false must keep the standalone window open after the turn')
  browser.publishConversationActivity([windowOnlySession], true)
  assert.equal(keepHost.isDestroyed(), false, 'Keep-open choice survives another finished turn')
  await detached('close', { tab_id: keepOpen.tab_id })
  assert.equal(keepHost.isDestroyed(), true)
  await detached('open', { presentation: 'window', url })
  const shutdownWindow = BrowserWindow.getAllWindows().find(candidate => candidate.getTitle().includes('独立浏览器'))
  assert.ok(shutdownWindow)
  browser.dispose()
  assert.equal(shutdownWindow.isDestroyed(), true, 'Disposing the manager must close its independent windows')
  console.log('PASS: production standalone window, shell isolation, simultaneous presentations, focus, resize, popup, LAN routing, auto-close choice and reopen')
  if (observedCursorChanges.size) console.log('Cursor stability inconclusive. Screen coordinates changed during', [...observedCursorChanges])
  else console.log('Read-only cursor coordinates stayed stable across ' + cursorSamples + ' samples')

} catch (error) {
  console.error(error)
  process.exitCode = 1
} finally {
  clearTimeout(timeout)
  clearInterval(cursorInterval)
  browser?.dispose()
  host?.destroy()
  server.closeAllConnections()
  server.close()
  app.exit(process.exitCode || 0)
}
}
void run()
`)
  const env = { ...process.env }
  delete env.ELECTRON_RUN_AS_NODE
  env.SEEKCLAW_TEST_STANDALONE_ONLY = standaloneOnly ? '1' : '0'
  const child = spawn(electron, [join(temporary, 'runner.mjs')], { cwd: root, env, windowsHide: true, stdio: 'inherit' })
  const exitCode = await new Promise((resolve, reject) => { child.once('error', reject); child.once('exit', resolve) })
  if (exitCode !== 0) throw new Error(`Browser integration test exited with ${exitCode}`)
} finally {
  await rm(temporary, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 })
}
