using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Obfy.Core.Extensions;

/// <summary>Minimal <see cref="IObfuscationExtensionContext"/> used when the host has no logger factory.</summary>
internal sealed class DefaultObfuscationExtensionContext : IObfuscationExtensionContext
{
    public static DefaultObfuscationExtensionContext Instance { get; } = new();

    public ILoggerFactory LoggerFactory { get; } = NullLoggerFactory.Instance;
}
