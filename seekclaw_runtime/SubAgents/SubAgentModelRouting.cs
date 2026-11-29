using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.SubAgents;

internal static class SubAgentModelRouting
{
    private const int MaxAlternatives = 12;
    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;

    internal sealed record Route(ModelInfo Model, string PrimaryModelRef, bool PinModel);

    internal static bool CanDisplayRef(string reference) => reference.Length <= 96 && !reference.Any(char.IsControl);

    internal static IReadOnlyList<ModelInfo> Alternatives(IModelRegistry registry, ModelInfo primary, CircuitBreaker? breaker) =>
        ModelsInScope(registry, primary, ultra: true, breaker)
            .Where(model => !IdComparer.Equals(model.Ref, primary.Ref) && CanDisplayRef(model.Ref))
            .OrderBy(model => model.Ref, IdComparer)
            .Take(MaxAlternatives)
            .ToList();

    internal static Route Resolve(IModelRegistry registry, ModelInfo primary, string? requested, bool ultra, CircuitBreaker? breaker)
    {
        if (string.IsNullOrWhiteSpace(requested)) return new Route(primary, primary.Ref, PinModel: ultra);
        requested = requested.Trim();
        if (IdComparer.Equals(requested, primary.Ref)) return new Route(primary, primary.Ref, PinModel: ultra);

        // Check IDs before aliases across the applicable provider scope, including disabled
        // entries. A known but disabled ID must not resolve as a different model's alias.
        var all = registry.All(includeDisabledProviders: true);
        var options = ModelsInScope(registry, primary, ultra, breaker);
        var slash = requested.IndexOf('/');
        var providerId = slash > 0 && all.Any(model => IdComparer.Equals(model.Provider.Id, requested[..slash]))
            ? requested[..slash] : ultra ? primary.Provider.Id : null;
        var modelId = slash > 0 && providerId is not null && IdComparer.Equals(providerId, requested[..slash])
            ? requested[(slash + 1)..] : requested;
        var scoped = providerId is null ? all : all.Where(model => IdComparer.Equals(model.Provider.Id, providerId));
        var matches = scoped.Where(model => IdComparer.Equals(model.Model.Id, modelId)).Take(2).ToList();
        if (matches.Count == 0)
            matches = scoped.Where(model => IdComparer.Equals(model.Model.Alias, modelId)).Take(2).ToList();
        if (matches.Count == 1 && options.Any(model => IdComparer.Equals(model.Ref, matches[0].Ref)))
            return new Route(matches[0], primary.Ref, PinModel: ultra);
        // Invalid overrides are a fallback to the exact model that issued the tool call.
        return new Route(primary, primary.Ref, PinModel: true);
    }

    private static IReadOnlyList<ModelInfo> ModelsInScope(IModelRegistry registry, ModelInfo primary, bool ultra,
        CircuitBreaker? breaker) => registry.All()
            .Where(model => model.Model.SubAgentEnabled != false
                && (!ultra || breaker?.IsOpen(model.Ref) != true || IdComparer.Equals(model.Ref, primary.Ref))
                && (!ultra || IdComparer.Equals(model.Provider.Id, primary.Provider.Id)
                    && (model.Model.SubAgentEnabled == true || IdComparer.Equals(model.Ref, primary.Ref))))
            .GroupBy(model => model.Ref, IdComparer)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToList();
}
