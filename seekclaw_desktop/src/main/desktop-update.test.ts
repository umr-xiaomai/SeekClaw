import { createHash } from 'node:crypto'
import * as fs from 'node:fs/promises'
import { mkdir, mkdtemp, readdir, readFile, rm, stat, utimes, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import type { DesktopUpdateState } from '../shared/desktop-update.js'
import { DesktopUpdater } from './desktop-update.js'
import type { DesktopUpdaterOptions, PreparedDesktopInstaller } from './desktop-update.js'

vi.mock('node:fs/promises', async (importOriginal) => {
  const actual = await importOriginal<typeof fs>()
  return { ...actual, open: vi.fn(actual.open) }
})

const { open } = await vi.importActual<typeof fs>('node:fs/promises')

const api = 'https://api.github.com/repos/umr-xiaomai/SeekClaw/releases?per_page=100&page=1'
const releasesPage = 'https://github.com/umr-xiaomai/SeekClaw/releases'
const latestPage = `${releasesPage}/latest`
const cdn = 'https://release-assets.githubusercontent.com/github-production-release-asset/123?signature=test'
const installer = Buffer.from('installer fixture')
const digest = `sha256:${createHash('sha256').update(installer).digest('hex')}`

function release(version = '3.1.17') {
  const name = `SeekClaw-Setup-${version}-win-x64.exe`
  return {
    tag_name: `desktop-v${version}`,
    draft: false,
    prerelease: false,
    assets: [{
      name,
      state: 'uploaded',
      size: installer.length,
      digest,
      browser_download_url: `https://github.com/umr-xiaomai/SeekClaw/releases/download/desktop-v${version}/${name}`
    }]
  }
}

function assetUrl(version?: string): string {
  return release(version).assets[0]!.browser_download_url
}

function latestRelease(version = '3.1.17'): Response {
  return Response.redirect(`${releasesPage}/tag/desktop-v${version}`, 302)
}

function expandedAssetsPage(version = '3.1.17'): string {
  return `${releasesPage}/expanded_assets/desktop-v${version}`
}

function assetRow(version = '3.1.17', checksum = digest): string {
  const path = new URL(assetUrl(version)).pathname
  return `<li data-view-component="true">
    <a href="${path}" rel="nofollow">SeekClaw-Setup-${version}-win-x64.exe</a>
    <span>${checksum}</span>
    <clipboard-copy aria-label="Copy to clipboard digest" value="${checksum}" class="Button"></clipboard-copy>
    <span>267 MB</span>
  </li>`
}

function expandedAssets(html = assetRow()): Response {
  return new Response(`<div><ul>${html}</ul></div>`, { headers: { 'Content-Type': 'text/html; charset=utf-8' } })
}

function rateLimited(headers: Record<string, string> = {}): Response {
  return Response.json({ message: 'API rate limit exceeded' }, {
    status: 403,
    headers: { 'x-ratelimit-remaining': '0', ...headers }
  })
}

function binary(bytes = installer, withLength = true): Response {
  return new Response(new Uint8Array(bytes), {
    headers: withLength ? { 'Content-Length': String(bytes.length) } : undefined
  })
}

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>(accept => { resolve = accept })
  return { promise, resolve }
}

function pending<T>(): Promise<T> {
  return new Promise(() => {})
}

function stalledBody(firstChunk?: Uint8Array) {
  const cancel = vi.fn(() => pending<void>())
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      if (firstChunk) controller.enqueue(firstChunk)
    },
    cancel
  })
  return { response: new Response(stream), cancel }
}

const instances: DesktopUpdater[] = []
const directories: string[] = []
let defaultTempDirectory: string

function createUpdater(fetch: NonNullable<DesktopUpdaterOptions['fetch']>, options: Partial<DesktopUpdaterOptions> = {}) {
  const onState = vi.fn<(state: DesktopUpdateState) => void>()
  const requestInstall = vi.fn<(candidate: PreparedDesktopInstaller) => void | Promise<void>>()
  const updater = new DesktopUpdater({
    currentVersion: '3.1.9',
    tempDirectory: defaultTempDirectory,
    fetch,
    onState,
    requestInstall,
    ...options,
    timings: { initialDelayMs: 10, checkTimeoutMs: 100, checkFailureDelayMs: 1_000, checkSuccessDelayMs: 5_000, ...options.timings }
  })
  instances.push(updater)
  return { updater, onState, requestInstall }
}

async function createTempDirectory() {
  const directory = await mkdtemp(join(tmpdir(), 'seekclaw-updater-test-'))
  directories.push(directory)
  return directory
}

