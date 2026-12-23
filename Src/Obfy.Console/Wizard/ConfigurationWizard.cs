using Obfy.Console.Wizard.Steps;
using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Spectre.Console;

namespace Obfy.Console.Wizard;

/// <summary>
/// Interactive configuration wizard orchestrator.
/// </summary>
public class ConfigurationWizard
{
    private readonly List<WizardStep> _quickModeSteps;
    private readonly List<WizardStep> _advancedModeSteps;

    public ConfigurationWizard()
    {
        _quickModeSteps =
        [
            new UseCaseStep(),
            new ProtectionLevelStep(),
            new OutputStep()
        ];

        _advancedModeSteps =
        [
            new ModeSelectionStep(),
            new UseCaseStep(),
            new ProtectionLevelStep(),
            new StringEncryptionStep(),
            new ControlFlowStep(),
            new SymbolRenamingStep(),
            new ProtectionStep(),
            new ExclusionStep(),
            new OutputStep()
        ];
    }

    /// <summary>
    /// Run the wizard.
    /// </summary>
    public async Task<int> RunAsync(FileInfo output, bool quickMode)
    {
        var context = new WizardContext
        {
            OutputFile = output,
            IsQuickMode = quickMode
        };

        // Show welcome banner
        ShowWelcome();

        // Get the steps based on mode
        List<WizardStep> steps;
        if (quickMode)
        {
            steps = _quickModeSteps;
        }
        else
        {
            // First step determines if user wants quick or advanced
            await _advancedModeSteps[0].ExecuteAsync(context).ConfigureAwait(false);
            if (context.Cancelled)
            {
                return 1;
            }

            steps = context.IsQuickMode ? _quickModeSteps : _advancedModeSteps.Skip(1).ToList();
        }

        // Execute steps
        return await RunStepsAsync(context, steps).ConfigureAwait(false);
    }

    internal async Task<int> RunStepsAsync(WizardContext context, IReadOnlyList<WizardStep> steps)
    {
        ObfySettings? presetBaseline = null;

        foreach (var step in steps)
        {
            if (step is OutputStep && presetBaseline is not null && !context.IsQuickMode)
                MarkCustomIfTechniqueChanged(presetBaseline, context.Settings);

            await step.ExecuteAsync(context).ConfigureAwait(false);

            if (context.Cancelled)
            {
                AnsiConsole.MarkupLine("[yellow]Wizard cancelled.[/]");
                return 1;
            }

            if (step is ProtectionLevelStep)
                presetBaseline = context.Settings.Clone();
        }

        if (presetBaseline is not null && !context.IsQuickMode)
            MarkCustomIfTechniqueChanged(presetBaseline, context.Settings);

        return 0;
    }

    private static void ShowWelcome()
    {
        AnsiConsole.Clear();
        AnsiConsole.Write(
            new FigletText("Obfy")
                .LeftJustified()
                .Color(Color.Cyan1));

        AnsiConsole.MarkupLine("[dim]Configuration Wizard[/]");
        AnsiConsole.WriteLine();
    }

