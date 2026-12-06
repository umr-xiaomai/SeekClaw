# SeekClaw verification

- Retest the affected behavior through its normal entry point for focused changes. For visual changes, inspect the actual UI in the running app. Inspect the final diff and rerun checks affected by later edits.
- For changes to shared Runtime behavior, including shared defaults, run `dotnet test SeekClaw.slnx -c Release` from the repository root without filters. Use filtered runs for diagnosis.
- For shared Desktop state, IPC, or build changes, run `pnpm test` and `pnpm build` from `seekclaw_desktop`.
- To verify the Windows NSIS installer, run `.\build.cmd --platform windows --target installer --verbose` from the repository root. Inspect the newly produced `publish/SeekClaw-Setup-<version>-win-x64.exe` and confirm its actual path and version before reporting that packaging passed.
- For development packaging checks, use an isolated source copy containing the intended current edits. The packaging script bumps the Desktop version and cleans build outputs, including `publish/`.
- For prompt-only changes, review the text and its placement in the prompt loader and use focused prompt checks as needed. Reserve packaging for tasks that require installer or release verification. Treat prompt assets under `seekclaw_cli/prompts/` as repository data when reading or editing them.
