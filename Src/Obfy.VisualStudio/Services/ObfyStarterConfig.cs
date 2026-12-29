namespace Obfy.VisualStudio.Services;

/// <summary>
/// Produces a schema-linked starter <c>obfy.json</c> for Visual Studio solutions.
/// </summary>
public static class ObfyStarterConfig
{
    public const string DefaultJson = """
        {
          "$schema": "https://raw.githubusercontent.com/mortenbrudvik/Obfy/main/schemas/obfy.schema.json",
          "level": "Standard",
          "reproducible": false,
          "symbolRenaming": {
            "enabled": true,
            "preservePublicApi": true,
            "autoDetectFrameworks": true,
            "preserveInternalsVisibleTo": true
          },
          "stringEncryption": {
            "enabled": true,
            "algorithm": "Aes256"
          },
          "controlFlow": {
            "enabled": true
          },
          "metadata": {
            "removeDebugInfo": true,
            "stripObfyAttributes": true
          }
        }
        """;
}
