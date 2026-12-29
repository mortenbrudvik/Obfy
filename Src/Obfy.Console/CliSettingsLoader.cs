using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Spectre.Console;

namespace Obfy.Console;

/// <summary>
/// Loads and merges CLI <see cref="ObfySettings"/> from <c>-c</c> config files, presets, and CLI flags,
/// and generates starter <c>obfy.json</c> files.
/// </summary>
internal static class CliSettingsLoader
{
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
        CancellationToken cancellationToken = default,
        DirectoryInfo? privatePdbDirectory = null)
    {
        ObfySettings settings;

        if (configFile != null)
        {
            if (!configFile.Exists)
                throw new FileNotFoundException($"Config file not found: {configFile.FullName}");

            var loaded = await ObfyConfigLoader.LoadFromFileAsync(
                configFile.FullName,
                requireKnownKey: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            settings = loaded.Settings;

            // Unknown keys are ignored by the reader (and allowed by the schema), so a typo would otherwise run
            // with the defaults and report success. Say so; the run itself is not stopped.
            foreach (var key in loaded.UnknownKeys)
            {
                onWarning?.Invoke(
                    $"Unknown configuration key '{key}' in {configFile.Name} was ignored. Check the spelling against the schema.");
            }

            // When any preset-governed flag differs from the declared preset, mark Custom so
            // ObfuscationService does not overwrite it via ApplyLevel(). Files that only customize
            // non-preset-governed properties (preservePublicApi, packing.rid, stringEncryption.algorithm, ...)
            // keep their preset level.
            if (ObfyConfigLoader.DiffersFromPreset(settings))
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
            || watermarkRequested || virtualize || incremental || privatePdbDirectory is not null;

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
        if (privatePdbDirectory is not null)
        {
            settings.Metadata.EmitPrivatePdb = true;
            settings.Metadata.PrivatePdbDirectory = privatePdbDirectory.FullName;
        }

        if (anyOverride)
            settings.Level = ObfuscationLevel.Custom;

        return settings;
    }

    internal static ObfuscationLevel ParseLevel(string level)
    {
        // TryParse alone accepts any number ("9"), which is not a level.
        if (!Enum.TryParse<ObfuscationLevel>(level, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new ArgumentException($"Unknown obfuscation level '{level}'. Valid values: minimal, standard, aggressive, custom.");
        }

        return parsed;
    }

    internal static async Task GenerateConfigAsync(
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
