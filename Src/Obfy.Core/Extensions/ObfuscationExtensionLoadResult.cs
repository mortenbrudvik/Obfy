namespace Obfy.Core.Extensions;

/// <summary>Outcome of loading one candidate assembly or type as an extension.</summary>
public sealed class ObfuscationExtensionLoadResult
{
    private ObfuscationExtensionLoadResult(
        bool success,
        IObfuscationExtension? extension,
        string? sourcePath,
        string? message)
    {
        Success = success;
        Extension = extension;
        SourcePath = sourcePath;
        Message = message;
    }

    /// <summary><see langword="true"/> when an <see cref="IObfuscationExtension"/> was created.</summary>
    public bool Success { get; }

    /// <summary>The loaded extension, or <see langword="null"/> on failure / skip.</summary>
    public IObfuscationExtension? Extension { get; }

    /// <summary>Assembly path when loaded from disk; <see langword="null"/> for in-memory assemblies.</summary>
    public string? SourcePath { get; }

    /// <summary>Human-readable success, skip, or failure reason (safe to show in CLI).</summary>
    public string? Message { get; }

    /// <summary>Creates a successful load result.</summary>
    public static ObfuscationExtensionLoadResult Loaded(
        IObfuscationExtension extension,
        string? sourcePath = null,
        string? message = null) =>
        new(true, extension, sourcePath, message ?? $"Loaded extension '{extension.Id}'.");

    /// <summary>Creates a skipped/failed load result (extension not registered).</summary>
    public static ObfuscationExtensionLoadResult Skipped(string message, string? sourcePath = null) =>
        new(false, null, sourcePath, message);
}
