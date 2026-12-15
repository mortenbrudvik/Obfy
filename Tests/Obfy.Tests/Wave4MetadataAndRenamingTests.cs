using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave4MetadataAndRenamingTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave4a");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Helpers

    private string CompileAssembly(
        string source,
        string assemblyName,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        NullableContextOptions nullableOptions = NullableContextOptions.Enable,
        params string[] referencePaths)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .Concat(referencePaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(kind, nullableContextOptions: nullableOptions));

        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var path = Path.Combine(_dir, assemblyName + ext);
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> body, params string[] preloadPaths)
    {
        var alc = new AssemblyLoadContext($"wave4a-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            foreach (var preload in preloadPaths)
                alc.LoadFromAssemblyPath(preload);
            return body(alc.LoadFromAssemblyPath(path));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void WriteRuntimeConfig(string exePath)
    {
        var configPath = Path.ChangeExtension(exePath, ".runtimeconfig.json");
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

    private static (int ExitCode, string StdOut, string StdErr) RunProcessCapture(string exePath, string args = "")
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

    #endregion

    #region Settings, ConfigLoader & Report Contracts

    [Fact]
    public void Settings_Wave4Flags_DefaultToFalse_CloneCleanly_AndResetOnPreset()
    {
        var defaults = new ObfySettings();
        defaults.Metadata.StripParameterNames.ShouldBeFalse();
        defaults.Metadata.PruneUnusedMetadata.ShouldBeFalse();
        defaults.Metadata.StripNullabilityAttributes.ShouldBeFalse();
        defaults.SymbolRenaming.RenameEntryPoint.ShouldBeFalse();
        defaults.SymbolRenaming.RenameInternalVirtuals.ShouldBeFalse();
        defaults.Protection.AntiTamper.VerifyInMemoryIl.ShouldBeFalse();

        foreach (var level in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var preset = ObfySettings.ForLevel(level);
            preset.Metadata.StripParameterNames.ShouldBeFalse();
            preset.Metadata.PruneUnusedMetadata.ShouldBeFalse();
            preset.Metadata.StripNullabilityAttributes.ShouldBeFalse();
            preset.SymbolRenaming.RenameEntryPoint.ShouldBeFalse();
            preset.SymbolRenaming.RenameInternalVirtuals.ShouldBeFalse();
            preset.Protection.AntiTamper.VerifyInMemoryIl.ShouldBeFalse();
        }

        var custom = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Metadata =
            {
                StripParameterNames = true,
                PruneUnusedMetadata = true,
                StripNullabilityAttributes = true
            },
            SymbolRenaming =
            {
                RenameEntryPoint = true,
                RenameInternalVirtuals = true
            },
            Protection =
            {
                AntiTamper = { VerifyInMemoryIl = true }
            }
        };

        var clone = custom.Clone();
        clone.Metadata.StripParameterNames.ShouldBeTrue();
        clone.Metadata.PruneUnusedMetadata.ShouldBeTrue();
        clone.Metadata.StripNullabilityAttributes.ShouldBeTrue();
        clone.SymbolRenaming.RenameEntryPoint.ShouldBeTrue();
        clone.SymbolRenaming.RenameInternalVirtuals.ShouldBeTrue();
        clone.Protection.AntiTamper.VerifyInMemoryIl.ShouldBeTrue();

        // Custom ApplyLevel keeps all opt-in flags.
        clone.ApplyLevel();
        clone.Metadata.StripParameterNames.ShouldBeTrue();
        clone.Metadata.PruneUnusedMetadata.ShouldBeTrue();
        clone.Metadata.StripNullabilityAttributes.ShouldBeTrue();
        clone.SymbolRenaming.RenameEntryPoint.ShouldBeTrue();
        clone.SymbolRenaming.RenameInternalVirtuals.ShouldBeTrue();
        clone.Protection.AntiTamper.VerifyInMemoryIl.ShouldBeTrue();

        // Non-Custom ApplyLevel resets all 6 opt-in flags to false.
        clone.Level = ObfuscationLevel.Aggressive;
        clone.ApplyLevel();
        clone.Metadata.StripParameterNames.ShouldBeFalse();
        clone.Metadata.PruneUnusedMetadata.ShouldBeFalse();
        clone.Metadata.StripNullabilityAttributes.ShouldBeFalse();
        clone.SymbolRenaming.RenameEntryPoint.ShouldBeFalse();
        clone.SymbolRenaming.RenameInternalVirtuals.ShouldBeFalse();
        clone.Protection.AntiTamper.VerifyInMemoryIl.ShouldBeFalse();

        // Original remains isolated.
        custom.Metadata.StripParameterNames.ShouldBeTrue();
        custom.Metadata.PruneUnusedMetadata.ShouldBeTrue();
        custom.Metadata.StripNullabilityAttributes.ShouldBeTrue();
        custom.SymbolRenaming.RenameEntryPoint.ShouldBeTrue();
        custom.SymbolRenaming.RenameInternalVirtuals.ShouldBeTrue();
        custom.Protection.AntiTamper.VerifyInMemoryIl.ShouldBeTrue();
    }

    [Theory]
    [InlineData("minimal")]
    [InlineData("standard")]
    [InlineData("aggressive")]
    public void ObfyConfigLoader_PresetWithWave4OptInFlags_PreservesFlags_HasNoUnknownKeys_AndMarksDiffersFromPreset(string level)
    {
        var cases = new (string Fragment, Func<ObfySettings, bool> Read)[]
        {
            (""" "metadata": { "stripParameterNames": true } """, s => s.Metadata.StripParameterNames),
            (""" "metadata": { "pruneUnusedMetadata": true } """, s => s.Metadata.PruneUnusedMetadata),
            (""" "metadata": { "stripNullabilityAttributes": true } """, s => s.Metadata.StripNullabilityAttributes),
            (""" "symbolRenaming": { "renameEntryPoint": true } """, s => s.SymbolRenaming.RenameEntryPoint),
            (""" "symbolRenaming": { "renameInternalVirtuals": true } """, s => s.SymbolRenaming.RenameInternalVirtuals),
            (""" "protection": { "antiTamper": { "verifyInMemoryIl": true } } """, s => s.Protection.AntiTamper.VerifyInMemoryIl)
        };

        foreach (var (fragment, read) in cases)
        {
            var json = $$"""{ "level": "{{level}}", {{fragment}} }""";
            var loaded = ObfyConfigLoader.LoadFromJson(json);

            loaded.UnknownKeys.ShouldBeEmpty();
            read(loaded.Settings).ShouldBeTrue($"Expected {fragment} under '{level}'.");
            ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue(
                $"Expected DiffersFromPreset=true for {fragment} under '{level}'.");
        }
    }

    [Fact]
    public void ReportService_BuildReport_SetsMetadataRemovalEnabled_ForEachNewMetadataOption()
    {
        var html = new HtmlReportGenerator(NullLogger<HtmlReportGenerator>.Instance);
        var json = new JsonReportGenerator(NullLogger<JsonReportGenerator>.Instance);
        var reportService = new ReportService(NullLogger<ReportService>.Instance, html, json);

        foreach (var configure in new Action<MetadataSettings>[]
                 {
                     m => m.StripParameterNames = true,
                     m => m.PruneUnusedMetadata = true,
                     m => m.StripNullabilityAttributes = true
                 })
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Metadata.RemoveDebugInfo = false;
            settings.Metadata.RemoveAttributes = false;
            settings.Metadata.StripDocumentation = false;
            settings.Metadata.StripAssemblyMetadata = false;
            configure(settings.Metadata);

            var result = ObfuscationResult.Successful(new ObfuscationStatistics { MetadataItemsRemoved = 1 });
            var report = reportService.BuildReport(result, settings);

            report.SettingsUsed.MetadataRemovalEnabled.ShouldBeTrue();
        }
    }

    #endregion

    #region OBF-012: StripNullabilityAttributes Split

    [Theory]
    [InlineData(ObfuscationLevel.Standard)]
    [InlineData(ObfuscationLevel.Aggressive)]
    public async Task Obf012_PresetsPreserveNullabilityAttributes_WhileRemoveAttributesStripsCompilerGenerated(ObfuscationLevel level)
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using System.Diagnostics;
            using System.Runtime.CompilerServices;

            public class NullableHost
            {
                public string? NullableProp { get; set; }

                [DebuggerStepThrough]
                [CompilerGenerated]
                public List<string?> Transform(string? input, out string? echoed)
                {
                    echoed = input;
                    return [input];
                }
            }
            """;

        var input = CompileAssembly(source, $"NullPreserve_{level}");
        var preset = ObfySettings.ForLevel(level);
        preset.Metadata.StripNullabilityAttributes.ShouldBeFalse();

        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Metadata = preset.Metadata.Clone()
        });

        var result = await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var allAttrNames = CollectAllAttributeFullNames(module);
        allAttrNames.ShouldNotContain("System.Runtime.CompilerServices.CompilerGeneratedAttribute");
        allAttrNames.ShouldNotContain("System.Diagnostics.DebuggerStepThroughAttribute");
        allAttrNames.ShouldContain(a =>
            a == "System.Runtime.CompilerServices.NullableAttribute" ||
            a == "System.Runtime.CompilerServices.NullableContextAttribute");
    }

    [Fact]
    public async Task Obf012_StripNullabilityAttributesTrue_StripsNullableAndNullableContext_AndRunsCleanly()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;

            public interface INullableContract<T> where T : class?
            {
                string? Echo(T? value);
            }

            public class NullableConsumer : INullableContract<string?>
            {
                public string? Field;

                [CompilerGenerated]
                public string? Echo(string? value) => value is null ? null : value + "!";

                public List<string?> Wrap(string? item) => [item];
            }
            """;

        var input = CompileAssembly(source, "NullStrip");
        var output = Path.Combine(_dir, "NullStrip.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Metadata.RemoveAttributes = false;
            settings.Metadata.StripNullabilityAttributes = true;

            var obfuscator = new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance);
            obfuscator.IsEnabled(settings).ShouldBeTrue();

            var result = await obfuscator.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MetadataItemsRemoved.ShouldBeGreaterThan(0);

            var allAttrNames = CollectAllAttributeFullNames(module);
            allAttrNames.ShouldNotContain("System.Runtime.CompilerServices.NullableAttribute");
            allAttrNames.ShouldNotContain("System.Runtime.CompilerServices.NullableContextAttribute");
            // RemoveAttributes = false keeps CompilerGeneratedAttribute.
            allAttrNames.ShouldContain("System.Runtime.CompilerServices.CompilerGeneratedAttribute");

            module.Write(output);
        }

        var outputResult = WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("NullableConsumer")!;
            var instance = Activator.CreateInstance(t)!;
            return (string?)t.GetMethod("Echo")!.Invoke(instance, ["ok"]);
        });
        outputResult.ShouldBe("ok!");
    }

    private static List<string> CollectAllAttributeFullNames(ModuleDef module)
    {
        var names = new List<string>();
        names.AddRange(module.CustomAttributes.Select(a => a.TypeFullName));
        if (module.Assembly is not null)
            names.AddRange(module.Assembly.CustomAttributes.Select(a => a.TypeFullName));

        foreach (var type in module.GetTypes())
        {
            names.AddRange(type.CustomAttributes.Select(a => a.TypeFullName));
            foreach (var iface in type.Interfaces)
                names.AddRange(iface.CustomAttributes.Select(a => a.TypeFullName));
            foreach (var gp in type.GenericParameters)
            {
                names.AddRange(gp.CustomAttributes.Select(a => a.TypeFullName));
                foreach (var c in gp.GenericParamConstraints)
                    names.AddRange(c.CustomAttributes.Select(a => a.TypeFullName));
            }
            foreach (var f in type.Fields)
                names.AddRange(f.CustomAttributes.Select(a => a.TypeFullName));
            foreach (var p in type.Properties)
                names.AddRange(p.CustomAttributes.Select(a => a.TypeFullName));
            foreach (var e in type.Events)
                names.AddRange(e.CustomAttributes.Select(a => a.TypeFullName));
            foreach (var m in type.Methods)
            {
                names.AddRange(m.CustomAttributes.Select(a => a.TypeFullName));
                foreach (var pd in m.ParamDefs)
                    names.AddRange(pd.CustomAttributes.Select(a => a.TypeFullName));
                foreach (var gp in m.GenericParameters)
                {
                    names.AddRange(gp.CustomAttributes.Select(a => a.TypeFullName));
                    foreach (var c in gp.GenericParamConstraints)
                        names.AddRange(c.CustomAttributes.Select(a => a.TypeFullName));
                }
            }
        }

        return names;
    }

    #endregion

    #region OBF-044: StripParameterNames & PruneUnusedMetadata

    [Fact]
    public async Task Obf044_StripParameterNames_ClearsInternalParams_PreservesPublicVirtualInterfaceCtorAndXaml()
    {
        const string source = """
            using System.Reflection;

            public interface IContract
            {
                int Execute(int contractParam);
            }

            public class PublicApiHost
            {
                public PublicApiHost(int ctorParam) { }

                public int PublicMethod(int publicParam, string labelParam) => Helper(publicParam, labelParam);

                private int Helper(int secretInt, string secretText) => secretInt + secretText.Length;
            }

            internal class InternalWorker : IContract
            {
                public InternalWorker(int internalCtorParam) { }

                public int Execute(int contractParam) => contractParam + 1;

                public virtual int VirtualWork(int virtualParam) => virtualParam + 2;

                internal int InternalMethod(int alpha, string beta) => alpha + beta.Length;
            }

            [Obfuscation(Exclude = true)]
            internal class ExcludedWorker
            {
                internal int Keep(int keptParam) => keptParam;
            }

            internal class OrdersViewModel
            {
                internal void LoadOrders(int xamlParam) { }
            }
            """;

        var input = CompileAssembly(source, "StripParamsLib");
        var output = Path.Combine(_dir, "StripParamsLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.PreservePublicApi = true;
            settings.Metadata.StripParameterNames = true;

            var obfuscator = new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance);
            obfuscator.IsEnabled(settings).ShouldBeTrue();

            var result = await obfuscator.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MetadataItemsRemoved.ShouldBe(4); // secretInt, secretText, alpha, beta

            var publicHost = module.Types.Single(t => t.Name == "PublicApiHost");
            publicHost.FindMethod("PublicMethod")!.ParamDefs
                .Where(p => p.Sequence > 0)
                .Select(p => p.Name.String)
                .ShouldBe(["publicParam", "labelParam"]);
            publicHost.FindMethod(".ctor")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("ctorParam");
            publicHost.FindMethod("Helper")!.ParamDefs
                .Where(p => p.Sequence > 0)
                .ShouldAllBe(p => string.IsNullOrEmpty(p.Name.String));

            var internalWorker = module.Types.Single(t => t.Name == "InternalWorker");
            internalWorker.FindMethod(".ctor")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("internalCtorParam");
            internalWorker.FindMethod("Execute")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("contractParam");
            internalWorker.FindMethod("VirtualWork")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("virtualParam");
            internalWorker.FindMethod("InternalMethod")!.ParamDefs
                .Where(p => p.Sequence > 0)
                .ShouldAllBe(p => string.IsNullOrEmpty(p.Name.String));

            var contract = module.Types.Single(t => t.Name == "IContract");
            contract.FindMethod("Execute")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("contractParam");

            var excluded = module.Types.Single(t => t.Name == "ExcludedWorker");
            excluded.FindMethod("Keep")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("keptParam");

            var vm = module.Types.Single(t => t.Name == "OrdersViewModel");
            vm.FindMethod("LoadOrders")!.ParamDefs.Single(p => p.Sequence > 0).Name.String.ShouldBe("xamlParam");

            module.Write(output);
        }

        // Verify runtime behavior and cleared reflection ParameterInfo.Name on reloaded PE.
        using (var reloaded = ModuleDefMD.Load(output))
        {
            var internalWorker = reloaded.Types.Single(t => t.Name == "InternalWorker");
            internalWorker.FindMethod("InternalMethod")!.ParamDefs
                .Where(p => p.Sequence > 0)
                .ShouldAllBe(p => string.IsNullOrEmpty(p.Name.String));
        }

        var sum = WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("PublicApiHost")!;
            var inst = Activator.CreateInstance(t, 1)!;
            return (int)t.GetMethod("PublicMethod")!.Invoke(inst, [10, "abc"])!;
        });
        sum.ShouldBe(13);
    }

    [Fact]
    public async Task Obf044_PruneUnusedMetadata_Executable_RemovesDeadInternalTypesAndMethods_KeepsRoots_AndRunsIdentically()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Reflection;

            public static class Program
            {
                public static int Main()
                {
                    try
                    {
                        var v = LiveService.Run();
                        var g = new LiveGenericBox<int>(v).GetValue();
                        var n = LiveOuter.LiveNested.Compute();
                        Console.WriteLine($"ok:{g}:{n}");
                        return 0;
                    }
                    catch (LiveException ex)
                    {
                        Console.WriteLine(ex.Message);
                        return 1;
                    }
                }
            }

            internal static class LiveService
            {
                public static int Run() => UsedPrivate(20);
                private static int UsedPrivate(int x) => x + 1;
                private static int DeadPrivateMethod() => 999;
                internal static int DeadInternalMethod() => 888;
            }

            internal sealed class LiveGenericBox<T>
            {
                private readonly T _value;
                public LiveGenericBox(T value) => _value = value;
                public T GetValue() => _value;
                private void DeadGenericMethod() { }
            }

            internal class LiveException : Exception
            {
                public LiveException(string msg) : base(msg) { }
            }

            internal static class LiveOuter
            {
                internal static class LiveNested
                {
                    public static int Compute() => 7;
                }

                internal static class DeadNested
                {
                    public static int Unused() => 123;
                }
            }

            internal class DeadInternalClass
            {
                public int DeadWork(int a) => a * 2;
                internal class DeadDeepNested
                {
                    public void Nope() { }
                }
            }

            [Serializable]
            internal class AttributedKeepClass
            {
                public int Marker => 1;
            }

            [Obfuscation(Exclude = true)]
            internal class ExcludedKeepClass
            {
                public int Keep() => 2;
            }

            internal class KeptViewModel
            {
                internal int UnusedCommand() => 3;
            }

            internal interface IKeptMarkerInterface { }
            internal enum KeptEnum { Zero = 0 }
            internal class KeptException : Exception { }
            internal class KeptCustomAttribute : Attribute { }
            internal delegate int KeptDelegate(int x);
            """;

        var input = CompileAssembly(source, "PruneExe", OutputKind.ConsoleApplication);
        var output = Path.Combine(_dir, "PruneExe.obf.exe");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.Metadata.PruneUnusedMetadata = true;
        settings.SymbolRenaming.PreservePublicApi = false;

        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MetadataItemsRemoved.ShouldBeGreaterThan(0);

        using (var module = ModuleDefMD.Load(output))
        {
            var typeNames = module.GetTypes().Select(t => t.Name.String).ToHashSet(StringComparer.Ordinal);
            typeNames.ShouldNotContain("DeadInternalClass");
            typeNames.ShouldNotContain("DeadDeepNested");
            typeNames.ShouldNotContain("DeadNested");

            typeNames.ShouldContain("Program");
            typeNames.ShouldContain("LiveService");
            typeNames.ShouldContain("LiveGenericBox`1");
            typeNames.ShouldContain("LiveOuter");
            typeNames.ShouldContain("LiveNested");
            typeNames.ShouldContain("AttributedKeepClass");
            typeNames.ShouldContain("ExcludedKeepClass");
            typeNames.ShouldContain("KeptViewModel");
            typeNames.ShouldContain("IKeptMarkerInterface");
            typeNames.ShouldContain("KeptEnum");
            typeNames.ShouldContain("KeptException");
            typeNames.ShouldContain("KeptCustomAttribute");
            typeNames.ShouldContain("KeptDelegate");

            var liveService = module.Types.Single(t => t.Name == "LiveService");
            liveService.Methods.Select(m => m.Name.String).ShouldContain("Run");
            liveService.Methods.Select(m => m.Name.String).ShouldContain("UsedPrivate");
            liveService.Methods.Select(m => m.Name.String).ShouldNotContain("DeadPrivateMethod");
            liveService.Methods.Select(m => m.Name.String).ShouldNotContain("DeadInternalMethod");

            var box = module.Types.Single(t => t.Name == "LiveGenericBox`1");
            box.Methods.Select(m => m.Name.String).ShouldContain("GetValue");
            box.Methods.Select(m => m.Name.String).ShouldNotContain("DeadGenericMethod");
        }

        var (exitCode, stdout, stderr) = RunProcessCapture(output);
        exitCode.ShouldBe(0, stderr);
        stdout.Trim().ShouldBe("ok:21:7");
    }

    [Fact]
    public async Task Obf044_PruneUnusedMetadata_Library_PreservesPublicApiEvenWhenPreservePublicApiIsFalse()
    {
        const string source = """
            #nullable enable
            public class PublicLibraryApi
            {
                public int Calculate(int x) => UsedHelper(x);
                protected int ProtectedEntry(int x) => x + 5;
                private int UsedHelper(int x) => x + 10;
                private int DeadPrivateHelper() => 77;
                internal int DeadInternalHelper() => 88;
            }

            internal class DeadInternalType
            {
                public int DeadMethod() => 99;
            }
            """;

        var input = CompileAssembly(source, "PruneLib");
        var output = Path.Combine(_dir, "PruneLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.PreservePublicApi = false;
            settings.Metadata.PruneUnusedMetadata = true;

            var result = await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MetadataItemsRemoved.ShouldBe(3);

            module.Types.Select(t => t.Name.String).ShouldContain("PublicLibraryApi");
            module.Types.Select(t => t.Name.String).ShouldNotContain("DeadInternalType");

            var api = module.Types.Single(t => t.Name == "PublicLibraryApi");
            api.Methods.Select(m => m.Name.String).ShouldContain("Calculate");
            api.Methods.Select(m => m.Name.String).ShouldContain("ProtectedEntry");
            api.Methods.Select(m => m.Name.String).ShouldContain("UsedHelper");
            api.Methods.Select(m => m.Name.String).ShouldNotContain("DeadPrivateHelper");
            api.Methods.Select(m => m.Name.String).ShouldNotContain("DeadInternalHelper");

            module.Write(output);
        }

        var actual = WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("PublicLibraryApi")!;
            var inst = Activator.CreateInstance(t)!;
            return (int)t.GetMethod("Calculate")!.Invoke(inst, [32])!;
        });
        actual.ShouldBe(42);
    }

    #endregion

    #region OBF-031: RenameEntryPoint & RenameInternalVirtuals

    [Fact]
    public async Task Obf031_RenameEntryPoint_RenamesProgramAndMain_AndExecutesCleanlyInChildProcess()
    {
        const string source = """
            using System;
            public static class Program
            {
                public static int Main(string[] args)
                {
                    Console.WriteLine($"ep:{args.Length}:{string.Join(",", args)}");
                    return 7;
                }
            }
            """;

        var input = CompileAssembly(source, "RenameEpExe", OutputKind.ConsoleApplication);
        var output = Path.Combine(_dir, "RenameEpExe.obf.exe");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.SymbolRenaming.RenameEntryPoint = true;

        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var module = ModuleDefMD.Load(output))
        {
            module.EntryPoint.ShouldNotBeNull();
            module.EntryPoint!.Name.String.ShouldNotBe("Main");
            module.EntryPoint.DeclaringType.Name.String.ShouldNotBe("Program");
        }

        var (exitCode, stdout, stderr) = RunProcessCapture(output, "alpha beta");
        exitCode.ShouldBe(7, stderr);
        stdout.Trim().ShouldBe("ep:2:alpha,beta");
    }

    [Fact]
    public async Task Obf031_RenameEntryPoint_RespectsPreservePublicApiForPublicProgram_AndRenamesInternalProgram()
    {
        const string publicSource = """
            using System;
            public static class Program
            {
                public static int Main() { Console.WriteLine("pub"); return 0; }
            }
            """;
        const string internalSource = """
            using System;
            internal static class Program
            {
                private static int Main() { Console.WriteLine("int"); return 3; }
            }
            """;

        var pubIn = CompileAssembly(publicSource, "PubEp", OutputKind.ConsoleApplication);
        var pubOut = Path.Combine(_dir, "PubEp.obf.exe");
        var intIn = CompileAssembly(internalSource, "IntEp", OutputKind.ConsoleApplication);
        var intOut = Path.Combine(_dir, "IntEp.obf.exe");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameEntryPoint = true;

        (await service.ObfuscateAsync(pubIn, pubOut, settings)).Success.ShouldBeTrue();
        (await service.ObfuscateAsync(intIn, intOut, settings)).Success.ShouldBeTrue();

        using (var pubMod = ModuleDefMD.Load(pubOut))
        {
            pubMod.EntryPoint!.Name.String.ShouldBe("Main");
            pubMod.EntryPoint.DeclaringType.Name.String.ShouldBe("Program");
        }

        using (var intMod = ModuleDefMD.Load(intOut))
        {
            intMod.EntryPoint!.Name.String.ShouldNotBe("Main");
            intMod.EntryPoint.DeclaringType.Name.String.ShouldNotBe("Program");
        }

        var (exitCode, stdout, stderr) = RunProcessCapture(intOut);
        exitCode.ShouldBe(3, stderr);
        stdout.Trim().ShouldBe("int");
    }

    [Fact]
    public async Task Obf031_RenameInternalVirtuals_SingleAssembly_CohesivelyRenamesVirtualAndInterfaceFamilies_WorksWithOverloadInduction_AndLeavesBclUntouched()
    {
        const string source = """
            using System;
            using System.Reflection;

            internal interface IWorker
            {
                int Compute(int x);
            }

            internal interface IExplicitContract
            {
                string Tag();
            }

            internal interface IGenericTransform<T>
            {
                T Transform(T value);
            }

            internal abstract class BaseWorker : IWorker
            {
                public virtual int Compute(int x) => x + 1;
                internal virtual int Step(int x) => x * 2;
                public override string ToString() => "BaseWorker";
            }

            internal sealed class DerivedWorker : BaseWorker, IExplicitContract, IGenericTransform<int>, IDisposable
            {
                public bool Disposed;
                public override int Compute(int x) => x + 10;
                internal override int Step(int x) => x * 3;
                string IExplicitContract.Tag() => "explicit-ok";
                public int Transform(int value) => value + 100;
                public void Dispose() => Disposed = true;

                public int HelperInt(int a) => a + 5;
                public int HelperString(string s) => s.Length;
            }

            [Obfuscation(Exclude = true)]
            internal interface IExcludedContract
            {
                int Keep(int x);
            }

            internal class ExcludedContractImpl : IExcludedContract
            {
                public int Keep(int x) => x + 50;
            }

            public static class Probe
            {
                public static string Run()
                {
                    IWorker worker = new DerivedWorker();
                    BaseWorker baseRef = (BaseWorker)worker;
                    IExplicitContract exp = (IExplicitContract)worker;
                    IGenericTransform<int> gen = (IGenericTransform<int>)worker;
                    var derived = (DerivedWorker)worker;
                    var disposed = false;
                    using (var d = (IDisposable)worker)
                    {
                        disposed = d is DerivedWorker;
                    }
                    IExcludedContract ex = new ExcludedContractImpl();

                    return $"{worker.Compute(5)}|{baseRef.Step(4)}|{exp.Tag()}|{gen.Transform(7)}|{baseRef.ToString()}|{disposed && derived.Disposed}|{derived.HelperInt(3)}|{derived.HelperString("abcd")}|{ex.Keep(1)}";
                }
            }
            """;

        var input = CompileAssembly(source, "VirtSingle");
        var output = Path.Combine(_dir, "VirtSingle.obf.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;
        settings.SymbolRenaming.OverloadInduction = true;

        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var module = ModuleDefMD.Load(output))
        {
            var allMethods = module.GetTypes().SelectMany(t => t.Methods).ToList();
            allMethods.ShouldContain(m => m.Name == "ToString");
            allMethods.ShouldContain(m => m.Name == "Dispose");
            // Excluded family stays unrenamed.
            allMethods.Count(m => m.Name == "Keep").ShouldBe(2);

            // Original internal virtual/interface method names must be gone.
            allMethods.ShouldNotContain(m => m.Name == "Compute");
            allMethods.ShouldNotContain(m => m.Name == "Step");
            allMethods.ShouldNotContain(m => m.Name == "Transform");
            allMethods.ShouldNotContain(m => m.Name.String.Contains("Tag", StringComparison.Ordinal));

            // Check mapped names in SymbolMap are identical across each family.
            var computeNames = result.SymbolMap
                .Where(kv => kv.Key.Contains(".Compute(", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            computeNames.Count.ShouldBe(1);

            var stepNames = result.SymbolMap
                .Where(kv => kv.Key.Contains(".Step(", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            stepNames.Count.ShouldBe(1);
            stepNames[0].ShouldNotBe(computeNames[0]);

            // OverloadInduction methods on DerivedWorker must not collide with renamed virtuals.
            var helperNames = result.SymbolMap
                .Where(kv => kv.Key.Contains(".HelperInt(", StringComparison.Ordinal) || kv.Key.Contains(".HelperString(", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            helperNames.Count.ShouldBe(1);
            helperNames[0].ShouldNotBe(computeNames[0]);
            helperNames[0].ShouldNotBe(stepNames[0]);
        }

        var actual = WithLoadedAssembly(output, asm =>
        {
            var probe = asm.GetType("Probe")!;
            return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
        });
        actual.ShouldBe("15|12|explicit-ok|107|BaseWorker|True|8|4|51");
    }

    [Fact]
    public async Task Obf031_RenameInternalVirtuals_AndRenameEntryPoint_ClosedSet_CohesivelyRenamesAcrossAssemblies()
    {
        var libPath = CompileAssembly(
            """
            public interface IContract
            {
                int Compute(int x);
            }

            public abstract class BaseService : IContract
            {
                public virtual int Compute(int x) => x + 1;
                public override string ToString() => "CoreBase";
            }
            """,
            "VirtClosedLib");

        var exePath = CompileAssembly(
            """
            using System;

            internal sealed class AppService : BaseService
            {
                public override int Compute(int x) => x + 20;
            }

            internal static class Program
            {
                private static int Main()
                {
                    IContract contract = new AppService();
                    Console.WriteLine($"{contract.Compute(5)}:{contract.ToString()}");
                    return 0;
                }
            }
            """,
            "VirtClosedExe",
            OutputKind.ConsoleApplication,
            NullableContextOptions.Enable,
            libPath);

        var outDir = Path.Combine(_dir, "closed-out");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameEntryPoint = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var results = await service.ObfuscateBatchAsync([libPath, exePath], outDir, settings);
        results.Count.ShouldBe(2);
        results.ShouldAllBe(r => r.Success, string.Join("; ", results.Select(r => r.ErrorMessage)));

        var outLib = Path.Combine(outDir, "VirtClosedLib.dll");
        var outExe = Path.Combine(outDir, "VirtClosedExe.exe");

        using (var libMod = ModuleDefMD.Load(outLib))
        using (var exeMod = ModuleDefMD.Load(outExe))
        {
            var libMethods = libMod.GetTypes().SelectMany(t => t.Methods).ToList();
            var exeMethods = exeMod.GetTypes().SelectMany(t => t.Methods).ToList();

            libMethods.ShouldNotContain(m => m.Name == "Compute");
            exeMethods.ShouldNotContain(m => m.Name == "Compute");
            libMethods.ShouldContain(m => m.Name == "ToString");

            exeMod.EntryPoint.ShouldNotBeNull();
            exeMod.EntryPoint!.Name.String.ShouldNotBe("Main");
            exeMod.EntryPoint.DeclaringType.Name.String.ShouldNotBe("Program");

            // The Compute virtual slot across IContract, BaseService (lib) and AppService (exe) must share one name.
            var libComputeNames = results[0].SymbolMap
                .Where(kv => kv.Key.Contains(".Compute(", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var exeComputeNames = results[1].SymbolMap
                .Where(kv => kv.Key.Contains(".Compute(", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            libComputeNames.Count.ShouldBe(1);
            exeComputeNames.Count.ShouldBe(1);
            exeComputeNames[0].ShouldBe(libComputeNames[0]);
        }

        var (exitCode, stdout, stderr) = RunProcessCapture(outExe);
        exitCode.ShouldBe(0, stderr);
        stdout.Trim().ShouldBe("25:CoreBase");
    }

    #endregion

    #region Wave 4 Review Must-Fix Regression Tests

    [Fact]
    public async Task MustFix1_PruneUnusedMetadata_CompactsTypeDefAndMethodTables_HasNoDummyPlaceholderRows_AndWorksWithMethodEncryptionAndVerifyInMemoryIl()
    {
        const string source = """
            using System;

            internal static class DeadClassA<T>
            {
                public static int Unused1() => 111;
                public static int Unused2() => 222;
                public static int Unused3() => 333;
                public static int Unused4() => 444;
            }

            internal static class DeadClassB<T>
            {
                public static int Unused5() => 555;
                public static int Unused6() => 666;
                public static int Unused7() => 777;
                public static int Unused8() => 888;
            }

            internal static class DeadClassC<T>
            {
                public static int Unused9() => 999;
                public static int Unused10() => 1000;
            }

            internal static class DeadClassD<T>
            {
                public static int Unused11() => 1100;
                public static int Unused12() => 1200;
            }

            internal static class DeadClassE<T>
            {
                public static int Unused13() => 1300;
                public static int Unused14() => 1400;
            }

            internal static class DeadClassF<T>
            {
                public static int Unused15() => 1500;
            }

            internal static class DeadClassG<T>
            {
                public static int Unused16() => 1600;
            }

            public static class Program
            {
                private static int DeadPreceding1<T>() => 444;
                private static int DeadPreceding2<T>() => 555;
                private static void DeadPrecedingEmpty() { }
                private static int DeadPrecedingNonGeneric() => 777;

                public static int LiveCompute(int x) => x * 3 + 7;

                public static int Main()
                {
                    Console.WriteLine($"compacted:{LiveCompute(11)}");
                    return 0;
                }
            }
            """;

        var input = CompileAssembly(source, "PruneCompactExe", OutputKind.ConsoleApplication);
        var output = Path.Combine(_dir, "PruneCompactExe.obf.exe");

        uint originalTypeDefRows;
        uint originalMethodRows;
        using (var orig = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            originalTypeDefRows = orig.TablesStream.TypeDefTable.Rows;
            originalMethodRows = orig.TablesStream.MethodTable.Rows;
        }

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        var settings = CoreServicesTestSupport.AllOff();
        settings.Metadata.PruneUnusedMetadata = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        var context = await processor.LoadAsync(input, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        context.MetadataPruned.ShouldBeTrue();

        // VerifyInMemoryIl must not have pinned dead private methods when PruneUnusedMetadata is on.
        context.AntiTamperMetadata.ShouldNotBeNull();
        var monitoredNames = context.AntiTamperMetadata!.InMemoryIlMethods.Select(m => m.Name.String).ToList();
        monitoredNames.ShouldNotContain("DeadPreceding1");
        monitoredNames.ShouldNotContain("DeadPreceding2");
        monitoredNames.ShouldNotContain("DeadPrecedingEmpty");
        monitoredNames.ShouldNotContain("DeadPrecedingNonGeneric");

        await processor.SaveAsync(context, output);

        using (var saved = ModuleDefMD.Load(File.ReadAllBytes(output)))
        {
            saved.TablesStream.TypeDefTable.Rows.ShouldBeLessThan(originalTypeDefRows);
            saved.TablesStream.MethodTable.Rows.ShouldBeLessThan(originalMethodRows);

            var guidTypeRegex = new Regex(@"^\{[0-9a-fA-F\-]{36}\}$");
            var dummyMethodRegex = new Regex(@"^m[0-9]{6}$");
            foreach (var t in saved.GetTypes())
            {
                guidTypeRegex.IsMatch(t.Name.String).ShouldBeFalse($"Unexpected placeholder ghost type {t.Name}");
                foreach (var m in t.Methods)
                    dummyMethodRegex.IsMatch(m.Name.String).ShouldBeFalse($"Unexpected placeholder ghost method {m.Name}");
            }

            var typeNames = saved.GetTypes().Select(t => t.Name.String).ToHashSet(StringComparer.Ordinal);
            typeNames.ShouldNotContain("DeadClassA`1");
            typeNames.ShouldNotContain("DeadClassB`1");

            var program = saved.Types.Single(t => t.Name == "Program");
            program.Methods.Select(m => m.Name.String).ShouldNotContain("DeadPreceding1");
            program.Methods.Select(m => m.Name.String).ShouldNotContain("DeadPreceding2");
            program.Methods.Select(m => m.Name.String).ShouldContain("LiveCompute");
            program.Methods.Select(m => m.Name.String).ShouldContain("Main");
        }

        // Also verify VerifyInMemoryIl + PruneUnusedMetadata WITHOUT MethodEncryption prunes dead non-generic
        // private methods (so user methods monitored by VerifyInMemoryIl shift RIDs and still resolve cleanly).
        var noMeOut = Path.Combine(_dir, "PruneAtNoMe.obf.exe");
        var noMeSettings = CoreServicesTestSupport.AllOff();
        noMeSettings.Metadata.PruneUnusedMetadata = true;
        noMeSettings.Protection.AntiTamper.Enabled = true;
        noMeSettings.Protection.AntiTamper.VerifyInMemoryIl = true;
        noMeSettings.Protection.AntiTamper.CheckModuleInitializer = true;
        noMeSettings.Protection.AntiTamper.CheckEntryPoint = false;

        var noMeCtx = await processor.LoadAsync(input, noMeSettings);
        (await pipeline.ExecuteAsync(noMeCtx)).Success.ShouldBeTrue();
        noMeCtx.MetadataPruned.ShouldBeTrue();
        noMeCtx.AntiTamperMetadata!.InMemoryIlMethods
            .Select(m => m.Name.String)
            .ShouldNotContain("DeadPrecedingNonGeneric");
        noMeCtx.AntiTamperMetadata.InMemoryIlMethods
            .Select(m => m.Name.String)
            .ShouldContain("LiveCompute");
        await processor.SaveAsync(noMeCtx, noMeOut);
        using (var noMeSaved = ModuleDefMD.Load(File.ReadAllBytes(noMeOut)))
        {
            noMeSaved.TablesStream.TypeDefTable.Rows.ShouldBeLessThan(originalTypeDefRows);
            noMeSaved.TablesStream.MethodTable.Rows.ShouldBeLessThan(originalMethodRows);
            var prog = noMeSaved.Types.Single(t => t.Name == "Program");
            prog.Methods.Select(m => m.Name.String).ShouldNotContain("DeadPrecedingNonGeneric");
        }

        var (noMeExit, noMeOutText, noMeErr) = RunProcessCapture(noMeOut);
        noMeExit.ShouldBe(0, noMeErr);
        noMeOutText.Trim().ShouldBe("compacted:40");

        var (exitCode, stdout, stderr) = RunProcessCapture(output);
        exitCode.ShouldBe(0, stderr);
        stdout.Trim().ShouldBe("compacted:40");
    }

    [Fact]
    public async Task MustFix2_VirtualSlotGraph_UnresolvedExternalInterfaceOnDerived_BlocksInheritedAncestorPublicMethods()
    {
        var extDir = Path.Combine(_dir, "ext-iface");
        Directory.CreateDirectory(extDir);
        var extPath = CompileAssembly(
            """
            public interface IUnresolvedExternalContract
            {
                int ContractMethod(int x);
            }
            """,
            "ExtMissingIface");
        var movedExtPath = Path.Combine(extDir, "ExtMissingIface.dll");
        File.Move(extPath, movedExtPath);

        var mainPath = CompileAssembly(
            """
            internal class AncestorImpl
            {
                public virtual int ContractMethod(int x) => x + 100;
                internal int InternalHelper(int x) => x + 1;
            }

            internal sealed class DerivedContractHost : AncestorImpl, IUnresolvedExternalContract
            {
                public int Run(int x) => InternalHelper(x);
            }

            public static class Probe
            {
                public static int CallThroughInterface(int x)
                {
                    var derived = new DerivedContractHost();
                    IUnresolvedExternalContract iface = derived;
                    return iface.ContractMethod(x) + derived.Run(x);
                }
            }
            """,
            "UnresolvedIfaceHost",
            OutputKind.DynamicallyLinkedLibrary,
            NullableContextOptions.Enable,
            movedExtPath);

        // Ensure movedExtPath is NOT next to mainPath during obfuscation so IUnresolvedExternalContract is unresolvable!
        var output = Path.Combine(_dir, "UnresolvedIfaceHost.obf.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var result = await service.ObfuscateAsync(mainPath, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(output)))
        {
            var allMethods = mod.GetTypes().SelectMany(t => t.Methods).ToList();
            allMethods.ShouldContain(m => m.Name == "ContractMethod",
                "Inherited AncestorImpl.ContractMethod satisfying unresolved external interface on Derived must not be renamed.");
            allMethods.ShouldNotContain(m => m.Name == "InternalHelper");
        }

        var actual = WithLoadedAssembly(output, asm =>
        {
            var probe = asm.GetType("Probe")!;
            return (int)probe.GetMethod("CallThroughInterface")!.Invoke(null, [5])!;
        }, movedExtPath);
        actual.ShouldBe(111); // (5 + 100) + (5 + 1)
    }

    [Fact]
    public async Task MustFix3_VirtualSlotGraph_CollapsedGenericBaseAndInterfaceSignatures_StaySynchronized()
    {
        const string source = """
            internal interface ICollapsedContract
            {
                int Compute(int x);
            }

            internal class GenericBase<T>
            {
                public virtual int Compute(T x) => 10;
                public virtual int Compute(int x) => x + 20;
            }

            internal sealed class CollapsedDerived : GenericBase<int>, ICollapsedContract
            {
            }

            public static class Probe
            {
                public static string Run()
                {
                    var d = new CollapsedDerived();
                    GenericBase<int> bInt = d;
                    ICollapsedContract iface = d;
                    GenericBase<string> bStr = new GenericBase<string>();
                    return $"{d.Compute(5)}|{bInt.Compute(5)}|{iface.Compute(5)}|{bStr.Compute("a")}|{bStr.Compute(5)}";
                }
            }
            """;

        var input = CompileAssembly(source, "CollapsedGenericVirt");
        var output = Path.Combine(_dir, "CollapsedGenericVirt.obf.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(output)))
        {
            mod.GetTypes().SelectMany(t => t.Methods).ShouldNotContain(m => m.Name == "Compute");

            var computeNames = result.SymbolMap
                .Where(kv => kv.Key.Contains(".Compute(", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            computeNames.Count.ShouldBe(1,
                "All collapsed generic overloads (Compute(T), Compute(int), and interface method) must share one name.");
        }

        var actual = WithLoadedAssembly(output, asm =>
        {
            var probe = asm.GetType("Probe")!;
            return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
        });
        actual.ShouldBe("25|25|25|10|25");

        // Also verify ReuseSlot base-override loop unions ALL collapsed generic overloads on Base<T>.
        var ilModule = new ModuleDefUser("CollapsedGenericReuseSlot", Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a")));
        var ilAsm = new AssemblyDefUser("CollapsedGenericReuseSlot", new Version(1, 0, 0, 0));
        ilAsm.Modules.Add(ilModule);

        var genBase = new TypeDefUser("Ns", "Base`1", ilModule.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = dnlib.DotNet.TypeAttributes.NotPublic
        };
        var tParam = new GenericParamUser(0, GenericParamAttributes.NonVariant, "T");
        genBase.GenericParameters.Add(tParam);
        var mGeneric = new MethodDefUser("Compute",
            MethodSig.CreateInstance(ilModule.CorLibTypes.Int32, new GenericVar(0, genBase)),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        var mInt = new MethodDefUser("Compute",
            MethodSig.CreateInstance(ilModule.CorLibTypes.Int32, ilModule.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        genBase.Methods.Add(mGeneric);
        genBase.Methods.Add(mInt);
        ilModule.Types.Add(genBase);

        var baseIntSpec = new TypeSpecUser(new GenericInstSig(new ClassSig(genBase), ilModule.CorLibTypes.Int32));
        var derived = new TypeDefUser("Ns", "Derived", baseIntSpec) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        var mOverride = new MethodDefUser("Compute",
            MethodSig.CreateInstance(ilModule.CorLibTypes.Int32, ilModule.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual); // ReuseSlot
        derived.Methods.Add(mOverride);
        ilModule.Types.Add(derived);

        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var ilRes = await renamer.ObfuscateAsync(PipelineContext.ForAssembly(ilModule, settings));
        ilRes.Success.ShouldBeTrue(ilRes.ErrorMessage);
        mGeneric.Name.String.ShouldNotBe("Compute");
        mInt.Name.String.ShouldBe(mGeneric.Name.String);
        mOverride.Name.String.ShouldBe(mGeneric.Name.String);
    }

    [Fact]
    public async Task MustFix4_VirtualSlotGraph_NonVirtualNewShadowingMethod_DoesNotSplitVirtualInterfaceImplementation()
    {
        const string source = """
            internal interface IShadowContract
            {
                int Work();
            }

            internal class ShadowBase : IShadowContract
            {
                public virtual int Work() => 10;
            }

            internal sealed class ShadowDerived : ShadowBase, IShadowContract
            {
                public new int Work() => 20;
            }

            public static class Probe
            {
                public static string Run()
                {
                    var d = new ShadowDerived();
                    ShadowBase b = d;
                    IShadowContract i = d;
                    return $"{d.Work()}|{b.Work()}|{i.Work()}";
                }
            }
            """;

        var rawInput = CompileAssembly(source, "ShadowIface");
        var input = Path.Combine(_dir, "ShadowIface.nonvirt.dll");
        // Make ShadowDerived.Work a true non-virtual `new` method in IL metadata while ShadowDerived
        // still lists IShadowContract in its interface table (which Roslyn emits as virtual final).
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(rawInput)))
        {
            var shadowDerived = mod.Types.Single(t => t.Name == "ShadowDerived");
            var work = shadowDerived.FindMethod("Work")!;
            work.Attributes &= ~(dnlib.DotNet.MethodAttributes.Virtual |
                                 dnlib.DotNet.MethodAttributes.NewSlot |
                                 dnlib.DotNet.MethodAttributes.Final);
            mod.Write(input);
        }

        var output = Path.Combine(_dir, "ShadowIface.obf.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var virtualWorkNames = result.SymbolMap
            .Where(kv => kv.Key.Contains("IShadowContract.Work(", StringComparison.Ordinal) ||
                         kv.Key.Contains("ShadowBase.Work(", StringComparison.Ordinal))
            .Select(kv => kv.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        virtualWorkNames.Count.ShouldBe(1);

        var actual = WithLoadedAssembly(output, asm =>
        {
            var probe = asm.GetType("Probe")!;
            return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
        });
        actual.ShouldBe("20|10|10");
    }

    [Fact]
    public async Task MustFix4_VirtualSlotGraph_ReuseSlotBaseWalk_SkipsPrivateVirtualMethodsOnAncestors()
    {
        // Construct IL module: GrandBase has public virtual Foo(); MidBase : GrandBase has private newslot virtual Foo();
        // Leaf : MidBase has public virtual (ReuseSlot) Foo(). Leaf.Foo must union with GrandBase.Foo, not MidBase.Foo.
        var module = new ModuleDefUser("ReuseSlotSkipPrivate", Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a")));
        var asm = new AssemblyDefUser("ReuseSlotSkipPrivate", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);

        var objRef = module.CorLibTypes.Object.TypeDefOrRef;
        var grandBase = new TypeDefUser("Ns", "GrandBase", objRef) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        var grandFoo = new MethodDefUser("Foo", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        grandBase.Methods.Add(grandFoo);
        module.Types.Add(grandBase);

        var midBase = new TypeDefUser("Ns", "MidBase", grandBase) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        var midPrivateFoo = new MethodDefUser("Foo", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Private | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        midBase.Methods.Add(midPrivateFoo);
        module.Types.Add(midBase);

        var leaf = new TypeDefUser("Ns", "Leaf", midBase) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        var leafFoo = new MethodDefUser("Foo", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual); // ReuseSlot (!IsNewSlot)
        leaf.Methods.Add(leafFoo);
        module.Types.Add(leaf);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        grandFoo.Name.String.ShouldNotBe("Foo");
        leafFoo.Name.String.ShouldBe(grandFoo.Name.String);
        midPrivateFoo.Name.String.ShouldNotBe(grandFoo.Name.String);
    }

    [Fact]
    public async Task MustFix5_AssignInternalVirtualMethodNames_ExplicitDeclaredFirstDoesNotStealSharedNameFromImplicitVirtual()
    {
        const string source = """
            internal interface IExplicitFirst
            {
                int Run();
            }

            internal interface IImplicitSecond
            {
                int Run();
            }

            internal class CollisionBase : IExplicitFirst, IImplicitSecond
            {
                // Explicit private final implementation appears FIRST in metadata order!
                int IExplicitFirst.Run() => 1;

                // Implicit virtual implementation appears SECOND in metadata order and is overridden by Sub!
                public virtual int Run() => 2;
            }

            internal sealed class CollisionSub : CollisionBase
            {
                public override int Run() => 3;
            }

            public static class Probe
            {
                public static string Execute()
                {
                    var sub = new CollisionSub();
                    IExplicitFirst exp = sub;
                    IImplicitSecond imp = sub;
                    CollisionBase b = sub;
                    return $"{exp.Run()}|{imp.Run()}|{b.Run()}|{sub.Run()}";
                }
            }
            """;

        var input = CompileAssembly(source, "ExplicitFirstCollision");
        var output = Path.Combine(_dir, "ExplicitFirstCollision.obf.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(output)))
        {
            var allMethods = mod.GetTypes().SelectMany(t => t.Methods).ToList();
            allMethods.ShouldNotContain(m => m.Name == "Run",
                "Both the virtual slot family and the private final explicit override must be renamed.");
        }

        var actual = WithLoadedAssembly(output, asm =>
        {
            var probe = asm.GetType("Probe")!;
            return (string)probe.GetMethod("Execute")!.Invoke(null, null)!;
        });
        actual.ShouldBe("1|3|3|3");
    }

    [Fact]
    public async Task MustFix5_AssignInternalVirtualMethodNames_NonFinalHasOverridesCollision_AbortsFamilyCleanly()
    {
        var module = new ModuleDefUser("NonFinalOverrideCollision", Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a")));
        var asm = new AssemblyDefUser("NonFinalOverrideCollision", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);

        var objRef = module.CorLibTypes.Object.TypeDefOrRef;
        var ifaceA = new TypeDefUser("Ns", "IA", null)
        {
            Attributes = dnlib.DotNet.TypeAttributes.NotPublic | dnlib.DotNet.TypeAttributes.Interface | dnlib.DotNet.TypeAttributes.Abstract
        };
        var ifaceAMethod = new MethodDefUser("Op", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.Abstract | dnlib.DotNet.MethodAttributes.NewSlot);
        ifaceA.Methods.Add(ifaceAMethod);
        module.Types.Add(ifaceA);

        var ifaceB = new TypeDefUser("Ns", "IB", null)
        {
            Attributes = dnlib.DotNet.TypeAttributes.NotPublic | dnlib.DotNet.TypeAttributes.Interface | dnlib.DotNet.TypeAttributes.Abstract
        };
        var ifaceBMethod = new MethodDefUser("Op", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.Abstract | dnlib.DotNet.MethodAttributes.NewSlot);
        ifaceB.Methods.Add(ifaceBMethod);
        module.Types.Add(ifaceB);

        var other = new TypeDefUser("Ns", "Other", objRef) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        other.Interfaces.Add(new InterfaceImplUser(ifaceA));
        other.Interfaces.Add(new InterfaceImplUser(ifaceB));
        var otherOp = new MethodDefUser("Op", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        other.Methods.Add(otherOp);
        module.Types.Add(other);

        var impl = new TypeDefUser("Ns", "Impl", objRef) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        impl.Interfaces.Add(new InterfaceImplUser(ifaceA));
        impl.Interfaces.Add(new InterfaceImplUser(ifaceB));

        // Non-final virtual with HasOverrides colliding with implicit virtual on Impl:
        var opImplicit = new MethodDefUser("Op", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        var opNonFinalOverride = new MethodDefUser("ExplicitOp", MethodSig.CreateInstance(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Virtual | dnlib.DotNet.MethodAttributes.NewSlot);
        opNonFinalOverride.Overrides.Add(new MethodOverride(opNonFinalOverride, ifaceBMethod));
        impl.Methods.Add(opImplicit);
        impl.Methods.Add(opNonFinalOverride);
        module.Types.Add(impl);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameInternalVirtuals = true;

        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Non-final HasOverrides collision must abort renaming the family cleanly rather than giving ExplicitOp a divergent name.
        opImplicit.Name.String.ShouldBe("Op");
        opNonFinalOverride.Name.String.ShouldBe("ExplicitOp");
    }

    [Fact]
    public async Task MustFix6_PruneUnusedMetadata_PreservesUnmanagedExport_InternalCall_AndGenericVarArgCalls()
    {
        var module = new ModuleDefUser("PruneNativeAndVarArg", Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a")));
        var asm = new AssemblyDefUser("PruneNativeAndVarArg", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);
        var objRef = module.CorLibTypes.Object.TypeDefOrRef;

        // 1. Unreferenced internal class holding an UnmanagedExport / ExportInfo method -> must be rooted and kept.
        var exportHost = new TypeDefUser("Ns", "NativeExports", objRef) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        var exportTarget = new MethodDefUser("HelperCalledByExport", MethodSig.CreateStatic(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Private | dnlib.DotNet.MethodAttributes.Static);
        exportTarget.Body = new CilBody();
        exportTarget.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        exportTarget.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var exportedMethod = new MethodDefUser("NativeEntry", MethodSig.CreateStatic(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Assembly | dnlib.DotNet.MethodAttributes.Static)
        {
            ExportInfo = new MethodExportInfo("NativeEntry")
        };
        exportedMethod.Body = new CilBody();
        exportedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Call, exportTarget));
        exportedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        exportHost.Methods.Add(exportTarget);
        exportHost.Methods.Add(exportedMethod);
        module.Types.Add(exportHost);

        // 2. Reachable generic type with a VarArg method called through a TypeSpec MemberRef + dead method.
        var genHost = new TypeDefUser("Ns", "GenericVarArgHost`1", objRef) { Attributes = dnlib.DotNet.TypeAttributes.NotPublic };
        genHost.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        var varArgMethod = new MethodDefUser(
            "LogVarArg",
            new MethodSig(dnlib.DotNet.CallingConvention.VarArg, 0, module.CorLibTypes.Int32, [module.CorLibTypes.Int32]),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
        varArgMethod.Body = new CilBody();
        varArgMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        varArgMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var internalCallMethod = new MethodDefUser(
            "RuntimeIcall",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            dnlib.DotNet.MethodAttributes.Private | dnlib.DotNet.MethodAttributes.Static)
        {
            ImplAttributes = dnlib.DotNet.MethodImplAttributes.InternalCall
        };
        var deadMethod = new MethodDefUser(
            "DeadMethod",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            dnlib.DotNet.MethodAttributes.Private | dnlib.DotNet.MethodAttributes.Static);
        deadMethod.Body = new CilBody();
        deadMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        genHost.Methods.Add(varArgMethod);
        genHost.Methods.Add(internalCallMethod);
        genHost.Methods.Add(deadMethod);
        module.Types.Add(genHost);

        // 3. EntryPoint calls GenericVarArgHost<int>.LogVarArg(1, __arglist("extra"))
        var prog = new TypeDefUser("Ns", "Program", objRef) { Attributes = dnlib.DotNet.TypeAttributes.Public };
        var main = new MethodDefUser("Main", MethodSig.CreateStatic(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
        var genInstTypeSpec = new TypeSpecUser(new GenericInstSig(new ClassSig(genHost), module.CorLibTypes.Int32));
        var callSiteSig = new MethodSig(dnlib.DotNet.CallingConvention.VarArg, 0, module.CorLibTypes.Int32, [module.CorLibTypes.Int32]);
        callSiteSig.ParamsAfterSentinel = new List<TypeSig> { module.CorLibTypes.String };
        var varArgCallRef = new MemberRefUser(module, "LogVarArg", callSiteSig, genInstTypeSpec);

        main.Body = new CilBody();
        main.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_5));
        main.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "extra"));
        main.Body.Instructions.Add(Instruction.Create(OpCodes.Call, varArgCallRef));
        main.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        prog.Methods.Add(main);
        module.Types.Add(prog);
        module.EntryPoint = main;

        var settings = CoreServicesTestSupport.AllOff();
        settings.Metadata.PruneUnusedMetadata = true;
        var obfuscator = new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance);
        var result = await obfuscator.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        module.Types.ShouldContain(exportHost);
        exportHost.Methods.ShouldContain(exportedMethod);
        exportHost.Methods.ShouldContain(exportTarget);
        genHost.Methods.ShouldContain(varArgMethod);
        genHost.Methods.ShouldContain(internalCallMethod);
        genHost.Methods.ShouldNotContain(deadMethod);
    }

    [Fact]
    public void MustFix7_ResolveModernRuntimeSearchPath_PrefersMatchingMajorSibling_AndSupportsDotnetRootFallback()
    {
        var fakeRoot = Path.Combine(_dir, "dotnet-mock");
        var sharedBase = Path.Combine(fakeRoot, "shared", "Microsoft.NETCore.App");
        var dir8 = Path.Combine(sharedBase, "8.0.12");
        var dir10 = Path.Combine(sharedBase, "10.0.1");
        Directory.CreateDirectory(dir8);
        Directory.CreateDirectory(dir10);
        File.WriteAllBytes(Path.Combine(dir8, "System.Private.CoreLib.dll"), []);
        File.WriteAllBytes(Path.Combine(dir10, "System.Private.CoreLib.dll"), []);

        var runningCoreLib = Path.Combine(dir10, "System.Private.CoreLib.dll");

        // Build synthetic net8.0 module
        var net8Module = new ModuleDefUser("Net8App", Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(8, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a")));

        // 1. Sibling Microsoft.NETCore.App/8.0.12 preferred over running 10.0.1.
        var resolved8 = AssemblyProcessor.ResolveModernRuntimeSearchPath(net8Module, runningCoreLib, dotnetRoot: null);
        resolved8.ShouldBe(dir8);

        // 2. Single-file host (empty object Assembly.Location) falls back to DOTNET_ROOT/shared/Microsoft.NETCore.App.
        var resolvedSingleFile = AssemblyProcessor.ResolveModernRuntimeSearchPath(net8Module, string.Empty, fakeRoot);
        resolvedSingleFile.ShouldBe(dir8);

        // 3. Missing target major (net9.0) falls back to running runtime directory.
        var net9Module = new ModuleDefUser("Net9App", Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(9, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a")));
        var resolvedFallback = AssemblyProcessor.ResolveModernRuntimeSearchPath(net9Module, runningCoreLib, dotnetRoot: null);
        resolvedFallback.ShouldBe(dir10);

        // 4. Non-modern module (.NET Framework / netstandard) gets null.
        var legacyModule = new ModuleDefUser("LegacyApp", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        AssemblyProcessor.ResolveModernRuntimeSearchPath(legacyModule, runningCoreLib, fakeRoot).ShouldBeNull();
    }

    [Fact]
    public async Task MustFix7_ClosedSetProcessor_MixedLegacyAndModernNet_DoesNotPolluteSharedResolverWithModernRuntimePath()
    {
        var net10Path = CompileAssembly("public static class ModernType { public static int V() => 1; }", "ModernPart");

        // Create a minimal netstandard2.0 DLL on disk.
        var legacyPath = Path.Combine(_dir, "LegacyPart.dll");
        using (var legacyMod = new ModuleDefUser("LegacyPart", Guid.NewGuid(),
                   new AssemblyRefUser("netstandard", new Version(2, 0, 0, 0), new PublicKeyToken("cc7b13ffcd2ddd51"))))
        {
            var legacyAsm = new AssemblyDefUser("LegacyPart", new Version(1, 0, 0, 0));
            legacyAsm.Modules.Add(legacyMod);
            legacyMod.Types.Add(new TypeDefUser("LegacyNs", "LegacyType", legacyMod.CorLibTypes.Object.TypeDefOrRef));
            legacyMod.Write(legacyPath);
        }

        // Inspect resolver attached to the closed-set modules during pipeline execution by checking
        // ModuleContext.AssemblyResolver.PostSearchPaths via a custom test pipeline wrapper.
        IReadOnlyList<string>? capturedPostSearchPaths = null;
        var capturingPipeline = new CaptureResolverPathsPipeline(ctx =>
        {
            if (ctx.Module?.Context?.AssemblyResolver is AssemblyResolver ar)
                capturedPostSearchPaths = ar.PostSearchPaths.ToList();
        });

        using var container = CoreServicesTestSupport.BuildContainer();
        var closedSet = new ClosedSetProcessor(
            NullLogger<ClosedSetProcessor>.Instance,
            capturingPipeline,
            container.Resolve<IAssemblyProcessor>(),
            container.Resolve<SymbolRenamingObfuscator>());

        var settings = CoreServicesTestSupport.AllOff();
        var outDir = Path.Combine(_dir, "mixed-closed-out");
        var res = await closedSet.ExecuteAsync(
            [ClosedSetInput.From(legacyPath), ClosedSetInput.From(net10Path)],
            outDir,
            settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        capturedPostSearchPaths.ShouldNotBeNull();
        capturedPostSearchPaths!.ShouldNotContain(
            p => p.Contains("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Polish_StripParameterNames_RespectsInternalsVisibleTo_WhenPreservePublicApiIsTrue()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            [assembly: InternalsVisibleTo("FriendAssembly")]

            internal class FriendVisibleWorker
            {
                internal int FriendMethod(int friendParamA, string friendParamB) => PrivateHelper(friendParamA, friendParamB);
                private int PrivateHelper(int secretA, string secretB) => secretA + secretB.Length;
            }
            """;

        var input = CompileAssembly(source, "IvtStripParams");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Metadata.StripParameterNames = true;

        var result = await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var worker = module.Types.Single(t => t.Name == "FriendVisibleWorker");
        worker.FindMethod("FriendMethod")!.ParamDefs
            .Where(p => p.Sequence > 0)
            .Select(p => p.Name.String)
            .ShouldBe(["friendParamA", "friendParamB"]);
        worker.FindMethod("PrivateHelper")!.ParamDefs
            .Where(p => p.Sequence > 0)
            .ShouldAllBe(p => string.IsNullOrEmpty(p.Name.String));
    }

    private sealed class CaptureResolverPathsPipeline(Action<PipelineContext> onExecute) : IObfuscationPipeline
    {
        public Task<ObfuscationResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default)
        {
            onExecute(context);
            return Task.FromResult(ObfuscationResult.Successful(new ObfuscationStatistics()));
        }

        public Task<ObfuscationResult> ExecutePhaseRangeAsync(
            PipelineContext context, int minPriorityInclusive, int maxPriorityInclusive, CancellationToken cancellationToken = default)
        {
            onExecute(context);
            return Task.FromResult(ObfuscationResult.Successful(new ObfuscationStatistics()));
        }

        public IReadOnlyList<IObfuscator> Obfuscators => [];
    }

    #endregion
}
