import { createHash } from 'node:crypto'
import { lstat, mkdtemp, open, readdir, rmdir, unlink } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import type { DesktopUpdateCheckResult, DesktopUpdateState } from '../shared/desktop-update.js'
import { readExpandedAssetDigest, readSha256 } from './desktop-update-github.js'

const REPOSITORY = 'umr-xiaomai/SeekClaw'
const RELEASES_API = `https://api.github.com/repos/${REPOSITORY}/releases`
const GITHUB_ORIGIN = 'https://github.com'
const RELEASE_PATH = `/${REPOSITORY}/releases`
const RELEASE_PAGE = `${GITHUB_ORIGIN}${RELEASE_PATH}`
const DOWNLOAD_ROOT = `${RELEASE_PAGE}/download`
const DOWNLOAD_ORIGINS = new Set([
  'https://release-assets.githubusercontent.com',
  'https://objects.githubusercontent.com'
])
const REDIRECTS = new Set([301, 302, 303, 307, 308])
const MAX_REDIRECTS = 4
const PAGE_SIZE = 100
const MAX_PAGES = 3
const MAX_METADATA_BYTES = 2 * 1024 * 1024
const MAX_INSTALLER_BYTES = 1024 * 1024 * 1024
const STAGE_PREFIX = 'seekclaw-update-'
const STAGE_PATTERN = /^seekclaw-update-[a-zA-Z0-9]{6}$/
const INSTALLER_PATTERN = /^SeekClaw-Setup-([\d.]+)-win-x64\.exe$/
const STALE_STAGE_MS = 24 * 60 * 60_000
const TRANSIENT_CLEANUP_ERRORS = new Set(['EACCES', 'EBUSY', 'EPERM'])
const VERSION_PATTERN = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/

type Version = [number, number, number]
type Fetch = (url: string, init: RequestInit) => Promise<Response>

interface ReleaseAsset {
  version: string
  versionParts: Version
  filename: string
  url: string
  // The web fragment has rounded sizes only. Its asset uses the GET Content-Length.
  size?: number
  sha256: string
}

export interface PreparedDesktopInstaller {
  readonly path: string
  readonly version: string
  readonly signal: AbortSignal
  /** Claim the installer before initiating app quit. Once claimed, the handler owns file and directory cleanup. */
  takeOwnership(): boolean
}

export interface DesktopUpdaterOptions {
  currentVersion: string
  onState: (state: DesktopUpdateState) => void
  requestInstall: (installer: PreparedDesktopInstaller) => void | Promise<void>
  /** Transport must expose the Location header on manual redirects. Defaults to Node fetch. */
  fetch?: Fetch
  tempDirectory?: string
  timings?: Partial<{
    initialDelayMs: number
    checkTimeoutMs: number
    checkFailureDelayMs: number
    checkSuccessDelayMs: number
    downloadIdleTimeoutMs: number
    downloadTimeoutMs: number
  }>
}

interface InstallAttempt {
  controller: AbortController
  accepted: boolean
  done: Promise<void>
}

function parseVersion(text: string): Version | undefined {
  const match = VERSION_PATTERN.exec(text)
  if (!match || match[0] !== text) return
  const parts: Version = [Number(match[1]), Number(match[2]), Number(match[3])]
  if (parts.every(Number.isSafeInteger)) return parts
}

