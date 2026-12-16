using System.Text.Json;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SeekClaw.Runtime.Skills;

/// <summary>skill.yaml manifest inside a skill directory.</summary>
public sealed class SkillManifest
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Version { get; set; }
    /// <summary>Prompt file relative to the skill directory (default prompt.txt).</summary>
    public string Prompt { get; set; } = "prompt.txt";
}

public sealed record SkillInfo(SkillManifest Manifest, string Directory, bool Enabled)
{
    public string Name => Manifest.Name;
    public string PromptFile
    {
        get
        {
            try
            {
                // The manifest is user-controlled content. Resolve it through the same
                // workspace guard as file tools so a prompt such as "../secret" (or a
                // symlink to an outside file) cannot be injected into the system prompt.
                return WorkspacePathGuard.Resolve(Directory, Manifest.Prompt);
            }
            catch (Exception ex) when (ex is ArgumentException
                                           or IOException
                                           or NotSupportedException
                                           or PathTooLongException
                                           or UnauthorizedAccessException)
            {
                return "";
            }
        }
    }
}

public interface ISkillManager
{
    /// <summary>Discovers global and workspace skills. Directory changes apply without restart.</summary>
    IReadOnlyList<SkillInfo> Discover(WorkspaceInfo workspace);

    void SetEnabled(string skillName, bool enabled);
}

/// <summary>
/// Directory-based skills: each skill is a folder with skill.yaml + prompt.txt.
/// Only metadata is injected. Full instructions and supporting files are loaded on demand.
/// </summary>
public sealed partial class SkillManager : ISkillManager
{
    private const int MaxCachedManifests = 512;
    private const int MaxCachedMetadataChars = 4 * 1024;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
#pragma warning disable IL2026, IL3050 // YAML manifest parsing uses reflection; acceptable for plugin metadata
    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();
#pragma warning restore IL2026, IL3050

    private readonly IConfigStore _configStore;
    private readonly string _globalSkillsDir;
    private volatile WorkspaceInfo? _workspace;
    private readonly Lock _discoveryGate = new();
    private readonly Dictionary<string, (ManifestSource Source, SkillManifest? Manifest)> _manifestCache = new(PathComparer);

    public SkillManager(IConfigStore configStore, IPromptRegistry promptRegistry, string? globalSkillsDir = null)
    {
        _configStore = configStore;
        _globalSkillsDir = globalSkillsDir ?? SeekClawPaths.SkillsDir;
        promptRegistry.Register(new PromptContribution("skills", PromptSlot.Skill, (ctx, _) =>
            ValueTask.FromResult(BuildCatalog(ctx)?.Text)) { IsLiteral = true });
    }

    /// <summary>Binds the manager to the current workspace (called during runtime initialization).</summary>
    public void Attach(WorkspaceInfo workspace) => _workspace = workspace;

    internal ContextPlanner.PromptCatalog? BuildCatalog(PromptRenderContext context)
    {
        var attached = _workspace;
        var workspace = context.Workspace ?? (PathComparer.Equals(attached?.Root, context.WorkspaceRoot) ? attached : null);
        if (workspace is null) return null;
        var entries = DiscoverLoadable(workspace).Select(skill =>
        {
            var name = ContextPlanner.CatalogName(skill.Name);
            var description = skill.Manifest.Description?.ReplaceLineEndings(" ").Trim();
            return new ContextPlanner.CatalogEntry(skill.Name, "\n- " + name,
                string.IsNullOrWhiteSpace(description) ? null : ": " + description);
        }).ToArray();
        return ContextPlanner.FitCatalog(entries, context.CatalogTokenBudget ?? ContextPlanner.MaxCatalogTokens,
            "Available skills (metadata only). Use load_skill by name for instructions, or with a relative file path for supporting files.",
            "Call load_skill without a name to list skills.");
    }

    internal IEnumerable<SkillInfo> DiscoverLoadable(WorkspaceInfo workspace) =>
        Discover(workspace).Where(skill => skill.Enabled && File.Exists(skill.PromptFile));

