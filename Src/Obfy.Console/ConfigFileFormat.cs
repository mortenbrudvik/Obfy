using Obfy.Core.Models;
using Obfy.Core.Utilities;

namespace Obfy.Console;

/// <summary>
/// The one way the command line writes an <c>obfy.json</c> (<c>config generate</c> and the wizard): camelCase names,
/// enums as names and no nulls, so the file validates against the published schema, which rejects enum numbers
/// and <c>null</c> paths.
/// </summary>
internal static class ConfigFileFormat
{
    internal const string SchemaUrl = ObfyConfigSerializer.SchemaUrl;

    public static string Serialize(ObfySettings settings) =>
        ObfyConfigSerializer.Serialize(settings, includeSchema: true);
}
