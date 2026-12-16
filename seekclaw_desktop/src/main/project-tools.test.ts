import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'
import { checkoutGitBranch, createGitBranch, getGitBranch, getGitCommitDiff, listWorkspaceFiles, normalizeDiffForGit, openProjectTerminal, parseGitLog, revertFileDiffs } from './project-tools.js'

describe('getGitBranch', () => {
  it('reads HEAD from the workspace and reflects checkout without a cached result', async () => {
    const directory = mkdtempSync(join(tmpdir(), 'seekclaw-test-branch-'))
    const git = (...args: string[]) => execFileSync('git', args, { cwd: directory, windowsHide: true, stdio: 'pipe' })
    try {
      expect(await getGitBranch(directory)).toBe('')
      expect(await getGitBranch(join(directory, 'missing'))).toBe('')
      expect(await getGitBranch('')).toBe('')
      git('init', '-b', 'main')
      expect(await getGitBranch(directory)).toBe('main')
      git('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false',
        'commit', '--allow-empty', '-m', 'fixture')
      const nested = join(directory, 'nested')
      mkdirSync(nested)
      const branch = 'feature/long-branch-name-for-the-composer-status-row'
      expect(await createGitBranch(directory, branch)).toMatchObject({ success: true })
      expect(await getGitBranch(nested)).toBe(branch)
      expect(await checkoutGitBranch(directory, 'main')).toMatchObject({ success: true })
      expect(await getGitBranch(nested)).toBe('main')
      git('checkout', '--detach', 'HEAD')
      expect(await getGitBranch(nested)).toBe('detached HEAD')
    } finally {
      rmSync(directory, { recursive: true, force: true })
    }
  })
})

describe('parseGitLog', () => {
  it('parses record and unit separated git log output', () => {
    const commits = parseGitLog(
      'abcdef\x1fabcdef\x1fAlice\x1f2026-07-30T10:00:00+08:00\x1fAdd diff panel\x1e' +
      '123456\x1f123456\x1fBob\x1f2026-07-29T09:00:00+08:00\x1fInitial commit\x1e')

    expect(commits).toHaveLength(2)
    expect(commits[0]).toMatchObject({ shortHash: 'abcdef', author: 'Alice', subject: 'Add diff panel' })
    expect(commits[1]?.subject).toBe('Initial commit')
  })
})

describe('normalizeDiffForGit', () => {
  it('converts backslashes in headers to forward slashes and normalizes line endings', () => {
    const raw = '--- a\\src\\foo.ts\r\n+++ b\\src\\foo.ts\r\n@@ -1,2 +1,3 @@\r\n'
    const normalized = normalizeDiffForGit(raw)
    expect(normalized).toContain('--- a/src/foo.ts\n+++ b/src/foo.ts\n')
  })
})

describe('revertFileDiffs', () => {
  it('reverts a modified file back to original content in reverse order', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'seekclaw-test-revert-'))
    try {
      const file = join(dir, 'sample.txt')
      // Current content after an edit
      writeFileSync(file, 'line 1\ninserted line\nline 2\n', 'utf8')

      const diff = '--- a/sample.txt\n+++ b/sample.txt\n@@ -1,2 +1,3 @@\n line 1\n+inserted line\n line 2\n'
      const result = await revertFileDiffs(dir, [{ filePath: file, diff }])

      expect(result.failed).toHaveLength(0)
      expect(result.reverted).toContain(file)
      expect(readFileSync(file, 'utf8').replace(/\r\n/g, '\n')).toBe('line 1\nline 2\n')
    } finally {
      rmSync(dir, { recursive: true, force: true })
    }
  })

  it('reports failed files when diff does not apply cleanly', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'seekclaw-test-conflict-'))
    try {
      const file = join(dir, 'sample.txt')
      writeFileSync(file, 'completely unmatching content\n', 'utf8')

      const diff = '--- a/sample.txt\n+++ b/sample.txt\n@@ -1,2 +1,3 @@\n line 1\n+inserted line\n line 2\n'
      const result = await revertFileDiffs(dir, [{ filePath: file, diff }])

      expect(result.failed).toHaveLength(1)
      expect(result.failed[0]?.filePath).toBe(file)
      expect(result.reverted).toHaveLength(0)
    } finally {
      rmSync(dir, { recursive: true, force: true })
    }
  })

  it('refuses a patch whose path escapes the workspace', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'seekclaw-test-escape-'))
    const name = `escape-${process.pid}-${Date.now()}.txt`
    const outside = join(dir, '..', name)
    writeFileSync(outside, 'owned\n', 'utf8')
    try {
      const diff = `--- /dev/null\n+++ b/../${name}\n@@ -0,0 +1 @@\n+owned\n`
      const result = await revertFileDiffs(dir, [{ filePath: outside, diff }])

      expect(result.failed).toHaveLength(1)
      expect(result.reverted).toHaveLength(0)
      expect(existsSync(outside)).toBe(true)
      expect(readFileSync(outside, 'utf8')).toBe('owned\n')
    } finally {
      rmSync(outside, { force: true })
      rmSync(dir, { recursive: true, force: true })
    }
  })
})

describe('openProjectTerminal', () => {
  it('rejects when target path does not exist', async () => {
    await expect(openProjectTerminal(join(tmpdir(), 'non_existent_folder_xyz_12345'))).rejects.toThrow()
  })
})

describe('getGitCommitDiff', () => {
  it('rejects when target directory does not exist', async () => {
    await expect(getGitCommitDiff(join(tmpdir(), 'non_existent_folder_xyz_12345'), 'HEAD')).rejects.toThrow()
  })
})

describe('listWorkspaceFiles', () => {
  it('lists workspace files while skipping ignored dirs and ranks query matches', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'seekclaw-test-files-'))
    try {
      mkdirSync(join(dir, 'src'), { recursive: true })
      mkdirSync(join(dir, '.git'), { recursive: true })
      mkdirSync(join(dir, 'node_modules', 'pkg'), { recursive: true })
      writeFileSync(join(dir, 'src', 'App.vue'), '<template />')
      writeFileSync(join(dir, 'README.md'), '# readme')
      writeFileSync(join(dir, '.git', 'HEAD'), 'ref: refs/heads/main')
      writeFileSync(join(dir, 'node_modules', 'pkg', 'index.js'), 'module.exports = {}')

      const all = await listWorkspaceFiles(dir, '')
      expect(all.map((f) => f.relativePath)).toEqual(['README.md', 'src/App.vue'])

      const filtered = await listWorkspaceFiles(dir, 'app')
      expect(filtered.map((f) => f.relativePath)).toEqual(['src/App.vue'])
    } finally {
      rmSync(dir, { recursive: true, force: true })
    }
  })
})
