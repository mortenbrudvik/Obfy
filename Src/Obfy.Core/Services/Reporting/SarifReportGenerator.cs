using System.Text.Json;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;

namespace Obfy.Core.Services.Reporting;

/// <summary>
/// Generates SARIF 2.1.0 security &amp; reflection-risk audit reports compatible with GitHub Code
/// Scanning, Azure DevOps, and enterprise SOC 2 / ISO 27001 compliance pipelines.
/// </summary>
public sealed class SarifReportGenerator : IReportGenerator
{
    private const string SarifSchema = "https://json.schemastore.org/sarif-2.1.0.json";
    private readonly ILogger<SarifReportGenerator> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public SarifReportGenerator(ILogger<SarifReportGenerator> logger)
    {
        _logger = logger;
    }

    public string FileExtension => ".sarif";

    public async Task GenerateAsync(ObfuscationReport report, string outputPath, CancellationToken cancellationToken = default)
    {
        var json = await GenerateToStringAsync(report, cancellationToken).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        await File.WriteAllTextAsync(outputPath, json, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("SARIF 2.1.0 audit report written");
    }

    public Task<string> GenerateToStringAsync(ObfuscationReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        var rules = new List<object>
        {
            new
            {
                id = "OBFY-AUDIT-001",
                name = "ProtectionPostureSummary",
                shortDescription = new { text = "Obfy protection posture & coverage audit summary" },
                defaultConfiguration = new { level = "note" }
            },
            new
            {
                id = "OBFY-RISK-001",
                name = "ReflectionCompatibilityRisk",
                shortDescription = new { text = "Reflection, serialization, or dynamic binding risk detected during obfuscation" },
                defaultConfiguration = new { level = "warning" }
            },
            new
            {
                id = "OBFY-WARN-001",
                name = "ObfuscationPipelineWarning",
                shortDescription = new { text = "Warning or skipped item reported by the Obfy obfuscation pipeline" },
                defaultConfiguration = new { level = "warning" }
            }
        };

        var artifactUri = NormalizeArtifactUri(
            !string.IsNullOrWhiteSpace(report.FileInfo.OutputPath)
                ? report.FileInfo.OutputPath
                : report.FileInfo.InputPath);

        var results = new List<object>
        {
            new
            {
                ruleId = "OBFY-AUDIT-001",
                level = "note",
                message = new
                {
                    text = $"Obfy v{report.Metadata.ObfyVersion} ({report.Metadata.Level}) protected '{Path.GetFileName(artifactUri)}': " +
                           $"{report.Statistics.TypesRenamed} types, {report.Statistics.MethodsRenamed} methods, " +
                           $"{report.Statistics.StringsEncrypted} strings, {report.Statistics.ConstantsEncrypted} constants, " +
                           $"{report.Statistics.MethodsControlFlowObfuscated} CFG methods, {report.Statistics.ProtectionsApplied} protections applied."
                },
                locations = new[]
                {
                    new
                    {
                        physicalLocation = new
                        {
                            artifactLocation = new { uri = artifactUri }
                        }
                    }
                },
                properties = new
                {
                    level = report.Metadata.Level.ToString(),
                    typesRenamed = report.Statistics.TypesRenamed,
                    methodsRenamed = report.Statistics.MethodsRenamed,
                    stringsEncrypted = report.Statistics.StringsEncrypted,
                    constantsEncrypted = report.Statistics.ConstantsEncrypted,
                    controlFlowMethods = report.Statistics.MethodsControlFlowObfuscated,
                    protectionsApplied = report.Statistics.ProtectionsApplied,
                    detectedFrameworks = report.DetectedFrameworks.Select(f => f.Framework).ToArray()
                }
            }
        };

        foreach (var risk in report.ReflectionRisks)
        {
            var level = risk.Severity switch
            {
                ReflectionRiskSeverity.High => "error",
                ReflectionRiskSeverity.Medium => "warning",
                _ => "note"
            };
            results.Add(new
            {
                ruleId = "OBFY-RISK-001",
                level,
                message = new
                {
                    text = $"[{risk.Category}] {risk.Message}" +
                           (string.IsNullOrWhiteSpace(risk.SuggestedExclusionPattern)
                               ? string.Empty
                               : $" Suggested exclusion: {risk.SuggestedExclusionPattern}")
                },
                locations = new[]
                {
                    new
                    {
                        physicalLocation = new
                        {
                            artifactLocation = new { uri = artifactUri }
                        },
                        logicalLocations = new[]
                        {
                            new
                            {
                                fullyQualifiedName = !string.IsNullOrWhiteSpace(risk.Location)
                                    ? risk.Location
                                    : risk.TargetSymbol ?? artifactUri
                            }
                        }
                    }
                }
            });
        }

        foreach (var warning in report.Warnings)
        {
            var level = warning.Severity == WarningSeverity.Important ? "error" :
                        warning.Severity == WarningSeverity.Warning ? "warning" : "note";
            results.Add(new
            {
                ruleId = "OBFY-WARN-001",
                level,
                message = new { text = $"[{warning.Category}] {warning.Message}" },
                locations = new[]
                {
                    new
                    {
                        physicalLocation = new
                        {
                            artifactLocation = new { uri = artifactUri }
                        }
                    }
                }
            });
        }

        var sarif = new Dictionary<string, object>
        {
            ["$schema"] = SarifSchema,
            ["version"] = "2.1.0",
            ["runs"] = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = "Obfy",
                            version = report.Metadata.ObfyVersion,
                            informationUri = "https://github.com/mortenbrudvik/Obfy",
                            rules
                        }
                    },
                    invocations = new[]
                    {
                        new
                        {
                            executionSuccessful = true,
                            endTimeUtc = report.Metadata.GeneratedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
                        }
                    },
                    results
                }
            }
        };

        return Task.FromResult(JsonSerializer.Serialize(sarif, JsonOptions));
    }

    private static string NormalizeArtifactUri(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "assembly.dll";
        return Path.GetFileName(path).Replace('\\', '/');
    }
}
