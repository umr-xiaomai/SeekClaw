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

**现代化、高性能的 AI Agent 运行时**

SeekClaw 是基于 .NET 10.0 构建的高性能 AI Agent 运行时，采用清洁架构和事件驱动设计。它为构建 AI 驱动的编码助手提供了完整平台，支持多 LLM 提供商、工具执行、会话管理和流畅的终端交互体验。

[🌐 官方网站与文档](https://seekclaw.hoilai.com) •
[English](README_EN.md) •
[界面预览](#-界面预览) •
[快速开始](#-安装与运行) •
[功能特性](#-功能特性) •
[贡献指南](#-贡献指南)

</div>

<p align="center">
  <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/31b58c99-85ba-425a-a674-a7f95607ff34.png" alt="SeekClaw 交互模式界面" width="880">
</p>

## 📸 界面预览

### 桌面端

| AI 对话与项目管理 | 模型与 Provider 管理 |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/6bb61c71bc5a008a72dc4d798d03cba3.png" alt="SeekClaw Desktop AI 对话与项目管理" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/bf1ddfedd6ef3955d292d0f145ad27c1.png" alt="SeekClaw Desktop 模型与 Provider 管理" width="440"> |

| Runtime 诊断与用量 | MCP Server 配置 |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/00a820aabf3676b56b7bf71fde9d50ce.png" alt="SeekClaw Desktop Runtime 诊断与用量" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/d28a035e0e7c50dcc75b6ef6ca7e3072.png" alt="SeekClaw Desktop MCP Server 配置" width="440"> |

### 终端

| 终端流式输出与思考推理 | 代码生成与文档编写 |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/streaming_reasoning.png" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/code.png" width="440"> |

| 工具调用与网络搜索验证 | 提供商与模型路由管理 |
| :---: | :---: |
| <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/tool_execution_verifier_internetSearch.png" width="440"> | <img src="https://raw.githubusercontent.com/umr-xiaomai/SeekClaw/master/seekclaw_screenshot/provider_model_management.png" width="440"> |

## ✨ 功能特性

### 🚀 Runtime First 架构

- **清洁架构**：以 `seekclaw_runtime` 为核心，为 CLI 和 Desktop 提供运行时能力
- **插件系统**：通过 Tools、Skills 和 MCP（Model Context Protocol）实现可扩展性
- **事件驱动**：通过事件总线实现渲染与业务逻辑解耦

### 🤖 多提供商支持

- **OpenAI 兼容**：OpenAI API 及兼容端点，模型 ID 以端点实际提供的为准
- **Anthropic**：Claude Opus、Claude Sonnet、Claude Haiku
- **Google Gemini**：通过 OpenAI 兼容端点接入
- **本地模型**：Ollama、LM Studio
- **模型选择**：可按名称、别名或标签搜索已注册的模型，并配置回退顺序
- **故障转移**：自动重试、指数退避和熔断器机制

### 🛠️ 工具生态系统

- **内置工具**：文件操作（读/写/编辑）、搜索（grep/glob）、Shell 命令执行（Windows x64 使用 PowerShell 7）
- **MCP 支持**：stdio、SSE 与 Streamable HTTP，环境变量认证、OAuth PKCE 与自动刷新，保留图片、音频、资源和结构化结果
- **技能系统**：兼容 `SKILL.md` 和旧格式，元数据发现与 `load_skill` 按需加载，保留脚本和引用
- **持续命令会话**：跨轮次读取输出、写入 stdin、PTY 与进程树取消

### 💻 现代化终端体验

- **流式输出**：实时 token 流式传输，显示思考/推理过程
- **实时 UI**：加载动画、进度条、工具状态和 Markdown 渲染
- **增量更新**：按帧差异更新终端活动区，保留已完成的输出

### 📁 工作区管理

- **项目识别**：自动识别 Git、.NET、Node.js、Python、Rust、Go、Unity、Vue 项目
- **隔离配置**：每个工作区独立的配置、缓存和内存，会话按工作区作用域隔离
- **工作区初始化**：`seekclaw init` 创建并打印集中存放的工作区状态目录
- **任务隔离**：按对话创建 Git worktree，支持快照归档与恢复

### 🔧 开发者体验

- **会话管理**：基于 SQLite 的会话持久化、恢复与并发访问
- **内存系统**：工作区特定的内存，自动上下文注入
- **跨对话记忆**：可选启用的用户级记忆，从成功对话中提炼长期偏好/纠正，并在后续新对话中自动召回（设置 → 高级设置，默认关闭）
- **验证机制**：代码修改后自动构建/检查/修复循环
- **热重载**：提示文件支持监视和重载
- **子任务管理**：子 Agent 异步执行、查询、等待、取消与同上下文继续
- **上下文自动化**：计划任务延续已有对话，可按变化或失败通知
- **脚本与 CI**：`seekclaw exec` 提供 stdin、JSONL 事件、输出 schema、明确退出码与原子结果文件

使用方式、Daemon 接口和恢复边界见 [任务执行、自动化与 CI](docs/task-runtime.md)。

Desktop 的搜索弹窗统一支持任务标题和当前会话正文，选中正文结果可跳转到消息。使用 SeekClaw Runtime 时，输入框可查看上下文窗口用量，空闲会话可通过 `/compact` 手动压缩。

Desktop 支持 [会话交互组件](docs/conversation-widgets.md)：AI 创建定时任务后直接显示可操作卡片，HTML/成果文件也可在本轮回答末尾预览和查看。

Desktop 设置中可选启用 Antigravity ACP。确认并重启后，Desktop 会话统一交给本机 Antigravity CLI 处理，SeekClaw Runtime 继续提供本地服务。Google 登录由 `agy` 自行处理。

## 📦 安装与运行

### 方式一：使用 Desktop 桌面端（推荐）

SeekClaw Desktop 是基于 Electron + Vue 3 的图形客户端。发布包内置自包含 .NET Runtime，**无需单独安装 .NET SDK**。可在 [GitHub Releases](https://github.com/umr-xiaomai/SeekClaw/releases) 下载以下版本。

- **Windows x64**：运行 `.exe` 安装程序，或解压便携版 `.zip` 后运行 `SeekClaw.exe`。两种包均随附 [PowerShell 7](seekclaw_third_party/powershell/README.md)。
- **Linux x64**：按发行版选用 `.deb` 或 `.rpm`，或解压便携版 `.tar.gz` 后运行 `seekclaw-desktop`。

### 从源码开发和打包 Desktop

准备 Git、.NET 10.0 SDK、Node.js 和 `seekclaw_desktop/package.json` 中 `packageManager` 指定的 pnpm 版本。Node.js 推荐使用 24.x LTS，依赖支持的版本范围见 `seekclaw_desktop/pnpm-lock.yaml`。以下命令从仓库根目录开始，在开发模式下运行 Desktop。

```bash
dotnet build seekclaw_cli
cd seekclaw_desktop
pnpm install --frozen-lockfile
pnpm dev
```

打包还需要 Python 3。在仓库根目录运行 Windows 的 `./build.cmd` 或 Linux 的 `python3 build.py`，按菜单选择 Windows / Linux x64 和包类型。脚本会递增 Desktop 补丁版本、安装依赖、运行测试并打包，产物写入 `publish/`。运行 `python build.py --help`（Linux 上用 `python3`）可查看参数。

### 方式二：通过 npm 安装 CLI

已发布到 npm 的 `seekclaw-cli` 是自包含 .NET 二进制包，安装后可直接使用，无需单独安装 .NET SDK（目前提供 Windows x64 平台二进制）：

前置要求：
- Node.js 18 或更高版本
- Git（使用 Git 工作区与 worktree 功能时需要）

```powershell
npm install -g seekclaw-cli

# 验证安装
seekclaw --version

# 进入交互式聊天
seekclaw
```

首次进入 CLI 交互模式时可以选择自动、浅色或深色主题。选择会保存，之后可输入 `/theme` 重新选择，也可以直接用 `/theme auto`、`/theme light` 或 `/theme dark`。自动模式按终端背景选配色。

也可以执行单次任务或恢复会话：

```powershell
seekclaw "解释这个项目的架构"
seekclaw --continue
seekclaw doctor
```

### 方式三：从源码运行 CLI

需要 .NET 10.0 SDK 与 Git：

```bash
git clone https://github.com/umr-xiaomai/SeekClaw.git
cd SeekClaw
dotnet build

# 交互式聊天模式
dotnet run --project seekclaw_cli

# 单次提示
dotnet run --project seekclaw_cli -- "解释这个项目的架构"

# 继续上一个会话
dotnet run --project seekclaw_cli -- --continue

# 恢复特定会话
dotnet run --project seekclaw_cli -- --resume "SESSION_ID"

# 覆盖模型（使用已配置的 provider/model）
dotnet run --project seekclaw_cli -- --model "openai/gpt-5.5"
```

## 🏗️ 架构设计

```mermaid
flowchart TD
    subgraph Frontends[前端层]
        Desktop[seekclaw_desktop<br/>Electron + Vue 3 桌面端]
        CLI[seekclaw_cli<br/>System.CommandLine + 渲染引擎]
        Web[seekclaw_webserver<br/>Blazor 文档与技能市场]
    end

    subgraph Runtime[seekclaw_runtime]
        Facade[SeekClawRuntime<br/>组合根 / Facade]
        Agent[Agent 主循环]
        Bus[(EventBus)]
        DMN[DaemonServer<br/>Named Pipe / Unix Socket]
        subgraph Provider[提供商层]
            PM[ProviderManager<br/>路由·重试·故障转移·熔断]
            MR[ModelRegistry]
            OAI[OpenAiCompatibleClient]
            ANT[AnthropicClient]
            HC[HealthChecker]
            UT[UsageTracker]
        end
        subgraph Plugins[插件与扩展]
            TR[ToolRegistry<br/>内置工具 / Computer Use]
            PR[PromptRegistry]
            SK[SkillManager]
            MCP[McpManager<br/>stdio / SSE / Streamable HTTP]
        end
        PP[PromptProvider<br/>文件化·热加载·变量]
        WS[WorkspaceManager]
        SS[SessionStore<br/>SQLite seekclaw.db]
        VF[BuildVerifier]
        CFG[ConfigStore<br/>~/.seekclaw/config.json]
    end

    Desktop -->|"JSONL IPC 2.1"| DMN
    Web -. 官方技能市场 API .-> SK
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

## 📁 项目结构

```text
SeekClaw/
├── seekclaw_desktop/       # 桌面客户端 (Electron + Vue 3)
│   ├── src/main/           # Electron 主进程、Daemon IPC 客户端
│   ├── src/renderer/       # Vue 3 渲染进程（对话、项目、任务规划、设置中心）
│   └── package.json
├── seekclaw_cli/           # CLI 终端前端
│   ├── Commands/           # CLI 命令（provider、model、switch、doctor、skill、mcp 等）
│   ├── Ui/                 # 终端渲染引擎与 ANSI 增量更新
│   └── Program.cs          # 入口点
├── seekclaw_runtime/       # 核心运行时引擎
│   ├── Agents/             # Agent 循环与上下文管理
│   ├── Acp/                # 可选的 ACP 后端接入
│   ├── ComputerUse/        # 计算机交互扩展（屏幕捕获与动作）
│   ├── Configuration/      # 配置管理与版本迁移
│   ├── Coordination/       # 文件写锁协调器
│   ├── Daemon/             # 本地 IPC 服务端 (Named Pipe / Unix Socket)
│   ├── Events/             # 事件总线系统
│   ├── Mcp/                # MCP 客户端实现 (stdio / SSE / Streamable HTTP)
│   ├── Prompts/            # 提示加载、变量组合与热重载
│   ├── Providers/          # LLM 提供商集成与故障转移
│   ├── Sessions/           # 会话持久化 (SQLite seekclaw.db)
│   ├── Skills/             # 技能加载与市场安装
│   ├── SubAgents/          # 子智能体协调体系
│   ├── Tools/              # 内置工具 (文件、搜索、规划、命令、网络等)
│   ├── Verification/       # 自动构建验证与自愈循环
│   └── Workspaces/         # 工作区感知与项目类型检测
├── seekclaw_webserver/     # Blazor Web 服务（文档、技能市场及 API）
├── seekclaw_website/       # VitePress 官网与文档站源码
├── docs/                   # 架构、交互与任务运行说明
├── seekclaw_third_party/   # 随包提供的第三方运行文件
├── seekclaw_tests/         # 运行时单元测试
├── seekclaw_cli_tests/     # CLI 单元测试
├── packaging/npm/         # npm 打包时生成的暂存目录
├── build.cmd / build.py    # Desktop 发布打包脚本
├── publish_npm.cmd / publish_npm.py  # CLI npm 打包与发布脚本
└── SeekClaw.slnx           # .NET 解决方案定义
```

## ⚙️ 配置

### 全局配置

全局配置位于 `~/.seekclaw/config.json`。下例中的 API Key 和模型 ID 请换成实际值。模型容量可自动解析，也可用 `contextWindow` 和 `maxOutput` 手动设置。缺少供应商检测值和内置容量时，上下文估算为 512,000 Token，输出估算最多为 128,000 Token，且不超过已解析上下文的四分之一。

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

### 工作区配置

SeekClaw 将应用状态存放在 `~/.seekclaw`（Windows 上为 `%USERPROFILE%\.seekclaw`）。项目配置、记忆、提示词、MCP 和技能集中存放在 `~/.seekclaw/workspaces/<workspace-key>/`。`<workspace-key>` 是工作区规范化完整路径的稳定 SHA-256 哈希。

在项目中运行 `seekclaw init` 会初始化并打印状态目录，不会改动项目目录或 `.gitignore`。项目内旧的 `.seekclaw/` 会被忽略，不会被迁移或删除。仓库中的 `AGENTS.md` 和 `.gitignore` 仍分别用于提供 Agent 指令和文件忽略规则。

每个项目可以在 `~/.seekclaw/workspaces/<workspace-key>/config.json` 中覆盖以下设置：

- 提供商和模型选择（`provider`、`model`、`temperature`）
- Agent 模式与系统提示词（`mode`、`systemPrompt`）
- 技能与工具禁用列表（`disabledSkills`、`disabledTools`）
- 构建验证命令（`autoVerify`、`verifyCommand`）
- MCP 服务器设置

## 🎯 使用示例

### 交互式聊天

```bash
seekclaw
# 或
seekclaw chat
```

### 单次任务

```bash
seekclaw "将认证模块重构为使用 JWT"
seekclaw "为 UserService 类编写单元测试"
seekclaw "修复项目中的构建错误"
```

### 切换模型与 Provider

```bash
# 交互式切换 Provider 与模型
seekclaw switch

# 或直接激活已配置的模型/Provider
seekclaw model use openai/gpt-5.5
seekclaw provider use anthropic
```

### 提供商管理

```bash
seekclaw provider list
seekclaw provider add --id deepseek --kind openai --base-url "https://api.deepseek.com/v1" --api-key "sk-..." --model "deepseek-chat"
seekclaw provider test deepseek
```

### 模型管理

```bash
seekclaw model list
seekclaw model info claude-opus
seekclaw model search "快速编码模型"
seekclaw model test openai/gpt-5.5
```

### 会话管理

```bash
# 列出当前工作区的会话
seekclaw sessions

# 恢复上一次或指定会话
seekclaw --continue
seekclaw --resume "SESSION_ID"
```

会话数据和 Desktop 项目列表统一保存在全局 SQLite 数据库 `~/.seekclaw/seekclaw.db`，用量记录保存在 `~/.seekclaw/usage.jsonl`。Desktop 专用的应用程序配置目录为 `~/.seekclaw/desktop/`。

### 技能与 MCP 管理

SeekClaw 从 `~/.seekclaw/workspaces/<workspace-key>/skills/` 加载项目技能，也会发现 `.agents/skills/` 和 `.claude/skills/` 提供的外部技能。项目内旧的 `.seekclaw/skills/` 和项目根目录的 `skills/` 不再参与技能发现。

```bash
# 从本地 .md / .zip 或 HTTP(S) URL 安装技能
seekclaw skill list
seekclaw skill install ./code-review.zip
seekclaw skill enable code-review

# MCP 管理
seekclaw mcp list
seekclaw mcp test
```

### 健康检查与用量

```bash
seekclaw doctor
seekclaw usage
seekclaw usage --days 7
```

## 🔌 扩展 SeekClaw

### 添加工具

实现 `ITool` 接口：

```csharp
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Tools;

public class MyTool : ITool
{
    public string Name => "my_tool";
    public string Description => "执行有用的操作";
    public JsonObject ParameterSchema => new() { ["type"] = "object" };
    public bool Mutating => false;
    public string StatusLabel => "正在运行我的工具";
    
    public Task<ToolResult> ExecuteAsync(
        JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult(ToolResult.Ok("操作完成"));
    }
}
```

### 创建技能

在 `~/.seekclaw/workspaces/<workspace-key>/skills/my-skill/` 下创建 `SKILL.md`。在 YAML front matter 中填写 `name` 和 `description`，随后在 Markdown 正文中写入技能指令。也可使用旧版 `skill.yaml` 和 `prompt.txt`。

### MCP 服务器

在工作区状态目录 `~/.seekclaw/workspaces/<workspace-key>/` 下的 `mcp/servers.json` 中配置。全局配置则使用 `~/.seekclaw/config.json` 的 `mcp.servers`。下面是工作区 `servers.json` 的格式。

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

## 🧪 测试

```bash
# 运行 Runtime 和 CLI 测试
dotnet test SeekClaw.slnx

# 运行特定测试类
dotnet test seekclaw_tests --filter "FullyQualifiedName~SeekClaw.Tests.ProviderTests"

# 运行 Desktop 测试（需先安装前端依赖）
pnpm --dir seekclaw_desktop test
```

## 📊 监控

SeekClaw 包含内置监控：

- **使用统计**：CLI `seekclaw usage` 显示输入、缓存与输出 Token 及平均延迟。Desktop「诊断与用量」提供用量热力图和明细。
- **健康检查**：提供商可用性和延迟
- **熔断器**：自动故障检测和恢复

## 🤝 贡献指南

1. Fork 本仓库
2. 创建功能分支 (`git checkout -b feature/amazing-feature`)
3. 提交更改 (`git commit -m '添加令人惊叹的功能'`)
4. 推送到分支 (`git push origin feature/amazing-feature`)
5. 创建 Pull Request

### 开发规范

- 遵循 SOLID 原则
- 保持清洁架构
- 为新功能编写单元测试
- 将提示存储在外部文件中（禁止硬编码字符串）
- 使用事件驱动模式进行 UI 更新

## 📄 许可证

本项目采用 MIT 许可证 - 查看 [LICENSE](LICENSE) 文件了解详情。

## 🙏 致谢

- 使用 .NET 10.0 和 System.CommandLine 构建
- 使用 Spectre.Console 进行终端渲染
- 遵循清洁架构和垂直切片模式

---

**SeekClaw** - 基于现代化 .NET 的高性能 AI Agent 运行时。
