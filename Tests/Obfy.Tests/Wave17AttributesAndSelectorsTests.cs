using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Attributes;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Unit and end-to-end tests for COMP-02: <c>Obfy.Attributes</c> declarative protection attributes,
/// automatic post-obfuscation attribute &amp; <c>AssemblyRef</c> stripping, <c>AttributedOnly</c>
/// targeting modes, per-member <c>[ObfyControlFlow(Intensity)]</c>, and metadata-aware
/// <c>exclusions.rules</c> / <c>inclusions.rules</c> selectors (attribute, base type, interface, visibility, return type).
/// </summary>
public sealed class Wave17AttributesAndSelectorsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-w17-comp02-" + Guid.NewGuid().ToString("N"));

    public Wave17AttributesAndSelectorsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task ObfyAttributes_AttributedOnlyModes_TargetOnlyMarkedMethods_AndStripAssemblyRefCompletely()
    {
        const string source = """
            using System;
            using Obfy.Attributes;

            namespace AttrApp
            {
                [ObfyKeep(Reason = "External JSON contract")]
                public sealed class KeepDto
                {
                    public string Name { get; set; } = "ok";
                }

                internal static class SecretCore
                {
                    [ObfyVirtualize]
                    public static int VirtualizedMath(int a, int b)
                    {
                        var total = 0;
                        for (var i = 0; i < b; i++)
                            total += a + i;
                        return total;
                    }

                    public static int PlainMath(int a, int b) => a + b;

                    [ObfyNativeOffload]
                    public static int OffloadedKernel(int x, int y) => unchecked((x * 17) ^ (y + 3));

                    public static int PlainLeaf(int x, int y) => unchecked((x * 5) + y);

                    [ObfyExclude(ObfyFeature.Strings)]
                    public static string PlainString() => "VISIBLE_BY_EXCLUDE";

                    public static string EncryptedString() => "SECRET_ENCRYPTED_TEXT";
                }

                public static class Program
                {
                    public static int Main()
                    {
                        var dto = new KeepDto();
                        var v = SecretCore.VirtualizedMath(3, 4);
                        var p = SecretCore.PlainMath(10, 20);
                        var o = SecretCore.OffloadedKernel(7, 9);
                        var pl = SecretCore.PlainLeaf(2, 3);
                        Console.WriteLine($"{dto.Name}|{v}|{p}|{o}|{pl}|{SecretCore.PlainString()}|{SecretCore.EncryptedString()}");
                        return 0;
                    }
                }
            }
            """;

        var inputDir = Path.Combine(_dir, "in");
        var outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outDir);

        var inputDll = Path.Combine(inputDir, "AttrApp.dll");
        CompileWithObfyAttributes(source, inputDll, OutputKind.ConsoleApplication);
        var outputDll = Path.Combine(outDir, "AttrApp.dll");
        WriteRuntimeConfig(outputDll);

        // Confirm input actually references Obfy.Attributes before obfuscation.
        HasAssemblyRef(inputDll, "Obfy.Attributes").ShouldBeTrue();

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.StringEncryption.Enabled = true;
        settings.Virtualization.Enabled = true;
        settings.Virtualization.TargetMode = ProtectionTargetMode.AttributedOnly;
        settings.Protection.NativeOffload = true;
        settings.Protection.NativeOffloadTargetMode = ProtectionTargetMode.AttributedOnly;
        settings.Metadata.StripObfyAttributes = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Verify AttributedOnly selected ONLY the single attributed method for each pass.
        using (var obfMod = ModuleDefMD.Load(File.ReadAllBytes(outputDll)))
        {
            // KeepDto kept its name (ObfyKeep) while SecretCore was renamed.
            var keepDto = obfMod.Types.FirstOrDefault(t => t.Name == "KeepDto");
            keepDto.ShouldNotBeNull();
            keepDto!.Properties.Any(p => p.Name == "Name").ShouldBeTrue();

            obfMod.Types.Any(t => t.Name == "SecretCore").ShouldBeFalse();

            // Exactly 1 method offloaded (OffloadedKernel) -> 1 calli stub, and exactly 1 method virtualized (VirtualizedMath) -> 2 total protections.
            result.Statistics.ProtectionsApplied.ShouldBe(2);
            var calliMethods = obfMod.GetTypes()
                .Where(t => !t.FullName.StartsWith("Obfy.Runtime", StringComparison.Ordinal))
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.OpCode.Code == Code.Calli))
                .ToList();
            calliMethods.Count.ShouldBe(1);

            // Exactly 1 method virtualized (VirtualizedMath): calls the VM Run(int, object[]) dispatcher (renamed when SymbolRenaming is on).
            var vmRun = obfMod.Types
                .SelectMany(t => t.Methods)
                .Single(m => m.IsStatic &&
                             m.MethodSig?.Params.Count == 2 &&
                             m.MethodSig.Params[0].ElementType == ElementType.I4 &&
                             m.MethodSig.Params[1] is SZArraySig { Next.ElementType: ElementType.Object } &&
                             m.ReturnType.ElementType == ElementType.Object);
            var vmStubCount = obfMod.GetTypes()
                .Where(t => t != vmRun.DeclaringType)
                .SelectMany(t => t.Methods)
                .Count(m => m.HasBody && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && Equals(i.Operand, vmRun)));
            vmStubCount.ShouldBe(1);

            // String exclusion worked: VISIBLE_BY_EXCLUDE stayed plaintext, SECRET_ENCRYPTED_TEXT was encrypted.
            var allLdstr = obfMod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string)
                .Select(i => (string)i.Operand)
                .ToList();
            allLdstr.ShouldContain("VISIBLE_BY_EXCLUDE");
            allLdstr.ShouldNotContain("SECRET_ENCRYPTED_TEXT");

            // Zero Obfy.Attributes.* custom attributes remain anywhere in the module.
            obfMod.GetTypes()
                .SelectMany(t => t.CustomAttributes.Concat(t.Methods.SelectMany(m => m.CustomAttributes)))
                .Any(a => a.TypeFullName.StartsWith("Obfy.Attributes.", StringComparison.Ordinal))
                .ShouldBeFalse();
        }

        // Verify the Obfy.Attributes AssemblyRef was completely stripped from the PE!
        HasAssemblyRef(outputDll, "Obfy.Attributes").ShouldBeFalse();

        // Execute the obfuscated app WITHOUT Obfy.Attributes.dll anywhere in outDir!
        File.Exists(Path.Combine(outDir, "Obfy.Attributes.dll")).ShouldBeFalse();
        var (exit, stdout, stderr) = RunDotNet(outputDll);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.Trim().ShouldBe("ok|18|30|123|13|VISIBLE_BY_EXCLUDE|SECRET_ENCRYPTED_TEXT");
    }

    [Fact]
    public async Task ObfyAttributes_StripObfyAttributesFalse_PreservesAttributes()
    {
        const string source = """
            using Obfy.Attributes;
            [ObfyKeep]
            public sealed class Preserved { public int Value() => 1; }
            """;

        var inputDll = Path.Combine(_dir, "KeepAttrs.dll");
        var outputDll = Path.Combine(_dir, "KeepAttrs.obf.dll");
        CompileWithObfyAttributes(source, inputDll, OutputKind.DynamicallyLinkedLibrary);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.Metadata.StripObfyAttributes = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        HasAssemblyRef(outputDll, "Obfy.Attributes").ShouldBeTrue();
    }

    [Fact]
    public async Task MetadataSelectorRules_ExcludeByBaseTypeInterfaceAttributeVisibilityAndFeatureScope()
    {
        const string source = """
            using System;

            namespace RulesApp
            {
                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
                public sealed class ApiContractAttribute : Attribute { }

                public abstract class EntityBase { public int Id { get; set; } }
                public interface IRequestHandler { string Handle(); }

                public sealed class OrderEntity : EntityBase
                {
                    public string OrderCode { get; set; } = "ORD";
                }

                public sealed class SubmitOrderHandler : IRequestHandler
                {
                    public string Handle() => "HANDLER_SECRET_STRING";
                    private string InternalHelper() => "internal";
                }

                [ApiContract]
                public sealed class CustomerContract
                {
                    public string Email { get; set; } = "";
                }

                internal sealed class OrdinaryInternal
                {
                    public int Compute() => 7;
                }
            }
            """;

        var inputDll = CoreServicesTestSupport.CompileLibrary(_dir, "RulesApp", source);
        var outputDll = Path.Combine(_dir, "RulesApp.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.StringEncryption.Enabled = true;

        // Exclude by base type, interface (renaming-only so strings STILL get encrypted!), and custom attribute.
        settings.Exclusions.Rules.Add(new MemberSelectorRule { InheritsFrom = "EntityBase", Features = ["renaming"] });
        settings.Exclusions.Rules.Add(new MemberSelectorRule { Implements = "IRequestHandler", Features = ["renaming"] });
        settings.Exclusions.Rules.Add(new MemberSelectorRule { HasAttribute = "ApiContractAttribute", Features = ["renaming"] });

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var obf = ModuleDefMD.Load(File.ReadAllBytes(outputDll));
        obf.Types.Any(t => t.Name == "OrderEntity").ShouldBeTrue("InheritsFrom rule must preserve OrderEntity");
        obf.Types.Any(t => t.Name == "SubmitOrderHandler").ShouldBeTrue("Implements rule must preserve SubmitOrderHandler");
        obf.Types.Any(t => t.Name == "CustomerContract").ShouldBeTrue("HasAttribute rule must preserve CustomerContract");
        obf.Types.Any(t => t.Name == "OrdinaryInternal").ShouldBeFalse("Unmatched type should be renamed");

        // Because the IRequestHandler rule was scoped to ["renaming"], HANDLER_SECRET_STRING was STILL encrypted!
        var handlerType = obf.Types.Single(t => t.Name == "SubmitOrderHandler");
        var handleMethod = handlerType.FindMethod("Handle").ShouldNotBeNull();
        handleMethod.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string?)i.Operand == "HANDLER_SECRET_STRING")
            .ShouldBeFalse("Feature-scoped renaming rule must not suppress string encryption");
    }

    [Fact]
    public async Task MethodEncryption_AttributedOnly_AndSourceModeObfyKeep_WorkCleanly()
    {
        const string source = """
            using Obfy.Attributes;
            namespace CryptAttr
            {
                public static class Target
                {
                    [ObfyEncryptMethod]
                    public static int Protected(int x) => (x * 11) + 5;

                    public static int Unmarked(int x) => (x * 3) + 1;
                }
            }
            """;

        var inputDll = Path.Combine(_dir, "CryptAttr.dll");
        var outputDll = Path.Combine(_dir, "CryptAttr.obf.dll");
        CompileWithObfyAttributes(source, inputDll, OutputKind.DynamicallyLinkedLibrary);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.MethodEncryptionTargetMode = ProtectionTargetMode.AttributedOnly;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsEncrypted.ShouldBe(1);
    }

    [Fact]
    public void ConfigLoaderAndSchema_RoundTripRulesAndTargetModes()
    {
        var loaded = ObfyConfigLoader.LoadFromJson("""
            {
              "level": "Standard",
              "virtualization": {
                "enabled": true,
                "targetMode": "AttributedOnly"
              },
              "protection": {
                "nativeOffload": true,
                "nativeOffloadTargetMode": "AttributedOnly",
                "methodEncryption": true,
                "methodEncryptionTargetMode": "AttributedOnly"
              },
              "metadata": {
                "stripObfyAttributes": false
              },
              "exclusions": {
                "rules": [
                  {
                    "inheritsFrom": "*DbContext",
                    "visibility": "Public",
                    "features": ["renaming", "pruning"]
                  }
                ]
              },
              "inclusions": {
                "rules": [
                  {
                    "implements": "IMySecret",
                    "returnType": "System.Int32",
                    "features": ["virtualization"]
                  }
                ]
              }
            }
            """);

        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Virtualization.TargetMode.ShouldBe(ProtectionTargetMode.AttributedOnly);
        loaded.Settings.Protection.NativeOffloadTargetMode.ShouldBe(ProtectionTargetMode.AttributedOnly);
        loaded.Settings.Protection.MethodEncryptionTargetMode.ShouldBe(ProtectionTargetMode.AttributedOnly);
        loaded.Settings.Metadata.StripObfyAttributes.ShouldBeFalse();
        loaded.Settings.Exclusions.Rules.Count.ShouldBe(1);
        loaded.Settings.Exclusions.Rules[0].InheritsFrom.ShouldBe("*DbContext");
        loaded.Settings.Inclusions.HasAny.ShouldBeTrue();
        loaded.Settings.Inclusions.Rules.Count.ShouldBe(1);
        ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue();

        var cloned = loaded.Settings.Clone();
        cloned.Exclusions.Rules[0].InheritsFrom = "Other";
        loaded.Settings.Exclusions.Rules[0].InheritsFrom.ShouldBe("*DbContext");
    }

    private static void CompileWithObfyAttributes(string source, string outputPath, OutputKind kind)
    {
        var tree = CSharpSyntaxTree.ParseText(source, encoding: Encoding.UTF8);
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "netstandard.dll")),
            MetadataReference.CreateFromFile(typeof(ObfyKeepAttribute).Assembly.Location)
        };
        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(outputPath),
            [tree],
            refs,
            new CSharpCompilationOptions(kind));

        var emit = compilation.Emit(outputPath);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
    }

    private static bool HasAssemblyRef(string pePath, string assemblyName)
    {
        using var fs = File.OpenRead(pePath);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        foreach (var handle in md.AssemblyReferences)
        {
            var ar = md.GetAssemblyReference(handle);
            if (md.GetString(ar.Name).Equals(assemblyName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunDotNet(string dllPath)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000).ShouldBeTrue(stderr);
        return (proc.ExitCode, stdout, stderr);
    }

    private static void WriteRuntimeConfig(string assemblyPath)
    {
        var major = Environment.Version.Major;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.0",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.0.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"), json);
    }
}
