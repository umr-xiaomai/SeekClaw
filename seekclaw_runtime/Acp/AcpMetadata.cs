using System.Text.Json;
using System.Text.Json.Nodes;
using static SeekClaw.Runtime.Acp.AcpClient;

namespace SeekClaw.Runtime.Acp;

/// <summary>Projects the documented ACP fields consumed by the desktop. Vendor extensions stay on the wire.</summary>
internal static class AcpMetadata
{
    internal static JsonElement Empty { get; } = Parse("{}");

    internal static JsonElement Initialize(JsonElement source)
    {
        var capabilities = Get(source, "agentCapabilities");
        var projection = Scalars(capabilities, "loadSession");
        projection["promptCapabilities"] = Scalars(Get(capabilities, "promptCapabilities"), "audio", "image", "embeddedContext");
        var result = Scalars(source, "protocolVersion");
        result["agentCapabilities"] = projection;
        result["agentInfo"] = Scalars(Get(source, "agentInfo"), "name", "title", "version");
        return AsElement(result);
    }

    internal static JsonElement Session(JsonElement source, string sessionId)
    {
        var result = new JsonObject { ["sessionId"] = sessionId };
        if (Get(source, "modes") is { ValueKind: JsonValueKind.Object } modes)
        {
            var projection = Scalars(modes, "currentModeId");
            if (Get(modes, "availableModes") is { ValueKind: JsonValueKind.Array } available)
                projection["availableModes"] = Objects(available, mode => Scalars(mode, "id", "name", "description"));
            result["modes"] = projection;
        }
        if (Get(source, "models") is { ValueKind: JsonValueKind.Object } models)
        {
            var projection = Scalars(models, "currentModelId");
            projection["availableModels"] = Objects(Get(models, "availableModels"), model => Scalars(model, "modelId", "name", "description"));
            result["models"] = projection;
        }
        if (Get(source, "configOptions") is { ValueKind: JsonValueKind.Array } options)
            result["configOptions"] = Objects(options, ConfigOption);
        return AsElement(result);
    }

    internal static JsonElement Prompt(JsonElement source)
    {
        if (String(source, "stopReason") is null)
            throw new AcpException(AcpError.Protocol, "Antigravity CLI did not return an ACP prompt stop reason.");
        var result = Scalars(source, "stopReason");
        if (Get(source, "usage") is { ValueKind: JsonValueKind.Object } usage)
            result["usage"] = Scalars(usage, "inputTokens", "outputTokens", "totalTokens", "thoughtTokens", "cachedReadTokens", "cachedWriteTokens");
        return AsElement(result);
    }

    internal static JsonElement ModeOption(JsonElement metadata) =>
        Values(Get(metadata, "configOptions")).FirstOrDefault(option => String(option, "category") == "mode" || String(option, "id") == "mode");

    internal static bool IsLegacyMode(string? modeId) => modeId is "plan" or "default";

    internal static bool IsSupportedMode(string? modeId) => IsLegacyMode(modeId) || modeId is "accept-edits" or "auto";

    internal static string? CurrentMode(JsonElement metadata) => String(ModeOption(metadata), "currentValue")
        ?? String(Get(metadata, "modes"), "currentModeId");

    internal static bool OffersSessionMode(JsonElement metadata, string modeId)
    {
        var option = ModeOption(metadata);
        if (Get(option, "options").ValueKind == JsonValueKind.Array) return OffersMode(option, modeId);
        var legacy = Get(Get(metadata, "modes"), "availableModes");
        return legacy.ValueKind == JsonValueKind.Array
            ? Values(legacy).Any(mode => String(mode, "id") == modeId)
            : IsLegacyMode(modeId);
    }

    internal static bool OffersMode(JsonElement option, string modeId) => Values(Get(option, "options")).Any(item =>
        String(item, "value") == modeId || Values(Get(item, "options")).Any(nested => String(nested, "value") == modeId));

    internal static JsonElement WithMode(JsonElement metadata, string modeId, JsonElement updatedOptions = default)
    {
        var result = JsonNode.Parse(metadata.GetRawText())!.AsObject();
        if (result["modes"] is not JsonObject modes)
        {
            modes = new JsonObject();
            result["modes"] = modes;
        }
        modes["currentModeId"] = modeId;
        if (updatedOptions.ValueKind == JsonValueKind.Array) result["configOptions"] = Objects(updatedOptions, ConfigOption);
        if (result["configOptions"] is JsonArray options)
        {
            foreach (var entry in options.OfType<JsonObject>())
                if (entry["category"]?.GetValue<string>() == "mode" || entry["id"]?.GetValue<string>() == "mode")
                    entry["currentValue"] = modeId;
        }
        return AsElement(result);
    }

    private static JsonObject ConfigOption(JsonElement option)
    {
        var result = Scalars(option, "id", "name", "description", "category", "type", "currentValue");
        if (Get(option, "options") is { ValueKind: JsonValueKind.Array } choices)
        {
            result["options"] = Objects(choices, item =>
            {
                var choice = Scalars(item, "value", "name", "description", "group");
                if (Get(item, "options") is { ValueKind: JsonValueKind.Array } nested)
                    choice["options"] = Objects(nested, child => Scalars(child, "value", "name", "description"));
                return choice;
            });
        }
        return result;
    }

    private static JsonObject Scalars(JsonElement source, params string[] keys)
    {
        var result = new JsonObject();
        foreach (var key in keys)
        {
            var value = Get(source, key);
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                result[key] = JsonNode.Parse(value.GetRawText());
        }
        return result;
    }

    private static JsonArray Objects(JsonElement source, Func<JsonElement, JsonObject> project) =>
        new(Values(source).Where(value => value.ValueKind == JsonValueKind.Object).Select(project).ToArray());

    private static JsonElement AsElement(JsonObject value) => Parse(value.ToJsonString());

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
