namespace Obfy.VisualStudio.Services;

/// <summary>
/// Constructs structured <c>obfy</c> CLI argument lists for Visual Studio commands.
/// </summary>
public static class ObfyCliArguments
{
    public static IReadOnlyList<string> BuildObfuscate(
        string targetPath,
        string? configPath = null,
        string? outputDirectory = null,
        bool reproducible = false,
        string? seed = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var args = new List<string> { targetPath };

        if (!string.IsNullOrWhiteSpace(configPath))
        {
            args.Add("-c");
            args.Add(configPath);
        }

        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            args.Add("-o");
            args.Add(outputDirectory);
        }

        if (reproducible)
            args.Add("--reproducible");

        if (!string.IsNullOrWhiteSpace(seed))
        {
            args.Add("--seed");
            args.Add(seed.Trim());
        }

        return args;
    }

    public static IReadOnlyList<string> BuildAnalyze(string targetPath, string? configPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var args = new List<string> { "analyze", targetPath };
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            args.Add("-c");
            args.Add(configPath);
        }

        return args;
    }

    public static IReadOnlyList<string> BuildDecodeTrace(
        string mapPath,
        string inputTracePath,
        string? pdbDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mapPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputTracePath);

        var args = new List<string> { "decode-trace", "--map", mapPath, "--input", inputTracePath };
        if (!string.IsNullOrWhiteSpace(pdbDirectory))
        {
            args.Add("--pdb-dir");
            args.Add(pdbDirectory);
        }

        return args;
    }
}
