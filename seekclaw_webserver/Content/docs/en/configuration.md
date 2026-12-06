# Configuration Reference

SeekClaw stores Providers, models, Profiles, routing, and Agent defaults in a global configuration and supports a smaller set of workspace overrides. Desktop and CLI operate on the same data.

## File locations

The application state directory is `~/.seekclaw` (`%USERPROFILE%\.seekclaw` on Windows). Run `seekclaw init` from the project to find its workspace state directory.

| File | Purpose |
| --- | --- |
| `~/.seekclaw/config.json` | Global Providers, models, Profiles, routing, Agent, and MCP configuration |
| `~/.seekclaw/state.json` | Internal state such as the last Session, routing cursors, and disabled Skills |
| `~/.seekclaw/usage.jsonl` | Calls, tokens, latency, and cost records |
| `~/.seekclaw/workspaces/<workspace-key>/config.json` | Overrides for one project |

On first run, the Runtime generates the global configuration by serializing the code-defined defaults (`DefaultSeekClawConfig`) to `~/.seekclaw/config.json`; no static default configuration file is shipped anymore. Provider and model data are user-managed after that point.

## Global configuration shape

This example uses the current field names:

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
      "proxy": null,
      "timeoutSeconds": 120,
      "headers": null,
      "enabled": true,
      "priority": 1,
      "models": [
        {
          "id": "gpt-5.5",
          "alias": null,
          "contextWindow": 400000,
          "maxOutput": 128000,
          "capabilities": {
            "streaming": true,
            "thinking": false,
            "vision": true,
            "image": false,
            "toolCalling": true,
            "jsonMode": true,
            "reasoning": true,
            "maxReasoningLevel": "XHigh",
            "embedding": false,
            "mcp": true
          },
          "inputPricePerMTok": 1.25,
          "outputPricePerMTok": 10,
          "tags": ["balanced", "quality"]
        }
      ]
    }
  ],
  "routing": {
    "failoverEnabled": true,
    "deepSeekOptimizationEnabled": false,
    "fallback": ["openai/gpt-5.5"],
    "loadBalance": "priority",
    "retry": {
      "maxAttempts": 3,
      "baseDelaySeconds": 1,
      "maxDelaySeconds": 20,
      "circuitBreakThreshold": 4,
      "circuitCooldownSeconds": 60
    }
  },
  "agent": {
    "maxSteps": 40,
    "autoVerify": true,
    "maxRepairAttempts": 3,
    "enableContextCompaction": true,
    "maxOutputContinuations": 6,
    "mode": "edit",
    "systemPrompt": "system/default",
    "thinkingBudgetTokens": 16384,
    "reasoningLevel": "High",
    "maxToolOutputChars": 60000,
    "bashTimeoutSeconds": 180,
    "scheduledTurnTimeoutSeconds": 1800,
    "networkEnabled": true
  },
  "mcp": { "servers": {} }
}
```

> `thinkingBudgetTokens` is the base thinking budget; the effective budget scales with the reasoning depth level (high ×2, max ×4, xhigh ×8, ultra ×16) and is capped only by the model's `maxOutput` minus a small answer reserve — long tasks are no longer forced to stop thinking at half the output window. With `enableContextCompaction` enabled (default), when the history approaches the context limit the Agent first summarizes the earlier conversation into compact memory before continuing, so a single turn is never interrupted by context or thinking length; a failed compaction falls back to plain trimming and never aborts the turn. When a single completion hits the model's `maxOutput` cap (`finish_reason` length/max_tokens), the Agent automatically continues with the next step instead of ending the turn; for empty output it nudges the model to produce real content, and it only stops with a clear warning after `maxOutputContinuations` (default 6) consecutive truncations.

### Provider keys

- `kind` must be `openai` or `anthropic`.
- `apiKey` stores the credential directly, and Desktop displays and edits it. Runtime reads API keys only from this configuration field and never from environment variables.
- `organization`, `proxy`, `headers`, and `timeoutSeconds` can be set when required by the service.
- `promptCaching` defaults to enabled; Anthropic requests emit native cache checkpoints and incompatible third-party gateways can opt out.
- `reasoningEffortMap` can override neutral levels with Provider wire values, for example `{ "ultra": "xhigh" }`.
- `agent.reasoningLevel` is the default for CLI and legacy clients; Desktop persists the selected level independently in each Session.
- `capabilities` declares a model's `thinking`, `reasoning` and `maxReasoningLevel` manually. When absent, the runtime infers them from model-list metadata (for example OpenRouter's `supported_parameters`) and built-in family rules (OpenAI o-series and GPT-5, Claude 3.7+/4, DeepSeek, Gemini 2.5/3, Grok 3-mini/4); unknown models are treated as having no reasoning support. Levels above the declared maximum are clamped automatically, and DeepSeek always maps `XHigh`/`Ultra` to `Max`.

### Routing

`loadBalance` supports `priority`, `roundRobin`, `leastUsed`, `lowestCost`, `fastest`, and `sticky`. Every item in `fallback` must be a `provider/model` reference.

`failoverEnabled` (default `true`) controls automatic failover across candidates in the fallback chain. When disabled, failure stops immediately and surfaces the raw provider error.

### Agent modes

`mode` supports `edit`, `plan`, `readonly`, and `auto`. Workspace configurations can override the global Agent default.

## Workspace overrides

`~/.seekclaw/workspaces/<workspace-key>/config.json` uses a smaller dedicated shape rather than copying the complete global configuration:

```json
{
  "provider": "openai",
  "model": "gpt-5.5",
  "strategy": "quality",
  "temperature": 0.2,
  "mode": "edit",
  "systemPrompt": "system/default",
  "disabledSkills": ["legacy-migration"],
  "disabledTools": [],
  "autoVerify": true,
  "verifyCommand": "dotnet test",
  "mcp": { "servers": {} }
}
```

## Reload behavior

Saving through Desktop's Daemon administration methods updates that Daemon immediately. CLI commands persist the file for subsequent CLI processes, but a separate Daemon already in memory does not automatically observe the external write. After editing with CLI or an editor, reconnect or restart an existing Daemon, or use the appropriate administration method. Prompt-file hot reload is a separate mechanism.

If the global JSON is invalid, the Runtime preserves the file for inspection and falls back to the seed defaults. Repair the original file before restarting to avoid accidentally saving the fallback state.

## Automatic model limits and multimodal input

Desktop can fetch models using an unsaved provider draft, including its endpoint, key, proxy and timeout. Discovery does not persist configuration. Context and output limits have independent `contextWindowAuto` / `maxOutputAuto` flags. Automatic mode uses `detectedContextWindow` / `detectedMaxOutput` from the model-list response, then the built-in catalog. Each limit is estimated only when neither source supplies it. The context estimate is 512,000 tokens. The output estimate is capped at 128,000 tokens or one-quarter of the resolved context window, whichever is smaller. A standard `/models` response containing only IDs does not report exact limits.

`contextWindow` / `maxOutput` preserve manual values for switching back. Existing configurations without automatic flags retain their numeric settings. Requests and context budgets use the resolved limits. Image input is always enabled; legacy `vision: false` is accepted but cannot disable it. The provider API must still support the submitted image format.
