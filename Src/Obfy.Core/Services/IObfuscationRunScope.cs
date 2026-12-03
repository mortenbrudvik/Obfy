using Obfy.Core.Pipeline;
using Obfy.Core.Services.Solution;

namespace Obfy.Core.Services;

/// <summary>
/// Container-agnostic per-run scope providing fresh per-run pipeline and closed-set instances.
/// </summary>
public interface IObfuscationRunScope : IDisposable
{
    IObfuscationPipeline Pipeline { get; }

    IClosedSetProcessor ClosedSetProcessor { get; }
}
