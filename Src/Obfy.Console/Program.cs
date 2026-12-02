using System.CommandLine;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using System.Text.Json.Serialization;
using Autofac;
using Logging.Core.Configuration;
using Logging.Core.DependencyInjection;
using Obfy.Console.Wizard;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Obfy.Core.Services.Solution;
using Spectre.Console;

namespace Obfy.Console;

public class Program
{
    internal const int ExitCodeCancelled = 130;

    private sealed record RootOptions(
        Argument<FileInfo[]> InputArgument,
        Option<DirectoryInfo?> OutputOption,
        Option<FileInfo?> ConfigOption,
        Option<string> LevelOption,
        Option<bool> StringEncryptOption,
        Option<bool> ControlFlowOption,
        Option<bool> RenameOption,
        Option<bool> AntiDebugOption,
        Option<bool> AntiTamperOption,
        Option<bool> AntiDecompilerOption,
        Option<bool> AntiDumpOption,
        Option<bool> ReferenceProxyOption,
        Option<bool> ProxyExternalOption,
        Option<bool> EncryptMethodsOption,
        Option<bool> NoStringEncryptOption,
        Option<bool> NoRenameOption,
        Option<bool> NoControlFlowOption,
        Option<bool> StripMetadataOption,
        Option<bool> EncryptResourcesOption,
        Option<bool> EncryptConstantsOption,
        Option<bool> PreservePublicOption,
        Option<FileInfo?> MapOption,
        Option<FileInfo?> ReportOption,
        Option<bool> DryRunOption,
        Option<bool> VerboseOption,
        Option<bool> NoLogoOption,
        Option<bool> MergeOption,
        Option<bool> InternalizeOption,
        Option<string?> WatermarkIdOption,
        Option<bool> VirtualizeOption,
        Option<bool> IncrementalOption);

    private static RootOptions CreateRootOptions() => new(
        InputArgument: new Argument<FileInfo[]>("input")
        {
            Description = "Input files to obfuscate (DLL, EXE, .cs, .sln, .slnx, or project files)",
            Arity = ArgumentArity.OneOrMore
        },
        OutputOption: new Option<DirectoryInfo?>("--output", "-o")
        {
            Description = "Output directory for obfuscated files"
        },
        ConfigOption: new Option<FileInfo?>("--config", "-c")
        {
            Description = "Path to JSON configuration file"
        },
        LevelOption: new Option<string>("--level", "-l")
        {
            Description = "Obfuscation level: minimal, standard, aggressive, or custom",
            DefaultValueFactory = _ => "standard"
        },
        StringEncryptOption: new Option<bool>("--string-encrypt")
        {
            Description = "Enable string encryption"
        },
        ControlFlowOption: new Option<bool>("--control-flow")
        {
            Description = "Enable control flow obfuscation"
        },
        RenameOption: new Option<bool>("--rename")
        {
            Description = "Enable symbol renaming"
        },
        AntiDebugOption: new Option<bool>("--anti-debug")
        {
            Description = "Enable anti-debugging protection"
        },
        AntiTamperOption: new Option<bool>("--anti-tamper")
        {
            Description = "Enable anti-tamper protection"
        },
        AntiDecompilerOption: new Option<bool>("--anti-decompiler")
        {
            Description = "Enable anti-decompiler protection"
        },
        AntiDumpOption: new Option<bool>("--anti-dump")
        {
            Description = "Enable anti-dump protection"
        },
        ReferenceProxyOption: new Option<bool>("--reference-proxy")
        {
            Description = "Enable reference proxy"
        },
        ProxyExternalOption: new Option<bool>("--proxy-external")
        {
            Description = "Also proxy selected out-of-module calls (enables --reference-proxy). Skips compiler and interop types (including nested types), pointers, by-refs, generics, varargs and constructors. A known value-type instance call is proxied by reference; an unknown receiver or callvirt on a value type stays direct."
        },
        EncryptMethodsOption: new Option<bool>("--encrypt-methods")
        {
            Description = "Encrypt method IL in the PE image"
        },
        NoStringEncryptOption: new Option<bool>("--no-string-encryption")
        {
            Description = "Disable string encryption"
        },
        NoRenameOption: new Option<bool>("--no-symbol-renaming")
        {
            Description = "Disable symbol renaming"
        },
        NoControlFlowOption: new Option<bool>("--no-control-flow")
        {
            Description = "Disable control flow obfuscation"
        },
        StripMetadataOption: new Option<bool>("--strip-metadata")
        {
            Description = "Remove debug metadata"
        },
        EncryptResourcesOption: new Option<bool>("--encrypt-resources")
        {
            Description = "Enable resource encryption"
        },
        EncryptConstantsOption: new Option<bool>("--encrypt-constants")
        {
            Description = "Enable constant encryption"
        },
        PreservePublicOption: new Option<bool>("--preserve-public")
        {
            Description = "Preserve public API names"
        },
        MapOption: new Option<FileInfo?>("--map")
        {
            Description = "Output symbol mapping to file"
        },
        ReportOption: new Option<FileInfo?>("--report")
        {
            Description = "Generate obfuscation report (HTML or JSON based on extension)"
        },
        DryRunOption: new Option<bool>("--dry-run")
        {
            Description = "Analyze only, don't write output"
        },
        VerboseOption: new Option<bool>("--verbose", "-v")
        {
            Description = "Enable verbose output"
        },
        NoLogoOption: new Option<bool>("--no-logo")
        {
            Description = "Suppress the banner"
        },
        MergeOption: new Option<bool>("--merge")
        {
            Description = "Merge all input assemblies into one before obfuscating"
        },
        InternalizeOption: new Option<bool>("--internalize")
        {
            Description = "Make merged types internal (improves obfuscation)",
            DefaultValueFactory = _ => true
        },
        WatermarkIdOption: new Option<string?>("--watermark-id")
        {
            Description = "Enable watermarking and set watermark.id (trimmed; whitespace-only is an error)"
        },
        VirtualizeOption: new Option<bool>("--virtualize")
        {
            Description = "Enable IL virtualization of eligible methods (no EH/generics/byref/custom structs/ctors; gated off NativeAOT / IL2CPP / Blazor WASM)"
        },
        IncrementalOption: new Option<bool>("--incremental")
        {
            Description = "Skip re-obfuscation when input and settings are unchanged"
        });