    /// <summary>
    /// Generate the configuration JSON.
    /// </summary>
    public static async Task<bool> GenerateConfigAsync(WizardContext context)
    {
        // Apply use case defaults
        ApplyUseCaseDefaults(context);
        EnsureConsistentLevel(context.Settings);

        // Check for existing file
        while (context.OutputFile.Exists)
        {
            var overwrite = AnsiConsole.Confirm(
                $"[yellow]File '{Markup.Escape(context.OutputFile.Name)}' already exists. Overwrite?[/]",
                defaultValue: false);

            if (overwrite)
                break;

            var newPath = AnsiConsole.Ask<string>("Enter new file path:");
            if (string.IsNullOrWhiteSpace(newPath))
            {
                AnsiConsole.MarkupLine("[red]File path cannot be empty.[/]");
                continue;
            }

            try
            {
                context.OutputFile = new FileInfo(newPath.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                AnsiConsole.MarkupLine($"[red]Invalid file path: {Markup.Escape(ex.Message)}[/]");
                return false;
            }
        }

        // Same format as `obfy config generate`: enums as names, no nulls (the schema rejects both)
        var json = ConfigFileFormat.Serialize(context.Settings);

        try
        {
            // Ensure directory exists
            context.OutputFile.Directory?.Create();
            await File.WriteAllTextAsync(context.OutputFile.FullName, json).ConfigureAwait(false);

            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[green]Configuration saved to:[/] {Markup.Escape(context.OutputFile.FullName)}");
            AnsiConsole.WriteLine();

            // Show next steps
            AnsiConsole.MarkupLine("[dim]Next steps:[/]");
            AnsiConsole.MarkupLine($"  [cyan]obfy input.dll -c {Markup.Escape(context.OutputFile.Name)}[/]");
            AnsiConsole.WriteLine();

            return true;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Failed to write configuration: {Markup.Escape(ex.Message)}[/]");
            return false;
        }
    }

    /// <summary>
    /// Display a summary of the configuration.
    /// </summary>
    public static void DisplaySummary(WizardContext context)
    {
        EnsureConsistentLevel(context.Settings);

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[cyan]Configuration Summary[/]").LeftJustified());
        AnsiConsole.WriteLine();

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Setting")
            .AddColumn("Value");

        var s = context.Settings;

        table.AddRow("Level", s.Level.ToString());
        table.AddRow("String Encryption", FormatBool(s.StringEncryption.Enabled));
        table.AddRow("Control Flow", s.ControlFlow.Enabled ? $"Yes ({s.ControlFlow.Intensity}%)" : "No");
        table.AddRow("Symbol Renaming", FormatBool(s.SymbolRenaming.Enabled));
        table.AddRow("Anti-Debug", FormatBool(s.Protection.AntiDebug));
        table.AddRow("Anti-Tamper", FormatBool(s.Protection.AntiTamper.Enabled));
        table.AddRow("Anti-Decompiler", FormatBool(s.Protection.AntiDecompiler.Enabled));
        table.AddRow("Resource Encryption", FormatBool(s.ResourceEncryption.Enabled));
        table.AddRow("Constant Encryption", FormatBool(s.ConstantEncryption.Enabled));
        table.AddRow("Preserve Public API", FormatBool(s.SymbolRenaming.PreservePublicApi));
        table.AddRow("Preserve XAML", FormatBool(s.SymbolRenaming.PreserveXaml));
        table.AddRow("Runtime Profile", s.RuntimeProfile.ToString());
        if (s.Signing.Enabled)
            table.AddRow("Signing", Markup.Escape(s.Signing.KeyFile ?? "(enabled, no key file)"));

        if (s.Exclusions.Namespaces.Count > 0)
        {
            table.AddRow("Excluded Namespaces", Markup.Escape(string.Join(", ", s.Exclusions.Namespaces)));
        }

        AnsiConsole.Write(table);
    }

    private static string FormatBool(bool value) => value ? "[green]Yes[/]" : "[dim]No[/]";

    internal static void ApplyUseCaseDefaults(WizardContext context)
    {
        switch (context.UseCase)
        {
            case "Class Library / NuGet Package":
                if (context.PreservePublicApiChoice != false)
                    context.Settings.SymbolRenaming.PreservePublicApi = true;
                break;

            case "Desktop Application":
                context.Settings.SymbolRenaming.PreserveXaml = true;
                break;

            case "Blazor WebAssembly":
                context.Settings.RuntimeProfile = RuntimeProfile.BlazorWasm;
                break;

            case "MAUI / Mobile":
                context.Settings.SymbolRenaming.PreserveXaml = true;
                break;

            case "Game (Unity)":
                foreach (var ns in PlatformExclusions.UnityNamespaces)
                {
                    if (!context.Settings.Exclusions.Namespaces.Contains(ns))
                        context.Settings.Exclusions.Namespaces.Add(ns);
                }
                context.Settings.RuntimeProfile = RuntimeProfile.UnityIl2Cpp;
                break;

            case "Web Application (ASP.NET)":
                foreach (var attribute in PlatformExclusions.AspNetMvcAttributes)
                {
                    if (!context.Settings.Exclusions.Attributes.Contains(attribute))
                        context.Settings.Exclusions.Attributes.Add(attribute);
                }
                break;
        }

        // If marked as public API, preserve public names unless explicitly turned off.
        if (context.IsPublicApi && context.PreservePublicApiChoice != false)
        {
            context.Settings.SymbolRenaming.PreservePublicApi = true;
        }
    }

    /// <summary>
    /// Marks <see cref="ObfySettings.Level"/> as <see cref="ObfuscationLevel.Custom"/> whenever any
    /// technique option changed from the chosen <paramref name="baseline"/> preset during advanced wizard steps.
    /// </summary>
    internal static void MarkCustomIfTechniqueChanged(ObfySettings baseline, ObfySettings current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        if (current.Level == ObfuscationLevel.Custom)
            return;

        if (ObfyConfigLoader.DiffersFromPreset(current) || HasAdvancedTechniqueOptionDelta(baseline, current))
            current.Level = ObfuscationLevel.Custom;
    }

    private static void EnsureConsistentLevel(ObfySettings settings)
    {
        if (ObfyConfigLoader.DiffersFromPreset(settings))
            settings.Level = ObfuscationLevel.Custom;
    }

    private static bool HasAdvancedTechniqueOptionDelta(ObfySettings a, ObfySettings b) =>
        a.StringEncryption.Enabled != b.StringEncryption.Enabled
        || a.StringEncryption.Algorithm != b.StringEncryption.Algorithm
        || a.StringEncryption.EncryptConstantStrings != b.StringEncryption.EncryptConstantStrings
        || a.StringEncryption.EncryptResourceStrings != b.StringEncryption.EncryptResourceStrings
        || a.StringEncryption.MinStringLength != b.StringEncryption.MinStringLength
        || a.StringEncryption.InlineStrings != b.StringEncryption.InlineStrings
        || a.StringEncryption.CacheStrings != b.StringEncryption.CacheStrings
        || a.StringEncryption.UnmanagedStrings != b.StringEncryption.UnmanagedStrings
        || a.ControlFlow.Enabled != b.ControlFlow.Enabled
        || a.ControlFlow.Mode != b.ControlFlow.Mode
        || a.ControlFlow.Intensity != b.ControlFlow.Intensity
        || a.ControlFlow.OutlineMethods != b.ControlFlow.OutlineMethods
        || a.SymbolRenaming.Enabled != b.SymbolRenaming.Enabled
        || a.SymbolRenaming.Mode != b.SymbolRenaming.Mode
        || a.SymbolRenaming.RenameTypes != b.SymbolRenaming.RenameTypes
        || a.SymbolRenaming.RenameMethods != b.SymbolRenaming.RenameMethods
        || a.SymbolRenaming.RenameProperties != b.SymbolRenaming.RenameProperties
        || a.SymbolRenaming.RenameFields != b.SymbolRenaming.RenameFields
        || a.SymbolRenaming.RenameParameters != b.SymbolRenaming.RenameParameters
        || a.SymbolRenaming.RenameEvents != b.SymbolRenaming.RenameEvents
        || a.SymbolRenaming.RenameNamespaces != b.SymbolRenaming.RenameNamespaces
        || a.SymbolRenaming.OverloadInduction != b.SymbolRenaming.OverloadInduction
        || a.SymbolRenaming.RenameEntryPoint != b.SymbolRenaming.RenameEntryPoint
        || a.SymbolRenaming.RenameInternalVirtuals != b.SymbolRenaming.RenameInternalVirtuals
        || a.SymbolRenaming.RewriteXaml != b.SymbolRenaming.RewriteXaml
        || a.Protection.AntiDebug != b.Protection.AntiDebug
        || a.Protection.AntiDebugStealth != b.Protection.AntiDebugStealth
        || a.Protection.AntiTamper.Enabled != b.Protection.AntiTamper.Enabled
        || a.Protection.AntiTamper.CheckEntryPoint != b.Protection.AntiTamper.CheckEntryPoint
        || a.Protection.AntiTamper.CheckModuleInitializer != b.Protection.AntiTamper.CheckModuleInitializer
        || a.Protection.AntiTamper.VerifyInMemoryIl != b.Protection.AntiTamper.VerifyInMemoryIl
        || a.Protection.AntiDecompiler.Enabled != b.Protection.AntiDecompiler.Enabled
        || a.Protection.AntiDecompiler.InjectJunkTypes != b.Protection.AntiDecompiler.InjectJunkTypes
        || a.Protection.AntiDecompiler.AddSuppressIldasmAttribute != b.Protection.AntiDecompiler.AddSuppressIldasmAttribute
        || a.Protection.AntiDecompiler.AddDecoyAttributes != b.Protection.AntiDecompiler.AddDecoyAttributes
        || a.Protection.AntiDecompiler.JunkTypeCount != b.Protection.AntiDecompiler.JunkTypeCount
        || a.Protection.AntiDecompiler.JunkMethodsPerType != b.Protection.AntiDecompiler.JunkMethodsPerType
        || a.Protection.AntiDump != b.Protection.AntiDump
        || a.Protection.ReferenceProxy != b.Protection.ReferenceProxy
        || a.Protection.ProxyExternalCalls != b.Protection.ProxyExternalCalls
        || a.Protection.MethodEncryption != b.Protection.MethodEncryption
        || a.Protection.LazyMethodEncryption != b.Protection.LazyMethodEncryption
        || a.Protection.JitHookMethodEncryption != b.Protection.JitHookMethodEncryption
        || a.Protection.AntiMetadataAnalysis != b.Protection.AntiMetadataAnalysis
        || a.Protection.NativeOffload != b.Protection.NativeOffload
        || a.Metadata.RemoveDebugInfo != b.Metadata.RemoveDebugInfo
        || a.Metadata.RemoveAttributes != b.Metadata.RemoveAttributes
        || a.Metadata.StripDocumentation != b.Metadata.StripDocumentation
        || a.Metadata.StripAssemblyMetadata != b.Metadata.StripAssemblyMetadata
        || a.Metadata.StripParameterNames != b.Metadata.StripParameterNames
        || a.Metadata.PruneUnusedMetadata != b.Metadata.PruneUnusedMetadata
        || a.Metadata.StripNullabilityAttributes != b.Metadata.StripNullabilityAttributes
        || a.ResourceEncryption.Enabled != b.ResourceEncryption.Enabled
        || a.ResourceEncryption.Algorithm != b.ResourceEncryption.Algorithm
        || a.ConstantEncryption.Enabled != b.ConstantEncryption.Enabled
        || a.ConstantEncryption.Algorithm != b.ConstantEncryption.Algorithm
        || a.ConstantEncryption.EncryptIntegers != b.ConstantEncryption.EncryptIntegers
        || a.ConstantEncryption.EncryptLongs != b.ConstantEncryption.EncryptLongs
        || a.ConstantEncryption.EncryptFloats != b.ConstantEncryption.EncryptFloats
        || a.ConstantEncryption.EncryptDoubles != b.ConstantEncryption.EncryptDoubles
        || a.ConstantEncryption.IntegerThreshold != b.ConstantEncryption.IntegerThreshold
        || a.ConstantEncryption.LongThreshold != b.ConstantEncryption.LongThreshold
        || a.ConstantEncryption.SkipCommonFloats != b.ConstantEncryption.SkipCommonFloats
        || a.ConstantEncryption.SkipCommonDoubles != b.ConstantEncryption.SkipCommonDoubles
        || a.ConstantEncryption.EnableMbaExpressions != b.ConstantEncryption.EnableMbaExpressions
        || a.Virtualization.Enabled != b.Virtualization.Enabled
        || a.Packing.Enabled != b.Packing.Enabled
        || !string.Equals(a.Packing.HostPath, b.Packing.HostPath, StringComparison.Ordinal)
        || a.Packing.SelfContained != b.Packing.SelfContained
        || !string.Equals(a.Packing.RuntimeRoot, b.Packing.RuntimeRoot, StringComparison.Ordinal)
        || a.Incremental.Enabled != b.Incremental.Enabled;
}
