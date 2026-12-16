using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Services;

/// <summary>
/// Default implementation of source code processing using Roslyn.
/// </summary>
public class SourceProcessor : ISourceProcessor
{
    private static readonly Lazy<ImmutableArray<(string SimpleName, MetadataReference Reference)>> BaseRuntimeReferences =
        new(CreateBaseRuntimeReferences);

    private static readonly Lazy<ImmutableArray<MetadataReference>> RuntimeReferences =
        new(() => BaseRuntimeReferences.Value.Select(static r => r.Reference).ToImmutableArray());

    private readonly ILogger<SourceProcessor> _logger;

    public SourceProcessor(ILogger<SourceProcessor> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<PipelineContext> LoadAsync(string path, ObfySettings settings, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Loading source code");

        var projectContext = TryLoadProjectContext(path);
        var parseOptions = projectContext?.ParseOptions;
        var syntaxTrees = new List<SyntaxTree>();

        if (File.Exists(path))
        {
            // Single file
            var sourceText = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, options: parseOptions, path: path);
            syntaxTrees.Add(syntaxTree);
        }
        else if (Directory.Exists(path))
        {
            // Directory with multiple files
            await LoadDirectoryAsync(path, projectContext, syntaxTrees, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new FileNotFoundException($"Source path not found: {path}");
        }

        if (syntaxTrees.Count == 0)
        {
            throw new InvalidOperationException($"No C# files found in {path}");
        }

        _logger.LogDebug("Loaded {Count} source files", syntaxTrees.Count);
        return CreateContext(syntaxTrees, settings, path, projectContext);
    }

    private static async Task LoadDirectoryAsync(
        string directoryPath,
        SourceProjectContext? projectContext,
        List<SyntaxTree> syntaxTrees,
        CancellationToken cancellationToken)
    {
        var parseOptions = projectContext?.ParseOptions;
        var files = Directory.GetFiles(directoryPath, "*.cs", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            if (projectContext is not null && IsInBuildOutputDirectory(directoryPath, file))
                continue;

            var sourceText = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, options: parseOptions, path: file);
            syntaxTrees.Add(syntaxTree);
        }
    }

    private static bool IsInBuildOutputDirectory(string rootDirectory, string filePath)
    {
        var relative = Path.GetRelativePath(rootDirectory, filePath);
        var segments = relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("obj", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static SourceProjectContext? TryLoadProjectContext(string path) =>
        SourceProjectContext.TryLoad(path, BaseRuntimeReferences.Value);

    /// <inheritdoc/>
    public async Task<PipelineContext> LoadFilesAsync(
        IReadOnlyList<string> paths,
        ObfySettings settings,
        CancellationToken cancellationToken = default)
    {
        if (paths == null || paths.Count == 0)
            throw new ArgumentException("No source files were provided.", nameof(paths));

        var commonDirectory = CommonDirectory(paths);
        var projectContext = TryLoadProjectContext(commonDirectory ?? Path.GetFullPath(paths[0]));
        var parseOptions = projectContext?.ParseOptions;

        var syntaxTrees = new List<SyntaxTree>(paths.Count);
        foreach (var file in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(file))
                throw new FileNotFoundException($"Source path not found: {file}", file);

            var sourceText = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            syntaxTrees.Add(CSharpSyntaxTree.ParseText(sourceText, options: parseOptions, path: Path.GetFullPath(file)));
        }

        _logger.LogDebug("Loaded {Count} source files into one compilation", syntaxTrees.Count);
        return CreateContext(syntaxTrees, settings, commonDirectory, projectContext);
    }

    private static PipelineContext CreateContext(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        ObfySettings settings,
        string? inputPath,
        SourceProjectContext? projectContext)
    {
        var assemblyName = !string.IsNullOrWhiteSpace(projectContext?.AssemblyName)
            ? projectContext.AssemblyName
            : "ObfuscatedAssembly";
        var references = projectContext?.MetadataReferences ?? RuntimeReferences.Value;
        var compilationOptions = projectContext is null
            ? new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            : new CSharpCompilationOptions(
                projectContext.OutputKind,
                allowUnsafe: projectContext.AllowUnsafeBlocks,
                nullableContextOptions: projectContext.NullableContextOptions);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            references,
            compilationOptions);

        var context = PipelineContext.ForSourceCode(compilation, settings);
        context.InputPath = inputPath;
        return context;
    }

    private static string? CommonDirectory(IReadOnlyList<string> paths)
    {
        string? root = null;
        foreach (var path in paths)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(dir))
                return null;

            if (root == null)
            {
                root = dir;
                continue;
            }

