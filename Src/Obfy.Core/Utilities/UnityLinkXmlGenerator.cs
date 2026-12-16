using System.Xml;
using System.Xml.Linq;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Utilities;

/// <summary>
/// Generates and merges Unity <c>link.xml</c> preservation files for injected Obfy runtime helpers
/// so Unity IL2CPP Managed Code Stripping never removes decryptors, VM dispatchers, or helpers.
/// </summary>
public static class UnityLinkXmlGenerator
{
    internal readonly record struct UnityLinkSnapshot(string AssemblyName, IReadOnlyList<string> HelperTypeFullNames);

    /// <summary>
    /// Builds a deterministic Unity <c>link.xml</c> document preserving every injected runtime helper
    /// recorded in <paramref name="context"/> using its final (post-renaming) <see cref="TypeDef.FullName"/>.
    /// </summary>
    public static string Generate(ModuleDef module, PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(context);

        var snapshot = CaptureSnapshot(module, context);
        if (snapshot is null)
            return new XDocument(new XElement("linker")).ToString();

        return MergeXml(existingXml: null, snapshot.Value.AssemblyName, snapshot.Value.HelperTypeFullNames);
    }

    /// <summary>
    /// Writes or merges <c>link.xml</c> alongside <paramref name="outputAssemblyPath"/> when
    /// <see cref="ObfySettings.RuntimeProfile"/> is <see cref="RuntimeProfile.UnityIl2Cpp"/> and at
    /// least one runtime helper type was injected. Returns the written <c>link.xml</c> path, or
    /// <see langword="null"/> when skipped.
    /// </summary>
    public static string? WriteAlongside(string outputAssemblyPath, ModuleDef module, PipelineContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputAssemblyPath);
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(context);

        if (context.Settings.RuntimeProfile != RuntimeProfile.UnityIl2Cpp || context.InjectedHelperMap.Count == 0)
            return null;

        var snapshot = CaptureSnapshot(module, context);
        if (snapshot is null)
            return null;

        return WriteSnapshotAlongside(outputAssemblyPath, snapshot.Value);
    }

    internal static UnityLinkSnapshot? CaptureSnapshot(ModuleDef module, PipelineContext context)
    {
        if (context.InjectedHelperMap.Count == 0)
            return null;

        var helperNames = CollectActiveHelperTypeNames(module, context);
        if (helperNames.Count == 0)
            return null;

        var assemblyName = ResolveAssemblyName(module);
        return new UnityLinkSnapshot(assemblyName, helperNames);
    }

    internal static string WriteSnapshotAlongside(string outputAssemblyPath, UnityLinkSnapshot snapshot)
    {
        var targetAssemblyFull = Path.GetFullPath(outputAssemblyPath);
        var outputDir = Path.GetDirectoryName(targetAssemblyFull);
        if (string.IsNullOrEmpty(outputDir))
            outputDir = ".";

        if (!Directory.Exists(outputDir))
            Directory.CreateDirectory(outputDir);

        var linkXmlPath = Path.Combine(outputDir, "link.xml");
        var existingXml = File.Exists(linkXmlPath) ? File.ReadAllText(linkXmlPath) : null;
        var mergedXml = MergeXml(existingXml, snapshot.AssemblyName, snapshot.HelperTypeFullNames);

        WriteAtomic(linkXmlPath, mergedXml);
        return linkXmlPath;
    }

    internal static string MergeXml(
        string? existingXml,
        string assemblyName,
        IReadOnlyList<string> helperTypeFullNames)
    {
        var doc = ParseOrCreateDocument(existingXml);
        var root = doc.Root!;

        var existingAssembly = root.Elements("assembly")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("fullname"), assemblyName, StringComparison.Ordinal));

        if (existingAssembly is null)
        {
            existingAssembly = new XElement("assembly", new XAttribute("fullname", assemblyName));
            root.Add(existingAssembly);
        }

        var existingTypes = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var typeElement in existingAssembly.Elements("type"))
        {
            var fullName = (string?)typeElement.Attribute("fullname");
            if (!string.IsNullOrEmpty(fullName))
                existingTypes.TryAdd(fullName, typeElement);
        }

        foreach (var helperFullName in helperTypeFullNames)
        {
            if (existingTypes.TryGetValue(helperFullName, out var existingType))
            {
                existingType.SetAttributeValue("preserve", "all");
            }
            else
            {
                var created = new XElement(
                    "type",
                    new XAttribute("fullname", helperFullName),
                    new XAttribute("preserve", "all"));
                existingAssembly.Add(created);
                existingTypes[helperFullName] = created;
            }
        }

        var sortedTypes = existingAssembly.Elements("type")
            .OrderBy(e => (string?)e.Attribute("fullname") ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        var nonTypeNodes = existingAssembly.Nodes().Where(n => n is not XElement el || el.Name.LocalName != "type").ToList();
        existingAssembly.ReplaceNodes(nonTypeNodes.Concat<object>(sortedTypes));

        var sortedAssemblies = root.Elements("assembly")
            .OrderBy(e => (string?)e.Attribute("fullname") ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        var nonAssemblyNodes = root.Nodes().Where(n => n is not XElement el || el.Name.LocalName != "assembly").ToList();
        root.ReplaceNodes(nonAssemblyNodes.Concat<object>(sortedAssemblies));

        return doc.ToString();
    }

    private static XDocument ParseOrCreateDocument(string? existingXml)
    {
        if (!string.IsNullOrWhiteSpace(existingXml))
        {
            try
            {
                var parsed = XDocument.Parse(existingXml);
                if (parsed.Root is not null && string.Equals(parsed.Root.Name.LocalName, "linker", StringComparison.Ordinal))
                    return parsed;
            }
            catch (XmlException)
            {
                // Replace malformed XML with a clean linker root.
            }
        }

        return new XDocument(new XElement("linker"));
    }

    private static List<string> CollectActiveHelperTypeNames(ModuleDef module, PipelineContext context)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in context.InjectedHelperMap.Keys)
        {
            if (BelongsToModule(module, type))
            {
                var fullName = type.FullName;
                if (!string.IsNullOrEmpty(fullName))
                    names.Add(fullName);
            }
        }

        return [.. names];
    }

    private static bool BelongsToModule(ModuleDef module, TypeDef type)
    {
        var current = type;
        while (current.DeclaringType is not null)
            current = current.DeclaringType;
        return ReferenceEquals(current.Module, module);
    }

    private static string ResolveAssemblyName(ModuleDef module)
    {
        var asmName = module.Assembly?.Name?.String;
        if (!string.IsNullOrWhiteSpace(asmName))
            return asmName;

        var modName = module.Name?.String;
        if (!string.IsNullOrWhiteSpace(modName))
            return Path.GetFileNameWithoutExtension(modName);

        return "Assembly";
    }

    private static void WriteAtomic(string destinationPath, string content)
    {
        var dir = Path.GetDirectoryName(destinationPath) ?? ".";
        var tempPath = Path.Combine(dir, $"link.xml.obfy-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, content, System.Text.Encoding.UTF8);
            if (File.Exists(destinationPath) && OperatingSystem.IsWindows())
                File.Replace(tempPath, destinationPath, destinationBackupFileName: null);
            else
                File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
