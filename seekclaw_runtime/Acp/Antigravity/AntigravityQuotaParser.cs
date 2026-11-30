using System.Text.Json;

namespace SeekClaw.Runtime.Acp.Antigravity;

internal static class AntigravityQuotaParser
{
    internal const int MaxOutputChars = 32 * 1024;
    private const string ModelListPrefix = "Models within this group:";

    public static AcpQuotaSnapshot? Parse(string output)
    {
        if (output.Length > MaxOutputChars) return null;
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            var turns = AcpClient.Get(root, "num_turns");
            var command = AcpClient.Get(root, "command");
            if (AcpClient.String(root, "status") != "SUCCESS" ||
                turns.ValueKind != JsonValueKind.Number || !turns.TryGetInt32(out var turnCount) || turnCount != 0 ||
                AcpClient.String(command, "name") != "usage") return null;

            var groups = new List<AcpQuotaGroup>();
            var source = AcpClient.Get(AcpClient.Get(command, "data"), "groups");
            if (source.ValueKind != JsonValueKind.Array) return null;
            foreach (var group in source.EnumerateArray().Take(16))
            {
                if (DisplayText(AcpClient.String(group, "name")) is not { } label) continue;
                var limits = ReadLimits(AcpClient.Get(group, "buckets"));
                if (limits.Count == 0) continue;
                groups.Add(new(label, ReadModels(AcpClient.String(group, "description")), limits));
            }
            return groups.Count > 0 ? new(groups.AsReadOnly()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadModels(string? description)
    {
        // The agy usage JSON currently lists models in the group description.
        if (description is null || !description.StartsWith(ModelListPrefix, StringComparison.Ordinal)) return [];
        return Array.AsReadOnly(description[ModelListPrefix.Length..].Split(',')
            .Select(DisplayText).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(128).ToArray());
    }

    private static IReadOnlyList<AcpQuotaLimit> ReadLimits(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Array) return [];
        var limits = new List<AcpQuotaLimit>(2);
        foreach (var bucket in source.EnumerateArray())
        {
            var kind = AcpClient.String(bucket, "window") switch
            {
                "weekly" => "weekly",
                "5h" => "fiveHour",
                _ => null
            };
            if (kind is null || limits.Any(limit => limit.Kind == kind)) continue;

            var disabled = AcpClient.Get(bucket, "disabled").ValueKind == JsonValueKind.True;
            var fraction = AcpClient.Get(bucket, "remaining_fraction");
            var reset = AcpClient.Get(bucket, "reset_time");
            double? percent = !disabled && fraction.ValueKind == JsonValueKind.Number &&
                fraction.TryGetDouble(out var value) && value is >= 0 and <= 1 ? value * 100 : null;
            long? resetsAt = reset.ValueKind == JsonValueKind.String && reset.TryGetDateTimeOffset(out var time)
                ? time.ToUnixTimeMilliseconds() : null;
            if (disabled || percent.HasValue || resetsAt.HasValue) limits.Add(new(kind, percent, resetsAt, disabled));
        }
        return limits.AsReadOnly();
    }

    private static string? DisplayText(string? value)
    {
        var text = value?.Trim();
        return text is { Length: > 0 and <= 120 } && !text.Contains('@') && !text.Any(char.IsControl) ? text : null;
    }
}
