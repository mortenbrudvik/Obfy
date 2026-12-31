using Microsoft.Extensions.Logging;

namespace Obfy.Core.Extensions;

/// <summary>
/// Host services passed to <see cref="IObfuscationExtension.CreateObfuscators"/>.
/// Kept deliberately small: extensions should depend on Obfy.Core public types, not Autofac.
/// </summary>
public interface IObfuscationExtensionContext
{
    /// <summary>Factory for category loggers (extensions should not write secrets or paths).</summary>
    ILoggerFactory LoggerFactory { get; }
}
