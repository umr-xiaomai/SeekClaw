# PowerShell 7 for Windows x64

SeekClaw ships the extracted Microsoft PowerShell 7.7.1 Windows x64 release in `win-x64/`. The Windows x64 CLI publish includes these files under `powershell/win-x64/`. Desktop ships the same CLI publish output in its `resources/runtime/` directory. The directory is tracked using ordinary Git.

- Upstream asset [PowerShell-7.7.1-win-x64.zip](https://github.com/PowerShell/PowerShell/releases/download/v7.7.1/PowerShell-7.7.1-win-x64.zip)
- Archive SHA-256 `8f4c3878c8da9a5a599c23294fd585ab3c4269a4ec140cf18b7904cdca132a48`
- Upstream redistribution notices [`LICENSE.txt`](win-x64/LICENSE.txt) and [`ThirdPartyNotices.txt`](win-x64/ThirdPartyNotices.txt)

To update, verify the official archive hash, replace `win-x64/` with the complete extracted distribution, and update this record and the pinned file hashes in `seekclaw_cli/seekclaw_cli.csproj`.
