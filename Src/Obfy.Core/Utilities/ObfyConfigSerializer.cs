using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Shared JSON options and <c>obfy.json</c> serialization used by both the CLI and the desktop app:
/// camelCase names, case-insensitive reads, enums as names, and nulls omitted on write so output
/// validates against the published JSON schema.
/// </summary>
public static class ObfyConfigSerializer
{
    public const string SchemaUrl = "https://raw.githubusercontent.com/mortenbrudvik/Obfy/main/schemas/obfy.schema.json";

    public static JsonSerializerOptions ReadOptions { get; } = CreateReadOptions();

    public static JsonSerializerOptions WriteOptions { get; } = new(ReadOptions)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Like <see cref="WriteOptions"/> but keeps <see langword="null"/> properties so callers merging
    /// into an existing config file know every property the typed settings model owns.
    /// </summary>
    public static JsonSerializerOptions KnownOptions { get; } = new(ReadOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>
    /// Serializes <paramref name="settings"/> as formatted <c>obfy.json</c>, optionally prepending
    /// the <c>$schema</c> property.
    /// </summary>
    public static string Serialize(ObfySettings settings, bool includeSchema = true)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var node = JsonSerializer.SerializeToNode(settings, WriteOptions)!.AsObject();
        if (includeSchema)
            node.Insert(0, "$schema", SchemaUrl);
        return node.ToJsonString(WriteOptions);
    }

    private static JsonSerializerOptions CreateReadOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            RespectRequiredConstructorParameters = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
