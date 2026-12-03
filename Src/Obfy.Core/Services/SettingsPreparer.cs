using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Clones, applies preset levels, validates, and applies runtime-profile gating to
/// <see cref="ObfySettings"/> without allocating throwaway pipeline contexts.
/// </summary>
internal static class SettingsPreparer
{
    /// <summary>
    /// Clones <paramref name="settings"/>, applies preset defaults unless <see cref="ObfuscationLevel.Custom"/>,
    /// and validates the result.
    /// </summary>
    public static bool TryCloneAndValidate(
        ObfySettings settings,
        ILogger logger,
        out ObfySettings? prepared,
        out string? errorMessage,
        out Exception? errorException)
    {
        try
        {
            var clone = settings.Clone();
            if (clone.Level != ObfuscationLevel.Custom)
                clone.ApplyLevel();
            clone.Validate();

            prepared = clone;
            errorMessage = null;
            errorException = null;
            return true;
        }
        catch (ValidationException ex)
        {
            logger.LogError("Invalid obfuscation settings ({ExceptionType})", ex.GetType().Name);
            prepared = null;
            errorMessage = $"Invalid settings: {ex.Message}";
            errorException = ex;
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Could not prepare obfuscation settings ({ExceptionType})", ex.GetType().Name);
            prepared = null;
            errorMessage = $"Invalid settings: {ex.Message}";
            errorException = ex;
            return false;
        }
    }

    /// <summary>
    /// Applies <see cref="RuntimeProfileGating"/> to <paramref name="settings"/> in place, logs each
    /// warning (safe fixed text, no user data), and returns the generated warnings.
    /// </summary>
    public static List<string> ApplyRuntimeProfileGating(ObfySettings settings, ILogger logger)
    {
        var warnings = new List<string>();
        RuntimeProfileGating.Apply(settings, warnings);
        foreach (var warning in warnings)
            logger.LogWarning("{Warning}", warning);

        return warnings;
    }

    /// <summary>
    /// Clones, validates, and runtime-profile-gates <paramref name="settings"/>, returning a failed
    /// <see cref="ObfuscationResult"/> on invalid configuration.
    /// </summary>
    public static bool TryPrepare(
        ObfySettings settings,
        ILogger logger,
        out ObfySettings? prepared,
        out List<string> gatingWarnings,
        out ObfuscationResult? failure)
    {
        if (!TryCloneAndValidate(settings, logger, out prepared, out var errorMessage, out var errorException))
        {
            gatingWarnings = [];
            failure = ObfuscationResult.Failed(errorMessage!, errorException);
            return false;
        }

        gatingWarnings = ApplyRuntimeProfileGating(prepared!, logger);
        failure = null;
        return true;
    }
}