async function createDownloadFixture(serve: (url: string, init: RequestInit) => Response | Promise<Response>,
  options: Partial<DesktopUpdaterOptions> = {}) {
  const tempDirectory = await createTempDirectory()
  const fetch = vi.fn(async (url: string, init: RequestInit) => {
    return url === api ? Response.json([release()]) : serve(url, init)
  })
  const fixture = createUpdater(fetch, { tempDirectory, ...options })
  fixture.updater.start()
  await vi.waitFor(() => expect(fixture.updater.status()).toBe('available'))
  return { ...fixture, fetch, tempDirectory }
}

beforeAll(async () => {
  defaultTempDirectory = await mkdtemp(join(tmpdir(), 'seekclaw-updater-test-default-'))
})

afterAll(async () => {
  await rm(defaultTempDirectory, { recursive: true, force: true })
})

afterEach(async () => {
  await Promise.all(instances.splice(0).map((updater) => updater.dispose()))
  await Promise.all(directories.splice(0).map((directory) => rm(directory, { recursive: true, force: true })))
  vi.useRealTimers()
})

describe('background desktop release checks', () => {
  it('starts detached, stays hidden while offline, and backs off without overlapping', async () => {
    vi.useFakeTimers()
    const fetch = vi.fn(async () => { throw new Error('offline') })
    const { updater, onState } = createUpdater(fetch)
    updater.start()
    updater.start()
    await updater.install()
    expect(updater.status()).toBe('hidden')
    expect(fetch).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(10)
    expect(fetch).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(999)
    expect(fetch).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(1)
    expect(fetch).toHaveBeenCalledTimes(2)
    expect(updater.status()).toBe('hidden')
    expect(onState).not.toHaveBeenCalled()
    await updater.dispose()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(fetch).toHaveBeenCalledTimes(2)
  })

  it('joins an in-flight automatic check and shares its result with repeated manual checks', async () => {
    vi.useFakeTimers()
    const response = deferred<Response>()
    const fetch = vi.fn(() => response.promise)
    const { updater, requestInstall } = createUpdater(fetch)
    updater.start()
    await vi.advanceTimersByTimeAsync(10)
    expect(fetch).toHaveBeenCalledOnce()
    const manual = updater.check()
    expect(updater.check()).toBe(manual)
    response.resolve(Response.json([release()]))
    await expect(manual).resolves.toBe('available')
    expect(updater.status()).toBe('available')
    expect(fetch).toHaveBeenCalledOnce()
    expect(requestInstall).not.toHaveBeenCalled()
  })

  it('checks before the initial delay and during backoff, rescheduling from the manual result', async () => {
    vi.useFakeTimers()
    const fetch = vi.fn<NonNullable<DesktopUpdaterOptions['fetch']>>()
      .mockRejectedValueOnce(new Error('offline'))
      .mockImplementation(async () => Response.json([]))
    const { updater } = createUpdater(fetch)
    updater.start()
    await expect(updater.check()).resolves.toBe('failed')
    expect(fetch).toHaveBeenCalledOnce()
    await vi.advanceTimersByTimeAsync(10)
    expect(fetch).toHaveBeenCalledOnce()
    await expect(updater.check()).resolves.toBe('current')
    expect(fetch).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(4_999)
    expect(fetch).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(1)
    expect(fetch).toHaveBeenCalledTimes(3)
  })

  it('reports a shared timeout as failure and keeps the previously confirmed candidate', async () => {
    vi.useFakeTimers()
    const fetch = vi.fn<NonNullable<DesktopUpdaterOptions['fetch']>>()
      .mockResolvedValueOnce(Response.json([release()]))
      .mockImplementationOnce(() => pending<Response>())
    const { updater, onState } = createUpdater(fetch)
    updater.start()
    await expect(updater.check()).resolves.toBe('available')
    await vi.advanceTimersByTimeAsync(5_000)
    const manual = updater.check()
    await vi.advanceTimersByTimeAsync(100)
    await expect(manual).resolves.toBe('failed')
    expect(fetch).toHaveBeenCalledTimes(2)
    expect(fetch.mock.calls[1]?.[1].signal?.aborted).toBe(true)
    expect(updater.status()).toBe('available')
    expect(onState.mock.calls).toEqual([['available']])
  })

  it('counts header wait and stalled body against the same short timeout', async () => {
    vi.useFakeTimers()
    const { response, cancel } = stalledBody(new Uint8Array(Buffer.from('[')))
    const fetch = vi.fn(async (_url: string, init: RequestInit) => {
      await new Promise<void>((resolve) => setTimeout(resolve, 80))
      expect(init.signal?.aborted).toBe(false)
      return response
    })
    const { updater } = createUpdater(fetch)
    updater.start()
    await vi.advanceTimersByTimeAsync(109)
    expect(fetch).toHaveBeenCalledOnce()
    expect(cancel).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(1)
    expect(fetch.mock.calls[0]?.[1].signal?.aborted).toBe(true)
    expect(cancel).toHaveBeenCalledOnce()
    expect(updater.status()).toBe('hidden')
  })

  it('frees a stalled metadata connection and cancels a late response', async () => {
    vi.useFakeTimers()
    const { response, cancel } = stalledBody()
    let respond!: (response: Response) => void
    const fetch = vi.fn((_url: string, _init: RequestInit) => new Promise<Response>((resolve) => { respond = resolve }))
    const { updater } = createUpdater(fetch)
    updater.start()
    await vi.advanceTimersByTimeAsync(110)
    expect(fetch.mock.calls[0]?.[1].signal?.aborted).toBe(true)
    respond(response)
    await vi.advanceTimersByTimeAsync(1)
    expect(cancel).toHaveBeenCalledOnce()
    expect(updater.status()).toBe('hidden')
  })

  it.each([true, false])('rejects oversized metadata with Content-Length present=%s', async (withLength) => {
    vi.useFakeTimers()
    const bytes = new Uint8Array(2 * 1024 * 1024 + 1)
    const { response, cancel } = stalledBody(bytes)
    if (withLength) response.headers.set('Content-Length', String(bytes.length))
    const fetch = vi.fn(async () => response)
    const { updater, onState } = createUpdater(fetch)
    updater.start()
    await vi.advanceTimersByTimeAsync(10)
    expect(cancel).toHaveBeenCalledOnce()
    expect(updater.status()).toBe('hidden')
    expect(onState).not.toHaveBeenCalled()
  })

  it('selects the highest numeric version with an eligible setup asset and handles an official redirect', async () => {
    const tempDirectory = await createTempDirectory()
    const prepared = vi.fn((candidate: PreparedDesktopInstaller) => { expect(candidate.takeOwnership()).toBe(true) })
    const fetch = vi.fn(async (url: string, _init: RequestInit) => {
      if (url === api) {
        return Response.json([
          release('3.1.2'), release('3.1.9'), release('3.1.10'), release('3.1.17'), release('3.1.11'),
          { ...release('4.9.0'), tag_name: 'dekstop-v4.9.0' },
          { ...release('4.8.0'), draft: true },
          { ...release('4.7.0'), prerelease: true },
          release('4.6.0-rc.1'), release('04.5.0'),
          { ...release('4.4.0'), assets: [] }
        ])
      }
      if (url === assetUrl()) return Response.redirect(cdn, 302)
      if (url === cdn) return binary()
      throw new Error('Unknown URL')
    })
    const { updater } = createUpdater(fetch, { tempDirectory, requestInstall: prepared })
    updater.start()
    await vi.waitFor(() => expect(updater.status()).toBe('available'))
    await updater.install()
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, assetUrl(), cdn])
    for (const [, init] of fetch.mock.calls) {
      expect(init).toMatchObject({ redirect: 'manual', credentials: 'omit', referrerPolicy: 'no-referrer' })
    }
    expect(prepared).toHaveBeenCalledWith(expect.objectContaining({ version: '3.1.17' }))
    expect(await readFile(prepared.mock.calls[0]![0].path)).toEqual(installer)
  })

  it.each([
    { name: 'SeekClaw-3.1.17-win-x64.zip' }, { state: 'new' }, { size: 0 }, { size: 1.5 },
    { size: 1024 * 1024 * 1024 + 1 }, { digest: null }, { digest: 'sha1:abc' },
    { browser_download_url: assetUrl().replace('https:', 'http:') },
    { browser_download_url: assetUrl().replace('umr-xiaomai', 'another-owner') },
    { browser_download_url: assetUrl().replace('github.com', 'github.com.example.org') },
    { browser_download_url: `${assetUrl()}?extra=1` }
  ])('keeps an invalid asset hidden (%j)', async (changes) => {
    vi.useFakeTimers()
    const entry = release()
    Object.assign(entry.assets[0]!, changes)
    const { updater, onState } = createUpdater(async () => Response.json([entry]))
    updater.start()
    await vi.advanceTimersByTimeAsync(10)
    expect(updater.status()).toBe('hidden')
    expect(onState).not.toHaveBeenCalled()
  })

  it('preserves a verified candidate on a transient failure and hides it when a valid list removes it', async () => {
    vi.useFakeTimers()
    const fetch = vi.fn<NonNullable<DesktopUpdaterOptions['fetch']>>()
      .mockResolvedValueOnce(Response.json([release()]))
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce(Response.json([release('3.1.9')]))
    const { updater, onState } = createUpdater(fetch)
    updater.start()
    await vi.advanceTimersByTimeAsync(10)
    expect(updater.status()).toBe('available')
    await vi.advanceTimersByTimeAsync(5_000)
    expect(updater.status()).toBe('available')
    await vi.advanceTimersByTimeAsync(1_000)
    expect(updater.status()).toBe('hidden')
    expect(onState.mock.calls).toEqual([['available'], ['hidden']])
  })
})

