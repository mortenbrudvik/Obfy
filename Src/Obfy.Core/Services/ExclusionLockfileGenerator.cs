using System.Text.Json;
using System.Text.Json.Nodes;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// A single deterministic exclusion recommendation produced by static framework/reflection analysis
/// or dynamic runtime trace capture.
/// </summary>
public sealed record ExclusionLockfileEntry(
    string Kind,
    string Target,
    string Source,
    string Reason);

/// <summary>
/// Reproducible zero-breakage exclusion lockfile emitted by <c>obfy trace</c>.
/// Can be passed directly or merged into <c>obfy.json</c>.
/// </summary>
public sealed record ExclusionLockfile(
    int SchemaVersion,
    string GeneratedUtc,
    IReadOnlyList<string> InputAssemblies,
    IReadOnlyList<DetectedFrameworkSummary> DetectedFrameworks,
    IReadOnlyList<string> ExcludedTypes,
    IReadOnlyList<string> ExcludedMethods,
    IReadOnlyList<ExclusionLockfileEntry> Entries);

/// <summary>
/// Generates deterministic exclusion lockfiles from deep framework auto-detection,
/// static reflection-risk analysis, and optional dynamic runtime trace outputs.
/// </summary>
public sealed class ExclusionLockfileGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IReflectionRiskAnalyzer _riskAnalyzer;

    public ExclusionLockfileGenerator(IReflectionRiskAnalyzer riskAnalyzer)
    {
        _riskAnalyzer = riskAnalyzer ?? throw new ArgumentNullException(nameof(riskAnalyzer));
    }

    public async Task<ExclusionLockfile> GenerateAsync(
        IReadOnlyList<string> assemblyPaths,
        ObfySettings settings,
        IReadOnlyCollection<string>? dynamicObservedTypes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);
        ArgumentNullException.ThrowIfNull(settings);
        if (assemblyPaths.Count == 0)
            throw new ArgumentException("At least one assembly path is required.", nameof(assemblyPaths));

        var modules = new List<ModuleDef>();
        var allTypeNames = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var detectedFrameworks = new Dictionary<string, DetectedFrameworkSummary>(StringComparer.Ordinal);
            var excludedTypes = new SortedSet<string>(StringComparer.Ordinal);
            var excludedMethods = new SortedSet<string>(StringComparer.Ordinal);
            var entries = new List<ExclusionLockfileEntry>();
            var seenEntries = new HashSet<string>(StringComparer.Ordinal);

            void AddEntry(string kind, string target, string source, string reason)
            {
                if (string.IsNullOrWhiteSpace(target))
                    return;
                var key = $"{kind}|{target}";
                if (!seenEntries.Add(key))
                    return;
                entries.Add(new ExclusionLockfileEntry(kind, target, source, reason));
                if (kind == "type")
                    excludedTypes.Add(target);
                else if (kind == "method")
                    excludedMethods.Add(target);
            }

            foreach (var path in assemblyPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Assembly not found: {path}", path);

                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                if (WebcilContainer.TryUnwrap(bytes, out var peBytes, out _))
                    bytes = peBytes;

                var mod = ModuleDefMD.Load(bytes);
                modules.Add(mod);
                foreach (var t in mod.GetTypes())
                {
                    if (!t.IsGlobalModuleType && !ObfuscatorHelpers.IsRuntimeHelper(t))
                        allTypeNames.Add(t.FullName.Replace('/', '.'));
                }

                var analysis = _riskAnalyzer.AnalyzeModule(mod, settings, path);
                foreach (var fw in analysis.DetectedFrameworks)
                    detectedFrameworks[fw.Framework] = fw;

                foreach (var risk in analysis.Risks)
                {
                    if (!string.IsNullOrWhiteSpace(risk.SuggestedExclusionPattern))
                    {
                        var kind = string.Equals(risk.SuggestedExclusionKind, "method", StringComparison.OrdinalIgnoreCase)
                            ? "method"
                            : "type";
                        AddEntry(kind, risk.SuggestedExclusionPattern, $"StaticRisk:{risk.Category}", risk.Message);
                    }
                    else if (!string.IsNullOrWhiteSpace(risk.TargetSymbol) &&
                             allTypeNames.Contains(risk.TargetSymbol))
                    {
                        AddEntry("type", risk.TargetSymbol, $"StaticRisk:{risk.Category}", risk.Message);
                    }
                }
            }

            var frameworkPlan = FrameworkAutoExclusionAnalyzer.Analyze(modules);
            foreach (var fw in frameworkPlan.Summaries)
                detectedFrameworks[fw.Framework] = fw;

            foreach (var preservedType in frameworkPlan.PreservedTypes)
            {
                var full = preservedType.FullName.Replace('/', '.');
                AddEntry("type", full, "FrameworkAutoDetect", "Preserved by automatic framework convention analyzer");
            }

            if (dynamicObservedTypes is not null)
            {
                foreach (var raw in dynamicObservedTypes)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        continue;
                    var normalized = raw.Trim().Replace('+', '.').Replace('/', '.');
                    if (allTypeNames.Contains(normalized))
                    {
                        AddEntry("type", normalized, "RuntimeTrace", "Observed dynamically during traced execution");
                    }
                }
            }

            return new ExclusionLockfile(
                SchemaVersion: 1,
                GeneratedUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                InputAssemblies: assemblyPaths.Select(Path.GetFullPath).ToList(),
                DetectedFrameworks: detectedFrameworks.Values.OrderBy(f => f.Framework, StringComparer.Ordinal).ToList(),
                ExcludedTypes: excludedTypes.ToList(),
                ExcludedMethods: excludedMethods.ToList(),
                Entries: entries.OrderBy(e => e.Kind, StringComparer.Ordinal)
                                .ThenBy(e => e.Target, StringComparer.Ordinal)
                                .ToList());
        }
        finally
        {
            foreach (var mod in modules)
                mod.Dispose();
        }
    }

    public static string Serialize(ExclusionLockfile lockfile) =>
        JsonSerializer.Serialize(lockfile, JsonOptions);

    /// <summary>
    /// Merges discovered type &amp; method exclusions into an existing <c>obfy.json</c> without duplicates.
    /// </summary>
    public static async Task<int> MergeIntoConfigAsync(
        string configPath,
        ExclusionLockfile lockfile,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(lockfile);

        JsonObject root;
        if (File.Exists(configPath))
        {
            var raw = await File.ReadAllTextAsync(configPath, cancellationToken).ConfigureAwait(false);
            root = JsonNode.Parse(raw)?.AsObject()
                   ?? throw new InvalidOperationException($"Config file '{configPath}' is not a valid JSON object.");
        }
        else
        {
            root = new JsonObject();
        }

        var exclusions = root["exclusions"] as JsonObject ?? new JsonObject();
        root["exclusions"] = exclusions;

        var added = 0;
        added += MergeStringArray(exclusions, "types", lockfile.ExcludedTypes);
        added += MergeStringArray(exclusions, "methods", lockfile.ExcludedMethods);

        await File.WriteAllTextAsync(
            configPath,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken).ConfigureAwait(false);

        return added;
    }

    private static int MergeStringArray(JsonObject parent, string key, IReadOnlyList<string> items)
    {
        var arr = parent[key] as JsonArray ?? new JsonArray();
        var existing = new HashSet<string>(
            arr.Select(n => n?.GetValue<string>() ?? string.Empty),
            StringComparer.Ordinal);
        var added = 0;
        foreach (var item in items)
        {
            if (existing.Add(item))
            {
                arr.Add(item);
                added++;
            }
        }

        if (arr.Count > 0)
            parent[key] = arr;
        return added;
    }
}
