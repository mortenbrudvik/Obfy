using Obfy.Core.Models;
using Obfy.Core.Obfuscators;

namespace Obfy.Core.Pipeline;

/// <summary>
/// Orchestrates the execution of multiple obfuscators in sequence.
/// </summary>
public interface IObfuscationPipeline
{
    /// <summary>
    /// Gets the list of registered obfuscators, ordered by priority.
    /// </summary>
    IReadOnlyList<IObfuscator> Obfuscators { get; }

    /// <summary>
    /// Executes all enabled obfuscators against the target.
    /// </summary>
    /// <param name="context">The pipeline context containing the target.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The aggregated result of all obfuscation operations.</returns>
    Task<ObfuscationResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes enabled obfuscators whose <see cref="IObfuscator.Priority"/> falls within
    /// [<paramref name="minPriorityInclusive"/>, <paramref name="maxPriorityExclusive"/>).
    /// Used by multi-module coordinators to run pre-rename, closed-set rename, and post-rename
    /// phases across all modules in lockstep.
    /// </summary>
    /// <param name="context">The pipeline context containing the target.</param>
    /// <param name="minPriorityInclusive">Inclusive lower priority bound.</param>
    /// <param name="maxPriorityExclusive">Exclusive upper priority bound.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The result of executing the selected phase range.</returns>
    Task<ObfuscationResult> ExecutePhaseRangeAsync(
        PipelineContext context,
        int minPriorityInclusive,
        int maxPriorityExclusive,
        CancellationToken cancellationToken = default);
}
