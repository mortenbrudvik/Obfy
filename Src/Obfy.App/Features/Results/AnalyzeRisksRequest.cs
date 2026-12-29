using Mediator;
using Obfy.App.Sessions;
using Obfy.Core.Models;
using Obfy.Core.Services;

namespace Obfy.App.Features.Results;

/// <summary>
/// Runs pre-flight framework auto-detection and reflection compatibility risk analysis (<c>results.analyzeRisks</c>)
/// across all currently included input assemblies using the active protection settings.
/// </summary>
public record AnalyzeRisksRequest : IRequest<AnalyzeRisksResponse>;

public sealed record AnalyzeRisksResponse(
    IReadOnlyList<AssemblyRiskReportDto> Assemblies,
    int TotalFrameworks,
    int HighCount,
    int MediumCount,
    int InfoCount);

public sealed record AssemblyRiskReportDto(
    string Name,
    string Path,
    int TotalTypes,
    int TotalMethods,
    IReadOnlyList<DetectedFrameworkDto> DetectedFrameworks,
    IReadOnlyList<ReflectionRiskDto> Risks,
    string? Error = null);

public sealed record DetectedFrameworkDto(
    string Framework,
    int PreservedTypes,
    int PreservedMembers,
    IReadOnlyList<string> Reasons);

public sealed record ReflectionRiskDto(
    string Severity,
    string Category,
    string Location,
    string Pattern,
    string? TargetSymbol,
    string Message,
    string? SuggestedExclusionKind,
    string? SuggestedExclusionPattern);

public sealed class AnalyzeRisksRequestHandler(
    InputSession inputs,
    ProtectionSession protection,
    IReflectionRiskAnalyzer analyzer) : IRequestHandler<AnalyzeRisksRequest, AnalyzeRisksResponse>
{
    public async ValueTask<AnalyzeRisksResponse> Handle(AnalyzeRisksRequest request, CancellationToken cancellationToken)
    {
        var assemblies = inputs.IncludedInputs()
            .Where(static file => file.IsAssembly)
            .ToList();

        if (assemblies.Count == 0)
            return new AnalyzeRisksResponse([], 0, 0, 0, 0);

        var settings = protection.ToObfySettings();
        var reports = new List<AssemblyRiskReportDto>(assemblies.Count);
        var totalFrameworks = 0;
        var high = 0;
        var medium = 0;
        var info = 0;

        foreach (var file in assemblies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file.Path);
            try
            {
                var analyzed = await analyzer.AnalyzeFileAsync(file.Path, settings, cancellationToken).ConfigureAwait(false);
                var frameworks = analyzed.DetectedFrameworks
                    .Select(static f => new DetectedFrameworkDto(f.Framework, f.PreservedTypes, f.PreservedMembers, f.Reasons))
                    .ToList();
                var risks = analyzed.Risks
                    .Select(static r => new ReflectionRiskDto(
                        r.Severity.ToString(),
                        r.Category,
                        r.Location,
                        r.Pattern,
                        r.TargetSymbol,
                        r.Message,
                        r.SuggestedExclusionKind,
                        r.SuggestedExclusionPattern))
                    .ToList();

                totalFrameworks += frameworks.Count;
                high += analyzed.Risks.Count(static r => r.Severity == ReflectionRiskSeverity.High);
                medium += analyzed.Risks.Count(static r => r.Severity == ReflectionRiskSeverity.Medium);
                info += analyzed.Risks.Count(static r => r.Severity == ReflectionRiskSeverity.Info);

                reports.Add(new AssemblyRiskReportDto(
                    name,
                    file.Path,
                    analyzed.TotalTypes,
                    analyzed.TotalMethods,
                    frameworks,
                    risks));
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException)
            {
                reports.Add(new AssemblyRiskReportDto(name, file.Path, 0, 0, [], [], ex.Message));
            }
        }

        return new AnalyzeRisksResponse(reports, totalFrameworks, high, medium, info);
    }
}
