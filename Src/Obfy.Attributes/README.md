# Obfy.Attributes

Declarative C# protection and exclusion attributes for [Obfy](https://github.com/mortenbrudvik/Obfy).

- Targets `netstandard2.0` with **zero dependencies** (.NET Framework 4.6.1+, .NET 6–11, Unity, MAUI, Blazor, NativeAOT).
- Stripped automatically during obfuscation (`metadata.stripObfyAttributes: true` by default), so `Obfy.Attributes.dll` does not need to be deployed with protected assemblies.

## Quick Example

```csharp
using Obfy.Attributes;

[ObfyKeep(Reason = "Serialized contract")]
public sealed class LicensePayload
{
    public string CustomerId { get; set; } = "";
}

internal static class LicenseValidator
{
    [ObfyVirtualize]
    public static bool Verify(string key) => !string.IsNullOrEmpty(key);

    [ObfyNativeOffload]
    public static int Mix(int a, int b) => (a * 31) ^ b;

    [ObfyEncryptMethod]
    public static byte[] Derive(byte[] seed) => seed;

    [ObfyControlFlow(Intensity = 100)]
    public static int Score(int x) => x > 0 ? x * 2 : -x;
}
```

Combine with `"targetMode": "AttributedOnly"` (`virtualization.targetMode`, `protection.nativeOffloadTargetMode`, or `protection.methodEncryptionTargetMode`) to apply heavy passes exclusively to attributed methods.
