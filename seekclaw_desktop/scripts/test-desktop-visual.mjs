// Run after pnpm build: node scripts/test-desktop-visual.mjs [path-to-out]
// Set SEEKCLAW_VISUAL_ONLY_CHROME=1 for the updater and Markdown inline-icon regressions.
// Set SEEKCLAW_VISUAL_ONLY_INLINE_ICONS=1 to run just the Markdown regression.
// Uses the production renderer and preload in a disposable Electron window.
// Main-process IPC is in-memory, and the renderer cannot make network requests.
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { access, mkdir, mkdtemp, realpath, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { fileURLToPath } from 'node:url'

const script = fileURLToPath(import.meta.url)
const root = dirname(dirname(script))
const out = resolve(process.argv[2] ?? join(root, 'out'))
const onlyAcp = process.env.SEEKCLAW_VISUAL_ONLY_ACP === '1'
const nativeOnly = process.env.SEEKCLAW_VISUAL_NATIVE_ONLY === '1'
const onlyCompaction = process.env.SEEKCLAW_VISUAL_ONLY_COMPACTION === '1'
const onlyNextTurnReasoning = process.env.SEEKCLAW_VISUAL_ONLY_NEXT_TURN_REASONING === '1'
const onlyReasoningSlider = process.env.SEEKCLAW_VISUAL_ONLY_REASONING_SLIDER === '1'
const onlyBrowserSidebar = process.env.SEEKCLAW_VISUAL_ONLY_BROWSER_SIDEBAR === '1'
const onlySidebarDrag = process.env.SEEKCLAW_VISUAL_ONLY_SIDEBAR_DRAG === '1'
const onlyBrowser = process.env.SEEKCLAW_VISUAL_ONLY_BROWSER === '1'
const onlyWorkspaceSettings = process.env.SEEKCLAW_VISUAL_ONLY_WORKSPACE_SETTINGS === '1'
const onlyProviderEditor = process.env.SEEKCLAW_VISUAL_ONLY_PROVIDER_EDITOR === '1'
const onlyArchiveDelete = process.env.SEEKCLAW_VISUAL_ONLY_ARCHIVE_DELETE === '1'
const onlyComposerStatus = process.env.SEEKCLAW_VISUAL_ONLY_COMPOSER_STATUS === '1'
const onlyBackgroundTasks = process.env.SEEKCLAW_VISUAL_ONLY_BACKGROUND_TASKS === '1'
const twoProjects = onlyComposerStatus || onlySidebarDrag
const onlyRecovery = process.env.SEEKCLAW_VISUAL_ONLY_RECOVERY === '1'
const onlyHistory = process.env.SEEKCLAW_VISUAL_ONLY_HISTORY === '1'
const onlyChildHistory = process.env.SEEKCLAW_VISUAL_ONLY_CHILD_HISTORY === '1'
const onlyPermissions = process.env.SEEKCLAW_VISUAL_ONLY_PERMISSIONS === '1'
const onlyProjectOpen = process.env.SEEKCLAW_VISUAL_ONLY_PROJECT_OPEN === '1'
const onlyProjectFolders = process.env.SEEKCLAW_VISUAL_ONLY_PROJECT_FOLDERS === '1'
const onlySplitPane = process.env.SEEKCLAW_VISUAL_ONLY_SPLIT_PANE === '1'
const onlySearch = process.env.SEEKCLAW_VISUAL_ONLY_SEARCH === '1'
const onlyChrome = process.env.SEEKCLAW_VISUAL_ONLY_CHROME === '1'
const onlyInlineIcons = process.env.SEEKCLAW_VISUAL_ONLY_INLINE_ICONS === '1'
const checkInlineIcons = onlyChrome || onlyInlineIcons
const inlineIconLinks = [
  ['Server.cs', 'src/Server.cs', 'C#'],
  ['client.ts', 'src/client.ts', 'TS'],
  ['theme.css', 'src/theme.css', 'CSS'],
  ['guide.pdf', 'docs/guide.pdf', 'PDF'],
  ['example.seekclaw-fixture', 'docs/example.seekclaw-fixture', null],
  ['Website', 'https://example.invalid/', null],
]
const splitPaneModel = 'fixture/gpt-6.2-sol'
const input = '帮我检查桌面端响应式布局。'
const reply = '视觉验收摘要'
const sessionTitle = '检查桌面端响应式布局'
const projectName = '示例桌面项目'
const newProjectFolder = '离线验收工作区'
const fixtureVersion = '9.42.17'
const models = [
  'fixture/aurora-standard', 'fixture/aurora-fast', 'fixture/team/aurora-pro', 'fixture/aurora-image',
  ...Array.from({ length: 12 }, (_, i) => `fixture/scroll-model-${String(i + 1).padStart(2, '0')}`),
  ...(onlySplitPane ? [splitPaneModel] : []),
]
const [standardModel, fastModel, proModel, imageModel] = models
const catalogLevels = {
  [standardModel]: { ordinaryLevels: ['low', 'medium', 'high', 'xhigh'], catalogDefault: 'medium' },
  [fastModel]: { ordinaryLevels: ['low', 'high'], catalogDefault: 'low' },
  [proModel]: { ordinaryLevels: ['high', 'xhigh'], catalogDefault: 'xhigh' },
  [imageModel]: { ordinaryLevels: [], catalogDefault: null },
  [splitPaneModel]: { ordinaryLevels: ['low', 'medium', 'high', 'xhigh'], catalogDefault: 'medium' },
}
const modelId = ref => ref.slice(ref.indexOf('/') + 1)
const modelName = ref => ref === proModel ? 'Aurora Pro' : modelId(ref)
const pickerOption = '[role="option"]'
const selectedOption = pickerOption + '[aria-selected="true"]'
const selectors = {
  composer: 'textarea[aria-label="消息"]',
  sidebar: 'aside[aria-label="任务与项目"]',
  collapse: 'button[aria-label="隐藏侧栏"], button[title="切换侧栏"]',
  restore: 'button[aria-label="显示侧栏"], button[title="切换侧栏"]',
  newTask: '.conversation-toolbar button[aria-label="新建任务"], .sidebar .primary-nav button.is-primary',
  send: 'button[aria-label="发送消息"]',
  model: '.model-reasoning-trigger',
  modelDialog: '.model-reasoning-popover',
  modelHeader: '.intensity-model-link',
  modelCaption: '.model-header-caption',
  modelLevel: '.intensity-model-link .intensity-title',
  modelList: '.model-reasoning-popover[data-view="model"] [role="listbox"]',
  modelIdTip: '.model-reasoning-popover .model-id-tooltip[role="tooltip"]',
  modelReset: '.model-reasoning-popover button.model-reset-btn[aria-label*="重置"]',
  modelBack: '.model-reasoning-popover button[aria-label*="返回"]',
  range: '.model-reasoning-popover input[type="range"]',
  sliderTrack: '.model-reasoning-popover .slider-rail',
  sliderDragging: '.model-reasoning-popover .slider--dragging',
  sliderFill: '.model-reasoning-popover .slider-fill',
  sliderThumb: '.model-reasoning-popover .slider-bar-thumb',
  sliderDots: '.model-reasoning-popover .slider-step-dot',
  sliderStars: '.model-reasoning-popover .slider-stars i',
  sliderEffects: '.model-reasoning-popover .slider-ultra-layer',
  sliderBurst: '.model-reasoning-popover .slider-burst',
  sliderSweep: '.model-reasoning-popover .slider-aurora',
  settings: 'button[aria-label="设置"]',
  closeSettings: 'button[title="返回应用"]',
  appMenu: 'button[aria-label="应用菜单"]',
  search: '[data-search-trigger]',
  searchDialog: 'dialog[data-search-dialog][open]',
  searchInput: '[data-search-input]',
  projectDialog: '.project-create-dialog[role="dialog"]',
  browserPanel: '.conversation-browser-panel',
  browserCollapse: 'button[aria-label="收起会话浏览器面板"]',
}

if (process.versions.electron) {
  const directory = process.argv[3]
  const temporaryParent = await realpath(tmpdir())
  assert.equal(dirname(await realpath(directory)), temporaryParent)
  assert.ok(directory.startsWith(join(temporaryParent, 'seekclaw-desktop-visual-')))
  const { app, BrowserWindow, ipcMain, nativeTheme, session } = await import('electron')
  const profile = join(directory, 'profile')
  await mkdir(profile)
  app.setPath('userData', profile)
  app.setPath('sessionData', profile)
  app.commandLine.appendSwitch('disable-background-networking')
  app.commandLine.appendSwitch('force-device-scale-factor', '1')

  const timeout = setTimeout(() => { console.error('Desktop visual runner timed out'); app.exit(1) }, 55_000)
  // Electron waits for its ESM entrypoint to finish before becoming ready.
  void (async () => {
    try {
      await app.whenReady()
      console.log('Electron visual fixture ready')
      const isolated = session.fromPartition('desktop-visual')
      const networkAttempts = []
      isolated.setPermissionRequestHandler((_contents, _permission, callback) => callback(false))
      isolated.setPermissionCheckHandler(() => false)
      isolated.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*', 'ws://*/*', 'wss://*/*'] }, (details, callback) => {
        networkAttempts.push(details.url)
        callback({ cancel: true })
      })
      await run({ BrowserWindow, ipcMain, nativeTheme, isolated, networkAttempts, directory })
      app.exit(0)
    } catch (error) {
      console.error(error)
      app.exit(1)
    } finally {
      clearTimeout(timeout)
    }
  })()
} else {
  await Promise.all([access(join(out, 'renderer', 'index.html')), access(join(out, 'preload', 'index.cjs'))])
  const { default: electron } = await import('electron')
  const directory = await mkdtemp(join(await realpath(tmpdir()), 'seekclaw-desktop-visual-'))
  const env = { ...process.env }
  delete env.ELECTRON_RUN_AS_NODE
  console.log(`Desktop visual artifacts: ${directory}`)
  const child = spawn(electron, [script, out, directory], { cwd: root, env, windowsHide: true, stdio: 'inherit' })
  // Also time out imports/startup failures before the Electron-side watchdog is installed.
  const timeout = setTimeout(() => child.kill(), 65_000)
  try {
    const code = await new Promise((resolve, reject) => { child.once('exit', resolve); child.once('error', reject) })
    assert.equal(code, 0, `Desktop visual test failed; artifacts: ${directory}`)
  } finally {
    clearTimeout(timeout)
  }
}

async function run({ BrowserWindow, ipcMain, nativeTheme, isolated, networkAttempts, directory }) {
  const workspace = join(directory, projectName)
  await mkdir(workspace)
  const secondWorkspace = join(directory, 'second-project')
  if (twoProjects) await mkdir(secondWorkspace)
  const profile = join(directory, 'profile')
  const pickedWorkspace = join(onlyProjectOpen ? join(profile, 'repo') : directory, newProjectFolder)
  await mkdir(pickedWorkspace, { recursive: true })
  const requests = []
  const unexpected = []
  const checks = []
  const handle = (channel, handler) => ipcMain.handle(channel, (_event, ...args) => handler(...args))
  const date = '2026-01-05T10:05:00.000Z'
  const acpLegacyTitle = '旧 ACP 会话的输入标题'
  const acpAcceptedTitle = '已接收的 ACP 会话标题'
  const acpFreshTitle = '新 ACP 会话首条消息'
  const saved = {
    id: 'visual-session', title: onlyAcp ? acpLegacyTitle : sessionTitle,
    titleSource: onlyAcp ? 'input' : 'manual', workspace,
    ...(onlyAcp ? { llmRounds: 1 } : {}),
    ...(onlyComposerStatus ? {
      llmRounds: 25, executionSteps: 247, inputTokens: 2_444_274, totalInputTokens: 81_475_800,
      cachedInputTokens: 79_031_526, outputTokens: 24_200, outputElapsedMs: 100_000,
    } : {}),
    createdAt: date, updatedAt: date, modelRef: standardModel, reasoningLevel: 'high', hasStarted: true
  }
  const contextUsage = {
    modelRef: standardModel, boundModelRef: standardModel, contextWindow: 128000,
    safeInputBudget: 112000, outputReserve: 16000, usedTokens: 32000, estimated: false
  }
  const requestHistory = {
    originalMessages: 9, summaries: 1, toolResults: 2, images: 0, omittedImages: 5,
    imageOmissions: [
      { reason: 'model', count: 1 }, { reason: 'recency', count: 1 }, { reason: 'budget', count: 1 },
      { reason: 'checkpoint', count: 1 }, { reason: 'future-reason', count: 1 }
    ]
  }
  const savedTurnUsage = {
    totalInputTokens: 1200, outputTokens: 80, cachedInputTokens: 300, elapsedMs: 2400, ttftMs: 800, outputElapsedMs: 1600
  }
  const other = { ...saved, id: 'previous-session', title: '整理发布说明和截图', updatedAt: '2026-01-04T10:00:00.000Z' }
  const diff = 'diff --git a/src/desktop.ts b/src/desktop.ts\n--- a/src/desktop.ts\n+++ b/src/desktop.ts\n@@ -1,2 +1,3 @@\n export const title = "SeekClaw"\n-export const paneWidth = 280\n+export const paneWidth = 256\n+export const allowCollapse = true\n'
  const transcript = [
    { role: 'user', text: input },
    {
      role: 'assistant', text: '', thinking: '先核对窗口宽度和输入区，再检查工作面板。', toolCalls: [
        { id: 'fixture-read', name: 'read_file', input: '{"path":"src/desktop.ts"}' },
        { id: 'fixture-edit', name: 'edit_file', input: '{"path":"src/desktop.ts"}' },
      ]
    },
    { role: 'tool', text: '读取 24 行。', toolCallId: 'fixture-read', toolName: 'read_file', toolFilePath: 'src/desktop.ts' },
    { role: 'tool', text: '已更新侧栏尺寸。', toolCallId: 'fixture-edit', toolName: 'edit_file', toolFilePath: 'src/desktop.ts', toolDiff: diff },
    { role: 'assistant', modelRef: models[0], text: `### ${reply}\n\n侧栏可折叠，消息和输入区继续使用独立的内容列。\n\n1. 宽屏：保持聊天内容可读。\n2. 窄窗：保留发送与模型操作。\n\n${'```'}ts\nexport const desktopLayout = { sidebar: "collapsible", composer: "always-reachable" };\n${'```'}\n\n| 场景 | 预期 |\n| --- | --- |\n| 工作面板 | 聊天仍可用 |\n| 跟随系统 | 及时切换明暗 |` },
  ]
  if (checkInlineIcons) {
    transcript.push({ role: 'assistant', modelRef: standardModel, text: [
      '### Inline icon alignment fixture',
      ...inlineIconLinks.map(([label, href]) => `H [${label}](${href}) H`),
    ].join('\n\n') })
  }
  let configuredDefault = standardModel
  let acpStatus = { enabled: nativeOnly, available: nativeOnly }
  let savedAcpStatus = acpStatus
  let pendingAcpSave
  const acpRestartAttempts = []
  const acpRelaunches = []
  handle('acp:set-enabled-and-restart', async enabled => {
    acpRestartAttempts.push(enabled)
    if (pendingAcpSave) await pendingAcpSave
    savedAcpStatus = { ...acpStatus, enabled, available: enabled || acpStatus.available }
    acpRelaunches.push(enabled)
  })
  const acpReply = '来自离线 ACP 的响应'
  const acpResetPrompt = 'ACP reset to defaults'
  const acpResetReply = '已恢复 ACP 默认选项'
  const acpModels = [
    { modelId: 'fixture-acp', name: 'ACP Fixture Model' },
    { modelId: 'fixture-second', name: 'Gemini Fixture with a Long Display Name' }
  ]
  const [defaultAcpModel, alternateAcpModel] = acpModels
  const defaultAcpEfforts = [
    { value: 'agy-balanced', name: 'Balanced' },
    { value: 'agy-focused', name: 'Focused' }
  ]
  const alternateAcpEfforts = [
    { value: 'agy-quick', name: 'Quick' },
    { value: 'agy-expansive', name: 'Expansive' }
  ]
  const [defaultAcpEffort, focusedAcpEffort] = defaultAcpEfforts
  const [, alternateAcpEffort] = alternateAcpEfforts
  const effortOptionsFor = model => model === alternateAcpModel.modelId ? alternateAcpEfforts : defaultAcpEfforts
  const acpQuota = { groups: [
    {
      label: 'ACP Fixture Quota A', models: [defaultAcpModel.name], limits: [
        { kind: 'weekly', remainingPercent: 78 }, { kind: 'fiveHour', remainingPercent: 36 }
      ]
    },
    {
      label: 'ACP Fixture Quota B', models: [alternateAcpModel.modelId], limits: [
        { kind: 'weekly', remainingPercent: 17 }, { kind: 'fiveHour', remainingPercent: 84 }
      ]
    }
  ] }
  const acpQuotaUnavailable = { groups: [], detail: 'Antigravity 额度暂不可用' }
  let acpQuotaSnapshot = acpQuota
  const acpModes = [
    { value: 'default', name: 'Default' },
    { value: 'accept-edits', name: 'Accept edits' },
    { value: 'auto', name: 'Auto' },
    { value: 'plan', name: 'Plan' },
  ]
  const acpSessionDetails = (model = defaultAcpModel.modelId, effort = effortOptionsFor(model)[0].value, singleton = false, mode = 'default') => ({
    models: { currentModelId: model, availableModels: singleton ? [defaultAcpModel] : acpModels },
    configOptions: [
      { id: 'mode', category: 'mode', type: 'select', currentValue: mode, options: acpModes },
      { category: 'thought_level', currentValue: effort, options: singleton ? [defaultAcpEffort] : effortOptionsFor(model) },
    ],
  })
  let freshAcpSessionId
  let resolveAcpReply
  let acceptFreshAcpTitle
  let resolveAcpCrash
  const acpHistoryText = '用户：离线历史预览'
  const acpBindingReason = 'The previous Antigravity turn was interrupted. Its remote history could not be verified.'
  const acpBindingDraft = '  ACP binding draft  \n请继续原任务。  '
  const acpBindingReply = 'ACP 绑定恢复成功'
  const acpHistoryOptions = [
    { messageId: 42, preview: '旧轮次：核对设置布局' },
    { messageId: 18, preview: '旧轮次：读取项目文档' }
  ]
  let legacyAcpBinding = 'legacy'
  let pendingSelectedHistory
  let pendingBindingFailure
  const legacyHistoryPreview = ids => {
    if (legacyAcpBinding === 'bound') return { required: false, text: null, revision: null, options: [] }
    const selected = ids.map(id => {
      const option = acpHistoryOptions.find(item => item.messageId === id)
      assert.ok(option, 'Unknown history option ' + id)
      return option.preview
    })
    const interrupted = legacyAcpBinding === 'interrupted'
    const excerpt = interrupted ? acpBindingReason + '\n\n用户：重新绑定后的历史预览' : acpHistoryText
    const extra = selected.length ? [...selected, ...Array(24).fill('Antigravity：所选轮次的详细内容')] : []
    return {
      required: true,
      text: [excerpt, ...extra].join('\n'),
      revision: [interrupted ? 'fixture-recovery' : 'fixture-legacy', ...ids].join('-'),
      options: acpHistoryOptions
    }
  }
  const approvalCommand = `# offline fixture\nWrite-Output '${'longtoken'.repeat(160)}'\n# end of command`
  const approvalTitle = approvalCommand.split('\n')[1].slice(0, 200)
  const approvalArgs = { command: approvalCommand, cwd: workspace }
  const acpApprovalDecision = new Map()
  const reasoningPreferences = new Map()
  const requestDefault = ref => reasoningPreferences.get(ref) ?? catalogLevels[ref]?.catalogDefault ?? 'auto'
  let pendingModelWrite
  const modelSessionId = 'model-fixture-session'
  const modelSessionTitle = '模型选择验收任务'
  const modelReply = '已绑定验收模型'
  const sessions = new Map([
    [saved.id, { header: saved, messages: transcript, global: false }],
    [other.id, { header: other, messages: transcript, global: true }],
  ])
  if (onlySidebarDrag) {
    const header = { ...other, id: 'extra', title: '检查文件清单', updatedAt: '2026-01-01T10:00:00.000Z' }
    sessions.set(header.id, { header, messages: transcript, global: true })
  }
  const historyImage = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jHKsAAAAASUVORK5CYII='
  const earlierPrompt = '较早的记录应保留在本轮之前'
  let earlierPage = Promise.withResolvers()
  let failEarlierPage = false
  const earlierReads = id => requests.filter(({ method, params }) =>
    method === 'session.get' && params.id === id && params.history?.before).length
  const retryPrompt = '分页后重试本条消息'
  let retryAttempt = 0
  let retryTail = []
  const historyRows = (rows, start) => rows.map((row, index) => ({
    ...row, transcriptIndex: index + start, historyMessageId: 'row-' + (index + start)
  }))
  const historyEarlier = historyRows([
    { role: 'user', text: earlierPrompt },
    { role: 'assistant', text: '已收到早先的记录。' }
  ], 0)
  const historyRecent = historyRows(transcript, historyEarlier.length)
  historyRecent[0].images = [{ id: 'image1', name: '历史截图.png', mediaType: 'image/png',
    data: '', sizeBytes: Buffer.from(historyImage, 'base64').length, historyImageIndex: 0 }]
  Object.assign(historyRecent[3], { toolDiff: undefined, historyToolDiff: true, historyToolResult: true })
  const childTask = { id: 'subtask', sessionId: 'child-history', parent: saved.id, sourceToolId: 'spawn',
    role: 'coder', name: '代码检查', status: 'completed', sessionWorkspace: workspace, startedAt: date, output: '检查完成' }
  if (onlyChildHistory) {
    sessions.get(saved.id).messages = historyRows([transcript[0],
      { role: 'assistant', text: '', toolCalls: [{ id: 'spawn', name: 'subagent',
        detail: '{"action":"spawn","role":"coder","name":"代码检查"}', historyInputIndex: 0 }] },
      { role: 'tool', text: JSON.stringify(childTask), toolCallId: 'spawn', toolName: 'subagent' },
      { role: 'assistant', text: '### ' + reply }
    ], 64)
  }
  const secondProjectSession = {
    ...saved, id: 'second-project-session', title: '第二个项目的会话', workspace: secondWorkspace,
    updatedAt: '2026-01-02T10:05:00.000Z'
  }
  if (onlyComposerStatus) sessions.set(secondProjectSession.id, { header: secondProjectSession, messages: transcript, global: false })
  const splitSession = {
    ...saved, id: 'split-pane-fixture', title: '文件预览与长会话验收',
    modelRef: splitPaneModel, reasoningLevel: 'ultra', updatedAt: '2026-01-04T20:00:00.000Z',
  }
  const splitPreview = 'settings-workspace-preview.html'
  const splitPreviewHtml = '<!doctype html><meta charset="utf-8"><h1>Offline workspace preview</h1>'
  const splitLog = 'FixtureSuite_' + '0123456789abcdef'.repeat(200)
  const splitMarkers = { ordinary: '普通图文消息', log: '长测试日志', tail: '打开离线工作区预览' }
  const previewReads = []
  if (onlySplitPane) {
    const data = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jHKsAAAAASUVORK5CYII='
    const images = ['布局截图甲.png', '布局截图乙.png'].map((name, index) => ({
      id: `split-image-${index}`, name, mediaType: 'image/png', data, sizeBytes: Buffer.from(data, 'base64').length,
    }))
    const earlierTurns = Array.from({ length: 64 }, (_, index) => [
      { role: 'user', text: `布局验收 ${index + 1}` },
      { role: 'assistant', text: `这是前面的常规对话 ${index + 1}。\n\n继续检查聊天和工作区的布局。` },
    ]).flat()
    const mixedTurns = [
      { role: 'user', text: '请检查普通段落在分栏中的布局。' },
      { role: 'assistant', text: `### ${splitMarkers.ordinary}\n\n普通文本和列表应保持可读。\n\n- 控件布局\n- 聊天滚动` },
      { role: 'user', text: '请确认以下不换行的测试标识。\n\n' + splitLog },
      { role: 'assistant', text: [`### ${splitMarkers.log}`, '', '```text', splitLog, 'PASS: 126 layout tests', '```'].join('\n') },
      { role: 'user', text: '检查这两张验收图片。', images },
      { role: 'assistant', text: '已核对两张布局图，图文和测试日志应共享同一聊天列。' },
      { role: 'user', text: '打开工作区设置的 HTML 预览。' },
      { role: 'assistant', text: `### ${splitMarkers.tail}\n\n[${splitPreview}](./${splitPreview})` },
    ]
    sessions.set(splitSession.id, { header: splitSession, messages: [...earlierTurns, ...mixedTurns], global: false })
    handle('app:read-link-preview', (href, requestedWorkspace) => {
      assert.equal(href, './' + splitPreview)
      assert.equal(requestedWorkspace, workspace)
      previewReads.push(href)
      return {
        ok: true, kind: 'html', path: join(workspace, splitPreview), name: splitPreview, ext: '.html',
        language: 'html', content: splitPreviewHtml, sizeBytes: Buffer.byteLength(splitPreviewHtml),
      }
    })
  }
  const archivedFixture = { ...other, id: 'archived-fixture', title: '示例归档任务', archived: true }
  const projectArchivedFixture = { ...saved, id: 'project-archived-fixture', title: '项目内归档记录', archived: true }
  const archiveGate = Promise.withResolvers()
  const deletions = []
  if (onlyArchiveDelete) {
    for (let i = 1; i <= 14; i++) {
      const global = i <= 11
      const id = 'archive-' + i
      const header = { ...(global ? archivedFixture : projectArchivedFixture), id, title: '归档记录 ' + i }
      if (!global) header.worktree = { status: 'active', path: join(directory, 'managed', id) }
      sessions.set(id, { header, messages: [], global })
    }
  }
  if (onlyWorkspaceSettings || onlySearch) {
    sessions.set(archivedFixture.id, {
      header: archivedFixture, messages: [{ role: 'assistant', text: '### 已归档的对话内容' }], global: true,
    })
    sessions.set(projectArchivedFixture.id, { header: projectArchivedFixture, messages: [], global: false })
  }
  const rankedSearchTitles = ['预备检查', '预备检查 部署', '发布前预备检查']
  if (onlySearch) {
    for (const [index, title] of rankedSearchTitles.entries()) {
      const id = `search-ranking-${index}`
      sessions.set(id, {
        header: { ...other, id, title, updatedAt: `2026-01-0${index + 1}T10:05:00.000Z` },
        messages: [], global: true
      })
    }
  }
  const compactSession = {
    ...saved, id: 'compaction-fixture-session', title: '上下文压缩验收任务',
    updatedAt: '2026-01-03T10:00:00.000Z'
  }
  const compactTranscript = Array.from({ length: 18 }, (_, i) => [
    { role: 'user', text: '压缩验收历史请求 ' + String(i + 1) },
    { role: 'assistant', text: '这里是压缩前已有的对话历史。'.repeat(4) },
  ]).flat()
  let pendingCompaction
  let pendingCompactionCancel
  let pendingRecoveryChat
  const reasoningTurnFirstPrompt = '用当前思考强度执行本轮'
  const reasoningTurnSecondPrompt = '用新思考强度执行下轮'
  let releaseFirstReasoningTurn
  let releaseReasoningSave
  let releaseSliderSave
  const sliderSaveError = 'Offline fixture rejected the reasoning level'
  const notifications = []
  let modeSave
  if (onlyPermissions) {
    saved.approvalMode = 'manual'
    other.approvalMode = 'guardrail'
  }
  const reasoningAtTurnStart = []
  const recoveryRequestId = 701
  let disconnectedTurn
  let resumeConnection
  let recoveredStatus = 'running'
  let visualWorktreesEnabled = true
  let pendingQuestion
  const resumedPrompt = '重连后确认再发这一条'
  const steerPrompt = '先核对测试结果'
  let steerReceipt
  const recoveredText = '重连后取回的实时输出'
  const concurrencyLimits = new Map()
  let pendingBackgroundTurn
  let backgroundTurnSequence = 0
  let holdBackgroundTaskLists = false
  let backgroundListResponses = 0
  const pendingBackgroundListGates = []
  if (onlyComposerStatus) concurrencyLimits.set(saved.id, 100)
  const backgroundTaskDue = () => new Date(Date.now() + 37 * 60_000).toISOString()
  let backgroundSchedules = []
  let backgroundCommands = []
  if (onlyBackgroundTasks) {
    backgroundSchedules = [{
      id: 'inspect-build', name: '巡检构建', workspace, sessionId: saved.id, prompt: '检查构建状态',
      cron: '0 * * * *', enabled: true, notificationPolicy: 'changes', nextRunAt: backgroundTaskDue(),
      createdAt: date, updatedAt: date
    }]
    backgroundCommands = [{ sessionId: 'cmd-preview', command: 'pnpm run dev', status: 'running', pty: false }]
  }
  const result = data => ({ data: JSON.stringify(data) })
  const daemon = {
    'protocol.info': {
      capabilities: (onlyRecovery || onlyComposerStatus) ? ['turn-recovery', 'agent.steer-receipts'] : [],
      methods: (onlyRecovery || onlyComposerStatus) ? ['subagent.concurrency.get', 'subagent.concurrency.set'] : []
    },
    'project.list': [
      { id: 'visual-project', name: projectName, path: workspace, createdAt: date, updatedAt: date,
        ...(onlyProjectFolders ? { workspaceFolders: [pickedWorkspace] } : {}) },
      ...(twoProjects ? [{ id: 'second-project', name: '第二个项目', path: secondWorkspace, createdAt: date, updatedAt: date }] : [])
    ],
    'workspace.get': { path: workspace, name: projectName, mode: 'ask' },
    'model.list': models,
    'config.status': { hasAnomaly: false },
    'ssh.list': { connections: [] },
    'goal.get': null,
    'command.list': [],
    'subagent.list': [],
    'subagent.status': [],
    'routing.get': { failoverEnabled: false, deepSeekOptimizationEnabled: false },
    'provider.list': [],
    'mcp.list': [],
    'skill.list': [],
    'schedule.list': onlyWorkspaceSettings ? [
      { id: 'daily', name: '每日检查', enabled: true, cron: '0 9 * * *', prompt: '检查项目', createdAt: date, updatedAt: date },
      { id: 'weekly', name: '每周汇总', enabled: false, cron: '0 9 * * 1', prompt: '生成周报', createdAt: date, updatedAt: date }
    ] : [],
  }
  handle('app:info', () => ({
    version: fixtureVersion, platform: process.platform, supportsMica: false, runtimeMode: 'desktop',
    defaultWorkspace: workspace, documentsPath: join(directory, 'documents'), userProfilePath: profile
  }))
  const updateNativeColors = () => {
    const dark = nativeTheme.shouldUseDarkColors
    window.setBackgroundColor(dark ? '#181818' : '#ffffff')
    if (process.platform !== 'darwin') window.setTitleBarOverlay({
      color: dark ? '#181818' : '#ffffff', symbolColor: dark ? '#ffffff' : '#1a1c1f', height: 46,
    })
  }
  handle('app:set-theme', theme => { nativeTheme.themeSource = theme; updateNativeColors() })
  handle('app:set-window-material', () => { })
  handle('app:set-zoom-factor', factor => {
    if (onlyComposerStatus) window.webContents.setZoomFactor(factor)
  })
  if (onlyReasoningSlider || onlyPermissions || onlyHistory) {
    handle('app:notify', (title, body) => { notifications.push({ title, body }) })
  }
  handle('daemon:connect', async () => {
    if (resumeConnection) await resumeConnection.promise
    if (pendingQuestion) window.webContents.send('daemon:event', pendingQuestion)
    return { connected: true, endpoint: 'offline:visual-fixture' }
  })
  handle('daemon:request', async (method, params, options) => {
    requests.push({ method, params })
    if (onlyBackgroundTasks) {
      if (method === 'schedule.list' || method === 'command.list') {
        if (holdBackgroundTaskLists) {
          const gate = Promise.withResolvers()
          pendingBackgroundListGates.push(gate)
          await gate.promise
        }
        backgroundListResponses++
        return result(method === 'schedule.list' ? backgroundSchedules : backgroundCommands)
      }
      if (method === 'chat') {
        assert.equal(params.sessionId, saved.id)
        assert.equal(pendingBackgroundTurn, undefined, 'Only one fixture model turn runs at a time')
        const request = pendingBackgroundTurn = {
          id: 810 + backgroundTurnSequence++,
          message: params.message,
          ...Promise.withResolvers()
        }
        try {
          const reply = await request.promise
          sessions.get(saved.id).messages.push(
            { role: 'user', text: params.message },
            { role: 'assistant', text: reply }
          )
          return { id: request.id, event: 'done', data: reply }
        } finally {
          if (pendingBackgroundTurn === request) pendingBackgroundTurn = undefined
        }
      }
      if (method === 'schedule.toggle') {
        const schedule = backgroundSchedules.find(item => item.id === params.id)
        assert.ok(schedule, 'Unknown background fixture schedule ' + params.id)
        schedule.enabled = params.enabled
        schedule.nextRunAt = schedule.enabled ? backgroundTaskDue() : null
        return result(schedule)
      }
      if (method === 'command.terminate') {
        assert.equal(params.sessionId, saved.id)
        const command = backgroundCommands.find(item => item.sessionId === params.commandId)
        assert.ok(command, 'Unknown background fixture command ' + params.commandId)
        backgroundCommands = backgroundCommands.filter(item => item !== command)
        return result({ sessionId: command.sessionId, status: 'cancelled' })
      }
    }
    if (method === 'advanced.get') return result({
      networkEnabled: true, worktreesEnabled: visualWorktreesEnabled, crossSessionMemoryEnabled: false,
      failoverEnabled: false, deepSeekOptimizationEnabled: false, computerUseEnabled: false, computerUseDriver: 'auto'
    })
    if (method === 'advanced.set') {
      if (typeof params.worktreesEnabled === 'boolean') visualWorktreesEnabled = params.worktreesEnabled
      return result({ worktreesEnabled: visualWorktreesEnabled })
    }
    if (method === 'memory.list') return result([])
    if (method === 'subagent.concurrency.get' || method === 'subagent.concurrency.set') {
      assert.ok(sessions.has(params.id))
      if (method === 'subagent.concurrency.set') concurrencyLimits.set(params.id, params.limit)
      const limit = concurrencyLimits.get(params.id) ?? null
      return result({
        sessionLimit: limit, defaultLimit: 3, maxLimit: 100, running: onlyComposerStatus && limit === 100 ? 100 : 0, starting: 0,
        turnStarted: null, turnStartLimit: Math.max(10, limit ?? 3)
      })
    }
    if ((onlyProjectOpen || onlyProjectFolders) && method === 'project.upsert') {
      if (onlyProjectOpen) assert.equal(params.path, pickedWorkspace)
      return result({ ...params, createdAt: date, updatedAt: date })
    }
    if (onlyProjectOpen && method === 'workspace.open') {
      const opens = requests.filter(request => request.method === 'workspace.open').length
      return result({ path: opens === 1 ? profile : dirname(pickedWorkspace), mode: 'ask' })
    }
    if (twoProjects && method === 'workspace.open') return result({ path: params.path, mode: 'ask' })
    if (onlySidebarDrag && method === 'session.move') {
      const session = sessions.get(params.id)
      assert.ok(session)
      assert.equal(session.global ? params.global : params.workspace, session.global ? true : session.header.workspace)
      const target = daemon['project.list'].find(project => project.id === params.targetProjectId)
      assert.ok(params.targetGlobal || target)
      session.global = Boolean(params.targetGlobal)
      session.header.workspace = target?.path
      return { data: params.id }
    }
    const pending = pendingModelWrite
    if (pending && (method === 'model.switch' && params.model === pending.model ||
      method === 'session.update' && params.modelRef === pending.model)) await pending.ready
    if (method === 'acp.status') return result(acpStatus)
    if (method === 'acp.quota') return result(acpQuotaSnapshot)
    if (method === 'acp.options') {
      assert.equal(acpStatus.enabled, true)
      const model = params?.acpModel ?? defaultAcpModel.modelId
      assert.ok(acpModels.some(choice => choice.modelId === model), 'ACP discovery must target an advertised model')
      return result({ ...acpSessionDetails(model), defaultModelId: defaultAcpModel.modelId, defaultReasoningId: defaultAcpEffort.value })
    }
    if (method === 'acp.probe') {
      const executablePath = params?.executablePath ?? acpStatus.executablePath
      const status = { ...acpStatus, executablePath, resolvedExecutablePath: executablePath, available: true, version: '1.5.20' }
      if (executablePath === acpStatus.executablePath) acpStatus = status
      return result(status)
    }
    if (method === 'acp.update') {
      assert.equal(Object.hasOwn(params, 'enabled'), false, 'ACP toggle must use the restart IPC')
      savedAcpStatus = acpStatus = { ...acpStatus, ...params }
      window.webContents.send('daemon:event', { id: 0, event: 'acp.changed', data: '', details: acpStatus })
      return result(acpStatus)
    }
    if (method === 'acp.historyPreview') {
      assert.ok(Array.isArray(params.acpHistoryMessageIds), 'Desktop passes an explicit history selection')
      if (params.sessionId === freshAcpSessionId) return result({ required: false })
      assert.equal(params.sessionId, saved.id)
      const history = legacyHistoryPreview(params.acpHistoryMessageIds)
      if (params.acpHistoryMessageIds.length && pendingSelectedHistory) {
        const gate = pendingSelectedHistory
        pendingSelectedHistory = undefined
        await gate.promise
      }
      return result(history)
    }
    if (onlyPermissions && method === 'agent.mode.switch') {
      assert.equal(params.sessionId, saved.id)
      assert.equal(params.workspace, workspace)
      modeSave = Promise.withResolvers()
      await modeSave.promise
      saved.approvalMode = params.mode
      return { data: params.mode }
    }
    if (method === 'agent.mode.get') return { data: onlySplitPane ? 'full' : sessions.get(params.sessionId)?.header.approvalMode ?? 'ask' }
    if (method === 'model.catalog') {
      return result(models.map(ref => ({
        ref, provider: 'fixture', id: modelId(ref), displayName: modelName(ref),
        active: ref === configuredDefault, configuredDefault: ref === configuredDefault,
        requestDefaultReasoningLevel: requestDefault(ref),
        reasoning: {
          ordinaryLevels: catalogLevels[ref]?.ordinaryLevels ?? [],
          selectionLevels: [...(catalogLevels[ref]?.ordinaryLevels.length ? catalogLevels[ref].ordinaryLevels : ['auto']), 'ultra'],
          configuredDefault: null, catalogDefault: catalogLevels[ref]?.catalogDefault ?? null,
          source: catalogLevels[ref] ? 'catalog' : 'unknown',
        },
        capabilities: { reasoning: Boolean(catalogLevels[ref]?.ordinaryLevels.length), vision: ref === imageModel }
      })))
    }
    if (method === 'model.switch') {
      assert.ok(models.includes(params.model), 'Unknown fixture default model')
      configuredDefault = params.model
      if (params.reasoningLevel !== undefined) reasoningPreferences.set(configuredDefault, params.reasoningLevel)
      return { data: 'switched to ' + configuredDefault }
    }
    if (method === 'project.contextUsage') {
      assert.equal(params.id, 'visual-project')
      return result({
        contextWindow: 128000, safeInputBudget: 96000,
        rules: [{ id: 'workspace-rules', label: 'AGENTS.md', tokens: 512 }], skills: [], mcp: []
      })
    }
    if (method === 'session.list') {
      return result([...sessions.values()].filter(session => session.global === Boolean(params?.global)
        && (!twoProjects || session.global || session.header.workspace === params.workspace)).map(session => session.header))
    }
    if (onlyProviderEditor && method === 'provider.models.preview') {
      if (requests.filter(request => request.method === method).length === 1)
        throw new Error('Model list request failed for fixture (HTTP 401): invalid_api_key')
      return result([{ id: 'fetched-model' }])
    }
    if (onlyProviderEditor && method === 'provider.upsert') {
      daemon['provider.list'] = [{ ...params, name: params.id, active: true }]
      return result(true)
    }
    if (onlyArchiveDelete && method === 'session.delete') {
      const session = sessions.get(params.id)
      assert.ok(session?.header.archived)
      assert.equal(options?.timeoutMs, 300_000)
      assert.deepEqual(params, { id: params.id, requireArchived: true, ...(session.global ? { global: true } : { workspace }) })
      deletions.push(params.id)
      if (deletions.length === 1) {
        await archiveGate.promise
        throw new Error('请先停止正在运行的子代理。')
      }
      sessions.delete(params.id)
      return { data: params.id }
    }
    if (onlySearch && method === 'session.archive') {
      const session = sessions.get(params.id)
      assert.ok(session)
      assert.equal(session.global ? params.global : params.workspace, session.global ? true : session.header.workspace)
      session.header.archived = params.archived
      return result(true)
    }
    if (method === 'worktree.create') {
      assert.equal(params.sessionId, saved.id)
      assert.equal(params.workspace, workspace)
      assert.equal(params.baseRef, 'HEAD')
      const session = sessions.get(params.sessionId)
      assert.ok(session && !session.header.worktree)
      session.header.worktree = { status: 'active', path: join(directory, 'fixture-worktree') }
      return result(session.header.worktree)
    }
    if (onlyChildHistory && method === 'subagent.list') return result([childTask])
    if (onlyChildHistory && method === 'subagent.status' && params.taskId) {
      assert.equal(params.sessionId, saved.id)
      assert.equal(params.taskId, childTask.id)
      return result(childTask)
    }
    if (onlyChildHistory && method === 'session.get' && params.id === childTask.sessionId) {
      assert.equal(params.history.limit, 64)
      const { before, after } = params.history
      if (before) {
        assert.equal(before, 'child-before')
        await earlierPage.promise
      }
      const rows = Array.from({ length: 10 }, (_, i) => [
        { role: 'user', text: '检查文件 ' + (i + (before ? 1 : 11)) },
        { role: 'assistant', text: '核对结果 ' + (i + (before ? 1 : 11)) }
      ]).flat()
      return result({ id: childTask.sessionId, parentSessionId: saved.id, workspace, createdAt: date, updatedAt: date,
        messages: after ? [] : historyRows(rows, before ? 0 : 20),
        history: { version: 'v1', before: before ? null : 'child-before', after: 'child-end', moreAfter: false, reset: false } })
    }
    if (onlyHistory && method === 'session.get' && params.id === other.id) {
      const { before, after, limit, includeTimeline } = params.history
      const end = before ? Number(before) : 194
      const start = after ? end : before ? end - limit : 192
      const prompt = i => ({ text: '历史问题 ' + (i + 1), timestamp: Date.parse(date) + i * 60000 })
      const earlierTurns = includeTimeline && !before && !after
        ? Array.from({ length: start / 2 }, (_, i) => ({ historyMessageId: 'row-' + (2 * i), ...prompt(i) }))
        : undefined
      const rows = Array.from({ length: (end - start) / 2 }, (_, i) => [
        { role: 'user', ...prompt(start / 2 + i) },
        { role: 'assistant', text: '历史回答 ' + (start / 2 + i + 1) + '\n\n详细信息'.repeat(i % 3) }
      ]).flat()
      if (before && failEarlierPage) {
        failEarlierPage = false
        await earlierPage.promise
        throw new Error('模拟历史分页失败')
      }
      if (before) await earlierPage.promise
      return result({ ...other, messages: historyRows(rows, start),
        history: { version: 'v1', before: start ? String(start) : null, after: String(end), reset: false, moreAfter: false, earlierTurns } })
    }
    if (onlyHistory && method === 'session.get' && params.id === saved.id) {
      assert.equal(params.workspace, workspace)
      assert.equal(params.history?.limit, 64)
      const { before, after, version } = params.history
      if (before || after) assert.equal(version, 'v1')
      if (before) {
        assert.equal(before, 'start')
        await earlierPage.promise
      }
      const messages = before ? historyEarlier : after === 'end' ? retryTail : after ? [] : [...historyRecent, ...retryTail]
      return result({ ...saved, messages, contextUsage,
        history: { version: 'v1', before: before ? null : 'start',
          after: before ? 'start' : retryTail.length ? 'end-retry' : 'end', reset: false, moreAfter: false } })
    }
    if (onlyHistory && method === 'chat') {
      assert.equal(params.message, retryPrompt)
      retryAttempt++
      const text = retryAttempt === 1 ? '' : '重试已完成'
      retryTail = historyRows([{ role: 'user', text: retryPrompt },
        { role: 'assistant', text, ...(text ? {} : { errorMessage: '模拟模型限流', finishReason: 'error' }) }], 7)
      if (!text) throw new Error('模拟模型限流')
      return { id: 107, event: 'done', data: text }
    }
    if (onlyHistory && method === 'session.truncate') {
      assert.equal(params.id, saved.id)
      assert.equal(params.messageId, 'row-7')
      assert.equal(params.keepCount, 7)
      retryTail = []
      return { data: '7' }
    }
    if (onlyHistory && method === 'session.history.detail') {
      assert.equal(params.id, saved.id)
      assert.equal(params.workspace, workspace)
      if (params.kind === 'image') {
        assert.equal(params.messageId, 'row-2')
        assert.equal(params.index, 0)
        return result({ data: historyImage })
      }
      assert.equal(params.messageId, 'row-5')
      assert.equal(params.kind, 'diff')
      return result({ diff })
    }
    if (method === 'session.get' || method === 'session.update') {
      const session = sessions.get(params.id)
      assert.ok(session, 'Unknown fixture session ' + params.id)
      if (method === 'session.get') return result({
        ...session.header, messages: session.messages,
        contextUsage: params.id === splitSession.id
          ? { ...contextUsage, modelRef: splitPaneModel, boundModelRef: splitPaneModel, usedTokens: 36096 }
          : params.id === saved.id ? { ...contextUsage, history: requestHistory }
            : params.id === other.id ? contextUsage : null,
        turnUsage: params.id === saved.id ? savedTurnUsage : null
      })
      if (onlyNextTurnReasoning && params.id === saved.id && params.reasoningLevel !== undefined) {
        await new Promise(resolve => { releaseReasoningSave = resolve })
      } else if (onlyReasoningSlider && params.id === saved.id && params.reasoningLevel !== undefined) {
        const rejectSave = await new Promise(resolve => { releaseSliderSave = resolve })
        releaseSliderSave = undefined
        if (rejectSave) throw new Error(sliderSaveError)
      }
      if (params.modelRef && params.reasoningLevel === undefined) {
        session.header.reasoningLevel = requestDefault(params.modelRef)
      }
      for (const key of ['title', 'modelRef', 'reasoningLevel', 'networkEnabled']) {
        if (Object.hasOwn(params, key)) session.header[key] = params[key]
      }
      return result(session.header)
    }
    if (method === 'session.new') {
      assert.ok(!sessions.has(modelSessionId), 'The model scenario should create exactly one session')
      sessions.set(modelSessionId, {
        global: Boolean(params.global), messages: [], header: {
          id: modelSessionId, workspace: params.workspace, createdAt: date, updatedAt: date,
          modelRef: params.modelRef ?? configuredDefault,
          reasoningLevel: params.reasoningLevel ?? requestDefault(params.modelRef ?? configuredDefault), hasStarted: false,
        }
      })
      return { data: modelSessionId }
    }
    if (method === 'session.compact') {
      assert.ok([compactSession.id, other.id].includes(params.id))
      if (params.cancel) {
        assert.equal(pendingCompaction?.sessionId, params.id, 'Stop should cancel the originating manual compression')
        pendingCompactionCancel = Promise.withResolvers()
        return pendingCompactionCancel.promise
      }
      assert.ok(!pendingCompaction, 'Each manual compaction starts exactly one request')
      const request = pendingCompaction = { sessionId: params.id, ...Promise.withResolvers() }
      try { return await request.promise } finally { pendingCompaction = undefined }
    }
    if (method === 'agent.approve') {
      const decision = acpApprovalDecision.get(params.approvalId)
      assert.ok(decision, `Unexpected approval id: ${params.approvalId}`)
      decision.resolve(params)
      return result({ accepted: true })
    }
    if (onlyRecovery && method === 'agent.steer') {
      assert.equal(params.clientTurnId, disconnectedTurn.id)
      assert.equal(params.sessionId, saved.id)
      if (params.statusOnly) {
        assert.equal(params.steerId, steerReceipt.id)
        assert.equal(params.message, undefined)
        return { data: 'accepted' }
      }
      assert.equal(params.message, steerPrompt)
      assert.ok(!steerReceipt)
      steerReceipt = { id: params.steerId, ...Promise.withResolvers() }
      sessions.get(saved.id).messages.push({ role: 'user', text: steerPrompt })
      return steerReceipt.promise
    }
    if (onlyRecovery && method === 'agent.answer') {
      assert.deepEqual(params, { questionId: 'question-1', answer: '继续检查' })
      assert.ok(pendingQuestion)
      window.webContents.send('daemon:event', {
        ...pendingQuestion, event: 'question_resolved', data: JSON.stringify({ questionId: 'question-1' })
      })
      pendingQuestion = undefined
      return { data: 'accepted' }
    }
    if (onlyRecovery && (method === 'agent.turnStatus' || method === 'agent.cancel')) {
      assert.equal(params.sessionId, saved.id)
      assert.equal(params.workspace, workspace)
      assert.equal(params.clientTurnId, disconnectedTurn.id)
      if (method === 'agent.cancel') {
        recoveredStatus = 'cancelled'
        sessions.get(saved.id).messages.push({ role: 'assistant', text: '已停止原任务' })
        return result({ cancelled: true })
      }
      return result({ status: recoveredStatus, revision: 1, step: 1,
        ...(params.revision === 1 ? {} : { text: recoveredText, phase: '正在执行' }) })
    }
    if (method === 'agent.cancel') {
      assert.deepEqual(params, { requestId: recoveryRequestId })
      return result({ cancelled: true })
    }
    if (method === 'chat') {
      if (onlyRecovery) {
        assert.equal(params.sessionId, saved.id)
        assert.equal(params.keepRunning, true)
        assert.match(params.clientTurnId, /^[a-f0-9-]{36}$/)
        const session = sessions.get(saved.id)
        session.messages.push({ role: 'user', text: params.message })
        if (!disconnectedTurn) {
          disconnectedTurn = { id: params.clientTurnId, ...Promise.withResolvers() }
          return disconnectedTurn.promise
        }
        assert.notEqual(params.clientTurnId, disconnectedTurn.id)
        assert.equal(params.message, resumedPrompt)
        session.messages.push({ role: 'assistant', text: '已接收待发消息' })
        return { id: 702, event: 'done', data: '已接收待发消息' }
      }
      if (params.expectedBackend === 'acp') {
        assert.equal(acpStatus.enabled, true)
        const crash = params.message === 'ACP crash draft'
        const fresh = params.message === acpFreshTitle
        const reset = params.message === acpResetPrompt
        const recovery = params.message === acpBindingDraft.trim()
        assert.equal(params.acpMode, crash || recovery ? 'default' : (fresh || reset) ? 'accept-edits' : 'plan')
        const [expectedModel, expectedEffort] = fresh || crash || recovery ? [alternateAcpModel, alternateAcpEffort]
          : reset ? [defaultAcpModel, defaultAcpEffort] : []
        assert.equal(params.acpModel, expectedModel?.modelId, 'ACP model sent with the prompt')
        assert.equal(params.acpReasoning, expectedEffort?.value, 'ACP effort sent with the prompt')
        assert.equal(params.expectedBackend, 'acp')
        const preview = fresh || reset ? { required: false } : legacyHistoryPreview(params.acpHistoryMessageIds ?? [])
        assert.equal(params.acpHistoryRevision, preview.revision ?? undefined)
        if (!preview.required) assert.equal(params.acpHistoryMessageIds, undefined)
        if (recovery) {
          if (pendingBindingFailure) {
            assert.equal(preview.required, false, 'The previous binding still appeared resumable during preflight')
            const gate = pendingBindingFailure
            pendingBindingFailure = undefined
            await gate.promise
            legacyAcpBinding = 'interrupted'
            const context = { id: 824, sessionId: params.sessionId, requestMethod: 'chat' }
            window.webContents.send('daemon:event', { ...context,
              event: 'acp.usage', data: '', details: { used: null, size: null } })
            const error = { ...context, event: 'error', data: 'Review the current history preview and send again.',
              details: { backend: 'acp', code: 'acp_history_confirmation_required' } }
            window.webContents.send('daemon:event', error)
            return error
          }
          assert.equal(legacyAcpBinding, 'interrupted', 'Recovery must follow a newly confirmed preview')
          assert.deepEqual(params.acpHistoryMessageIds, [])
          sessions.get(params.sessionId).messages.push({ role: 'user', text: params.message }, { role: 'assistant', text: acpBindingReply })
          legacyAcpBinding = 'bound'
          return { id: 825, event: 'done', data: acpBindingReply }
        }
        if (fresh) {
          assert.equal(sessions.get(params.sessionId).header.title, undefined, 'The draft placeholder must not be saved as a title')
          freshAcpSessionId = params.sessionId
          await new Promise(resolve => { acceptFreshAcpTitle = resolve })
        }
        if (reset) assert.equal(params.sessionId, freshAcpSessionId, 'Reapply the defaults to the existing ACP session')
        const sessionDetails = acpSessionDetails(params.acpModel, params.acpReasoning, reset, params.acpMode)
        if (!reset && !crash) {
          sessionDetails.defaultModelId = defaultAcpModel.modelId
          sessionDetails.defaultReasoningId = defaultAcpEffort.value
        }
        for (const [event, details] of [
          ['acp.session', sessionDetails],
          ['acp.usage', { used: 321, size: 64000 }]
        ]) window.webContents.send('daemon:event', { id: 822, event, details, data: '', sessionId: params.sessionId })
        if (reset) {
          sessions.get(params.sessionId).messages.push({ role: 'user', text: params.message }, { role: 'assistant', text: acpResetReply })
          return { id: 822, event: 'done', data: acpResetReply }
        }
        if (crash) {
          const emitApproval = (approvalId, args) => window.webContents.send('daemon:event', {
            id: 823, event: 'approval_request', data: approvalTitle, sessionId: params.sessionId, requestMethod: 'chat',
            details: { approvalId, callId: approvalId, backend: 'acp', mutating: true,
              toolName: approvalTitle, summary: approvalTitle, arguments: JSON.stringify(args) }
          })
          for (const approvalId of ['visual-acp-allow', 'visual-acp-deny']) {
            const decision = Promise.withResolvers()
            acpApprovalDecision.set(approvalId, decision)
            emitApproval(approvalId, approvalId === 'visual-acp-allow' ? approvalArgs : {})
            try { await decision.promise } finally { acpApprovalDecision.delete(approvalId) }
          }
          emitApproval('visual-acp-crash', {})
          await new Promise(resolve => { resolveAcpCrash = resolve })
          const error = 'Antigravity CLI stopped unexpectedly.'
          window.webContents.send('daemon:event', { id: 823, event: 'error', data: error,
            sessionId: params.sessionId, requestMethod: 'chat', details: { backend: 'acp' } })
          throw new Error(error)
        }
        const session = sessions.get(params.sessionId)
        const title = fresh ? acpFreshTitle : acpAcceptedTitle
        session.header = { ...session.header, title, titleSource: 'generated', hasStarted: true }
        window.webContents.send('daemon:event', { id: 0, event: 'session.title', data: '', sessionId: params.sessionId,
          details: { backend: 'acp', sessionId: params.sessionId, title, generating: false } })
        await new Promise(resolve => { resolveAcpReply = resolve })
        session.messages.push({ role: 'user', text: params.message }, { role: 'assistant', text: acpReply })
        if (!fresh) legacyAcpBinding = 'bound'
        return { id: 822, event: 'done', data: acpReply }
      }
      const session = sessions.get(params.sessionId)
      if (onlyNextTurnReasoning && session?.header.id === saved.id) {
        const level = params.reasoningLevel ?? session.header.reasoningLevel
        reasoningAtTurnStart.push({ message: params.message, level })
        if (params.message === reasoningTurnFirstPrompt) await new Promise(resolve => { releaseFirstReasoningTurn = resolve })
        session.messages.push({ role: 'user', text: params.message },
          { role: 'assistant', text: `本轮使用 ${level}`, modelRef: session.header.modelRef })
        return { id: 100 + reasoningAtTurnStart.length, event: 'done', data: `本轮使用 ${level}` }
      }
      if (session?.header.id === compactSession.id) {
        assert.ok(!pendingRecoveryChat)
        const request = pendingRecoveryChat = Promise.withResolvers()
        try { return await request.promise } finally { pendingRecoveryChat = undefined }
      }
      assert.equal(session?.header.id, modelSessionId, 'First turn must use the new fixture session')
      session.header.hasStarted = true
      session.header.title = modelSessionTitle
      session.header.titleSource = 'generated'
      session.messages.push({ role: 'user', text: params.message },
        { role: 'assistant', text: modelReply, modelRef: session.header.modelRef })
      return { id: 100, event: 'result', data: modelReply }
    }
    if (Object.hasOwn(daemon, method)) return result(daemon[method])
    unexpected.push(method)
    throw new Error(`Unstubbed visual fixture method ${method}`)
  })
  const longFixtureBranch = 'feature/long-branch-name-for-composer-in-split-view'
  const fixtureBranch = onlySplitPane ? longFixtureBranch : 'main'
  const gitBranchRequests = []
  const gitOverviewRequests = []
  let activeFixtureBranch = fixtureBranch
  let holdSecondBranch
  handle('project:git-branch', path => {
    gitBranchRequests.push(path)
    return path === secondWorkspace ? holdSecondBranch?.promise ?? 'second-project-branch' : activeFixtureBranch
  })
  handle('project:git-overview', path => {
    gitOverviewRequests.push(path)
    return { isRepository: true, root: path, branch: activeFixtureBranch, status: [' M src/desktop.ts'], diff }
  })
  handle('project:git-branches', () => [...new Set([activeFixtureBranch, longFixtureBranch])]
    .map(name => ({ name, current: name === activeFixtureBranch, isRemote: false })))
  handle('project:checkout-branch', (path, branch) => {
    assert.equal(path, workspace)
    activeFixtureBranch = branch
    return { success: true, branch }
  })
  const windowCloseRequests = []
  for (const channel of ['app:close', 'app:exit']) {
    handle(channel, () => { windowCloseRequests.push(channel) })
  }
  let folderPickerCalls = 0
  handle('app:select-workspace', () => { folderPickerCalls++; return pickedWorkspace })
  const browserOrigin = 'https://browser-fixture.invalid'
  const browserFavicon = color => 'data:image/svg+xml,' + encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><rect width="16" height="16" rx="4" fill="${color}"/></svg>`)
  const blankBrowserTab = { url: 'about:blank', loading: false, canGoBack: false, canGoForward: false }
  const browserTabs = ['页面一', '页面二'].map((title, index) => ({
    ...blankBrowserTab, id: `fixture-tab-${index + 1}`, title, url: `${browserOrigin}/page-${index + 1}`,
    faviconUrl: browserFavicon(index === 0 ? '#335bbe' : '#216d55'), agentControlled: index === 0, canGoBack: index === 0,
  }))
  const newBrowserTab = { ...blankBrowserTab, id: 'fixture-tab-new', title: '新页面' }
  const browserScope = 'visual-fixture-browser'
  let browserState = null
  const browserCommands = []
  const externalBrowserLinks = []
  const browserDecisions = []
  let browserOverlay = false
  const browserOverlays = []
  let browserLayout = null
  const browserLayouts = []
  handle('browser:state', id => browserState?.sessionId === id ? browserState : null)
  handle('browser:open', ({ sessionId }) => {
    assert.equal(sessionId, saved.id)
    return browserState ??= {
      scope: browserScope, sessionId, tabs: browserTabs,
      activeTabId: browserTabs[0].id, paused: false, busy: true, conversationRunning: false
    }
  })
  handle('browser:command', (scope, command) => {
    browserCommands.push({ scope, command })
    assert.equal(scope, browserScope)
    const { tabs, activeTabId } = browserState
    const target = tabs.find(tab => tab.id === (command.tab_id ?? activeTabId))
    if (command.action === 'open') {
      return browserState = { ...browserState, tabs: [...tabs, newBrowserTab], activeTabId: newBrowserTab.id }
    }
    if (command.action === 'close_all') {
      return browserState = { ...browserState, tabs: [], activeTabId: undefined }
    }
    if (command.action === 'close_others') {
      const keep = target ?? tabs.find(tab => tab.id === activeTabId) ?? tabs[0]
      assert.ok(keep)
      return browserState = { ...browserState, tabs: [keep], activeTabId: keep.id }
    }
    assert.ok(target)
    if (command.action === 'select') return browserState = { ...browserState, activeTabId: target.id }
    if (command.action === 'close') {
      const remaining = tabs.filter(tab => tab !== target)
      return browserState = { ...browserState, tabs: remaining, activeTabId: target.id === activeTabId ? remaining[0]?.id : activeTabId }
    }
    const changes = {
      back: { url: `${browserOrigin}/previous`, canGoBack: false, canGoForward: true },
      forward: { url: browserTabs[0].url, canGoBack: true, canGoForward: false },
      reload: {},
      navigate: { url: command.url },
    }[command.action]
    assert.ok(changes, `Unexpected fixture browser command: ${command.action}`)
    return browserState = { ...browserState, tabs: tabs.map(tab => tab === target ? { ...tab, ...changes } : tab) }
  })
  handle('app:open-link', href => {
    externalBrowserLinks.push(href)
    return { ok: true, kind: 'external', target: href }
  })
  handle('browser:approval-decide', decision => { browserDecisions.push(decision) })
  const browserOverlayFrame = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGMQlVIBAACbAFSo0dzGAAAAAElFTkSuQmCC'
  const browserOverlayCaptures = []
  let failBrowserOverlayCapture = false
  let browserApprovalPreHidden = false
  handle('browser:capture-overlay-frame', (scope, tabId) => {
    browserOverlayCaptures.push({ scope, tabId, layout: browserLayout, overlay: browserOverlay })
    assert.equal(scope, browserState?.scope, 'Capture targets the current browser scope')
    assert.equal(tabId, browserState?.activeTabId, 'Capture targets the active browser tab')
    return failBrowserOverlayCapture || browserApprovalPreHidden ? null : browserOverlayFrame
  })
  handle('browser:overlay', visible => {
    browserOverlay = visible
    browserOverlays.push(visible)
  })
  handle('browser:layout', layout => {
    browserLayout = layout
    browserLayouts.push(layout)
  })

  const updateStatus = Promise.withResolvers()
  const updateInstalls = []
  const updateChecks = []
  let updateStatusRequests = 0
  if (onlyChrome) {
    handle('desktop-update:status', () => { updateStatusRequests++; return updateStatus.promise })
    handle('desktop-update:check', (...args) => {
      assert.deepEqual(args, [], 'Manual check sends no renderer parameters')
      const check = Promise.withResolvers()
      updateChecks.push(check)
      return check.promise
    })
    handle('desktop-update:install', () => {
      const attempt = Promise.withResolvers()
      updateInstalls.push(attempt)
      return attempt.promise
    })
  } else {
    handle('desktop-update:status', () => null)
  }

  const window = new BrowserWindow({
    width: 1360, height: 880, minWidth: 760, minHeight: 620, useContentSize: true,
    show: false, titleBarStyle: 'hidden', titleBarOverlay: process.platform === 'darwin' ? false : { height: 46, color: '#ffffff', symbolColor: '#1a1c1f' },
    webPreferences: {
      preload: join(out, 'preload', 'index.cjs'), session: isolated, sandbox: true,
      contextIsolation: true, nodeIntegration: false, backgroundThrottling: false, offscreen: !checkInlineIcons
    }
  })
  window.on('close', event => {
    event.preventDefault()
    windowCloseRequests.push('BrowserWindow close')
  })
  const contents = window.webContents
  const errors = []
  let activeScenario = 'renderer startup'
  contents.setWindowOpenHandler(() => ({ action: 'deny' }))
  contents.on('will-navigate', event => event.preventDefault())
  contents.on('console-message', event => {
    if (event.level !== 'error') return
    const error = `${activeScenario}: ${event.message}`
    errors.push(error)
    console.error('Renderer error:', error)
  })
  contents.on('render-process-gone', (_event, detail) => { errors.push(`Renderer stopped: ${detail.reason}`) })
  const evaluate = (fn, ...args) => contents.executeJavaScript(`(${fn})(...${JSON.stringify(args)})`)
  const cdp = (method, params) => contents.debugger.sendCommand(method, params)
  const findText = (scope, text) => evaluate((query, label) => [...document.querySelectorAll(query)]
    .some(element => element.textContent.trim() === label && element.getClientRects().length > 0), scope, text)
  const visible = selector => evaluate(s => [...document.querySelectorAll(s)].some(el => el.getClientRects().length > 0), selector)
  const focusIs = (selector, text) => evaluate((s, label) => Boolean(document.activeElement?.matches(s) &&
    (!label || document.activeElement.textContent.trim() === label)), selector, text)
  const modelSummary = () => evaluate(s => document.querySelector(s).textContent.trim().replace(/\s+/g, ' '), selectors.model)
  const showsModel = async ref => (await modelSummary()).includes(modelName(ref))
  const reasoningWrites = from => requests.slice(from).filter(({ method, params }) =>
    method === 'session.update' && Object.hasOwn(params, 'reasoningLevel'))
  const rangeState = () => evaluate(s => {
    const element = document.querySelector(s)
    return element && { value: element.valueAsNumber, label: element.getAttribute('aria-valuetext'), max: Number(element.max) }
  }, selectors.range)
  const pressEscape = () => pressKey('Escape', 'Escape', 27)

  async function until(test, label) {
    const deadline = Date.now() + 3500
    do {
      if (await test()) return
      await delay(25)
    } while (Date.now() < deadline)
    throw new Error(`Timed out: ${label}`)
  }

  async function controlPoint(selector, text, checkHit) {
    const target = await evaluate((s, label) => {
      const el = [...document.querySelectorAll(s)].find(item => item.getClientRects().length &&
        (!label || item.textContent.trim() === label))
      if (!el) return { error: 'missing' }
      const { left, top, width, height } = el.getBoundingClientRect()
      const x = left + width / 2
      const y = top + height / 2
      const hit = document.elementFromPoint(x, y)
      return { x, y, error: el.matches(':disabled') ? 'disabled' : el.contains(hit) ? undefined : `covered by ${hit?.outerHTML.slice(0, 180)}` }
    }, selector, text)
    assert.ok(!target.error || (!checkHit && Number.isFinite(target.x)),
      `${selector}${text ? ` (${text})` : ''}: ${target.error}`)
    return { x: target.x, y: target.y }
  }

  async function click(selector, text) {
    const { x, y } = await controlPoint(selector, text, true)
    await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 })
    await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 })
  }

  async function movePointer(selector, text) {
    await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', ...await controlPoint(selector, text, false) })
  }

  async function pressKey(key, code, windowsVirtualKeyCode, modifiers = 0) {
    for (const type of ['rawKeyDown', 'keyUp']) {
      await cdp('Input.dispatchKeyEvent', { type, key, code, windowsVirtualKeyCode, modifiers })
    }
  }

  async function tabTo(selector, label, maxSteps = 4) {
    for (let step = 0; step < maxSteps && !await focusIs(selector); step++) await pressKey('Tab', 'Tab', 9)
    assert.ok(await focusIs(selector), `Tab reaches ${label}`)
  }

  async function focusRange() {
    // Focus the control without moving the value. Keyboard input itself goes through Chromium.
    await evaluate(s => document.querySelector(s).focus(), selectors.range)
    await until(() => focusIs(selectors.range), 'native reasoning control receives focus')
  }

  async function startNewTask() {
    if (await visible(selectors.newTask)) await click(selectors.newTask)
    else await pressKey('n', 'KeyN', 78, process.platform === 'darwin' ? 4 : 2)
  }

  async function openModelList() {
    await until(() => visible(selectors.modelDialog), 'model picker opens')
    if (!await visible(selectors.modelList)) await click(selectors.modelHeader)
    await until(() => visible(selectors.modelList), 'nested model list opens')
  }

  async function closeModelByKeyboard(scenario) {
    const previousFocus = await evaluate(() => document.activeElement?.outerHTML.slice(0, 100))
    try {
      const nested = await visible(selectors.modelList) && !await showsModel(imageModel)
      if (nested) {
        await pressEscape()
        await until(() => visible(selectors.modelHeader), 'first Escape returns to the reasoning panel')
        await until(() => focusIs(selectors.modelHeader), 'first Escape returns focus to the model header')
      }
      await pressEscape()
      await until(async () => !(await visible(selectors.modelDialog)), 'Escape closes model menu')
      await until(() => focusIs(selectors.model), 'Escape returns focus to model trigger')
    } catch (error) {
      checks.push(`${scenario}: ${error.message} (initial focus: ${previousFocus})`)
      if (await visible(selectors.modelDialog)) await click(selectors.model)
    }
  }

  async function sidebarDragScenario() {
    const first = '[data-project-id="visual-project"]'
    const second = '[data-project-id="second-project"]'
    const global = '.tasks-section'
    const task = id => `[data-task-key="${id}"] .thread-row`
    const rows = scope => evaluate(selector => [...document.querySelectorAll(selector + ' [data-task-key]')]
      .map(item => item.dataset.taskKey), scope)
    const drag = async (from, to, position, capture) => {
      await until(() => visible(from), from)
      await until(() => visible(to), to)
      await evaluate((from, to, position) => {
        const source = document.querySelector(from)
        const dest = document.querySelector(to)
        const rect = dest.getBoundingClientRect()
        if (!source.draggable) throw new Error('Not draggable: ' + from)
        const dataTransfer = new DataTransfer()
        const init = { bubbles: true, cancelable: true, dataTransfer,
          clientX: rect.left + 15, clientY: position === 'after' ? rect.bottom - 2 : rect.top + 4 }
        source.dispatchEvent(new DragEvent('dragstart', init))
        if (dest.dispatchEvent(new DragEvent('dragover', init))) throw new Error('Drop rejected: ' + to)
        window.finishDrag = () => {
          dest.dispatchEvent(new DragEvent('drop', init))
          source.dispatchEvent(new DragEvent('dragend', init))
          delete window.finishDrag
        }
      }, from, to, position)
      assert.ok(await visible(`[data-drop="${position}"]`))
      if (capture) await screenshot(capture)
      await evaluate(() => window.finishDrag())
      await until(() => visible('.thread-heading-row[aria-busy=true], [data-drop]').then(busy => !busy), 'drop finished')
    }
    const draft = '移动后继续编辑'
    await evaluate((selector, draft) => {
      const input = document.querySelector(selector)
      input.value = draft
      input.dispatchEvent(new Event('input', { bubbles: true }))
    }, selectors.composer, draft)
    const hasDraft = () => evaluate((selector, draft) => document.querySelector(selector)?.value === draft,
      selectors.composer, draft)
    for (const selector of [first + ' .project-row', task(saved.id), task(other.id)]) {
      await movePointer(selector)
      assert.equal(await evaluate(selector => getComputedStyle(document.querySelector(selector + ':hover')).cursor,
        selector), 'default', selector)
    }
    await drag(second + ' .project-row', first + ' .project-row', 'before')
    assert.ok(await visible(second + ':first-child'))
    await drag(task('extra'), task(other.id), 'before')
    assert.deepEqual(await rows(global), ['extra', other.id])
    await drag(task(other.id), task(saved.id), 'after', 'sidebar-insertion')
    assert.deepEqual(await rows(first), [saved.id, other.id])
    await drag(task(other.id), task(saved.id), 'before')
    assert.deepEqual(await rows(first), [other.id, saved.id])
    const pinned = `[data-task-key="${saved.id}"] .thread-row-action[aria-pressed]`
    await evaluate(selector => document.querySelector(selector).click(), pinned)
    assert.deepEqual(await rows(first), [saved.id, other.id])
    await drag(task(saved.id), second + ' .project-row', 'inside', 'sidebar-collapsed-project')
    await until(() => findText('.conversation-title-project-name', '第二个项目'), 'active project changed')
    await until(() => visible(selectors.composer + ':enabled'), 'active project loaded')
    assert.ok(await hasDraft())
    assert.deepEqual(await rows(second), [saved.id])
    await drag(task(saved.id), global + ' .task-section-toggle', 'inside')
    assert.deepEqual(await rows(global), [saved.id, 'extra'])
    await until(async () => !await visible('.conversation-title-project-name'), 'active task is global')
    await drag(task('extra'), second + ' .project-empty', 'inside')
    assert.deepEqual(await rows(second), ['extra'])
    await drag(task('extra'), first + ' .project-tasks', 'after')
    assert.deepEqual(await rows(first), [other.id, 'extra'])
    assert.equal(requests.filter(row => row.method === 'session.move').length, 5)
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => visible(task('extra')), 'reload after moving')
    assert.ok(await visible(second + ':first-child'))
    assert.deepEqual(await rows(first), [other.id, 'extra'])
    assert.deepEqual(await rows(global), [saved.id])
    await until(hasDraft, 'draft belongs to the moved session after reload')
    assert.ok(await visible(pinned + '[aria-pressed=true]'))
    await screenshot('sidebar-after-reload')
    console.log('PASS: project and task ordering, active workspace moves, empty/closed targets and reload')
  }

  async function screenshot(name, { settle = true } = {}) {
    if (settle) await evaluate(async () => {
      const settled = async () => {
        await document.fonts.ready
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
        const animations = document.getAnimations().filter(animation => animation.effect?.getTiming().iterations !== Infinity)
        await Promise.allSettled(animations.map(animation => animation.finished))
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
      }
      await Promise.race([settled(), new Promise(resolve => setTimeout(resolve, 600))])
    })
    else await evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    const image = await contents.capturePage()
    assert.ok(!image.isEmpty(), `Empty native capture: ${name}`)
    await writeFile(join(directory, `${name}.png`), image.toPNG())
    console.log(`Captured ${name}: ${JSON.stringify(image.getSize())}`)
    return image
  }

  function panelLightness(image) {
    const { width, height } = image.getSize()
    const bitmap = image.toBitmap()
    const offset = (Math.floor(height * 0.81) * width + width - 30) * 4
    const [blue, green, red] = bitmap.subarray(offset, offset + 3)
    return (red + green + blue) / 3
  }

  async function layout(scenario, controls) {
    const faults = await evaluate((selectors) => {
      const faults = []
      for (const node of [document.documentElement, document.body, ...document.querySelectorAll('.app-shell, .app-body, .workspace-main, .conversation-scroll, .settings-main')]) {
        if (node.clientWidth && node.scrollWidth > node.clientWidth + 2) faults.push(`${node.className || node.tagName}: ${node.scrollWidth}/${node.clientWidth}px`)
      }
      for (const selector of selectors) {
        const node = [...document.querySelectorAll(selector)].find(item => item.getClientRects().length)
        if (!node) { faults.push(`${selector} missing`); continue }
        const { x, y, width, height, right, bottom } = node.getBoundingClientRect()
        if (!width || !height || x < -1 || y < -1 || right > innerWidth + 1 || bottom > innerHeight + 1) faults.push(`${selector} out of bounds (${x},${y},${right},${bottom})`)
        const top = document.elementFromPoint(x + width / 2, y + height / 2)
        if (!node.contains(top)) faults.push(`${selector} covered by ${top?.className ?? 'outside viewport'}`)
      }
      return faults
    }, controls)
    checks.push(...faults.map(fault => `${scenario}: ${fault}`))
  }

  async function welcome(scenario) {
    const trigger = '.composer-project-btn'
    const menu = '.composer-project-popover[aria-label="选择工作区项目"]'
    const search = menu + ' input[aria-label="搜索项目"]'
    const faults = await evaluate(projectTrigger => {
      const home = document.querySelector('.workspace-main .empty-state')
      if (!home) return ['New-task welcome is missing']
      const heading = home.querySelector('h1')?.textContent.trim()
      const starterButtons = [...home.querySelectorAll('.starter-prompts button')]
      const labels = starterButtons.map(el => el.textContent.trim())
      const expected = ['探索并理解代码', '构建新功能、应用或工具', '审查代码并提出修改建议', '修复问题和失败']
      const faults = []
      if (heading !== '今天从哪里开始？') faults.push(`Unexpected welcome: ${heading}`)
      if (JSON.stringify(labels) !== JSON.stringify(expected)) faults.push(`Unexpected welcome actions: ${JSON.stringify(labels)}`)
      const projectButtons = document.querySelectorAll(projectTrigger)
      const project = projectButtons[0]
      if (projectButtons.length !== 1 || !home.contains(project)) faults.push('Expected one project trigger in the welcome')
      else {
        const headingRect = home.querySelector('h1')?.getBoundingClientRect()
        const projectRect = project.getBoundingClientRect()
        const cardsRect = home.querySelector('.starter-prompts')?.getBoundingClientRect()
        if (!headingRect || !cardsRect || headingRect.bottom > projectRect.top || projectRect.bottom > cardsRect.top ||
          Math.abs((headingRect.left + headingRect.right - projectRect.left - projectRect.right) / 2) > 2) {
          faults.push('Project trigger must be centered between the title and starter prompts')
        }
      }
      if (document.querySelectorAll('.composer-region .composer-env-btn').length !== 1) faults.push('Expected one execution environment trigger in Composer')
      for (const button of starterButtons) {
        const { left, top, width, height } = button.getBoundingClientRect()
        const target = document.elementFromPoint(left + width / 2, top + height / 2)
        if (!button.contains(target) || button.disabled) faults.push(`Welcome action unavailable: ${button.textContent.trim()}`)
      }
      const visuals = home.querySelectorAll('img, svg, picture, canvas, [role="img"], [class*="logo" i], [class*="mascot" i], [class*="placeholder" i]')
      if ([...visuals].some(el => el.getClientRects().length && !el.closest('button'))) faults.push('Decorative logo/icon/placeholder in welcome')
      if (/PI[- ]Desktop|临时聊点什么/i.test(document.body.innerText)) faults.push('PI-Desktop brand content in the app')
      return faults
    }, trigger)
    checks.push(...faults.map(fault => `${scenario}: ${fault}`))

    await click(trigger)
    await until(() => focusIs(search), 'project menu opens and focuses search')
    assert.ok(await evaluate((trigger, menu) => {
      const button = document.querySelector(trigger)
      const popup = document.querySelector(menu)
      const { top, bottom, left, right } = popup.getBoundingClientRect()
      return button.getAttribute('aria-expanded') === 'true' && popup.dataset.placement === 'below' &&
        top >= button.getBoundingClientRect().bottom && bottom <= innerHeight && left >= 0 && right <= innerWidth
    }, trigger, menu), `${scenario}: project menu opens below the trigger and fits the viewport`)
    await pressEscape()
    await until(() => focusIs(trigger), 'Escape returns focus to the project trigger')
    await until(async () => !(await visible(menu)), 'Escape dismisses the project menu')
    await pressKey('Tab', 'Tab', 9)
    await until(() => focusIs('.starter-prompts button', '探索并理解代码'), 'Tab moves to the first starter prompt')
    await pressKey('Tab', 'Tab', 9, 8)
    await until(() => focusIs(trigger), 'Shift+Tab reaches the project trigger')
    await pressKey(' ', 'Space', 32)
    await until(() => focusIs(search), 'Space opens the project menu')
    await pressKey('ArrowDown', 'ArrowDown', 40)
    await until(() => focusIs(menu + ' .project-menu-item'), 'ArrowDown reaches a project menu action')
    await pressEscape()
    await until(async () => !(await visible(menu)), 'Escape also dismisses the project menu from an action')
  }

  async function conversationProject(expected) {
    const header = await evaluate(() => {
      const wrap = document.querySelector('.conversation-title')
      const task = wrap.querySelector('strong')
      const crumb = wrap.querySelector('.conversation-title-project')
      const style = el => getComputedStyle(el)
      return {
        title: wrap.title, task: task.textContent.trim(), taskWidth: task.getBoundingClientRect().width,
        project: crumb?.querySelector('.conversation-title-project-name')?.textContent.trim() ?? null,
        hasFolder: Boolean(crumb?.querySelector('svg.lucide-folder')),
        separator: crumb?.querySelector('.conversation-title-separator')?.textContent.trim(),
        projectSize: crumb ? parseFloat(style(crumb).fontSize) : null, taskSize: parseFloat(style(task).fontSize),
        muted: crumb ? style(crumb).color !== style(task).color && style(crumb).fontWeight < style(task).fontWeight : false,
      }
    })
    assert.equal(header.project, expected)
    assert.equal(header.title, expected ? `${expected} / ${header.task}` : header.task)
    assert.ok(header.taskWidth > 0, 'Task title retains space in the toolbar')
    if (expected) {
      assert.ok(header.hasFolder && header.separator === '/', 'Project crumb includes a folder and slash')
      assert.ok(header.projectSize < header.taskSize && header.muted, 'Project crumb is smaller and quieter than the task title')
    }
  }

  async function welcomeProjectSelection() {
    const trigger = '.home-welcome .composer-project-btn'
    const menu = '.composer-project-popover[aria-label="选择工作区项目"]'
    const search = menu + ' input[aria-label="搜索项目"]'
    const initiallyBound = await visible('.conversation-title-project')
    const select = async (item, label) => {
      await click(trigger)
      await until(() => focusIs(search), 'project selection menu opens')
      await click(menu + ' ' + item, label)
      await until(async () => !(await visible(menu)), 'project choice closes the menu')
    }
    const bindProject = () => select('.project-menu-item[title]', projectName)
    await bindProject()
    assert.ok(await findText(trigger, projectName), 'Welcome trigger shows the bound project')
    await conversationProject(projectName)
    await select('.project-clear-item', '不在项目中工作')
    assert.ok(await findText(trigger, '选择项目'), 'Welcome trigger can choose a project again')
    await conversationProject(null)
    if (initiallyBound) await bindProject()
  }

  async function settingsFooterScenario() {
    const footer = '.sidebar-settings-footer'
    await until(() => findText(`${footer} .footer-version`, `v${fixtureVersion}`), 'sidebar shows the IPC version')
    const state = await evaluate(s => {
      const nav = document.querySelector(s)
      const button = nav.querySelector('button')
      const version = nav.querySelector('.footer-version')
      return {
        buttons: [...nav.querySelectorAll('button')].map(item => item.textContent.trim()),
        hasIcon: Boolean(button.querySelector('svg')),
        versionOnRight: version.getBoundingClientRect().left > button.getBoundingClientRect().right,
      }
    }, footer)
    assert.deepEqual(state, { buttons: ['设置'], hasIcon: true, versionOnRight: true })

    await click(selectors.settings)
    const appearance = 'button[aria-label="外观"]'
    const toggle = '.settings-workspace-toggle'
    const page = '#settings-workspace-pages .settings-nav-item'
    const heading = '.settings-workbench .workspace-page-title'
    await click(appearance)
    await click('.settings-nav-item', '高级设置')
    const worktreeToggle = 'input[aria-label="Git worktree 隔离"]'
    await until(() => visible(worktreeToggle), 'global worktree setting loads')
    assert.equal(await evaluate(selector => document.querySelector(selector).checked, worktreeToggle), true)
    await screenshot('advanced-worktree-enabled')
    await click('label.provider-enabled-row')
    await until(() => evaluate(selector => document.querySelector(selector).checked, worktreeToggle).then(enabled => !enabled),
      'worktree setting persists in Runtime')
    await delay(1200)
    await screenshot('advanced-worktree-disabled')
    await click(appearance)
    await click(toggle)
    assert.equal(await visible(page), false, 'Workspace submenu collapses')
    await click(toggle)

    for (const [label, content] of [
      ['自定义', '.customization-workbench'],
      ['计划任务', '.scheduled-tasks-workbench'],
      ['归档任务', '.archived-tasks-workbench'],
    ]) {
      await click(page, label)
      await until(() => visible(`.settings-workbench ${content}`), `${label} is embedded in Settings`)
      assert.ok(await findText(heading, label))
      assert.ok(await findText(`${page}[aria-current="page"]`, label))
      assert.equal(await evaluate(() => [...document.querySelectorAll('.workspace-destination .two-pane-sidebar')]
        .filter(sidebar => sidebar.getClientRects().length).length), 1)
    }

    await click(page, '自定义')
    await click('.customization-tabs [role="tab"]', '技能')
    await until(() => visible('.customization-workbench input[aria-label="搜索技能"]'), 'embedded skills tab keeps its search')
    await click(page, '计划任务')
    const newSchedule = '.scheduled-embedded-controls .secondary-button:not(:disabled)'
    const draft = '.scheduled-tasks-workbench input[placeholder="例如：每日代码检查"]'
    await until(() => visible(newSchedule), 'schedule list is ready')
    if (onlyWorkspaceSettings) {
      const filter = '.scheduled-embedded-controls .custom-select-trigger[aria-label="按状态筛选计划任务"]'
      const menu = '.custom-select-menu[role="listbox"][aria-label="按状态筛选计划任务"]'
      const titles = () => evaluate(() => [...document.querySelectorAll('.scheduled-task-title strong')].map(el => el.title))
      await until(() => findText(filter, '全部任务（2）'), 'schedule filter shows the total')
      await click(filter)
      await until(() => visible(menu), 'shared schedule status menu')
      await screenshot('scheduled-status-filter')
      await click(`${menu} [role="option"]`, '已暂停（1）')
      await until(() => findText(filter, '已暂停（1）'), 'paused filter selected')
      assert.deepEqual(await titles(), ['每周汇总'])
      await pressKey('ArrowUp', 'ArrowUp', 38)
      await pressKey('ArrowUp', 'ArrowUp', 38)
      await pressKey('Enter', 'Enter', 13)
      await until(() => findText(filter, '运行中（1）'), 'keyboard selects the active filter')
      assert.deepEqual(await titles(), ['每日检查'])
    }
    await click(newSchedule, '新建任务')
    await click(draft)
    await cdp('Input.insertText', { text: '离线计划草稿' })
    await click(page, '归档任务')
    const archiveSearch = '.archived-embedded-controls input[aria-label="搜索已归档"]'
    await click(archiveSearch)
    await cdp('Input.insertText', { text: '示例查询' })
    await click(appearance)
    assert.ok(await visible(`${appearance}[aria-current="page"]`))
    await click(page, '归档任务')
    assert.equal(await evaluate(s => document.querySelector(s).value, archiveSearch), '示例查询')
    await click(page, '计划任务')
    assert.equal(await evaluate(s => document.querySelector(s).value, draft), '离线计划草稿')
    await pressEscape()
    await until(async () => !(await visible(draft)) && await visible(newSchedule), 'Escape closes the draft editor inside Settings')
    await click(page, '自定义')
    assert.ok(await findText('.customization-tabs [aria-selected="true"]', '技能'))

    await click(selectors.closeSettings)
    await until(() => visible('.conversation-content h3'), 'settings returns to the conversation')
    console.log('PASS: Settings footer, workspace submenu, shared navigation, and preserved drafts and filters')
  }

  async function providerEditorScenario() {
    await until(() => findText('.conversation-content h3', reply), 'startup conversation ready')
    await click(selectors.settings)
    await click('.settings-nav-item', '模型与提供商')
    await until(() => visible('.provider-switch-list'), 'provider settings')
    await click('.settings-section-heading button', '模型提供商')
    const editor = '.provider-editor-dialog'
    const input = '.model-add-input'
    const save = '.provider-editor-footer [type="submit"]'
    const hint = '#provider-models-tip[role="status"]'
    const saves = () => requests.filter(request => request.method === 'provider.upsert')
    const checkHint = async () => {
      await until(() => findText(hint, '请至少添加一个模型后再保存。'), 'inline model hint')
      assert.ok(await focusIs(input))
      assert.equal(await visible('.global-toast.error, .provider-editor-error'), false)
    }
    await until(() => focusIs('.provider-connection input[placeholder="openai"]'), 'provider ID focused')
    await cdp('Input.insertText', { text: 'fixture' })
    await click('.provider-connection input[placeholder="https://api.openai.com/v1"]')
    await cdp('Input.insertText', { text: 'https://fixture.invalid/v1' })
    await click(save)
    await checkHint()
    assert.equal(saves().length, 0)
    await screenshot('provider-empty-hint')
    await cdp('Input.insertText', { text: 'manual-model' })
    await click('.add-model-btn')
    assert.equal(await visible(hint), false)
    await click(save)
    await until(async () => !await visible(editor), 'manual model saved')
    assert.deepEqual(saves().map(request => request.params.models), [['manual-model']])

    const edit = '.provider-card-actions [title="编辑提供商与模型"]'
    await until(() => visible(edit), 'provider ready to edit')
    await click(edit)
    await until(() => visible('.model-table-row'), 'existing model loaded')
    await click('.model-table-row [title="删除模型"]')
    await click('.fetch-models-btn')
    await until(() => visible('.provider-fetch-error'), 'preview failure visible')
    await pressKey('Enter', 'Enter', 13, 2)
    await checkHint()
    assert.equal(saves().length, 1)
    assert.match(await evaluate(() => document.querySelector('.provider-fetch-error').textContent), /401/)
    await screenshot('provider-hint-with-fetch-error')
    await click('.fetch-models-btn')
    await until(() => findText('.model-row-id', 'fetched-model'), 'preview supplied a model')
    assert.equal(await visible(hint + ', .provider-fetch-error'), false)
    await pressKey('Enter', 'Enter', 13, 2)
    await until(async () => !await visible(editor), 'fetched model saved')
    assert.deepEqual(saves().map(request => request.params.models), [['manual-model'], ['fetched-model']])
    console.log('PASS: empty model list hint, preview errors, manual and fetched provider saves')
  }

  async function archiveDeleteScenario() {
    await until(() => findText('.conversation-content h3', reply), 'startup conversation ready')
    await click(selectors.settings)
    await click('#settings-workspace-pages .settings-nav-item', '归档任务')
    const clear = '.archived-embedded-controls .archived-delete-all-btn'
    const confirm = '.confirmation-dialog .confirm-danger'
    const rows = () => evaluate(() => document.querySelectorAll('.archive-task-row').length)
    const closed = () => until(async () => !await visible('.confirmation-dialog'), 'confirmation dismissed')
    const checkWarning = async label => {
      await until(() => findText(confirm, label), 'force deletion confirmation')
      assert.match(await evaluate(() => document.querySelector('.confirmation-dialog').textContent), /工作树.*未提交.*快照.*无法撤销/)
      assert.equal(await evaluate(() => document.querySelectorAll('.confirmation-dialog input, .confirmation-dialog [role="checkbox"]').length), 0)
    }
    await until(async () => await rows() === 14, 'global and project archives loaded')
    await click(clear)
    await checkWarning('全部强制删除')
    await screenshot('archive-confirm')
    await click('.confirmation-dialog button', '取消')
    await closed()
    assert.equal(deletions.length, 0)
    assert.equal(await rows(), 14)
    await click(clear)
    await until(() => visible(confirm), 'second delete confirmation')
    await click(confirm, '全部强制删除')
    await closed()
    await until(() => deletions.length === 1, 'confirmed deletion reached the daemon')
    await screenshot('archive-pending')
    const disabled = await evaluate(s => document.querySelector(s).disabled, clear)
    archiveGate.resolve()
    await until(async () => await rows() === 1, 'remaining archives deleted after one error')
    assert.ok(disabled, 'pending batch cannot be started again')
    assert.equal(deletions.length, 14)
    assert.equal(new Set(deletions).size, 14)
    assert.ok(await findText('.archive-task-main strong', sessions.get(deletions[0]).header.title))
    await until(() => evaluate(() => document.querySelector('.archived-main [role="alert"]')?.textContent
      .includes('请先停止正在运行的子代理。')), 'failed archive remains with the reason')
    await screenshot('archive-partial')
    await click('.archive-row-delete')
    await checkWarning('强制删除')
    await screenshot('archive-single-confirm')
    await click(confirm, '强制删除')
    await closed()
    await until(() => findText('.archived-empty strong', '还没有已归档任务'), 'all archived tasks deleted')
    assert.deepEqual(deletions.slice(14), [deletions[0]])
    assert.deepEqual([...sessions.keys()], [saved.id, other.id])
    assert.ok(await evaluate(s => document.querySelector(s).disabled, clear))
    assert.equal(await visible('.archived-main [role="alert"]'), false)
    await screenshot('archive-empty')
    console.log('PASS: archive cancellation, mixed scopes, partial failure and retry')
  }

  async function narrowArchivedSettingsScenario() {
    window.setContentSize(760, 680)
    await until(() => evaluate(() => innerWidth <= 760), 'narrow settings window')
    if (await visible(selectors.sidebar)) {
      await click(await visible('button.sidebar-scrim') ? 'button.sidebar-scrim' : selectors.collapse)
      await until(async () => !(await visible(selectors.sidebar)), 'compact application navigation')
    }
    await appMenuScenario('24-narrow-application-menu', '归档任务')
    const archived = '.settings-workbench .archived-tasks-workbench'
    await until(() => visible(archived), 'archive shortcut opens the Settings section')
    assert.ok(await findText('#settings-workspace-pages [aria-current="page"]', '归档任务'))
    await standaloneTop('narrow archived settings', { inlineHeadingDrag: false })
    const scopeLabel = '按项目筛选归档任务'
    const trigger = `${archived} .custom-select-trigger[aria-label="${scopeLabel}"]`
    const menu = `.custom-select-menu[role="listbox"][aria-label="${scopeLabel}"]`
    const search = `${archived} input[aria-label="搜索已归档"]`
    await layout('narrow archived settings', [ '.settings-workspace-toggle', trigger, search ])
    await screenshot('25-narrow-archived-tasks')
    if (onlyWorkspaceSettings) {
      const task = `${archived} .archive-task-main`
      const taskTitles = () => evaluate(s => [...document.querySelectorAll(s)].map(row => row.title).sort(), task)
      const allLabel = '全部任务（2）'
      const globalLabel = '未绑定项目（1）'
      const projectLabel = `${projectName}（1）`
      const closed = () => evaluate(s => document.querySelector(s).getAttribute('aria-expanded') === 'false', trigger)
      await until(() => findText(trigger, allLabel), 'all archive scopes are loaded')
      assert.deepEqual(await taskTitles(), [archivedFixture.title, projectArchivedFixture.title].sort())
      await evaluate(s => document.querySelector(s).focus(), trigger)
      await pressKey('ArrowDown', 'ArrowDown', 40)
      await until(() => visible(menu), 'arrow key opens the shared archive filter')
      await screenshot('25a-narrow-archived-filter')
      await layout('narrow archived filter menu', [menu])
      assert.deepEqual(await evaluate(s => [...document.querySelectorAll(`${s} [role="option"] strong`)]
        .map(option => option.textContent.trim()), menu), [allLabel, globalLabel, projectLabel])
      await pressKey('ArrowDown', 'ArrowDown', 40)
      await pressKey('Enter', 'Enter', 13)
      await until(async () => await closed() && await focusIs(trigger), 'keyboard selects the global scope and restores focus')
      assert.ok(await findText(trigger, globalLabel))
      assert.deepEqual(await taskTitles(), [archivedFixture.title])

      await click(trigger)
      const projectOption = `${menu} [role="option"]`
      await until(() => findText(projectOption, projectLabel), 'project scope is available')
      await click(projectOption, projectLabel)
      await until(() => findText(trigger, projectLabel), 'project scope is selected')
      assert.deepEqual(await taskTitles(), [projectArchivedFixture.title])

      await click(trigger)
      await until(() => visible(menu), 'archive filter reopens')
      await pressEscape()
      await until(async () => await closed() && await focusIs(trigger), 'Escape closes only the archive filter')
      assert.ok(await visible(archived))
      await click(trigger)
      await until(() => visible(menu), 'archive filter opens for outside dismissal')
      await click(search)
      await until(async () => await closed() && await focusIs(search), 'outside click closes the menu and focuses archive search')
      await cdp('Input.insertText', { text: archivedFixture.title })
      await until(() => findText(`${archived} .archived-empty strong`, '没有匹配的任务'), 'search intersects the project scope')
      await click(trigger)
      await until(() => findText(projectOption, allLabel), 'scope counts are independent of the search query')
      await click(projectOption, allLabel)
      await until(async () => (await taskTitles()).length === 1, 'switching scope keeps the search query')
      assert.deepEqual(await taskTitles(), [archivedFixture.title])
      await click(task)
      await until(() => findText('.conversation-content h3', '已归档的对话内容'), 'opening an archive task shows its conversation')
      assert.equal(await visible('.settings-workbench'), false)
      assert.ok(requests.some(({ method, params }) => method === 'session.get' && params?.id === archivedFixture.id))
    } else {
      await click(selectors.closeSettings)
      await until(async () => !(await visible(archived)), 'archive Settings returns to chat')
    }
  }

  async function settingsLegibility(scenario, image) {
    const labels = await evaluate(() => ['.page-back-button span', '.settings-nav-item:not(.active) span', '.theme-mode-pill:not(.active) span']
      .flatMap(query => [...document.querySelectorAll(query)].flatMap(label => {
        if (!label.getClientRects().length) return []
        const range = document.createRange()
        range.selectNodeContents(label)
        const { x, y, right, bottom } = range.getBoundingClientRect()
        return [{ text: label.textContent.trim(), x, y, right, bottom }]
      })))
    const { width, height } = image.getSize()
    const bitmap = image.toBitmap()
    assert.ok(labels.length >= 4, 'Expected settings labels to be visible for legibility sampling')
    for (const { text, x, y, right, bottom } of labels) {
      const pixels = []
      for (let row = Math.max(0, Math.ceil(y)); row < Math.min(height, bottom); row++) {
        for (let column = Math.max(0, Math.ceil(x)); column < Math.min(width, right); column++) {
          const offset = (row * width + column) * 4
          const [blue, green, red] = bitmap.subarray(offset, offset + 3)
          pixels.push(0.2126 * red + 0.7152 * green + 0.0722 * blue)
        }
      }
      pixels.sort((a, b) => a - b)
      const median = pixels[Math.floor(pixels.length * 0.5)]
      const brightText = pixels[Math.floor(pixels.length * 0.95)]
      // A coarse painted-pixel check, not a WCAG calculation. It catches dark
      // foreground on a dark surface even if computed CSS reports a light color.
      if (!pixels.length || brightText - median < 42) checks.push(`${scenario}: low painted contrast for ${text} (${median?.toFixed(1)}–${brightText?.toFixed(1)})`)
    }
  }

  async function colorMode(theme, expected) {
    const read = () => evaluate(() => ({
      preference: matchMedia('(prefers-color-scheme: dark)').matches,
      setting: document.documentElement.dataset.theme, scheme: getComputedStyle(document.documentElement).colorScheme
    }))
    await until(async () => {
      const value = await read()
      const matchesMedia = value.preference === (expected === 'dark')
      return value.setting === theme && value.scheme.split(' ').includes(expected) && (theme !== 'system' || matchesMedia)
    }, `${theme} adopts ${expected} colors`)
    return read()
  }

  async function captionClear(selector, requireTitlebar = false) {
    const { control, band } = await evaluate(s => {
      const overlay = navigator.windowControlsOverlay
      return {
        control: document.querySelector(s)?.getBoundingClientRect().toJSON(),
        band: overlay?.visible ? overlay.getTitlebarAreaRect().toJSON() : null
      }
    }, selector)
    assert.ok(control?.width && control.height, selector + ' must have a visible hit area')
    if (process.platform === 'win32') assert.ok(band?.width, 'Fixture must expose Windows caption geometry')
    if (!band?.width) return
    const intersectsTitlebar = control.top < band.bottom && control.bottom > band.top
    if (requireTitlebar) assert.ok(intersectsTitlebar, selector + ' must sit in the title bar')
    assert.ok(!intersectsTitlebar || (control.left >= band.left && control.right <= band.right),
      selector + ' overlaps native caption controls: ' + JSON.stringify({ control, band }))
  }

  async function inlineIconScenario() {
    const links = '.markdown-body a.md-link'
    await until(async () => await evaluate((selector, cases) => cases.every(([label, href]) =>
      [...document.querySelectorAll(selector)].some(link => link.textContent.endsWith(label) && link.getAttribute('href') === href)),
    links, inlineIconLinks), 'production Markdown inline icons are rendered')
    const metrics = await evaluate(async (selector, cases) => {
      await document.fonts.ready
      const canvas = document.createElement('canvas').getContext('2d')
      function inkCenter(text, element, baseline) {
        const font = getComputedStyle(element)
        canvas.font = `${font.fontStyle} ${font.fontWeight} ${font.fontSize} ${font.fontFamily}`
        const { actualBoundingBoxAscent, actualBoundingBoxDescent } = canvas.measureText(text)
        return baseline + (actualBoundingBoxDescent - actualBoundingBoxAscent) / 2
      }
      function baselineProbe() {
        const marker = document.createElement('span')
        // An empty zero-height inline-block exposes the baseline of the rendered line.
        marker.style.cssText = 'display:inline-block; width:0; height:0; padding:0; border:0; vertical-align:baseline'
        return marker
      }
      return cases.map(([label, href, expectedBadge]) => {
        const link = [...document.querySelectorAll(selector)].find(item => item.textContent.endsWith(label) && item.getAttribute('href') === href)
        const icon = link.querySelector(':scope > .md-link-icon')
        const badge = icon?.querySelector(':scope > .md-file-badge')
        const svg = icon?.querySelector(':scope > svg')
        const kind = href.startsWith('https:') ? 'web' : 'file'
        if (!link.classList.contains(`md-link--${kind}`) || !icon || (expectedBadge ? badge?.textContent !== expectedBadge : !svg)) {
          return { label, error: `Expected ${expectedBadge ?? 'an SVG icon'}` }
        }
        const marker = baselineProbe()
        link.append(marker)
        const capCenter = inkCenter('H', link, marker.getBoundingClientRect().bottom)
        marker.remove()
        let iconCenter
        if (badge) {
          // Keep the glyph run and its baseline marker together as one flex item.
          const run = document.createElement('span')
          const text = badge.firstChild
          run.append(text, marker)
          badge.append(run)
          iconCenter = inkCenter(expectedBadge, badge, marker.getBoundingClientRect().bottom)
          badge.append(text)
          run.remove()
        } else {
          const { x, y, width, height } = svg.getBBox()
          iconCenter = new DOMPoint(x + width / 2, y + height / 2).matrixTransform(svg.getScreenCTM()).y
        }
        return { label, delta: iconCenter - capCenter }
      })
    }, links, inlineIconLinks)
    for (const { label, delta, error } of metrics) {
      // Glyph ink bounds and layout can round differently at small font sizes.
      assert.ok(!error && Math.abs(delta) <= 1, `${label}: ${error ?? `icon center is ${delta.toFixed(2)}px from cap-height center`}`)
    }
    console.log('PASS: Markdown cap-height alignment (CSS px from center)',
      Object.fromEntries(metrics.map(({ label, delta }) => [label, Number(delta.toFixed(2))])))
  }

  async function updaterScenario() {
    const control = '.app-update-control'
    const button = `${control} > button`
    const tooltip = `${control} [role="tooltip"]`
    const menu = '[role="menu"][aria-label="应用菜单"]'
    const stateLabel = label => evaluate((s, text) => document.querySelector(s)?.getAttribute('aria-label') === text, button, label)
    const setState = state => contents.send('desktop-update:state', state)
    const geometry = () => evaluate((button, menu) => {
      const shell = document.querySelector('.app-shell')
      const rect = element => element?.getBoundingClientRect().toJSON() ?? null
      return {
        button: rect(document.querySelector(button)),
        count: document.querySelectorAll(button).length,
        menu: rect(document.querySelector(menu)),
        band: rect(shell.querySelector('.app-chrome-menu')),
        padding: getComputedStyle(shell.querySelector('.conversation-header')).paddingInlineEnd,
        reserve: getComputedStyle(shell).getPropertyValue('--app-update-space').trim(),
        width: innerWidth,
      }
    }, button, selectors.appMenu)
    const frames = () => evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))

    assert.ok(await evaluate(() => ['status', 'check', 'install', 'onState'].every(method =>
      typeof window.seekclaw?.desktopUpdate?.[method] === 'function')),
    'Build the current production preload with the desktop updater bridge before running this mode')
    await until(() => updateStatusRequests === 1, 'renderer requests the updater snapshot')
    const beforeStatus = await geometry()
    assert.equal(beforeStatus.count, 0)
    assert.equal(beforeStatus.reserve, '0px')
    assert.deepEqual(beforeStatus.band, beforeStatus.menu, 'Pending snapshot reserves only the application menu')
    assert.equal(await evaluate(() => window.__visualUpdaterAppearances), 0, 'No updater appeared before the initial state')
    updateStatus.resolve('hidden')
    await frames()
    assert.deepEqual(await geometry(), beforeStatus, 'Hidden snapshot leaves titlebar layout unchanged')
    assert.equal(await evaluate(() => window.__visualUpdaterAppearances), 0, 'Hidden snapshot never creates the updater')
    assert.equal(updateInstalls.length, 0)

    const rootItem = `${menu} [role="menuitem"]`
    const helpItem = '[role="menu"][aria-label="帮助"] [role="menuitem"]'
    const toast = '.global-toast-layer .global-toast span'
    async function openHelp() {
      await click(selectors.appMenu)
      await until(() => findText(rootItem, '帮助'), 'application Help menu exists')
      await click(rootItem, '帮助')
      await until(() => findText(helpItem, '检查更新'), 'Help shows the manual update command')
    }
    async function checkFromMenu(requestCount) {
      await openHelp()
      await click(helpItem, '检查更新')
      await until(() => updateChecks.length === requestCount, 'manual check invokes the actual preload bridge')
      await until(() => findText(toast, '正在检查更新…'), 'manual check shows progress')
    }

    await checkFromMenu(1)
    await openHelp()
    assert.deepEqual(await evaluate(selector => {
      const item = [...document.querySelectorAll(selector)].find(el => el.textContent.trim() === '检查更新')
      return [item.disabled, item.nextElementSibling.getAttribute('role'), item.nextElementSibling.nextElementSibling.textContent.trim()]
    }, helpItem), [true, 'separator', '关于 SeekClaw'], 'Pending action is disabled and shown in the group above About')
    await pressEscape()
    if (await visible(menu)) await pressEscape()
    await until(async () => !await visible(menu), 'Help menu closes after verifying the disabled action')
    assert.equal(updateChecks.length, 1)
    updateChecks[0].resolve('failed')
    await until(() => findText(toast, '检查更新失败，请稍后重试'), 'network failure is reported explicitly')
    assert.equal(await findText(toast, '未发现可用更新'), false)
    assert.equal(await visible(button), false)

    await checkFromMenu(2)
    updateChecks[1].resolve('current')
    await until(() => findText(toast, '未发现可用更新'), 'successful check with no update reports the result')
    await checkFromMenu(3)
    updateChecks[2].resolve('unsupported')
    await until(() => findText(toast, '当前版本不支持应用内更新，仅支持 Windows x64 安装版'), 'unsupported build explains eligibility')
    await checkFromMenu(4)
    setState('available')
    updateChecks[3].resolve('available')
    await until(() => findText(toast, '发现新版本，点击标题栏更新图标安装'), 'new version shows feedback')
    await until(() => stateLabel('更新并重启'), 'manual check uses the original update icon')
    assert.equal(updateInstalls.length, 0, 'Manual check never invokes installation')
    assert.equal(await visible('dialog[open], [role="dialog"][aria-modal="true"]'), false, 'Manual check uses a non-modal toast')
    setState('hidden')
    await until(async () => !(await geometry()).count, 'reset manual check fixture state')

    async function checkAvailable(baseline, name) {
      setState('available')
      await until(() => stateLabel('更新并重启'), `${name}: download button appears`)
      await frames()
      const available = await geometry()
      assert.equal(available.count, 1)
      assert.equal(await evaluate(s => document.querySelectorAll(`${s} > svg`).length, button), 1)
      assert.deepEqual(available.menu, baseline.menu, `${name}: the application menu does not move`)
      assert.ok(available.button.right <= available.menu.left && available.button.top === available.menu.top &&
        available.menu.left - available.button.right <= 6, `${name}: update sits immediately left of the menu`)
      assert.ok(parseFloat(available.padding) - parseFloat(baseline.padding) >= available.button.width,
        `${name}: the conversation title reserves the updater width`)
      await captionClear(button, true)
      await captionClear(selectors.appMenu, true)
      await controlPoint(button, undefined, true)
      assert.equal(await evaluate(s => getComputedStyle(document.querySelector(s)).getPropertyValue('-webkit-app-region'), button), 'no-drag')
      if (process.platform === 'win32') {
        const exclusion = await evaluate(() => {
          const rule = getComputedStyle(document.querySelector('.app-shell'), '::after')
          return { region: rule.getPropertyValue('-webkit-app-region'), width: parseFloat(rule.width) }
        })
        assert.deepEqual(exclusion, { region: 'no-drag', width: available.band.width },
          `${name}: Windows drag exclusion spans both buttons`)
      }
    }

    await checkAvailable(beforeStatus, 'wide')
    setState('hidden')
    await until(async () => !(await geometry()).count, 'hidden event removes the updater')
    await frames()
    assert.deepEqual(await geometry(), beforeStatus)
    window.setMinimumSize(620, 620)
    window.setContentSize(680, 700)
    await until(async () => (await geometry()).width <= 700, 'narrow window crosses the shell breakpoint')
    await frames()
    const narrow = await geometry()
    assert.deepEqual(narrow.band, narrow.menu)
    await checkAvailable(narrow, 'narrow')
    await click(selectors.appMenu)
    await until(() => visible(menu), 'application menu stays clickable with updater visible')
    await pressEscape()
    await until(async () => !await visible(menu), 'application menu closes')

    async function checkTooltip(label) {
      await frames()
      await until(() => evaluate((s, name) => {
        const tip = document.querySelector(s)
        return tip?.textContent.trim() === name && getComputedStyle(tip).visibility === 'visible'
      }, tooltip, label), `in-app tooltip ${label}`)
      const tip = await evaluate((t, b) => {
        const rect = document.querySelector(t).getBoundingClientRect()
        const anchor = document.querySelector(b).getBoundingClientRect()
        return rect.left >= 0 && rect.right <= innerWidth && rect.top >= anchor.bottom &&
          rect.left <= anchor.right && rect.right >= anchor.left && rect.bottom <= innerHeight
      }, tooltip, button)
      assert.ok(tip, 'Tooltip stays below its button and inside the window')
    }

    await until(() => focusIs(selectors.appMenu), 'menu close restores focus to its trigger')
    await pressKey('Tab', 'Tab', 9, 8)
    await until(() => focusIs(button), 'Shift+Tab reaches the updater from the application menu')
    await checkTooltip('更新并重启')
    await pressKey('Tab', 'Tab', 9)
    await until(() => focusIs(selectors.appMenu), 'Tab returns to the application menu')
    await frames()
    await until(() => evaluate(s => getComputedStyle(document.querySelector(s)).visibility === 'hidden', tooltip),
      'tooltip hides when the updater loses focus')
    await movePointer(button)
    await checkTooltip('更新并重启')
    const downloadIcon = await evaluate(s => {
      window.__visualUpdaterButton = document.querySelector(s)
      return window.__visualUpdaterButton.querySelector('svg').innerHTML
    }, button)
    await click(button)
    await until(() => updateInstalls.length === 1, 'pointer click invokes the preload install bridge')
    await until(() => stateLabel('正在下载更新'), 'click immediately shows download feedback before the main process sends a state')
    setState('downloading')
    const assertBusy = async () => {
      assert.ok(await visible(`${button} svg.app-update-spinner`), 'Busy feedback replaces the button icon')
      assert.equal(await evaluate(s => document.querySelector(s).getAttribute('aria-disabled'), button), 'true')
      assert.equal(await evaluate(s => getComputedStyle(document.querySelector(s)).animationName, `${button} svg`), 'none')
    }
    await assertBusy()
    await checkTooltip('正在下载更新')
    await click(button)
    await click(button)
    await pressKey('Enter', 'Enter', 13)
    await frames()
    assert.equal(updateInstalls.length, 1, 'Repeated pointer and key presses do not invoke install again')

    const updateRect = (await geometry()).button
    setState('failed')
    updateInstalls[0].resolve()
    await until(async () => await stateLabel('更新失败，点击重试') && await evaluate(s =>
      document.querySelector(s).getAttribute('aria-disabled') !== 'true', button), 'download failure exposes retry')
    await checkTooltip('更新失败，点击重试')
    assert.equal(await visible('dialog[open], [role="dialog"][aria-modal="true"]'), false, 'Retry needs no dialog')
    assert.deepEqual((await geometry()).button, updateRect, 'Retry occupies the same titlebar position')
    assert.ok(await evaluate((s, originalIcon) => {
      const control = document.querySelector(s)
      const icons = control.querySelectorAll(':scope > svg')
      return control === window.__visualUpdaterButton && icons.length === 1 &&
        !icons[0].classList.contains('app-update-spinner') && icons[0].innerHTML !== originalIcon
    }, button, downloadIcon), 'Failure replaces the spinner with one retry icon inside the original button')
    await click(button)
    await until(() => updateInstalls.length === 2, 'the same control retries once')
    setState('installing')
    await until(() => stateLabel('正在安装更新'), 'installing has an accessible label')
    await assertBusy()
    await checkTooltip('正在安装更新')
    await checkFromMenu(5)
    updateChecks[4].resolve('busy')
    await until(() => findText(toast, '正在下载或安装更新'), 'manual check reports an active installation')
    updateInstalls[1].resolve()
    setState('hidden')
    await until(async () => !(await geometry()).count, 'return to hidden clears the titlebar')
    await frames()
    assert.deepEqual(await geometry(), narrow)
    assert.equal(updateInstalls.length, 2)
    console.log('PASS: manual update menu and preload feedback, updater layout, tooltips, one install per operation, inline retry and reduced motion')
  }

  async function standaloneTop(scenario, { inlineHeadingDrag, back = selectors.closeSettings }) {
    const geometry = await evaluate((backSelector, menuSelector) => {
      const rect = element => element?.getBoundingClientRect().toJSON()
      const row = document.querySelector('.workspace-destination .two-pane-content > .workspace-page-heading')
      const drag = row?.querySelector('.workspace-chrome-drag')
      const overlay = navigator.windowControlsOverlay
      return {
        row: rect(row),
        title: rect(row?.querySelector('.workspace-page-title')),
        headingMargin: row && getComputedStyle(row).marginBlockStart,
        inlineHeadingMargin: row && ['margin', 'margin-top', 'margin-block', 'margin-block-start']
          .some(property => row.style.getPropertyValue(property) !== ''),
        dragPosition: drag && getComputedStyle(drag).position,
        back: rect(document.querySelector(backSelector)),
        menu: rect(document.querySelector(menuSelector)),
        titlebarBottom: (overlay?.visible && overlay.getTitlebarAreaRect().bottom) || 46,
      }
    }, back, selectors.appMenu)
    const { row, title, headingMargin, inlineHeadingMargin, dragPosition, back: backButton, menu, titlebarBottom } = geometry
    const headingOffset = 10
    const tolerance = 2
    const details = JSON.stringify(geometry)
    assert.ok(row?.height && title?.height && backButton?.height && menu?.height,
      scenario + ' header controls must be visible: ' + details)
    assert.equal(headingMargin, headingOffset + 'px', scenario + ' heading must use the shared top margin')
    assert.equal(inlineHeadingMargin, false, scenario + ' heading must not set its top margin inline')
    assert.ok(Math.abs(row.top - headingOffset) <= tolerance &&
      Math.abs(row.bottom - (titlebarBottom + headingOffset)) <= tolerance,
      scenario + ' right heading row must be offset by 10px: ' + details)
    assert.ok(title.top >= row.top && title.bottom <= row.bottom && title.left >= row.left && title.right <= row.right,
      scenario + ' title must fit inside the heading row: ' + details)
    assert.equal(dragPosition, inlineHeadingDrag ? 'static' : 'absolute', scenario + ' heading drag area at this width')
    assert.ok(backButton.top >= 0 && backButton.bottom <= titlebarBottom + tolerance,
      scenario + ' return control must fit in the first titlebar row: ' + details)
    for (const control of [backButton, title]) {
      assert.ok(control.right <= menu.left || control.bottom <= menu.top || menu.bottom <= control.top,
        scenario + ' header must clear the hamburger: ' + details)
    }
    await captionClear(back, true)
    await captionClear(selectors.appMenu, true)
    await layout(scenario + ' header', [back, selectors.appMenu])
  }

  async function appMenuScenario(name, destination) {
    const menu = '[role="menu"][aria-label="应用菜单"]'
    await captionClear(selectors.appMenu, true)
    await click(selectors.appMenu)
    await until(() => findText(menu + ' [role="menuitem"]', '文件'), 'hamburger opens the application menu')
    assert.equal(await evaluate(s => document.querySelector(s).getAttribute('aria-expanded'), selectors.appMenu), 'true')
    await screenshot(name)
    await layout('application menu', [menu])
    if (destination) await click(menu + ' [role="menuitem"]', destination)
    else await click(selectors.appMenu)
    await until(async () => !(await visible(menu)), 'application menu dismisses after selection or second click')
    if (destination) return

    const menuItem = menu + ' [role="menuitem"]'
    const menuReady = () => evaluate(s => {
      const panel = document.querySelector(s)
      return panel && getComputedStyle(panel).pointerEvents !== 'none'
    }, menu)
    await pressKey('ArrowDown', 'ArrowDown', 40)
    await until(() => evaluate(s => document.activeElement === document.querySelector(s), menuItem + ':not(:disabled):not([aria-disabled="true"])'),
      'ArrowDown focuses the first enabled application menu item')
    await pressKey('Escape', 'Escape', 27)
    await until(async () => !(await visible(menu)), 'Escape from a menu item dismisses the menu')
    assert.ok(await focusIs(selectors.appMenu), 'Escape from a menu item restores hamburger focus')

    await click(selectors.appMenu)
    await until(menuReady, 'application menu is ready for outside dismissal')
    await click(selectors.composer)
    await until(async () => !(await visible(menu)), 'outside click dismisses the application menu')
    assert.ok(await focusIs(selectors.composer), 'Outside click reaches the composer')
  }

  async function searchScenario() {
    const { search, searchDialog, searchInput } = selectors
    const globalScope = '[data-search-scope="global"]'
    const conversationScope = '[data-search-scope="conversation"]'
    const result = '[data-search-result]'
    const currentHit = '[data-search-current-hit]'
    const clear = `${searchDialog} button[aria-label="清除搜索"]`
    const results = () => evaluate(s => [...document.querySelectorAll(s)].map(item => item.title), result)
    const openSearch = async () => {
      await click(search)
      await until(() => focusIs(searchInput), 'unified search opens and focuses its input')
    }
    const closed = () => evaluate(() => !document.querySelector('[data-search-dialog]'))
    const pressEnter = () => pressKey('Enter', 'Enter', 13)
    const visibleSearchCount = () => evaluate(s => [...document.querySelectorAll(s)]
      .filter(button => button.getClientRects().length && getComputedStyle(button).visibility === 'visible').length, search)
    await until(() => visible(`${selectors.sidebar} ${search}`), 'search is in the sidebar header')
    assert.equal(await visibleSearchCount(), 1, 'only one search entry is visible with the sidebar open')
    assert.equal(await visible('.conversation-toolbar button[aria-label="搜索对话"]'), false)
    await openSearch()
    assert.ok(await visible(`${globalScope}[aria-pressed="true"]`), 'sidebar search opens with all tasks selected')
    assert.ok(await visible(`${search}[aria-expanded="true"]`))
    await screenshot('19-wide-unified-search')
    await layout('unified search', [searchInput, globalScope, conversationScope])
    const surface = await evaluate(s => {
      const dialog = document.querySelector(s)
      const card = dialog.querySelector('.search-card').getBoundingClientRect()
      const sample = document.createElement('canvas').getContext('2d')
      sample.fillStyle = getComputedStyle(dialog).backgroundColor
      sample.fillRect(0, 0, 1, 1)
      const alpha = sample.getImageData(0, 0, 1, 1).data[3] / 255
      return { card: card.toJSON(), alpha, width: innerWidth, height: innerHeight, modal: dialog.matches(':modal') }
    }, searchDialog)
    const { card, alpha, width, height, modal } = surface
    assert.ok(modal && card.left >= 8 && card.right <= width - 8 && card.top >= 8 && card.bottom <= height - 8 &&
      Math.abs((card.left + card.right - width) / 2) <= 4 && Math.abs((card.top + card.bottom - height) / 2) <= 4,
      'Search should be a centered modal with viewport clearance: ' + JSON.stringify(surface))
    assert.ok(alpha >= 0.05 && alpha <= 0.5, `Search should use a dimming backdrop (alpha ${alpha})`)
    await until(async () => (await results()).includes(sessionTitle) && (await results()).includes(other.title), 'recent tasks include project and global sessions')
    if (onlySearch) {
      const filter = id => `[data-search-filter="${id}"]`
      const setQuery = async text => {
        await evaluate(s => document.querySelector(s).focus(), searchInput)
        await pressKey('a', 'KeyA', 65, process.platform === 'darwin' ? 4 : 2)
        await cdp('Input.insertText', { text })
      }
      await setQuery(rankedSearchTitles[0])
      await until(async () => JSON.stringify(await results()) === JSON.stringify(rankedSearchTitles), 'exact matches precede prefixes and substrings')
      await setQuery('归档')
      await until(async () => (await results()).length === 0, 'default results exclude archived tasks')
      await click(filter('archived'))
      await until(async () => (await results()).length === 2, 'archive filter includes global and project tasks')
      await screenshot('19-archived-search-results')
      await layout('archived search', [filter('archived'), '[data-search-restore]'])
      await click(filter('all'))
      await until(() => visible(`${filter('all')}[aria-pressed="true"]`), 'the all filter is selected')
      assert.equal((await results()).length, 2)
      await click(filter('archived'))
      await click(`${result}[title="${archivedFixture.title}"]`)
      await until(async () => await closed() && await findText('.conversation-content h3', '已归档的对话内容'), 'archived task opens its preserved conversation')
      assert.ok(await findText('.composer-caption', '此任务已归档，恢复后可继续。'))
      await openSearch()
      await setQuery('归档')
      await click(filter('archived'))
      const restore = `[data-search-restore][aria-label="恢复任务 ${archivedFixture.title}"]`
      await until(() => visible(restore), 'archived result offers a restore action')
      await click(restore)
      await until(async () => (await results()).length === 1, 'restored task leaves the archive results')
      assert.deepEqual(requests.filter(({ method }) => method === 'session.archive').map(({ params }) => params),
        [{ id: archivedFixture.id, global: true, archived: false }])
      await click(filter('active'))
      await until(async () => (await results()).includes(archivedFixture.title), 'restored task appears in active results')
      await click(clear)
      await until(() => focusIs(searchInput), 'search input regains focus for the next query')
    }
    await cdp('Input.insertText', { text: '整理发布说明' })
    await until(async () => JSON.stringify(await results()) === JSON.stringify([other.title]), 'global search filters session titles')
    await pressEnter()
    await until(async () => await closed() && await findText('.conversation-title strong', other.title), 'Enter opens the matching task')

    await openSearch()
    await cdp('Input.insertText', { text: sessionTitle })
    await until(() => findText(`${result} .result-title`, sessionTitle), 'project task matches from a global conversation')
    await pressEnter()
    await until(async () => await closed() && await findText('.conversation-title strong', sessionTitle), 'global search returns to the project task')
    await until(() => findText('.conversation-content h3', reply), 'project transcript is ready for message search')
    await openSearch()
    await click(conversationScope)
    await until(async () => await focusIs(searchInput) && await visible(`${conversationScope}[aria-pressed="true"]`),
      'current conversation scope focuses search input')
    await cdp('Input.insertText', { text: reply })
    await until(async () => await findText('[data-search-count]', '1 条结果') && await visible(`${result}[data-search-hit]`),
      'message search finds the matching reply')
    await screenshot('19a-wide-current-conversation-search')
    await layout('current conversation search', [searchInput, clear, `${result}[data-search-hit]`])
    await click(clear)
    await until(async () => await focusIs(searchInput) && !(await visible(clear)), 'clearing a query returns focus to the input')
    await cdp('Input.insertText', { text: reply })
    await until(() => visible(`${result}[data-search-hit]`), 'matching message returns after typing')
    await click(`${result}[data-search-hit]`)
    await until(async () => await closed() && await focusIs(currentHit) && await findText(`${currentHit} h3`, reply),
      'selecting a message marks and focuses the matching transcript row')
    await screenshot('19b-wide-current-conversation-hit')
    assert.ok(await evaluate(s => {
      const hit = document.querySelector(s)
      const scroll = hit.closest('.conversation-scroll').getBoundingClientRect()
      const heading = hit.querySelector('h3').getBoundingClientRect()
      return heading.top >= scroll.top - 2 && heading.bottom <= scroll.bottom + 2
    }, currentHit), 'The matched heading is scrolled into the conversation viewport')

    await openSearch()
    await pressEscape()
    await until(async () => await closed() && await focusIs(search), 'Escape dismisses search and restores trigger focus')
    await openSearch()
    const outside = await evaluate(s => {
      const dialog = document.querySelector(s)
      const { left, top, height } = dialog.querySelector('.search-card').getBoundingClientRect()
      const x = Math.floor(left / 2)
      const y = Math.floor(top + height / 2)
      return document.elementFromPoint(x, y) === dialog ? { x, y } : null
    }, searchDialog)
    assert.ok(outside, 'The dimmed backdrop is clickable outside the search card')
    await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', ...outside, button: 'left', clickCount: 1 })
    await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', ...outside, button: 'left', clickCount: 1 })
    await until(async () => await closed() && await focusIs(search), 'backdrop click dismisses search and restores trigger focus')
    const position = '[data-search-position]'
    const previous = '[data-search-previous]'
    const next = '[data-search-next]'
    const exitConversationSearch = 'button[aria-label="退出会话搜索"]'
    assert.ok(await findText(position, '1 / 1'), 'search exposes the current match position after closing the dialog')
    await click(selectors.collapse)
    await until(() => visible(`.conversation-header ${search}`), 'the collapsed layout exposes search in the conversation header')
    assert.equal(await visibleSearchCount(), 1, 'only one search entry is visible while the sidebar closes')
    await until(async () => !(await visible(selectors.sidebar)), 'the sidebar is closed')
    assert.equal(await visibleSearchCount(), 1, 'only one search entry is visible with the sidebar closed')
    await openSearch()
    assert.ok(await visible(`${searchDialog} ${globalScope}[aria-pressed="true"]`), 'the compact trigger opens the same dialog in all-tasks scope')
    await pressEscape()
    await until(async () => await closed() && await focusIs(search), 'closing the dialog restores compact trigger focus')
    await click(selectors.composer)
    await pressKey('f', 'KeyF', 70, 2)
    await until(async () => await focusIs(searchInput) && await visible(`${conversationScope}[aria-pressed="true"]`),
      'Ctrl+F opens the same dialog in the current conversation scope')
    await click(clear)
    await cdp('Input.insertText', { text: '。' })
    await until(async () => (await results()).length >= 2, 'the fixture transcript contains multiple message matches')
    const matchCount = (await results()).length
    await pressEnter()
    await until(async () => await closed() && await findText(position, `1 / ${matchCount}`), 'Enter starts at the first message match')
    const firstMatch = await evaluate(s => document.querySelector(s).textContent, currentHit)
    await click(next)
    await until(() => findText(position, `2 / ${matchCount}`), 'next selects the second match')
    assert.notEqual(await evaluate(s => document.querySelector(s).textContent, currentHit), firstMatch)
    await click(previous)
    await until(() => findText(position, `1 / ${matchCount}`), 'previous returns to the first match')
    assert.equal(await evaluate(s => document.querySelector(s).textContent, currentHit), firstMatch)
    await click(exitConversationSearch)
    await until(async () => !(await visible(position)) && !(await visible(currentHit)), 'exiting message search clears the match and its controls')
    await click(selectors.restore)
    await until(() => visible(`${selectors.sidebar} ${search}`), 'search returns to the sidebar when it reopens')
    assert.equal(await visibleSearchCount(), 1, 'reopening the sidebar leaves one search entry')
    console.log('PASS: unified search entry with sidebar open and closed, task filters, message navigation, Ctrl+F, and dismissal')
  }

  async function projectFoldersScenario() {
    const projectMenu = 'button[aria-label="' + projectName + ' 项目菜单"]'
    const editor = '.project-edit-dialog[role="dialog"]'
    await movePointer('.project-row', projectName)
    await click(projectMenu)
    await click('.context-menu [role="menuitem"]', '项目详情')
    await until(() => findText(editor + ' h2', '编辑项目'), 'project details opens the editor')
    await until(() => findText(editor + ' .project-edit-workspace-count', '2'), 'additional workspace folder is counted')
    assert.ok(await findText(editor + ' .project-edit-folder-path', pickedWorkspace), 'additional workspace folder is listed')
    const remove = editor + ' button[aria-label="移除文件夹：' + newProjectFolder + '"]'
    const submit = editor + ' button[type="submit"]'
    const add = editor + ' .project-edit-add-folder'
    await until(() => visible(remove), 'additional workspace folder can be removed')
    assert.equal(await evaluate(s => document.querySelector(s).disabled, submit), true, 'no folder changes keep save disabled')
    await click(remove)
    await until(async () => !(await visible(remove)), 'removed workspace folder disappears')
    assert.equal(await evaluate(s => document.querySelector(s).disabled, submit), false, 'removing a folder enables saving')
    await click(submit)
    await until(async () => !(await visible(editor)), 'project editor closes after removing workspace folder')
    assert.deepEqual(requests.filter(row => row.method === 'project.upsert').at(-1)?.params.workspaceFolders, [])
    assert.ok(await evaluate((s, extra) => !document.querySelector(s).title.includes(extra), '.project-row', pickedWorkspace),
      'project row title omits removed extra folder')
    await movePointer('.project-row', projectName)
    await click(projectMenu)
    await click('.context-menu [role="menuitem"]', '项目详情')
    await until(() => findText(editor + ' h2', '编辑项目'), 'project details reopens for adding a folder')
    await until(() => visible(add), 'add folder action is available')
    const pickerBefore = folderPickerCalls
    await click(add)
    await until(() => visible(remove), 'selected folder is added to the workspace folder list')
    assert.equal(folderPickerCalls, pickerBefore + 1, 'add folder uses the native folder picker once')
    assert.equal(await evaluate(s => document.querySelector(s).disabled, submit), false, 'adding a folder enables saving')
    await click(submit)
    await until(async () => !(await visible(editor)), 'project editor closes after saving added workspace folder')
    assert.deepEqual(requests.filter(row => row.method === 'project.upsert').at(-1)?.params.workspaceFolders, [pickedWorkspace])
    await movePointer('.project-row', projectName)
    await click(projectMenu)
    await click('.context-menu [role="menuitem"]', '项目详情')
    await until(() => visible(remove), 'saved workspace folder is still listed on reopen')
    await click(editor + ' button[aria-label="关闭"]')
    await until(async () => !(await visible(editor)), 'project editor closes without further changes')
    console.log('PASS: project editor lists, adds, removes and saves additional workspace folders')
  }

  async function projectScenario() {
    const dialog = selectors.projectDialog
    const controls = {
      dialog, name: dialog + ' input[type="text"]', folder: dialog + ' .project-create-folder',
      sources: dialog + ' [aria-labelledby="project-create-source-title"][role="group"] button',
      submit: dialog + ' button[type="submit"]'
    }
    const { name, folder, sources, submit } = controls
    await click('button[title="添加项目"]')
    await until(() => focusIs(name), 'create project focuses the name field')
    await screenshot('20-wide-create-project')
    const state = await evaluate(({ dialog, name, sources, folder, submit }) => {
      const rect = el => el.getBoundingClientRect().toJSON()
      const query = s => document.querySelector(s)
      const card = query(dialog)
      const [local, remote] = document.querySelectorAll(sources)
      const confirm = query(submit)
      return {
        card: rect(card), title: rect(card.querySelector('h2')), name: rect(query(name)), local: rect(local),
        remote: rect(remote), folder: rect(query(folder)), submit: rect(confirm), cancel: rect(confirm.previousElementSibling),
        localSelected: local.getAttribute('aria-pressed'), width: innerWidth, height: innerHeight
      }
    }, controls)
    const { card, title, local, remote, cancel, width, height } = state
    assert.ok(card.left >= 16 && card.right <= width - 16 && card.top >= 16 && card.bottom <= height - 16 &&
      Math.abs((card.left + card.right) / 2 - width / 2) <= 4 &&
      Math.abs((card.top + card.bottom) / 2 - height / 2) <= 4, 'Project dialog must fit and center in the viewport')
    assert.ok(title.bottom <= state.name.top && state.name.bottom <= local.top &&
      local.bottom <= state.folder.top && state.folder.bottom <= cancel.top, 'Project fields and footer must stack in reading order')
    assert.ok(local.right <= remote.left && Math.abs(local.top - remote.top) <= 3 &&
      Math.abs(local.width - remote.width) <= 3, 'Project sources must be equal-width choices in one row')
    assert.ok(Math.abs(state.name.left - state.folder.left) <= 3 && Math.abs(state.name.right - state.folder.right) <= 3,
      'Project name and folder tile must share the same column')
    assert.ok(cancel.right <= state.submit.left && Math.abs(cancel.top - state.submit.top) <= 3 &&
      cancel.left >= card.left + card.width / 2, 'Project actions must share a right-aligned footer')
    assert.equal(state.localSelected, 'true')
    assert.equal(await evaluate(s => document.querySelector(s).disabled, submit), true)
    await layout('create project', [name, folder, submit, dialog + ' button[aria-label="关闭"]'])
    await click(sources, '远程')
    await until(() => evaluate(s => document.querySelector(s).disabled, folder), 'remote source without a host disables folder picking')
    await click(sources, '此电脑')
    await click(folder)
    await until(() => evaluate((s, expected) => document.querySelector(s).value === expected, name, newProjectFolder), 'fixture folder fills the name')
    assert.equal(folderPickerCalls, 1)
    assert.equal(await evaluate(s => document.querySelector(s).disabled, submit), false)
    assert.ok(await findText(folder + ' strong', newProjectFolder), 'Selected workspace should be shown in the folder tile')
    await screenshot('21-wide-create-project-folder-selected')
    await pressKey('Escape', 'Escape', 27)
    await until(async () => !(await visible(dialog)), 'Escape closes create project')
  }

  async function slashCommandMenuScenario() {
    const { composer, model } = selectors
    const menu = '[role="listbox"].composer-trigger-popover'
    const option = menu + ' [role="option"]'
    const draft = () => evaluate(s => document.querySelector(s).value, composer)
    const highlight = () => evaluate(s => document.querySelector(s)?.textContent, option + '[aria-selected="true"] code')
    const open = async text => {
      await click(composer)
      await pressKey('a', 'KeyA', 65, 2)
      await cdp('Input.insertText', { text })
      await until(() => visible(menu), `Composer opens the slash menu for ${text}`)
    }
    const expectDismissed = async (text, label) => {
      await until(async () => !(await visible(menu)), label)
      assert.equal(await draft(), text, `${label} preserves the draft`)
    }

    await open('/')
    await evaluate(async () => { await document.fonts.ready })
    await cdp('DOM.enable')
    await cdp('CSS.enable')
    try {
      const { root: { nodeId: documentId } } = await cdp('DOM.getDocument')
      for (const part of ['.composer-trigger-cmd', '.composer-trigger-title', '.composer-trigger-desc']) {
        const { nodeId } = await cdp('DOM.querySelector', { nodeId: documentId, selector: `${menu} ${part}` })
        const { fonts } = await cdp('CSS.getPlatformFontsForNode', { nodeId })
        assert.ok(fonts.length > 0 && fonts.every(font => font.isCustomFont && /Noto.?Sans.?SC/i.test(font.postScriptName)),
          `${part} must render in the bundled Noto Sans SC: ${JSON.stringify(fonts)}`)
      }
    } finally {
      await cdp('CSS.disable')
      await cdp('DOM.disable')
    }
    assert.ok(await evaluate(selector => {
      const options = [...document.querySelectorAll(selector)]
      return options.length > 0 && options.every(option => option.querySelector('svg.composer-trigger-icon'))
    }, option), 'Every slash command option shows its leading icon')
    assert.equal(await evaluate(selector => Boolean(document.querySelector(selector)),
      '.composer-trigger-popover .composer-trigger-header'), false, 'The slash command menu has no title bar')

    await click('.conversation-content h3', reply)
    await expectDismissed('/', 'Clicking outside the slash menu closes it')

    await open('/new')
    await pressKey('Tab', 'Tab', 9)
    await until(() => focusIs('.composer-plus-btn'), 'Tab moves from the slash input to Add Attachment')
    await expectDismissed('/new', 'Tab to the Composer toolbar closes the slash menu')

    await open('/new')
    await click(model)
    await until(() => visible(selectors.modelDialog), 'Clicking the model toolbar button still opens its picker')
    await expectDismissed('/new', 'Clicking the Composer toolbar closes the slash menu')
    await pressEscape()
    await until(async () => !(await visible(selectors.modelDialog)), 'Escape closes the model picker')

    await open('/new')
    // The offscreen fixture dispatches window blur without moving host OS focus.
    await evaluate(() => window.dispatchEvent(new Event('blur')))
    await expectDismissed('/new', 'Window blur closes the slash menu with focus still in the textarea')
    assert.ok(await focusIs(composer))

    await open('/clear')
    await evaluate(s => document.querySelector(s).focus(), option)
    assert.ok(await focusIs(option) && await visible(menu), 'Focus can transfer to the teleported slash option')
    await evaluate(s => document.querySelector(s).focus(), model)
    await expectDismissed('/clear', 'Focus leaving the teleported menu closes it')

    await open('/clear')
    assert.ok(await focusIs(composer), 'Mouse selection starts with focus in the textarea')
    await click(option)
    await expectDismissed('', 'Mouse selection of a slash command executes it')
    assert.ok(await focusIs(composer), 'Mouse selection returns focus to the textarea')

    await open('/c')
    const initial = await highlight()
    await pressKey('ArrowDown', 'ArrowDown', 40)
    assert.equal(await highlight(), '/clear')
    await pressKey('ArrowUp', 'ArrowUp', 38)
    assert.equal(await highlight(), initial)
    await pressKey('ArrowDown', 'ArrowDown', 40)
    await pressKey('Enter', 'Enter', 13)
    await expectDismissed('', 'Enter executes the highlighted slash command')
    console.log('PASS: Slash command menu uses bundled Noto Sans SC and dismisses without consuming the draft')
  }

  async function compactionScenario() {
    const scroll = '.conversation-scroll'
    const row = scroll + ' .conversation-compaction-notice'
    const manual = row + '[data-compaction-source="manual"]'
    const pendingManual = manual + '[data-pending="true"]'
    const manualStop = 'button[aria-label="停止压缩"]'
    const autoStop = 'button[aria-label="停止生成"]'
    const projectTasks = '#project-tasks-visual-project'
    const projectRow = '.project-row[aria-controls="project-tasks-visual-project"]'
    const projectSpinner = projectRow + ' .thread-running-spinner[aria-label="项目中有任务正在运行"]'
    const taskSpinner = (list, session) => list + ' .thread-row[title=' + JSON.stringify(session.title) +
      '] .thread-running-spinner[aria-label="运行中"]'
    const projectTaskSpinner = taskSpinner(projectTasks, compactSession)
    const globalTaskSpinner = taskSpinner('#sidebar-global-tasks', other)
    const expectSpinner = (selector, shown, description) => until(async () => await visible(selector) === shown, description)
    const toggleProject = async expanded => {
      await click(projectRow)
      await until(async () => expanded
        ? visible(projectTasks + ':not(.project-collapse-enter-active)')
        : (await count(projectTasks)) === 0, expanded ? 'project expansion finishes' : 'project collapse finishes')
    }
    const jump = 'button[aria-label="跳到最新消息"]'
    const fill = async text => {
      await click(selectors.composer)
      await pressKey('a', 'KeyA', 65, 2)
      await cdp('Input.insertText', { text })
    }
    const enter = () => pressKey('Enter', 'Enter', 13)
    const select = async session => {
      await click('.thread-row', session.title)
      await until(() => findText('.thread-row[aria-current="page"]', session.title), 'selected ' + session.title)
      await until(() => visible(scroll + ' .conversation-turn'), 'selected session has a transcript')
    }
    const draft = () => evaluate(s => document.querySelector(s).value, selectors.composer)
    const count = selector => evaluate(s => document.querySelectorAll(s).length, selector)
    let historicalTurnIds
    const checkReplyFooters = async (hidden, phase) => {
      const state = await evaluate(ids => ids.map(id => {
        const reply = [...document.querySelectorAll('.conversation-turn')].find(turn => turn.dataset.turnId === id)
          ?.querySelector('.assistant-message')
        const footer = reply?.querySelector('.assistant-footer')
        return {
          body: reply?.textContent.includes('这里是压缩前已有的对话历史。') ?? false,
          actions: footer?.querySelectorAll('.assistant-actions button').length ?? 0,
          time: Boolean(footer?.querySelector('.message-time')),
        }
      }), historicalTurnIds)
      assert.deepEqual(state, [
        { body: true, actions: 3, time: true },
        { body: true, actions: hidden ? 0 : 3, time: !hidden },
      ], phase)
    }
    const atBottom = () => evaluate(s => {
      const el = document.querySelector(s)
      return el.scrollHeight - el.scrollTop - el.clientHeight < 3
    }, scroll)
    const emitRecovery = (event, data, details) => contents.send('daemon:event', {
      id: recoveryRequestId, sessionId: compactSession.id, requestMethod: 'chat', event, data, details,
    })

    sessions.set(compactSession.id, { header: compactSession, messages: compactTranscript, global: false })
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText('.thread-row', compactSession.title), 'fixture compaction chat row')
    await select(compactSession)
    await until(atBottom, 'selected transcript follows its tail')
    const numberOfTurns = await count(scroll + ' .conversation-turn')
    historicalTurnIds = await evaluate(() => [...document.querySelectorAll('.conversation-turn')].slice(-2)
      .map(turn => turn.dataset.turnId))
    await checkReplyFooters(false, 'both historical replies have a full action bar before compaction')
    await evaluate(s => { document.querySelector(s).scrollTop = 0 }, scroll)
    await until(() => visible(jump), 'reader has scrolled back in history')
    await fill(' 保留的压缩验收草稿')
    await evaluate(s => document.querySelector(s).setSelectionRange(0, 0), selectors.composer)
    await cdp('Input.insertText', { text: '/compact' })
    const compactOption = '.composer-trigger-popover [role="option"]'
    await until(() => findText(compactOption + ' code', '/compact'), 'slash menu offers manual compaction')
    await click(compactOption)
    await until(() => visible(manualStop), 'manual compaction replaces send with stop even with a draft')
    await expectSpinner(projectTaskSpinner, true, 'manual compaction shows the project task running spinner')
    assert.ok(await findText(pendingManual, '正在压缩上下文'))
    await checkReplyFooters(true, 'manual progress hides only the latest historical reply footer')
    assert.equal(await count(manual), 1)
    assert.equal(await count(scroll + ' .conversation-turn'), numberOfTurns, '/compact must not append a chat turn')
    assert.equal(await count('.composer-region .conversation-compaction-notice, .composer-compaction-status'), 0)
    assert.equal(await draft(), ' 保留的压缩验收草稿')
    assert.equal(await evaluate(s => document.querySelector(s).scrollTop, scroll), 0, 'compaction respects a reader in history')
    await until(async () => !(await visible('.composer-trigger-popover')), 'slash menu finishes closing')
    await click(jump)
    await until(atBottom, 'jump to latest reveals the inline compression')
    const geometry = await evaluate(s => {
      const notice = document.querySelector(s)
      const transcript = notice.closest('.conversation-scroll')
      return {
        height: notice.offsetHeight, rowBottom: notice.getBoundingClientRect().bottom,
        viewportBottom: transcript.getBoundingClientRect().bottom,
        composerTop: document.querySelector('.composer-region').getBoundingClientRect().top,
        font: getComputedStyle(notice).fontFamily, icon: Boolean(notice.querySelector('svg[aria-hidden="true"]')),
        shimmer: Boolean(notice.querySelector('.thinking-shimmer'))
      }
    }, pendingManual)
    assert.ok(geometry.rowBottom <= geometry.viewportBottom && geometry.viewportBottom <= geometry.composerTop + 1)
    assert.ok(geometry.height <= 30 && geometry.icon && geometry.shimmer && /Noto.?Sans/i.test(geometry.font))
    await screenshot('35-manual-compaction-in-conversation')
    await click(selectors.composer)
    await enter()
    assert.equal(requests.filter(({ method, params }) => method === 'chat' && params.sessionId === compactSession.id).length, 0)
    assert.equal(await draft(), ' 保留的压缩验收草稿', 'Enter during compression preserves the draft')
    await select(other)
    assert.equal(await count(manual), 0, 'manual status belongs only to the originating session')
    assert.equal(await count(manualStop), 0)
    await expectSpinner(projectTaskSpinner, true, 'a background compaction keeps its task spinner')
    assert.equal(await count(globalTaskSpinner), 0, 'the selected idle task does not inherit the spinner')
    await toggleProject(false)
    await expectSpinner(projectSpinner, true, 'collapsed project summarizes its pending background compaction')
    await toggleProject(true)
    await select(compactSession)
    await until(() => visible(manualStop), 'returning to the task restores manual stop')
    assert.equal(await draft(), ' 保留的压缩验收草稿')
    await evaluate(s => { document.querySelector(s).dataset.fixtureOriginal = 'true' }, pendingManual)
    await click(manualStop)
    const cancelling = 'button[aria-label="正在取消压缩"]:disabled'
    await until(() => visible(cancelling), 'stop waits for compaction cancellation')
    await expectSpinner(projectTaskSpinner, true, 'the task spinner stays visible while cancelling')
    assert.ok(await findText(manual + '[data-fixture-original="true"]', '正在取消压缩…'))
    await checkReplyFooters(true, 'cancelling keeps only the latest reply footer hidden')
    assert.equal(requests.filter(({ method }) => method === 'agent.cancel').length, 0, 'manual stop does not cancel a turn')
    await until(() => pendingCompactionCancel, 'manual stop sends the compaction cancellation request')
    pendingCompactionCancel.resolve(result({ status: 'cancelling' }))
    await toggleProject(false)
    await expectSpinner(projectSpinner, true, 'collapsed project stays busy after the cancel acknowledgement')
    pendingCompaction.resolve(result({ status: 'cancelled', detail: '已取消上下文压缩。' }))
    await until(() => findText(manual + '[data-fixture-original="true"]:not([data-pending])', '已取消上下文压缩'),
      'cancellation settles the same transcript node')
    await expectSpinner(projectSpinner, false, 'collapsed project stops spinning at the terminal result')
    await toggleProject(true)
    assert.equal(await count(projectTaskSpinner), 0, 'cancelled project task stops spinning')
    await checkReplyFooters(false, 'cancelled compaction restores the latest reply footer')
    assert.equal(await count(manual), 1)
    assert.equal(await draft(), ' 保留的压缩验收草稿')

    const compact = async (response, message) => {
      await fill('/compact')
      await enter()
      await until(() => visible(manualStop), 'next manual compaction starts')
      await until(() => pendingCompaction, 'manual compaction reaches the daemon bridge')
      await checkReplyFooters(true, 'the action bar stays hidden while the request is pending')
      const length = await count(manual)
      pendingCompaction.resolve(result(response))
      await until(() => findText(manual + ':not([data-pending]) > span:first-of-type', message), 'manual compaction settles as ' + message)
      assert.equal(await count(manual), length, 'completion updates the existing row')
      await expectSpinner(projectTaskSpinner, false, 'each terminal compaction status clears the task spinner')
      await checkReplyFooters(false, 'each terminal result restores the latest reply action bar')
    }
    await compact({ status: 'compacted' }, '上下文已压缩')
    await compact({ status: 'noop' }, '当前没有需要压缩的历史')
    await compact({ status: 'failed', detail: '离线压缩失败测试' }, '上下文压缩失败')
    assert.ok(await findText(manual + ' .compaction-detail', '离线压缩失败测试'))
    assert.equal(await count(manual), 4)
    await screenshot('36-manual-compaction-results')

    const recoveryPrompt = '确认新消息出现在压缩结果之后'
    await fill(recoveryPrompt)
    await enter()
    await until(() => pendingRecoveryChat, 'started fixture recovery turn')
    await expectSpinner(projectTaskSpinner, true, 'ordinary generation shows the task spinner before automatic compaction')
    assert.equal(await count(manual), 4)
    assert.ok(await evaluate((s, text) => {
      const notice = [...document.querySelectorAll(s)].at(-1)
      const turn = [...document.querySelectorAll('.conversation-turn')].at(-1)
      return turn.textContent.includes(text) && Boolean(notice.compareDocumentPosition(turn) & Node.DOCUMENT_POSITION_FOLLOWING)
    }, manual, recoveryPrompt), 'manual results stay before the next turn')
    emitRecovery('delta', '模型溢出时的未完成内容')
    emitRecovery('status', 'Compacting context')
    await until(() => findText(row + ':not([data-compaction-source])[data-pending]', '正在压缩上下文'), 'automatic compaction shows inline progress')
    await checkReplyFooters(true, 'automatic compaction hides only the latest completed reply footer')
    emitRecovery('stream_reset', standardModel, { contextCompactionRetry: true, textLength: '模型溢出时的未完成内容'.length })
    await until(() => findText(row + ':not([data-compaction-source])[data-pending]', '正在压缩并重试'), 'overflow recovery shows inline progress')
    await checkReplyFooters(true, 'overflow recovery keeps the preceding reply footer hidden')
    await fill('恢复期间的草稿')
    assert.ok(await visible(autoStop), 'overflow recovery keeps the current-turn stop visible with a draft')
    await click(autoStop)
    await until(() => requests.some(({ method }) => method === 'agent.cancel'), 'overflow stop targets the active turn')
    emitRecovery('status', 'Context compacted')
    await until(() => findText(row + ':not([data-compaction-source]):not([data-pending])', '上下文已自动压缩'), 'recovery shows success while awaiting model output')
    assert.equal(await count(row + '[data-pending]'), 0, 'recovery success and progress never overlap')
    await checkReplyFooters(false, 'the success marker restores the footer before model output resumes')
    const resumed = '压缩后模型继续回答'
    emitRecovery('delta', resumed)
    await until(() => visible('button[aria-label="排队发送消息"]'), 'normal queue control returns after recovery')
    compactTranscript.push({ role: 'user', text: recoveryPrompt }, { role: 'assistant', text: resumed })
    emitRecovery('done', resumed)
    pendingRecoveryChat.resolve({ id: recoveryRequestId, event: 'result', data: resumed })
    await until(() => visible(selectors.send), 'recovered turn unlocks the preserved draft')
    assert.equal(await draft(), '恢复期间的草稿')
    assert.equal(await count(manual), 4)
    await expectSpinner(projectTaskSpinner, false, 'ordinary generation clears the spinner when it finishes')

    await select(other)
    await fill('/compact')
    await enter()
    await expectSpinner(globalTaskSpinner, true, 'manual compaction shows the same spinner on a global task')
    await until(() => pendingCompaction?.sessionId === other.id, 'global compaction reaches the daemon bridge')
    await select(compactSession)
    await expectSpinner(globalTaskSpinner, true, 'global task keeps spinning in the background')
    assert.equal(await count(projectTaskSpinner), 0, 'the selected idle project task stays idle')
    pendingCompaction.resolve(result({ status: 'compacted' }))
    await expectSpinner(globalTaskSpinner, false, 'background terminal result clears the global task spinner')

    await startNewTask()
    await until(() => visible('.empty-state h1'), 'unnamed session has its welcome layout')
    const totalRequests = requests.filter(({ method }) => method === 'session.compact').length
    await fill('/compact')
    await enter()
    await until(() => findText('.empty-compaction [data-compaction-source="manual"]', '当前没有需要压缩的历史'),
      'empty task receives a no-history notice inside its transcript')
    assert.equal(requests.filter(({ method }) => method === 'session.compact').length, totalRequests)
    assert.equal(await count(scroll + ' .conversation-turn'), 0)
    assert.ok(await visible('.empty-state h1'))
    await select(saved)
    assert.equal(await count(manual), 0)
    console.log('PASS: inline manual compaction, cancellation, history and draft preservation, overflow recovery, empty task')
    console.log('PASS: project and global sidebar task spinners, collapsed project summaries, and ordinary generation')
  }

  async function scrollToOlderPage(selector, id) {
    await until(() => evaluate(s => document.querySelector(s).scrollTop > 30, selector), 'initial scroll to latest messages')
    assert.equal(earlierReads(id), 0, 'opening a conversation only reads the recent page')
    assert.equal(await visible('.history-earlier, .child-load-older'), false)
    const point = await evaluate(s => {
      const area = document.querySelector(s)
      const { left, top, width, height } = area.getBoundingClientRect()
      area.scrollTop = Math.min(90, area.scrollTop / 2)
      return { x: left + width / 2, y: top + height / 2 }
    }, selector)
    await until(() => earlierReads(id) === 1, 'scrolling near the top starts a history request')
    assert.ok(await evaluate(s => document.querySelector(s).scrollTop > 0, selector), 'starts loading before reaching the edge')
    for (let i = 0; i < 2; i++) {
      await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', ...point, deltaX: 0, deltaY: -500 })
      await until(() => evaluate(s => document.querySelector(s).scrollTop === 0, selector), 'continue scrolling during the request')
    }
    assert.equal(earlierReads(id), 1, 'repeated upward input shares the in-flight request')
  }

  async function childHistoryScenario() {
    const scroller = '.subagent-detail-scroll'
    const message = scroller + ' p'
    await click('.conversation-process summary')
    await until(() => visible('.execution-group-header'), 'the long delegation remains grouped')
    if (!await visible('.execution-open-session')) await click('.execution-group-header')
    await until(() => visible('.execution-open-session'), 'the task was linked to its subagent')
    await click('.execution-open-session')
    await until(() => findText(message, '核对结果 20'), 'latest child page')
    assert.equal(await findText(message, '核对结果 1'), false)
    await scrollToOlderPage(scroller, childTask.sessionId)
    const offset = () => evaluate(s => Array.from(document.querySelectorAll(s))
      .find(el => el.textContent.trim() === '核对结果 11')?.getBoundingClientRect().top, message)
    await screenshot('child-history-recent')
    const initial = await offset()
    earlierPage.resolve()
    await until(() => findText(message, '核对结果 1'), 'loaded older child page')
    await until(async () => Math.abs(await offset() - initial) < 6, 'child history keeps original scroll anchor')
    assert.equal(earlierReads(childTask.sessionId), 1)
    await screenshot('child-history-earlier')
    console.log('PASS: long delegation, opening a child conversation, loading earlier history and preserving the scroll anchor')
  }

  async function permissionsScenario() {
    const trigger = '.composer-approval-pill'
    const draft = '权限切换失败后保留的草稿'
    await until(() => visible(trigger + '.mode-manual'), 'the saved mode is active')
    await click(selectors.composer)
    await cdp('Input.insertText', { text: draft })
    await click(trigger)
    await until(() => visible('.item-readonly'), 'the read-only choice is available')
    await screenshot('permissions-menu')
    await click('.item-readonly')
    await until(() => modeSave, 'the session mode save is pending')
    assert.ok(await evaluate(s => document.querySelector(s)?.disabled, selectors.send))
    await click(selectors.composer)
    await pressKey('Enter', 'Enter', 13)
    modeSave.reject(new Error('Failed to save the session mode'))
    await until(() => notifications.some(notification => notification.title === '保存会话权限失败'), 'failure is visible')
    assert.equal(await evaluate(s => document.querySelector(s)?.value, selectors.composer), draft)
    assert.equal(requests.filter(request => request.method === 'chat').length, 0)
    assert.ok(await visible(trigger + '.mode-manual'))
    modeSave = undefined
    await click(trigger)
    await until(() => visible('.item-readonly'), 'retry the permission change')
    await click('.item-readonly')
    await until(() => modeSave, 'the new request is pending')
    modeSave.resolve()
    await until(() => visible(trigger + '.mode-readonly'), 'current session changes to read-only')
    await click('.thread-row', other.title)
    await until(() => visible(trigger + '.mode-guardrail'), 'the other session retains its own permissions')
    await click('.thread-row', saved.title)
    await until(() => visible(trigger + '.mode-readonly'), 'return to the original session')
    assert.equal(await evaluate(s => document.querySelector(s)?.value, selectors.composer), draft)
    await screenshot('permissions-switched')
    console.log('PASS: session permission changes, failed save blocks sending, draft retained, switch restores mode')
  }

  async function pagedHistoryScenario() {
    const image = '.image-attachment[aria-label="预览 历史截图.png"]'
    const details = () => requests.filter(request => request.method === 'session.history.detail').map(item => item.params.kind)
    const offset = () => evaluate(s => document.querySelector(s).getBoundingClientRect().top, image)
    window.setContentSize(1360, 680)
    await scrollToOlderPage('.conversation-scroll', saved.id)
    await until(() => evaluate(s => document.querySelector(s + ' img')?.naturalWidth === 1, image), 'visible history image loads')
    assert.deepEqual(details(), ['image'])
    assert.equal(await findText('.conversation-content p', '已收到早先的记录。'), false)
    await screenshot('history-recent')
    const originalOffset = await offset()
    earlierPage.resolve()
    await until(() => findText('.conversation-content p', '已收到早先的记录。'), 'prepended the older turn')
    await until(async () => Math.abs(await offset() - originalOffset) < 6, 'kept the reading position after prepending')
    assert.equal(earlierReads(saved.id), 1)
    assert.equal(await evaluate(() => document.querySelectorAll('.conversation-content h3').length), 1)
    await click(image)
    await until(async () => await visible('.image-preview-panel')
      && !await evaluate(() => document.querySelector('.image-preview-panel')?.classList.contains('side-panel-enter-active')),
    'history image opens and finishes entering the preview')
    assert.deepEqual(details(), ['image'])
    await click('.image-preview-panel .workspace-side-panel-dismiss')
    await until(async () => !await visible('.image-preview-panel'), 'history image preview closes')
    await evaluate(() => document.querySelector('.turn-diff-card').scrollIntoView({ block: 'center' }))
    await click('.turn-diff-card')
    await until(() => evaluate(() => {
      const preview = document.querySelector('[aria-label="文件变更"]')?.textContent
      return preview?.includes('src/desktop.ts') && preview.includes('allowCollapse = true')
    }), 'deferred diff opens on demand')
    assert.deepEqual(details(), ['image', 'diff'])
    await screenshot('history-diff')
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText('.conversation-content h3', reply), 'recent page reloaded')
    assert.equal(await findText('.conversation-content p', '已收到早先的记录。'), false)
    assert.equal(earlierReads(saved.id), 1, 'reload starts on the latest page')
    await click(selectors.composer)
    await cdp('Input.insertText', { text: retryPrompt })
    await click(selectors.send)
    await until(() => findText('.model-error-body', '模拟模型限流'), 'the failed turn has been synchronized')
    const retry = '.assistant-footer button[aria-label="重新生成"]'
    await evaluate(s => document.querySelectorAll(s)[1]?.scrollIntoView({ block: 'center' }), retry)
    await evaluate(s => document.querySelectorAll(s)[1]?.click(), retry)
    await until(() => findText('.conversation-content p', '重试已完成'), 'regenerated from the persisted failure')
    assert.equal(requests.filter(item => item.method === 'session.truncate').length, 1)
    assert.equal(retryAttempt, 2)
    assert.ok(await findText('.conversation-content h3', reply))
    await screenshot('history-retry')
    console.log('PASS: paged history, scroll anchor, visible image load, preview cache, deferred diff and retry')

    await click('.thread-row', other.title)
    const viewport = '.conversation-scroll'
    await until(() => findText(viewport + ' p', '历史回答 97'), 'short last page')
    assert.ok(await evaluate(s => {
      const area = document.querySelector(s)
      return area.scrollHeight === area.clientHeight
    }, viewport), 'the last page fits without a scrollbar')
    assert.equal(earlierReads(other.id), 0)
    const markers = () => evaluate(() => [...document.querySelectorAll('.timeline-node-btn')]
      .map(el => [el.dataset.kind, el.dataset.turnId, el.getAttribute('aria-label')]))
    const originalMarkers = await markers()
    assert.deepEqual(originalMarkers.map(([kind]) => kind), [...Array(9).fill('group'), ...Array(7).fill('turn')])
    const capsule = '.timeline-node-btn[data-kind="group"]'
    const row = '.timeline-popover-row'
    const showFirstGroup = async () => {
      await movePointer(capsule)
      await until(() => visible(row), 'first timeline group opens without loading earlier messages')
      assert.deepEqual(await evaluate(s => [...document.querySelectorAll(s)].map(el => el.title), row),
        Array.from({ length: 10 }, (_, i) => '历史问题 ' + (i + 1)))
    }
    await showFirstGroup()
    await screenshot('history-timeline-preview')
    assert.equal(earlierReads(other.id), 0, 'hovering a timeline group does not load the transcript')
    await movePointer(viewport)
    await until(async () => !await visible(row), 'preview closes when leaving the marker')
    const point = await controlPoint(viewport, null, false)
    const wheelUp = () => cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', ...point, deltaX: 0, deltaY: -10000 })
    await wheelUp()
    await until(() => earlierReads(other.id) === 1 && findText(viewport + ' p', '历史回答 65'), 'upward wheel on a short page')
    const historyOffset = (turn) => evaluate((s, text) => [...document.querySelectorAll(s + ' p')]
      .find(p => p.textContent === text)?.getBoundingClientRect().top, viewport, '历史回答 ' + turn)
    earlierPage = Promise.withResolvers()
    failEarlierPage = true
    await wheelUp()
    await until(() => earlierReads(other.id) === 2, 'second older page request fails')
    await until(() => evaluate(s => document.querySelector(s).scrollTop === 0, viewport), 'upward wheel reaches the top')
    const beforeFailure = await historyOffset(65)
    assert.ok(Number.isFinite(beforeFailure), 'the current top turn is mounted before the failed page')
    earlierPage.resolve()
    await until(() => notifications.some(notification => notification.title === '无法加载更早的消息'),
      'history failure explains that loading can be retried')
    assert.ok(Math.abs(await historyOffset(65) - beforeFailure) < 6, 'failed history loading keeps the current anchor')
    assert.equal(await earlierReads(other.id), 2)
    assert.ok(await findText(viewport + ' p', '历史回答 97'), 'the current page remains visible after failure')

    for (const [turn, count] of [[65, 3], [33, 4]]) {
      earlierPage = Promise.withResolvers()
      await wheelUp()
      await until(() => earlierReads(other.id) === count, 'load the preceding page once')
      await until(async () => Number.isFinite(await historyOffset(turn)), 'top turn is mounted')
      const before = await historyOffset(turn)
      earlierPage.resolve()
      await until(() => evaluate(s => {
        const area = document.querySelector(s)
        return area.classList.contains('virtualized') && area.scrollTop > 1000 && !area.querySelector('[aria-busy="true"]')
      }, viewport), 'virtual window settles on the previous top turn')
      await screenshot('history-virtual-' + turn)
      const after = await historyOffset(turn)
      assert.ok(Math.abs(after - before) < 6, 'turn ' + turn + ' moved from ' + before + ' to ' + after)
    }
    await wheelUp()
    await until(() => findText(viewport + ' p', '历史回答 1'), 'oldest turn is reachable')
    await wheelUp()
    await screenshot('history-start')
    assert.equal(earlierReads(other.id), 4, 'retry completed pagination and no further requests hit the beginning')
    assert.deepEqual(await markers(), originalMarkers, 'prepending pages preserves all marker IDs and numbering')
    const following = () => evaluate(s => {
      const area = document.querySelector(s)
      return area.classList.contains('following') && area.scrollHeight - area.scrollTop - area.clientHeight < 2
    }, viewport)
    await click('.conversation-jump-latest')
    await until(async () => await following() && await findText(viewport + ' p', '历史回答 97'), 'jump back to the latest turn')
    console.log('PASS: upward wheel on short, paginated and virtualized conversations with retry')

    await click('.thread-row', saved.title)
    await until(async () => await following() && await findText(viewport + ' p', '重试已完成'), 'return to a paginated conversation')
    earlierPage = Promise.withResolvers()
    const reads = earlierReads(saved.id)
    await wheelUp()
    await until(() => earlierReads(saved.id) > reads, 'request history before switching conversations')
    await click('.thread-row', other.title)
    await until(async () => await following() && await findText(viewport + ' p', '历史回答 97'), 'second conversation is at its end')
    earlierPage.resolve()
    await screenshot('history-switched')
    assert.ok(await following(), 'a late response does not change the new conversation scroll position')
    assert.equal(await findText(viewport + ' p', '已收到早先的记录。'), false)
    console.log('PASS: switching conversations during a history request preserves the new viewport')

    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText('.thread-row', other.title), 'timeline conversation available after reload')
    if (!await findText(viewport + ' p', '历史回答 97')) await click('.thread-row', other.title)
    await until(() => findText(viewport + ' p', '历史回答 97'), 'timeline conversation reopened')
    const previousReads = earlierReads(other.id)
    assert.deepEqual(await markers(), originalMarkers)
    await showFirstGroup()
    const target = row + '[title="历史问题 1"]'
    const targetId = await evaluate(s => document.querySelector(s).dataset.turnId, target)
    await movePointer(target)
    await click(target)
    await until(() => evaluate((s, id) => {
      const area = document.querySelector(s)
      const message = document.getElementById('message-' + id)
      return message?.textContent.includes('历史问题 1') &&
        Math.abs(message.getBoundingClientRect().top - area.getBoundingClientRect().top) < 6
    }, viewport, targetId), 'selecting an unloaded preview reaches the exact user message')
    await screenshot('history-timeline-jump')
    assert.equal(earlierReads(other.id) - previousReads, 3)
    assert.deepEqual(await markers(), originalMarkers)
    assert.ok(await visible(capsule + ':first-child[aria-current="location"]'))
    console.log('PASS: timeline previews stay stable, retry and jump to the oldest timeline turn')
  }

  async function recoveryScenario() {
    const trigger = '.subagent-concurrency-trigger'
    const panel = '.subagent-concurrency-panel'
    const toggle = 'input[aria-label="断线后继续执行"]'
    const text = '离线草稿不会被自动发送'
    await until(() => findText(trigger + ' span', '0/3'), 'active session concurrency')
    await click(trigger)
    const limit = `${panel} input[type="number"]`
    const value = () => evaluate(s => document.querySelector(s)?.valueAsNumber, limit)
    const edit = async text => {
      await click(limit)
      await pressKey('a', 'KeyA', 65, process.platform === 'darwin' ? 4 : 2)
      await cdp('Input.insertText', { text })
    }
    await until(() => focusIs(limit), 'concurrency popover focuses the number field')
    assert.equal(await value(), 3)
    await screenshot('recovery-concurrency-default')
    await cdp('Input.insertText', { text: '17' })
    assert.equal(await value(), 17, 'typing replaces the selected default')
    await pressEscape()
    assert.equal(await value(), 3, 'Escape cancels an unsaved edit')
    for (const invalid of ['0', '101', '1.5']) {
      await edit(invalid)
      await pressKey('Enter', 'Enter', 13)
      await until(() => visible(`${panel} [role="alert"]`), 'invalid limit rejected')
      assert.equal(concurrencyLimits.has(saved.id), false)
      await pressEscape()
      await until(async () => await visible(panel) && await value() === 3, 'Escape discards an invalid edit')
    }
    await edit('1')
    await cdp('Input.insertText', { text: '00' })
    assert.equal(concurrencyLimits.has(saved.id), false, 'editing a multi-digit limit sends no intermediate values')
    await pressKey('Enter', 'Enter', 13)
    await until(() => findText(trigger + ' span', '0/100'), '100 applies to the active session')
    assert.equal(concurrencyLimits.get(saved.id), 100)
    assert.ok(await visible(`${panel} [aria-label="增加并发上限"]:disabled`))
    await screenshot('recovery-concurrency')
    await click(`${panel} [aria-label="减少并发上限"]`)
    await until(() => findText(trigger + ' span', '0/99'), 'decrement takes effect immediately')
    await edit('1')
    await pressKey('Tab', 'Tab', 9)
    await until(() => findText(trigger + ' span', '0/1'), 'blur commits the minimum')
    assert.ok(await visible(`${panel} [aria-label="减少并发上限"]:disabled`))
    await click(`${panel} [aria-label="增加并发上限"]`)
    await until(() => findText(trigger + ' span', '0/2'), 'increment takes effect immediately')
    await pressEscape()
    await until(async () => !await visible(panel), 'Escape closes the concurrency panel')
    await click(selectors.settings)
    await click('.settings-nav-item', '常规')
    await until(() => evaluate(s => Boolean(document.querySelector(s)), toggle), 'turn recovery setting')
    assert.equal(await evaluate(s => document.querySelector(s).checked, toggle), false)
    await evaluate(s => document.querySelector(s).click(), toggle)
    await screenshot('recovery-settings')
    await click(selectors.closeSettings)
    await click(selectors.composer)
    await cdp('Input.insertText', { text })
    await until(() => evaluate((s, value) => document.querySelector(s)?.value === value,
      selectors.composer, text), 'draft in composer')
    await evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText(trigger + ' span', '0/2'), 'reloaded session concurrency')
    await until(() => evaluate((s, value) => document.querySelector(s)?.value === value,
      selectors.composer, text), 'draft restored after renderer restart')
    assert.equal(await evaluate(() => localStorage.getItem('seekclaw-keep-running')), 'true')
    assert.equal(requests.filter(item => item.method === 'chat').length, 0)
    await screenshot('recovery-draft')
    await click(trigger)
    await until(async () => await focusIs(limit) && await value() === 2, 'reloaded limit remains selected')
    await click(`${panel} [aria-label="恢复默认"]`)
    await until(() => findText(trigger + ' span', '0/3'), 'restoring the default updates the status row')
    assert.equal(concurrencyLimits.get(saved.id), null)
    assert.equal(await value(), 3)
    await pressEscape()
    const chats = () => requests.filter(request => request.method === 'chat').map(request => request.params.message)
    await click(selectors.send)
    await until(() => disconnectedTurn, 'native chat accepted')
    await click(selectors.composer)
    await cdp('Input.insertText', { text: steerPrompt })
    await click('button[aria-label="排队发送消息"]')
    await click('.pending-message-action', '引导')
    await until(() => steerReceipt, 'the runtime accepted the guidance before losing the acknowledgement')
    const steeringTimeline = await evaluate(prompt => {
      const turns = [...document.querySelectorAll('.conversation-turn')]
      const active = turns.at(-1)
      const timeline = active?.querySelector('.process-live-timeline')
      return {
        turnCount: turns.length,
        guidanceVisible: timeline?.textContent.includes(prompt) ?? false,
        collapsed: Boolean(active?.querySelector('.conversation-process'))
      }
    }, steerPrompt)
    assert.equal(steeringTimeline.turnCount, 2, 'guidance stays in the existing active turn')
    assert.equal(steeringTimeline.guidanceVisible, true, 'guidance is appended inside the live timeline')
    assert.equal(steeringTimeline.collapsed, false, 'the active turn does not collapse while awaiting resumed output')
    await screenshot('recovery-steering-live-timeline')
    await click(selectors.composer)
    await cdp('Input.insertText', { text: resumedPrompt })
    await click('button[aria-label="排队发送消息"]')
    await until(() => findText('.pending-message-text', resumedPrompt), 'one queued chat before disconnection')
    resumeConnection = Promise.withResolvers()
    contents.send('daemon:state', { connected: false, endpoint: 'offline:visual-fixture' })
    steerReceipt.reject(new Error('Daemon connection closed'))
    disconnectedTurn.reject(new Error('Daemon connection closed'))
    await until(() => findText('.turn-recovery', '运行时已断开'), 'offline state stays in chat')
    const offlineDraft = '等待重连期间的修改'
    await click(selectors.composer)
    await cdp('Input.insertText', { text: offlineDraft })
    await screenshot('recovery-offline')
    resumeConnection.resolve()
    await until(() => findText('.conversation-content p', recoveredText), 'reconnected to the same running turn')
    await until(async () => !await findText('.pending-message-text', steerPrompt), 'acknowledged guidance is not sent again')
    assert.deepEqual(requests.filter(item => item.method === 'agent.steer').map(item => Boolean(item.params.statusOnly)), [false, true])
    assert.deepEqual(chats(), [text])
    await screenshot('recovery-reconnected')
    window.setMinimumSize(390, 620)
    window.setContentSize(390, 700)
    await until(() => evaluate(() => window.innerWidth === 390), 'narrow reconnect view')
    if (await visible(selectors.sidebar)) {
      await click(await visible('button.sidebar-scrim') ? 'button.sidebar-scrim' : selectors.collapse)
      await until(async () => !await visible(selectors.sidebar), 'close the overlay sidebar')
    }
    await layout('narrow recovery', [selectors.composer, 'button[aria-label="停止生成"]', 'button[aria-label="排队发送消息"]'])
    await screenshot('recovery-narrow')
    window.setContentSize(1360, 880)
    await until(() => evaluate(() => window.innerWidth === 1360), 'wide reconnect view')
    await click('button[aria-label="停止生成"]')
    const resume = 'button[aria-label="继续发送队列"]'
    await until(() => visible(resume), 'cancelled turn leaves the queue on hold')
    assert.ok(await findText('.conversation-content p', '已停止原任务'))
    assert.equal(await findText('.conversation-content p', recoveredText), false)
    assert.deepEqual(chats(), [text])
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => visible(resume), 'queue survives restart and stays paused')
    assert.deepEqual(chats(), [text])
    await click(resume)
    await until(() => findText('.conversation-content p', '已接收待发消息'), 'explicitly resumed the held queue')
    assert.deepEqual(chats(), [text, resumedPrompt])
    assert.equal(await evaluate(s => document.querySelector(s)?.value, selectors.composer), offlineDraft)
    await screenshot('recovery-resumed')
    pendingQuestion = {
      id: 703, sessionId: saved.id, requestMethod: 'chat', event: 'question_request',
      data: JSON.stringify({ questionId: 'question-1', question: '下一步要怎么处理？', options: ['继续检查', '暂停'] }),
      details: { desktopPendingQuestion: true }
    }
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => visible('.question-card'), 'question arrives before the session list')
    contents.send('daemon:event', pendingQuestion)
    await until(() => findText('.question-option .question-text', '继续检查'), 'question options available')
    assert.equal(await evaluate(() => document.querySelectorAll('.question-card').length), 1)
    await screenshot('recovery-question')
    await click('.question-option')
    await until(async () => !await visible('.question-card'), 'answer removes the question card')
    assert.equal(requests.filter(item => item.method === 'agent.answer').length, 1)
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText(trigger + ' span', '0/3'), 'default limit persists after answering and reloading')
    assert.equal(await visible('.question-card'), false)
    console.log('PASS: concurrency, draft persistence, offline input, turn reconnect, scoped stop and explicit queue resume')
  }

  async function backgroundTasksScenario() {
    const setMotion = async (value) => {
      await cdp('Emulation.setEmulatedMedia', { features: [
        { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value }
      ] })
      await until(() => evaluate(mode => matchMedia(`(prefers-reduced-motion: ${mode})`).matches, value),
        `prefers-reduced-motion ${value}`)
    }
    await setMotion('no-preference')
    const bar = '.background-tasks-trigger'
    const barRoot = '.background-tasks'
    const popover = '.background-tasks-popover'
    const barText = () => evaluate(s => document.querySelector(s)?.innerText.replace(/\s+/g, ' ').trim() ?? '', bar)
    const listRequestCount = () => requests.filter(({ method }) =>
      method === 'schedule.list' || method === 'command.list').length
    const motionTrace = () => evaluate(() => window.__backgroundTaskMotion ?? [])
    const resetMotionTrace = () => evaluate(() => { window.__backgroundTaskMotion = [] })
    const waitForMotion = async (phase, label) => {
      await until(async () => (await motionTrace()).some(record => record.phase === phase), label)
      return (await motionTrace()).findLast(record => record.phase === phase)
    }
    const transitionStyle = () => evaluate((rootSelector) => {
      const source = document.querySelector(rootSelector)
      if (!(source instanceof HTMLElement)) return null
      const read = (phase) => {
        const probe = source.cloneNode(false)
        probe.classList.add(`background-tasks-bar-${phase}-active`)
        probe.style.position = 'absolute'
        probe.style.visibility = 'hidden'
        probe.style.pointerEvents = 'none'
        document.body.append(probe)
        const style = getComputedStyle(probe)
        const value = { duration: style.transitionDuration, properties: style.transitionProperty }
        probe.remove()
        return value
      }
      return { enter: read('enter'), leave: read('leave') }
    }, barRoot)
    const sendBackgroundTurn = async (text) => {
      assert.equal(pendingBackgroundTurn, undefined, 'previous fixture model turn must be settled')
      assert.equal(await evaluate(s => document.querySelector(s)?.value, selectors.composer), '',
        'composer starts empty before a new model turn')
      // Keep an open popover open until the turn state changes instead of
      // dismissing it with the pointerdown that focuses the composer.
      await evaluate(s => document.querySelector(s)?.focus(), selectors.composer)
      await until(() => focusIs(selectors.composer), 'composer receives focus for the next turn')
      await cdp('Input.insertText', { text })
      await until(() => evaluate(s => !document.querySelector(s).disabled, selectors.send), 'model prompt is ready')
      await pressKey('Enter', 'Enter', 13)
      await until(() => Boolean(pendingBackgroundTurn), 'model turn reaches the fixture')
      assert.match(pendingBackgroundTurn.message, new RegExp(text))
      return pendingBackgroundTurn
    }

    await until(() => visible(bar), 'background tasks trigger appears under the last turn')
    await until(async () => (await barText()).includes('等待 1 个定时任务'), 'timer count is shown below the reply')
    assert.match(await barText(), /1 个后台命令运行中/)
    assert.match(await barText(), /37 分钟后/)
    const shimmer = await evaluate((selector) => {
      const label = document.querySelector(selector)
      if (!label) return null
      const style = getComputedStyle(label)
      return { duration: parseFloat(style.animationDuration), name: style.animationName }
    }, `${bar} .thinking-shimmer`)
    assert.ok(shimmer && shimmer.duration >= 3 && shimmer.name !== 'none',
      'status label uses the slow shared shimmer: ' + JSON.stringify(shimmer))
    const belowReply = await evaluate((trigger) => {
      const button = document.querySelector(trigger)
      const reply = document.querySelector('.turn-response-host')
      if (!button || !reply) return false
      return button.getBoundingClientRect().top >= reply.getBoundingClientRect().bottom - 1
    }, bar)
    assert.ok(belowReply, 'indicator sits below the last assistant reply')
    await layout('background tasks bar', [bar])
    await screenshot('background-tasks-bar')

    const normalTransition = await transitionStyle()
    for (const phase of ['enter', 'leave']) {
      const style = normalTransition?.[phase]
      assert.ok(style && style.duration.split(',').every(value => parseFloat(value) > 0),
        `${phase} transition has a duration: ${JSON.stringify(style)}`)
      assert.match(style.properties, /opacity/, `${phase} transition animates opacity`)
      assert.match(style.properties, /transform/, `${phase} transition animates transform`)
    }
    await setMotion('reduce')
    const reducedTransition = await transitionStyle()
    for (const phase of ['enter', 'leave']) {
      const style = reducedTransition?.[phase]
      assert.ok(style && style.duration.split(',').every(value => parseFloat(value) <= 0.001),
        `${phase} transition is disabled for reduced motion: ${JSON.stringify(style)}`)
    }
    await setMotion('no-preference')

    await click(bar)
    await until(() => visible(popover), 'background tasks popover opens')
    await until(() => findText(`${popover} .background-task-title`, '巡检构建'), 'bound schedule is listed')
    await until(() => findText(`${popover} .background-task-title`, 'pnpm run dev'), 'running command is listed')
    const meta = await evaluate(s => [...document.querySelectorAll(s)].map(el => el.innerText.replace(/\s+/g, ' ').trim()),
      `${popover} .background-task-meta`)
    assert.ok(meta.some(text => text.includes('每小时') && text.includes('37 分钟后')), 'schedule shows its cadence and countdown: ' + meta.join(' | '))
    assert.ok(meta.includes('后台命令 · 运行中'), 'command shows its background state')
    await layout('background tasks popover', [popover])
    await screenshot('background-tasks-popover')

    await evaluate(() => {
      window.__backgroundTaskMotion = []
      const seen = new WeakMap()
      const inspect = (node) => {
        if (!(node instanceof Element)) return
        const roots = node.matches('.background-tasks') ? [node] : [...node.querySelectorAll('.background-tasks')]
        for (const root of roots) {
          if (!(root instanceof HTMLElement)) continue
          let phases = seen.get(root)
          if (!phases) {
            phases = new Set()
            seen.set(root, phases)
          }
          for (const phase of ['enter', 'leave']) {
            const className = `background-tasks-bar-${phase}-active`
            if (!root.classList.contains(className) || phases.has(phase)) continue
            phases.add(phase)
            const style = getComputedStyle(root)
            window.__backgroundTaskMotion.push({
              phase,
              duration: parseFloat(style.transitionDuration),
              properties: style.transitionProperty,
              inert: root.hasAttribute('inert'),
              ariaHidden: root.getAttribute('aria-hidden'),
              pointerEvents: style.pointerEvents
            })
          }
        }
      }
      document.querySelectorAll('.background-tasks').forEach(inspect)
      new MutationObserver(records => {
        for (const record of records) {
          if (record.type === 'attributes') inspect(record.target)
          for (const node of record.addedNodes) {
            inspect(node)
            if (node instanceof Element) node.querySelectorAll('.background-tasks').forEach(inspect)
          }
        }
      }).observe(document.documentElement, {
        subtree: true, childList: true, attributes: true, attributeFilter: ['class']
      })
    })

    const firstTrigger = await evaluate(s => {
      const rect = document.querySelector(s)?.getBoundingClientRect()
      return rect ? { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 } : null
    }, bar)
    assert.ok(firstTrigger, 'background task trigger has a clickable box before the turn')
    await resetMotionTrace()
    await sendBackgroundTurn('核对后台任务状态条的第一轮')
    const firstLeave = await waitForMotion('leave', 'turn start triggers the bar leave transition')
    assert.ok(firstLeave.duration > 0, 'leave transition animates over time: ' + JSON.stringify(firstLeave))
    assert.match(firstLeave.properties, /opacity/)
    assert.match(firstLeave.properties, /transform/)
    assert.equal(firstLeave.inert, true, 'leaving bar is inert immediately')
    assert.equal(firstLeave.ariaHidden, 'true', 'leaving bar is hidden from assistive technology')
    assert.equal(firstLeave.pointerEvents, 'none', 'leaving bar cannot receive pointer input')
    await until(() => evaluate((selector, point) => {
      const hit = document.elementFromPoint(point.x, point.y)
      return !hit?.closest(selector) && !hit?.closest('.background-tasks')
    }, bar, firstTrigger), 'hidden bar no longer hit-tests at its previous trigger')
    await until(async () => !(await visible(bar)) && !(await visible(popover)),
      'bar and open popover both leave when the turn starts')
    assert.equal(await evaluate((root, panel) => Boolean(document.querySelector(root) || document.querySelector(panel)),
      barRoot, popover), false, 'leaving bar and popover do not linger in the DOM')
    await until(() => visible('.thread-row .thread-running-spinner'), 'sidebar marks the model turn as running')
    await screenshot('background-tasks-turn-running')

    const refreshRequests = listRequestCount()
    const refreshResponses = backgroundListResponses
    holdBackgroundTaskLists = true
    backgroundSchedules[0].nextRunAt = new Date(Date.now() + 12 * 60_000).toISOString()
    contents.send('daemon:event', { id: 0, event: 'schedule.changed', data: '' })
    await until(() => pendingBackgroundListGates.length >= 2, 'task lists still refresh while the bar is hidden')
    assert.equal(await visible(bar), false, 'refreshing task data does not reveal the bar during a turn')
    holdBackgroundTaskLists = false
    for (const gate of pendingBackgroundListGates.splice(0)) gate.resolve()
    await until(() => backgroundListResponses >= refreshResponses + 2, 'hidden task list refresh completes')
    assert.ok(listRequestCount() >= refreshRequests + 2)
    await delay(30)
    const requestsBeforeTurnEnd = listRequestCount()
    await resetMotionTrace()
    pendingBackgroundTurn.resolve('第一轮完成')
    const firstEnter = await waitForMotion('enter', 'turn completion triggers the bar enter transition')
    assert.ok(firstEnter.duration > 0, 'enter transition animates over time: ' + JSON.stringify(firstEnter))
    assert.match(firstEnter.properties, /opacity/)
    assert.match(firstEnter.properties, /transform/)
    await until(() => visible(bar), 'bar returns as soon as the first turn ends')
    await until(async () => (await barText()).includes('12 分钟后'),
      'bar shows the task data refreshed while hidden without another request')
    assert.match(await barText(), /1 个后台命令运行中/)
    assert.equal(listRequestCount(), requestsBeforeTurnEnd,
      'turn completion uses cached task data instead of waiting for another list request')
    await screenshot('background-tasks-after-turn')

    await click(bar)
    await until(() => visible(popover), 'popover reopens after the first turn')
    contents.send('daemon:event', { id: 0, event: 'schedule.run', data: '巡检构建',
      details: { taskId: 'inspect-build', name: '巡检构建', sessionId: saved.id, phase: 'started' } })
    await until(() => visible('.thread-row .thread-running-spinner'), 'sidebar marks the scheduled conversation as running')
    await until(async () => (await barText()).includes('正在运行'), 'status line reports the scheduled run')
    assert.match(await barText(), /定时任务「巡检构建」正在运行…/)
    assert.match(await barText(), /1 个后台命令运行中/)
    await until(async () => (await evaluate(s => [...document.querySelectorAll(s)].map(el => el.innerText),
      `${popover} .background-task-meta`)).some(text => text.includes('正在运行')), 'popover schedule row reports the running task')
    assert.equal(await visible('.composer-caption'), false, 'scheduled run state stays out of the composer footer')
    await screenshot('background-tasks-running')

    await resetMotionTrace()
    await sendBackgroundTurn('核对定时任务运行中的第二轮')
    const secondLeave = await waitForMotion('leave', 'next turn hides the scheduled-running bar with a transition')
    assert.ok(secondLeave.duration > 0)
    assert.equal(secondLeave.inert, true)
    assert.equal(secondLeave.ariaHidden, 'true')
    assert.equal(secondLeave.pointerEvents, 'none')
    await until(async () => !(await visible(bar)) && !(await visible(popover)),
      'starting the next turn hides the bar and closes its popover')
    assert.equal(await evaluate((root, panel) => Boolean(document.querySelector(root) || document.querySelector(panel)),
      barRoot, popover), false, 'no popover residue remains after the next turn starts')
    assert.ok(await visible('.thread-row .thread-running-spinner'),
      'scheduledRunning stays true while the model turn is executing')
    assert.equal(await visible(bar), false, 'scheduledRunning cannot bypass the turn visibility rule')
    await screenshot('background-tasks-scheduled-turn-running')

    await resetMotionTrace()
    pendingBackgroundTurn.resolve('第二轮完成')
    const secondEnter = await waitForMotion('enter', 'second turn completion brings the bar back with a transition')
    assert.ok(secondEnter.duration > 0)
    assert.match(secondEnter.properties, /opacity/)
    assert.match(secondEnter.properties, /transform/)
    await until(async () => (await barText()).includes('定时任务「巡检构建」正在运行'),
      'bar returns with scheduledRunning after the second turn ends')
    assert.match(await barText(), /1 个后台命令运行中/)
    assert.ok(await visible('.thread-row .thread-running-spinner'), 'scheduled run remains active after the user turn ends')
    await screenshot('background-tasks-scheduled-after-turn')

    contents.send('daemon:event', { id: 0, event: 'schedule.run', data: '巡检构建',
      details: { taskId: 'inspect-build', name: '巡检构建', sessionId: saved.id, phase: 'finished', status: 'success' } })
    await until(async () => !(await visible('.thread-row .thread-running-spinner')), 'finished scheduled run clears the sidebar spinner')
    await until(async () => (await barText()).includes('等待 1 个定时任务'), 'status line returns to the waiting countdown')
    assert.doesNotMatch(await barText(), /正在运行/)
    assert.match(await barText(), /12 分钟后/)
    await click(bar)
    await until(() => visible(popover), 'popover opens after the scheduled run settles')
    await until(async () => (await evaluate(s => [...document.querySelectorAll(s)].map(el => el.innerText),
      `${popover} .background-task-meta`)).some(text => text.includes('12 分钟后')), 'popover schedule row returns to its refreshed countdown')

    await click(`${popover} .background-task-action[title="暂停"]`)
    await until(() => requests.some(({ method }) => method === 'schedule.toggle'), 'pause reaches the daemon')
    await until(async () => !(await barText()).includes('定时任务'), 'paused schedule leaves the waiting list')
    assert.match(await barText(), /1 个后台命令运行中/)
    assert.equal(await visible(`${popover} .background-task-row`), true)
    await screenshot('background-tasks-after-pause')

    await setMotion('reduce')
    await resetMotionTrace()
    await click(`${popover} .background-task-action[title="停止"]`)
    await until(() => requests.some(({ method }) => method === 'command.terminate'), 'stop reaches the daemon')
    const reducedLeave = await waitForMotion('leave', 'reduced motion removes the bar without a transition duration')
    assert.ok(reducedLeave.duration <= 0.001,
      'reduced motion disables the leave transition: ' + JSON.stringify(reducedLeave))
    await until(async () => !(await visible(bar)), 'indicator hides after all background tasks end')
    assert.equal(await visible(popover), false)
    await setMotion('no-preference')
    console.log('PASS: background tasks visibility follows model turns, refreshes while hidden, preserves popover controls and honors motion preferences')
  }

  async function composerStatusScenario() {
    const footer = '.composer-region > .composer-status-row'
    const trigger = `${footer} .context-window-trigger`
    const statsToggle = 'input[aria-label="显示会话统计"]'
    const toggleStats = async () => {
      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      await evaluate(s => document.querySelector(s).click(), statsToggle)
      await click(selectors.closeSettings)
      await until(() => visible(trigger), 'context stays accessible after changing stats visibility')
    }
    const branchName = '.composer-status-branch-name'
    const checkLayout = async (name, longBranch = false) => {
      await screenshot(name)
      await layout(name, [selectors.composer, selectors.model, selectors.send, trigger])
      const status = await evaluate((s, branchSelector) => {
        const caption = document.querySelector(s)
        const frame = document.querySelector('.composer-region .composer-frame').getBoundingClientRect()
        const ring = caption.querySelector('.context-window-trigger').getBoundingClientRect()
        const branch = caption.querySelector(branchSelector)
        const children = [...caption.children].map(element => element.getBoundingClientRect())
        return {
          count: document.querySelectorAll('.composer-region .context-window-trigger').length,
          below: ring.top >= frame.bottom - 1 && ring.left >= frame.left - 1 && ring.right <= frame.right + 1,
          fits: caption.scrollWidth <= caption.clientWidth + 1 && caption.getBoundingClientRect().bottom <= innerHeight + 1,
          overlap: children.some((box, index) => children.slice(index + 1).some(other =>
            Math.min(box.right, other.right) - Math.max(box.left, other.left) > 1 &&
            Math.min(box.bottom, other.bottom) - Math.max(box.top, other.top) > 1)),
          clipped: branch.scrollWidth > branch.clientWidth,
          title: branch.parentElement.title,
          bounds: [caption, branch, caption.querySelector('.context-window-trigger')]
            .map(element => element.getBoundingClientRect().toJSON())
        }
      }, footer, branchName)
      const { bounds, ...checks } = status
      assert.deepEqual(checks, {
        count: 1, below: true, fits: true, overlap: false, clipped: longBranch,
        title: `分支 ${longBranch ? longFixtureBranch : fixtureBranch}`
      }, name)
      return bounds
    }
    await until(async () => await visible(trigger) && await findText(branchName, fixtureBranch), 'context and branch appear in the status row')
    assert.deepEqual(gitOverviewRequests, [], 'displaying the current branch does not read full Git status or diffs')
    await checkLayout('composer-status-light')
    const text = await evaluate(s => document.querySelector(s).innerText, footer)
    for (const pattern of [/main/, /25 轮 247 步 · 242 tok\/s/, /81\.5M tok · 会话缓存命中 97%/, /75%/]) {
      assert.match(text, pattern)
    }
    assert.doesNotMatch(text, /\|/)
    assert.ok(await evaluate(s => document.querySelectorAll(`${s} svg`).length >= 3, footer))
    const detail = await evaluate(s => document.querySelector(`${s} .composer-status-tokens`).title, footer)
    for (const value of ['81,500,000', '81,475,800', '24,200', '2,444,274', '79,031,526']) assert.ok(detail.includes(value), detail)

    holdSecondBranch = Promise.withResolvers()
    await click('.thread-row', secondProjectSession.title)
    await until(async () => gitBranchRequests.includes(secondWorkspace) && !await visible(branchName), 'switching projects clears the previous branch while loading')
    await click('.thread-row', sessionTitle)
    await until(() => findText(branchName, fixtureBranch), 'returning to the first project reloads its branch')
    holdSecondBranch.resolve('discarded-second-branch')
    holdSecondBranch = undefined
    await evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    assert.ok(await findText(branchName, fixtureBranch), 'a late result cannot replace the active branch')
    await click('.thread-row', secondProjectSession.title)
    await until(() => findText(branchName, 'second-project-branch'), 'a second project shows its own branch')
    await click('.thread-row', sessionTitle)
    await until(() => findText(branchName, fixtureBranch), 'original project branch is restored')
    assert.deepEqual(gitOverviewRequests, [], 'switching projects uses the lightweight branch channel')

    await contextUsageScenario()
    await toggleStats()
    assert.doesNotMatch(await evaluate(s => document.querySelector(s).innerText, footer), /轮|步|缓存命中|tok/)
    await click(trigger)
    await until(() => focusIs('.context-window-popover'), 'context details with stats hidden')
    await pressEscape()
    await until(() => focusIs(trigger), 'context restores focus with stats hidden')
    await toggleStats()
    await click(selectors.settings)
    await click('.settings-nav-item', '外观')
    await click('button[title="深色模式"]')
    await colorMode('dark', 'dark')
    await click(selectors.closeSettings)
    await checkLayout('composer-status-dark')
    await click('button[aria-label="查看代码更改"]')
    await until(() => findText('.diff-card-filename', 'desktop.ts'), 'opening the Git panel reads its diff')
    const beforeCheckout = gitBranchRequests.length
    await click('.git-upstream-tracking-pill')
    await until(() => findText('.branch-menu-item', longFixtureBranch), 'long fixture branch is available to check out')
    await click('.branch-menu-item', longFixtureBranch)
    await until(() => findText(branchName, longFixtureBranch), 'checkout invalidates the branch shown below the composer')
    assert.deepEqual(gitBranchRequests.slice(beforeCheckout), [workspace])
    await click('button[aria-label="关闭 Git 面板"]')
    await until(async () => !await visible('.git-panel'), 'Git panel closes after checkout')
    const overviewCount = gitOverviewRequests.length
    const branchCount = gitBranchRequests.length
    window.setMinimumSize(390, 620)
    window.setContentSize(390, 700)
    await until(() => evaluate(() => innerWidth === 390), 'narrow conversation viewport')
    if (await visible(selectors.sidebar)) {
      await click(await visible('button.sidebar-scrim') ? 'button.sidebar-scrim' : selectors.collapse)
      await until(async () => !(await visible(selectors.sidebar)), 'collapse narrow sidebar')
    }
    const baseline = await checkLayout('composer-status-narrow', true)
    const concurrency = '.subagent-concurrency-trigger'
    assert.ok(await findText(concurrency, '100/100'))
    await click(concurrency)
    await until(() => visible('.subagent-concurrency-panel'), 'narrow concurrency settings')
    await screenshot('composer-concurrency-narrow')
    await layout('narrow concurrency settings', ['.subagent-concurrency-panel', '.subagent-limit-stepper input', concurrency])
    await pressEscape()
    await until(async () => !await visible('.subagent-concurrency-panel'), 'close the narrow concurrency settings')
    const modifier = process.platform === 'darwin' ? 4 : 2
    for (let i = 1; i <= 10; i++) {
      await pressKey('=', 'Equal', 187, modifier)
      const expected = 1 + i / 20
      await until(() => Math.abs(contents.getZoomFactor() - expected) < 0.001, `zoom reaches ${expected}`)
      if (i === 5 || i === 10) await checkLayout(`composer-status-zoom-${Math.round(expected * 100)}`, true)
    }
    for (let i = 1; i <= 5; i++) {
      await pressKey('-', 'Minus', 189, modifier)
      const expected = 1.5 - i / 20
      await until(() => Math.abs(contents.getZoomFactor() - expected) < 0.001, `zoom returns to ${expected}`)
    }
    await checkLayout('composer-status-zoom-125-after-shrink', true)
    await pressKey('0', 'Digit0', 48, modifier)
    await until(() => Math.abs(contents.getZoomFactor() - 1) < 0.001, 'reset returns to the original zoom')
    const reset = await checkLayout('composer-status-zoom-reset', true)
    for (const [index, bounds] of reset.entries()) {
      for (const key of ['x', 'y', 'width', 'height']) assert.ok(Math.abs(bounds[key] - baseline[index][key]) <= 1, `reset restores ${key}`)
    }
    assert.equal(gitOverviewRequests.length, overviewCount, 'resizing and zooming never read Git diffs')
    assert.equal(gitBranchRequests.length, branchCount, 'resizing and zooming do not refetch unchanged branches')
    await click(trigger)
    await until(() => focusIs('.context-window-popover'), 'narrow context details')
    await screenshot('composer-status-narrow-details')
    await layout('narrow context details', ['.context-window-popover', trigger])
    console.log('PASS: lightweight branch lookup, checkout refresh, status metrics, long branch and repeated zoom')
  }

  async function contextUsageScenario() {
    const trigger = '.composer-region .context-window-trigger'
    const popover = '[role="dialog"][aria-label="上下文用量"]'
    await until(() => evaluate(s => document.querySelector(s)?.getAttribute('aria-label') === '查看上下文，剩余 75%', trigger),
      'saved context usage reaches the Composer ring')
    await click(trigger)
    await until(() => focusIs(popover), 'context ring opens and focuses its popover')
    assert.ok(await findText(popover + ' header strong', '剩余 96K tokens'))
    assert.ok(await findText(popover + ' header strong', '75%'))
    const metric = label => evaluate((s, text) => [...document.querySelectorAll(s + ' dt')]
      .find(node => node.textContent === text)?.nextElementSibling?.textContent, popover, label)
    assert.equal(await metric('最近一轮 token 合计'), '1.28K', 'Last-turn total comes from the saved session payload')
    assert.equal(await metric('首个 Token 耗时'), '800 ms')
    assert.equal(await metric('最近一轮平均输出速率'), '50 tokens/s')
    assert.ok(await evaluate((s, text) => document.querySelector(s)?.textContent.replace(/\s+/g, ' ').includes(text),
      popover + ' .context-window-breakdown', '最近一轮缓存命中率 25%'))
    assert.equal(await metric('会话平均输出速率'), '242 tokens/s')
    assert.equal(await metric('会话缓存命中率'), '97%')
    assert.notEqual(await metric('会话累计 tokens'), '1.28K', 'Last-turn usage stays separate from session totals')
    assert.ok(await findText(popover + ' .context-window-breakdown span', '输出 80'))
    assert.ok(await evaluate(s => [...document.querySelectorAll(s + ' dt')].some(label =>
      label.textContent === '上下文容量' && label.nextElementSibling?.textContent === '128K tokens'), popover))
    const details = popover + ' .context-window-history'
    assert.ok(await findText(details + ' h3', '最近一次实际请求'))
    for (const [label, value] of [
      ['原文消息', '9 条'], ['检查点摘要', '1 条'], ['工具结果', '2 条'], ['发送图片', '0 张'], ['省略图片', '5 张']
    ]) assert.equal(await metric(label), value)
    for (const reason of ['模型不支持图片', '超出历史保留范围', '超出请求预算', '所在历史已压缩', '其他原因']) {
      assert.ok(await findText(details + ' .context-window-breakdown span', reason + ' 1 张'))
    }
    assert.ok(await visible('.composer-region'))
    await screenshot('context-window-native-request-details')
    await pressEscape()
    await until(() => focusIs(trigger), 'Escape returns focus to the context ring')
    await until(async () => !(await visible(popover)), 'context usage popover finishes closing')

    const projectMenu = 'button[aria-label="' + projectName + ' 项目菜单"]'
    await movePointer('.project-row', projectName)
    await click(projectMenu)
    await click('.context-menu [role="menuitem"]', '项目详情')
    const editor = '.project-edit-dialog[role="dialog"]'
    await until(() => findText(editor + ' h2', '编辑项目'), 'project details opens the editor')
    const expand = editor + ' button[aria-label="展开规则明细"]'
    await until(() => visible(expand), 'project context RPC populates token usage')
    await click(expand)
    const rules = editor + ' .token-usage-items li'
    assert.ok(await findText(rules + ' .token-usage-item-name', 'AGENTS.md'))
    assert.ok(await findText(rules + ' .token-usage-item-values span', '512 Token'))
    await click(editor + ' button[aria-label="关闭"]')
    await until(async () => !(await visible(editor)), 'project editor closes')
    await click('.thread-row', other.title)
    await until(() => findText('.conversation-title strong', other.title), 'legacy context session is active')
    await until(() => evaluate(s => document.querySelector(s)?.getAttribute('aria-label') === '查看上下文，剩余 75%', trigger),
      'legacy token snapshot reaches the ring')
    await click(trigger)
    await until(() => focusIs(popover), 'legacy context ring opens and focuses its popover')
    assert.equal(await metric('上下文容量'), '128K tokens')
    assert.equal(await evaluate(s => document.querySelectorAll(s).length, details), 0,
      'Legacy snapshot must not invent request counts')
    await click('.conversation-title strong', other.title)
    await until(async () => !(await visible(popover)), 'outside click closes the context popover')
    await click('.thread-row', sessionTitle)
    await until(() => findText('.conversation-title strong', sessionTitle), 'original context session restored')
    console.log('PASS: Composer request details, legacy context snapshot, closing the popover, and project Token details')
  }

  async function splitPaneScenario() {
    const dock = '.file-viewer-panel'
    const separator = `${dock} [role="separator"][aria-label="调整文件预览宽度"]`
    const preview = `${dock} iframe[title="${splitPreview}"]`
    const scroll = '.workspace-main .conversation-scroll'
    const link = `.conversation-content a[href="./${splitPreview}"]`
    const geometry = () => evaluate(dockSelector => {
      const bounds = selector => {
        const { left, right, width } = document.querySelector(selector).getBoundingClientRect()
        return { left, right, width }
      }
      return {
        chat: bounds('.workspace-main'), dock: bounds(dockSelector),
        workspace: bounds('.workspace-content'),
      }
    }, dock)
    const near = (actual, expected) => Math.abs(actual - expected) <= 1
    const stable = (actual, expected) => Object.keys(expected).every(key =>
      ['left', 'right', 'width'].every(edge => near(actual[key][edge], expected[key][edge])))
    const checkDock = (boxes, label) => {
      assert.ok(near(boxes.chat.right, boxes.dock.left) && near(boxes.dock.right, boxes.workspace.right),
        `${label}: chat and preview must meet within the workspace: ${JSON.stringify(boxes)}`)
      assert.ok(boxes.chat.width > 300 && boxes.dock.width > 300, `${label}: both panes must be visible`)
    }
    const nextFrame = () => evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))

    await click('.thread-row', splitSession.title)
    await until(() => findText('.conversation-content h3', splitMarkers.tail), 'split-pane fixture transcript reaches its last turn')
    await click(link)
    await until(async () => (await visible(preview)) && previewReads.length === 1, 'local markdown link opens the HTML file iframe through preload')
    assert.equal(await evaluate(s => document.querySelector(s).srcdoc, preview), splitPreviewHtml)
    await until(async () => near((await geometry()).dock.width, 560), 'file dock settles at its initial 560 px')
    await nextFrame()
    const original = await geometry()
    checkDock(original, 'initial preview')

    const failures = []
    const start = await controlPoint(separator, undefined, true)
    const delta = 96
    const targetWidth = original.dock.width - delta
    const end = { ...start, x: start.x + delta }
    await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', ...start, button: 'left', buttons: 1, clickCount: 1 })
    try {
      await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', ...end, button: 'left', buttons: 1 })
      await until(async () => near((await geometry()).dock.width, targetWidth), `hold pointer at ${targetWidth} px file dock while dragging`)
      const dragging = await geometry()
      checkDock(dragging, 'during drag')
      assert.ok(near(dragging.chat.right, original.chat.right + delta), 'Chat expands by the same 96 px that the dock loses')
    } catch (error) {
      failures.push(error)
    } finally {
      await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', ...end, button: 'left', buttons: 0, clickCount: 1 })
    }
    await nextFrame()
    const released = await geometry()
    if (!near(released.dock.width, targetWidth)) {
      failures.push(new Error(`File dock snapped back after release. Expected ${targetWidth} px, measured ${released.dock.width} px`))
    }
    checkDock(released, 'after drag release')
    const widthKey = `seekclaw-conversation-side-panel-v1:session:${splitSession.id}`
    const preferredWidth = () => evaluate(key => JSON.parse(localStorage.getItem(key))?.widths.file, widthKey)
    const stored = await preferredWidth()
    if (stored !== targetWidth) {
      failures.push(new Error(`Session must persist the ${targetWidth} px preferred width after release, found ${stored}`))
    }

    const readScroll = () => evaluate((scrollSelector, markers, log) => {
      const viewport = document.querySelector(scrollSelector)
      const view = viewport.getBoundingClientRect()
      const inView = element => {
        const rect = element.getBoundingClientRect()
        return rect.bottom > view.top + 8 && rect.top < view.bottom - 8
      }
      const headers = [...viewport.querySelectorAll('h3')].filter(inView).map(node => node.textContent)
      return {
        top: viewport.scrollTop, virtualized: viewport.classList.contains('virtualized'),
        ordinary: headers.includes(markers.ordinary),
        images: [...viewport.querySelectorAll('.image-attachment img')]
          .filter(img => inView(img) && img.complete && img.naturalWidth > 0).length,
        log: [...viewport.querySelectorAll('pre')].some(pre => inView(pre) && pre.textContent.includes(log)),
      }
    }, scroll, splitMarkers, splitLog)
    const encountered = new Set()
    let state = await readScroll()
    assert.ok(state.virtualized && state.top > 400, 'Transcript should be virtualized and start near its final turn')
    const firstTop = state.top
    const scrollPoint = await evaluate(s => {
      const { left, top, width, height } = document.querySelector(s).getBoundingClientRect()
      return { x: left + width / 2, y: top + height / 2 }
    }, scroll)
    async function wheel(deltaY) {
      const previousTop = state.top
      await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', ...scrollPoint, deltaX: 0, deltaY })
      await until(async () => Math.sign((await readScroll()).top - previousTop) === Math.sign(deltaY),
        `wheel moves the real chat scroller ${deltaY < 0 ? 'up' : 'down'}`)
      await nextFrame()
      state = await readScroll()
      for (const kind of ['ordinary', 'log', 'images']) {
        if (kind === 'images' ? state.images >= 2 : state[kind]) encountered.add(kind)
      }
      const boxes = await geometry()
      assert.ok(stable(boxes, released), `Chat and HTML preview boundaries shifted at scrollTop ${state.top}: ${JSON.stringify(boxes)}`)
    }
    try {
      for (let step = 0; step < 12 && encountered.size < 3; step++) await wheel(-192)
      assert.deepEqual([...encountered].sort(), ['images', 'log', 'ordinary'],
        'Wheel scrolling encounters decoded image attachments, a visible unbroken test log and a visible ordinary message')
      assert.ok(firstTop - state.top >= 384, 'Wheel scrolling travels across several portions of the transcript')
      await wheel(192)
      await wheel(192)
      console.log(`PASS: wheel input encountered mixed transcript content and kept pane boundaries stable across ${Math.round(firstTop - state.top)} px of scrolling`)
    } catch (error) {
      failures.push(error)
    }

    await click('.thread-row', other.title)
    await until(async () => !(await visible(dock)), 'another conversation disposes the file pane')
    await click('.thread-row', splitSession.title)
    await until(() => visible(preview), 'reopening the fixture conversation restores its selected HTML preview')
    await nextFrame()
    const reopened = await geometry()
    if (!near(reopened.dock.width, targetWidth) || !stable(reopened, released)) {
      failures.push(new Error(`Reopened file dock must retain ${targetWidth} px, measured ${reopened.dock.width} px`))
    }

    // The narrower toolbar is exercised separately from the drag and scroll geometry.
    try {
      const viewportWidth = 1120
      window.setContentSize(viewportWidth, 880)
      await until(() => evaluate(async (width, dockSelector) => {
        const appBody = document.querySelector('.app-body')
        const paneEdges = () => [appBody, document.querySelector('.workspace-main'), document.querySelector(dockSelector)]
          .flatMap(node => { const { left, right } = node.getBoundingClientRect(); return [left, right] })
        const first = paneEdges()
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
        const gridAnimating = appBody.getAnimations().some(animation =>
          animation.transitionProperty === 'grid-template-columns' && animation.playState !== 'finished')
        return innerWidth === width && !gridAnimating && paneEdges().every((edge, i) => Math.abs(edge - first[i]) < 0.5)
      }, viewportWidth, dock), 'window resize and workspace grid transition settle before measuring Composer')
      await until(() => visible('.trigger-reasoning-label'), 'Ultra reasoning label is present')
      await evaluate(() => document.fonts.ready.then(() => true))
      const composer = await evaluate((model, send) => {
        const button = document.querySelector(model)
        const name = button.querySelector('.trigger-model-name')
        const effort = button.querySelector('.trigger-reasoning-label')
        const context = document.querySelector('.composer-region .context-window-trigger')
        const access = document.querySelector('.composer-region .composer-approval-pill')
        const toolbar = button.closest('.composer-toolbar')
        const leftGroup = toolbar.querySelector('.composer-toolbar-left')
        const rightGroup = toolbar.querySelector('.composer-toolbar-right')
        const optimize = rightGroup.querySelector('.composer-optimize-btn')
        const box = node => node.getBoundingClientRect().toJSON()
        const textBox = node => {
          const range = document.createRange()
          range.selectNodeContents(node)
          return range.getBoundingClientRect().toJSON()
        }
        return {
          toolbar: box(toolbar), leftGroup: box(leftGroup), rightGroup: box(rightGroup),
          minimumGap: parseFloat(getComputedStyle(toolbar).columnGap) || 0,
          access: box(access), context: box(context), optimize: optimize?.getClientRects().length ? box(optimize) : null,
          model: box(button), send: box(document.querySelector(send)), nameBox: box(name), nameText: textBox(name),
          effortBox: box(effort), effortText: textBox(effort), modelName: name.textContent, effort: effort.textContent,
          contextLabel: context.getAttribute('aria-label'), accessLabel: access.textContent.trim(),
        }
      }, selectors.model, selectors.send)
      assert.equal(composer.modelName, modelName(splitPaneModel))
      assert.equal(composer.effort, 'Ultra')
      assert.match(composer.contextLabel, /71\.8%/)
      assert.match(composer.accessLabel, /完全访问/)
      const { toolbar, access, context, model, send, optimize, nameBox, nameText, effortBox, effortText } = composer
      const clipped = Math.max(0, nameText.width - nameBox.width)
      const availableGap = composer.rightGroup.left - composer.leftGroup.right - composer.minimumGap
      // Group bounds account for every visible control, including prompt optimization.
      assert.ok(availableGap >= 0 && availableGap + 1 >= clipped,
        `Composer fixture must have room for the full model name: ${availableGap.toFixed(1)} px free, ${clipped.toFixed(1)} px clipped`)
      const controls = [access, optimize, model, send].filter(Boolean)
      assert.ok(controls.every((box, i) => box.width > 0 && box.height > 0 &&
        box.left >= toolbar.left - 1 && box.right <= toolbar.right + 1 &&
        (i === 0 || controls[i - 1].right <= box.left + 1)),
      `Access, optimize, model and send must fit without overlapping: ${JSON.stringify(composer)}`)
      assert.ok(context.width > 0 && context.top >= toolbar.bottom && context.bottom <= 880,
        'The context ring must stay visible below the toolbar in a split pane')
      assert.ok(await evaluate(branch => {
        const name = document.querySelector('.composer-status-branch-name')
        const row = name.closest('.composer-status-row')
        return name.scrollWidth > name.clientWidth && name.parentElement.title.includes(branch) && row.scrollWidth <= row.clientWidth + 1
      }, fixtureBranch), 'The split pane truncates a long branch name and preserves the full name on hover')
      await screenshot('composer-status-split')
      assert.ok(effortText.width <= effortBox.width + 1 && effortText.right <= model.right + 1,
        `The full effort label must remain visible: ${JSON.stringify(composer)}`)
      assert.ok(clipped <= 1 && nameText.right <= effortBox.left + 1,
        `Composer clips ${composer.modelName} by ${clipped.toFixed(1)} px despite ${availableGap.toFixed(1)} px free between toolbar groups`)
    } catch (error) {
      failures.push(error)
    }
    if (failures.length) throw new AggregateError(failures, 'Split-pane and Composer regressions')
    console.log(`PASS: HTML file drag (${original.dock.width} → ${targetWidth} px), mixed transcript wheel scrolling, restored width and complete Composer controls`)
  }

  async function browserSidebarScenario() {
    const panel = '[aria-label="会话浏览器"].workspace-dock'
    const git = '.git-panel'
    const select = async title => {
      await click('.thread-row', title)
      await until(() => findText('.conversation-title strong', title), `selected ${title}`)
    }
    const publish = (id, invocation = false) => {
      const state = {
        sessionId: id, scope: `fixture:${id}`, tabs: [], paused: false, busy: invocation,
        ...(invocation ? { agentInvocation: true } : {})
      }
      contents.send('browser:changed', state)
    }

    await click(selectors.composer)
    publish(saved.id)
    publish(saved.id, true)
    await until(() => visible(panel), 'first browser invocation opens the side panel')
    assert.ok(await focusIs(selectors.composer), 'auto-opening keeps composer focus')
    assert.ok(await visible(selectors.composer), 'auto-opening keeps chat visible')
    await click(selectors.browserCollapse)
    await until(async () => !await visible(panel), 'manual browser collapse')

    await click('button[aria-label="查看代码更改"]')
    await until(() => visible(git), 'first session opens an independent Git panel')
    publish(other.id, true)
    publish(saved.id, true)
    await select(other.title)
    await until(() => visible(panel), 'background browser opens when its session is selected')
    assert.equal(await visible(git), false)
    await select(sessionTitle)
    await until(() => visible(git), 'switching back restores the first session Git panel')
    assert.equal(await visible(panel), false, 'later browser invocations respect manual collapse')

    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText('.thread-row', sessionTitle), 'session list returns after reload')
    await select(sessionTitle)
    await until(() => visible(git), 'Git panel restores after renderer reload')
    publish(saved.id, true)
    await select(other.title)
    await until(() => visible(panel), 'browser opens on the saved session after reload without live tabs')
    await select(sessionTitle)
    await until(() => visible(git), 'manual browser collapse survives renderer reload')
    console.log('PASS: browser auto-open, focus, manual collapse, background invocation and per-session reload')
  }

  async function browserScenario() {
    const panel = selectors.browserPanel
    const collapse = selectors.browserCollapse
    const more = '.conversation-toolbar button[aria-label="更多操作"]'
    const menu = '[role="menu"][aria-label="更多会话操作"]'
    const browserMenuItem = `${menu} [role="menuitem"]`
    const browserMenuItemText = '会话浏览器'
    const toggleBrowser = () => click(browserMenuItem, browserMenuItemText)
    const button = label => `${panel} button[aria-label="${label}"]`
    const add = button('新标签页')
    const expand = button('放大会话浏览器')
    const restore = button('还原浏览器分栏')
    const external = button('在外部浏览器中打开')
    const address = `${panel} input[aria-label="浏览器地址"]`
    const separator = `${panel} [role="separator"]`
    const strip = `${panel} .browser-tab-strip`
    const [first, second] = browserTabs
    const tab = item => `${panel} [role="tab"][title="${item.title}"]`
    const close = item => button('关闭标签页：' + item.title)
    const addressIs = url => evaluate((s, value) => document.querySelector(s)?.value === value, address, url)
    const closeVisible = item => evaluate(s => {
      const style = getComputedStyle(document.querySelector(s))
      return Number(style.opacity) > 0 && style.pointerEvents !== 'none'
    }, close(item))
    const hasFavicon = item => evaluate((s, url) => {
      const image = document.querySelector(s + ' .browser-tab-favicon')
      return Boolean(image?.complete && image.naturalWidth && image.getAttribute('src') === url)
    }, tab(item), item.faviconUrl)
    const publish = patch => contents.send('browser:changed', browserState = { ...browserState, ...patch })
    const menuReady = () => evaluate(s => {
      const element = document.querySelector(s)
      return Boolean(element && element.getClientRects().length && getComputedStyle(element).visibility === 'visible')
    }, menu)
    // The titlebar inset and ResizeObserver-positioned menu can move across frames after a dock closes.
    const waitForOpenTarget = (selector, name, label) => until(() => evaluate(async (dock, query, text) => {
      const sample = () => {
        if (document.querySelector(dock)) return null
        const button = [...document.querySelectorAll(query)].find(element => element.getClientRects().length &&
          (!text || element.textContent.trim() === text))
        if (!button || button.disabled) return null
        const { left, top, right, bottom, width, height } = button.getBoundingClientRect()
        const overlay = navigator.windowControlsOverlay
        const band = overlay?.visible ? overlay.getTitlebarAreaRect() : null
        if (band?.width && top < band.bottom && bottom > band.top &&
            (left < band.left || right > band.right)) return null
        const hit = document.elementFromPoint(left + width / 2, top + height / 2)
        return button.contains(hit) ? [left, top, width, height] : null
      }
      const first = await new Promise(resolve => requestAnimationFrame(() => resolve(sample())))
      if (!first) return false
      const second = await new Promise(resolve => requestAnimationFrame(() => resolve(sample())))
      return second?.every((value, index) => value === first[index]) ?? false
    }, panel, selector, name), label)
    const open = async (motion = false) => {
      await waitForOpenTarget(more, undefined, 'browser panel is gone and more actions has a stable hit target')
      await click(more)
      await until(menuReady, 'more conversation actions opens')
      await waitForOpenTarget(browserMenuItem, browserMenuItemText, 'the conversation browser menu item has a stable hit target')
      await toggleBrowser()
      if (motion) await until(() => evaluate(s => {
        const dock = document.querySelector(s)
        return Boolean(dock?.classList.contains('side-panel-enter-active') &&
          getComputedStyle(dock).transitionProperty.includes('transform'))
      }, panel), 'conversation browser enters with a slide transition')
      await until(() => visible(panel), 'conversation browser opens')
      await until(() => evaluate(s => !document.querySelector(s)?.classList.contains('side-panel-enter-active'), panel),
        'conversation browser entrance settles')
    }
    const metrics = () => evaluate(s => {
      const rect = el => el.getBoundingClientRect().toJSON()
      const dock = document.querySelector(s)
      const head = dock.querySelector(':scope > header')
      const nav = dock.querySelector(':scope > .browser-navigation')
      const viewport = dock.querySelector(':scope > .browser-viewport')
      return {
        dock: rect(dock), workspace: rect(dock.parentElement), chat: rect(document.querySelector('.workspace-main')),
        head: rect(head), nav: rect(nav), viewport: rect(viewport),
        expanded: dock.classList.contains('is-expanded'),
        sidebarAnimating: dock.closest('.app-body').getAnimations().some(animation =>
          animation.transitionProperty === 'grid-template-columns' && animation.playState !== 'finished'),
        twoRows: head.nextElementSibling === nav && nav.nextElementSibling === viewport &&
          head.querySelector('[role="tablist"]') && !head.querySelector('h2, .browser-panel-title'),
        addressRadius: parseFloat(getComputedStyle(nav.querySelector('input')).borderTopLeftRadius),
      }
    }, panel)
    const viewportBounds = ({ x, y, width, height }) => ({ x, y, width, height })
    async function checkBrowserBounds(label, { expanded = false, width } = {}) {
      let geometry
      await until(async () => {
        geometry = await metrics()
        return geometry.expanded === expanded && !geometry.sidebarAnimating &&
          (width === undefined || geometry.dock.width === width) &&
          browserLayout?.visible && browserLayout.scope === browserScope &&
          JSON.stringify(browserLayout.bounds) === JSON.stringify(viewportBounds(geometry.viewport))
      }, `${label}: native view matches the viewport in the requested layout${width === undefined ? '' : ` (${width}px dock)`}`)
      const { dock, workspace, chat, head, nav, viewport, addressRadius, twoRows } = geometry
      assert.ok(twoRows && nav.height <= 38 && addressRadius >= 14, `${label}: tab bar above compact navigation`)
      assert.ok(head.bottom <= nav.top && nav.bottom <= viewport.top && viewport.bottom <= dock.bottom,
        `${label}: native bounds leave both toolbars clear`)
      assert.ok(expanded ? !chat.width && Math.abs(dock.left - workspace.left) < 2 : chat.width > 0 && chat.right <= dock.left,
        `${label}: browser and chat do not overlap`)
      assert.ok(Math.abs(dock.right - workspace.right) < 2)
      for (const control of [add, expanded ? restore : expand, collapse]) await captionClear(control)
      return geometry
    }

    async function checkBrowserTransition(label, control, options) {
      const from = browserLayouts.length
      await click(control)
      const { viewport } = await checkBrowserBounds(label, options)
      const layouts = browserLayouts.slice(from)
      const detached = layouts.indexOf(null)
      assert.ok(detached !== -1, `${label}: view hides before changing layout`)
      const visibleLayouts = layouts.slice(detached + 1).filter(layout => layout?.visible)
      assert.ok(visibleLayouts.length > 0, `${label}: view is reattached`)
      for (const layout of visibleLayouts) {
        assert.equal(layout.scope, browserScope)
        assert.deepEqual(layout.bounds, viewportBounds(viewport), `${label}: no intermediate bounds reach the native view`)
      }
    }

    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'no-preference' },
    ] })
    await until(() => evaluate(() => matchMedia('(prefers-reduced-motion: no-preference)').matches),
      'browser panel motion preference applies')
    await open(true)
    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'reduce' },
    ] })
    await until(() => evaluate(() => matchMedia('(prefers-reduced-motion: reduce)').matches),
      'browser panel motion preference restores reduced motion')
    await checkBrowserBounds('split browser')
    await layout('conversation browser', [collapse, add, expand, tab(first), tab(second), address, external, selectors.composer])
    const browserFonts = await evaluate((...controls) => controls.map(s => getComputedStyle(document.querySelector(s)).fontFamily), tab(first), address)
    assert.ok(browserFonts.every(font => font.includes('Noto Sans SC')), 'Browser chrome uses Noto Sans SC')
    const aiIcon = item => `${tab(item)} .browser-tab-agent-icon`
    const checkFavicons = async label => {
      for (const item of browserTabs) {
        await until(() => hasFavicon(item), `${label}: ${item.title} shows its original favicon`)
        assert.equal(await visible(aiIcon(item)), false, `${label}: ${item.title} has no AI icon`)
      }
    }
    await checkFavicons('idle conversation with busy browser')
    publish({ busy: false, conversationRunning: true })
    for (const item of browserTabs) {
      await until(() => visible(aiIcon(item)), `running conversation: ${item.title} shows an AI icon`)
      assert.equal(await visible(`${tab(item)} .browser-tab-favicon`), false, `${item.title} has no favicon while the conversation runs`)
    }
    await movePointer(collapse)
    await screenshot('22-wide-conversation-browser')
    publish({ conversationRunning: false })
    await checkFavicons('finished conversation')
    publish({ tabs: [first, { ...second, faviconUrl: 'data:image/png;base64,AAAA' }] })
    await until(() => visible(`${tab(second)} .browser-tab-fallback-icon`), 'invalid favicon falls back to the browser glyph')

    await click(button('后退'))
    await until(() => addressIs(`${browserOrigin}/previous`), 'back updates the address')
    await click(button('前进'))
    await until(() => addressIs(first.url), 'forward restores the address')
    await click(button('刷新页面'))
    await until(() => browserCommands.at(-1)?.command.action === 'reload', 'reload uses the browser command bridge')
    await click(tab(second))
    await until(() => addressIs(second.url), 'tab selection updates the address')
    await click(external)
    await until(() => externalBrowserLinks.length === 1, 'external browser goes through the existing IPC')
    assert.deepEqual(externalBrowserLinks, [second.url])

    await checkBrowserBounds('before opening more conversation actions')
    assert.equal(browserOverlay, false)
    const layoutBeforeMenu = browserLayout
    const layoutsBeforeMenu = browserLayouts.length
    const overlaysBeforeMenu = browserOverlays.length
    const capturesBeforeMenu = browserOverlayCaptures.length
    const commandsBeforeMenu = browserCommands.length
    const nextLayoutFrame = () => evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    const overlayFrame = `${panel} img.browser-overlay-frame`
    const overlayFallback = `${panel} [data-browser-overlay-fallback]`
    const popupShowsFrame = (popup, source = browserOverlayFrame) => evaluate((popupSelector, frameSelector, src) => {
      const image = document.querySelector(frameSelector)
      return Boolean(document.querySelector(popupSelector)?.getClientRects().length &&
        image?.clientWidth && image.clientHeight && image.checkVisibility() &&
        image.src === src && image.complete && image.naturalWidth === 1 && image.naturalHeight === 1)
    }, popup, overlayFrame, source)
    const nativeHidden = () => browserOverlay && browserLayout?.visible === false
    const waitForFrame = (popup, label, source) => until(async () => nativeHidden() && await popupShowsFrame(popup, source),
      `${label} shows the decoded frame in place of the native view`)
    const waitForNative = async (popup, expectedLayout, label) => {
      await until(async () => !browserOverlay && browserLayout?.visible &&
        await evaluate((...selectors) => selectors.every(s => !document.querySelector(s)), popup, overlayFrame, overlayFallback),
      `${label} clears the overlay and restores the native view`)
      assert.deepEqual(browserLayout, expectedLayout, `${label} restores the original native layout`)
    }
    const assertCapture = (index, item, layout, label) => {
      assert.deepEqual(browserOverlayCaptures[index], {
        scope: browserScope, tabId: item.id, layout, overlay: false,
      }, `${label} captures the selected tab before hiding the native view`)
    }
    const overlapsBrowser = popup => evaluate((popupSelector, viewportSelector) => {
      const overlay = document.querySelector(popupSelector).getBoundingClientRect()
      const viewport = document.querySelector(viewportSelector).getBoundingClientRect()
      return overlay.left < viewport.right && overlay.right > viewport.left &&
        overlay.top < viewport.bottom && overlay.bottom > viewport.top
    }, popup, `${panel} .browser-viewport`)
    async function checkChatMenu(label, trigger, popup, closeMenu, drillDown) {
      const layouts = browserLayouts.length
      const overlays = browserOverlays.length
      await click(trigger)
      await until(() => visible(popup), `${label} opens`)
      await nextLayoutFrame()
      assert.equal(await overlapsBrowser(popup), false, `${label} fits beside the browser`)
      if (drillDown) await drillDown()
      await closeMenu()
      await until(async () => !(await visible(popup)), `${label} closes`)
      await nextLayoutFrame()
      assert.ok(browserLayout?.visible && !browserOverlay, `${label} keeps the browser visible`)
      assert.ok(browserLayouts.slice(layouts).every(layout => layout?.visible), `${label} never detaches the browser`)
      assert.ok(browserOverlays.slice(overlays).every(overlay => !overlay), `${label} never activates a browser overlay`)
    }
    await click(more)
    await until(menuReady, 'more conversation actions opens beside the browser')
    await nextLayoutFrame()
    assert.equal(await overlapsBrowser(menu), false, 'The fixture menu is outside the actual browser viewport')
    assert.deepEqual(browserLayout, layoutBeforeMenu, 'Opening the menu keeps the native view visible at the same bounds')
    assert.equal(browserOverlay, false, 'The non-overlapping menu does not set a browser overlay')
    assert.ok(browserLayouts.slice(layoutsBeforeMenu).every(layout => layout?.visible), 'The native view never detaches while the menu is open')
    assert.ok(browserOverlays.slice(overlaysBeforeMenu).every(visible => visible === false), 'The menu never activates the browser overlay')
    assert.equal(browserOverlayCaptures.length, capturesBeforeMenu, 'The non-overlapping menu never requests a capture')

    await toggleBrowser()
    await until(async () => !(await visible(panel)) && browserLayout === null && await visible(selectors.composer),
      'selecting conversation browser from the open menu collapses the panel')
    await open()
    await checkBrowserBounds('reopened from more conversation actions')
    const checkComposerMenus = async () => {
      await checkChatMenu('attachment menu', '.composer-plus-btn', '.composer-plus-popover', pressEscape)
      await checkChatMenu('approval mode', 'button[aria-label^="操作批准模式"]', '.approval-popover-card', pressEscape)
      await checkChatMenu('reasoning menu', selectors.model, '.model-reasoning-popover', pressEscape, async () => {
        await click('.intensity-model-link')
        await until(() => visible('.model-reasoning-popover [role="listbox"]'), 'model list opens')
        await nextLayoutFrame()
        assert.equal(await overlapsBrowser('.model-reasoning-popover'), false)
        await pressEscape()
        await until(() => visible('.intensity-model-link'), 'Escape returns to reasoning intensity')
      })
    }
    await checkComposerMenus()
    const edgeMenu = '#fixture-edge-menu'
    const nestedModal = '#fixture-nested-modal'
    const layoutBeforeNested = browserLayout
    const capturesBeforeNested = browserOverlayCaptures.length
    const addSyntheticOverlay = (selector, kind, topOffset) => evaluate((viewport, id, type, offset) => {
      const { left, top } = document.querySelector(viewport).getBoundingClientRect()
      const surface = document.createElement('div')
      surface.id = id
      surface.dataset.appOverlay = type
      surface.setAttribute('role', type === 'modal' ? 'dialog' : 'menu')
      Object.assign(surface.style, {
        position: 'fixed', left: `${left + 20}px`, top: `${top + offset}px`,
        width: '100px', height: '36px', zIndex: '9999', background: 'white',
      })
      document.body.append(surface)
    }, `${panel} .browser-viewport`, selector.slice(1), kind, topOffset)
    const removeSyntheticOverlay = selector => evaluate(s => document.querySelector(s).remove(), selector)

    await addSyntheticOverlay(edgeMenu, 'floating', 20)
    assert.ok(await overlapsBrowser(edgeMenu), 'The floating menu intersects the browser viewport')
    await waitForFrame(edgeMenu, 'Overlapping menu')
    assertCapture(capturesBeforeNested, second, layoutBeforeNested, 'Overlapping menu')
    const layoutsWhileNested = browserLayouts.length
    const overlaysWhileNested = browserOverlays.length
    await addSyntheticOverlay(nestedModal, 'modal', 30)
    await nextLayoutFrame()
    assert.ok(await overlapsBrowser(nestedModal) && await visible(edgeMenu), 'Both overlay surfaces are present over the browser')
    assert.ok(nativeHidden() && await popupShowsFrame(nestedModal), 'The nested modal retains the decoded menu frame')
    await removeSyntheticOverlay(edgeMenu)
    await nextLayoutFrame()
    assert.ok(nativeHidden() && await popupShowsFrame(nestedModal), 'Closing the menu retains its decoded frame beneath the modal')
    assert.ok(browserLayouts.slice(layoutsWhileNested).every(layout => layout?.visible === false) &&
      browserOverlays.slice(overlaysWhileNested).every(Boolean), 'The native view stays hidden while any overlay remains')
    await removeSyntheticOverlay(nestedModal)
    await waitForNative(nestedModal, layoutBeforeNested, 'Closing the final overlay')
    assert.equal(browserOverlayCaptures.length, capturesBeforeNested + 1, 'Nested overlays share a single capture')
    assert.ok(await visible(tab(first)), 'Reopening retains the first tab')
    assert.ok(await visible(`${tab(second)}[aria-selected="true"]`), 'Reopening retains the selected second tab')
    assert.ok(await addressIs(second.url), 'Reopening retains the selected page URL')
    assert.equal(browserCommands.length, commandsBeforeMenu, 'Toggling the panel leaves the original tabs open')

    await click(add)
    await until(async () => browserState.activeTabId === newBrowserTab.id && await visible(`${tab(newBrowserTab)}[aria-selected="true"]`), 'new tab is selected')
    await until(() => addressIs('') && browserLayout?.visible === false, 'blank tab hides the native view')
    assert.ok(await visible(`${tab(newBrowserTab)} .browser-tab-fallback-icon`))
    assert.equal(await visible(`${tab(newBrowserTab)} .browser-tab-favicon`), false)
    assert.equal(await visible(aiIcon(newBrowserTab)), false)
    assert.equal(await evaluate(s => document.querySelector(s).disabled, external), true)
    await click(address)
    await cdp('Input.insertText', { text: 'browser-fixture.invalid/new' })
    // Chromium's implicit form submission uses the character event for Enter.
    await cdp('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' })
    await cdp('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 })
    await until(() => addressIs(`${browserOrigin}/new`), 'enter submits the new address')
    assert.deepEqual(browserCommands.at(-1)?.command, { action: 'navigate', url: `${browserOrigin}/new` })
    await click(close(newBrowserTab))
    await until(() => addressIs(first.url), 'closing new tab returns to the original page')
    assert.ok(await visible(panel) && await visible(tab(first)), 'Closing a non-final tab keeps the browser open')

    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'no-preference' },
    ] })
    await checkBrowserBounds('before opening unified search')
    const layoutBeforeSearch = browserLayout
    const capturesBeforeSearch = browserOverlayCaptures.length
    const commandsBeforeSearch = browserCommands.length

    await click(selectors.search)
    await until(() => focusIs(selectors.searchInput), 'unified search opens above the conversation browser')
    await until(() => browserOverlay && browserLayout?.visible === false, 'search hides the native view')
    await until(() => popupShowsFrame(selectors.searchDialog), 'search displays the decoded browser overlay frame')
    assert.deepEqual(browserOverlayCaptures[capturesBeforeSearch], {
      scope: browserScope, tabId: first.id, layout: layoutBeforeSearch, overlay: false,
    }, 'Search requests the selected tab frame while the original native view is still visible')
    await until(() => evaluate(s => !document.querySelector(s)?.classList.contains('workspace-search-enter-active'), selectors.searchDialog),
      'search entrance animation finishes')
    await pressEscape()
    assert.ok(await popupShowsFrame(`${selectors.searchDialog}.workspace-search-leave-active`),
      'Search retains the decoded browser frame during its exit animation')
    assert.ok(browserOverlay && browserLayout?.visible === false, 'search keeps the native view hidden during its exit')
    await until(async () => !browserOverlay && browserLayout?.visible && await evaluate((dialog, frame) =>
      !document.querySelector(dialog) && !document.querySelector(frame), selectors.searchDialog, overlayFrame),
      'search removes the overlay frame and restores the native view after the exit animation')
    assert.deepEqual(browserLayout, layoutBeforeSearch, 'Search restores the original native view bounds')
    assert.ok(await visible(`${tab(first)}[aria-selected="true"]`) && await addressIs(first.url),
      'Search restores the original browser tab and URL')
    assert.equal(browserOverlayCaptures.length, capturesBeforeSearch + 1, 'Search retains a single captured frame')
    assert.equal(browserCommands.length, commandsBeforeSearch, 'Search restores the browser without reloading it')
    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'reduce' },
    ] })
    await pressKey('f', 'KeyF', 70, 2)
    await until(() => focusIs(selectors.searchInput), 'conversation search opens from Ctrl+F')
    await waitForFrame(selectors.searchDialog, 'Conversation search')
    assertCapture(capturesBeforeSearch + 1, first, layoutBeforeSearch, 'Conversation search')
    await pressEscape()
    await waitForNative(selectors.searchDialog, layoutBeforeSearch, 'Conversation search dismissal')
    assert.equal(browserOverlayCaptures.length, capturesBeforeSearch + 2, 'Each search opening captures exactly once')

    const taskDialog = '.task-settings-dialog'
    const taskTitle = `${taskDialog} input[aria-label="任务标题"]`
    const checkTaskDialog = async (label, renameOnly, openDialog) => {
      const originalLayout = browserLayout
      const captureIndex = browserOverlayCaptures.length
      await openDialog()
      await waitForFrame(taskDialog, label)
      if (renameOnly) await until(() => focusIs(taskTitle), `${label} focuses the task title`)
      assert.ok(await findText(`${taskDialog} h2`, label), `${label} opens the shared task dialog`)
      assert.equal(await visible(`${taskDialog}.rename-only`), renameOnly)
      assertCapture(captureIndex, first, originalLayout, label)
      assert.equal(await findText(`${taskDialog} summary`, '命令会话与子任务'), false)
      if (!renameOnly) {
        const confirmation = '.confirmation-dialog'
        const worktreeRequests = () => requests.filter(({ method }) => method === 'worktree.create')
        await click(`${taskDialog} button`, '创建隔离工作目录')
        await waitForFrame(confirmation, 'Worktree creation confirmation')
        assert.ok(await findText(`${confirmation} h2`, '确认创建隔离工作目录'))
        assert.equal(worktreeRequests().length, 0, 'Opening confirmation does not create a worktree')
        await click(`${confirmation} button`, '取消')
        await until(async () => !await visible(confirmation), 'Cancelling dismisses worktree confirmation')
        assert.equal(worktreeRequests().length, 0, 'Cancelling does not create a worktree')
        assert.ok(nativeHidden() && await popupShowsFrame(taskDialog), 'Task settings keeps the frame after cancellation')
        await click(`${taskDialog} button`, '创建隔离工作目录')
        await until(() => visible(confirmation), 'Worktree confirmation opens again')
        await click(`${confirmation} button`, '确认创建')
        await until(() => worktreeRequests().length === 1, 'Confirming creates the worktree once')
        await until(() => findText(`${taskDialog} small`, '正在使用独立工作目录'), 'Task settings shows the new worktree')
        assert.ok(nativeHidden() && await popupShowsFrame(taskDialog), 'Task settings keeps the frame after creation')
      }
      await click(`${taskDialog} button[aria-label="关闭"]`)
      await waitForNative(taskDialog, originalLayout, `${label} dismissal`)
      assert.equal(browserOverlayCaptures.length, captureIndex + 1, `${label} captures exactly once`)
    }
    const openTaskSettings = async () => {
      await click(more)
      await until(menuReady, 'more actions is ready for task settings')
      await click(browserMenuItem, '任务设置')
    }
    await checkTaskDialog('任务设置', false, openTaskSettings)
    await checkTaskDialog('重命名任务', true, async () => {
      const { x, y } = await controlPoint('.thread-row[aria-current="page"]', undefined, true)
      for (const type of ['mousePressed', 'mouseReleased']) {
        await cdp('Input.dispatchMouseEvent', { type, x, y, button: 'right', clickCount: 1 })
      }
      const item = '.context-menu [role="menuitem"]'
      await until(() => evaluate(s => [...document.querySelectorAll(s)].some(el =>
        el.checkVisibility({ visibilityProperty: true }) && el.textContent.trim() === '重命名…'), item), 'task context menu is positioned')
      await click(item, '重命名…')
    })

    const layoutBeforeFallback = browserLayout
    const capturesBeforeFallback = browserOverlayCaptures.length
    failBrowserOverlayCapture = true
    try {
      await openTaskSettings()
      await until(async () => nativeHidden() && await evaluate((fallback, frame) => {
        const node = document.querySelector(fallback)
        return Boolean(node?.clientWidth && node.clientHeight &&
          node.checkVisibility({ opacityProperty: true, visibilityProperty: true }) && !document.querySelector(frame))
      }, overlayFallback, overlayFrame), 'failed capture displays a visible fallback instead of a blank viewport')
      await until(() => visible(taskDialog), 'task settings remains usable after capture fails')
      assertCapture(capturesBeforeFallback, first, layoutBeforeFallback, 'Failed capture')
      await click(`${taskDialog} button[aria-label="关闭"]`)
      await waitForNative(taskDialog, layoutBeforeFallback, 'Fallback dismissal')
      assert.equal(browserOverlayCaptures.length, capturesBeforeFallback + 1, 'Failed capture is not retried during the overlay')
    } finally {
      failBrowserOverlayCapture = false
    }

    const approval = '.browser-approval-dialog'
    const layoutBeforeApproval = browserLayout
    const layoutsBeforeApproval = browserLayouts.length
    const overlaysBeforeApproval = browserOverlays.length
    const capturesBeforeApproval = browserOverlayCaptures.length
    const approvalSource = await evaluate(() => {
      const canvas = document.createElement('canvas')
      canvas.width = canvas.height = 1
      const ctx = canvas.getContext('2d')
      ctx.fillStyle = '#216d55'
      ctx.fillRect(0, 0, 1, 1)
      return canvas.toDataURL()
    })
    const approvalBase = { scope: browserScope, sessionId: saved.id, origin: browserOrigin }
    // Real main has already hidden the view by the time it emits the approval request.
    browserApprovalPreHidden = true
    try {
      contents.send('browser:approval-request', {
        ...approvalBase, id: 'fixture-browser-approval', kind: 'permission', url: first.url, permission: 'notifications',
        overlayPreview: { scope: browserScope, tabId: first.id, url: first.url, source: approvalSource },
      })
      await waitForFrame(approval, 'Pre-hidden permission approval', approvalSource)
      contents.send('browser:approval-request', {
        ...approvalBase, id: 'fixture-browser-download', kind: 'download',
        url: `${browserOrigin}/report.txt`, filename: 'report.txt',
      })
      await until(() => visible(`${approval} .browser-approval-queue`), 'download queues behind the permission request')
      await click(`${approval} button`, '拒绝')
      await until(() => findText(`${approval} h2`, '会话浏览器请求下载文件'), 'queued download becomes the active approval')
      await waitForFrame(approval, 'Queued download approval', approvalSource)
      assert.ok(browserLayouts.slice(layoutsBeforeApproval).every(layout => layout?.visible === false) &&
        browserOverlays.slice(overlaysBeforeApproval).every(Boolean), 'Approval handoff never restores the native view')
      await click(`${approval} button`, '拒绝')
      await waitForNative(approval, layoutBeforeApproval, 'Final approval dismissal')
      assert.deepEqual(browserDecisions, [
        { id: 'fixture-browser-approval', approved: false },
        { id: 'fixture-browser-download', approved: false },
      ])
      assert.equal(browserOverlayCaptures.length, capturesBeforeApproval, 'The approval queue reuses the supplied frame without renderer capture')
    } finally {
      browserApprovalPreHidden = false
    }

    await movePointer(collapse)
    const fineHover = await evaluate(() => matchMedia('(hover: hover) and (pointer: fine)').matches)
    assert.equal(await closeVisible(first), true, 'The selected tab always shows its close button')
    assert.equal(await closeVisible(second), !fineHover, 'An idle inactive tab tucks away its close button on desktop')
    await movePointer(tab(second))
    await until(() => closeVisible(second), 'hover reveals the inactive tab close button')
    await captionClear(close(second))
    await screenshot('23-wide-browser-tab-close-hover')
    await movePointer(collapse)
    await evaluate(s => document.querySelector(s).focus(), tab(second))
    await pressKey('Tab', 'Tab', 9)
    await until(async () => await focusIs(close(second)) && await closeVisible(second), 'keyboard reaches the inactive tab close button')
    await click(close(second))
    await until(async () => !(await visible(tab(second))), 'close removes only the targeted browser tab')
    assert.deepEqual(browserCommands.at(-1)?.command, { action: 'close', tab_id: second.id })
    assert.ok(await visible(tab(first)))

    const tabMenu = '.context-menu[aria-label="标签页菜单"]'
    const openTabMenu = async item => {
      const point = await controlPoint(tab(item), undefined, true)
      await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', x: point.x, y: point.y, button: 'right', clickCount: 1 })
      await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', x: point.x, y: point.y, button: 'right', clickCount: 1 })
      await until(() => visible(tabMenu), 'browser tab context menu opens')
      return evaluate(async s => {
        const menu = document.querySelector(s)
        if (!menu) return []
        const rect = menu.getBoundingClientRect()
        const entries = [...document.querySelectorAll(s + ' [role="menuitem"]')]
        return { entries: entries.map(node => ({ label: node.textContent.trim(), disabled: node.disabled })), inside: rect.left >= 0 && rect.top >= 0 && rect.right <= innerWidth && rect.bottom <= innerHeight }
      }, tabMenu)
    }
    publish({ tabs: [first, second], activeTabId: first.id })
    await until(() => visible(tab(second)), 'restored browser tabs for context menu checks')
    const menuOnFirst = await openTabMenu(first)
    assert.deepEqual(menuOnFirst.entries, [
      { label: '关闭', disabled: false },
      { label: '关闭所有标签页', disabled: false },
      { label: '关闭其他所有标签页', disabled: false },
    ], 'browser tab context menu lists close, close all and close others')
    assert.equal(menuOnFirst.inside, true, 'browser tab context menu fits the viewport')
    await screenshot('23a-browser-tab-context-menu')
    await pressEscape()
    await until(async () => !(await visible(tabMenu)), 'Escape closes the browser tab context menu')
    const closeAllMenu = await openTabMenu(second)
    assert.deepEqual(closeAllMenu.entries.map(entry => entry.label), ['关闭', '关闭所有标签页', '关闭其他所有标签页'])
    await click(`${tabMenu} [role="menuitem"]`, '关闭其他所有标签页')
    await until(async () => !(await visible(tab(first))), 'close others closes the other browser tabs')
    assert.deepEqual(browserCommands.at(-1)?.command, { action: 'close_others', tab_id: second.id })
    assert.ok(await visible(tab(second)))
    publish({ tabs: [first, second], activeTabId: first.id })
    await until(() => visible(tab(second)), 'restored browser tabs for close-all menu check')
    const closeAll = await openTabMenu(first)
    assert.equal(closeAll.entries[1]?.disabled, false)
    await click(`${tabMenu} [role="menuitem"]`, '关闭所有标签页')
    await until(async () => !(await visible(panel)), 'close all tabs closes the browser panel')
    assert.deepEqual(browserCommands.at(-1)?.command, { action: 'close_all' })
    publish({ tabs: [first], activeTabId: first.id })
    await open()
    await checkBrowserBounds('split browser after tab menu checks')

    const splitWidth = (await checkBrowserBounds('before dragging')).dock.width
    const layoutsBeforeDrag = browserLayouts.length
    const { x, y } = await controlPoint(separator, undefined, true)
    await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 })
    await until(() => visible(`${panel}.is-resizing`), 'the browser divider captures the pointer')
    for (const offset of [-24, 24, 56]) {
      await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: x + offset, y, button: 'left', buttons: 1 })
      await checkBrowserBounds(`while dragging (${offset}px)`, { width: splitWidth - offset })
    }
    await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', x: x + 56, y, button: 'left', clickCount: 1 })
    const draggedWidth = splitWidth - 56
    await checkBrowserBounds('after dragging', { width: draggedWidth })
    assert.ok(browserLayouts.slice(layoutsBeforeDrag).every(layout => layout?.visible),
      'Resizing keeps the browser view visible from pointer down through release')

    await evaluate(() => window.dispatchEvent(new CustomEvent('seekclaw:image-preview-open', {
      detail: {
        src: 'data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSI2NDAiIGhlaWdodD0iNDAwIiB2aWV3Qm94PSIwIDAgNjQwIDQwMCI+PHJlY3Qgd2lkdGg9IjY0MCIgaGVpZ2h0PSI0MDAiIGZpbGw9IiNlOGYwZmIiLz48Y2lyY2xlIGN4PSIzMjAiIGN5PSIyMDAiIHI9Ijk2IiBmaWxsPSIjM2I4MmY2Ii8+PC9zdmc+',
        name: '图片预览',
      },
    })))
    await until(async () => await visible('.image-preview-panel') && !(await visible(panel)) && browserLayout === null &&
      !await evaluate(() => document.querySelector('.image-preview-panel')?.classList.contains('side-panel-enter-active')),
    'image preview finishes entering, suspends the browser and clears native bounds')
    const imageScale = '.image-preview-panel .workspace-image-scale'
    const imageViewport = '.image-preview-panel .workspace-image-viewport'
    const readScale = () => evaluate(s => Number.parseInt(document.querySelector(s)?.textContent ?? '', 10), imageScale)
    await until(async () => Number.isFinite(await readScale()), 'image preview loads at fit scale')
    const initialScale = await readScale()
    const imagePoint = await controlPoint(imageViewport, undefined, false)
    await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', ...imagePoint })
    await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', ...imagePoint, deltaX: 0, deltaY: -120 })
    await until(async () => await readScale() > initialScale &&
      await evaluate(s => document.querySelector(s).scrollLeft > 0, imageViewport),
    'mouse wheel zooms and anchors the image in')
    const zoomedScale = await readScale()
    const panBefore = await evaluate(s => document.querySelector(s).scrollLeft, imageViewport)
    await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', ...imagePoint, button: 'left', clickCount: 1 })
    await cdp('Input.dispatchMouseEvent', {
      type: 'mouseMoved', x: imagePoint.x - 48, y: imagePoint.y, button: 'left', buttons: 1
    })
    await until(() => evaluate(s => document.querySelector(s).classList.contains('is-dragging'), imageViewport),
      'zoomed image enters drag-pan mode')
    const panAfter = await evaluate(s => document.querySelector(s).scrollLeft, imageViewport)
    assert.ok(panAfter > panBefore + 20, 'dragging pans the zoomed image horizontally')
    await cdp('Input.dispatchMouseEvent', {
      type: 'mouseReleased', x: imagePoint.x - 48, y: imagePoint.y, button: 'left', clickCount: 1
    })
    await until(() => evaluate(s => !document.querySelector(s).classList.contains('is-dragging'), imageViewport),
      'releasing the mouse ends drag-pan mode')
    await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', ...imagePoint, deltaX: 0, deltaY: 120 })
    await until(async () => await readScale() < zoomedScale, 'mouse wheel zooms the image out')
    await click('.image-preview-panel .workspace-side-panel-dismiss')
    await until(() => visible(panel), 'browser resumes after closing image preview')
    await checkBrowserBounds('after image preview', { width: draggedWidth })

    await click(selectors.composer)
    await cdp('Input.insertText', { text: '浏览器预览中的草稿' })
    const draft = await evaluate(s => document.querySelector(s).value, selectors.composer)
    await checkBrowserTransition('expanded browser', expand, { expanded: true })
    assert.ok(await visible(selectors.sidebar), 'Expanded preview keeps the task sidebar')
    assert.equal(await visible(separator), false)
    await screenshot('26-wide-conversation-browser-expanded')

    const appMenu = '[role="menu"][aria-label="应用菜单"]'
    const fileItem = `${appMenu} [role="menuitem"][aria-haspopup="menu"]`
    const fileSubmenu = '[role="menu"][aria-label="文件"]'
    const layoutBeforeAppMenu = browserLayout
    const capturesBeforeAppMenu = browserOverlayCaptures.length
    const commandsBeforeAppMenu = browserCommands.length
    await captionClear(selectors.appMenu, true)
    await click(selectors.appMenu)
    await until(() => focusIs(fileItem, '文件'), 'hamburger opens the application menu and focuses 文件')
    await nextLayoutFrame()
    assert.ok(await overlapsBrowser(appMenu), 'The application menu overlaps the expanded browser viewport')
    await until(async () => browserOverlay && browserLayout?.visible === false && await popupShowsFrame(appMenu),
      'the application menu displays the decoded browser frame in place of the native view')
    assert.deepEqual(browserOverlayCaptures[capturesBeforeAppMenu], {
      scope: browserScope, tabId: first.id, layout: layoutBeforeAppMenu, overlay: false,
    }, 'The application menu captures the selected tab while the original native view is still visible')

    await pressKey('ArrowRight', 'ArrowRight', 39)
    await until(() => focusIs(`${fileSubmenu} [role="menuitem"]`), 'ArrowRight opens and enters the 文件 submenu')
    await nextLayoutFrame()
    assert.ok(browserOverlay && browserLayout?.visible === false && await popupShowsFrame(fileSubmenu),
      'The 文件 submenu keeps the first decoded frame visible')
    assert.equal(browserOverlayCaptures.length, capturesBeforeAppMenu + 1, 'Opening 文件 does not capture another frame')

    await pressEscape()
    await until(async () => !(await visible(fileSubmenu)) && await focusIs(fileItem, '文件'), 'Escape closes the 文件 submenu')
    await pressEscape()
    await until(async () => !browserOverlay && browserLayout?.visible && await evaluate((popup, frame) =>
      !document.querySelector(popup) && !document.querySelector(frame), appMenu, overlayFrame),
      'dismissing the application menu removes the frame and restores the native view')
    assert.deepEqual(browserLayout, layoutBeforeAppMenu, 'The application menu restores the original native view layout')
    assert.ok(await visible(`${tab(first)}[aria-selected="true"]`) && await addressIs(first.url),
      'The application menu preserves the selected browser tab and URL')
    assert.equal(browserOverlayCaptures.length, capturesBeforeAppMenu + 1, 'The application menu uses one capture through dismissal')
    assert.equal(browserCommands.length, commandsBeforeAppMenu, 'The application menu sends no browser commands')

    await checkBrowserTransition('restored browser split', restore, { width: draggedWidth })
    assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), draft)
    await click(selectors.composer)
    await pressKey('a', 'KeyA', 65, process.platform === 'darwin' ? 4 : 2)
    await pressKey('Backspace', 'Backspace', 8)

    const overflowTabs = [first, ...Array.from({ length: 5 }, (_, i) => ({
      ...first, id: `overflow-tab-${i}`, title: `验收长标签页 ${i + 1}`, agentControlled: false,
    }))]
    publish({ tabs: overflowTabs, activeTabId: overflowTabs.at(-1).id })
    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'no-preference' },
    ] })
    await until(() => evaluate(() => matchMedia('(prefers-reduced-motion: no-preference)').matches), 'browser motion preference applies')
    window.setContentSize(760, 680)
    await until(() => evaluate(() => innerWidth <= 760), 'narrow browser window')
    await until(async () => !(await visible(selectors.sidebar)), 'narrow split auto-collapses the sidebar')
    const narrowWidth = (await checkBrowserBounds('narrow browser split')).dock.width
    await evaluate(() => {
      const shell = document.querySelector('.app-body')
      const onTransition = event => {
        if (event.target !== shell || event.propertyName !== 'grid-template-columns') return
        window.fixtureBrowserSidebarAnimated = true
        shell.removeEventListener('transitionrun', onTransition)
      }
      shell.addEventListener('transitionrun', onTransition)
    })
    await checkBrowserTransition('narrow browser expands with sidebar motion', expand, { expanded: true })
    assert.ok(await visible(selectors.sidebar), 'Expanding the narrow browser restores the sidebar')
    assert.ok(await evaluate(() => window.fixtureBrowserSidebarAnimated), 'The sidebar still animates open')
    await checkBrowserTransition('narrow browser restores with sidebar motion', restore, { width: narrowWidth })
    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'reduce' },
    ] })
    await until(() => evaluate((s, selected) => {
      const strip = document.querySelector(s)
      const last = document.querySelector(selected).parentElement
      return strip.scrollLeft > 0 && last.getBoundingClientRect().right <= strip.getBoundingClientRect().right + 1
    }, strip, tab(overflowTabs.at(-1))), 'selected tab scrolls into the visible strip')
    assert.equal(await evaluate(s => document.querySelector(s).disabled, add), true, 'six-tab limit remains enforced')
    const scrollBefore = await evaluate(s => document.querySelector(s).scrollLeft, strip)
    await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', ...await controlPoint(strip, undefined, false), deltaX: 0, deltaY: -200 })
    await until(() => evaluate((s, before) => document.querySelector(s).scrollLeft < before, strip, scrollBefore), 'wheel scrolls only the tab strip')
    await layout('narrow browser', [add, expand, collapse, address, external, selectors.composer])
    await screenshot('27-narrow-conversation-browser')
    await checkComposerMenus()

    const contextTrigger = '.composer-region .context-window-trigger'
    const contextPopover = '[role="dialog"][aria-label="上下文用量"]'
    const layoutsBeforeContext = browserLayouts.length
    const overlaysBeforeContext = browserOverlays.length
    const checkContextBesideBrowser = async label => {
      const { chat, dock, popover } = await evaluate((dialog, browser) => {
        const rect = selector => document.querySelector(selector)?.getBoundingClientRect().toJSON()
        return { chat: rect('.workspace-main'), dock: rect(browser), popover: rect(dialog) }
      }, contextPopover, panel)
      assert.ok(popover?.width && popover.height && chat.width < 464, `${label}: the popover opens in a narrow chat column`)
      assert.deepEqual({
        withinChat: popover.left >= chat.left - 1 && popover.right <= Math.min(chat.right + 1, dock.left),
        browserOverlay,
        browserVisible: browserLayout?.visible,
      }, { withinChat: true, browserOverlay: false, browserVisible: true },
      `${label}: context popover stays within chat and keeps the browser visible (chat ${chat.left}–${chat.right}, popover ${popover.left}–${popover.right})`)
    }
    await click(contextTrigger)
    await until(() => focusIs(contextPopover), 'context ring opens beside the narrow browser')
    await nextLayoutFrame()
    await checkContextBesideBrowser('opening context usage')
    await screenshot('27a-narrow-context-usage-and-browser')

    // Resize the window with the popover open so the dock and chat reflow without clicking outside it.
    window.setContentSize(800, 680)
    await until(() => evaluate(() => innerWidth === 800), 'resize the narrow split with context usage open')
    const resized = await checkBrowserBounds('resized split with context usage open')
    assert.notEqual(resized.dock.width, narrowWidth, 'The window resize adjusts the split width')
    await checkContextBesideBrowser('resizing with context usage open')
    await pressEscape()
    await until(async () => !(await visible(contextPopover)) && await focusIs(contextTrigger), 'context usage closes')
    await nextLayoutFrame()
    assert.ok(browserLayout?.visible && !browserOverlay, 'Closing context usage leaves the browser visible')
    assert.ok(browserLayouts.slice(layoutsBeforeContext).every(layout => layout?.visible),
      'The native view stays visible while opening, resizing and closing context usage')
    assert.ok(browserOverlays.slice(overlaysBeforeContext).every(visible => !visible),
      'Context usage never activates the browser overlay')
    console.log('PASS: context usage stays inside the narrow chat and keeps the native browser visible')
    publish({ tabs: [{ ...first, agentControlled: false }], activeTabId: first.id })
    window.setContentSize(1360, 880)
    await until(() => visible(selectors.sidebar), 'wide window restores sidebar')
    await checkBrowserBounds('wide browser after resize', { width: draggedWidth })

    const commandCount = browserCommands.length
    await click(expand)
    await click(collapse)
    await until(async () => !(await visible(panel)) && browserLayout === null && await visible(selectors.composer),
      'collapsing expanded browser restores chat and detaches the view')
    await open()
    assert.ok(await visible(tab(first)), 'Collapsing leaves the tab open')
    await checkBrowserBounds('reopened in the split', { width: draggedWidth })
    await click('.thread-row', other.title)
    await until(async () => await findText('.conversation-title strong', other.title) &&
      !(await visible(panel)) && browserLayout === null, 'changing conversation detaches the old browser')
    await click('.thread-row', sessionTitle)
    await until(async () => await findText('.conversation-title strong', sessionTitle) &&
      await findText('.conversation-content h3', reply), 'original chat is ready after switching back')
    assert.equal(browserCommands.length, commandCount, 'Collapse and switching conversations do not close tabs')

    const checkBrowserCollapsed = label => until(async () => !(await visible(collapse)) &&
      browserLayout === null && await visible(selectors.composer), label)
    await checkBrowserBounds('before closing the last tab in split mode', { width: draggedWidth })
    await click(close(first))
    await checkBrowserCollapsed('closing the last tab in split mode restores the conversation')
    assert.equal(browserState.tabs.length, 0)

    await open()
    assert.ok(await visible(`${panel} .browser-empty`), 'Manually opening with zero tabs shows the empty browser')
    assert.ok(await visible(address) && await visible(add), 'The empty browser offers navigation and new tabs')
    await click(add)
    await until(() => visible(tab(newBrowserTab)), 'a new tab opens from the empty browser')
    await click(address)
    await cdp('Input.insertText', { text: 'browser-fixture.invalid/reopened' })
    await cdp('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' })
    await cdp('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 })
    await until(() => addressIs(`${browserOrigin}/reopened`), 'the reopened browser navigates to a new URL')
    await checkBrowserTransition('before closing the last tab in expanded mode', expand, { expanded: true })
    await click(close(newBrowserTab))
    await checkBrowserCollapsed('closing the last tab in expanded mode restores the conversation')
    assert.equal(browserState.tabs.length, 0)

    await open()
    publish({ tabs: [first], activeTabId: first.id, tabCount: 2 })
    await checkBrowserBounds('before changing conversation with a live tab', { width: draggedWidth })
    await click('.thread-row', other.title)
    await until(async () => await findText('.conversation-title strong', other.title) && browserLayout === null,
      'the other conversation is active when the old tab closes')
    publish({ tabs: [], activeTabId: undefined, tabCount: 1 })
    await click('.thread-row', sessionTitle)
    await until(() => findText('.conversation-title strong', sessionTitle), 'returning to the original conversation')
    await checkBrowserCollapsed('the background session remembers the panel closed despite an independent window tab')
    assert.deepEqual(windowCloseRequests, [], 'Browser controls leave the window open')
    console.log('PASS: browser chrome, navigation, native bounds, approvals, resize, session isolation and last-tab collapse')
  }

  async function modelSelectionScenario() {
    const persistedDefault = proModel
    const startedModel = fastModel
    const openDraft = async () => {
      await startNewTask()
      await until(() => visible('.empty-state h1'), 'new model draft opens')
      await until(() => focusIs(selectors.composer), 'new model draft focuses composer')
    }
    const selectModel = async (ref, key) => {
      await click(selectors.model)
      await openModelList()
      const label = modelName(ref)
      const optionIndex = await evaluate((s, name) => [...document.querySelectorAll(s)]
        .findIndex(el => el.textContent.trim() === name), pickerOption, label)
      assert.ok(optionIndex >= 0, 'Model list includes ' + ref)
      await pressKey('Home', 'Home', 36)
      for (let index = 0; index < optionIndex; index++) await pressKey('ArrowDown', 'ArrowDown', 40)
      await until(() => focusIs(pickerOption, label), 'keyboard reaches ' + ref)

      let releaseWrite
      const ready = new Promise(resolve => { releaseWrite = resolve })
      pendingModelWrite = { model: ref, ready }
      try {
        if (key === 'Enter') await pressKey('Enter', 'Enter', 13)
        else await pressKey(' ', 'Space', 32)
        await until(() => evaluate(s => document.querySelector(s)?.getAttribute('aria-busy') === 'true', selectors.modelDialog),
          'the open picker marks the pending daemon model write as busy')
        assert.ok(await evaluate(s => document.querySelector(s)?.disabled, selectors.range),
          'reasoning updates stay disabled while a model change is pending')
      } finally {
        pendingModelWrite = undefined
        releaseWrite()
      }
      await until(() => evaluate((s, name) => document.querySelector(s)?.textContent.includes(name),
        selectors.modelHeader, label), 'selection returns to the main panel with ' + ref)
      await until(() => focusIs(selectors.modelHeader), 'model header regains focus after saving ' + ref)
      await until(() => findText(selectors.model, '选择推理强度'), 'main panel shows the trigger prompt after saving ' + ref)
      await closeModelByKeyboard('selecting ' + ref)
      await until(() => showsModel(ref), 'composer summary shows ' + ref)
    }
    const mutations = from => requests.slice(from).filter(({ method }) =>
      ['model.switch', 'session.new', 'session.update', 'chat'].includes(method))
    const openSavedChat = async title => {
      await click('.thread-row', title)
      await until(() => findText('.thread-row[aria-current="page"]', title), 'active session is ' + title)
    }

    window.setContentSize(1360, 880)
    await until(() => evaluate(() => innerWidth >= 1200), 'wide model test viewport')
    if (!await visible(selectors.sidebar)) {
      await click(selectors.restore)
      await until(() => visible(selectors.sidebar), 'sidebar opens for model sessions')
    }
    await openSavedChat(sessionTitle)
    await until(() => findText('.conversation-content h3', reply), 'saved session transcript is ready')
    await openDraft()
    const draftAStart = requests.length
    await selectModel(persistedDefault, 'Space')
    assert.deepEqual(mutations(draftAStart), [{ method: 'model.switch', params: { model: persistedDefault } }],
      'Changing model on draft A only persists the global default')
    assert.equal(configuredDefault, persistedDefault)
    const preferenceWrites = requests.length
    await click(selectors.model)
    await until(() => visible(selectors.range), 'draft has the range for the selected model')
    await click(selectors.modelReset)
    await until(async () => (await rangeState())?.value === 1, 'draft reset reads the Pro catalog’s middle stop')
    await until(() => findText(selectors.modelLevel, '极高'), 'Pro catalog default uses the X-High label')
    await focusRange()
    await pressKey('End', 'End', 35)
    await until(async () => (await rangeState())?.value === 2, 'draft explicitly selects Ultra')
    await closeModelByKeyboard('draft reasoning preference')
    await until(async () => /Ultra/.test(await modelSummary()), 'closed draft pill shows explicit Ultra')
    assert.deepEqual(mutations(preferenceWrites), [{ method: 'model.switch', params: { model: proModel, reasoningLevel: 'ultra' } }],
      'An unsent draft persists its per-model preference through the daemon')

    // New Task reuses an active empty draft. Leave A before creating B.
    await openSavedChat(sessionTitle)
    await until(() => findText('.conversation-content h3', reply), 'saved session reloads before draft B')
    await openDraft()
    await until(() => showsModel(persistedDefault), 'independent draft B inherits the persisted default')
    assert.match(await modelSummary(), /Ultra/, 'A new draft inherits the explicit preference for the same model')
    assert.deepEqual(mutations(draftAStart).map(({ method }) => method), ['model.switch', 'model.switch'],
      'Opening another draft does not write a preference')

    const draftBStart = requests.length
    const firstPrompt = '请验证新任务绑定的模型。'
    await cdp('Input.insertText', { text: firstPrompt })
    await until(() => evaluate(s => !document.querySelector(s).disabled, selectors.send), 'first prompt is ready to send')
    await click(selectors.send)
    await until(() => findText('.conversation-content p', modelReply), 'first turn renders fixture reply')
    await until(() => requests.slice(draftBStart).some(({ method, params }) => method === 'session.get' && params.id === modelSessionId),
      'first turn reloads the saved session')
    const firstTurn = mutations(draftBStart)
    assert.deepEqual(firstTurn.map(({ method }) => method), ['session.new', 'chat'])
    assert.equal(firstTurn[0].params.modelRef, persistedDefault, 'First send explicitly binds the inherited model')
    assert.equal(firstTurn[0].params.reasoningLevel, 'ultra', 'First send binds the inherited explicit reasoning preference')
    assert.equal(firstTurn[1].params.sessionId, modelSessionId)
    assert.equal(firstTurn[1].params.message, firstPrompt)
    assert.equal(sessions.get(modelSessionId).header.modelRef, persistedDefault)

    const startedSession = requests.length
    await selectModel(startedModel, 'Enter')
    assert.match(await modelSummary(), /低|Low/, 'Switching models binds the fast model’s own default')
    assert.doesNotMatch(await modelSummary(), /极高|超高|X-High|Ultra/, 'The current UI does not report an unsupported tier')
    const startedChanges = mutations(startedSession)
    assert.deepEqual(startedChanges.map(({ method }) => method), ['session.update'], 'Started model selection is session-local')
    assert.equal(startedChanges[0].params.id, modelSessionId)
    assert.equal(startedChanges[0].params.modelRef, startedModel)
    assert.equal(startedChanges[0].params.reasoningLevel, undefined, 'Runtime selects the target model default')
    assert.equal(sessions.get(modelSessionId).header.reasoningLevel, 'low')
    assert.equal(configuredDefault, persistedDefault)
    await screenshot('26-started-session-model')
    await openDraft()
    await until(() => showsModel(persistedDefault), 'next draft keeps the persisted default')

    const reloadStart = requests.length
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => requests.slice(reloadStart).some(({ method }) => method === 'model.catalog'), 'renderer reloads the daemon model catalog')
    await until(() => findText('.thread-row', modelSessionTitle), 'reloaded renderer sees the started session')
    await openSavedChat(modelSessionTitle)
    await until(() => findText('.conversation-content p', modelReply), 'reloaded session restores its first turn')
    await until(() => showsModel(startedModel), 'reloaded session retains its own model')
    await openDraft()
    await until(() => showsModel(persistedDefault), 'reloaded renderer restores the daemon default for new drafts')
    assert.match(await modelSummary(), /Ultra/, 'Renderer reload restores the per-model Desktop reasoning preference')
    assert.deepEqual(mutations(reloadStart), [], 'Reloading models and sessions needs no daemon writes')
    await screenshot('27-reloaded-draft-model-default')
    await click(selectors.model)
    await until(() => visible(selectors.modelReset), 'draft reset control is available after reload')
    const resetPreferenceAt = requests.length
    await click(selectors.modelReset)
    await until(async () => (await rangeState())?.value === 2, 'reset keeps the saved Pro request default')
    await closeModelByKeyboard('draft default reset')
    await openSavedChat(modelSessionTitle)
    await openDraft()
    await until(() => showsModel(persistedDefault), 'a separate draft inherits the pro model again')
    assert.match(await modelSummary(), /Ultra/, 'Reset to the active default preserves the saved Ultra preference')
    await click(selectors.model)
    await until(async () => (await rangeState())?.value === 2, 'subsequent draft uses the saved Pro request default')
    await closeModelByKeyboard('restored request default')
    assert.deepEqual(mutations(resetPreferenceAt), [], 'Draft reset and reopening drafts need no daemon mutations')
    console.log('PASS: draft model default, first-send binding, started session model, renderer reload, model focus restoration')
  }

  async function timelineAndReasoningScenario() {
    const longSession = { ...saved, id: 'visual-timeline-session', title: '对话时间线验收' }
    const prompt = index => '时间线验收回合 ' + String(index).padStart(2, '0')
    const messages = Array.from({ length: 24 }, (_, i) => [
      { role: 'user', text: prompt(i + 1) },
      { role: 'assistant', text: '这是该回合的离线验收回复。\n\n' + '阅读该回合的定位结果。'.repeat(6) },
    ]).flat()
    sessions.set(longSession.id, { header: longSession, messages, global: false })
    await window.loadFile(join(out, 'renderer', 'index.html'))
    await until(() => findText('.thread-row', longSession.title), 'long conversation appears in the sidebar')
    await click('.thread-row', longSession.title)
    const capsule = '.timeline-node-btn[data-kind="group"]'
    const popover = '.timeline-popover-card'
    const row = popover + ' .timeline-popover-row'
    const targetPrompt = prompt(4)
    await until(() => visible(capsule), 'long conversation renders grouped timeline markers')
    const initialScroll = await evaluate(() => document.querySelector('.conversation-scroll').scrollTop)
    await movePointer(capsule)
    await until(() => evaluate((s, text) => [...document.querySelectorAll(s)].some(el => el.title === text), row, targetPrompt),
      'hovering the first capsule reveals the exact fourth turn')
    await screenshot('28-grouped-timeline-hover')
    const targetRow = row + '[title="' + targetPrompt + '"]'
    const turnId = await evaluate(s => document.querySelector(s).dataset.turnId, targetRow)
    await movePointer(targetRow)
    await click(targetRow)
    const exactTurn = await evaluate(id => {
      const scroll = document.querySelector('.conversation-scroll')
      const turn = document.getElementById('message-' + id)
      return {
        scrollTop: scroll.scrollTop, offset: turn?.getBoundingClientRect().top - scroll.getBoundingClientRect().top,
        text: turn?.textContent, highlighted: turn?.classList.contains('target-highlight-flash')
      }
    }, turnId)
    assert.ok(exactTurn.text?.includes(targetPrompt) && exactTurn.highlighted, 'Selected row highlights the matching turn')
    assert.ok(Math.abs(exactTurn.offset) <= 5 && Math.abs(exactTurn.scrollTop - initialScroll) > 50,
      'Timeline places the exact selected turn at the scroll viewport top')
    await until(async () => !(await visible(popover)), 'timeline card closes after selection')
    await screenshot('29-grouped-timeline-exact-jump')

    return longSession
  }

  async function nextTurnReasoningScenario() {
    const requestStart = requests.length
    await click(selectors.composer)
    await cdp('Input.insertText', { text: reasoningTurnFirstPrompt })
    await click(selectors.send)
    await until(() => releaseFirstReasoningTurn, 'first turn is running')
    await click(selectors.model)
    await until(() => visible(selectors.range), 'reasoning picker opens during generation')
    await focusRange()
    await pressKey('Home', 'Home', 36)
    await until(async () => (await rangeState())?.value === 0, 'the first selection stays at Low while running')
    await pressKey('End', 'End', 35)
    await until(async () => (await rangeState())?.value === 4, 'the latest selection stays at Ultra while running')
    assert.equal(reasoningWrites(requestStart).length, 0)
    await pressEscape()
    assert.match(await modelSummary(), /Ultra/)
    await click(selectors.composer)
    await cdp('Input.insertText', { text: reasoningTurnSecondPrompt })
    await click('button[aria-label="排队发送消息"]')
    releaseFirstReasoningTurn()
    await until(() => releaseReasoningSave, 'only the latest setting is saved after the first turn')
    assert.deepEqual(reasoningWrites(requestStart).map(({ params }) => params.reasoningLevel), ['ultra'])
    assert.deepEqual(reasoningAtTurnStart, [{ message: reasoningTurnFirstPrompt, level: 'high' }])
    assert.match(await modelSummary(), /Ultra/)
    releaseReasoningSave()
    await until(() => findText('.conversation-content p', '本轮使用 ultra'), 'queued turn uses the newly saved level')
    assert.deepEqual(reasoningAtTurnStart, [
      { message: reasoningTurnFirstPrompt, level: 'high' }, { message: reasoningTurnSecondPrompt, level: 'ultra' }
    ])
    assert.equal(sessions.get(saved.id).header.reasoningLevel, 'ultra')
    assert.match(await modelSummary(), /Ultra/)
    console.log('PASS: changing reasoning during a turn stays selected and applies to the queued turn')
  }

  async function reasoningSliderScenario() {
    await cdp('Emulation.setEmulatedMedia', {
      features: [
        { name: 'prefers-color-scheme', value: 'light' },
        { name: 'prefers-reduced-motion', value: 'no-preference' },
      ],
    })
    await click(selectors.model)
    await until(() => visible(selectors.range), 'open the reasoning slider on the saved session')
    const detents = await evaluate(s => [...document.querySelectorAll(s)].map(el => {
      const { left, top, width, height } = el.getBoundingClientRect()
      return { x: left + width / 2, y: top + height / 2 }
    }), selectors.sliderDots)
    assert.equal(detents.length, 5, 'standard fixture has four ordinary levels and Ultra')
    const stateFor = (index, title) => ({ index, position: index / 4, title })
    const low = stateFor(0, '低')
    const medium = stateFor(1, '中')
    const high = stateFor(2, '高')
    const xHigh = stateFor(3, '极高')
    const sliderState = (monitorRelease = false) => evaluate((range, title, monitorRelease) => {
      const read = () => {
        const input = document.querySelector(range)
        const track = input?.closest('.slider-bar-track')
        return {
          index: input?.valueAsNumber,
          position: Number.parseFloat(track?.style.getPropertyValue('--position')),
          title: document.querySelector(title)?.textContent.trim(),
        }
      }
      if (!monitorRelease) return read()
      const monitor = { frames: [], request: 0, listener: new AbortController() }
      const sample = () => {
        monitor.frames.push(read())
        monitor.request = requestAnimationFrame(sample)
      }
      window.reasoningSliderMonitor = monitor
      document.addEventListener('pointerup', () => { monitor.request = requestAnimationFrame(sample) },
        { capture: true, once: true, signal: monitor.listener.signal })
    }, selectors.range, selectors.modelLevel, monitorRelease)
    const mouse = (type, point) => cdp('Input.dispatchMouseEvent', {
      type, ...point, button: type === 'mouseMoved' ? 'none' : 'left',
      buttons: type === 'mouseReleased' ? 0 : 1, ...(type === 'mouseMoved' ? {} : { clickCount: 1 }),
    })

    async function saveGesture({ from, to, level, drag = false, reject = false }) {
      const requestStart = requests.length
      const oldLevel = saved.reasoningLevel
      assert.deepEqual(await sliderState(), from, 'gesture starts at the last confirmed state')
      const target = detents[to.index]
      const start = drag ? detents[from.index] : target
      // Release between detents when dragging, so the final position must snap as well as keep the new index.
      const end = drag ? { x: target.x + 0.125 * (start.x - target.x), y: target.y } : target
      await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', ...start })
      assert.ok(await evaluate((point, s) => document.elementFromPoint(point.x, point.y)?.matches(s),
        start, selectors.range), 'the range receives the pointer at the starting detent')
      await mouse('mousePressed', start)
      if (drag) await mouse('mouseMoved', end)
      await until(async () => (await sliderState()).index === to.index, 'gesture previews the selected ordinary level')
      assert.deepEqual(reasoningWrites(requestStart), [], 'pointer preview does not save before release')

      // Start observing at the actual release, so even a one-frame reset before IPC reaches main is captured.
      await sliderState(true)
      try {
        await mouse('mouseReleased', end)
        await until(() => releaseSliderSave, `session.update for ${level} is held by the fixture`)
        const frames = await evaluate(async () => {
          const monitor = window.reasoningSliderMonitor
          for (let i = 0; i < 8; i++) await new Promise(resolve => requestAnimationFrame(resolve))
          return monitor.frames
        })
        assert.ok(frames.length >= 8, 'observed the slider across multiple frames with the save pending')
        for (const [frame, state] of frames.entries()) {
          assert.deepEqual(state, to, `saving ${level}: frame ${frame + 1} preserves the new index, position, and title`)
        }
        assert.equal(saved.reasoningLevel, oldLevel, 'fixture has not acknowledged the new level yet')
        releaseSliderSave(reject)
        if (reject) {
          await until(() => notifications.some(({ body }) => body.includes(sliderSaveError)), 'save failure is reported')
        }
        const final = reject ? from : to
        await until(async () => await evaluate(s => document.querySelector(s)?.disabled === false, selectors.range) &&
          (await sliderState()).index === final.index, 'slider settles after the save response')
        assert.deepEqual(await sliderState(), final, 'final index, position, and title reflect the save result')
        assert.equal(saved.reasoningLevel, reject ? oldLevel : level)
        assert.deepEqual(reasoningWrites(requestStart).map(({ params }) => [params.id, params.reasoningLevel]),
          [[saved.id, level]], 'gesture saves exactly one level on the active session')
      } finally {
        releaseSliderSave?.(reject)
        await evaluate(() => {
          cancelAnimationFrame(window.reasoningSliderMonitor.request)
          delete window.reasoningSliderMonitor
        })
      }
    }

    await saveGesture({ from: high, to: medium, level: 'medium' })
    await saveGesture({ from: medium, to: xHigh, level: 'xhigh', drag: true })
    await saveGesture({ from: xHigh, to: low, level: 'low', reject: true })
    console.log('PASS: reasoning slider click and drag stay selected during save; rejected save restores the previous level')
  }

  async function reasoningPickerScenario(session) {
    const within = (value, min, max, what) => assert.ok(value >= min && value <= max,
      `${what}: ${value}, expected ${min}–${max}`)
    const box = selector => evaluate(s => document.querySelector(s)?.getBoundingClientRect().toJSON(), selector)
    const background = (selector, text) => evaluate((s, label) => {
      const node = [...document.querySelectorAll(s)].find(el => !label || el.textContent.trim() === label)
      return node && getComputedStyle(node).backgroundColor
    }, selector, text)
    const anchored = async () => {
      await evaluate(async s => {
        const panel = document.querySelector(s)
        await new Promise(resolve => requestAnimationFrame(resolve))
        await Promise.allSettled(panel.getAnimations().filter(animation =>
          animation.effect?.getTiming().iterations !== Infinity).map(animation => animation.finished))
      }, selectors.modelDialog)
      const [panel, trigger, send] = await Promise.all([box(selectors.modelDialog), box(selectors.model), box(selectors.send)])
      within(panel.width, 271.5, 284.5, 'Picker panel width')
      within(Math.abs(panel.right - trigger.right), 0, 1.5, 'Picker right edge aligns with trigger')
      within(trigger.top - panel.bottom, 7.5, 10.5, 'Picker gap above the trigger')
      assert.ok(trigger.right <= send.left, 'Trigger sits left of Send')
      return panel
    }
    const modelHeaderText = ref => evaluate((s, name) => {
      const caption = document.querySelector(s)
      return caption?.textContent.includes(name) && Number(getComputedStyle(caption).opacity) >= 0.95
    }, selectors.modelCaption, modelName(ref))
    const hint = () => findText(selectors.modelHeader + ' [role="status"]', '使用额度消耗更快')
    const expectWrites = (from, ...levels) => {
      const observed = reasoningWrites(from)
      assert.deepEqual(observed.map(({ params }) => [params.id, params.reasoningLevel]),
        levels.map(level => [session.id, level]), 'Writes commit exact reasoning levels to the selected session')
    }
    const waitForWireLevel = (from, level) => until(() => reasoningWrites(from).some(({ params }) =>
      params.id === session.id && params.reasoningLevel === level), 'session persists ' + level)
    const waitForValue = (index, message) => until(async () => (await rangeState())?.value === index, message)
    const media = async motion => {
      await cdp('Emulation.setEmulatedMedia', {
        features: [
          { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: motion },
        ]
      })
      await colorMode('light', 'light')
      await until(() => evaluate(value => matchMedia('(prefers-reduced-motion: reduce)').matches === (value === 'reduce'),
        motion), 'Chromium applies the intended motion preference')
    }
    const trackEffects = () => evaluate((dialog, layer, dots) => {
      const root = document.querySelector(dialog)
      const animationList = root.getAnimations({ subtree: true })
      const node = root.querySelector(layer)
      return {
        starsOpacity: node ? Number(getComputedStyle(node).opacity) : 0,
        visibleDots: [...root.querySelectorAll(dots)].filter(dot => Number(getComputedStyle(dot).opacity) > 0.1).length,
        loops: animationList.filter(animation => animation.effect?.getTiming().iterations === Infinity &&
          animation.playState === 'running').length
      }
    }, selectors.modelDialog, selectors.sliderEffects, selectors.sliderDots)

    await media('no-preference')
    await movePointer(selectors.composer)
    await until(() => showsModel(standardModel), 'timeline session composer shows its model')
    assert.match(await modelSummary(), /高|High/, 'Closed pill summarizes both model and reasoning')
    const idleTrigger = selectors.model + '[aria-expanded="false"]:not(:hover)'
    const hoveredTrigger = selectors.model + '[aria-expanded="false"]:hover'
    const expandedTrigger = selectors.model + '[aria-expanded="true"]:not(:hover)'
    const transparent = 'rgba(0, 0, 0, 0)'
    const highlight = 'rgb(229, 231, 235)'
    await until(async () => await background(idleTrigger) === transparent, 'idle trigger is transparent')
    await movePointer(selectors.model)
    await until(async () => await background(hoveredTrigger) === highlight, 'hover highlights the closed trigger')
    await click(selectors.model)
    await until(() => visible(selectors.range), 'one click opens the main panel with the range')
    await movePointer(selectors.composer)
    await until(async () => await background(expandedTrigger) === highlight, 'reasoning panel keeps the trigger highlighted with pointer away')
    await until(() => findText(selectors.model, '选择推理强度'), 'open pill displays only the reasoning prompt')
    const main = await anchored()
    const [header, reset, track] = await Promise.all([box(selectors.modelHeader), box(selectors.modelReset), box(selectors.sliderTrack)])
    within(main.height, 115.5, 124.5, 'Main panel height')
    within(Math.abs((header.left + header.width / 2) - (main.left + main.width / 2)), 0, 2, 'Two-line header centered in card')
    within(main.right - reset.right, 11, 17, 'Reset right inset')
    within(reset.top - main.top, 11, 17, 'Reset top inset')
    within(reset.width, 26, 30, 'Reset hit area width')
    within(reset.height, 26, 30, 'Reset hit area height')
    within(track.height, 27, 29, 'Rail height')
    within(track.left - main.left, 14, 19, 'Rail left inset')
    within(main.right - track.right, 14, 19, 'Rail right inset')
    within(track.top - header.bottom, 10, 17, 'Gap between header and rail')
    assert.equal((await rangeState()).max, 4, 'Range exposes precisely the fixture model’s five supported stops')
    assert.equal(await evaluate(s => document.querySelectorAll(s).length, selectors.sliderDots), 5)
    const beforeHover = await background(selectors.modelHeader)
    await movePointer(selectors.modelHeader)
    await until(async () => (await background(selectors.modelHeader)) !== beforeHover, 'hover visibly shades the shared two-line button')
    assert.equal(await evaluate((s, model) => {
      const header = document.querySelector(s)
      const compact = text => text.trim()
      const textRects = [...header.querySelectorAll('*')].filter(el => el.children.length === 0 &&
        (compact(el.textContent) === model || /^(高|High)$/.test(compact(el.textContent))))
        .map(el => el.getBoundingClientRect())
      const outer = header.getBoundingClientRect()
      return textRects.length === 2 && textRects[0].bottom <= textRects[1].top + 1 && textRects.every(rect =>
        rect.left > outer.left && rect.right < outer.right && rect.top >= outer.top && rect.bottom <= outer.bottom)
    }, selectors.modelHeader, modelName(standardModel)), true, 'One rounded hover target encloses the tier and model on separate lines')
    await screenshot('31-reasoning-overview')

    await click(selectors.modelHeader)
    await until(() => focusIs(selectedOption, modelName(standardModel)), 'nested picker initially focuses selected model')
    await until(async () => await background(expandedTrigger) === highlight, 'model list keeps the trigger highlighted with pointer away')
    const nested = await anchored()
    within(Math.abs(main.width - nested.width), 0, 1, 'Nested picker shares the main panel width')
    within(Math.abs(main.bottom - nested.bottom), 0, 1, 'Nested picker opens upward from the same bottom edge')
    assert.ok(nested.height > main.height && nested.height <= 325, 'Nested picker expands into a capped-height list')
    assert.ok(await evaluate(s => {
      const list = document.querySelector(s)
      return list.scrollHeight > list.clientHeight && /auto|scroll/.test(getComputedStyle(list).overflowY)
    }, selectors.modelList), 'Long model catalog scrolls inside the panel')
    assert.ok(await evaluate(s => {
      const row = document.querySelector(s)
      const check = row.querySelector('.model-option-check, .lucide-check')
      return check && check.getBoundingClientRect().left > row.getBoundingClientRect().left + row.clientWidth / 2
    }, selectedOption), 'Selected row shows a check at the trailing edge')
    assert.match(await modelSummary(), new RegExp(modelName(standardModel)), 'Nested list restores the trigger model summary')
    const tipFor = async (ref) => {
      await until(() => findText(selectors.modelIdTip, modelId(ref)), 'raw ID tooltip for ' + ref)
      const [row, tooltip] = await evaluate((option, tip, name, id) => [
        [...document.querySelectorAll(option)].find(el => el.textContent.trim() === name)?.getBoundingClientRect().toJSON(),
        [...document.querySelectorAll(tip)].find(el => el.textContent.trim() === id)?.getBoundingClientRect().toJSON(),
      ], pickerOption, selectors.modelIdTip, modelName(ref), modelId(ref))
      within(nested.left - tooltip.right, 8, 14, 'Tooltip gap left of the panel')
      within(Math.abs(row.top + row.height / 2 - (tooltip.top + tooltip.height / 2)), 0, 2, 'Tooltip aligns to the row center')
      within(row.height, 33, 37, 'Model row height')
      assert.match(await background(selectors.modelIdTip, modelId(ref)), /rgb\((?:2[0-9]|3[0-9]),/, 'Raw ID tooltip has a dark background')
    }
    const idle = await background(pickerOption, modelName(proModel))
    await movePointer(pickerOption, modelName(proModel))
    await tipFor(proModel)
    await until(async () => (await background(pickerOption, modelName(proModel))) !== idle, 'hover visibly highlights the pointed model row')
    assert.equal(await evaluate(s => document.querySelector(s).matches(':focus-visible'), selectedOption), false,
      'Mouse entry focuses the selected model without a keyboard-only ring')
    await screenshot('32-reasoning-model-list-with-id-mouse')
    await movePointer(selectors.composer)
    await pressKey('ArrowDown', 'ArrowDown', 40)
    await pressKey('ArrowUp', 'ArrowUp', 38)
    await until(() => focusIs(selectedOption, modelName(standardModel)), 'arrow keys return to the focused model')
    await tipFor(standardModel)
    await pressEscape()
    await until(() => focusIs(selectors.modelHeader), 'Escape from list restores focus to the model header')
    await until(async () => !await visible(selectors.modelList), 'First Escape closes only the nested list')
    await pressKey('Enter', 'Enter', 13)
    await until(() => focusIs(selectedOption), 'Enter reopens the nested picker and focuses the selection')
    await click(selectors.modelBack)
    await until(() => focusIs(selectors.modelHeader), 'Back button restores header focus too')
    await closeModelByKeyboard('nested model picker')
    await click(selectors.model)
    await until(() => visible(selectors.range), 'reopen main panel before outside click')
    await click(selectors.composer)
    await until(async () => !await visible(selectors.modelDialog), 'outside pointer closes the entire picker')
    assert.ok(await focusIs(selectors.composer), 'Outside click keeps focus on its target')
    await until(async () => await background(idleTrigger) === transparent, 'closing restores the transparent trigger')
    await click(selectors.model)
    await until(() => visible(selectors.range), 'reopen main panel to test trigger toggle')
    await click(selectors.model)
    await until(async () => !await visible(selectors.modelDialog), 'Clicking the open trigger toggles the panel closed')
    await click(selectors.model)
    await until(() => visible(selectors.range), 'reopen main panel for range interactions')

    activeScenario = 'slider keyboard and drag previews'
    await tabTo(selectors.range, 'native reasoning range')
    const keyboard = requests.length
    await pressKey('ArrowRight', 'ArrowRight', 39)
    await waitForValue(3, 'ArrowRight moves from High to X-High')
    assert.match((await rangeState()).label, /X-High|极高|超高/, 'range announces X-High')
    await until(() => findText(selectors.modelLevel, '极高'), 'main header uses the same X-High label as the closed trigger')
    assert.ok(await focusIs(selectors.range), 'keyboard adjustment retains range focus')
    await waitForWireLevel(keyboard, 'xhigh')
    expectWrites(keyboard, 'xhigh')
    assert.equal((await trackEffects()).loops, 0, 'Non-Ultra has no continuous effects')
    assert.equal((await trackEffects()).visibleDots, 5, 'Non-Ultra preserves all five legible detents')
    const xHighFill = await evaluate(s => getComputedStyle(document.querySelector(s)).backgroundImage, selectors.sliderFill)
    assert.match(xHighFill, /36, 142, 255.*92, 182, 255/, 'X-High renders the reference blue gradient')
    await screenshot('30-native-reasoning-range')
    await click(selectors.model)
    await until(async () => !await visible(selectors.modelDialog), 'close the keyboard-focused range before mouse interaction')
    await click(selectors.model)
    await waitForValue(3, 'mouse opens the picker with the saved X-High value')
    await until(() => evaluate((card, header) => [document.querySelector(card), document.querySelector(header)?.parentElement]
      .every(el => el && Number(getComputedStyle(el).opacity) >= 0.99), selectors.modelDialog, selectors.modelHeader),
      'picker opening fade finishes before the live drag capture')
    await anchored()

    const detents = await evaluate(s => [...document.querySelectorAll(s)].map(el => {
      const b = el.getBoundingClientRect()
      return { x: b.left + b.width / 2, y: b.top + b.height / 2 }
    }), selectors.sliderDots)
    const [xHigh, ultra] = detents.slice(-2)
    const preview = { x: xHigh.x + 0.72 * (ultra.x - xHigh.x), y: ultra.y }
    const mouse = (type, point) => cdp('Input.dispatchMouseEvent', {
      type, ...point, button: type === 'mouseMoved' ? 'none' : 'left',
      buttons: type === 'mouseReleased' ? 0 : 1, ...(type === 'mouseMoved' ? {} : { clickCount: 1 })
    })
    const originalThumb = await box(selectors.sliderThumb)
    within(originalThumb.width, 25.5, 28.5, 'Idle thumb diameter')
    const dragging = requests.length
    await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', ...xHigh })
    assert.ok(await evaluate((point, selector) => document.elementFromPoint(point.x, point.y)?.matches(selector),
      xHigh, selectors.range), 'The range receives the pointer at the X-High detent')
    await mouse('mousePressed', xHigh)
    await until(() => visible(selectors.sliderDragging), 'mouse down begins slider pointer capture')
    await mouse('mouseMoved', preview)
    await waitForValue(4, 'drag crossing the final midpoint previews Ultra before release')
    await until(hint, 'crossing into Ultra immediately displays the quota warning')
    assert.ok(await visible(selectors.sliderBurst), 'Entering Ultra starts one transient burst')
    await screenshot('34-reasoning-ultra-entry', { settle: false })
    await until(async () => (await box(selectors.sliderThumb)).width > originalThumb.width * 1.12, 'active thumb expands')
    const movingThumb = await box(selectors.sliderThumb)
    within(Math.abs(movingThumb.left + movingThumb.width / 2 - preview.x), 0, 4, 'Thumb follows the pointer ahead of snap')
    await until(() => findText(selectors.modelLevel, 'Ultra'), 'Ultra uses the same label while dragging')
    const ultraFill = await evaluate(s => getComputedStyle(document.querySelector(s)).backgroundImage, selectors.sliderEffects)
    assert.match(ultraFill, /30, 76, 232.*94, 92, 245.*182, 166, 252/, 'Ultra renders the blue-purple reference gradient')
    expectWrites(dragging)
    await mouse('mouseMoved', xHigh)
    await waitForValue(3, 'canceling the Ultra preview still tracks X-High before release')
    await until(() => modelHeaderText(standardModel), 'leaving Ultra immediately restores the model subtitle')
    assert.equal(await hint(), false, 'leaving Ultra clears the warning')
    await until(async () => {
      const state = await trackEffects()
      return state.loops === 0 && state.starsOpacity <= 0.05 && state.visibleDots === 5
    }, 'exit fades the Ultra layers and restores all five detents')
    expectWrites(dragging)
    await mouse('mouseMoved', preview)
    await waitForValue(4, 'drag can return to Ultra before committing')
    await mouse('mouseReleased', preview)
    await waitForWireLevel(dragging, 'ultra')
    expectWrites(dragging, 'ultra')
    await movePointer(selectors.composer)
    await until(async () => Math.abs((await box(selectors.sliderThumb)).width - originalThumb.width) < 1,
      'leaving the rail after release restores the idle thumb')
    const snapped = await box(selectors.sliderThumb)
    within(Math.abs(snapped.left + snapped.width / 2 - ultra.x), 0, 2, 'Release snaps thumb to the Ultra detent')
    await until(() => modelHeaderText(standardModel), 'Ultra warning times out and restores model subtitle')
    assert.equal(await visible(selectors.sliderBurst), false, 'Ultra burst ends after entering')
    const particles = await evaluate(s => document.querySelectorAll(s).length, selectors.sliderStars)
    within(particles, 10, 14, 'Visible design uses 10–14 Ultra star positions')
    assert.ok(await visible(selectors.sliderSweep), 'Ultra steady state retains its sweep')
    assert.ok((await trackEffects()).loops >= 2, 'Ultra has ongoing star and sweep animations')
    assert.equal((await trackEffects()).visibleDots, 0, 'Ultra fades out the visible detents')
    await screenshot('33-reasoning-ultra-steady')

    activeScenario = 'slider touch and reduced motion'
    const touching = requests.length
    await cdp('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 })
    try {
      await cdp('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [ultra] })
      await until(() => visible(selectors.sliderDragging), 'touch down begins slider pointer capture')
      await cdp('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [xHigh] })
      await waitForValue(3, 'touch drag previews X-High before finger lift')
      expectWrites(touching)
      await cdp('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] })
      await waitForWireLevel(touching, 'xhigh')
      expectWrites(touching, 'xhigh')
      await until(async () => (await trackEffects()).loops === 0, 'after touch exit X-High has no running Ultra effects')

      const canceled = requests.length
      await cdp('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [xHigh] })
      await until(() => visible(selectors.sliderDragging), 'second touch starts a fresh gesture')
      await cdp('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [ultra] })
      await waitForValue(4, 'second touch previews Ultra')
      await until(hint, 'touch preview shows the Ultra quota hint')
      expectWrites(canceled)
      await cdp('Input.dispatchTouchEvent', { type: 'touchCancel', touchPoints: [] })
      await waitForValue(3, 'touch cancellation returns to committed X-High')
      await until(async () => !await visible(selectors.sliderDragging) && !await hint(),
        'touch cancellation releases slider capture and clears the preview hint')
      expectWrites(canceled)
      assert.equal(session.reasoningLevel, 'xhigh', 'touch cancellation preserves the saved X-High value')
    } finally {
      await cdp('Emulation.setTouchEmulationEnabled', { enabled: false })
    }

    await media('reduce')
    const reduced = requests.length
    await focusRange()
    await pressKey('Home', 'Home', 36)
    await waitForValue(0, 'Home moves to the lowest stop')
    await waitForWireLevel(reduced, 'low')
    await pressKey('End', 'End', 35)
    await waitForValue(4, 'End selects Ultra even with reduced motion')
    await waitForWireLevel(reduced, 'ultra')
    await until(hint, 'reduced motion preserves the Ultra quota feedback')
    assert.equal((await trackEffects()).loops, 0, 'Reduced motion stops continuous animation')
    assert.equal(await evaluate(s => getComputedStyle(document.querySelector(s)).backgroundImage, selectors.sliderEffects), ultraFill,
      'Reduced motion retains the Ultra gradient')
    expectWrites(reduced, 'low', 'ultra')
    await movePointer(selectors.modelHeader)
    await until(() => modelHeaderText(standardModel), 'hovering the Ultra header restores model entry ahead of its timeout')

    const resetWrite = requests.length
    await click(selectors.modelReset)
    await waitForValue(1, 'reset goes to this model’s catalog default Medium')
    await waitForWireLevel(resetWrite, 'medium')
    expectWrites(resetWrite, 'medium')
    assert.equal(await hint(), false, 'reset to Medium removes Ultra feedback')
    const trackClick = requests.length
    const high = detents[2]
    await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', ...high })
    await mouse('mousePressed', high)
    await waitForValue(2, 'pressing an unselected detent previews High')
    expectWrites(trackClick)
    await mouse('mouseReleased', high)
    await waitForWireLevel(trackClick, 'high')
    expectWrites(trackClick, 'high')

    activeScenario = 'switching from a reasoning model to a model without reasoning'
    const imageChange = requests.length
    await click(selectors.modelHeader)
    await until(() => visible(selectors.modelList), 'model list is still reachable after the reset')
    await click(pickerOption, modelName(imageModel))
    await until(() => requests.slice(imageChange).some(({ method, params }) => method === 'session.update' &&
      params.id === session.id && params.modelRef === imageModel), 'image model is bound to the started session')
    await until(async () => {
      const range = await rangeState()
      return range?.value === 0 && range.max === 1 && range.label === '自动'
    }, 'model without ordinary reasoning offers Auto and Ultra')
    assert.equal(sessions.get(session.id).header.reasoningLevel, 'auto')
    if (await visible(selectors.modelDialog)) await closeModelByKeyboard('model without ordinary reasoning')
    await until(async () => (await showsModel(imageModel)) && /自动/.test(await modelSummary()), 'image model summary shows Auto')
    activeScenario = 'reopening picker for a model without reasoning'
    await click(selectors.model)
    await openModelList()
    await until(() => focusIs(selectedOption, modelName(imageModel)), 'no-reasoning model still exposes model switching')
    activeScenario = 'switching back to a reasoning model'
    await click(pickerOption, modelName(standardModel))
    await until(() => modelHeaderText(standardModel), 'picking a reasoning model returns to its main panel')
    await until(() => visible(selectors.range), 'switching from no reasoning restores the native range')
    await closeModelByKeyboard('model switching from no reasoning')
    assert.equal(configuredDefault, proModel, 'Started session reasoning and model changes preserve the new-session default')
    console.log('PASS: picker layout, raw model IDs and focus, draft/session scope, mouse/touch/keyboard commits, Ultra effects and reduced motion')
  }

  try {
    nativeTheme.themeSource = 'light'
    await window.loadURL('about:blank')
    contents.debugger.attach('1.3')
    await cdp('Page.enable')
    console.log('Chromium debugger ready')
    // Browser-level input and emulation leave the host Windows theme untouched.
    await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'reduce' }] })
    await cdp('Page.addScriptToEvaluateOnNewDocument', {
      source: `
      localStorage.setItem('seekclaw-theme', 'light');
      localStorage.setItem('seekclaw-sidebar-visible-v1', 'true');
      localStorage.setItem('seekclaw-sidebar-expansion-v2', ${JSON.stringify(JSON.stringify({ projects: { 'visual-project': true, ...(onlyComposerStatus ? { 'second-project': true } : {}) }, tasks: true }))});
    ` })
    if (onlyChrome) {
      await cdp('Page.addScriptToEvaluateOnNewDocument', { source: `
        window.__visualUpdaterAppearances = 0;
        new MutationObserver(records => {
          for (const record of records) {
            for (const node of record.addedNodes) {
              if (node.matches?.('.app-update-control') || node.querySelector?.('.app-update-control')) {
                window.__visualUpdaterAppearances++;
              }
            }
          }
        }).observe(document, { childList: true, subtree: true });
      ` })
    }
    await window.loadFile(join(out, 'renderer', 'index.html'))
    if (checkInlineIcons) window.showInactive()
    // Capturing the fixture and dispatching CDP input also work with a hidden window.
    console.log('Desktop renderer loaded')
    await until(() => findText('.thread-row', onlyAcp ? acpLegacyTitle : sessionTitle), 'fixture chat row')
    await until(() => findText('.conversation-content h3', checkInlineIcons ? 'Inline icon alignment fixture' : reply), 'fixture chat transcript')
    await colorMode('light', 'light')
    if (onlySidebarDrag) {
      activeScenario = 'sidebar drag'
      await sidebarDragScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyChildHistory) {
      activeScenario = 'child history'
      await childHistoryScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyPermissions) {
      activeScenario = 'session permissions'
      await permissionsScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyHistory) {
      activeScenario = 'paged history'
      await pagedHistoryScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyRecovery) {
      activeScenario = 'local input and turn recovery'
      await recoveryScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyComposerStatus) {
      activeScenario = 'composer status and context usage'
      await composerStatusScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyBackgroundTasks) {
      activeScenario = 'background tasks and scheduled run state'
      await backgroundTasksScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyProjectFolders) {
      activeScenario = 'project workspace folders'
      await projectFoldersScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyProjectOpen) {
      activeScenario = 'project folder protection and retry'
      await startNewTask()
      await click('button[title="添加项目"]')
      await click(`${selectors.projectDialog} .project-create-folder`)
      await click(`${selectors.projectDialog} button[type="submit"]`)
      await until(async () => !(await visible(selectors.projectDialog)), 'project saved')

      const prompt = 'Try opening the project'
      await click(selectors.composer)
      await cdp('Input.insertText', { text: prompt })
      await until(() => evaluate(s => !document.querySelector(s).disabled, selectors.send), 'project message ready')
      await click(selectors.send)
      const expected = `发送消息失败。无法打开项目文件夹“${pickedWorkspace}”。运行时将其识别为受保护目录“${profile}”。`
      await until(() => findText('.model-error-body', expected), 'project error names both folders')
      assert.equal(requests.some(({ method }) => method === 'session.new' || method === 'chat'), false)
      await screenshot('project-open-error')

      await click('button[aria-label="重新生成"]')
      await until(() => findText('.conversation-content p', modelReply), 'project retry completes a turn')
      assert.deepEqual(requests.filter(({ method }) => method === 'workspace.open').map(({ params }) => params.path),
        [pickedWorkspace, pickedWorkspace])
      assert.deepEqual(requests.filter(({ method }) => method === 'project.upsert').map(({ params }) => params.path), [pickedWorkspace])
      const scopedRequests = requests.filter(({ method }) => method === 'session.new' || method === 'chat')
      assert.deepEqual(scopedRequests.map(({ method, params }) => [method, params.workspace]),
        [['session.new', pickedWorkspace], ['chat', pickedWorkspace]])
      assert.equal(scopedRequests[1].params.message, prompt)
      assert.deepEqual({ errors, unexpected, networkAttempts }, { errors: [], unexpected: [], networkAttempts: [] })
      console.log('PASS: a rejected workspace does not change the selected project, and retry sends to the original folder')
      return
    }
    if (checkInlineIcons) {
      activeScenario = 'Markdown inline icon cap-height alignment'
      await inlineIconScenario()
      if (onlyChrome) {
        activeScenario = 'desktop updater titlebar'
        await updaterScenario()
      }
      assert.deepEqual({ checks, errors, unexpected, networkAttempts, windowCloseRequests },
        { checks: [], errors: [], unexpected: [], networkAttempts: [], windowCloseRequests: [] })
      return
    }
    if (onlySplitPane) {
      activeScenario = 'file preview split pane and Composer'
      await splitPaneScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyNextTurnReasoning) {
      activeScenario = 'next-turn reasoning selection'
      await nextTurnReasoningScenario()
      assert.deepEqual({ errors, unexpected, networkAttempts }, { errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyReasoningSlider) {
      activeScenario = 'reasoning slider persistence'
      await reasoningSliderScenario()
      assert.deepEqual({ errors, unexpected, networkAttempts }, { errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyBrowserSidebar) {
      activeScenario = 'conversation browser sidebar persistence'
      await browserSidebarScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyBrowser) {
      activeScenario = 'conversation browser'
      await browserScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlySearch) {
      activeScenario = 'unified workspace and conversation search'
      await searchScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyProviderEditor) {
      activeScenario = 'provider model validation'
      await providerEditorScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyArchiveDelete) {
      activeScenario = 'permanent archive deletion'
      await archiveDeleteScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (onlyWorkspaceSettings) {
      activeScenario = 'workspace pages in Settings'
      await settingsFooterScenario()
      await narrowArchivedSettingsScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      return
    }
    if (nativeOnly) {
      activeScenario = 'native-only Desktop build'
      assert.equal(await evaluate(() => typeof window.seekclaw.acp), 'undefined')
      await click(selectors.settings)
      await click('.settings-nav-item', '连接')
      assert.equal(await evaluate(() => document.querySelector('[aria-label="Antigravity ACP"]') === null), true)
      await click(selectors.closeSettings)
      await startNewTask()
      await until(() => focusIs(selectors.composer), 'native draft focuses composer')
      assert.ok(await visible(selectors.model))
      assert.equal(await visible('[aria-label="Antigravity 思考强度"], [data-acp-quota-trigger]'), false)
      const prompt = 'Native-only Desktop smoke test'
      await cdp('Input.insertText', { text: prompt })
      await until(() => evaluate(s => !document.querySelector(s).disabled, selectors.send), 'native prompt is ready to send')
      await click(selectors.send)
      await until(() => findText('.conversation-content p', modelReply), 'native response renders in the conversation')
      assert.equal(requests.some(({ method }) => method.startsWith('acp.')), false)
      const chat = requests.find(({ method }) => method === 'chat')
      assert.equal(chat?.params.message, prompt)
      assert.equal(chat?.params.acpModel, undefined)
      assert.equal(chat?.params.acpMode, undefined)
      assert.deepEqual(errors, [])
      assert.deepEqual(unexpected, [])
      console.log('PASS: native-only Desktop hides ACP and sends a native turn')
      return
    }
    if (onlyAcp) {
      activeScenario = 'optional Antigravity ACP settings and consent'
      const modeButton = 'button[aria-label="Antigravity 执行模式"]'
      const modelButton = 'button[aria-label="Antigravity 模型"]'
      const reasoningButton = 'button[aria-label="Antigravity 思考强度"]'
      const list = label => `.custom-select-menu[aria-label="Antigravity ${label}"]`
      const optionLabel = label => `${list(label)} [role=option] strong`
      const closeChoices = label => until(async () => !await visible(list(label)), `Antigravity ${label} listbox closed`)
      const checkChoices = async (button, label, choices, selected = choices[0]) => {
        await closeChoices(label)
        await until(() => evaluate(s => document.querySelector(s)?.disabled === false, button), `Antigravity ${label} enabled`)
        await click(button)
        await until(() => visible(list(label)), `Antigravity ${label} listbox`)
        const rows = await evaluate(s => [...document.querySelectorAll(`${s} [role=option]`)].map(row => ({
          label: row.querySelector('strong')?.textContent.trim(),
          defaultTag: [...row.querySelectorAll('*')].some(element => !element.childElementCount &&
            element.getClientRects().length > 0 && element.textContent.trim() === '默认'),
          selected: row.getAttribute('aria-selected') === 'true',
          checkmark: Boolean(row.querySelector('svg.lucide-check')?.getClientRects().length),
          legacyCopy: /CLI\s*(默认|当前)/.test(row.textContent),
        })), list(label))
        assert.deepEqual(rows, choices.map((choice, index) => ({
          label: choice.name, defaultTag: index === 0, selected: choice === selected,
          checkmark: choice === selected, legacyCopy: false,
        })), `Antigravity ${label} lists advertised options and marks the default and selected values independently`)
      }
      const quotaTrigger = '[data-acp-quota-trigger]'
      const quotaPopover = '[data-acp-quota-popover][role="dialog"]'
      const checkQuotaPopover = async () => {
        await until(() => visible(quotaTrigger), 'ACP model quota trigger is visible')
        await click(quotaTrigger)
        await until(() => findText(`${quotaPopover} [data-acp-quota-group] h3`, acpQuota.groups[1].label), 'ACP quota groups are visible')
        const groups = await evaluate(selector => [...document.querySelectorAll(`${selector} [data-acp-quota-group]`)].map(group => ({
          label: group.querySelector('h3')?.textContent.trim(),
          limits: [...group.querySelectorAll('[data-acp-quota-limit]')].map(limit => ({
            kind: limit.getAttribute('data-acp-quota-limit'),
            remaining: limit.querySelector('[data-acp-quota-remaining]')?.textContent.trim(),
          })),
        })), quotaPopover)
        assert.deepEqual(groups, acpQuota.groups.map(group => ({
          label: group.label,
          limits: group.limits.map(limit => ({ kind: limit.kind, remaining: `${limit.remainingPercent}% 剩余` })),
        })), 'The quota popover reports the weekly and five-hour percentages for both groups')
        await pressEscape()
        await until(async () => !await visible(quotaPopover) && await focusIs(quotaTrigger), 'Escape closes the quota popover and restores focus')
      }
      const ring = '.context-window-trigger'
      const usage = '.context-window-popover'
      const footer = '.composer-region > .composer-caption'
      const statsToggle = 'input[aria-label="显示会话统计"]'
      const titleSkeleton = '[aria-label="正在生成任务标题"]'
      const hasRoundStats = () => evaluate(() => document.querySelector('.composer-status-activity')?.textContent.includes('1 轮') === true)
      const readStatsPreference = () => evaluate(() => localStorage.getItem('seekclaw-show-session-stats'))
      const titleVisible = async title => await findText('.conversation-title strong', title) && await findText('.thread-row-title', title)
      const setDraft = text => evaluate(({ selector, text }) => {
        const field = document.querySelector(selector)
        field.value = text
        field.dispatchEvent(new Event('input', { bubbles: true }))
      }, { selector: selectors.composer, text })
      const checkFooter = async () => {
        assert.deepEqual(await evaluate(s => {
          const caption = document.querySelector(s)
          const frame = document.querySelector('.composer-region .composer-frame')
          return {
            below: caption.previousElementSibling === frame && caption.getBoundingClientRect().top >= frame.getBoundingClientRect().bottom,
            centered: getComputedStyle(caption).textAlign === 'center',
            onlyNotice: document.querySelectorAll(s).length === 1 && !document.querySelector('.composer-status-activity, .composer-status-tokens'),
          }
        }, footer), { below: true, centered: true, onlyNotice: true })
      }
      const checkUsage = async () => {
        await click(ring)
        await until(() => visible(usage), 'context usage popover opens')
        assert.ok(await findText(`${usage} dd`, '321 tokens'))
        assert.ok(await findText(`${usage} dd`, '64,000 tokens'))
        assert.ok(await findText(`${usage} dd`, 'Antigravity CLI'))
        assert.equal(await evaluate(s => document.querySelector(s).textContent.includes('模型用量'), usage), false)
        await pressEscape()
        await until(async () => await focusIs(ring) && !await visible(usage), 'context popover closes and restores focus')
      }
      assert.ok(await visible(selectors.model))
      await until(hasRoundStats, 'native stats before enabling ACP')
      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      await until(() => visible(statsToggle), 'stats switch before enabling ACP')
      assert.equal(await evaluate(s => document.querySelector(s).checked, statsToggle), true)
      await click('.settings-nav-item', '连接')
      const section = '[aria-label="Antigravity ACP"]'
      const path = `${section} input[type=text]`
      const toggle = `${section} input[type=checkbox]`
      const confirmation = '.confirmation-dialog'
      const toggleChecked = () => evaluate(s => document.querySelector(s)?.checked, toggle)
      async function openRestartConfirmation(enabled) {
        await until(() => evaluate(s => document.querySelector(s)?.disabled === false, toggle), 'ACP toggle available')
        await evaluate(s => document.querySelector(s).click(), toggle)
        await until(() => findText(`${confirmation} button`, enabled ? '重启并启用' : '重启并关闭'), 'ACP restart confirmation')
        assert.match(await evaluate(s => document.querySelector(s).textContent, `${confirmation} p`), /正在运行的任务可能受影响/)
        assert.equal(await toggleChecked(), !enabled, 'Toggle retains the current mode until restart')
      }
      async function cancelAcpRestart(enabled, useEscape = false) {
        const start = requests.length
        const attempts = acpRestartAttempts.length
        const relaunches = acpRelaunches.length
        await openRestartConfirmation(enabled)
        if (useEscape) {
          await evaluate(() => {
            window.addEventListener('keydown', event => {
              if (event.key === 'Escape') document.body.dataset.escapedPastConfirmation = 'true'
            }, { once: true })
          })
          await pressEscape()
          assert.equal(await evaluate(() => document.body.dataset.escapedPastConfirmation), undefined)
        } else await click(`${confirmation} button`, '取消')
        await until(async () => !await visible(confirmation), 'Cancellation closes only the confirmation')
        assert.equal(await toggleChecked(), !enabled)
        assert.deepEqual(requests.slice(start).filter(request => request.method === 'acp.update'), [])
        assert.equal(acpRestartAttempts.length, attempts)
        assert.equal(acpRelaunches.length, relaunches)
      }
      async function confirmAcpRestart(enabled) {
        const relaunches = acpRelaunches.length
        await openRestartConfirmation(enabled)
        await click(`${confirmation} button`, enabled ? '重启并启用' : '重启并关闭')
        await until(() => acpRelaunches.length === relaunches + 1, 'Relaunch requested after saving ACP selection')
        assert.equal(acpRelaunches.at(-1), enabled)
        assert.equal(await toggleChecked(), !enabled, 'The old renderer does not apply the new selection')
        acpStatus = savedAcpStatus
        await window.loadFile(join(out, 'renderer', 'index.html'))
        await until(() => visible(selectors.composer), 'Renderer loaded after simulated relaunch')
      }
      await until(() => visible(path), 'ACP connection settings')
      assert.equal(await evaluate(s => document.querySelector(s).checked, toggle), false)
      const candidate = join(workspace, 'fake-agy.exe')
      await evaluate(({ selector, candidate }) => {
        const field = document.querySelector(selector)
        field.value = candidate
        field.dispatchEvent(new Event('input', { bubbles: true }))
      }, { selector: path, candidate })
      await click(`${section} button`, '重新检测')
      await until(() => findText(`${section} small`, '检测结果来自当前输入路径。点击保存后生效。'), 'candidate probe remains a draft')
      assert.equal(await evaluate(s => document.querySelector(s).value, path), candidate)
      assert.equal(await evaluate(s => [...document.querySelectorAll(`${s} button`)].find(b => b.textContent.trim() === '保存').disabled, section), false)
      assert.equal(acpStatus.executablePath, undefined)
      await click(`${section} button`, '保存')
      await until(() => findText(`${section} small`, '版本 1.5.20'), 'saved path re-probed')
      assert.equal(acpStatus.executablePath, candidate)
      await cancelAcpRestart(true)
      await openRestartConfirmation(true)
      let failAcpSave
      pendingAcpSave = new Promise((_resolve, reject) => { failAcpSave = reject })
      try {
        await click(`${confirmation} button`, '重启并启用')
        await until(() => acpRestartAttempts.at(-1) === true, 'Confirm starts saving')
        assert.deepEqual(acpRelaunches, [], 'The app stays open while the save is in flight')
        assert.equal(await toggleChecked(), false)
        failAcpSave(new Error('离线测试：保存失败'))
        await until(() => evaluate(s => document.querySelector(s)?.textContent.includes('离线测试：保存失败'), `${section} [role=status]`), 'Save failure is visible')
        assert.deepEqual(acpRelaunches, [])
        assert.equal(await toggleChecked(), false)
      } finally { pendingAcpSave = undefined }
      await confirmAcpRestart(true)
      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      assert.equal(await evaluate(s => document.querySelector(s) !== null, statsToggle), false)
      assert.equal(await readStatsPreference(), null)
      await click(selectors.closeSettings)
      await until(() => findText(`${modeButton} .custom-select-value`, 'Plan'), 'custom Plan mode visible')
      await until(() => titleVisible(acpLegacyTitle), 'saved ACP input title in conversation and sidebar')

      activeScenario = 'Antigravity ACP selection on an untouched draft'
      const draftStart = requests.length
      await startNewTask()
      await until(() => findText(`${modeButton} .custom-select-value`, 'Plan'), 'new ACP thread starts in Plan')
      assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), '')
      await checkQuotaPopover()
      await until(() => findText(quotaTrigger, '36%'), 'Default model quota ring shows the five-hour minimum')
      await checkChoices(reasoningButton, '思考强度', defaultAcpEfforts)
      await click(optionLabel('思考强度'), focusedAcpEffort.name)
      await checkChoices(modelButton, '模型', acpModels)
      await click(optionLabel('模型'), alternateAcpModel.name)
      await until(() => findText(quotaTrigger, '17%'), 'Alternate model quota ring shows the weekly minimum of its group')
      await checkChoices(reasoningButton, '思考强度', alternateAcpEfforts)
      assert.ok(requests.slice(draftStart).some(({ method, params }) =>
        method === 'acp.options' && params?.acpModel === alternateAcpModel.modelId && !params.sessionId),
        'The draft probes the selected model before creating its chat session')
      await click(optionLabel('思考强度'), alternateAcpEffort.name)
      await checkChoices(modelButton, '模型', acpModels, alternateAcpModel)
      await pressEscape()
      await closeChoices('模型')
      await checkChoices(reasoningButton, '思考强度', alternateAcpEfforts, alternateAcpEffort)
      await pressEscape()
      await closeChoices('思考强度')
      assert.deepEqual(requests.slice(draftStart).filter(({ method }) => method === 'chat'), [],
        'Opening and changing ACP draft selectors must not send a prompt')
      await click(modeButton)
      await until(() => visible(list('执行模式')), 'draft execution modes available after capability probe')
      assert.deepEqual(await evaluate(s => [...document.querySelectorAll(s)].map(item => item.textContent.trim()), optionLabel('执行模式')),
        acpModes.map(({ name }) => name))
      assert.ok(await findText(`${list('执行模式')} [aria-selected=true] strong`, 'Plan'), 'Provider probe Default does not override the draft Plan')
      await click(optionLabel('执行模式'), 'Accept edits')
      await until(() => findText(`${modeButton} .custom-select-value`, 'Accept edits'), 'Accept edits selected before the first prompt')
      await setDraft(acpFreshTitle)
      await click(selectors.send)
      await until(() => acceptFreshAcpTitle, 'fresh ACP turn is queued at the fake CLI')
      assert.ok(await findText('.conversation-title strong', '新任务'))
      assert.equal(await visible(titleSkeleton), false)
      const previousReplyGate = resolveAcpReply
      acceptFreshAcpTitle()
      await until(() => titleVisible(acpFreshTitle) && resolveAcpReply !== previousReplyGate, 'fresh ACP title accepted before assistant reply')
      assert.equal(await visible(titleSkeleton), false)
      const runningAcpRequests = requests.filter(({ method }) => method === 'chat').length
      await checkChoices(reasoningButton, '思考强度', alternateAcpEfforts, alternateAcpEffort)
      await click(optionLabel('思考强度'), alternateAcpEfforts[0].name)
      await until(() => findText(`${reasoningButton} .custom-select-value`, alternateAcpEfforts[0].name), 'ACP keeps the next effort selected during generation')
      assert.equal(requests.filter(({ method }) => method === 'chat').length, runningAcpRequests)
      resolveAcpReply()
      await until(() => findText('.conversation-content p', acpReply), 'fresh ACP turn completed')
      assert.ok(await findText(`${reasoningButton} .custom-select-value`, alternateAcpEfforts[0].name), 'ACP next-turn selection survives completion')
      assert.ok(await titleVisible(acpFreshTitle))
      assert.equal(await visible(titleSkeleton), false)

      activeScenario = 'Antigravity ACP default selection and singleton menus'
      await checkChoices(modelButton, '模型', acpModels, alternateAcpModel)
      await click(optionLabel('模型'), defaultAcpModel.name)
      await until(() => findText(`${modelButton} .custom-select-value`, defaultAcpModel.name), 'default model restored')
      await until(() => findText(quotaTrigger, '36%'), 'Restoring the default model restores its quota ring')
      await checkChoices(reasoningButton, '思考强度', defaultAcpEfforts)
      await click(optionLabel('思考强度'), defaultAcpEffort.name)
      await until(() => findText(`${reasoningButton} .custom-select-value`, defaultAcpEffort.name), 'default effort restored')
      await setDraft(acpResetPrompt)
      await click(selectors.send)
      await until(() => findText('.conversation-content p', acpResetReply), 'ACP follow-up applies defaults')
      await checkChoices(modelButton, '模型', [defaultAcpModel])
      await pressEscape()
      await closeChoices('模型')
      await checkChoices(reasoningButton, '思考强度', [defaultAcpEffort])
      await pressEscape()
      await closeChoices('思考强度')

      activeScenario = 'Antigravity ACP history consent and exact selection'
      await click('.thread-row-title', acpLegacyTitle)
      await until(() => titleVisible(acpLegacyTitle), 'previous ACP conversation restored')
      await checkFooter()
      assert.equal(await visible(selectors.model), false)
      assert.equal(await visible('.composer-toolbar select'), false)
      await click(ring)
      await until(() => findText(`${usage} dd`, '等待 Antigravity 上报'), 'unreported context is unavailable')
      assert.equal(await evaluate(s => document.querySelectorAll(s).length, usage + ' .context-window-history'), 0,
        'ACP must not display native request details')
      await pressEscape()
      const chatRequests = () => requests.filter(({ method, params }) => method === 'chat' && params.sessionId === saved.id)
      const historyRequests = () => requests.filter(({ method, params }) => method === 'acp.historyPreview' && params.sessionId === saved.id)
      const beforeLegacyChat = chatRequests().length
      const historyText = '.acp-history-text'
      const historyChoices = '.acp-history-choice'
      const historyConfirm = '.confirmation-dialog .primary-action'
      const historyDialog = '.confirmation-dialog'
      const historyCancel = '.confirmation-dialog button'
      await setDraft('ACP draft')
      await until(() => evaluate(s => document.querySelector(s)?.disabled === false, selectors.send), 'Restored ACP session is ready to send')
      await click(selectors.send)
      await until(() => findText(historyText, acpHistoryText), 'default history preview')
      assert.ok(await evaluate(s => document.querySelector(s).disabled, modeButton))
      assert.ok(await evaluate(s => document.querySelector(s).disabled, ring))
      const stalePreview = pendingSelectedHistory = Promise.withResolvers()
      await click(historyChoices, acpHistoryOptions[1].preview)
      await until(() => !pendingSelectedHistory, 'selection triggers preview refresh')
      assert.deepEqual(historyRequests().at(-1).params.acpHistoryMessageIds, [18])
      assert.ok(await evaluate(s => document.querySelector(s).disabled, historyConfirm), 'Cannot confirm the old preview while the selection loads')
      await click(historyCancel, '取消')
      stalePreview.resolve()
      await until(async () => !await visible(historyDialog), 'historical consent dismissed')
      assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), 'ACP draft')
      assert.equal(chatRequests().length, beforeLegacyChat)
      await click(selectors.send)
      await until(() => findText(historyText, acpHistoryText), 'new consent starts with the default preview')
      assert.equal(await evaluate(s => document.querySelectorAll(s + ' input:checked').length, historyChoices), 0)
      const selectedHistory = legacyHistoryPreview([42])
      await click(historyChoices, acpHistoryOptions[0].preview)
      await until(() => findText(historyText, selectedHistory.text), 'selected history preview shown verbatim')
      assert.deepEqual(historyRequests().at(-1).params.acpHistoryMessageIds, [42])
      assert.deepEqual(await evaluate(s => {
        const element = document.querySelector(s)
        return { font: getComputedStyle(element).fontFamily === getComputedStyle(document.body).fontFamily,
          lines: getComputedStyle(element).whiteSpace, scrollable: element.scrollHeight > element.clientHeight }
      }, historyText), { font: true, lines: 'pre-wrap', scrollable: true })
      assert.equal(chatRequests().length, beforeLegacyChat)
      await click(historyConfirm, '发送历史并继续')
      await until(() => chatRequests().length === beforeLegacyChat + 1, 'confirmed chat sent once')
      assert.deepEqual(chatRequests().at(-1).params.acpHistoryMessageIds, [42])
      assert.equal(chatRequests().at(-1).params.acpHistoryRevision, selectedHistory.revision)
      await until(() => titleVisible(acpAcceptedTitle), 'title arrives before ACP reply')
      assert.equal(await visible(titleSkeleton), false)
      assert.ok(await visible('button[aria-label="停止生成"]'))
      await checkUsage()
      resolveAcpReply()
      await until(() => findText('.conversation-content p', acpReply), 'ACP assistant response')
      await until(() => findText(`${modelButton} .custom-select-value`, 'ACP Fixture Model'), 'reported model')
      assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), '')
      assert.equal(await visible(titleSkeleton), false)
      assert.ok(await titleVisible(acpAcceptedTitle))
      await checkFooter()
      const acpPlacement = () => evaluate(({ modeButton, modelButton, reasoningButton, quotaTrigger, ring, send }) => {
        const controls = [modelButton, reasoningButton, quotaTrigger, send].map(selector => document.querySelector(selector))
        const buttons = controls.map(control => control.getBoundingClientRect())
        const [, reasoning, quota, submit] = buttons
        const context = document.querySelector(ring).getBoundingClientRect()
        return {
          left: Boolean(document.querySelector(modeButton).closest('.composer-toolbar-left')),
          right: controls.every(control => control.closest('.composer-toolbar-right')),
          oneRow: Math.max(...buttons.map(button => button.top)) - Math.min(...buttons.map(button => button.top)) < 5,
          quotaBeforeSend: reasoning.right <= quota.left && quota.right <= submit.left,
          contextBelow: context.top >= submit.bottom && context.bottom <= innerHeight,
          noSelects: document.querySelectorAll('.composer-toolbar select').length === 0,
        }
      }, { modeButton, modelButton, reasoningButton, quotaTrigger, ring, send: selectors.send })
      assert.deepEqual(await acpPlacement(), {
        left: true, right: true, oneRow: true, quotaBeforeSend: true, contextBelow: true, noSelects: true
      })
      await screenshot('40-acp-wide-light-composer')
      await checkChoices(modelButton, '模型', acpModels)
      await click(optionLabel('模型'), alternateAcpModel.name)
      await until(() => focusIs(modelButton), 'model selection restores focus')
      await checkChoices(reasoningButton, '思考强度', alternateAcpEfforts)
      await pressKey('End', 'End', 35)
      await pressKey('Enter', 'Enter', 13)
      await until(() => findText(`${reasoningButton} .custom-select-value`, 'Expansive'), 'dynamic ACP reasoning selected by keyboard')
      await click(modeButton)
      await until(() => visible(list('执行模式')), 'custom ACP execution listbox')
      assert.ok(await findText(`${list('执行模式')} [aria-selected=true] strong`, 'Plan'))
      await pressEscape()
      await until(async () => await focusIs(modeButton) && !await visible(list('执行模式')), 'Escape closes ACP menu and restores focus')
      await pressKey('ArrowDown', 'ArrowDown', 40)
      await pressKey('Home', 'Home', 36)
      await pressKey('Enter', 'Enter', 13)
      await until(() => findText(`${modeButton} .custom-select-value`, 'Default'), 'Default mode selected by keyboard')

      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      await click('button[title="深色模式"]')
      await colorMode('dark', 'dark')
      await click(selectors.closeSettings)
      window.setContentSize(760, 680)
      await until(() => evaluate(() => innerWidth === 760), '760px ACP viewport')
      if (await visible(selectors.sidebar)) {
        await click(await visible('button.sidebar-scrim') ? 'button.sidebar-scrim' : selectors.collapse)
        await until(async () => !(await visible(selectors.sidebar)), 'ACP narrow sidebar collapsed')
      }
      assert.deepEqual(await acpPlacement(), {
        left: true, right: true, oneRow: true, quotaBeforeSend: true, contextBelow: true, noSelects: true
      })
      await checkFooter()
      await screenshot('41-acp-narrow-dark-composer')
      await click(ring)
      await until(() => visible(usage), 'narrow ACP usage popover')
      await screenshot('42-acp-narrow-dark-context-usage')
      await pressEscape()
      await until(async () => !await visible(usage), 'narrow context usage closes before resizing')
      // Exercise a composer as narrow as a split workspace can make it.
      window.setMinimumSize(420, 620)
      window.setContentSize(420, 680)
      await until(() => evaluate(() => innerWidth === 420), '420px approval viewport')
      activeScenario = 'Antigravity ACP binding interruption and manual recovery'
      const historyChatCount = chatRequests().length
      const beforeRecovery = sessions.get(saved.id).messages.length
      const failure = pendingBindingFailure = Promise.withResolvers()
      await setDraft(acpBindingDraft)
      const waitForSend = () => until(() => evaluate(s => document.querySelector(s)?.disabled === false, selectors.send), 'ACP send is ready')
      // Drive the first send independently of CDP hit-testing during the native resize.
      await waitForSend()
      await evaluate(s => document.querySelector(s).click(), selectors.send)
      await until(() => chatRequests().length === historyChatCount + 1, 'bound chat starts without history confirmation')
      assert.equal(await visible(historyDialog), false)
      assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), '')
      const conversationContains = text => evaluate(value => document.querySelector('.conversation-content').textContent.includes(value), text)
      assert.ok(await conversationContains('ACP binding draft'), 'The provisional user message appears before the worker rejects it')
      assert.ok(await visible('button[aria-label="停止生成"]'))
      const previewsBeforeFailure = historyRequests().length
      failure.resolve()
      await until(() => evaluate(s => document.querySelector(s)?.textContent.includes('会话绑定已中断'), footer), 'Chinese binding recovery notice')
      assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), acpBindingDraft)
      assert.equal(await conversationContains('ACP binding draft'), false, 'Rejected optimistic message was removed')
      assert.equal(await conversationContains('Review the current history preview and send again.'), false, 'No generic assistant error bubble')
      assert.equal(await visible('button[aria-label="停止生成"]'), false)
      assert.equal(await visible(historyDialog), false)
      assert.equal(sessions.get(saved.id).messages.length, beforeRecovery)
      assert.equal(chatRequests().length, historyChatCount + 1, 'The renderer does not automatically retry')
      assert.equal(historyRequests().length, previewsBeforeFailure)
      await checkUsage()

      await waitForSend()
      await click(selectors.send)
      const freshHistory = legacyHistoryPreview([])
      await until(() => findText(historyText, freshHistory.text), 'manual send shows the new binding interruption preview')
      assert.ok(freshHistory.text.includes(acpBindingReason))
      assert.deepEqual(historyRequests().at(-1).params.acpHistoryMessageIds, [])
      assert.equal(chatRequests().length, historyChatCount + 1, 'Reviewing the new preview cannot send a prompt')
      await click(historyConfirm, '发送历史并继续')
      await until(() => findText('.conversation-content p', acpBindingReply), 'manually confirmed chat completed')
      assert.equal(chatRequests().length, historyChatCount + 2, 'Confirming recovery sends exactly once')
      assert.deepEqual(chatRequests().at(-1).params.acpHistoryMessageIds, [])
      assert.equal(chatRequests().at(-1).params.acpHistoryRevision, freshHistory.revision)
      assert.equal(sessions.get(saved.id).messages.length, beforeRecovery + 2)
      assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), '')

      activeScenario = 'Antigravity ACP narrow approval and CLI crash'
      await setDraft('ACP crash draft')
      await waitForSend()
      await click(selectors.send)
      await until(() => findText('.inline-approval-tag', 'Antigravity'), 'ACP tagged approval')
      await until(() => visible('button[aria-label="停止生成"]'), 'stop active while ACP waits for approval')
      for (const selector of [modeButton, modelButton]) {
        assert.ok(await evaluate(s => document.querySelector(s).disabled, selector))
      }
      assert.equal(await evaluate(s => document.querySelector(s).disabled, reasoningButton), false)
      assert.equal(await visible(titleSkeleton), false)

      const card = '.inline-approval-card'
      const preview = `${card} .inline-approval-preview`
      const allow = `${card} button[title="仅允许本次调用 (Enter)"]`
      const deny = `${card} button[title="拒绝此次操作 (Esc)"]`
      const explain = `${card} button[title="拒绝并附带原因指导 AI"]`
      const expand = `${card} .inline-approval-expand`
      const approvalDecision = id => requests.find(({ method, params }) => method === 'agent.approve' && params.approvalId === id)?.params
      const checkApprovalBounds = () => evaluate(selector => {
        const card = document.querySelector(selector)
        const { left, right } = card.getBoundingClientRect()
        const children = [...card.querySelectorAll('header, strong, pre, input, footer, button')]
        return children.flatMap(el => {
          const rect = el.getBoundingClientRect()
          return rect.left < left || rect.right > right || el.scrollWidth > el.clientWidth + 1
            ? [`${el.className}: ${rect.left}–${rect.right}, ${el.scrollWidth}/${el.clientWidth}`] : []
        })
      }, card)

      await until(() => evaluate(s => document.querySelector(s)?.textContent, preview), 'ACP command preview')
      await screenshot('43-acp-narrow-command-approval')
      assert.deepEqual(await checkApprovalBounds(), [], 'Command title, preview and actions fit within the approval card')
      assert.ok(await findText(`${card} strong`, '请求批准执行命令'))
      assert.equal(await evaluate(s => document.querySelector(s).textContent, preview), approvalCommand)
      assert.ok(await evaluate(s => {
        const el = document.querySelector(s)
        el.scrollTop = el.scrollHeight
        return el.scrollTop > 0 && el.scrollTop + el.clientHeight >= el.scrollHeight - 1
      }, preview), 'The complete wrapped command can be scrolled into view')
      assert.equal(await visible(`${card} button.secondary`), false)
      for (const button of [allow, deny, explain, expand]) await controlPoint(button, undefined, true)
      await click(expand)
      assert.deepEqual(JSON.parse(await evaluate(s => document.querySelector(s).textContent, preview)), approvalArgs)
      assert.deepEqual(await checkApprovalBounds(), [], 'Expanded arguments also fit')
      await click(allow)
      await until(() => approvalDecision('visual-acp-allow'), 'ACP allow decision sent')
      assert.deepEqual(approvalDecision('visual-acp-allow'), { approvalId: 'visual-acp-allow', approved: true })

      await until(() => findText(preview, approvalTitle), 'ACP title-only command preview')
      assert.deepEqual(await checkApprovalBounds(), [], 'Title-only approval also fits')
      await click(explain)
      await until(() => focusIs(`${card} input`), 'Deny reason field receives focus')
      assert.deepEqual(await checkApprovalBounds(), [], 'Deny reason and actions fit within the approval card')
      await click(`${card} button`, '取消')
      await click(deny)
      await until(() => approvalDecision('visual-acp-deny'), 'ACP deny decision sent')
      assert.deepEqual(approvalDecision('visual-acp-deny'), { approvalId: 'visual-acp-deny', approved: false })

      window.setContentSize(760, 680)
      await until(() => evaluate(() => innerWidth === 760), '760px ACP viewport restored')
      window.setMinimumSize(760, 620)
      await until(() => visible(preview), 'Last approval is visible before the simulated crash')
      await checkUsage()
      resolveAcpCrash()
      await until(async () => !await visible('.inline-approval-tag') && !await visible('button[aria-label="停止生成"]'), 'ACP crash clears approval and active state')
      await until(() => evaluate(s => document.querySelector(s).value === 'ACP crash draft', selectors.composer), 'ACP crash restores draft')
      window.setContentSize(1360, 880)
      await until(() => evaluate(() => innerWidth === 1360), 'ACP restored wide viewport')
      if (!await visible(selectors.settings)) {
        await click(selectors.restore)
        await until(() => visible(selectors.settings), 'settings available in restored sidebar')
      }
      await click(selectors.settings)
      await click('.settings-nav-item', '连接')
      await cancelAcpRestart(false, true)
      await confirmAcpRestart(false)
      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      await until(() => visible(statsToggle), 'stats switch restored')
      assert.equal(await evaluate(s => document.querySelector(s).checked, statsToggle), true)
      await click(selectors.closeSettings)
      await until(() => visible(selectors.model), 'native model picker restored')
      assert.equal(await visible(modeButton), false)
      assert.equal(await visible(quotaTrigger), false)
      assert.equal(await visible(titleSkeleton), false)
      await until(hasRoundStats, 'native stats restored')

      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      await evaluate(s => document.querySelector(s).click(), statsToggle)
      assert.equal(await readStatsPreference(), 'false')
      await click('.settings-nav-item', '连接')
      acpQuotaSnapshot = acpQuotaUnavailable
      await confirmAcpRestart(true)
      await click(selectors.settings)
      await click('.settings-nav-item', '连接')
      await click(selectors.closeSettings)
      await until(() => findText(`${modeButton} .custom-select-value`, 'Plan'), 'ACP picker restored after relaunch')
      await checkFooter()
      assert.equal(await readStatsPreference(), 'false')
      await until(() => visible(quotaTrigger), 'quota trigger is available after re-enabling ACP')
      await click(quotaTrigger)
      await until(() => findText(`${quotaPopover} [data-acp-quota-status]`, acpQuotaUnavailable.detail), 'Unavailable quota explains the empty state')
      assert.ok(await findText(quotaTrigger, '—'), 'An unavailable snapshot leaves the ring percentage unknown')
      await pressEscape()
      await until(async () => !await visible(quotaPopover), 'Unavailable quota popover closes')

      await click(selectors.settings)
      await click('.settings-nav-item', '连接')
      await confirmAcpRestart(false)
      await click(selectors.settings)
      await click('.settings-nav-item', '外观')
      await until(() => visible(statsToggle), 'stats switch restored with preference off')
      assert.equal(await evaluate(s => document.querySelector(s).checked, statsToggle), false)
      await click(selectors.closeSettings)
      await until(() => visible(selectors.model), 'native picker restored with stats preference off')
      assert.equal(await hasRoundStats(), false)
      assert.ok(await titleVisible(acpAcceptedTitle))
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      console.log('PASS: ACP restart, model preferences and quota, exact history consent and cancellation, binding interruption and manual recovery, narrow approvals and crash recovery')
      return
    }
    activeScenario = 'inline context compaction'
    await compactionScenario()
    if (onlyCompaction) {
      activeScenario = 'Composer and project context usage'
      await contextUsageScenario()
      assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
      assert.deepEqual(windowCloseRequests, [], 'Fixture window received a close request')
      return
    }
    activeScenario = 'Composer slash command menu'
    await slashCommandMenuScenario()
    activeScenario = 'wide and narrow layout and picker smoke checks'
    await screenshot('01-wide-light-chat')
    await layout('wide light chat', [selectors.composer, selectors.send, selectors.model, `${selectors.collapse}, ${selectors.restore}`])

    await click(selectors.collapse)
    await until(async () => !(await visible(selectors.sidebar)), 'sidebar collapsed')
    await screenshot('02-wide-sidebar-collapsed')
    await layout('wide collapsed', [selectors.composer, selectors.send, `${selectors.collapse}, ${selectors.restore}`])
    await click(selectors.restore)
    await until(() => visible(selectors.sidebar), 'sidebar restored')
    await layout('wide sidebar restored', [selectors.composer, selectors.send, selectors.collapse])
    await screenshot('03-wide-sidebar-restored')
    activeScenario = 'settings footer and workbench navigation'
    await settingsFooterScenario()
    activeScenario = 'wide and narrow layout and picker smoke checks'

    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'no-preference' },
    ] })
    await until(() => evaluate(() => matchMedia('(prefers-reduced-motion: no-preference)').matches),
      'panel motion preference applies')
    await click('button[aria-label="查看代码更改"]')
    await until(() => evaluate(() => {
      const panel = document.querySelector('.git-panel')
      return Boolean(panel?.classList.contains('side-panel-enter-active') &&
        getComputedStyle(panel).transitionProperty.includes('transform'))
    }), 'work panel enters with a slide transition')
    await until(() => findText('.diff-card-filename', 'desktop.ts'), 'fixture Git changes')
    await screenshot('04-wide-work-panel')
    await layout('wide work panel', [selectors.composer, selectors.send, 'button[aria-label="关闭 Git 面板"]'])
    const overlap = await evaluate(() => document.querySelector('.workspace-main').getBoundingClientRect().right -
      document.querySelector('.git-panel').getBoundingClientRect().left)
    assert.ok(overlap <= 1, `Work panel covers ${overlap}px of the chat column`)
    await click('button[aria-label="关闭 Git 面板"]')
    await until(() => evaluate(() => {
      const panel = document.querySelector('.git-panel')
      if (!panel?.classList.contains('side-panel-leave-active')) return false
      const style = getComputedStyle(panel)
      return style.transitionProperty.includes('transform') && style.transform !== 'none'
    }), 'work panel leaves with a slide transition')
    await until(async () => !(await visible('.git-panel')), 'work panel closed')
    console.log('PASS: work panel slides and fades on open and close')
    await cdp('Emulation.setEmulatedMedia', { features: [
      { name: 'prefers-color-scheme', value: 'light' }, { name: 'prefers-reduced-motion', value: 'reduce' },
    ] })
    await until(() => evaluate(() => matchMedia('(prefers-reduced-motion: reduce)').matches),
      'panel motion preference restores reduced motion')

    await appMenuScenario('18-wide-application-menu')
    await searchScenario()
    await projectScenario()
    activeScenario = 'Composer and project context usage'
    await contextUsageScenario()
    activeScenario = 'conversation browser'
    await browserScenario()
    activeScenario = 'wide and narrow layout and picker smoke checks'

    await startNewTask()
    await until(() => visible('.empty-state h1'), 'new-task welcome')
    await until(() => focusIs(selectors.composer), 'new task focuses composer')
    await screenshot('05-wide-light-empty')
    assert.equal(await evaluate(s => document.querySelector(s).querySelector('svg, img') !== null, selectors.model),
      false, 'Composer model trigger contains only text')
    await welcome('wide light empty')
    await welcomeProjectSelection()
    await layout('wide light empty', [selectors.composer, selectors.send, selectors.model])

    await click(selectors.model)
    await openModelList()
    await until(() => findText(pickerOption, modelName(fastModel)), 'model choice')
    await screenshot('06-wide-model-menu')
    await layout('model menu', [selectors.modelDialog, selectedOption])
    await closeModelByKeyboard('wide model menu')

    await click(selectors.settings)
    await until(() => visible('.settings-content .settings-row'), 'general settings')
    await screenshot('07-wide-light-settings')
    await standaloneTop('wide settings', { inlineHeadingDrag: true })
    await layout('general settings', [selectors.closeSettings, 'button[aria-label="外观"]'])
    await click('button[aria-label="外观"]')
    await click('button[title="深色模式"]')
    await colorMode('dark', 'dark')
    // Let the explicit color switch reach Electron's native compositor.
    await delay(250)
    const darkSettings = await screenshot('08-wide-dark-settings')
    await settingsLegibility('wide dark settings', darkSettings)
    await click(selectors.closeSettings)
    await until(() => visible('.empty-state h1'), 'return to new-task welcome')
    await screenshot('09-wide-dark-empty')
    await welcome('wide dark empty')
    await layout('wide dark empty', [selectors.composer, selectors.send, selectors.model])
    await click('.thread-row', other.title)
    await until(() => findText('.conversation-title strong', other.title), 'global conversation title')
    await conversationProject(null)
    await click('.thread-row', sessionTitle)
    await until(() => findText('.conversation-content h3', reply), 'dark chat transcript')
    assert.ok(!(await visible('.composer-project-btn')), 'Project selector is hidden once the task has messages')
    await conversationProject(projectName)
    await screenshot('10-wide-dark-chat')
    await layout('wide dark chat', [selectors.composer, selectors.send, selectors.model])

    window.setContentSize(760, 680)
    await until(() => evaluate(() => innerWidth === 760), '760px native viewport')
    if (await visible(selectors.sidebar)) {
      await click(await visible('button.sidebar-scrim') ? 'button.sidebar-scrim' : selectors.collapse)
      await until(async () => !(await visible(selectors.sidebar)), 'narrow sidebar collapsed')
    }
    await conversationProject(projectName)
    await screenshot('11-narrow-dark-chat')
    await layout('narrow dark chat', [selectors.composer, selectors.send, selectors.model, selectors.restore])
    try {
      await click(selectors.restore)
    } catch (error) {
      // Preserve the click failure but continue recording the other scenarios.
      checks.push(`narrow sidebar restore: ${error.message}`)
      await pressKey('b', 'KeyB', 66, process.platform === 'darwin' ? 4 : 2)
    }
    await until(() => visible(selectors.sidebar), 'narrow sidebar opened')
    await screenshot('12-narrow-sidebar-open')
    await layout('narrow sidebar open', [selectors.collapse])
    if (await visible('button.sidebar-scrim')) {
      await click('button.sidebar-scrim')
      await until(async () => !(await visible('button.sidebar-scrim')), 'narrow sidebar scrim closed')
    }
    await startNewTask()
    await until(() => visible('.empty-state h1'), 'narrow new-task welcome')
    await screenshot('13-narrow-dark-empty')
    await welcome('narrow dark empty')
    await layout('narrow dark empty', [selectors.composer, selectors.send, selectors.model, `${selectors.collapse}, ${selectors.restore}`])
    await click(selectors.composer)
    await cdp('Input.insertText', { text: '离线输入与焦点检查' })
    assert.equal(await evaluate(s => document.querySelector(s).value, selectors.composer), '离线输入与焦点检查')
    assert.equal(await evaluate(s => document.querySelector(s).disabled, selectors.send), false)
    await click(selectors.model)
    await until(() => visible(selectors.modelDialog), 'narrow model menu')
    await screenshot('14-narrow-model-menu')
    await layout('narrow model menu', [selectors.modelDialog])
    await closeModelByKeyboard('narrow model menu')
    await click(selectors.model)
    await openModelList()
    await click(pickerOption, modelName(fastModel))
    await until(() => evaluate((s, name) => document.querySelector(s)?.textContent.includes(name),
      selectors.modelHeader, modelName(fastModel)), 'mouse selection returns to the main panel with the fast model')
    await closeModelByKeyboard('narrow model selection')
    await until(() => showsModel(fastModel), 'model selection updates the closed trigger')

    if (!await visible(selectors.settings)) await click(selectors.restore)
    await click(selectors.settings)
    await until(() => visible('button[aria-label="外观"]'), 'narrow settings appearance navigation')
    await click('button[aria-label="外观"]')
    await click('button[title="跟随系统设置"]')
    const systemLight = await colorMode('system', 'light')
    const systemLightImage = await screenshot('15-narrow-system-light-settings')
    await layout('narrow settings', ['button[title="跟随系统设置"]', selectors.closeSettings])
    await standaloneTop('narrow settings', { inlineHeadingDrag: false })
    await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'dark' }, { name: 'prefers-reduced-motion', value: 'reduce' }] })
    const systemDark = await colorMode('system', 'dark')
    const systemDarkImage = await screenshot('16-narrow-system-dark-settings')
    await settingsLegibility('narrow system dark settings', systemDarkImage)
    assert.equal(systemLight.preference, false)
    assert.equal(systemDark.preference, true)
    const lightness = [panelLightness(systemLightImage), panelLightness(systemDarkImage)]
    assert.ok(lightness[0] >= 180 && lightness[1] <= 100, `Rendered settings must switch palettes with the system: ${lightness}`)
    await click(selectors.closeSettings)
    await until(() => visible('.empty-state h1'), 'return to narrow new-task welcome')
    await screenshot('17-narrow-system-dark-empty')
    await welcome('narrow system dark empty')
    await layout('narrow system dark empty', [selectors.composer, selectors.send])
    if (await visible(selectors.sidebar)) {
      await click(await visible('button.sidebar-scrim') ? 'button.sidebar-scrim' : selectors.collapse)
      await until(async () => !(await visible(selectors.sidebar)), 'sidebar collapses for compact application navigation')
    }
    await narrowArchivedSettingsScenario()
    assert.ok(requests.some(({ method }) => method === 'session.get'), 'Saved chat must go through real preload')
    assert.ok(requests.some(({ method, params }) => method === 'model.switch' && params?.model === models[1]), 'Model selection must reach fixture IPC')
    activeScenario = 'model selection, draft preferences and session scope'
    await modelSelectionScenario()
    activeScenario = 'conversation timeline'
    const longSession = await timelineAndReasoningScenario()
    activeScenario = 'model/reasoning panel overview and list layout'
    await reasoningPickerScenario(longSession)
  } catch (error) {
    await screenshot('failure').catch(() => { })
    const screen = await evaluate(() => document.body.innerText.slice(0, 1800)).catch(() => '')
    console.error('Fixture screen:', screen, '\nFixture errors:', { errors, unexpected, networkAttempts, checks, windowCloseRequests })
    throw error
  } finally {
    window.destroy()
  }
  assert.deepEqual({ checks, errors, unexpected, networkAttempts }, { checks: [], errors: [], unexpected: [], networkAttempts: [] })
  assert.deepEqual(windowCloseRequests, [], 'Fixture window received a close request')
  console.log('PASS: renderer layouts, welcome content, hit testing, input and keyboard focus, theme, no network requests')
  console.log('PASS: application menu, conversation search, create project, and conversation browser regressions')
}
