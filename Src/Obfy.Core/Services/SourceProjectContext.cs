using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Services.Solution;

namespace Obfy.Core.Services;

/// <summary>
/// Compilation options, preprocessor symbols, and metadata references discovered from the nearest
/// <c>.csproj</c> (without invoking MSBuild).
/// </summary>
internal sealed class SourceProjectContext
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly Regex NetModernTfmRegex = new(
        @"^net(?<major>\d+)\.(?<minor>\d+)(?:-(?<platform>[a-zA-Z]+)(?:[\d\.]*)?)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NetCoreAppTfmRegex = new(
        @"^netcoreapp(?<major>\d+)\.(?<minor>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NetStandardTfmRegex = new(
        @"^netstandard(?<major>\d+)\.(?<minor>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NetFrameworkTfmRegex = new(
        @"^net(?<digits>\d{2,3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TfmEqualsConditionRegex = new(
        @"['""]?\$\(TargetFramework\)['""]?\s*==\s*['""]([^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TfmNotEqualsConditionRegex = new(
        @"['""]?\$\(TargetFramework\)['""]?\s*!=\s*['""]([^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly (int Major, int Minor)[] NetCoreAppVersions =
    [
        (1, 0), (1, 1), (2, 0), (2, 1), (2, 2), (3, 0), (3, 1)
    ];

    private static readonly (int Major, int Minor)[] NetStandardVersions =
    [
        (1, 0), (1, 1), (1, 2), (1, 3), (1, 4), (1, 5), (1, 6), (2, 0), (2, 1)
    ];

    private static readonly (int Code, string Suffix)[] NetFrameworkVersions =
    [
        (200, "20"), (350, "35"), (400, "40"), (450, "45"), (451, "451"), (452, "452"),
        (460, "46"), (461, "461"), (462, "462"), (470, "47"), (471, "471"), (472, "472"),
        (480, "48"), (481, "481")
    ];

    private SourceProjectContext(
        string projectPath,
        string projectDirectory,
        string assemblyName,
        OutputKind outputKind,
        CSharpParseOptions parseOptions,
        NullableContextOptions nullableContextOptions,
        bool allowUnsafeBlocks,
        ImmutableArray<MetadataReference> metadataReferences)
    {
        ProjectPath = projectPath;
        ProjectDirectory = projectDirectory;
        AssemblyName = assemblyName;
        OutputKind = outputKind;
        ParseOptions = parseOptions;
        NullableContextOptions = nullableContextOptions;
        AllowUnsafeBlocks = allowUnsafeBlocks;
        MetadataReferences = metadataReferences;
    }

    public string ProjectPath { get; }
    public string ProjectDirectory { get; }
    public string AssemblyName { get; }
    public OutputKind OutputKind { get; }
    public CSharpParseOptions ParseOptions { get; }
    public NullableContextOptions NullableContextOptions { get; }
    public bool AllowUnsafeBlocks { get; }
    public ImmutableArray<MetadataReference> MetadataReferences { get; }

    /// <summary>
    /// Discovers and parses the nearest <c>.csproj</c> for <paramref name="inputPath"/>, returning
    /// <see langword="null"/> when no project file exists or it cannot be parsed.
    /// </summary>
    public static SourceProjectContext? TryLoad(
        string inputPath,
        IReadOnlyList<(string SimpleName, MetadataReference Reference)> baseReferences)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            return null;

        var projectPath = FindNearestProjectFile(inputPath);
        if (projectPath is null)
            return null;

        XDocument document;
        try
        {
            document = XDocument.Load(projectPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException)
        {
            return null;
        }

        var root = document.Root;
        if (root is null)
            return null;

        var projectDir = Path.GetDirectoryName(projectPath)!;
        var assemblyName = Path.GetFileNameWithoutExtension(projectPath);
        var outputKind = OutputKind.DynamicallyLinkedLibrary;
        var languageVersion = LanguageVersion.Default;
        var nullable = NullableContextOptions.Disable;
        var allowUnsafe = false;
        string? targetFramework = null;
        string? targetFrameworks = null;

        // Pass 1: resolve TargetFramework / TargetFrameworks before applying conditional properties so
        // TFM-conditioned PropertyGroups can be matched against primaryTfm regardless of document order.
        foreach (var propertyGroup in DescendantsByLocalName(root, "PropertyGroup"))
        {
            var groupCondition = GetAttributeValue(propertyGroup, "Condition");
            if (IsDebugOnlyCondition(groupCondition))
                continue;

            foreach (var prop in propertyGroup.Elements())
            {
                var propCondition = GetAttributeValue(prop, "Condition");
                if (IsDebugOnlyCondition(propCondition))
                    continue;

                var name = prop.Name.LocalName;
                var value = prop.Value.Trim();
                if (string.IsNullOrWhiteSpace(value) || ContainsMsBuildMacro(value))
                    continue;

                if (name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                {
                    targetFramework = value;
                    targetFrameworks = null;
                }
                else if (name.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                {
                    targetFrameworks = value;
                    targetFramework = null;
                }
            }
        }

        var frameworks = ParseTargetFrameworks(targetFramework, targetFrameworks);
        var primaryTfm = frameworks.Count > 0 ? frameworks[0] : null;
        var explicitDefines = new List<string>();
        var defineSeen = new HashSet<string>(StringComparer.Ordinal);

        // Pass 2: apply project compilation settings & DefineConstants, skipping Debug-only and
        // non-matching TFM-conditioned PropertyGroups / elements.
        foreach (var propertyGroup in DescendantsByLocalName(root, "PropertyGroup"))
        {
            var groupCondition = GetAttributeValue(propertyGroup, "Condition");
            if (IsDebugOnlyCondition(groupCondition) || IsConditionMismatchedForTfm(groupCondition, primaryTfm))
                continue;

            foreach (var prop in propertyGroup.Elements())
            {
                var propCondition = GetAttributeValue(prop, "Condition");
                if (IsDebugOnlyCondition(propCondition) || IsConditionMismatchedForTfm(propCondition, primaryTfm))
                    continue;

                var name = prop.Name.LocalName;
                var value = prop.Value.Trim();

                if (name.Equals("AssemblyName", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(value) &&
                    !ContainsMsBuildMacro(value))
                {
                    assemblyName = value;
                }
                else if (name.Equals("OutputType", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(value) &&
                         !ContainsMsBuildMacro(value))
                {
                    outputKind = ParseOutputKind(value);
                }
                else if (name.Equals("LangVersion", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(value) &&
                         !ContainsMsBuildMacro(value))
                {
                    languageVersion = ParseLanguageVersion(value);
                }
                else if (name.Equals("Nullable", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(value) &&
                         !ContainsMsBuildMacro(value))
                {
                    nullable = ParseNullableContextOptions(value);
                }
                else if (name.Equals("AllowUnsafeBlocks", StringComparison.OrdinalIgnoreCase) &&
                         !ContainsMsBuildMacro(value) &&
                         (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                          value.Equals("false", StringComparison.OrdinalIgnoreCase)))
                {
                    allowUnsafe = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                }
                else if (name.Equals("DefineConstants", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyDefineConstants(value, propCondition ?? groupCondition, primaryTfm, explicitDefines, defineSeen);
                }
            }
        }

        if (!string.IsNullOrEmpty(primaryTfm))
        {
            foreach (var symbol in GetImplicitFrameworkDefines(primaryTfm))
            {
                if (defineSeen.Add(symbol))
                    explicitDefines.Add(symbol);
            }
        }

        var parseOptions = new CSharpParseOptions(
            languageVersion: languageVersion,
            preprocessorSymbols: explicitDefines);

        var references = DiscoverMetadataReferences(
            root, projectPath, projectDir, assemblyName, frameworks, baseReferences);

        return new SourceProjectContext(
            projectPath,
            projectDir,
            assemblyName,
            outputKind,
            parseOptions,
            nullable,
            allowUnsafe,
            references);
    }

    internal static string? FindNearestProjectFile(string inputPath)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(inputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string? startDir;
        if (File.Exists(fullPath))
            startDir = Path.GetDirectoryName(fullPath);
        else if (Directory.Exists(fullPath))
            startDir = fullPath;
        else
            return null;

        if (string.IsNullOrEmpty(startDir))
            return null;

        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var current = Path.TrimEndingDirectorySeparator(startDir);

        while (!string.IsNullOrEmpty(current))
        {
            if (string.Equals(current, tempRoot, PathComparison))
                break;

            try
            {
                var projects = Directory.GetFiles(current, "*.csproj", SearchOption.TopDirectoryOnly);
                if (projects.Length > 0)
                {
                    Array.Sort(projects, StringComparer.OrdinalIgnoreCase);
                    var dirName = Path.GetFileName(current);
                    return projects.FirstOrDefault(p =>
                        string.Equals(Path.GetFileNameWithoutExtension(p), dirName, StringComparison.OrdinalIgnoreCase))
                        ?? projects[0];
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            if (HasSolutionOrRepoRootMarker(current))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
                break;

            var trimmedParent = Path.TrimEndingDirectorySeparator(parent);
            if (string.Equals(trimmedParent, current, PathComparison))
                break;

            current = trimmedParent;
        }

        return null;
    }

    private static bool HasSolutionOrRepoRootMarker(string directory)
    {
        try
        {
            if (Directory.Exists(Path.Combine(directory, ".git")) ||
                File.Exists(Path.Combine(directory, ".git")))
            {
                return true;
            }

            return Directory.EnumerateFiles(directory, "*.sln", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(directory, "*.slnx", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void ApplyDefineConstants(
        string rawValue,
        string? condition,
        string? primaryTfm,
        List<string> defines,
        HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(rawValue) ||
            IsDebugOnlyCondition(condition) ||
            IsConditionMismatchedForTfm(condition, primaryTfm))
        {
            return;
        }

        var appendsExisting = rawValue.Contains("$(DefineConstants)", StringComparison.OrdinalIgnoreCase);
        if (!appendsExisting)
        {
            defines.Clear();
            seen.Clear();
        }

        foreach (var rawToken in rawValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ContainsMsBuildMacro(rawToken) || rawToken.IndexOfAny(['$', '(', ')']) >= 0)
                continue;

            if (!SyntaxFacts.IsValidIdentifier(rawToken))
                continue;

            if (seen.Add(rawToken))
                defines.Add(rawToken);
        }
    }

    private static bool IsDebugOnlyCondition(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition))
            return false;

        return condition.Contains("Debug", StringComparison.OrdinalIgnoreCase)
            && !condition.Contains("Release", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsConditionMismatchedForTfm(string? condition, string? primaryTfm)
    {
        if (string.IsNullOrWhiteSpace(condition) || string.IsNullOrWhiteSpace(primaryTfm))
            return false;

        var eqMatches = TfmEqualsConditionRegex.Matches(condition);
        var neMatches = TfmNotEqualsConditionRegex.Matches(condition);
        if (eqMatches.Count == 0 && neMatches.Count == 0)
            return false;

        var hasOr = condition.Contains(" Or ", StringComparison.OrdinalIgnoreCase)
            || condition.Contains("||", StringComparison.Ordinal);

        if (eqMatches.Count > 0)
        {
            var anyMatchesPrimary = false;
            var allMatchPrimary = true;
            foreach (Match match in eqMatches)
            {
                var rhs = match.Groups[1].Value.Trim();
                if (ContainsMsBuildMacro(rhs))
                {
                    allMatchPrimary = false;
                    continue;
                }

                if (string.Equals(rhs, primaryTfm, StringComparison.OrdinalIgnoreCase))
                    anyMatchesPrimary = true;
                else
                    allMatchPrimary = false;
            }

            if (hasOr ? !anyMatchesPrimary : !allMatchPrimary)
                return true;
        }

        if (neMatches.Count > 0 && !hasOr)
        {
            foreach (Match match in neMatches)
            {
                var rhs = match.Groups[1].Value.Trim();
                if (!ContainsMsBuildMacro(rhs) &&
                    string.Equals(rhs, primaryTfm, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> GetImplicitFrameworkDefines(string tfm)
    {
        if (string.IsNullOrWhiteSpace(tfm) || ContainsMsBuildMacro(tfm))
            return [];

        var trimmed = tfm.Trim();
        var result = new List<string>();

        var modernMatch = NetModernTfmRegex.Match(trimmed);
        if (modernMatch.Success &&
            int.TryParse(modernMatch.Groups["major"].Value, out var major) &&
            int.TryParse(modernMatch.Groups["minor"].Value, out var minor) &&
            major >= 5)
        {
            result.Add("NET");
            result.Add("NETCOREAPP");
            result.Add($"NET{major}_{minor}");

            foreach (var (vMajor, vMinor) in NetCoreAppVersions)
                result.Add($"NETCOREAPP{vMajor}_{vMinor}_OR_GREATER");

            for (var v = 5; v <= major; v++)
                result.Add($"NET{v}_0_OR_GREATER");

            if (minor > 0)
                result.Add($"NET{major}_{minor}_OR_GREATER");

            var platform = modernMatch.Groups["platform"].Value;
            if (!string.IsNullOrEmpty(platform))
                result.Add(platform.ToUpperInvariant());

            return result;
        }

        var coreMatch = NetCoreAppTfmRegex.Match(trimmed);
        if (coreMatch.Success &&
            int.TryParse(coreMatch.Groups["major"].Value, out var coreMajor) &&
            int.TryParse(coreMatch.Groups["minor"].Value, out var coreMinor))
        {
            result.Add("NETCOREAPP");
            result.Add($"NETCOREAPP{coreMajor}_{coreMinor}");
            foreach (var (vMajor, vMinor) in NetCoreAppVersions)
            {
                if (vMajor < coreMajor || (vMajor == coreMajor && vMinor <= coreMinor))
                    result.Add($"NETCOREAPP{vMajor}_{vMinor}_OR_GREATER");
            }
            return result;
        }

        var stdMatch = NetStandardTfmRegex.Match(trimmed);
        if (stdMatch.Success &&
            int.TryParse(stdMatch.Groups["major"].Value, out var stdMajor) &&
            int.TryParse(stdMatch.Groups["minor"].Value, out var stdMinor))
        {
            result.Add("NETSTANDARD");
            result.Add($"NETSTANDARD{stdMajor}_{stdMinor}");
            foreach (var (vMajor, vMinor) in NetStandardVersions)
            {
                if (vMajor < stdMajor || (vMajor == stdMajor && vMinor <= stdMinor))
                    result.Add($"NETSTANDARD{vMajor}_{vMinor}_OR_GREATER");
            }
            return result;
        }

        var fxMatch = NetFrameworkTfmRegex.Match(trimmed);
        if (fxMatch.Success)
        {
            var digits = fxMatch.Groups["digits"].Value;
            var code = ParseNetFrameworkCode(digits);
            if (code > 0)
            {
                result.Add("NETFRAMEWORK");
                result.Add($"NET{digits}");
                foreach (var (vCode, suffix) in NetFrameworkVersions)
                {
                    if (vCode <= code)
                        result.Add($"NET{suffix}_OR_GREATER");
                }
            }
        }

        return result;
    }

    private static int ParseNetFrameworkCode(string digits)
    {
        if (!int.TryParse(digits, out var raw))
            return 0;

        // "48" -> 480, "461" -> 461
        return digits.Length == 2 ? raw * 10 : raw;
    }

    internal static LanguageVersion ParseLanguageVersion(string value)
    {
        var trimmed = value.Trim();
        if (LanguageVersionFacts.TryParse(trimmed, out var parsed))
            return parsed;

        return trimmed.ToLowerInvariant() switch
        {
            "latest" => LanguageVersion.Latest,
            "latestmajor" => LanguageVersion.LatestMajor,
            "preview" => LanguageVersion.Preview,
            "default" => LanguageVersion.Default,
            "7.3" => LanguageVersion.CSharp7_3,
            "8" or "8.0" => LanguageVersion.CSharp8,
            "9" or "9.0" => LanguageVersion.CSharp9,
            "10" or "10.0" => LanguageVersion.CSharp10,
            "11" or "11.0" => LanguageVersion.CSharp11,
            "12" or "12.0" => LanguageVersion.CSharp12,
            "13" or "13.0" => LanguageVersion.CSharp13,
            "14" or "14.0" => LanguageVersion.CSharp14,
            "15" or "15.0" => LanguageVersion.CSharp15,
            _ => LanguageVersion.Default
        };
    }

    private static NullableContextOptions ParseNullableContextOptions(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "enable" => NullableContextOptions.Enable,
            "warnings" => NullableContextOptions.Warnings,
            "annotations" => NullableContextOptions.Annotations,
            _ => NullableContextOptions.Disable
        };

    private static OutputKind ParseOutputKind(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "exe" => OutputKind.ConsoleApplication,
            "winexe" => OutputKind.WindowsApplication,
            _ => OutputKind.DynamicallyLinkedLibrary
        };

    private static IReadOnlyList<string> ParseTargetFrameworks(string? single, string? multi)
    {
        if (!string.IsNullOrWhiteSpace(multi))
        {
            return multi
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => !ContainsMsBuildMacro(t))
                .ToArray();
        }

        if (!string.IsNullOrWhiteSpace(single) && !ContainsMsBuildMacro(single))
            return [single.Trim()];

        return [];
    }

    private static ImmutableArray<MetadataReference> DiscoverMetadataReferences(
        XElement root,
        string projectPath,
        string projectDir,
        string selfAssemblyName,
        IReadOnlyList<string> frameworks,
        IReadOnlyList<(string SimpleName, MetadataReference Reference)> baseReferences)
    {
        var collector = new ReferenceCollector(selfAssemblyName);

        // 1. Explicit <Reference HintPath="..."> entries.
        CollectHintPathReferences(root, projectDir, collector);

        // 2. <ProjectReference> build outputs (with transitive recursion).
        var visitedProjects = new HashSet<string>(PathComparer) { Path.GetFullPath(projectPath) };
        CollectProjectReferences(root, projectDir, frameworks, visitedProjects, collector);

        // 3. obj/project.assets.json compile-time NuGet assemblies.
        CollectAssetsReferences(projectDir, frameworks, collector);

        // 4. Project's own bin/ folder (preferring Release then Debug, matching TFM).
        CollectBinReferences(projectDir, frameworks, collector);

        // 5. Append non-conflicting TRUSTED_PLATFORM_ASSEMBLIES.
        collector.AppendBaseReferences(baseReferences);

        return collector.Build();
    }

    private static void CollectHintPathReferences(
        XElement root,
        string projectDir,
        ReferenceCollector collector)
    {
        foreach (var reference in DescendantsByLocalName(root, "Reference"))
        {
            var hintPath = reference.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("HintPath", StringComparison.OrdinalIgnoreCase))
                ?.Value.Trim();

            if (!string.IsNullOrWhiteSpace(hintPath))
            {
                TryAddHintPathCandidates(projectDir, hintPath, collector);
                continue;
            }

            var include = GetAttributeValue(reference, "Include")?.Trim();
            if (!string.IsNullOrWhiteSpace(include) &&
                include.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !ContainsMsBuildMacro(include))
            {
                collector.TryAddFile(Path.Combine(projectDir, NormalizeSeparators(include)));
            }
        }
    }

    private static void TryAddHintPathCandidates(
        string projectDir,
        string hintPath,
        ReferenceCollector collector)
    {
        if (!ContainsMsBuildMacro(hintPath))
        {
            collector.TryAddFile(Path.Combine(projectDir, NormalizeSeparators(hintPath)));
            return;
        }

        if (hintPath.Contains("$(Configuration)", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                var expanded = hintPath.Replace("$(Configuration)", cfg, StringComparison.OrdinalIgnoreCase);
                if (!ContainsMsBuildMacro(expanded))
                    collector.TryAddFile(Path.Combine(projectDir, NormalizeSeparators(expanded)));
            }
        }
    }

    private static void CollectProjectReferences(
        XElement root,
        string projectDir,
        IReadOnlyList<string> hostFrameworks,
        HashSet<string> visitedProjects,
        ReferenceCollector collector)
    {
        foreach (var projRef in DescendantsByLocalName(root, "ProjectReference"))
        {
            var include = GetAttributeValue(projRef, "Include")?.Trim();
            if (string.IsNullOrWhiteSpace(include) || ContainsMsBuildMacro(include))
                continue;

            string refProjectPath;
            try
            {
                refProjectPath = Path.GetFullPath(Path.Combine(projectDir, NormalizeSeparators(include)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!File.Exists(refProjectPath) || !visitedProjects.Add(refProjectPath))
                continue;

            ProjectFileInfo info;
            try
            {
                info = ProjectFileReader.Read(refProjectPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException)
            {
                continue;
            }

            var refDir = Path.GetDirectoryName(refProjectPath)!;
            var tfmsToProbe = hostFrameworks
                .Concat(info.TargetFrameworks)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var dllPath in AssemblyOutputLocator.FindAll(refDir, info.AssemblyName, tfmsToProbe))
                collector.TryAddFile(dllPath);

            try
            {
                var refDoc = XDocument.Load(refProjectPath);
                if (refDoc.Root is not null)
                {
                    CollectHintPathReferences(refDoc.Root, refDir, collector);
                    CollectAssetsReferences(refDir, tfmsToProbe, collector);
                    CollectProjectReferences(refDoc.Root, refDir, tfmsToProbe, visitedProjects, collector);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
            {
                // Ignore malformed transitive project XML.
            }
        }
    }

    private static void CollectAssetsReferences(
        string projectDir,
        IReadOnlyList<string> frameworks,
        ReferenceCollector collector)
    {
        var assetsPath = Path.Combine(projectDir, "obj", "project.assets.json");
        if (!File.Exists(assetsPath))
            return;

        try
        {
            using var stream = File.OpenRead(assetsPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            var packageFolders = ReadPackageFolders(root);
            if (!root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
                return;
            if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                return;

            var targetElement = SelectAssetsTarget(targets, frameworks);
            if (targetElement is not { ValueKind: JsonValueKind.Object } targetObj)
                return;

            foreach (var entry in targetObj.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object)
                    continue;

                if (!entry.Value.TryGetProperty("compile", out var compileObj) ||
                    compileObj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!libraries.TryGetProperty(entry.Name, out var libObj) ||
                    libObj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var libType = libObj.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                var libPath = libObj.TryGetProperty("path", out var pathProp) ? pathProp.GetString() : null;

                foreach (var compileAsset in compileObj.EnumerateObject())
                {
                    var relPath = compileAsset.Name;
                    if (!relPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(relPath).Equals("_._", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (string.Equals(libType, "package", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(libPath))
                    {
                        var normLib = NormalizeSeparators(libPath);
                        var normAsset = NormalizeSeparators(relPath);
                        foreach (var folder in packageFolders)
                        {
                            var full = Path.Combine(folder, normLib, normAsset);
                            if (File.Exists(full))
                            {
                                collector.TryAddFile(full);
                                break;
                            }
                        }
                    }
                    else if (string.Equals(libType, "project", StringComparison.OrdinalIgnoreCase))
                    {
                        var candidate = Path.Combine(projectDir, NormalizeSeparators(relPath));
                        if (File.Exists(candidate))
                            collector.TryAddFile(candidate);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Ignore unreadable or malformed project.assets.json gracefully.
        }
    }

    private static List<string> ReadPackageFolders(JsonElement root)
    {
        var folders = new List<string>();
        if (root.TryGetProperty("packageFolders", out var foldersObj) && foldersObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in foldersObj.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(prop.Name) && Directory.Exists(prop.Name))
                    folders.Add(prop.Name);
            }
        }

        if (folders.Count == 0)
        {
            var envNuget = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            var fallback = !string.IsNullOrWhiteSpace(envNuget)
                ? envNuget
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            if (Directory.Exists(fallback))
                folders.Add(fallback);
        }

        return folders;
    }

    private static JsonElement? SelectAssetsTarget(JsonElement targets, IReadOnlyList<string> frameworks)
    {
        foreach (var tfm in frameworks)
        {
            var candidates = GetAssetsTargetCandidates(tfm);

            foreach (var candidate in candidates)
            {
                foreach (var target in targets.EnumerateObject())
                {
                    if (string.Equals(target.Name, candidate, StringComparison.OrdinalIgnoreCase))
                        return target.Value;
                }
            }

            foreach (var candidate in candidates)
            {
                var prefix = candidate + "/";
                foreach (var target in targets.EnumerateObject())
                {
                    if (target.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        return target.Value;
                }
            }
        }

        foreach (var target in targets.EnumerateObject())
            return target.Value;

        return null;
    }

    private static IReadOnlyList<string> GetAssetsTargetCandidates(string tfm)
    {
        var trimmed = tfm.Trim();
        var fullName = TryToFullNuGetTargetName(trimmed);
        if (fullName is null || string.Equals(fullName, trimmed, StringComparison.OrdinalIgnoreCase))
            return [trimmed];

        return [trimmed, fullName];
    }

    private static string? TryToFullNuGetTargetName(string tfm)
    {
        var coreMatch = NetCoreAppTfmRegex.Match(tfm);
        if (coreMatch.Success)
            return $".NETCoreApp,Version=v{coreMatch.Groups["major"].Value}.{coreMatch.Groups["minor"].Value}";

        var stdMatch = NetStandardTfmRegex.Match(tfm);
        if (stdMatch.Success)
            return $".NETStandard,Version=v{stdMatch.Groups["major"].Value}.{stdMatch.Groups["minor"].Value}";

        var fxMatch = NetFrameworkTfmRegex.Match(tfm);
        if (fxMatch.Success)
        {
            var digits = fxMatch.Groups["digits"].Value;
            return digits.Length switch
            {
                2 => $".NETFramework,Version=v{digits[0]}.{digits[1]}",
                3 => $".NETFramework,Version=v{digits[0]}.{digits[1]}.{digits[2]}",
                _ => null
            };
        }

        return null;
    }

    private static void CollectBinReferences(
        string projectDir,
        IReadOnlyList<string> frameworks,
        ReferenceCollector collector)
    {
        var candidates = new List<string>();
        foreach (var tfm in frameworks)
        {
            candidates.Add(Path.Combine(projectDir, "bin", "Release", tfm));
            candidates.Add(Path.Combine(projectDir, "bin", "Debug", tfm));
        }

        candidates.Add(Path.Combine(projectDir, "bin", "Release"));
        candidates.Add(Path.Combine(projectDir, "bin", "Debug"));

        foreach (var dir in candidates)
        {
            if (!Directory.Exists(dir))
                continue;

            string[] dlls;
            try
            {
                dlls = Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (dlls.Length == 0)
                continue;

            Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);
            foreach (var dll in dlls)
                collector.TryAddFile(dll);

            // Use only the highest-priority configuration directory that has build outputs.
            break;
        }
    }

    private static string NormalizeSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static bool ContainsMsBuildMacro(string value) =>
        value.Contains("$(", StringComparison.Ordinal);

    private static string? GetAttributeValue(XElement element, string localName) =>
        element.Attributes()
            .FirstOrDefault(a => a.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            ?.Value;

    private static IEnumerable<XElement> DescendantsByLocalName(XElement root, string localName) =>
        root.Descendants().Where(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private sealed class ReferenceCollector
    {
        private readonly string _selfAssemblyName;
        private readonly HashSet<string> _seenPaths = new(PathComparer);
        private readonly HashSet<string> _seenSimpleNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly ImmutableArray<MetadataReference>.Builder _builder = ImmutableArray.CreateBuilder<MetadataReference>();

        public ReferenceCollector(string selfAssemblyName)
        {
            _selfAssemblyName = selfAssemblyName;
            if (!string.IsNullOrWhiteSpace(selfAssemblyName))
                _seenSimpleNames.Add(selfAssemblyName);
        }

        public void TryAddFile(string candidatePath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) || ContainsMsBuildMacro(candidatePath))
                return;

            string full;
            try
            {
                full = Path.GetFullPath(candidatePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return;
            }

            if (!File.Exists(full) ||
                !full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                full.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase) ||
                !_seenPaths.Add(full))
            {
                return;
            }

            string? simpleName;
            try
            {
                using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var peReader = new PEReader(stream);
                if (!peReader.HasMetadata)
                    return;

                var reader = peReader.GetMetadataReader();
                simpleName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(simpleName) ||
                string.Equals(simpleName, _selfAssemblyName, StringComparison.OrdinalIgnoreCase) ||
                !_seenSimpleNames.Add(simpleName))
            {
                return;
            }

            _builder.Add(MetadataReference.CreateFromFile(full));
        }

        public void AppendBaseReferences(IReadOnlyList<(string SimpleName, MetadataReference Reference)> baseReferences)
        {
            foreach (var (simpleName, reference) in baseReferences)
            {
                if (_seenSimpleNames.Add(simpleName))
                    _builder.Add(reference);
            }
        }

        public ImmutableArray<MetadataReference> Build() => _builder.ToImmutable();
    }
}
