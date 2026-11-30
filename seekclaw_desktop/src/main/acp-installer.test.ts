import { describe, expect, it } from 'vitest'
import { officialInstallerFor } from './acp-installer.js'

describe('official Antigravity installer selection', () => {
  it('uses the fixed Google script and Bash path for Linux and macOS', () => {
    for (const platform of ['linux', 'darwin'] as const) {
      expect(officialInstallerFor(platform)).toMatchObject({
        url: 'https://antigravity.google/cli/install.sh', executable: '/bin/bash', filename: 'install.sh'
      })
    }
  })

  it('uses the Google PowerShell script on Windows and rejects an untrusted relative system path', () => {
    expect(officialInstallerFor('win32', String.raw`C:\Windows`)).toMatchObject({
      url: 'https://antigravity.google/cli/install.ps1',
      executable: String.raw`C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe`,
      filename: 'install.ps1'
    })
    expect(officialInstallerFor('win32', 'powershell')).toBeUndefined()
    expect(officialInstallerFor('freebsd')).toBeUndefined()
  })
})
