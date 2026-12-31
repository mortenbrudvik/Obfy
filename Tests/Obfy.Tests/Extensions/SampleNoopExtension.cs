using Obfy.Core.Extensions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Pipeline;

[assembly: ObfyExtension(Id = "obfy.sample.noop")]

namespace Obfy.Tests.Extensions;

/// <summary>
/// Sample MIT extension used by loader tests and as a template for future Obfy.Pro packages.
/// Contributes a no-op pass that never changes IL.
/// </summary>
public sealed class SampleNoopExtension : IObfuscationExtension
{
    public string Id => "obfy.sample.noop";

    public string DisplayName => "Sample No-Op Extension";

    public Version MinCoreApiVersion => new(1, 0, 0);

    public IReadOnlyList<ObfuscationExtensionSettingDescriptor> Settings { get; } =
    [
        new(
            Key: "extensions.sampleNoop.enabled",
            DisplayName: "Sample no-op pass",
            Description: "Demo toggle for the open-core extension contract. Does not change output.",
            ValueKind: ObfuscationExtensionSettingKind.Boolean,
            DefaultValue: false)
    ];

    public IEnumerable<IObfuscator> CreateObfuscators(IObfuscationExtensionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        yield return new SampleNoopObfuscator();
    }
}

/// <summary>
/// No-op protection pass sitting in the priority gap between method encryption (25) and
/// control flow (30). Always reports success with zero transformations.
/// </summary>
public sealed class SampleNoopObfuscator : IObfuscator
{
    public string Name => "SampleNoop";

    /// <summary>Reserved extension-friendly slot between <see cref="ObfuscationPhase.MethodEncryption"/> and <see cref="ObfuscationPhase.ControlFlow"/>.</summary>
    public int Priority => 26;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) => true;

    public Task<ObfuscationResult> ObfuscateAsync(
        PipelineContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ObfuscationResult.Successful(new ObfuscationStatistics()));
    }
}
