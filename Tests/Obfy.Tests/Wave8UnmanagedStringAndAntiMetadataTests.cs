using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using Xunit;

namespace Obfy.Tests;

public class Wave8UnmanagedStringAndAntiMetadataTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("ObfyWave8");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    #region Helpers

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "schemas", "obfy.schema.json")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        throw new InvalidOperationException("Could not locate repository root containing schemas/obfy.schema.json.");
    }

    private static void WriteRuntimeConfig(string assemblyPath)
    {
        var configPath = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");
        var version = Environment.Version;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{version.Major}}.{{version.Minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{version.Major}}.{{version.Minor}}.0"
                }
              }
            }
            """;
        File.WriteAllText(configPath, json);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunDotNetCapture(string exePath, string args = "")
    {
        WriteRuntimeConfig(exePath);
        var psi = new ProcessStartInfo("dotnet", string.IsNullOrEmpty(args) ? $"\"{exePath}\"" : $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000).ShouldBeTrue("Child process timed out.");
        return (proc.ExitCode, stdout, stderr);
    }

    private static T WithStreamLoadedAssembly<T>(string path, Func<Assembly, T> body)
    {
        var bytes = File.ReadAllBytes(path);
        var alc = new AssemblyLoadContext($"Wave8_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return body(alc.LoadFromStream(ms));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static byte[] BuildResources(params (string Key, object Value)[] entries)
    {
        using var ms = new MemoryStream();
        using (var writer = new ResourceWriter(ms))
        {
            foreach (var (key, value) in entries)
                writer.AddResource(key, value);
            writer.Generate();
        }
        return ms.ToArray();
    }

    private static string CompileLibraryWithResources(
        string dir,
        string assemblyName,
        string source,
        params ResourceDescription[] resources)
    {
        Directory.CreateDirectory(dir);
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var path = Path.Combine(dir, assemblyName + ".dll");
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs, manifestResources: resources);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static bool ContainsUtf16SubstringAnyAlignment(byte[] usBytes, string text)
    {
        if (usBytes.Length < text.Length * 2)
            return false;

        var even = Encoding.Unicode.GetString(usBytes);
        if (even.Contains(text, StringComparison.Ordinal))
            return true;

        if (usBytes.Length > 1)
        {
            var odd = Encoding.Unicode.GetString(usBytes, 1, usBytes.Length - 1);
            if (odd.Contains(text, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string FormatHexCodeUnits(string s)
    {
        var sb = new StringBuilder(s.Length * 5);
        for (var i = 0; i < s.Length; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append(((int)s[i]).ToString("X4"));
        }
        return sb.ToString();
    }

    #endregion

    #region Settings, Schema, Preset & Gating Contracts

    [Fact]
    public void Settings_UnmanagedStringsAndAntiMetadataAnalysis_DefaultsClonePresetAndConfigLoader()
    {
        var defaults = new ObfySettings();
        defaults.StringEncryption.UnmanagedStrings.ShouldBeFalse();
        defaults.Protection.AntiMetadataAnalysis.ShouldBeFalse();

        // All built-in presets keep both opt-in flags disabled and reset them on ApplyLevel().
        foreach (var preset in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var s = ObfySettings.ForLevel(preset);
            s.StringEncryption.UnmanagedStrings.ShouldBeFalse();
            s.Protection.AntiMetadataAnalysis.ShouldBeFalse();
            ObfyConfigLoader.DiffersFromPreset(s).ShouldBeFalse();

            s.StringEncryption.UnmanagedStrings = true;
            ObfyConfigLoader.DiffersFromPreset(s).ShouldBeTrue();
            s.ApplyLevel();
            s.StringEncryption.UnmanagedStrings.ShouldBeFalse();

            s.Protection.AntiMetadataAnalysis = true;
            ObfyConfigLoader.DiffersFromPreset(s).ShouldBeTrue();
            s.ApplyLevel();
            s.Protection.AntiMetadataAnalysis.ShouldBeFalse();
        }

        // Custom preserves both flags and Clone() copies independently.
        var custom = new ObfySettings { Level = ObfuscationLevel.Custom };
        custom.StringEncryption.UnmanagedStrings = true;
        custom.Protection.AntiMetadataAnalysis = true;
        custom.ApplyLevel();
        custom.StringEncryption.UnmanagedStrings.ShouldBeTrue();
        custom.Protection.AntiMetadataAnalysis.ShouldBeTrue();

        var cloned = custom.Clone();
        cloned.StringEncryption.UnmanagedStrings.ShouldBeTrue();
        cloned.Protection.AntiMetadataAnalysis.ShouldBeTrue();
        cloned.StringEncryption.UnmanagedStrings = false;
        cloned.Protection.AntiMetadataAnalysis = false;
        custom.StringEncryption.UnmanagedStrings.ShouldBeTrue();
        custom.Protection.AntiMetadataAnalysis.ShouldBeTrue();

        // Config loader accepts both properties cleanly without unknown-key warnings.
        const string json = """
            {
              "level": "Custom",
              "stringEncryption": {
                "enabled": true,
                "unmanagedStrings": true
              },
              "protection": {
                "antiMetadataAnalysis": true
              }
            }
            """;
        var loaded = ObfyConfigLoader.LoadFromJson(json, requireKnownKey: true);
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.StringEncryption.UnmanagedStrings.ShouldBeTrue();
        loaded.Settings.Protection.AntiMetadataAnalysis.ShouldBeTrue();
    }

    [Fact]
    public void Schema_ContainsUnmanagedStringsAndAntiMetadataAnalysisWithBooleanDefaultFalse()
    {
        var schemaPath = Path.Combine(FindRepoRoot(), "schemas", "obfy.schema.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var rootProps = doc.RootElement.GetProperty("properties");

        var strSection = rootProps.GetProperty("stringEncryption");
        strSection.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
        var unmanagedProp = strSection.GetProperty("properties").GetProperty("unmanagedStrings");
        unmanagedProp.GetProperty("type").GetString().ShouldBe("boolean");
        unmanagedProp.GetProperty("default").GetBoolean().ShouldBeFalse();

        var protSection = rootProps.GetProperty("protection");
        protSection.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
        var antiMetaProp = protSection.GetProperty("properties").GetProperty("antiMetadataAnalysis");
        antiMetaProp.GetProperty("type").GetString().ShouldBe("boolean");
        antiMetaProp.GetProperty("default").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public void RuntimeProfileGating_DisablesUnmanagedStringsAndAntiMetadata_OnNonDefaultProfiles(RuntimeProfile profile)
    {
        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.UnmanagedStrings = true;
        settings.Protection.AntiMetadataAnalysis = true;

        var warnings = new List<string>();
        RuntimeProfileGating.Apply(settings, warnings);

        settings.StringEncryption.UnmanagedStrings.ShouldBeFalse();
        settings.Protection.AntiMetadataAnalysis.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("Unmanaged string decryption disabled", StringComparison.OrdinalIgnoreCase));
        warnings.ShouldContain(w => w.Contains("Anti-metadata analysis disabled", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region OBF-042 Part 1: UnmanagedStrings Mode

    [Fact]
    public async Task UnmanagedStrings_EmitsHasFieldRvaPointersAndMaterializesAsciiAndUtf16_WithoutLdstrOrUsEntries()
    {
        var longAscii = new string('Q', 4500);
        var longUnicode = new string('\u03A9', 4300);

        var source = $$"""
            using System;
            using System.Text;

            public static class UnmanagedStrApp
            {
                public static string AsciiSecret() => "Wave8-Ascii-Secret-Token";
                public static string AsciiDup() => "Wave8-Ascii-Secret-Token";
                public static string SingleChar() => "Z";
                public static string UnicodeAndEmoji() => "Wave8-Unicode-\u03A9-\u65E5\u672C\u8A9E-\U0001F680";
                public static string EmbeddedNul() => "Wave8-Nul\0Middle\0End";
                public static string LoneSurrogates() => "Wave8-Surrogate-\uD800-High-\uDC00-Low";
                public static string HugeAscii() => "{{longAscii}}";
                public static string HugeUnicode() => "{{longUnicode}}";

                public static int Main(string[] args)
                {
                    Console.WriteLine(AsciiSecret());
                    Console.WriteLine(AsciiDup());
                    Console.WriteLine(SingleChar());
                    Console.WriteLine(UnicodeAndEmoji());
                    Console.WriteLine("LEN_NUL=" + EmbeddedNul().Length.ToString());
                    Console.WriteLine("NUL_AT_9=" + ((int)EmbeddedNul()[9]).ToString());
                    Console.WriteLine("LEN_SUR=" + LoneSurrogates().Length.ToString());
                    Console.WriteLine("SUR_HI=" + ((int)LoneSurrogates()[16]).ToString("X4"));
                    Console.WriteLine("SUR_LO=" + ((int)LoneSurrogates()[23]).ToString("X4"));
                    Console.WriteLine("LEN_HUGE_A=" + HugeAscii().Length.ToString());
                    Console.WriteLine("LEN_HUGE_U=" + HugeUnicode().Length.ToString());
                    Console.WriteLine("HUGE_U_CHK=" + ((int)HugeUnicode()[4299]).ToString("X4"));
                    return AsciiSecret() == "Wave8-Ascii-Secret-Token" && AsciiDup() == AsciiSecret() ? 0 : 1;
                }
            }
            """;

        var inputExe = CoreServicesTestSupport.CompileExe(_dir, "UnmanagedStrProbe", source);
        var outputExe = Path.Combine(_dir, "UnmanagedStrProbe.obf.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        settings.StringEncryption.UnmanagedStrings = true;
        settings.StringEncryption.InlineStrings = true; // UnmanagedStrings must win when both are set.
        settings.StringEncryption.MinStringLength = 1;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputExe, outputExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBeGreaterThanOrEqualTo(14);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(outputExe)))
        {
            // Zero central _s AES <StringDecryptor> and zero <StrInline*> types.
            mod.Types.Any(t => t.Name == "<StringDecryptor>").ShouldBeFalse();
            mod.Types.Any(t => t.Name.String.StartsWith("<StrInline", StringComparison.Ordinal)).ShouldBeFalse();

            var helperType = mod.Types.Single(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<UnmanagedStr>");
            var blobType = helperType.NestedTypes.Single(t => t.Name.String == "<UnmanagedBlob>");
            var rvaField = helperType.Fields.Single(f => f.Name.String == "_rva");
            rvaField.HasFieldRVA.ShouldBeTrue();
            rvaField.FieldType.ToTypeDefOrRef().ShouldBe(blobType);
            rvaField.InitialValue.ShouldNotBeNull();
            rvaField.InitialValue!.Length.ShouldBeGreaterThan(0);

            var decodeAscii = helperType.FindMethod("DecodeAscii")!;
            var decodeUtf16 = helperType.FindMethod("DecodeUtf16")!;
            decodeAscii.ShouldNotBeNull();
            decodeUtf16.ShouldNotBeNull();
            (decodeAscii.ImplAttributes & dnlib.DotNet.MethodImplAttributes.NoInlining)
                .ShouldBe(dnlib.DotNet.MethodImplAttributes.NoInlining);
            (decodeUtf16.ImplAttributes & dnlib.DotNet.MethodImplAttributes.NoInlining)
                .ShouldBe(dnlib.DotNet.MethodImplAttributes.NoInlining);

            // Zero RuntimeHelpers.InitializeArray anywhere in <UnmanagedStr>.
            helperType.Methods.SelectMany(m => m.Body.Instructions)
                .Any(i => i.Operand is IMethod mRef && mRef.Name.String == "InitializeArray")
                .ShouldBeFalse();

            // DecodeAscii uses ldsflda _rva, localloc, and String::.ctor(sbyte*).
            var asciiIns = decodeAscii.Body.Instructions;
            asciiIns.Any(i => i.OpCode == OpCodes.Localloc).ShouldBeTrue();
            asciiIns.Any(i => i.OpCode == OpCodes.Ldsflda && Equals(i.Operand, rvaField)).ShouldBeTrue();
            asciiIns.Any(i =>
                i.OpCode == OpCodes.Newobj &&
                i.Operand is IMethod ctor &&
                ctor.Name == ".ctor" &&
                ctor.DeclaringType.FullName == "System.String" &&
                ctor.MethodSig.Params.Count == 1 &&
                ctor.MethodSig.Params[0].FullName == "System.SByte*").ShouldBeTrue();

            // DecodeUtf16 uses ldsflda _rva, localloc, and String::.ctor(char*, int, int).
            var utf16Ins = decodeUtf16.Body.Instructions;
            utf16Ins.Any(i => i.OpCode == OpCodes.Localloc).ShouldBeTrue();
            utf16Ins.Any(i => i.OpCode == OpCodes.Ldsflda && Equals(i.Operand, rvaField)).ShouldBeTrue();
            utf16Ins.Any(i =>
                i.OpCode == OpCodes.Newobj &&
                i.Operand is IMethod ctor &&
                ctor.Name == ".ctor" &&
                ctor.DeclaringType.FullName == "System.String" &&
                ctor.MethodSig.Params.Count == 3 &&
                ctor.MethodSig.Params[0].FullName == "System.Char*").ShouldBeTrue();

            // Verify zero plaintext ldstr in user methods and zero target strings in #US stream.
            var appType = mod.Types.Single(t => t.Name == "UnmanagedStrApp");
            foreach (var m in appType.Methods.Where(m => m.HasBody))
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse($"{m.Name} still contains ldstr");

            // Check routing: AsciiSecret -> DecodeAscii, EmbeddedNul & LoneSurrogates & UnicodeAndEmoji -> DecodeUtf16.
            appType.FindMethod("AsciiSecret")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && Equals(i.Operand, decodeAscii)).ShouldBeTrue();
            appType.FindMethod("EmbeddedNul")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && Equals(i.Operand, decodeUtf16)).ShouldBeTrue();
            appType.FindMethod("LoneSurrogates")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && Equals(i.Operand, decodeUtf16)).ShouldBeTrue();

            var usBytes = mod.Metadata.USStream.CreateReader().ToArray();
            ContainsUtf16SubstringAnyAlignment(usBytes, "Wave8-Ascii-Secret-Token").ShouldBeFalse();
            ContainsUtf16SubstringAnyAlignment(usBytes, "Wave8-Unicode").ShouldBeFalse();
            ContainsUtf16SubstringAnyAlignment(usBytes, "Wave8-Nul").ShouldBeFalse();
            ContainsUtf16SubstringAnyAlignment(usBytes, "Wave8-Surrogate").ShouldBeFalse();
            ContainsUtf16SubstringAnyAlignment(usBytes, "QQQQQQQQ").ShouldBeFalse();
        }

        // Verify disk execution via real `dotnet exec` child process.
        var (exitCode, stdout, stderr) = RunDotNetCapture(outputExe);
        exitCode.ShouldBe(0, $"stderr: {stderr}");
        stdout.ShouldContain("Wave8-Ascii-Secret-Token");
        stdout.ShouldContain("LEN_NUL=20");
        stdout.ShouldContain("NUL_AT_9=0");
        stdout.ShouldContain("LEN_SUR=28");
        stdout.ShouldContain("SUR_HI=D800");
        stdout.ShouldContain("SUR_LO=DC00");
        stdout.ShouldContain("LEN_HUGE_A=4500");
        stdout.ShouldContain("LEN_HUGE_U=4300");
        stdout.ShouldContain("HUGE_U_CHK=03A9");

        // Verify AssemblyLoadContext.LoadFromStream returns exact char-for-char strings (including lone surrogates & NUL).
        WithStreamLoadedAssembly(outputExe, asm =>
        {
            var t = asm.GetType("UnmanagedStrApp")!;
            ((string)t.GetMethod("AsciiSecret")!.Invoke(null, null)!).ShouldBe("Wave8-Ascii-Secret-Token");
            ((string)t.GetMethod("AsciiDup")!.Invoke(null, null)!).ShouldBe("Wave8-Ascii-Secret-Token");
            ((string)t.GetMethod("SingleChar")!.Invoke(null, null)!).ShouldBe("Z");
            ((string)t.GetMethod("UnicodeAndEmoji")!.Invoke(null, null)!).ShouldBe("Wave8-Unicode-\u03A9-\u65E5\u672C\u8A9E-\U0001F680");
            ((string)t.GetMethod("EmbeddedNul")!.Invoke(null, null)!).ShouldBe("Wave8-Nul\0Middle\0End");
            var sur = (string)t.GetMethod("LoneSurrogates")!.Invoke(null, null)!;
            FormatHexCodeUnits(sur).ShouldBe(FormatHexCodeUnits("Wave8-Surrogate-\uD800-High-\uDC00-Low"));
            ((string)t.GetMethod("HugeAscii")!.Invoke(null, null)!).ShouldBe(longAscii);
            ((string)t.GetMethod("HugeUnicode")!.Invoke(null, null)!).ShouldBe(longUnicode);
            return 0;
        });
    }

    [Fact]
    public async Task UnmanagedStrings_CombinedWithAntiTamperConstantEncryptionControlFlowAndRenaming_ExecutesCleanlyAndDetectedByGuard()
    {
        const string source = """
            using System;

            public static class HardenedUnmanagedApp
            {
                public static string Greet(int branch)
                {
                    return branch switch
                    {
                        1 => "Hardened-Branch-Alpha-42",
                        2 => "Hardened-Branch-\u03B2-Nul\0Tail",
                        _ => "Hardened-Branch-Default"
                    };
                }

                public static int Main(string[] args)
                {
                    var a = Greet(1);
                    var b = Greet(2);
                    var c = Greet(0);
                    Console.WriteLine(a + "|" + b.Length.ToString() + "|" + ((int)b[21]).ToString() + "|" + c);
                    return a == "Hardened-Branch-Alpha-42" && b == "Hardened-Branch-\u03B2-Nul\0Tail" ? 0 : 2;
                }
            }
            """;

        var inputExe = CoreServicesTestSupport.CompileExe(_dir, "HardenedUnmanagedApp", source);
        var outputExe = Path.Combine(_dir, "HardenedUnmanagedApp.obf.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.UnmanagedStrings = true;
        settings.StringEncryption.MinStringLength = 1;
        settings.ConstantEncryption.Enabled = true;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.SymbolRenaming.Enabled = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputExe, outputExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(outputExe)))
        {
            // Helper type was renamed & obfuscated, zero unrenamed <UnmanagedStr> remains, and guard detects structural shape.
            mod.Types.Any(t => t.FullName == "Obfy.Runtime.<UnmanagedStr>").ShouldBeFalse();
            ProtectedInputGuard.ContainsInjectedHelpers(mod).ShouldBeTrue();

            var usBytes = mod.Metadata.USStream.CreateReader().ToArray();
            ContainsUtf16SubstringAnyAlignment(usBytes, "Hardened-Branch-Alpha-42").ShouldBeFalse();
            ContainsUtf16SubstringAnyAlignment(usBytes, "Hardened-Branch-Default").ShouldBeFalse();

            var entryType = mod.EntryPoint!.DeclaringType!;
            foreach (var m in entryType.Methods.Where(m => m.HasBody))
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();

            foreach (var type in mod.GetTypes())
            {
                // ConstantEncryption runs after StringEncryption and injects <ConstantDecryptor>, whose
                // guard clause legitimately carries "Invalid XOR payload or key.".
                var isConstantDecryptor =
                    type.Fields.Any(f => f.FieldType.FullName == "System.Int32[]") &&
                    type.Fields.Any(f => f.FieldType.FullName == "System.Int64[]") &&
                    type.Fields.Any(f => f.FieldType.FullName == "System.Double[]");

                foreach (var m in type.Methods.Where(m => m.HasBody))
                {
                    foreach (var ins in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr))
                    {
                        isConstantDecryptor.ShouldBeTrue($"Unexpected ldstr '{ins.Operand}' in {type.FullName}::{m.Name}");
                        ins.Operand.ShouldBe("Invalid XOR payload or key.");
                    }
                }
            }
        }

        var (exitCode, stdout, stderr) = RunDotNetCapture(outputExe);
        exitCode.ShouldBe(0, $"stderr: {stderr}");
        stdout.ShouldContain("Hardened-Branch-Alpha-42|26|0|Hardened-Branch-Default");

        WithStreamLoadedAssembly(outputExe, asm =>
        {
            var entry = asm.EntryPoint!;
            var rc = (int)entry.Invoke(null, [Array.Empty<string>()])!;
            rc.ShouldBe(0);
            return 0;
        });
    }

    [Fact]
    public async Task UnmanagedStrings_PreservesEncryptResourceStrings_WithoutCentralArrayStringTable()
    {
        const string source = """
            using System.Reflection;
            using System.Resources;

            public static class UnmanagedResReader
            {
                public static string GetCodeString() => "Unmanaged-IL-Literal-77";

                public static string GetResourceString()
                {
                    var rm = new ResourceManager("Wave8Res.Strings", Assembly.GetExecutingAssembly());
                    return rm.GetString("Banner") ?? string.Empty;
                }
            }
            """;

        var resBytes = BuildResources(("Banner", "Wave8-Secret-Resource-Value"));
        var resDesc = new ResourceDescription("Wave8Res.Strings.resources", () => new MemoryStream(resBytes), isPublic: true);
        var inputDll = CompileLibraryWithResources(_dir, "UnmanagedWithRes", source, resDesc);
        var outputDll = Path.Combine(_dir, "UnmanagedWithRes.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.UnmanagedStrings = true;
        settings.StringEncryption.EncryptResourceStrings = true;
        settings.StringEncryption.MinStringLength = 1;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(outputDll)))
        {
            mod.Types.Any(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<UnmanagedStr>").ShouldBeTrue();
            var resDecryptor = mod.Types.Single(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<StringDecryptor>");
            // Resource-only helper must NOT carry an IL _s byte[][] table.
            resDecryptor.Fields.Any(f => f.FieldType.FullName == "System.Byte[][]").ShouldBeFalse();

            var readerType = mod.Types.Single(t => t.Name == "UnmanagedResReader");
            foreach (var m in readerType.Methods.Where(m => m.HasBody))
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();
        }

        WithStreamLoadedAssembly(outputDll, asm =>
        {
            var t = asm.GetType("UnmanagedResReader")!;
            ((string)t.GetMethod("GetCodeString")!.Invoke(null, null)!).ShouldBe("Unmanaged-IL-Literal-77");
            ((string)t.GetMethod("GetResourceString")!.Invoke(null, null)!).ShouldBe("Wave8-Secret-Resource-Value");
            return 0;
        });
    }

    [Fact]
    public async Task UnmanagedStrings_CombinedWithVirtualizationPendingFallback_DecodesDroppedAndVirtualStringsCleanly()
    {
        const string source = """
            public static class UnmanagedVmComboLib
            {
                public static void Noop() { }
                public static string DroppedAscii() => "Dropped-Unmanaged-Ascii-String";
                public static string DroppedUtf16() => "Dropped-Unmanaged-\u03A9-Nul\0Tail";
                public static string VirtualizedString() => "Vm-Pool-Retained-String";
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "UnmanagedVmFallback", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var lib = module.Types.Single(t => t.Name == "UnmanagedVmComboLib");
        var noop = lib.FindMethod("Noop")!;
        var droppedAscii = lib.FindMethod("DroppedAscii")!;
        var droppedUtf16 = lib.FindMethod("DroppedUtf16")!;

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.UnmanagedStrings = true;
        settings.StringEncryption.MinStringLength = 1;
        settings.Virtualization.Enabled = true;

        var context = PipelineContext.ForAssembly(module, settings);
        (await new Obfy.Core.Obfuscators.Assembly.StringEncryptionObfuscator(
            NullLogger<Obfy.Core.Obfuscators.Assembly.StringEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        // All string-bearing methods were selected for VM, so no <UnmanagedStr> is registered yet.
        module.Types.Any(t => t.Name.String == "<UnmanagedStr>").ShouldBeFalse();

        // Inflate DroppedAscii and DroppedUtf16 past VM u16 branch limit so EncodeFinal drops them into PendingFallback.
        foreach (var m in new[] { droppedAscii, droppedUtf16 })
        {
            var orig = m.Body.Instructions.ToList();
            var inflated = new CilBody { InitLocals = m.Body.InitLocals, MaxStack = 8 };
            inflated.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            inflated.Instructions.Add(Instruction.Create(OpCodes.Brfalse, orig[0]));
            for (var i = 0; i < 25_000; i++)
                inflated.Instructions.Add(Instruction.Create(OpCodes.Call, noop));
            foreach (var instr in orig)
                inflated.Instructions.Add(instr);
            inflated.UpdateInstructionOffsets();
            m.Body = inflated;
        }

        var vmResult = await new Obfy.Core.Obfuscators.Assembly.VirtualizationObfuscator(
            NullLogger<Obfy.Core.Obfuscators.Assembly.VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        vmResult.Success.ShouldBeTrue(vmResult.ErrorMessage);

        var unmanagedHelper = module.Types.Single(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<UnmanagedStr>");
        unmanagedHelper.FindMethod("DecodeAscii")!.IsNoInlining.ShouldBeTrue();
        unmanagedHelper.FindMethod("DecodeUtf16")!.IsNoInlining.ShouldBeTrue();
        droppedAscii.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();
        droppedUtf16.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();

        var outputDll = Path.Combine(_dir, "UnmanagedVmFallback.obf.dll");
        module.Write(outputDll);

        WithStreamLoadedAssembly(outputDll, asm =>
        {
            var t = asm.GetType("UnmanagedVmComboLib")!;
            ((string)t.GetMethod("DroppedAscii")!.Invoke(null, null)!).ShouldBe("Dropped-Unmanaged-Ascii-String");
            ((string)t.GetMethod("DroppedUtf16")!.Invoke(null, null)!).ShouldBe("Dropped-Unmanaged-\u03A9-Nul\0Tail");
            ((string)t.GetMethod("VirtualizedString")!.Invoke(null, null)!).ShouldBe("Vm-Pool-Retained-String");
            return 0;
        });
    }

    #endregion

    #region OBF-042 Part 2: AntiMetadataAnalysis PE Post-Processor

    private static void AssertAntiMetadataPeMutations(byte[] peBytes)
    {
        peBytes[0].ShouldBe((byte)'M');
        peBytes[1].ShouldBe((byte)'Z');

        var eLfanew = (int)BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(0x3C));
        eLfanew.ShouldBeGreaterThan(0x40);

        // DOS stub text ("This program cannot be run in DOS mode") is scrubbed with >= 0x80 noise.
        var stubSpan = peBytes.AsSpan(0x40, eLfanew - 0x40);
        Encoding.ASCII.GetString(peBytes, 0, eLfanew).ShouldNotContain("DOS mode");
        foreach (var b in stubSpan)
            b.ShouldBeGreaterThanOrEqualTo((byte)0x80);

        // COFF timestamps / symbol fields and OptionalHeader LinkerVersion are zeroed.
        BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(eLfanew + 8)).ShouldBe(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(eLfanew + 12)).ShouldBe(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(eLfanew + 16)).ShouldBe(0u);
        var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(eLfanew + 6));
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(eLfanew + 20));
        var opt = eLfanew + 24;
        peBytes[opt + 2].ShouldBe((byte)0);
        peBytes[opt + 3].ShouldBe((byte)0);

        // Section names randomized (no standard .text/.reloc/.sdata).
        var sectionStart = opt + sizeOfOptional;
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < numberOfSections; i++)
        {
            var rawName = peBytes.AsSpan(sectionStart + i * 40, 8);
            var nul = rawName.IndexOf((byte)0);
            var name = Encoding.ASCII.GetString(nul >= 0 ? rawName[..nul] : rawName);
            if (string.Equals(name, ".rsrc", StringComparison.OrdinalIgnoreCase))
                continue;

            var isStandard = string.Equals(name, ".text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".reloc", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".sdata", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".rdata", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".data", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".bss", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".idata", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ".edata", StringComparison.OrdinalIgnoreCase);
            isStandard.ShouldBeFalse($"Unexpected standard section name: {name}");
            name.ShouldStartWith(".");
            seenNames.Add(name).ShouldBeTrue();
        }

        // Extra non-standard CLI metadata stream present and BSJB version trailing padding scrubbed.
        using (var peReader = new PEReader(new MemoryStream(peBytes, writable: false)))
        {
            peReader.HasMetadata.ShouldBeTrue();
            var mdBlock = peReader.GetMetadata();
            mdBlock.Length.ShouldBeGreaterThan(20);
            var mr = peReader.GetMetadataReader();
            mr.IsAssembly.ShouldBeTrue();
            mr.GetAssemblyDefinition().Name.IsNil.ShouldBeFalse();
        }

        using var mod = ModuleDefMD.Load(peBytes);
        var bsjbOffset = (int)mod.Metadata.MetadataHeader.StartOffset;
        BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(bsjbOffset)).ShouldBe(0x424A5342u);
        var verLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(bsjbOffset + 12));
        var verSpan = peBytes.AsSpan(bsjbOffset + 16, verLen);
        var verNul = verSpan.IndexOf((byte)0);
        verNul.ShouldBeGreaterThan(0);
        if (verNul + 1 < verSpan.Length)
        {
            for (var k = verNul + 1; k < verSpan.Length; k++)
                verSpan[k].ShouldNotBe((byte)0);
        }

        var standardStreams = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "#~", "#-", "#Strings", "#US", "#GUID", "#Blob", "#Pdb", "#JTD"
        };
        var streamNames = mod.Metadata.AllStreams.Select(s => s.Name).ToList();
        streamNames.ShouldContain(name => name.StartsWith("#", StringComparison.Ordinal) && !standardStreams.Contains(name));
    }

    [Fact]
    public async Task AntiMetadataAnalysis_Standalone_HardensPeAndCliMetadata_AndExecutesCleanly()
    {
        const string source = """
            using System;

            public static class AntiMetaProbe
            {
                public static int Main()
                {
                    Console.WriteLine("WAVE8_ANTIMETA_OK");
                    return 0;
                }
            }
            """;

        var inputExe = CoreServicesTestSupport.CompileExe(_dir, "AntiMetaProbe", source);
        var outputExe = Path.Combine(_dir, "AntiMetaProbe.obf.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiMetadataAnalysis = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputExe, outputExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThanOrEqualTo(1);
        result.Warnings.ShouldNotContain(ObfuscationWarnings.NoTransformations);

        AssertAntiMetadataPeMutations(File.ReadAllBytes(outputExe));

        var (exitCode, stdout, stderr) = RunDotNetCapture(outputExe);
        exitCode.ShouldBe(0, $"stderr: {stderr}");
        stdout.ShouldContain("WAVE8_ANTIMETA_OK");

        WithStreamLoadedAssembly(outputExe, asm =>
        {
            ((int)asm.EntryPoint!.Invoke(null, null)!).ShouldBe(0);
            return 0;
        });
    }

    [Fact]
    public async Task AntiMetadataAnalysis_CombinedWithMethodEncryptionAntiTamperAndStrongName_RunsAndVerifiesSignature()
    {
        const string source = """
            using System;

            public static class AntiMetaSignedApp
            {
                private static string Secret() => "Signed-AntiMeta-Tamper-Ok";

                public static int Main()
                {
                    Console.WriteLine(Secret());
                    return 0;
                }
            }
            """;

        var inputExe = CoreServicesTestSupport.CompileExe(_dir, "AntiMetaSignedApp", source);
        var outputExe = Path.Combine(_dir, "AntiMetaSignedApp.obf.exe");
        var snkPath = CoreServicesTestSupport.WriteSnk(Path.Combine(_dir, "wave8.snk"));

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.UnmanagedStrings = true;
        settings.StringEncryption.MinStringLength = 1;
        settings.Protection.MethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiMetadataAnalysis = true;
        settings.Signing.Enabled = true;
        settings.Signing.KeyFile = snkPath;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputExe, outputExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var peBytes = File.ReadAllBytes(outputExe);
        AssertAntiMetadataPeMutations(peBytes);

        using (var mod = ModuleDefMD.Load(peBytes))
        {
            mod.IsStrongNameSigned.ShouldBeTrue();
        }

        var (exitCode, stdout, stderr) = RunDotNetCapture(outputExe);
        exitCode.ShouldBe(0, $"stderr: {stderr}");
        stdout.ShouldContain("Signed-AntiMeta-Tamper-Ok");
    }

    [Fact]
    public async Task AntiMetadataPePostProcessor_RejectsOutOfBoundsVersionLen_AndSkipsRecoveredWebcilMetadata()
    {
        // 1. Out-of-bounds BSJB versionLen (> mdSize - 16) must not corrupt trailing bytes past metadata directory.
        const string source = """
            public static class BoundsProbe
            {
                public static int Ping() => 42;
            }
            """;
        var inputDll = CoreServicesTestSupport.CompileLibrary(_dir, "BoundsProbe", source);
        var peBytes = File.ReadAllBytes(inputDll);

        using (var peReader = new PEReader(new MemoryStream(peBytes, writable: false)))
        {
            var mdOffset = peReader.PEHeaders.MetadataStartOffset;
            var mdSize = peReader.PEHeaders.MetadataSize;
            // Corrupt versionLen to (mdSize - 8), which passes > mdSize but violates > mdSize - 16.
            var bogusLen = (uint)(mdSize - 8);
            var mutated = (byte[])peBytes.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(mdOffset + 12), bogusLen);

            var trailingMarker = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
            var tailStart = mdOffset + mdSize - 4;
            trailingMarker.CopyTo(mutated.AsSpan(tailStart));

            var tempPe = Path.Combine(_dir, "corrupt-verlen.dll");
            File.WriteAllBytes(tempPe, mutated);
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.AntiMetadataAnalysis = true;
            using var mod = ModuleDefMD.Load(peBytes);
            var ctx = PipelineContext.ForAssembly(mod, settings);
            new AntiMetadataPePostProcessor().Process(tempPe, ctx);

            var after = File.ReadAllBytes(tempPe);
            after.AsSpan(tailStart, 4).ToArray().ShouldBe(trailingMarker);
        }

        // 2. Webcil assembly saved through a fresh PipelineContext (without WebcilMetadata pre-populated)
        //    still recovers WebcilMetadataByModule and skips AntiMetadataPePostProcessor.
        var webcilBytes = WebcilContainer.Wrap(peBytes, new WebcilMetadata());
        var inputWasm = Path.Combine(_dir, "BoundsProbe.wasm");
        var outputWasm = Path.Combine(_dir, "BoundsProbe.obf.wasm");
        await File.WriteAllBytesAsync(inputWasm, webcilBytes);

        var processor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var loadSettings = CoreServicesTestSupport.AllOff();
        loadSettings.RuntimeProfile = RuntimeProfile.BlazorWasm;
        var loadedCtx = await processor.LoadAsync(inputWasm, loadSettings);
        loadedCtx.WebcilMetadata.ShouldNotBeNull();

        var freshSettings = CoreServicesTestSupport.AllOff();
        freshSettings.Protection.AntiMetadataAnalysis = true;
        var freshCtx = PipelineContext.ForAssembly(loadedCtx.Module!, freshSettings);
        freshCtx.WebcilMetadata.ShouldBeNull();

        await processor.SaveAsync(freshCtx, outputWasm);
        freshCtx.WebcilMetadata.ShouldNotBeNull();
        freshCtx.Statistics.ProtectionsApplied.ShouldBe(0);
        WebcilContainer.IsWebcilWasm(await File.ReadAllBytesAsync(outputWasm)).ShouldBeTrue();
    }

    #endregion
}
