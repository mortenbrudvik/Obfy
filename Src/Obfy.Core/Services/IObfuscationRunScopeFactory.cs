namespace Obfy.Core.Services;

/// <summary>
/// Creates an isolated <see cref="IObfuscationRunScope"/> for each obfuscation run.
/// </summary>
public interface IObfuscationRunScopeFactory
{
    IObfuscationRunScope CreateScope();
}
