<p align="center">
  <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_website/public/logo.png" alt="SeekClaw Logo" width="60">
</p>

<h1 align="center">SeekClaw</h1>

<div align="center">

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-10.0-purple.svg)](https://dotnet.microsoft.com/)
[![npm version](https://img.shields.io/npm/v/seekclaw-cli.svg)](https://www.npmjs.com/package/seekclaw-cli)
[![GitHub Stars](https://img.shields.io/github/stars/umr-xiaomai/SeekClaw.svg)](https://github.com/umr-xiaomai/SeekClaw)
[![GitHub Forks](https://img.shields.io/github/forks/umr-xiaomai/SeekClaw.svg)](https://github.com/umr-xiaomai/SeekClaw/network/members)
[![GitHub Issues](https://img.shields.io/github/issues/umr-xiaomai/SeekClaw.svg)](https://github.com/umr-xiaomai/SeekClaw/issues)
[![GitHub Pull Requests](https://img.shields.io/github/issues-pr/umr-xiaomai/SeekClaw.svg)](https://github.com/umr-xiaomai/SeekClaw/pulls)
[![Desktop Release](https://img.shields.io/github/v/release/umr-xiaomai/SeekClaw)](https://github.com/umr-xiaomai/SeekClaw/releases)

**Modern, High-Performance AI Agent Runtime**

SeekClaw is a high-performance AI agent runtime built on .NET 10.0, featuring clean architecture and event-driven design. It provides a complete platform for building AI-powered coding assistants with support for multiple LLM providers, tool execution, session management, and a smooth terminal interaction experience.

[🌐 Official Website & Docs](https://seekclaw.hoilai.com) •
[中文](README.md) •
[Screenshots](#-screenshots) •
[Getting Started](#-installation--getting-started) •
[Features](#-features) •
[Contributing](#-contributing)

</div>

<p align="center">
  <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/31b58c99-85ba-425a-a674-a7f95607ff34.png" alt="SeekClaw Interactive Terminal UI" width="880">
</p>

## 📸 Screenshots

### Desktop

| AI Chat & Project Management | Model & Provider Management |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/6bb61c71bc5a008a72dc4d798d03cba3.png" alt="SeekClaw Desktop AI chat and project management" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/bf1ddfedd6ef3955d292d0f145ad27c1.png" alt="SeekClaw Desktop model and provider management" width="440"> |

| Runtime Diagnostics & Usage | MCP Server Configuration |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/00a820aabf3676b56b7bf71fde9d50ce.png" alt="SeekClaw Desktop runtime diagnostics and usage" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/d28a035e0e7c50dcc75b6ef6ca7e3072.png" alt="SeekClaw Desktop MCP server configuration" width="440"> |

### Terminal

| Streaming Output & Reasoning | Code Generation & Documentation |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/streaming_reasoning.png" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/code.png" width="440"> |

| Tool Execution & Web Search | Provider & Model Management |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/tool_execution_verifier_internetSearch.png" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/provider_model_management.png" width="440"> |

## ✨ Features

### 🚀 Runtime First Architecture

- **Clean Architecture**: `seekclaw_runtime` provides the core runtime for both the CLI and Desktop
- **Plugin System**: Extensible through Tools, Skills, and MCP (Model Context Protocol)
- **Event-Driven**: Decoupled rendering and business logic via event bus

### 🤖 Multi-Provider Support

- **OpenAI Compatible**: OpenAI API and compatible endpoints, using the model IDs exposed by each endpoint
- **Anthropic**: Claude Opus, Claude Sonnet, Claude Haiku
- **Google Gemini**: Available through an OpenAI-compatible endpoint
- **Local Models**: Ollama, LM Studio
- **Model Selection**: Search registered models by name, alias, or tag and configure the fallback order
- **Failover**: Automatic retry with exponential backoff and circuit breaker

### 🛠️ Tool Ecosystem

- **Built-in Tools**: File operations (read/write/edit), search (grep/glob), and shell commands (PowerShell 7 on Windows x64)
- **MCP Support**: stdio, SSE, and Streamable HTTP, authentication via environment variables, OAuth PKCE with automatic refresh, and support for image, audio, resource, and structured results
- **Skills**: `SKILL.md` and legacy formats, metadata discovery, and on-demand `load_skill` access to instructions, scripts, and references
- **Persistent Command Sessions**: Read output and write to stdin across turns, with PTY support and process-tree cancellation

### 💻 Modern Terminal Experience

- **Streaming Output**: Real-time token streaming with thinking/reasoning display
- **Live UI**: Spinner, progress bars, tool status, and markdown rendering
- **Incremental Updates**: Update the terminal’s active region using frame diffs and retain completed output

### 📁 Workspace Management

- **Project Detection**: Automatic recognition of Git, .NET, Node.js, Python, Rust, Go, Unity, Vue projects
- **Isolated Config**: Per-workspace configuration, cache, and memory with workspace-scoped sessions
- **Workspace Initialization**: `seekclaw init` creates and prints the centralized workspace state directory.
- **Task Isolation**: Create a Git worktree per conversation, with snapshot archival and restoration

### 🔧 Developer Experience

- **Session Management**: SQLite-backed persistence, restoration, and concurrent access
- **Memory System**: Workspace-specific memory with automatic context injection
- **Cross-Conversation Memory**: Opt-in user-level memory that distills durable preferences/corrections from successful turns and recalls them in later sessions (Settings → Advanced, off by default)
- **Verification**: Automatic build/check/repair cycle after code modifications
- **Hot Reload**: Watches and reloads prompt files
- **Subagents**: Run child agents asynchronously, check their status, wait, cancel, and resume with the same context
- **Scheduled Tasks**: Continue existing conversations on a schedule and notify on changes or failures
- **Scripting and CI**: `seekclaw exec` supports stdin, JSONL events, output schemas, exit codes, and atomic result files

See the Daemon interface, usage, and recovery behavior in [Task Execution, Automation, and CI](docs/task-runtime.md).

Desktop has one search dialog for task titles and text in the current conversation. Select a text result to jump to its message. When using the SeekClaw Runtime, the composer shows context-window usage and `/compact` can compact an idle conversation on demand.

Desktop supports [conversation widgets](docs/conversation-widgets.md) for scheduled-task cards and inline previews of HTML and result files.

Antigravity ACP is optional in Desktop settings. After you confirm the change and restart, Desktop sessions use the local Antigravity CLI while the SeekClaw Runtime continues to provide local services. `agy` handles Google sign-in.

## 📦 Installation & Getting Started

### Option 1: Use Desktop Client (Recommended)

SeekClaw Desktop is a graphical client built on Electron + Vue 3. Release packages bundle a self-contained .NET Runtime and run **without a separate .NET SDK**. Download the package for your system from [GitHub Releases](https://github.com/umr-xiaomai/SeekClaw/releases).

- **Windows x64**: Run the `.exe` installer or extract the portable `.zip` and run `SeekClaw.exe`. Both packages bundle [PowerShell 7](seekclaw_third_party/powershell/README.md).
- **Linux x64**: Use the `.deb` or `.rpm` for your distribution, or extract the portable `.tar.gz` and run `seekclaw-desktop`.

### Develop and Package Desktop from Source

Install Git, the .NET 10.0 SDK, Node.js, and the pnpm version specified by `packageManager` in `seekclaw_desktop/package.json`. We recommend Node.js 24.x LTS. See `seekclaw_desktop/pnpm-lock.yaml` for the supported Node.js ranges of individual dependencies. Run the following from the repository root to start Desktop in development mode.

```bash
dotnet build seekclaw_cli
cd seekclaw_desktop
pnpm install --frozen-lockfile
pnpm dev
```

Packaging also requires Python 3. From the repository root, run `./build.cmd` on Windows or `python3 build.py` on Linux and select the Windows or Linux x64 target and package type. The script increments the Desktop patch version, installs dependencies, runs tests, and writes the packages to `publish/`. Run `python build.py --help` (`python3` on Linux) to see the options.

### Option 2: Install CLI via npm

The `seekclaw-cli` package published to npm is a self-contained .NET binary package ready to run without installing a .NET SDK (currently providing Windows x64 binaries):

Prerequisites:
- Node.js 18 or later
- Git (for Git workspaces and worktree features)

```powershell
npm install -g seekclaw-cli

# Verify the installation
seekclaw --version

# Enter interactive chat
seekclaw
```

When you first enter interactive CLI mode, choose Auto, Light, or Dark. SeekClaw remembers your choice. Use `/theme` to reopen the picker or switch directly with `/theme auto`, `/theme light`, or `/theme dark`. Auto adjusts colors to your terminal background.

You can also run one-shot tasks or resume sessions:

```powershell
seekclaw "Explain the architecture of this project"
seekclaw --continue
seekclaw doctor
```

### Option 3: Run CLI from Source

Requires .NET 10.0 SDK and Git:

```bash
git clone https://github.com/umr-xiaomai/SeekClaw.git
cd SeekClaw
dotnet build

# Interactive chat mode
dotnet run --project seekclaw_cli

# One-shot prompt
dotnet run --project seekclaw_cli -- "Explain the architecture of this project"

# Continue previous session
dotnet run --project seekclaw_cli -- --continue

# Resume specific session
dotnet run --project seekclaw_cli -- --resume "SESSION_ID"

# Override the model (use a configured provider/model)
dotnet run --project seekclaw_cli -- --model "openai/gpt-5.5"
```

## 🏗️ Architecture

```mermaid
flowchart TD
    subgraph Frontends[Frontend Layer]
        Desktop[seekclaw_desktop<br/>Electron + Vue 3 Desktop]
        CLI[seekclaw_cli<br/>System.CommandLine + Terminal Engine]
        Web[seekclaw_webserver<br/>Blazor Docs & Skills Hub]
    end

    subgraph Runtime[seekclaw_runtime]
        Facade[SeekClawRuntime<br/>Composition Root / Facade]
        Agent[Agent Main Loop]
        Bus[(EventBus)]
        DMN[DaemonServer<br/>Named Pipe / Unix Socket]
        subgraph Provider[Provider Layer]
            PM[ProviderManager<br/>Routing·Retry·Failover·Circuit Breaker]
            MR[ModelRegistry]
            OAI[OpenAiCompatibleClient]
            ANT[AnthropicClient]
            HC[HealthChecker]
            UT[UsageTracker]
        end
        subgraph Plugins[Plugins & Extensions]
            TR[ToolRegistry<br/>Built-in Tools / Computer Use]
            PR[PromptRegistry]
            SK[SkillManager]
            MCP[McpManager<br/>stdio / SSE / Streamable HTTP]
        end
        PP[PromptProvider<br/>File-based·Hot-reload·Variables]
        WS[WorkspaceManager]
        SS[SessionStore<br/>SQLite seekclaw.db]
        VF[BuildVerifier]
        CFG[ConfigStore<br/>~/.seekclaw/config.json]
    end

    Desktop -->|"JSONL IPC 2.1"| DMN
    Web -. Official Skills API .-> SK
    CLI --> Facade
    DMN --> Agent
    Facade --> Agent
    Agent --> PM
    Agent --> TR
    Agent --> VF
    Agent --> SS
    Agent --> Bus
    PM --> MR
    PM --> OAI
    PM --> ANT
    PM --> UT
    SK --> PR
    MCP --> TR
    MCP --> PR
    Agent --> PP
    PP --> PR
    WS --> CFG
    Bus --> CLI
    Bus --> DMN
```

## 📁 Project Structure

```text
SeekClaw/
├── seekclaw_desktop/       # Desktop client (Electron + Vue 3)
│   ├── src/main/           # Electron main process and Daemon IPC client
│   ├── src/renderer/       # Vue 3 renderer (chat, projects, task planner, settings)
│   └── package.json
├── seekclaw_cli/           # CLI terminal frontend
│   ├── Commands/           # CLI commands (provider, model, switch, doctor, skill, mcp, etc.)
│   ├── Ui/                 # Terminal rendering engine and incremental ANSI updates
│   └── Program.cs          # Entry point
├── seekclaw_runtime/       # Core runtime engine
│   ├── Agents/             # Agent loop and context management
│   ├── Acp/                # Optional ACP backend integration
│   ├── ComputerUse/        # Computer Use extensions (screen capture & actions)
│   ├── Configuration/      # Config management and migration
│   ├── Coordination/       # File lock coordinator for concurrent tasks
│   ├── Daemon/             # Local IPC server (Named Pipe / Unix Socket)
│   ├── Events/             # Event bus system
│   ├── Mcp/                # MCP client implementation (stdio / SSE / Streamable HTTP)
│   ├── Prompts/            # Prompt loading, template composition & hot reloading
│   ├── Providers/          # LLM provider integration & failover
│   ├── Sessions/           # Session persistence (SQLite seekclaw.db)
│   ├── Skills/             # Skill loading & marketplace installer
│   ├── SubAgents/          # Subagent orchestration
│   ├── Tools/              # Builtin tools (files, search, plan, bash, web, etc.)
│   ├── Verification/       # Automated build verification & self-healing loop
│   └── Workspaces/         # Workspace detection & project type analysis
├── seekclaw_webserver/     # Blazor web service (docs, skills marketplace, and API)
├── seekclaw_website/       # VitePress website and documentation source
├── docs/                   # Architecture, interaction, and task runtime notes
├── seekclaw_third_party/   # Bundled third-party runtime files
├── seekclaw_tests/         # Runtime unit tests
├── seekclaw_cli_tests/     # CLI unit tests
├── packaging/npm/         # Generated staging directory for npm packaging
├── build.cmd / build.py    # Desktop release packaging scripts
├── publish_npm.cmd / publish_npm.py  # CLI npm packaging and publishing scripts
└── SeekClaw.slnx           # .NET solution file
```

## ⚙️ Configuration

### Global Configuration

Global configuration lives in `~/.seekclaw/config.json`. Replace the API keys and model IDs in this example with your own. SeekClaw can resolve model capacity automatically, or you can set `contextWindow` and `maxOutput` manually. When provider metadata and built-in limits are unavailable, context defaults to an estimated 512,000 tokens. The output estimate is capped at 128,000 tokens or one-quarter of the resolved context window, whichever is smaller.

```json
{
  "provider": "openai",
  "model": "gpt-5.5",
  "temperature": 0.2,
  "providers": [
    {
      "id": "openai",
      "name": "OpenAI",
      "kind": "openai",
      "baseUrl": "https://api.openai.com/v1",
      "apiKey": "sk-...",
      "enabled": true,
      "priority": 1,
      "models": [
        {
          "id": "gpt-5.5"
        }
      ]
    },
    {
      "id": "anthropic",
      "name": "Anthropic",
      "kind": "anthropic",
      "baseUrl": "https://api.anthropic.com",
      "apiKey": "sk-ant-...",
      "enabled": true,
      "priority": 2,
      "models": [
        { "id": "claude-opus-4-6", "alias": "claude-opus" }
      ]
    }
  ],
  "routing": {
    "failoverEnabled": true
  },
  "agent": {
    "maxSteps": 40,
    "maxRepairAttempts": 3,
    "autoVerify": true,
    "mode": "edit"
  }
}
```

### Workspace Configuration

SeekClaw stores application state under `~/.seekclaw` (`%USERPROFILE%\.seekclaw` on Windows). Project configuration, memory, prompts, MCP, and skills live under `~/.seekclaw/workspaces/<workspace-key>/`. The workspace key is the stable SHA-256 hash of the normalized full workspace path.

Run `seekclaw init` from the project to initialize and print its state directory. The command leaves the project directory and `.gitignore` untouched. SeekClaw ignores any legacy `.seekclaw/` inside the project and leaves it in place without migration or deletion. Repository `AGENTS.md` and `.gitignore` files continue to supply agent instructions and ignore rules.

The file `~/.seekclaw/workspaces/<workspace-key>/config.json` supports overrides for the following settings:

- Provider and model selection (`provider`, `model`, `temperature`)
- Agent mode and system prompt (`mode`, `systemPrompt`)
- Disabled skills and tools (`disabledSkills`, `disabledTools`)
- Build verification command (`autoVerify`, `verifyCommand`)
- MCP server settings

## 🎯 Usage Examples

### Interactive Chat

```bash
seekclaw
# or
seekclaw chat
```

### One-shot Tasks

```bash
seekclaw "Refactor the authentication module to use JWT"
seekclaw "Write unit tests for the UserService class"
seekclaw "Fix the build errors in the project"
```

### Switch Model and Provider

```bash
# Interactively switch Provider and model
seekclaw switch

# Or activate a configured model or provider directly
seekclaw model use openai/gpt-5.5
seekclaw provider use anthropic
```

### Provider Management

```bash
seekclaw provider list
seekclaw provider add --id deepseek --kind openai --base-url "https://api.deepseek.com/v1" --api-key "sk-..." --model "deepseek-chat"
seekclaw provider test deepseek
```

### Model Management

```bash
seekclaw model list
seekclaw model info claude-opus
seekclaw model search "fast coding model"
seekclaw model test openai/gpt-5.5
```

### Session Management

```bash
# List sessions for the current workspace
seekclaw sessions

# Continue recent session or resume by ID
seekclaw --continue
seekclaw --resume "SESSION_ID"
```

Sessions and the Desktop project list are stored in the global SQLite database at `~/.seekclaw/seekclaw.db`. Usage records are stored in `~/.seekclaw/usage.jsonl`. The Desktop app uses a dedicated profile at `~/.seekclaw/desktop/`.

### Skills and MCP Management

SeekClaw loads project skills from `~/.seekclaw/workspaces/<workspace-key>/skills/` and also discovers externally supplied skills in `.agents/skills/` and `.claude/skills/`. The project's legacy `.seekclaw/skills/` and top-level `skills/` are no longer searched.

```bash
# Install a skill from a local .md or .zip file, or an HTTP(S) URL
seekclaw skill list
seekclaw skill install ./code-review.zip
seekclaw skill enable code-review

# Manage MCP servers
seekclaw mcp list
seekclaw mcp test
```

### Health Check & Usage

```bash
seekclaw doctor
seekclaw usage
seekclaw usage --days 7
```

## 🔌 Extending SeekClaw

### Adding Tools

Implement the `ITool` interface:

```csharp
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Tools;

public class MyTool : ITool
{
    public string Name => "my_tool";
    public string Description => "Does something useful";
    public JsonObject ParameterSchema => new() { ["type"] = "object" };
    public bool Mutating => false;
    public string StatusLabel => "Running my tool";
    
    public Task<ToolResult> ExecuteAsync(
        JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult(ToolResult.Ok("Operation complete"));
    }
}
```

### Creating Skills

Create `SKILL.md` under `~/.seekclaw/workspaces/<workspace-key>/skills/my-skill/`. Set `name` and `description` in YAML front matter and put the skill instructions in the Markdown body. Legacy `skill.yaml` and `prompt.txt` files still work.

### MCP Servers

Configure workspace servers in `mcp/servers.json` under `~/.seekclaw/workspaces/<workspace-key>/`. For global servers, use `mcp.servers` in `~/.seekclaw/config.json`. The example below shows the workspace `servers.json` format.

```json
{
  "servers": {
    "my-server": {
      "command": "node",
      "args": ["path/to/server.js"],
      "transport": "stdio"
    }
  }
}
```

## 🧪 Testing

```bash
# Run Runtime and CLI tests
dotnet test SeekClaw.slnx

# Run a specific test class
dotnet test seekclaw_tests --filter "FullyQualifiedName~SeekClaw.Tests.ProviderTests"

# Run Desktop tests after installing frontend dependencies
pnpm --dir seekclaw_desktop test
```

## 📊 Monitoring

SeekClaw includes built-in monitoring:

- **Usage Tracking**: `seekclaw usage` reports input, cached, and output tokens and average latency. Desktop’s Diagnostics & Usage page shows a usage heatmap and detailed records.
- **Health Checks**: Provider availability and latency
- **Circuit Breaker**: Automatic failure detection and recovery

## 🤝 Contributing

1. Fork the repository
2. Create a feature branch (`git checkout -b feature/amazing-feature`)
3. Commit your changes (`git commit -m 'Add amazing feature'`)
4. Push to the branch (`git push origin feature/amazing-feature`)
5. Open a Pull Request

### Development Guidelines

- Follow SOLID principles
- Maintain clean architecture
- Write unit tests for new features
- Keep prompts in external files (no hardcoded strings)
- Use event-driven patterns for UI updates

## 📄 License

This project is licensed under the MIT License - see the [LICENSE](LICENSE) file for details.

## 🙏 Acknowledgments

- Built with .NET 10.0 and System.CommandLine
- Uses Spectre.Console for terminal rendering
- Follows clean architecture and vertical slice patterns

---

**SeekClaw** - A modern, high-performance AI agent runtime built on .NET.
