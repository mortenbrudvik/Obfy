using Autofac;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;

namespace Obfy.Core.DependencyInjection;

/// <summary>
/// Autofac-backed <see cref="IObfuscationRunScopeFactory"/> that opens a child lifetime scope per run
/// so per-run services such as <see cref="Utilities.INameGenerator"/> do not leak state across runs.
/// </summary>
internal sealed class AutofacObfuscationRunScopeFactory : IObfuscationRunScopeFactory
{
    private readonly ILifetimeScope _lifetimeScope;

    public AutofacObfuscationRunScopeFactory(ILifetimeScope lifetimeScope)
    {
        _lifetimeScope = lifetimeScope ?? throw new ArgumentNullException(nameof(lifetimeScope));
    }

    public IObfuscationRunScope CreateScope() => new AutofacObfuscationRunScope(_lifetimeScope.BeginLifetimeScope());

    private sealed class AutofacObfuscationRunScope : IObfuscationRunScope
    {
        private readonly ILifetimeScope _scope;
        private IObfuscationPipeline? _pipeline;
        private IClosedSetProcessor? _closedSetProcessor;

        public AutofacObfuscationRunScope(ILifetimeScope scope)
        {
            _scope = scope;
        }

        public IObfuscationPipeline Pipeline => _pipeline ??= _scope.Resolve<IObfuscationPipeline>();

        public IClosedSetProcessor ClosedSetProcessor => _closedSetProcessor ??= _scope.Resolve<IClosedSetProcessor>();

        public void Dispose() => _scope.Dispose();
    }
}