    public string Load(WorkspaceInfo workspace, string name, string? file = null)
    {
        var skill = Discover(workspace).FirstOrDefault(s => s.Enabled
            && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Enabled skill not found: {name}");
        var path = file is null ? skill.PromptFile : WorkspacePathGuard.Resolve(skill.Directory, file);
        if (!File.Exists(path)) throw new FileNotFoundException("Skill file not found.", path);
        if (new FileInfo(path).Length > 512 * 1024)
            throw new InvalidDataException("Skill file exceeds the 512 KiB text limit.");
        var text = File.ReadAllText(path);
        // Supporting files retain their paths so the model can resolve relative references.
        return $"Skill: {skill.Name}\nDirectory: {skill.Directory}\nFile: {path}\n\n"
            + ContextPlanner.FitInjectedText(text);
    }

    public IReadOnlyList<SkillInfo> Discover(WorkspaceInfo workspace)
    {
        var disabledGlobal = _configStore.State.DisabledSkills;
        var disabledWorkspace = workspace.Config?.DisabledSkills ?? [];
        var skills = new Dictionary<string, SkillInfo>(StringComparer.OrdinalIgnoreCase);

        var roots = new List<string> { _globalSkillsDir };
        // Preserve source-only local skills when executing in a Git worktree. Native
        // SeekClaw directories take precedence over compatible ecosystem layouts.
        foreach (var project in new[] { workspace.ConfigurationRoot, workspace.Root }.OfType<string>().Distinct(PathComparer))
        {
            if (workspace.IsSsh && PathComparer.Equals(project, workspace.Root)) continue;
            roots.Add(Path.Combine(project, ".claude", "skills"));
            roots.Add(Path.Combine(project, ".agents", "skills"));
        }
        roots.Add(workspace.SkillsDir);
        foreach (var root in roots.Select(Path.GetFullPath).Distinct(PathComparer))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root).Order(PathComparer))
            {
                if (Path.GetFileName(dir).StartsWith('.')) continue;
                var manifest = GetDiscoveredManifest(dir);
                if (manifest is null) continue;
                var enabled = !disabledGlobal.ContainsKey(manifest.Name)
                              && !disabledWorkspace.Contains(manifest.Name, StringComparer.OrdinalIgnoreCase);
                // Workspace skills override same-named global skills.
                skills[manifest.Name] = new SkillInfo(manifest, dir, enabled);
            }
        }

        return skills.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void SetEnabled(string skillName, bool enabled)
    {
        if (enabled)
        {
            _configStore.State.DisabledSkills.Remove(skillName);
            if (_workspace?.Config?.DisabledSkills is { } disabled
                && disabled.RemoveAll(name => name.Equals(skillName, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Directory.CreateDirectory(_workspace.SeekClawDir);
                File.WriteAllText(
                    _workspace.ConfigFile,
                    JsonSerializer.Serialize(_workspace.Config, SeekClawJsonContext.Default.WorkspaceConfig));
            }
        }
        else
            _configStore.State.DisabledSkills[skillName] = "";
        _configStore.SaveState();
    }

    internal static string SanitizeSkillName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(name
            .Select(ch => invalid.Contains(ch) || ch is '/' or '\\' ? '-' : ch)
            .ToArray()).Trim();
        sanitized = sanitized.TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
            return "imported-skill";
        if (!string.Equals(Path.GetFileName(sanitized), sanitized, StringComparison.Ordinal))
            return "imported-skill";

        var reserved = sanitized.Split('.')[0].Trim();
        if (reserved.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || reserved.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || reserved.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || reserved.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || (reserved.Length == 4
                && (reserved.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || reserved.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && char.IsDigit(reserved[3])))
        {
            return "_" + sanitized;
        }

        return sanitized;
    }

    private static bool LooksLikeSkillDirectory(string directory) =>
        File.Exists(Path.Combine(directory, "SKILL.md"))
        || File.Exists(Path.Combine(directory, "skill.yaml"))
        || File.Exists(Path.Combine(directory, "skill.yml"))
        || File.Exists(Path.Combine(directory, "prompt.txt"));

    private static string EscapeYaml(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private enum ManifestKind { Bare, Yaml, Markdown }

    private readonly record struct ManifestSource(ManifestKind Kind, string? Text);

    private SkillManifest? GetDiscoveredManifest(string dir)
    {
        // Compare contents so even same-size replacements with preserved timestamps
        // are visible on the next scan.
        var source = ReadManifestSource(dir);
        lock (_discoveryGate)
        {
            if (source is null || source.Value.Text?.Length > MaxCachedMetadataChars)
            {
                _manifestCache.Remove(dir);
                return source is { } uncached ? ParseManifest(dir, uncached) : null;
            }
            if (!_manifestCache.TryGetValue(dir, out var cached) || cached.Source != source.Value)
            {
                cached = (source.Value, ParseManifest(dir, source.Value));
                if (_manifestCache.Count >= MaxCachedManifests && !_manifestCache.ContainsKey(dir))
                    _manifestCache.Remove(_manifestCache.Keys.First());
                _manifestCache[dir] = cached;
            }
            var manifest = cached.Manifest;
            return manifest is null ? null : new SkillManifest
            {
                Name = manifest.Name, Description = manifest.Description, Version = manifest.Version, Prompt = manifest.Prompt,
            };
        }
    }

    private static SkillManifest? LoadManifest(string dir) =>
        ReadManifestSource(dir) is { } source ? ParseManifest(dir, source) : null;

    private static ManifestSource? ReadManifestSource(string dir)
    {
        try
        {
            var markdown = Path.Combine(dir, "SKILL.md");
            if (File.Exists(markdown))
            {
                if (new FileInfo(markdown).Length > 512 * 1024) return null;
                using var reader = File.OpenText(markdown);
                if (reader.ReadLine()?.Trim() == "---")
                {
                    var metadata = new System.Text.StringBuilder();
                    string? line;
                    while ((line = reader.ReadLine()) is not null && line.Trim() != "---")
                    {
                        metadata.AppendLine(line);
                        if (metadata.Length > 64 * 1024) return null;
                    }
                    if (line is null) return null;
                    return new(ManifestKind.Markdown, metadata.ToString());
                }
                return new(ManifestKind.Markdown, null);
            }

            var file = Path.Combine(dir, "skill.yaml");
            if (!File.Exists(file)) file = Path.Combine(dir, "skill.yml");
            if (File.Exists(file))
            {
                if (new FileInfo(file).Length > 64 * 1024) return null;
                return new(ManifestKind.Yaml, File.ReadAllText(file));
            }
            return File.Exists(Path.Combine(dir, "prompt.txt")) ? new(ManifestKind.Bare, null) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static SkillManifest? ParseManifest(string dir, ManifestSource source)
    {
        try
        {
            SkillManifest? manifest;
            if (source.Text is null) manifest = new SkillManifest();
            else lock (Yaml) manifest = Yaml.Deserialize<SkillManifest>(source.Text);
            if (manifest is null) return null;
            if (source.Kind == ManifestKind.Markdown) manifest.Prompt = "SKILL.md";
            if (string.IsNullOrWhiteSpace(manifest.Name))
            {
                var dirName = Path.GetFileName(dir);
                if (!dirName.StartsWith(ExtractionPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    manifest.Name = dirName;
                }
            }
            return manifest;
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }
    }
}