describe('official GitHub web release fallback', () => {
  it('finds the setup after an exhausted REST quota and hands off a verified CDN download', async () => {
    const tempDirectory = await createTempDirectory()
    const prepared = vi.fn((candidate: PreparedDesktopInstaller) => { expect(candidate.takeOwnership()).toBe(true) })
    const fetch = vi.fn(async (url: string, _init: RequestInit) => {
      if (url === api) return rateLimited()
      if (url === latestPage) return latestRelease()
      if (url === expandedAssetsPage()) return expandedAssets(assetRow('3.1.16') + assetRow())
      if (url === assetUrl()) return Response.redirect(cdn, 302)
      if (url === cdn) return binary()
      throw new Error(`Unexpected URL: ${url}`)
    })
    const { updater } = createUpdater(fetch, { tempDirectory, requestInstall: prepared })
    await expect(updater.check()).resolves.toBe('available')
    await updater.install()
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, latestPage, expandedAssetsPage(), assetUrl(), cdn])
    expect(fetch.mock.calls.every(([, init]) => init.redirect === 'manual' && init.credentials === 'omit')).toBe(true)
    expect(prepared).toHaveBeenCalledWith(expect.objectContaining({ version: '3.1.17' }))
    expect(await readFile(prepared.mock.calls[0]![0].path)).toEqual(installer)
  })

  it.each(['reset', 'retry seconds', 'retry date'] as const)('skips REST until the %s deadline and resumes after it', async (mode) => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-02T12:00:00Z'))
    const until = Date.now() + 2_000
    const fetch = vi.fn(async (url: string) => {
      if (url === api && Date.now() >= until) return Response.json([release('3.1.18')])
      if (url === api) {
        if (mode === 'reset') return rateLimited({ 'x-ratelimit-reset': String(until / 1000), 'retry-after': 'invalid' })
        return new Response(null, {
          status: 429,
          headers: { 'retry-after': mode === 'retry seconds' ? '2' : new Date(until).toUTCString() }
        })
      }
      if (url === latestPage) return latestRelease()
      if (url === expandedAssetsPage()) return expandedAssets()
      throw new Error(`Unexpected URL: ${url}`)
    })
    const { updater } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('available')
    await vi.advanceTimersByTimeAsync(1_999)
    await expect(updater.check()).resolves.toBe('available')
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, latestPage, expandedAssetsPage(), latestPage, expandedAssetsPage()])
    await vi.advanceTimersByTimeAsync(1)
    await expect(updater.check()).resolves.toBe('available')
    expect(fetch).toHaveBeenCalledTimes(6)
    expect(fetch).toHaveBeenLastCalledWith(api, expect.anything())
  })

  it.each([408, 502, 503])('tries the official fallback on temporary HTTP %s', async (status) => {
    const fetch = vi.fn(async (url: string) => {
      if (url === api) return new Response(null, { status })
      if (url === latestPage) return new Response(null, { status: 302, headers: { Location: new URL(`${releasesPage}/tag/desktop-v3.1.17`).pathname } })
      return expandedAssets()
    })
    const { updater } = createUpdater(fetch, { currentVersion: '3.1.17' })
    await expect(updater.check()).resolves.toBe('current')
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, latestPage, expandedAssetsPage()])
  })

  it('leaves a permission error without rate-limit evidence on the REST failure path', async () => {
    const fetch = vi.fn(async () => rateLimited({ 'x-ratelimit-remaining': '20', 'retry-after': '-3' }))
    const { updater } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('failed')
    expect(fetch).toHaveBeenCalledOnce()
  })

  it.each([
    [302, `${releasesPage}/tag/v3.1.17`],
    [302, `${releasesPage}/tag/desktop-v3.1.17-rc.1`],
    [302, `${releasesPage}/tag/desktop-v3.01.17`],
    [302, `${releasesPage}/tag/desktop-v3.1.17?x=1`],
    [302, `${releasesPage}/tag/desktop-v3.1.17#release`],
    [302, 'https://github.com/another-owner/SeekClaw/releases/tag/desktop-v3.1.17'],
    [302, releasesPage.replace('https://', 'http://') + '/tag/desktop-v3.1.17'],
    [302, releasesPage.replace('github.com', 'github.com.example') + '/tag/desktop-v3.1.17'],
    [200, `${releasesPage}/tag/desktop-v3.1.17`],
    [301, `${releasesPage}/tag/desktop-v3.1.17`]
  ])('rejects an unverified latest release (HTTP %s to %s)', async (status, location) => {
    const fetch = vi.fn(async (url: string) => url === api ? rateLimited() : new Response(null, { status, headers: { location } }))
    const { updater } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('failed')
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, latestPage])
    expect(updater.status()).toBe('hidden')
  })

  it.each([
    ['foreign repo asset', assetRow().replace('/umr-xiaomai/', '/another-owner/')],
    ['spoofed data-href', assetRow().replace(' href=', ' data-href=')],
    ['duplicate href', assetRow().replace(' rel="nofollow"', ' href="/somewhere-else"')],
    ['duplicate asset row', assetRow() + assetRow()],
    ['invalid digest', assetRow('3.1.17', 'sha256:bogus')],
    ['displayed digest only', assetRow().replace(/<clipboard-copy.*?<\/clipboard-copy>/, '')],
    ['digest in a different row', assetRow().replace('<clipboard-copy', '</li><li><clipboard-copy')],
    ['ambiguous digest', assetRow().replace('</li>', `<clipboard-copy value="${digest}"></clipboard-copy></li>`)],
    ['spoofed data-value', assetRow().replace(' value=', ' data-value=')],
    ['asset in a comment', `<!--${assetRow()}-->`],
    ['asset in a template', `<template>${assetRow()}</template>`],
    ['asset in a script string', `<script>const asset = '${assetRow()}';</script>`],
    ['asset in a quoted attribute', `<div data-test='${assetRow()}'></div>`],
    ['unclosed matching row', assetRow().replace('</li>', '')]
  ])('retains a confirmed update if the fragment has %s', async (_reason, html) => {
    const fetch = vi.fn<NonNullable<DesktopUpdaterOptions['fetch']>>()
      .mockResolvedValueOnce(Response.json([release('3.1.18')]))
      .mockResolvedValueOnce(rateLimited())
      .mockResolvedValueOnce(latestRelease())
      .mockResolvedValueOnce(expandedAssets(html))
    const { updater, onState } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('available')
    await expect(updater.check()).resolves.toBe('failed')
    expect(updater.status()).toBe('available')
    expect(onState.mock.calls).toEqual([['available']])
  })

  it('keeps the higher candidate from the independent desktop release stream', async () => {
    const fetch = vi.fn<NonNullable<DesktopUpdaterOptions['fetch']>>()
      .mockResolvedValueOnce(Response.json([release('3.1.18')]))
      .mockResolvedValueOnce(rateLimited())
      .mockResolvedValueOnce(latestRelease())
      .mockResolvedValueOnce(expandedAssets())
      .mockResolvedValueOnce(binary())
    const { updater } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('available')
    await expect(updater.check()).resolves.toBe('available')
    await updater.install()
    expect(fetch).toHaveBeenLastCalledWith(assetUrl('3.1.18'), expect.anything())
  })

  it('retains the REST size for the same asset after a web check', async () => {
    const entry = release()
    entry.assets[0]!.size = installer.length + 1
    const fetch = vi.fn<NonNullable<DesktopUpdaterOptions['fetch']>>()
      .mockResolvedValueOnce(Response.json([entry]))
      .mockResolvedValueOnce(rateLimited())
      .mockResolvedValueOnce(latestRelease())
      .mockResolvedValueOnce(expandedAssets())
      .mockResolvedValueOnce(binary())
    const { updater, requestInstall } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('available')
    await expect(updater.check()).resolves.toBe('available')
    await updater.install()
    expect(updater.status()).toBe('failed')
    expect(requestInstall).not.toHaveBeenCalled()
  })

  it('shares one check deadline across REST and both fallback requests', async () => {
    vi.useFakeTimers()
    const { response, cancel } = stalledBody(new Uint8Array(Buffer.from('<li>')))
    response.headers.set('Content-Type', 'text/html')
    const fetch = vi.fn(async (url: string, _init: RequestInit) => {
      if (url === api) {
        await new Promise<void>((resolve) => setTimeout(resolve, 55))
        return rateLimited()
      }
      if (url === latestPage) {
        await new Promise<void>((resolve) => setTimeout(resolve, 20))
        return latestRelease()
      }
      return response
    })
    const { updater, onState } = createUpdater(fetch)
    updater.start()
    await vi.advanceTimersByTimeAsync(10)
    const manual = updater.check()
    expect(updater.check()).toBe(manual)
    await vi.advanceTimersByTimeAsync(99)
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, latestPage, expandedAssetsPage()])
    expect(cancel).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(1)
    await expect(manual).resolves.toBe('failed')
    expect(fetch.mock.calls.every(([, init]) => init.signal === fetch.mock.calls[0]?.[1].signal && init.signal?.aborted)).toBe(true)
    expect(cancel).toHaveBeenCalledOnce()
    expect(onState).not.toHaveBeenCalled()
  })

  it.each([
    ['missing length', null, installer],
    ['zero length', '0', installer],
    ['ambiguous length', `${installer.length}, ${installer.length}`, installer],
    ['oversized length', String(1024 * 1024 * 1024 + 1), installer],
    ['truncated body', String(installer.length + 1), installer],
    ['oversized body', String(installer.length - 1), installer],
    ['wrong hash', String(installer.length), Buffer.alloc(installer.length)]
  ])('rejects and cleans up a fallback download with %s', async (_reason, length, bytes) => {
    const tempDirectory = await createTempDirectory()
    const fetch = vi.fn(async (url: string) => {
      if (url === api) return rateLimited()
      if (url === latestPage) return latestRelease()
      if (url === expandedAssetsPage()) return expandedAssets()
      return new Response(new Uint8Array(bytes), { headers: length === null ? undefined : { 'Content-Length': length } })
    })
    const { updater, requestInstall } = createUpdater(fetch, { tempDirectory })
    await expect(updater.check()).resolves.toBe('available')
    await updater.install()
    expect(updater.status()).toBe('failed')
    expect(requestInstall).not.toHaveBeenCalled()
    expect(await readdir(tempDirectory)).toEqual([])
  })

  it('rejects a fallback installer redirected outside the existing CDN allowlist', async () => {
    const fetch = vi.fn(async (url: string) => {
      if (url === api) return rateLimited()
      if (url === latestPage) return latestRelease()
      if (url === expandedAssetsPage()) return expandedAssets()
      return Response.redirect('https://release-assets.githubusercontent.com.example/installer.exe', 302)
    })
    const { updater, requestInstall } = createUpdater(fetch)
    await expect(updater.check()).resolves.toBe('available')
    await updater.install()
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, latestPage, expandedAssetsPage(), assetUrl()])
    expect(updater.status()).toBe('failed')
    expect(requestInstall).not.toHaveBeenCalled()
  })
})

