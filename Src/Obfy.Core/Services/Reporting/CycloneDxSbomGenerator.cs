using System.Security.Cryptography;
using System.Text.Json;
using dnlib.DotNet;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;

namespace Obfy.Core.Services.Reporting;

/// <summary>
/// Generates CycloneDX 1.5 JSON Software Bill of Materials (SBOM) documents for protected outputs,
/// including SHA-256 digests, assembly references, Obfy tool provenance, and security protection posture.
/// </summary>
public sealed class CycloneDxSbomGenerator : IReportGenerator
{
    private readonly ILogger<CycloneDxSbomGenerator> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public CycloneDxSbomGenerator(ILogger<CycloneDxSbomGenerator> logger)
    {
        _logger = logger;
    }

    public string FileExtension => ".cdx.json";

    public async Task GenerateAsync(ObfuscationReport report, string outputPath, CancellationToken cancellationToken = default)
    {
        var json = await GenerateToStringAsync(report, cancellationToken).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        await File.WriteAllTextAsync(outputPath, json, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("CycloneDX 1.5 SBOM written");
    }

    public Task<string> GenerateToStringAsync(ObfuscationReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        var targetPath = !string.IsNullOrWhiteSpace(report.FileInfo.OutputPath)
            ? report.FileInfo.OutputPath
            : report.FileInfo.InputPath;
        var componentName = string.IsNullOrWhiteSpace(targetPath)
            ? "protected-assembly"
            : Path.GetFileNameWithoutExtension(targetPath);

        var hashes = new List<object>();
        var components = new List<object>();
        string? componentVersion = null;

        if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
        {
            var bytes = File.ReadAllBytes(targetPath);
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            hashes.Add(new { alg = "SHA-256", content = sha256 });

            try
            {
                using var mod = ModuleDefMD.Load(bytes);
                componentVersion = mod.Assembly?.Version?.ToString();
                foreach (var asmRef in mod.GetAssemblyRefs())
                {
                    components.Add(new
                    {
                        type = "library",
                        name = asmRef.Name.String,
                        version = asmRef.Version?.ToString() ?? "0.0.0.0",
                        purl = $"pkg:nuget/{asmRef.Name.String}@{asmRef.Version?.ToString() ?? "0.0.0.0"}"
                    });
                }
            }
            catch
            {
                // Protected/packed binaries (e.g. NativeHost EXE) are not managed PE images; digest is still recorded.
            }
        }

        var properties = new List<object>
        {
            new { name = "obfy:level", value = report.Metadata.Level.ToString() },
            new { name = "obfy:typesRenamed", value = report.Statistics.TypesRenamed.ToString() },
            new { name = "obfy:methodsRenamed", value = report.Statistics.MethodsRenamed.ToString() },
            new { name = "obfy:stringsEncrypted", value = report.Statistics.StringsEncrypted.ToString() },
            new { name = "obfy:constantsEncrypted", value = report.Statistics.ConstantsEncrypted.ToString() },
            new { name = "obfy:controlFlowMethods", value = report.Statistics.MethodsControlFlowObfuscated.ToString() },
            new { name = "obfy:protectionsApplied", value = report.Statistics.ProtectionsApplied.ToString() },
            new { name = "obfy:reflectionRiskCount", value = report.ReflectionRisks.Count.ToString() },
            new { name = "obfy:detectedFrameworks", value = string.Join(", ", report.DetectedFrameworks.Select(f => f.Framework)) }
        };

        var sbom = new
        {
            bomFormat = "CycloneDX",
            specVersion = "1.5",
            serialNumber = $"urn:uuid:{Guid.NewGuid()}",
            version = 1,
            metadata = new
            {
                timestamp = report.Metadata.GeneratedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                tools = new[]
                {
                    new
                    {
                        vendor = "Obfy",
                        name = "Obfy",
                        version = report.Metadata.ObfyVersion
                    }
                },
                component = new
                {
                    type = "application",
                    name = componentName,
                    version = componentVersion ?? "1.0.0",
                    hashes,
                    properties
                }
            },
            components
        };

        return Task.FromResult(JsonSerializer.Serialize(sbom, JsonOptions));
    }
}