    /// <summary>
    /// Creates the root command with all options and subcommands.
    /// Exposed for testing purposes.
    /// </summary>
    internal static RootCommand CreateRootCommand()
    {
        var options = CreateRootOptions();

        // Root command
        var rootCommand = new RootCommand("Obfy - C# Obfuscation Tool")
        {
            options.InputArgument,
            options.OutputOption,
            options.ConfigOption,
            options.LevelOption,
            options.StringEncryptOption,
            options.ControlFlowOption,
            options.RenameOption,
            options.AntiDebugOption,
            options.AntiTamperOption,
            options.AntiDecompilerOption,
            options.AntiDumpOption,
            options.ReferenceProxyOption,
            options.ProxyExternalOption,
            options.EncryptMethodsOption,
            options.NoStringEncryptOption,
            options.NoRenameOption,
            options.NoControlFlowOption,
            options.StripMetadataOption,
            options.EncryptResourcesOption,
            options.EncryptConstantsOption,
            options.PreservePublicOption,
            options.MapOption,
            options.ReportOption,
            options.DryRunOption,
            options.VerboseOption,
            options.NoLogoOption,
            options.MergeOption,
            options.InternalizeOption,
            options.WatermarkIdOption,
            options.VirtualizeOption,
            options.IncrementalOption
        };

        // Config generate command
        var configGenerateCommand = new Command("generate", "Generate a default configuration file");
        var configOutputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output file path",
            DefaultValueFactory = _ => new FileInfo("obfy.json")
        };
        var configLevelOption = new Option<string>("--level", "-l")
        {
            Description = "Preset level for the configuration",
            DefaultValueFactory = _ => "standard"
        };

        var configForceOption = new Option<bool>("--force", "-f")
        {
            Description = "Overwrite the output file if it already exists"
        };

        configGenerateCommand.Options.Add(configOutputOption);
        configGenerateCommand.Options.Add(configLevelOption);
        configGenerateCommand.Options.Add(configForceOption);

        configGenerateCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var output = parseResult.GetValue(configOutputOption);
            var level = parseResult.GetValue(configLevelOption);
            var force = parseResult.GetValue(configForceOption);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await GenerateConfigAsync(output!, level!, force, cancellationToken).ConfigureAwait(false);
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WriteCancelled();
                return ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                WriteCliError(parseResult.InvocationConfiguration.Error, ex.Message);
                return 1;
            }
        });

        // Config wizard command
        var wizardCommand = new Command("wizard", "Interactive wizard to create a configuration file");
        var wizardOutputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output file path",
            DefaultValueFactory = _ => new FileInfo("obfy.json")
        };
        var quickModeOption = new Option<bool>("--quick", "-q")
        {
            Description = "Quick mode - just select a preset level"
        };

        wizardCommand.Options.Add(wizardOutputOption);
        wizardCommand.Options.Add(quickModeOption);

        wizardCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var output = parseResult.GetValue(wizardOutputOption);
            var quick = parseResult.GetValue(quickModeOption);
            if (cancellationToken.IsCancellationRequested)
            {
                WriteCancelled();
                return ExitCodeCancelled;
            }

            if (!IsWizardInteractive())
            {
                WriteCliError(
                    parseResult.InvocationConfiguration.Error,
                    "config wizard needs an interactive terminal.");
                return 1;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wizard = new ConfigurationWizard();
                var exitCode = await wizard.RunAsync(output!, quick).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return exitCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WriteCancelled();
                return ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                WriteCliError(
                    parseResult.InvocationConfiguration.Error,
                    "config wizard needs an interactive terminal.");
                return 1;
            }
        });

        var configCommand = new Command("config", "Configuration file operations")
        {
            configGenerateCommand,
            wizardCommand
        };

        rootCommand.Subcommands.Add(configCommand);

        rootCommand.SetAction((parseResult, cancellationToken) =>
            HandleRootCommandAsync(parseResult, options, cancellationToken));

        return rootCommand;
    }

    /// <summary>
    /// Tests replace this when they need to simulate redirected stdin without blocking on a prompt.
    /// </summary>
    internal static Func<bool> IsWizardInteractive { get; set; } = static () =>
        !System.Console.IsInputRedirected && !System.Console.IsOutputRedirected;

    public static async Task<int> Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var text = e.ExceptionObject is Exception ex ? ex.ToString() : e.ExceptionObject?.ToString();
            System.Console.Error.WriteLine($"Unhandled exception: {text}");
            LoggingConfiguration.Shutdown();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            System.Console.Error.WriteLine($"Unobserved task exception: {e.Exception}");
            LoggingConfiguration.Flush();
            Environment.ExitCode = 1;
            e.SetObserved();
        };

        using var cts = new CancellationTokenSource();
        var cancelRequested = 0;
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            // First Ctrl+C cancels cleanly through OperationCanceledException; a second lets the OS terminate immediately.
            if (Interlocked.Exchange(ref cancelRequested, 1) == 0)
            {
                e.Cancel = true;
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Main finished and disposed cts while the CancelKeyPress callback was running.
                }
            }
        };

        System.Console.CancelKeyPress += cancelHandler;
        try
        {
            var rootCommand = CreateRootCommand();
            var configuration = new InvocationConfiguration { ProcessTerminationTimeout = null };
            return await rootCommand.Parse(args).InvokeAsync(configuration, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            System.Console.CancelKeyPress -= cancelHandler;
        }
    }

    internal static bool IsSolutionOrProject(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the CLI should run a closed-set on loose files: at least two assembly
    /// paths exist on disk, and the argument list contains no solution or project files.
    /// Does not inspect <c>--merge</c>; the caller must take the merge path first.
    /// Source files and other non-assemblies are skipped later; they do not disable closed-set.
    /// Unlike a solution session, this does not analyze projects or apply csproj hints.
    /// </summary>
    internal static bool ShouldUseLooseClosedSet(IReadOnlyList<FileInfo> inputs)
    {
        if (inputs.Count < 2)
            return false;

        foreach (var input in inputs)
        {
            if (IsSolutionOrProject(input.FullName))
                return false;
        }

        return inputs.Count(static i => IsAssemblyFile(i.FullName) && File.Exists(i.FullName)) >= 2;
    }

    private static bool IsSolutionFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAssemblyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSourceFile(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<int> HandleRootCommandAsync(
        ParseResult parseResult, RootOptions options, CancellationToken cancellationToken)
    {
        var input = parseResult.GetValue(options.InputArgument);
        var output = parseResult.GetValue(options.OutputOption);
        var config = parseResult.GetValue(options.ConfigOption);
        var level = parseResult.GetValue(options.LevelOption);
        if (config != null && parseResult.GetResult(options.LevelOption) is { Implicit: false })
        {
            const string ignored = "--level is ignored because --config was given. The config file sets the options.";
            if (!ReferenceEquals(parseResult.InvocationConfiguration.Output, System.Console.Out))
                parseResult.InvocationConfiguration.Output.WriteLine(ignored);
            else
                AnsiConsole.MarkupLine($"[yellow]{ignored}[/]");
        }
        var stringEncrypt = parseResult.GetValue(options.StringEncryptOption);
        var controlFlow = parseResult.GetValue(options.ControlFlowOption);
        var rename = parseResult.GetValue(options.RenameOption);
        var antiDebug = parseResult.GetValue(options.AntiDebugOption);
        var antiTamper = parseResult.GetValue(options.AntiTamperOption);
        var antiDecompiler = parseResult.GetValue(options.AntiDecompilerOption);
        var antiDump = parseResult.GetValue(options.AntiDumpOption);
        var referenceProxy = parseResult.GetValue(options.ReferenceProxyOption);
        var proxyExternal = parseResult.GetValue(options.ProxyExternalOption);
        var encryptMethods = parseResult.GetValue(options.EncryptMethodsOption);
        var noStringEncrypt = parseResult.GetValue(options.NoStringEncryptOption);
        var noRename = parseResult.GetValue(options.NoRenameOption);
        var noControlFlow = parseResult.GetValue(options.NoControlFlowOption);
        var stripMetadata = parseResult.GetValue(options.StripMetadataOption);
        var encryptResources = parseResult.GetValue(options.EncryptResourcesOption);
        var encryptConstants = parseResult.GetValue(options.EncryptConstantsOption);
        var preservePublic = parseResult.GetValue(options.PreservePublicOption);
        var map = parseResult.GetValue(options.MapOption);
        var report = parseResult.GetValue(options.ReportOption);
        var dryRun = parseResult.GetValue(options.DryRunOption);
        var verbose = parseResult.GetValue(options.VerboseOption);
        var noLogo = parseResult.GetValue(options.NoLogoOption);
        var merge = parseResult.GetValue(options.MergeOption);
        var internalize = parseResult.GetValue(options.InternalizeOption);
        var watermarkId = parseResult.GetValue(options.WatermarkIdOption);
        var virtualize = parseResult.GetValue(options.VirtualizeOption);
        var incremental = parseResult.GetValue(options.IncrementalOption);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!noLogo)
            {
                PrintBanner();
            }

            var settings = await BuildSettingsAsync(
                config, level ?? "standard", stringEncrypt, controlFlow, rename,
                antiDebug, stripMetadata, encryptResources, preservePublic,
                antiTamper, antiDecompiler, noStringEncrypt, noRename,
                antiDump, referenceProxy, encryptConstants, noControlFlow, encryptMethods, proxyExternal,
                watermarkId, virtualize, incremental,
                onWarning: message => WriteWarning(config?.FullName, message),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // --merge turns merging on; assemblyMerge.enabled in a -c file does the same. --internalize only
            // overrides assemblyMerge.internalize when it was typed: its default must not overwrite the config.
            if (merge)
                settings.AssemblyMerge.Enabled = true;
            if (parseResult.GetResult(options.InternalizeOption) is { Implicit: false })
                settings.AssemblyMerge.Internalize = internalize;

            merge = settings.AssemblyMerge.Enabled;
            if (merge && !parseResult.GetValue(options.MergeOption)
                && (input ?? []).Length < 2 && !(input ?? []).Any(static i => IsSolutionOrProject(i.FullName)))
            {
                // A config shared across runs must not break a single-file run (the desktop app falls back the same way).
                WriteWarning(config?.FullName,
                    "assemblyMerge.enabled is set but only one input was given; obfuscating it without merging.");
                merge = false;
            }

            return await RunObfuscationAsync(
                input ?? [], output, settings, map, report, config, dryRun, verbose, merge, preservePublic, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            WriteCancelled();
            return ExitCodeCancelled;
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidOperationException or JsonException or XmlException or IOException or UnauthorizedAccessException)
        {
            AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }
    }

    private static void PrintBanner()
    {
        AnsiConsole.Write(new FigletText("Obfy")
            .Color(Color.Cyan1));
        AnsiConsole.MarkupLine("[dim]C# Obfuscation Tool[/]");
        AnsiConsole.WriteLine();
    }

    internal static async Task<ObfySettings> BuildSettingsAsync(
        FileInfo? configFile,
        string level,
        bool stringEncrypt,
        bool controlFlow,
        bool rename,
        bool antiDebug,
        bool stripMetadata,
        bool encryptResources,
        bool preservePublic,
        bool antiTamper = false,
        bool antiDecompiler = false,
        bool noStringEncrypt = false,
        bool noRename = false,
        bool antiDump = false,
        bool referenceProxy = false,
        bool encryptConstants = false,
        bool noControlFlow = false,
        bool encryptMethods = false,
        bool proxyExternal = false,
        string? watermarkId = null,
        bool virtualize = false,
        bool incremental = false,
        Action<string>? onWarning = null,
        CancellationToken cancellationToken = default)
    {
        ObfySettings settings;

        if (configFile != null)
        {
            if (!configFile.Exists)
                throw new FileNotFoundException($"Config file not found: {configFile.FullName}");

            var json = await File.ReadAllTextAsync(configFile.FullName, cancellationToken).ConfigureAwait(false);
            settings = JsonSerializer.Deserialize<ObfySettings>(json, ConfigReadOptions)
                ?? throw new InvalidOperationException("Config file deserialized to null.");
            FillNullSections(settings);

            // Unknown keys are ignored by the reader (and allowed by the schema), so a typo would otherwise run
            // with the defaults and report success. Say so; the run itself is not stopped.
            foreach (var key in ConfigKeyValidator.FindUnknownKeys(json))
            {
                onWarning?.Invoke(
                    $"Unknown configuration key '{key}' in {configFile.Name} was ignored. Check the spelling against the schema.");
            }

            // The per-technique flags in a config file are authoritative. Treat file-sourced settings
            // as Custom so ObfuscationService does not re-run ApplyLevel() and overwrite them
            // (a generated config already contains the fully resolved flags for its level).
            settings.Level = ObfuscationLevel.Custom;
        }
        else
        {
            settings = ObfySettings.ForLevel(ParseLevel(level));
        }

        if (watermarkId is not null && string.IsNullOrWhiteSpace(watermarkId))
            throw new ArgumentException("--watermark-id requires a non-whitespace identifier.");

        var watermarkRequested = !string.IsNullOrWhiteSpace(watermarkId);
        var anyOverride = stringEncrypt || controlFlow || rename || antiDebug || stripMetadata
            || encryptResources || preservePublic || antiTamper || antiDecompiler
            || noStringEncrypt || noRename
            || antiDump || referenceProxy || encryptConstants || noControlFlow || encryptMethods || proxyExternal
            || watermarkRequested || virtualize || incremental;

        if (stringEncrypt) settings.StringEncryption.Enabled = true;
        if (noStringEncrypt) settings.StringEncryption.Enabled = false;
        if (controlFlow) settings.ControlFlow.Enabled = true;
        if (noControlFlow) settings.ControlFlow.Enabled = false;
        if (rename) settings.SymbolRenaming.Enabled = true;
        if (noRename) settings.SymbolRenaming.Enabled = false;
        if (antiDebug) settings.Protection.AntiDebug = true;
        if (antiTamper) settings.Protection.AntiTamper.Enabled = true;
        if (antiDecompiler) settings.Protection.AntiDecompiler.Enabled = true;
        if (antiDump) settings.Protection.AntiDump = true;
        if (referenceProxy) settings.Protection.ReferenceProxy = true;
        if (proxyExternal)
        {
            settings.Protection.ReferenceProxy = true;
            settings.Protection.ProxyExternalCalls = true;
        }
        if (encryptMethods) settings.Protection.MethodEncryption = true;
        if (stripMetadata) settings.Metadata.RemoveDebugInfo = true;
        if (encryptResources) settings.ResourceEncryption.Enabled = true;
        if (encryptConstants) settings.ConstantEncryption.Enabled = true;
        if (preservePublic) settings.SymbolRenaming.PreservePublicApi = true;
        if (watermarkRequested)
        {
            settings.Watermark.Enabled = true;
            settings.Watermark.Id = watermarkId!.Trim();
        }
        if (virtualize) settings.Virtualization.Enabled = true;
        if (incremental) settings.Incremental.Enabled = true;

        if (anyOverride)
            settings.Level = ObfuscationLevel.Custom;

        return settings;
    }

    /// <summary>
    /// How <c>-c</c> files are read: camelCase names matched case-insensitively and enums as names, the same as the
    /// desktop app (<c>JsonUtils</c>), so a PascalCase file is not silently read as defaults.
    /// </summary>
    private static readonly JsonSerializerOptions ConfigReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static void WriteCliError(TextWriter errorWriter, string message)
    {
        errorWriter.WriteLine(message);
    }

    /// <summary>
    /// Gives every nested section or list property set to <c>null</c> in JSON its default instance so
    /// downstream code never hits a <see cref="NullReferenceException"/>.
    /// </summary>
    private static void FillNullSections(ObfySettings settings)
    {
        FillNullObjectSections(settings);
        if (string.IsNullOrWhiteSpace(settings.Packing.Rid))
            settings.Packing.Rid = "win-x64";
    }

    private static void FillNullObjectSections(object instance)
    {
        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var type = property.PropertyType;
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length != 0)
                continue;

            var isList = type == typeof(List<string>);
            var isSection = type.IsClass && type != typeof(string) && !isList
                && !typeof(System.Collections.IEnumerable).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null;
            if (!isList && !isSection)
                continue;

            var value = property.GetValue(instance);
            if (value is null)
            {
                value = Activator.CreateInstance(type);
                property.SetValue(instance, value);
            }

            if (isSection)
                FillNullObjectSections(value!);
        }
    }

    private static ObfuscationLevel ParseLevel(string level)
    {
        // TryParse alone accepts any number ("9"), which is not a level.
        if (!Enum.TryParse<ObfuscationLevel>(level, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new ArgumentException($"Unknown obfuscation level '{level}'. Valid values: minimal, standard, aggressive, custom.");
        }

        return parsed;
    }

    private static async Task<int> RunObfuscationAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        FileInfo? mapFile,
        FileInfo? reportFile,
        FileInfo? configFile,
        bool dryRun,
        bool verbose,
        bool merge = false,
        bool preservePublic = false,
        CancellationToken cancellationToken = default)
    {
        var solutionFiles = inputs.Where(static i => IsSolutionFile(i.FullName)).ToList();
        if (solutionFiles.Count > 1)
        {
            const string onlyOne = "Only one solution file can be obfuscated per run.";
            AnsiConsole.MarkupLine($"[red]{onlyOne}[/]");
            WriteProblem(solutionFiles[0].FullName, "error", onlyOne);
            return 1;
        }

        // The map and the report are written after the run, so nothing else would compare them with the files the run
        // reads. Refuse before any work: the listed inputs, the -c file, and each other.
        if (RefuseCollidingPaths(RunPathGuard.Find(
                mapFile, reportFile,
                () =>
                [
                    new ProtectedPaths(PathRole.Input, inputs.Select(static i => i.FullName)),
                    new ProtectedPaths(PathRole.Config, [configFile?.FullName]),
                    new ProtectedPaths(PathRole.SigningKey, [settings.Signing.KeyFile]),

                    // Packing reads the runtime configuration beside each assembly it packs (a merge packs a temporary file).
                    new ProtectedPaths(
                        PathRole.Dependency,
                        merge ? [] : RunPathGuard.PackingReads(inputs.Select(static i => i.FullName).Where(IsAssemblyFile), settings))
                ],
                compareMapWithReport: true)))
        {
            return 1;
        }

        var builder = new ContainerBuilder();
        builder.RegisterModule(new LoggingModule("Obfy.Console", enableConsoleOutput: verbose));
        builder.RegisterModule<ObfuscationModule>();
        await using var container = builder.Build();

        var service = container.Resolve<IObfuscationService>();
        var reportService = container.Resolve<IReportService>();
        var analyzer = container.Resolve<ISolutionAnalyzer>();

        var allSymbols = new Dictionary<string, string>();
        var successfulResults = new List<(ObfuscationResult Result, ObfySettings Settings)>();
        var anyFailed = false;
        var runOptions = RunOptionsFor(mapFile, reportFile);

        if (inputs.Any(static i => IsSolutionOrProject(i.FullName)))
        {
            return await RunClosedSetSessionAsync(
                inputs, output, settings, mapFile, reportFile, dryRun, preservePublic, merge,
                service, reportService, analyzer, cancellationToken).ConfigureAwait(false);
        }

        if (merge && inputs.Length < 2)
        {
            const string needTwo = "Merge requires at least two input assemblies.";
            AnsiConsole.MarkupLine($"[red]{needTwo}[/]");
            WriteProblem(inputs.FirstOrDefault()?.FullName ?? "", "error", needTwo);
            return 1;
        }

        // Every output of these modes is known now; the closed-set modes check theirs where they plan them.
        if (merge || !ShouldUseLooseClosedSet(inputs))
        {
            if (RefuseCollidingPaths(RunPathGuard.Find(
                    mapFile, reportFile,
                    () => [new ProtectedPaths(
                        PathRole.Output,
                        merge ? PlanMergeOutputs(inputs, output, settings) : PlanStandardOutputs(inputs, output, settings))])))
            {
                return 1;
            }
        }

        if (merge)
        {
            anyFailed = await RunMergeObfuscationAsync(inputs, output, settings, runOptions, allSymbols, successfulResults, service, dryRun, cancellationToken).ConfigureAwait(false);
        }
        else if (ShouldUseLooseClosedSet(inputs))
        {
            return await RunLooseClosedSetAsync(
                inputs, output, settings, mapFile, reportFile, dryRun, preservePublic,
                service, reportService, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            anyFailed = await RunStandardObfuscationAsync(inputs, output, settings, runOptions, allSymbols, successfulResults, service, dryRun, cancellationToken).ConfigureAwait(false);
        }

        // The plan above is what the run was going to write. This is what it wrote.
        if (RefuseCollidingPaths(RunPathGuard.FindForResults(mapFile, reportFile, successfulResults.Select(static pair => pair.Result))))
            return 1;

        // Write symbol map if requested
        if (mapFile != null && allSymbols.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await service.WriteSymbolMapAsync(allSymbols, mapFile.FullName).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Symbol map written to {Markup.Escape(mapFile.FullName)}[/]");
        }

        // Generate report if requested
        if (reportFile != null && successfulResults.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = Path.GetExtension(reportFile.FullName).ToLowerInvariant() == ".json"
                ? ReportFormat.Json
                : ReportFormat.Html;

            var (_, usedSettings) = successfulResults[0];
            var report = reportService.BuildCombinedReport(
                successfulResults.Select(pair => pair.Result).ToList(),
                usedSettings);
            await reportService.GenerateReportAsync(report, reportFile.FullName, format, cancellationToken).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Report written to {Markup.Escape(reportFile.FullName)}[/]");
        }

        AnsiConsole.WriteLine();
        if (anyFailed)
        {
            AnsiConsole.MarkupLine("[red]Obfuscation finished with errors.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine("[green]Obfuscation complete![/]");
        return 0;
    }

    internal static string FormatLibraryMode(
        bool included,
        bool hintPreservePublic,
        bool forcePreservePublic,
        bool extraUnknownUntilLoad = false)
    {
        if (!included)
            return "No";
        if (forcePreservePublic || hintPreservePublic)
            return "Yes";
        if (extraUnknownUntilLoad)
            return "After load";
        return "No";
    }

    private static async Task<int> RunClosedSetSessionAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        FileInfo? mapFile,
        FileInfo? reportFile,
        bool dryRun,
        bool preservePublic,
        bool merge,
        IObfuscationService service,
        IReportService reportService,
        ISolutionAnalyzer analyzer,
        CancellationToken cancellationToken)
    {
        var sessionPaths = new List<FileInfo>();
        var extraAssemblies = new List<FileInfo>();
        var skippedSource = false;

        foreach (var input in inputs)
        {
            if (IsSolutionOrProject(input.FullName))
            {
                sessionPaths.Add(input);
                continue;
            }

            if (IsAssemblyFile(input.FullName))
            {
                extraAssemblies.Add(input);
                continue;
            }

            if (IsSourceFile(input.FullName))
                skippedSource = true;
        }

        var entries = new List<ProjectProtectionEntry>();
        foreach (var path in sessionPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var analyzed = analyzer.Analyze(path.FullName);
            entries.AddRange(analyzed.Entries);
        }

        var session = new ProtectionSession
        {
            SourcePath = sessionPaths[0].FullName,
            Entries = entries
        };

        if (skippedSource)
        {
            AnsiConsole.MarkupLine(
                "[yellow]Source files are not part of a solution session and were skipped.[/]");
        }

        var presentExtras = extraAssemblies.Where(static e => File.Exists(e.FullName)).ToList();
        var missingExtras = extraAssemblies.Where(static e => !File.Exists(e.FullName)).ToList();
        foreach (var missing in missingExtras)
        {
            AnsiConsole.MarkupLine($"[red]File not found: {Markup.Escape(missing.FullName)}[/]");
            WriteProblem(missing.FullName, "error", "File not found");
        }

        PrintSessionPlan(session, presentExtras, missingExtras, preservePublic);

        if (missingExtras.Count > 0)
            return 1;

        var closedSetInputs = new List<ClosedSetInput>();
        foreach (var entry in session.Included)
            closedSetInputs.Add(ClosedSetInput.FromIncluded(entry));

        foreach (var extra in presentExtras)
            closedSetInputs.Add(ClosedSetInput.From(extra.FullName));

        if (closedSetInputs.Count == 0)
        {
            const string noOutputs = "No built outputs found. Build the ship set (Release) and retry.";
            AnsiConsole.MarkupLine($"[red]{noOutputs}[/]");
            WriteProblem(session.SourcePath, "error", noOutputs);
            return 2;
        }

        var useMerge = merge && closedSetInputs.Count >= 2;

        // The session reads the project files and the built outputs it lists, and writes under the output folder.
        var sessionFolder = output?.FullName ?? DefaultClosedSetFolder(session.SourcePath);
        if (RefuseCollidingPaths(RunPathGuard.Find(
                mapFile, reportFile,
                () =>
                [
                    new ProtectedPaths(PathRole.SessionFile, session.Entries.SelectMany(static e => new[] { e.ProjectPath, e.OutputPath })),
                    new ProtectedPaths(
                        PathRole.Dependency,
                        useMerge ? [] : RunPathGuard.PackingReads(closedSetInputs.Select(static i => i.AssemblyPath), settings)),
                    new ProtectedPaths(
                        PathRole.Output,
                        PlanClosedSetOutputs([.. closedSetInputs.Select(static i => i.AssemblyPath)], sessionFolder, useMerge, settings))
                ])))
        {
            return 1;
        }

        if (merge && !useMerge)
        {
            AnsiConsole.MarkupLine(
                "[yellow]Merge requires at least two included assemblies; continuing as a closed set.[/]");
        }

        if (useMerge)
            AnsiConsole.MarkupLine("[cyan]Merging included assemblies into one before obfuscating.[/]");

        if (dryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }

        var outputDir = output?.FullName;
        if (string.IsNullOrEmpty(outputDir))
        {
            outputDir = DefaultClosedSetFolder(session.SourcePath);
            AnsiConsole.MarkupLine($"[cyan]Output directory:[/] {Markup.Escape(outputDir)}");
        }

        if (useMerge)
        {
            var outputPath = Path.Combine(outputDir, Path.GetFileName(closedSetInputs[0].AssemblyPath));
            var mergeResult = await service.MergeAndObfuscateAsync(
                closedSetInputs.Select(static i => i.AssemblyPath).ToArray(),
                outputPath,
                settings,
                RunOptionsFor(mapFile, reportFile),
                cancellationToken).ConfigureAwait(false);

            if (!mergeResult.Success)
            {
                DisplayError("Merge", mergeResult);
                return 1;
            }

            DisplaySuccess($"Merged ({closedSetInputs.Count} assemblies)", mergeResult);
            if (RefuseCollidingPaths(RunPathGuard.FindForResults(mapFile, reportFile, [mergeResult])))
                return 1;
            await WriteMapAndReportAsync(mapFile, reportFile, mergeResult.SymbolMap, [mergeResult], settings, service, reportService, cancellationToken)
                .ConfigureAwait(false);
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[green]Obfuscation complete![/]");
            return 0;
        }

        var result = await service.ObfuscateClosedSetAsync(
            closedSetInputs, outputDir, settings, forcePreservePublic: preservePublic, cancellationToken)
            .ConfigureAwait(false);

        return await WriteClosedSetOutcomeAsync(
            result, session.SourcePath, mapFile, reportFile, settings, service, reportService, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RunLooseClosedSetAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        FileInfo? mapFile,
        FileInfo? reportFile,
        bool dryRun,
        bool preservePublic,
        IObfuscationService service,
        IReportService reportService,
        CancellationToken cancellationToken)
    {
        var present = inputs.Where(static i => IsAssemblyFile(i.FullName) && File.Exists(i.FullName)).ToList();
        var missing = inputs.Where(static i => IsAssemblyFile(i.FullName) && !File.Exists(i.FullName)).ToList();
        var skippedSource = new List<FileInfo>();
        var skippedOther = new List<FileInfo>();
        foreach (var input in inputs)
        {
            if (IsAssemblyFile(input.FullName) || IsSolutionOrProject(input.FullName))
                continue;
            if (IsSourceFile(input.FullName))
                skippedSource.Add(input);
            else
                skippedOther.Add(input);
        }

        foreach (var file in missing)
        {
            AnsiConsole.MarkupLine($"[red]File not found: {Markup.Escape(file.FullName)}[/]");
            WriteProblem(file.FullName, "error", "File not found");
        }
        foreach (var file in skippedSource)
            AnsiConsole.MarkupLine(
                $"[yellow]Source files are not part of a closed set and were skipped: {Markup.Escape(file.FullName)}[/]");
        foreach (var file in skippedOther)
            AnsiConsole.MarkupLine(
                $"[yellow]Ignoring non-assembly input: {Markup.Escape(file.FullName)}[/]");

        // Not reachable from the command line: this runs only when ShouldUseLooseClosedSet found two assemblies on disk. It stays
        // because that check and this one are two File.Exists passes, and a file that vanishes in between must end the run with
        // a message instead of an IndexOutOfRangeException at present[0] below. There is no test: nothing but that race gets here.
        if (present.Count == 0)
        {
            const string noAssemblies = "No assemblies found.";
            AnsiConsole.MarkupLine($"[red]{noAssemblies}[/]");

            // A missing assembly already has its own line; this is for a list with no assembly in it.
            if (missing.Count == 0)
                WriteProblem(inputs.FirstOrDefault()?.FullName ?? "", "error", noAssemblies);
            return 2;
        }

        var hints = new ProjectSettingsHints();
        var entries = present.Select(f => ProjectProtectionEntry.Included(
            f.FullName,
            Path.GetFileNameWithoutExtension(f.Name),
            f.FullName,
            hints)).ToList();

        var session = new ProtectionSession
        {
            SourcePath = present[0].FullName,
            Entries = entries
        };

        cancellationToken.ThrowIfCancellationRequested();
        PrintSessionPlan(session, [], missing, preservePublic);

        if (missing.Count > 0)
        {
            AnsiConsole.MarkupLine("[red]Closed-set obfuscation requires every listed assembly to exist.[/]");
            return 1;
        }

        var closedSetInputs = session.Included.Select(ClosedSetInput.FromIncluded).ToList();

        if (RefuseCollidingPaths(RunPathGuard.Find(
                mapFile, reportFile,
                () => [new ProtectedPaths(
                    PathRole.Output,
                    PlanClosedSetOutputs(
                        [.. present.Select(static f => f.FullName)],
                        output?.FullName ?? DefaultClosedSetFolder(present[0].FullName),
                        merged: false,
                        settings))])))
        {
            return 1;
        }

        if (dryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }

        var outputDir = output?.FullName;
        if (string.IsNullOrEmpty(outputDir))
        {
            outputDir = DefaultClosedSetFolder(present[0].FullName);
            AnsiConsole.MarkupLine($"[cyan]Output directory:[/] {Markup.Escape(outputDir)}");
        }

        var result = await service.ObfuscateClosedSetAsync(
            closedSetInputs, outputDir, settings, forcePreservePublic: preservePublic, cancellationToken)
            .ConfigureAwait(false);

        return await WriteClosedSetOutcomeAsync(
            result, present[0].FullName, mapFile, reportFile, settings, service, reportService, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="problemFile">What a failure that names no file is filed against: the solution or project file, or the first input of a loose set.</param>
    private static async Task<int> WriteClosedSetOutcomeAsync(
        ClosedSetResult result,
        string problemFile,
        FileInfo? mapFile,
        FileInfo? reportFile,
        ObfySettings settings,
        IObfuscationService service,
        IReportService reportService,
        CancellationToken cancellationToken)
    {
        foreach (var failure in result.LoadFailures)
        {
            AnsiConsole.MarkupLine(
                $"[red]Failed to load {Markup.Escape(failure.Path)}: {Markup.Escape(failure.Message)}[/]");
            WriteProblem(failure.Path, "error", $"Failed to load assembly: {failure.Message}");
        }

        if (!result.Success)
        {
            var failure = result.ErrorMessage ?? "Closed-set obfuscation failed.";
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(failure)}[/]");
            var failedModules = result.ModuleResults.Where(static m => !m.Success).ToList();
            foreach (var module in failedModules)
                DisplayError(Path.GetFileName(module.InputPath) ?? "module", module);

            // A load failure or a failed module has its own line against its file. A failure that names none (an input
            // that is already protected, an output collision, the signing key, the settings) would otherwise leave the
            // Problems panel empty.
            if (result.LoadFailures.Count == 0 && failedModules.Count == 0)
                WriteProblem(problemFile, "error", failure);
            return 1;
        }

        foreach (var module in result.ModuleResults)
        {
            var name = Path.GetFileName(module.OutputPath ?? module.InputPath) ?? "module";
            DisplaySuccess(name, module);
        }

        if (RefuseCollidingPaths(RunPathGuard.FindForResults(mapFile, reportFile, result.ModuleResults)))
            return 1;

        await WriteMapAndReportAsync(
            mapFile, reportFile, result.SymbolMap, result.ModuleResults, settings, service, reportService, cancellationToken)
            .ConfigureAwait(false);

        AnsiConsole.WriteLine();
        if (result.LoadFailures.Count > 0)
        {
            AnsiConsole.MarkupLine("[red]Closed-set finished with load failures. No modules were written.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine("[green]Obfuscation complete![/]");
        return 0;
    }

    /// <summary>
    /// What this invocation reads from a result that the incremental cache cannot supply. The symbol map holds the
    /// original names, so the cache never stores it: <c>--map</c> needs it. <c>--report</c> lists the symbols, the
    /// skipped items and the warning texts, none of which the cache keeps. With either, a run that could have been
    /// skipped is done again when the cached run had any of what is needed.
    /// </summary>
    private static ObfuscationRunOptions RunOptionsFor(FileInfo? mapFile, FileInfo? reportFile) =>
        new() { NeedsSymbolMap = mapFile is not null, NeedsReport = reportFile is not null };

    private static async Task WriteMapAndReportAsync(
        FileInfo? mapFile,
        FileInfo? reportFile,
        Dictionary<string, string> symbolMap,
        IReadOnlyList<ObfuscationResult> reportSources,
        ObfySettings settings,
        IObfuscationService service,
        IReportService reportService,
        CancellationToken cancellationToken = default)
    {
        if (mapFile != null && symbolMap.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await service.WriteSymbolMapAsync(symbolMap, mapFile.FullName).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Symbol map written to {Markup.Escape(mapFile.FullName)}[/]");
        }

        if (reportFile != null && reportSources.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = Path.GetExtension(reportFile.FullName).ToLowerInvariant() == ".json"
                ? ReportFormat.Json
                : ReportFormat.Html;
            var report = reportService.BuildCombinedReport(reportSources, settings);
            await reportService.GenerateReportAsync(report, reportFile.FullName, format, cancellationToken).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Report written to {Markup.Escape(reportFile.FullName)}[/]");
        }
    }

    private static void PrintSessionPlan(
        ProtectionSession session,
        IReadOnlyList<FileInfo> presentExtras,
        IReadOnlyList<FileInfo> missingExtras,
        bool forcePreservePublic)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Project")
            .AddColumn("Status")
            .AddColumn("Output")
            .AddColumn("Library-mode")
            .AddColumn("RuntimeProfile");

        foreach (var entry in session.Entries)
        {
            var status = entry.IsIncluded
                ? "Included"
                : entry.SkipMessage ?? entry.SkipReason.ToString();
            table.AddRow(
                Markup.Escape(entry.ProjectName),
                Markup.Escape(status),
                Markup.Escape(entry.OutputPath ?? ""),
                FormatLibraryMode(entry.IsIncluded, entry.Hints.PreservePublicApi, forcePreservePublic),
                entry.Hints.RuntimeProfile.ToString());
        }

        foreach (var extra in presentExtras)
        {
            table.AddRow(
                Markup.Escape(Path.GetFileNameWithoutExtension(extra.Name)),
                "Included",
                Markup.Escape(extra.FullName),
                FormatLibraryMode(included: true, hintPreservePublic: false, forcePreservePublic, extraUnknownUntilLoad: true),
                RuntimeProfile.Default.ToString());
        }

        foreach (var extra in missingExtras)
        {
            table.AddRow(
                Markup.Escape(Path.GetFileNameWithoutExtension(extra.Name)),
                "Missing",
                Markup.Escape(extra.FullName),
                FormatLibraryMode(included: false, hintPreservePublic: false, forcePreservePublic),
                RuntimeProfile.Default.ToString());
        }

        AnsiConsole.Write(table);
    }

    /// <summary>
    /// Where a merge is written: the first input's name in the output folder, or <c>{name}.merged{ext}</c> beside the
    /// first input when there is no folder.
    /// </summary>
    private static string MergeOutputPath(FileInfo[] inputs, DirectoryInfo? output)
    {
        var primaryInput = inputs[0];
        return output != null
            ? Path.Combine(output.FullName, primaryInput.Name)
            : Path.Combine(
                Path.GetDirectoryName(primaryInput.FullName) ?? ".",
                Path.GetFileNameWithoutExtension(primaryInput.Name) + ".merged" + Path.GetExtension(primaryInput.Name));
    }

    /// <summary>
    /// What a run of separate files writes, by the rules <see cref="RunStandardObfuscationAsync"/> and the engine use: two or
    /// more existing C# files are one compilation (in the output folder or <c>obfy-src</c> beside the first), every other
    /// file is written alone (under its own name in the output folder, or as <c>name.obfuscated.ext</c> beside it).
    /// </summary>
    internal static IReadOnlyList<string> PlanStandardOutputs(FileInfo[] inputs, DirectoryInfo? output, ObfySettings settings)
    {
        RunPathGuard.NotePlanned();
        var planned = new List<string>();
        var present = inputs.Where(static input => input.Exists).ToList();
        var sources = present.Where(static input => IsSourceFile(input.FullName)).ToList();
        var compiledTogether = sources.Count >= 2;
        if (compiledTogether)
        {
            var folder = output?.FullName
                ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sources[0].FullName)) ?? ".", "obfy-src");
            planned.AddRange(SourceProcessor.PlanMultiFileOutputPaths([.. sources.Select(static s => s.FullName)], folder));
        }

        foreach (var input in present)
        {
            if (compiledTogether && IsSourceFile(input.FullName))
                continue;

            var written = output != null
                ? Path.Combine(output.FullName, input.Name)
                : ObfuscationService.GenerateOutputPath(input.FullName);
            planned.AddRange(IsAssemblyFile(written)
                ? RunPathGuard.WithCompanions(written, settings, cacheFile: true)
                : [written]);
        }

        return planned;
    }

    /// <summary>What a merge writes: the merged file, its packing files and its cache file.</summary>
    internal static IReadOnlyList<string> PlanMergeOutputs(FileInfo[] inputs, DirectoryInfo? output, ObfySettings settings)
    {
        RunPathGuard.NotePlanned();
        return [.. RunPathGuard.WithCompanions(MergeOutputPath(inputs, output), settings, cacheFile: true)];
    }

    /// <summary>
    /// What a closed set writes under <paramref name="outputDirectory"/>: each assembly under the engine's own name for it
    /// (a shared name goes into a folder of its own), or the single merged file when the set is merged.
    /// </summary>
    internal static IReadOnlyList<string> PlanClosedSetOutputs(
        IReadOnlyList<string> assemblyPaths, string outputDirectory, bool merged, ObfySettings settings)
    {
        RunPathGuard.NotePlanned();
        if (assemblyPaths.Count == 0)
            return [];

        if (merged)
            return [.. RunPathGuard.WithCompanions(Path.Combine(outputDirectory, Path.GetFileName(assemblyPaths[0])), settings, cacheFile: true)];

        var relative = ClosedSetProcessor.PlanRelativeOutputPaths(assemblyPaths);
        return [.. relative.SelectMany(name => RunPathGuard.WithCompanions(Path.Combine(outputDirectory, name), settings, cacheFile: false))];
    }

    /// <summary>
    /// The folder a closed set writes to when there is no <c>-o</c>: <c>obfy-out</c> beside the solution or project file,
    /// or beside the first assembly of a loose set.
    /// </summary>
    private static string DefaultClosedSetFolder(string firstPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(firstPath)) ?? Directory.GetCurrentDirectory(), "obfy-out");

    /// <summary>Prints each collision (the red error and one problem-matcher line) and says whether there was one.</summary>
    private static bool RefuseCollidingPaths(IReadOnlyList<PathCollision> collisions)
    {
        foreach (var collision in collisions)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(collision.Message)}[/]");
            WriteProblem(collision.File, "error", collision.Message);
        }

        return collisions.Count > 0;
    }

    private static async Task<bool> RunMergeObfuscationAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        ObfuscationRunOptions runOptions,
        Dictionary<string, string> allSymbols,
        List<(ObfuscationResult Result, ObfySettings Settings)> successfulResults,
        IObfuscationService service,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var outputPath = MergeOutputPath(inputs, output);

        var inputNames = string.Join(", ", inputs.Select(i => i.Name));
        AnsiConsole.MarkupLine($"[cyan]Merging assemblies:[/] {Markup.Escape(inputNames)}");

        if (dryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AnsiConsole.MarkupLine($"[yellow]Dry run:[/] Would merge and obfuscate {inputs.Length} assemblies");
            return false;
        }

        var failed = false;
        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Merging and obfuscating...", async ctx =>
            {
                var inputPaths = inputs.Select(i => i.FullName).ToArray();

                var result = await service.MergeAndObfuscateAsync(
                    inputPaths,
                    outputPath,
                    settings,
                    runOptions,
                    cancellationToken).ConfigureAwait(false);

                if (result.Success)
                {
                    DisplaySuccess($"Merged ({inputs.Length} assemblies)", result);
                    successfulResults.Add((result, settings));

                    foreach (var (key, value) in result.SymbolMap)
                    {
                        allSymbols[key] = value;
                    }
                }
                else
                {
                    DisplayError("Merge", result);
                    failed = true;
                }
            }).ConfigureAwait(false);
        return failed;
    }

    private static async Task<bool> RunStandardObfuscationAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        ObfuscationRunOptions runOptions,
        Dictionary<string, string> allSymbols,
        List<(ObfuscationResult Result, ObfySettings Settings)> successfulResults,
        IObfuscationService service,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var failed = false;
        await AnsiConsole.Progress()
            .AutoClear(false)
            .Columns(
                new TaskDescriptionColumn(),
                new ProgressBarColumn(),
                new PercentageColumn(),
                new SpinnerColumn())
            .StartAsync(async ctx =>
            {
                var presentSources = inputs
                    .Where(static input => IsSourceFile(input.FullName) && input.Exists)
                    .Select(static input => input.FullName)
                    .ToArray();
                if (presentSources.Length >= 2)
                {
                    var sourceTask = ctx.AddTask("[cyan]source files[/]");
                    if (dryRun)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnsiConsole.MarkupLine(
                            $"[yellow]Dry run:[/] Would obfuscate {presentSources.Length} source files as one compilation");
                    }
                    else
                    {
                        var combined = await service.ObfuscateSourcesAsync(
                            presentSources, output?.FullName, settings, cancellationToken).ConfigureAwait(false);
                        if (combined.Success)
                        {
                            DisplaySuccess($"{presentSources.Length} source files", combined);
                            successfulResults.Add((combined, settings));
                            foreach (var (key, value) in combined.SymbolMap)
                                allSymbols[key] = value;
                        }
                        else
                        {
                            DisplayError("source files", combined);
                            failed = true;
                        }
                    }

                    sourceTask.Increment(100);
                }

                foreach (var input in inputs)
                {
                    if (presentSources.Length >= 2 && IsSourceFile(input.FullName) && input.Exists)
                        continue;

                    var task = ctx.AddTask($"[cyan]{Markup.Escape(input.Name)}[/]");

                    if (!input.Exists)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnsiConsole.MarkupLine($"[red]File not found: {Markup.Escape(input.FullName)}[/]");
                        WriteProblem(input.FullName, "error", "File not found");
                        task.Increment(100);
                        failed = true;
                        continue;
                    }

                    var outputPath = output != null
                        ? Path.Combine(output.FullName, input.Name)
                        : null;

                    if (dryRun)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnsiConsole.MarkupLine($"[yellow]Dry run:[/] Would obfuscate {Markup.Escape(input.Name)}");
                        task.Increment(100);
                        continue;
                    }

                    var result = await service.ObfuscateAsync(
                        input.FullName,
                        outputPath,
                        settings,
                        runOptions,
                        cancellationToken).ConfigureAwait(false);

                    task.Increment(100);

                    if (result.Success)
                    {
                        DisplaySuccess(input.Name, result);
                        successfulResults.Add((result, settings));

                        foreach (var (key, value) in result.SymbolMap)
                        {
                            allSymbols[key] = value;
                        }
                    }
                    else
                    {
                        DisplayError(input.Name, result);
                        failed = true;
                    }
                }
            }).ConfigureAwait(false);
        return failed;
    }

    private static void DisplaySuccess(string fileName, ObfuscationResult result)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Metric")
            .AddColumn("Value");

        table.AddRow("Status", "[green]Success[/]");
        table.AddRow("File", Markup.Escape(fileName));
        table.AddRow("Output", Markup.Escape(result.OutputPath ?? "N/A"));
        table.AddRow("Duration", $"{result.ElapsedTime.TotalMilliseconds:F0}ms");

        if (result.Statistics.TotalTransformations > 0)
        {
            table.AddRow("Strings Encrypted", result.Statistics.StringsEncrypted.ToString());
            table.AddRow("Resources Encrypted", result.Statistics.ResourcesEncrypted.ToString());
            table.AddRow("Types Renamed", result.Statistics.TypesRenamed.ToString());
            table.AddRow("Methods Renamed", result.Statistics.MethodsRenamed.ToString());
            table.AddRow("Control Flow", result.Statistics.MethodsControlFlowObfuscated.ToString());
            table.AddRow("Protections", result.Statistics.ProtectionsApplied.ToString());
            table.AddRow("Metadata Removed", result.Statistics.MetadataItemsRemoved.ToString());
            table.AddRow("[bold]Total Transformations[/]", $"[bold]{result.Statistics.TotalTransformations}[/]");
        }

        AnsiConsole.Write(table);

        // Surface skipped items and warnings in normal output (not only in --report) so partial
        // protection or a protection that cannot take effect is never silently reported as success.
        if (result.SkippedItems.Count > 0)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {result.SkippedItems.Count} item(s) were skipped and left unobfuscated:[/]");
            foreach (var group in result.SkippedItems
                         .GroupBy(s => s.Details ?? s.Reason.ToString())
                         .OrderByDescending(g => g.Count()))
            {
                AnsiConsole.MarkupLine($"  [yellow]- {Markup.Escape(group.Key)}: {group.Count()}[/]");
            }
        }

        foreach (var warning in result.Warnings)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(warning)}[/]");
            WriteProblem(result.InputPath ?? fileName, "warning", warning);
        }
    }

    private static void DisplayError(string fileName, ObfuscationResult result)
    {
        AnsiConsole.MarkupLine($"[red]Failed to obfuscate {Markup.Escape(fileName)}[/]");
        AnsiConsole.MarkupLine($"[red]Error: {Markup.Escape(result.ErrorMessage ?? "")}[/]");
        WriteProblem(result.InputPath ?? fileName, "error", result.ErrorMessage ?? "Obfuscation failed.");

        if (result.Exception != null)
        {
            AnsiConsole.WriteException(result.Exception);
        }
    }

    private static void WriteWarning(string? file, string message)
    {
        AnsiConsole.MarkupLine($"[yellow]Warning: {Markup.Escape(message)}[/]");
        WriteProblem(file ?? "", "warning", message);
    }

    private static void WriteCancelled() => AnsiConsole.MarkupLine("[yellow]Cancelled[/]");

    private static void WriteProblem(string file, string severity, string message)
    {
        System.Console.WriteLine(ProblemMatcherLine.Format(file, severity, message));
    }

    private static async Task GenerateConfigAsync(
        FileInfo output, string level, bool force, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parsedLevel = ParseLevel(level);
        var settings = ObfySettings.ForLevel(parsedLevel);

        // A hand-edited obfy.json is easy to lose; replacing one takes --force.
        if (output.Exists && !force)
            throw new IOException($"{output.FullName} already exists. Use --force to overwrite it.");

        output.Directory?.Create();
        await File.WriteAllTextAsync(output.FullName, ConfigFileFormat.Serialize(settings), cancellationToken)
            .ConfigureAwait(false);

        AnsiConsole.MarkupLine($"[green]Configuration file created: {Markup.Escape(output.FullName)}[/]");
    }
}