describe('desktop installer download', () => {
  it('reports busy during download and installation without fetching metadata', async () => {
    const response = deferred<Response>()
    const handoff = deferred<void>()
    const { updater, fetch } = await createDownloadFixture(() => response.promise, {
      requestInstall: () => handoff.promise
    })
    const install = updater.install()
    await expect(updater.check()).resolves.toBe('busy')
    response.resolve(binary())
    await vi.waitFor(() => expect(updater.status()).toBe('installing'))
    await expect(updater.check()).resolves.toBe('busy')
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, assetUrl()])
    handoff.resolve()
    await install
  })

  it.each([
    'http://release-assets.githubusercontent.com/installer',
    'https://release-assets.githubusercontent.com.attacker.test/installer',
    'https://github.com/another-owner/another-project/releases/download/installer.exe',
    'https://name:pass@release-assets.githubusercontent.com/installer',
    'https://release-assets.githubusercontent.com:1234/installer'
  ])('rejects a redirect to %s before following it', async (location) => {
    const { updater, fetch, tempDirectory, requestInstall } = await createDownloadFixture(() => {
      return new Response(null, { status: 302, headers: { Location: location } })
    })
    await updater.install()
    expect(fetch.mock.calls.map(([url]) => url)).toEqual([api, assetUrl()])
    expect(updater.status()).toBe('failed')
    expect(requestInstall).not.toHaveBeenCalled()
    expect(await readdir(tempDirectory)).toEqual([])
  })

  it('caps redirects and rejects a redirect whose Location is unavailable', async () => {
    const { updater, fetch } = await createDownloadFixture(() => Response.redirect(cdn, 302))
    await updater.install()
    expect(fetch).toHaveBeenCalledTimes(6)
    expect(updater.status()).toBe('failed')
    fetch.mockImplementationOnce(async () => new Response(null, { status: 302 }))
    await updater.install()
    expect(fetch).toHaveBeenCalledTimes(7)
    expect(updater.status()).toBe('failed')
  })

  it.each([
    ['content length mismatch', () => binary(Buffer.alloc(installer.length + 1))],
    ['truncated body', () => binary(installer.subarray(0, -1), false)],
    ['oversized body', () => binary(Buffer.alloc(installer.length + 1), false)],
    ['digest mismatch', () => binary(Buffer.alloc(installer.length))]
  ] as const)('cleans up after %s and can retry', async (_reason, badResponse) => {
    const serve = vi.fn<() => Response>().mockImplementationOnce(badResponse).mockImplementation(() => binary())
    const requestInstall = vi.fn((candidate: PreparedDesktopInstaller) => { expect(candidate.takeOwnership()).toBe(true) })
    const { updater, tempDirectory } = await createDownloadFixture(serve, { requestInstall })
    await updater.install()
    expect(updater.status()).toBe('failed')
    expect(requestInstall).not.toHaveBeenCalled()
    expect(await readdir(tempDirectory)).toEqual([])
    await updater.install()
    expect(updater.status()).toBe('installing')
    expect(requestInstall).toHaveBeenCalledOnce()
  })

  it('clears oversize failures before each retry under concurrent Windows filesystem activity', async () => {
    const fixtures = await Promise.all(Array.from({ length: 8 }, async () => {
      const requestInstall = vi.fn((candidate: PreparedDesktopInstaller) => {
        expect(candidate.takeOwnership()).toBe(true)
      })
      const serve = vi.fn(() => binary(Buffer.alloc(installer.length + 1), false))
      return { ...await createDownloadFixture(serve, { requestInstall }), serve, requestInstall }
    }))
    await Promise.all(fixtures.map(async ({ updater, tempDirectory, serve, requestInstall }) => {
      for (let attempt = 0; attempt < 20; attempt++) {
        await updater.install()
        expect(await readdir(tempDirectory)).toEqual([])
        expect(updater.status()).toBe('failed')
      }
      expect(requestInstall).not.toHaveBeenCalled()
      serve.mockImplementationOnce(() => binary())
      await updater.install()
      expect(updater.status()).toBe('installing')
      expect(requestInstall).toHaveBeenCalledOnce()
      expect(await readFile(requestInstall.mock.calls[0]![0].path)).toEqual(installer)
    }))
  }, 10_000)

  it('cleans up after a disk write error even when the response is stalled, then retries', async () => {
    const { response, cancel } = stalledBody(installer.subarray(0, 1))
    const serve = vi.fn(() => binary()).mockReturnValueOnce(response)
    const requestInstall = vi.fn((candidate: PreparedDesktopInstaller) => {
      expect(candidate.takeOwnership()).toBe(true)
    })
    const { updater, tempDirectory } = await createDownloadFixture(serve, { requestInstall })
    const failWrite = vi.fn(async () => {
      throw Object.assign(new Error('disk is full'), { code: 'ENOSPC' })
    })
    vi.mocked(fs.open).mockImplementationOnce(async (...args) => {
      const file = await open(...args)
      vi.spyOn(file, 'write').mockImplementationOnce(failWrite)
      return file
    })
    await updater.install()
    expect(failWrite).toHaveBeenCalledOnce()
    expect(cancel).toHaveBeenCalledOnce()
    expect(requestInstall).not.toHaveBeenCalled()
    expect(updater.status()).toBe('failed')
    expect(await readdir(tempDirectory)).toEqual([])
    await updater.install()
    expect(updater.status()).toBe('installing')
    expect(await readFile(requestInstall.mock.calls[0]![0].path)).toEqual(installer)
  })

  it.each([true, false])('fails promptly if asset headers or body stall (headers=%s)', async (waitForHeaders) => {
    const { response, cancel } = stalledBody(new Uint8Array(installer.subarray(0, 1)))
    const { updater, tempDirectory, requestInstall, fetch } = await createDownloadFixture(
      () => waitForHeaders ? pending<Response>() : response,
      { timings: { downloadIdleTimeoutMs: 40 } }
    )
    await updater.install()
    expect(updater.status()).toBe('failed')
    expect(fetch.mock.calls[1]?.[1].signal?.aborted).toBe(true)
    if (!waitForHeaders) expect(cancel).toHaveBeenCalledOnce()
    expect(requestInstall).not.toHaveBeenCalled()
    expect(await readdir(tempDirectory)).toEqual([])
  })

  it('enforces a total download deadline even while the stream is making progress', async () => {
    let bytesSent = 0
    let steps: ReturnType<typeof setInterval> | undefined
    const { updater, tempDirectory, requestInstall, fetch } = await createDownloadFixture(() => {
      return new Response(new ReadableStream<Uint8Array>({
        start(controller) {
          steps = setInterval(() => {
            controller.enqueue(new Uint8Array(installer.subarray(bytesSent, bytesSent + 1)))
            bytesSent++
          }, 15)
        },
        cancel() { clearInterval(steps) }
      }))
    }, { timings: { downloadTimeoutMs: 110, downloadIdleTimeoutMs: 5_000 } })
    try {
      await updater.install()
      expect(bytesSent).toBeGreaterThan(0)
      expect(bytesSent).toBeLessThan(installer.length)
      expect(fetch.mock.calls[1]?.[1].signal?.aborted).toBe(true)
      expect(updater.status()).toBe('failed')
      expect(requestInstall).not.toHaveBeenCalled()
      expect(await readdir(tempDirectory)).toEqual([])
    } finally {
      clearInterval(steps)
    }
  })

  it('shares a single download across clicks and keeps the verified file when quit disposes synchronously', async () => {
    let quit: Promise<void> | undefined
    let updater: DesktopUpdater
    const requestInstall = vi.fn((candidate: PreparedDesktopInstaller) => {
      expect(candidate.takeOwnership()).toBe(true)
      quit = updater.dispose()
      return quit
    })
    const fixture = await createDownloadFixture(() => binary(), { requestInstall })
    updater = fixture.updater
    const first = updater.install()
    expect(updater.install()).toBe(first)
    await first
    await quit
    expect(fixture.fetch).toHaveBeenCalledTimes(2)
    expect(requestInstall).toHaveBeenCalledOnce()
    const candidate = requestInstall.mock.calls[0]![0]
    expect(candidate.signal.aborted).toBe(false)
    expect(await readFile(candidate.path)).toEqual(installer)
    expect(fixture.onState.mock.calls).toEqual([['available'], ['downloading'], ['installing']])
  })

  it('prunes an accepted setup on the updated app’s next startup', async () => {
    const requestInstall = vi.fn((candidate: PreparedDesktopInstaller) => {
      expect(candidate.takeOwnership()).toBe(true)
    })
    const { updater, tempDirectory } = await createDownloadFixture(() => binary(), { requestInstall })
    await updater.install()
    await updater.dispose()
    const { path } = requestInstall.mock.calls[0]![0]
    expect(await readFile(path)).toEqual(installer)

    const oldTimestamp = new Date(Date.now() - 48 * 60 * 60_000)
    const preserved = ['seekclaw-update-fresh1', 'seekclaw-update-unclean', 'seekclaw-update-mixed1']
    const [fresh, unrelated, mixed, stale, empty] = await Promise.all(
      [...preserved, 'seekclaw-update-stale1', 'seekclaw-update-empty1'].map(async (name) => {
        const directory = join(tempDirectory, name)
        await mkdir(directory)
        return directory
      })
    )
    await Promise.all([
      writeFile(join(fresh!, release('4.0.0').assets[0]!.name), installer),
      writeFile(join(unrelated!, release().assets[0]!.name), installer),
      writeFile(join(mixed!, release().assets[0]!.name), installer),
      writeFile(join(mixed!, 'do-not-remove.txt'), 'unrelated'),
      writeFile(join(stale!, release('4.0.0').assets[0]!.name), installer),
      utimes(empty!, oldTimestamp, oldTimestamp)
    ])
    await utimes(stale!, oldTimestamp, oldTimestamp)

    const restarted = createUpdater(async () => Response.json([]), { currentVersion: '3.1.17', tempDirectory }).updater
    restarted.start()
    await vi.waitFor(async () => expect((await readdir(tempDirectory)).sort()).toEqual(preserved.sort()))
  })

  it('aborts a partial installer download on disposal and removes its stage', async () => {
    const { response, cancel } = stalledBody(new Uint8Array(installer.subarray(0, 1)))
    const { updater, tempDirectory, requestInstall, fetch } = await createDownloadFixture(() => response)
    const attempt = updater.install()
    await vi.waitFor(async () => {
      const [directory] = await readdir(tempDirectory)
      expect(directory).toBeDefined()
      expect((await stat(join(tempDirectory, directory!, release().assets[0]!.name))).size).toBe(1)
    })
    await updater.dispose()
    await attempt
    expect(fetch.mock.calls[1]?.[1].signal?.aborted).toBe(true)
    expect(cancel).toHaveBeenCalledOnce()
    expect(requestInstall).not.toHaveBeenCalled()
    expect(await readdir(tempDirectory)).toEqual([])
    expect(updater.status()).toBe('hidden')
  })

  it('disposal invalidates a pending handoff that never claimed ownership', async () => {
    const requestInstall = vi.fn((_candidate: PreparedDesktopInstaller) => pending<void>())
    const { updater, tempDirectory } = await createDownloadFixture(() => binary(), { requestInstall })
    const attempt = updater.install()
    await vi.waitFor(() => expect(requestInstall).toHaveBeenCalledOnce())
    const candidate = requestInstall.mock.calls[0]![0]
    expect(await readFile(candidate.path)).toEqual(installer)
    await updater.dispose()
    await attempt
    expect(candidate.signal.aborted).toBe(true)
    expect(candidate.takeOwnership()).toBe(false)
    expect(await readdir(tempDirectory)).toEqual([])
  })

  it('cleans up an installer declined by the handler and shows retry', async () => {
    const { updater, tempDirectory, requestInstall } = await createDownloadFixture(() => binary())
    await updater.install()
    expect(requestInstall).toHaveBeenCalledOnce()
    expect(requestInstall.mock.calls[0]![0].takeOwnership()).toBe(false)
    expect(updater.status()).toBe('failed')
    expect(await readdir(tempDirectory)).toEqual([])
  })
})
