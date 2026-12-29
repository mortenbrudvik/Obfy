namespace Obfy.VisualStudio.Services;

/// <summary>
/// Locates the <c>obfy</c> CLI executable from explicit environment overrides, the .NET global tools folder,
/// or <c>PATH</c>.
/// </summary>
public static class ObfyCliLocator
{
    public static string? Resolve(
        string? explicitPath = null,
        string? envOverride = null,
        string? userProfile = null,
        string? pathVariable = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath.Trim());

        var envPath = envOverride ?? Environment.GetEnvironmentVariable("OBFY_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return Path.GetFullPath(envPath.Trim());

        var exeName = OperatingSystem.IsWindows() ? "obfy.exe" : "obfy";

        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var globalTool = Path.Combine(profile, ".dotnet", "tools", exeName);
            if (File.Exists(globalTool))
                return globalTool;
        }

        var pathEnv = pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(rawDir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