function compareVersions(a: Version, b: Version): number {
  return a[0] - b[0] || a[1] - b[1] || a[2] - b[2]
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function readRelease(value: unknown, current: Version): ReleaseAsset | undefined {
  if (!isRecord(value) || value.draft !== false || value.prerelease !== false) return
  if (typeof value.tag_name !== 'string' || !value.tag_name.startsWith('desktop-v')) return
  const version = value.tag_name.slice('desktop-v'.length)
  const versionParts = parseVersion(version)
  if (!versionParts || compareVersions(versionParts, current) <= 0 || !Array.isArray(value.assets)) return

  const filename = `SeekClaw-Setup-${version}-win-x64.exe`
  const url = `${DOWNLOAD_ROOT}/desktop-v${version}/${filename}`
  const matches = value.assets.filter((asset: unknown) => isRecord(asset) && asset.name === filename)
  const asset: unknown = matches[0]
  if (matches.length !== 1 || !isRecord(asset) || asset.state !== 'uploaded' || asset.browser_download_url !== url) return
  const { size, digest } = asset
  if (typeof size !== 'number' || !Number.isSafeInteger(size) || size <= 0 || size > MAX_INSTALLER_BYTES) return
  const sha256 = readSha256(digest)
  if (!sha256) return
  return { version, versionParts, filename, url, size, sha256 }
}

async function removeStage(directory: string, path?: string, retries = 0): Promise<void> {
  for (let attempt = 0; ; attempt++) {
    try {
      if (path) await unlink(path).catch(ignoreMissingPath)
      await rmdir(directory).catch(ignoreMissingPath)
      return
    } catch (error) {
      const code = (error as NodeJS.ErrnoException).code
      if (attempt >= retries || !code || !TRANSIENT_CLEANUP_ERRORS.has(code)) return
      await delay(25 * 2 ** attempt)
    }
  }
}

function ignoreMissingPath(error: NodeJS.ErrnoException): void {
  if (error.code !== 'ENOENT') throw error
}

async function pruneOldStages(root: string, current: Version): Promise<void> {
  const staleBefore = Date.now() - STALE_STAGE_MS
  for (const entry of await readdir(root, { withFileTypes: true })) {
    if (!entry.isDirectory() || !STAGE_PATTERN.test(entry.name)) continue
    const directory = join(root, entry.name)
    try {
      const info = await lstat(directory)
      if (!info.isDirectory()) continue
      const stale = info.mtimeMs < staleBefore
      const files = await readdir(directory, { withFileTypes: true })
      if (files.length === 0 && stale) await removeStage(directory)
      const file = files[0]
      if (files.length !== 1 || !file?.isFile()) continue
      const version = INSTALLER_PATTERN.exec(file.name)?.[1]
      const parts = version && parseVersion(version)
      if (parts && (stale || compareVersions(parts, current) <= 0)) {
        await removeStage(directory, join(directory, file.name))
      }
    } catch {
      // A stage can disappear while the scan is in progress.
    }
  }
}

function unrefTimeout(callback: () => void, ms: number): ReturnType<typeof setTimeout> {
  const timer = setTimeout(callback, ms)
  timer.unref()
  return timer
}

function untilAborted<T>(work: Promise<T>, signal: AbortSignal): Promise<T> {
  return new Promise((resolveWork, rejectWork) => {
    const onAbort = () => {
      signal.removeEventListener('abort', onAbort)
      rejectWork(signal.reason)
    }
    signal.addEventListener('abort', onAbort, { once: true })
    void work.then(resolveWork, rejectWork).finally(() => signal.removeEventListener('abort', onAbort))
    if (signal.aborted) onAbort()
  })
}

function cancelBody(response: Response): void {
  void response.body?.cancel().catch(() => {})
}

async function* responseBytes(response: Response, signal: AbortSignal): AsyncGenerator<Uint8Array> {
  if (!response.body) throw new Error('Missing response body')
  const reader = response.body.getReader()
  try {
    while (true) {
      signal.throwIfAborted()
      const { done, value } = await untilAborted(reader.read(), signal)
      if (done) return
      if (value.byteLength > 0) yield value
    }
  } finally {
    // Cancellation can remain pending when the underlying transport is stuck.
    void reader.cancel().catch(() => {})
    reader.releaseLock()
  }
}

async function readMetadataText(response: Response, signal: AbortSignal): Promise<string> {
  const length = response.headers.get('content-length')
  if (response.status !== 200 || (length !== null && Number(length) > MAX_METADATA_BYTES)) {
    cancelBody(response)
    throw new Error('Unexpected releases response')
  }
  const body = Buffer.allocUnsafe(MAX_METADATA_BYTES)
  let size = 0
  for await (const chunk of responseBytes(response, signal)) {
    if (size + chunk.byteLength > MAX_METADATA_BYTES) throw new Error('Releases response too large')
    body.set(chunk, size)
    size += chunk.byteLength
  }
  return new TextDecoder('utf-8', { fatal: true }).decode(body.subarray(0, size))
}

async function readMetadata(response: Response, signal: AbortSignal): Promise<unknown[]> {
  const data: unknown = JSON.parse(await readMetadataText(response, signal))
  if (!Array.isArray(data) || data.length > PAGE_SIZE) throw new Error('Invalid releases response')
  return data
}

function parseHeaderInteger(text: string | null): number | undefined {
  if (text === null || !/^\d+$/.test(text)) return
  const value = Number(text)
  if (Number.isSafeInteger(value)) return value
}

function parseRetryAfter(header: string | null, now: number): number {
  const seconds = parseHeaderInteger(header)
  if (seconds !== undefined) {
    const time = now + seconds * 1000
    return Number.isSafeInteger(time) ? time : 0
  }
  // HTTP-date (IMF-fixdate).
  if (header && /^[A-Z][a-z]{2}, \d{2} [A-Z][a-z]{2} \d{4} \d{2}:\d{2}:\d{2} GMT$/.test(header)) {
    return Date.parse(header) || 0
  }
  return 0
}

export class DesktopUpdater {
  private readonly current: Version | undefined
  private readonly tempDirectory: string
  private readonly fetch: Fetch
  private readonly timings: Required<NonNullable<DesktopUpdaterOptions['timings']>>
  private state: DesktopUpdateState = 'hidden'
  private candidate?: ReleaseAsset
  private apiRateLimitedUntil = 0
  private timer?: ReturnType<typeof setTimeout>
  private refresh?: { controller: AbortController; result: Promise<DesktopUpdateCheckResult> }
  private attempt?: InstallAttempt
  private started = false
  private disposed = false
  private disposal?: Promise<void>

  constructor(private readonly options: DesktopUpdaterOptions) {
    this.current = parseVersion(options.currentVersion)
    this.tempDirectory = resolve(options.tempDirectory ?? tmpdir())
    this.fetch = options.fetch ?? globalThis.fetch.bind(globalThis)
    this.timings = {
      initialDelayMs: 5_000,
      checkTimeoutMs: 5_000,
      checkFailureDelayMs: 30 * 60_000,
      checkSuccessDelayMs: 4 * 60 * 60_000,
      downloadIdleTimeoutMs: 30_000,
      downloadTimeoutMs: 2 * 60 * 60_000,
      ...options.timings
    }
  }

  start(): void {
    if (this.started || this.disposed || !this.current) return
    this.started = true
    this.schedule(this.timings.initialDelayMs)
    // The installed app already holds its single-instance lock at this point.
    void pruneOldStages(this.tempDirectory, this.current).catch(() => {})
  }

  status(): DesktopUpdateState {
    return this.state
  }

  check(): Promise<DesktopUpdateCheckResult> {
    if (this.disposed) return Promise.resolve('failed')
    if (this.attempt || this.state === 'installing') return Promise.resolve('busy')
    if (!this.current) return Promise.resolve('unsupported')
    if (this.refresh) return this.refresh.result

    this.clearTimer()
    const controller = new AbortController()
    const current = this.current
    const result = Promise.resolve().then(() => this.checkReleases(current, controller))
    this.refresh = { controller, result }
    return result
  }

  install(): Promise<void> {
    if (this.attempt) return this.attempt.done
    const asset = this.candidate
    if (this.disposed || !asset || (this.state !== 'available' && this.state !== 'failed')) {
      return Promise.resolve()
    }
    const attempt: InstallAttempt = {
      controller: new AbortController(),
      accepted: false,
      done: Promise.resolve().then(() => this.prepareInstaller(asset, attempt))
    }
    this.attempt = attempt
    this.clearTimer()
    this.refresh?.controller.abort()
    this.setState('downloading')
    return attempt.done
  }

  dispose(): Promise<void> {
    if (this.disposal) return this.disposal
    this.disposed = true
    this.state = 'hidden'
    this.clearTimer()
    this.refresh?.controller.abort()
    if (this.attempt && !this.attempt.accepted) {
      this.attempt.controller.abort()
      this.disposal = this.attempt.done
    } else {
      // The handler may be waiting for app quit; ownership already moved to it.
      this.disposal = Promise.resolve()
    }
    return this.disposal
  }

  private setState(state: DesktopUpdateState): void {
    if (this.disposed || this.state === state) return
    this.state = state
    try {
      this.options.onState(state)
    } catch {
      // The window can close independently of the updater.
    }
  }

  private clearTimer(): void {
    clearTimeout(this.timer)
    this.timer = undefined
  }

  private schedule(delay: number): void {
    if (this.disposed || this.timer || this.refresh || this.attempt || this.state === 'installing') return
    this.timer = unrefTimeout(() => {
      this.timer = undefined
      void this.check()
    }, delay)
  }

  private async request(url: string, accept: string, signal: AbortSignal): Promise<Response> {
    signal.throwIfAborted()
    const response = await untilAborted(this.fetch(url, {
      signal,
      credentials: 'omit',
      redirect: 'manual',
      referrerPolicy: 'no-referrer',
      cache: 'no-store',
      headers: { Accept: accept, 'User-Agent': 'SeekClaw-Desktop-Updater' }
    }).then((result) => {
      if (signal.aborted) cancelBody(result)
      return result
    }), signal)
    if (signal.aborted || response.redirected || (response.url && response.url !== url)) {
      cancelBody(response)
      throw new Error('Unexpected response URL')
    }
    return response
  }

  private useWebFallback(response: Response): boolean {
    const now = Date.now()
    if (response.status === 403 || response.status === 429) {
      const retryAfter = parseRetryAfter(response.headers.get('retry-after'), now)
      const exhausted = response.headers.get('x-ratelimit-remaining') === '0'
      if (exhausted || response.status === 429 || retryAfter > now) {
        const reset = exhausted ? (parseHeaderInteger(response.headers.get('x-ratelimit-reset')) ?? 0) * 1000 : 0
        const until = Math.max(retryAfter, Number.isSafeInteger(reset) ? reset : 0)
        if (until > now) this.apiRateLimitedUntil = until
        return true
      }
    }
    return response.status === 408 || (response.status >= 500 && response.status <= 599)
  }

  private async checkWebRelease(current: Version, signal: AbortSignal): Promise<ReleaseAsset | undefined> {
    const response = await this.request(`${RELEASE_PAGE}/latest`, 'text/html', signal)
    cancelBody(response)
    const location = response.headers.get('location') ?? ''
    // GitHub's latest release redirect identifies a published, non-prerelease tag.
    const tagPrefix = `${RELEASE_PATH}/tag/desktop-v`
    const path = location.startsWith(GITHUB_ORIGIN) ? location.slice(GITHUB_ORIGIN.length) : location
    const version = response.status === 302 && path.startsWith(tagPrefix) ? path.slice(tagPrefix.length) : ''
    const versionParts = parseVersion(version)
    if (!versionParts) throw new Error('Latest release is not a stable desktop release')

    const tag = `desktop-v${version}`
    const filename = `SeekClaw-Setup-${version}-win-x64.exe`
    const url = `${DOWNLOAD_ROOT}/${tag}/${filename}`
    const assets = await this.request(`${RELEASE_PAGE}/expanded_assets/${tag}`, 'text/html', signal)
    const contentType = assets.headers.get('content-type')?.split(';', 1)[0]
    if (contentType?.trim().toLowerCase() !== 'text/html') {
      cancelBody(assets)
      throw new Error('Unexpected release assets content type')
    }
    const sha256 = readExpandedAssetDigest(await readMetadataText(assets, signal), url.slice(GITHUB_ORIGIN.length))
    if (this.candidate) {
      const comparison = compareVersions(this.candidate.versionParts, versionParts)
      // /latest can point to an earlier release. Keep any known REST size for the same file.
      if (comparison > 0 || (comparison === 0 && this.candidate.sha256 === sha256)) return this.candidate
    }
    if (compareVersions(versionParts, current) > 0) return { version, versionParts, filename, url, sha256 }
  }

  private async checkReleases(current: Version, controller: AbortController): Promise<DesktopUpdateCheckResult> {
    const deadline = performance.now() + this.timings.checkTimeoutMs
    const timeout = unrefTimeout(() => controller.abort(), this.timings.checkTimeoutMs)
    let nextDelay = this.timings.checkFailureDelayMs
    try {
      let candidate: ReleaseAsset | undefined
      let webFallback = Date.now() < this.apiRateLimitedUntil
      for (let page = 1; page <= MAX_PAGES && !webFallback; page++) {
        const url = `${RELEASES_API}?per_page=${PAGE_SIZE}&page=${page}`
        const response = await this.request(url, 'application/vnd.github+json', controller.signal)
        if (this.useWebFallback(response)) {
          cancelBody(response)
          webFallback = true
          break
        }
        const releases = await readMetadata(response, controller.signal)
        for (const entry of releases) {
          const release = readRelease(entry, current)
          if (release && (!candidate || compareVersions(release.versionParts, candidate.versionParts) > 0)) {
            candidate = release
          }
        }
        if (releases.length < PAGE_SIZE || performance.now() >= deadline) break
      }
      if (webFallback && performance.now() < deadline) candidate = await this.checkWebRelease(current, controller.signal)
      if (performance.now() >= deadline) throw new Error('Release check timed out')
      controller.signal.throwIfAborted()
      nextDelay = this.timings.checkSuccessDelayMs
      this.candidate = candidate
      if (!candidate) this.setState('hidden')
      else if (this.state !== 'failed') this.setState('available')
      return candidate ? 'available' : 'current'
    } catch {
      // A transient check failure leaves any confirmed update intact.
      return this.attempt || this.state === 'installing' ? 'busy' : 'failed'
    } finally {
      clearTimeout(timeout)
      this.refresh = undefined
      this.schedule(nextDelay)
    }
  }

  private async openAsset(asset: ReleaseAsset, signal: AbortSignal, progress: () => void): Promise<Response> {
    let url = asset.url
    for (let redirects = 0; ; redirects++) {
      const response = await this.request(url, 'application/octet-stream', signal)
      if (response.status === 200) return response
      cancelBody(response)
      const location = response.headers.get('location')
      if (!REDIRECTS.has(response.status) || redirects >= MAX_REDIRECTS || !location) {
        throw new Error('Unexpected installer response')
      }
      const target = new URL(location, url)
      if (!DOWNLOAD_ORIGINS.has(target.origin) || target.username || target.password || target.hash) {
        throw new Error('Untrusted installer redirect')
      }
      progress()
      url = target.href
    }
  }

  private async download(asset: ReleaseAsset, path: string, controller: AbortController): Promise<void> {
    const { signal } = controller
    const deadline = unrefTimeout(() => controller.abort(), this.timings.downloadTimeoutMs)
    let idleTimer: ReturnType<typeof setTimeout> | undefined
    const progress = () => {
      clearTimeout(idleTimer)
      idleTimer = unrefTimeout(() => controller.abort(), this.timings.downloadIdleTimeoutMs)
    }
    progress()
    try {
      const response = await this.openAsset(asset, signal, progress)
      const length = response.headers.get('content-length')
      const expectedSize = asset.size ?? parseHeaderInteger(length)
      if (!expectedSize || expectedSize > MAX_INSTALLER_BYTES ||
          (asset.size !== undefined && length !== null && length !== String(asset.size))) {
        cancelBody(response)
        throw new Error('Incorrect installer content length')
      }
      const hash = createHash('sha256')
      let size = 0
      try {
        // Own the file handle so cleanup can wait for open, writes and close on Windows.
        const output = await open(path, 'wx', 0o600)
        try {
          for await (const chunk of responseBytes(response, signal)) {
            progress()
            size += chunk.byteLength
            if (size > expectedSize) throw new Error('Installer exceeds declared size')
            hash.update(chunk)
            let offset = 0
            while (offset < chunk.byteLength) {
              signal.throwIfAborted()
              const { bytesWritten } = await output.write(chunk, offset, chunk.byteLength - offset, null)
              if (bytesWritten === 0) throw new Error('Installer write made no progress')
              offset += bytesWritten
            }
          }
        } finally {
          await output.close()
        }
      } finally {
        if (!response.body?.locked) cancelBody(response)
      }
      if (size !== expectedSize || hash.digest('hex') !== asset.sha256) throw new Error('Installer verification failed')
    } finally {
      clearTimeout(idleTimer)
      clearTimeout(deadline)
    }
  }

  private async prepareInstaller(asset: ReleaseAsset, attempt: InstallAttempt): Promise<void> {
    const { controller } = attempt
    const { signal } = controller
    let directory: string | undefined
    let path: string | undefined
    let handoffOpen = false
    let failed = false
    try {
      signal.throwIfAborted()
      directory = await mkdtemp(join(this.tempDirectory, STAGE_PREFIX))
      path = join(directory, asset.filename)
      await this.download(asset, path, controller)
      signal.throwIfAborted()
      this.setState('installing')
      signal.throwIfAborted()
      handoffOpen = true
      await untilAborted(Promise.resolve(this.options.requestInstall({
        path,
        version: asset.version,
        signal,
        takeOwnership: () => {
          if (!handoffOpen || signal.aborted || this.disposed) return false
          attempt.accepted = true
          return true
        }
      })), signal)
      if (!attempt.accepted) throw new Error('Installer ownership was not accepted')
    } catch {
      failed = true
    } finally {
      handoffOpen = false
      if (!attempt.accepted && directory) await removeStage(directory, path, 3)
      this.attempt = undefined
      if (failed) this.setState('failed')
      this.schedule(this.timings.checkSuccessDelayMs)
    }
  }
}
