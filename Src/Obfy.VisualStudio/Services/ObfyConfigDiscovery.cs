namespace Obfy.VisualStudio.Services;

/// <summary>
/// Discovers <c>obfy.json</c> or <c>.obfy.json</c> walking upward from a solution or project path.
/// </summary>
public static class ObfyConfigDiscovery
{
    private static readonly string[] CandidateNames = ["obfy.json", ".obfy.json"];

    public static string? FindConfigFile(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return null;

        var full = Path.GetFullPath(targetPath);
        var dir = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full).Directory;

        while (dir is not null)
        {
            foreach (var name in CandidateNames)
            {
                var candidate = Path.Combine(dir.FullName, name);
                if (File.Exists(candidate))
                    return candidate;
            }

            if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
                break;

            dir = dir.Parent;
        }

        return null;
    }
}