            while (!IsSameOrUnder(dir, root))
            {
                var parent = Path.GetDirectoryName(root);
                if (string.IsNullOrEmpty(parent) ||
                    string.Equals(parent, root, StringComparison.OrdinalIgnoreCase))
                    return null;
                root = parent;
            }
        }

        return root;
    }

    private static bool IsSameOrUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "."
            || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    /// <inheritdoc/>
    public async Task SaveAsync(PipelineContext context, string outputPath, CancellationToken cancellationToken = default)
    {
        if (context.Compilation == null)
        {
            throw new InvalidOperationException("No compilation in context");
        }

        _logger.LogDebug("Saving obfuscated source code");

        // Ensure output directory exists
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // One input file gives one output file. A directory input always gives a directory, even when
        // it held a single file (and the string-encryption helper lives in the file it serves, so the
        // tree count alone no longer tells the two apart).
        var directoryInput = !string.IsNullOrEmpty(context.InputPath) && Directory.Exists(context.InputPath);
        if (context.Compilation.SyntaxTrees.Count() == 1 && !directoryInput)
        {
            if (Directory.Exists(outputPath))
            {
                throw new IOException(
                    "The output path is an existing directory, but one source file is written as one file. " +
                    "Remove the directory or choose another output path.");
            }

            var tree = context.Compilation.SyntaxTrees.First();
            var sourceText = tree.GetRoot(cancellationToken).ToFullString();
            await File.WriteAllTextAsync(outputPath, sourceText, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Multiple files - write to directory
            if (!Directory.Exists(outputPath))
            {
                Directory.CreateDirectory(outputPath);
            }

            var inputRoot = Directory.Exists(context.InputPath) ? context.InputPath : null;
            foreach (var tree in context.Compilation.SyntaxTrees)
            {
                var relative = RelativeSourcePath(tree.FilePath, inputRoot);
                var filePath = Path.Combine(outputPath, relative);
                var fileDirectory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(fileDirectory))
                    Directory.CreateDirectory(fileDirectory);
                var sourceText = tree.GetRoot(cancellationToken).ToFullString();
                await File.WriteAllTextAsync(filePath, sourceText, cancellationToken).ConfigureAwait(false);
            }
        }

        _logger.LogDebug("Source code saved successfully");
    }

    /// <summary>
    /// The files <see cref="SaveAsync"/> writes under <paramref name="outputDirectory"/> for source files loaded together
    /// with <see cref="LoadFilesAsync"/> (two or more), in input order: each keeps its path relative to the folder the
    /// files share, or its file name when they share none. Pure but for one folder-exists check; nothing is created.
    /// </summary>
    public static IReadOnlyList<string> PlanMultiFileOutputPaths(IReadOnlyList<string> inputPaths, string outputDirectory)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var common = CommonDirectory(inputPaths);
        var inputRoot = common is not null && Directory.Exists(common) ? common : null;
        return [.. inputPaths.Select(path => Path.Combine(outputDirectory, RelativeSourcePath(Path.GetFullPath(path), inputRoot)))];
    }

    private static string RelativeSourcePath(string? treePath, string? inputRoot)
    {
        if (string.IsNullOrEmpty(treePath))
            return $"obfuscated_{Guid.NewGuid():N}.cs";

        // A tree Obfy added (the string-decryption helper) carries a plain relative name. Keep it as is
        // rather than resolving it against the current directory.
        if (!Path.IsPathRooted(treePath) &&
            !treePath.Split('/', '\\').Contains(".."))
            return treePath;

        if (!string.IsNullOrEmpty(inputRoot))
        {
            var relative = Path.GetRelativePath(inputRoot, treePath);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && relative != treePath)
                return relative;
        }

        return Path.GetFileName(treePath);
    }

    private static ImmutableArray<(string SimpleName, MetadataReference Reference)> CreateBaseRuntimeReferences()
    {
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(File.Exists)
                .Select(p => (
                    SimpleName: Path.GetFileNameWithoutExtension(p),
                    Reference: (MetadataReference)MetadataReference.CreateFromFile(p)))
                .ToImmutableArray();
        }

        return
        [
            (typeof(object).Assembly.GetName().Name ?? "System.Private.CoreLib", MetadataReference.CreateFromFile(typeof(object).Assembly.Location)),
            (typeof(Console).Assembly.GetName().Name ?? "System.Console", MetadataReference.CreateFromFile(typeof(Console).Assembly.Location)),
            (typeof(Enumerable).Assembly.GetName().Name ?? "System.Linq", MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location))
        ];
    }
}
