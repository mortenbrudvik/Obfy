using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.MD;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using Xunit;

namespace Obfy.Tests;

public sealed class Wave13SecurityHardeningWave1Tests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("ObfyWave13W1");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    #region Helpers

    private string CompileAssembly(string source, string name, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release));

        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var path = Path.Combine(_dir, name + ext);
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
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

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> body)
    {
        var alc = new AssemblyLoadContext($"w13-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(File.ReadAllBytes(path), writable: false);
            return body(alc.LoadFromStream(ms));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunDotNetCapture(string exePath)
    {
        WriteRuntimeConfig(exePath);
        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000).ShouldBeTrue("Timed out running obfuscated executable.");
        return (proc.ExitCode, stdout, stderr);
    }

    private static int EvalSimpleStackInt(IList<Instruction> ins, int endIndexInclusive)
    {
        // Evaluates the final InlineStringEmitter.EmitSplitInt32 sequence ending at endIndexInclusive.
        var stack = new Stack<int>();
        var start = Math.Max(0, endIndexInclusive - 16);
        for (var i = start; i <= endIndexInclusive; i++)
        {
            var op = ins[i];
            if (op.IsLdcI4())
            {
                stack.Push(op.GetLdcI4Value());
            }
            else if (op.OpCode == OpCodes.Xor && stack.Count >= 2)
            {
                var b = stack.Pop();
                var a = stack.Pop();
                stack.Push(a ^ b);
            }
            else if (op.OpCode == OpCodes.Add && stack.Count >= 2)
            {
                var b = stack.Pop();
                var a = stack.Pop();
                stack.Push(unchecked(a + b));
            }
            else if (op.OpCode == OpCodes.Sub && stack.Count >= 2)
            {
                var b = stack.Pop();
                var a = stack.Pop();
                stack.Push(unchecked(a - b));
            }
            else
            {
                stack.Clear();
            }
        }

        stack.Count.ShouldBe(1);
        return stack.Pop();
    }

    private static void SaveWithPostProcessors(ModuleDef module, PipelineContext context, string outputPath)
    {
        module.Write(outputPath);
        new AntiTamperPePostProcessor().Process(outputPath, context);
    }

    #endregion

    #region AUD-001

    [Fact]
    public async Task UnusedConstFields_AndConstantTableRows_AreStripped_WhilePreservingPublicConstAndUserEnums()
    {
        const string source = """
            public class PublicHolder
            {
                public const string PublicConst = "pub-const-val";
                private const string PrivateConst = "priv-const-val";
                private const int PrivateInt = 987654;

                public static string Use() => PrivateConst + ":" + PrivateInt;
            }

            internal class InternalHolder
            {
                public const string InternalTypePublicConst = "int-type-pub-const";
                internal const string InternalConst = "int-const-val";

                public static string Use() => InternalTypePublicConst + ":" + InternalConst;
            }

            public enum UserEnum
            {
                Alpha = 1,
                Beta = 2
            }
            """;

        var dllPath = CompileAssembly(source, "ConstStripLib");
        var outPath = Path.Combine(_dir, "ConstStripLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Metadata.RemoveAttributes = true;

        var (result, _) = await RunFullAssemblyPipelineAsync(dllPath, outPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MetadataItemsRemoved.ShouldBeGreaterThanOrEqualTo(4);

        using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outPath));
        var pubHolder = outMod.Types.Single(t => t.Name == "PublicHolder");
        pubHolder.Fields.Select(f => f.Name.String).ShouldContain("PublicConst");
        pubHolder.Fields.Select(f => f.Name.String).ShouldNotContain("PrivateConst");
        pubHolder.Fields.Select(f => f.Name.String).ShouldNotContain("PrivateInt");

        var intHolder = outMod.Types.Single(t => t.Name == "InternalHolder");
        intHolder.Fields.Select(f => f.Name.String).ShouldNotContain("InternalTypePublicConst");
        intHolder.Fields.Select(f => f.Name.String).ShouldNotContain("InternalConst");

        var userEnum = outMod.Types.Single(t => t.Name == "UserEnum");
        userEnum.Fields.Select(f => f.Name.String).ShouldContain("Alpha");
        userEnum.Fields.Select(f => f.Name.String).ShouldContain("Beta");

        // Constant Table 0x0B must only keep PublicConst + enum values (3 rows total).
        var constantTable = outMod.Metadata.TablesStream.ConstantTable;
        constantTable.Rows.ShouldBe(3u);

        WithLoadedAssembly(outPath, asm =>
        {
            var t = asm.GetType("PublicHolder", throwOnError: true)!;
            t.GetMethod("Use")!.Invoke(null, null).ShouldBe("priv-const-val:987654");
            return 0;
        });
    }

    [Fact]
    public async Task VmInternalConstAndEnumFieldNames_AreStrippedAndRenamed_UnderSymbolRenaming()
    {
        const string source = """
            public static class VmNamesTarget
            {
                public static int Compute(int a, int b) => (a * 7) + (b ^ 0x15);
            }
            """;

        var dllPath = CompileAssembly(source, "VmConstNames");
        var outPath = Path.Combine(_dir, "VmConstNames.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Virtualization.Enabled = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;

        var (result, _) = await RunFullAssemblyPipelineAsync(dllPath, outPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var forbiddenNames = new[]
        {
            "LocalSlots", "StackSlots", "InitialFrames", "DefaultMaxCallDepth",
            "ConstantPoolDomain", "StringPoolDomain",
            "EhKindCatch", "EhKindFinally", "EhKindFault",
            "VmKindByRefFlag", "VmKindValueMask",
            "ByRef", "Unknown", "Struct"
        };

        using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outPath));
        foreach (var type in outMod.GetTypes())
        {
            foreach (var field in type.Fields)
                forbiddenNames.ShouldNotContain(field.Name.String);
        }

        WithLoadedAssembly(outPath, asm =>
        {
            var t = asm.GetType("VmNamesTarget", throwOnError: true)!;
            t.GetMethod("Compute")!.Invoke(null, [3, 4]).ShouldBe((3 * 7) + (4 ^ 0x15));
            return 0;
        });
    }

    [Fact]
    public async Task StrippingPrivateConstField_WithPruneUnusedMetadataFalse_PreservesTypeDefAndMethodRids()
    {
        const string source = """
            public class FirstType
            {
                private const string DroppedConst = "rid-test-const";
                public static string MethodA() => DroppedConst;
            }

            public class SecondType
            {
                public static int MethodB() => 42;
            }
            """;

        var dllPath = CompileAssembly(source, "ConstRidPreserveLib");
        var outPath = Path.Combine(_dir, "ConstRidPreserveLib.obf.dll");

        uint firstTypeRid, secondTypeRid, methodARid, methodBRid;
        using (var inMod = ModuleDefMD.Load(File.ReadAllBytes(dllPath)))
        {
            var firstType = inMod.Types.Single(t => t.Name == "FirstType");
            var secondType = inMod.Types.Single(t => t.Name == "SecondType");
            firstTypeRid = firstType.MDToken.Rid;
            secondTypeRid = secondType.MDToken.Rid;
            methodARid = firstType.FindMethod("MethodA")!.MDToken.Rid;
            methodBRid = secondType.FindMethod("MethodB")!.MDToken.Rid;
        }

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Metadata.RemoveAttributes = true;
        settings.Metadata.PruneUnusedMetadata = false;

        var (result, _) = await RunFullAssemblyPipelineAsync(dllPath, outPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outPath));
        var outFirstType = outMod.Types.Single(t => t.Name == "FirstType");
        var outSecondType = outMod.Types.Single(t => t.Name == "SecondType");
        outFirstType.Fields.Select(f => f.Name.String).ShouldNotContain("DroppedConst");

        outFirstType.MDToken.Rid.ShouldBe(firstTypeRid);
        outSecondType.MDToken.Rid.ShouldBe(secondTypeRid);
        outFirstType.FindMethod("MethodA")!.MDToken.Rid.ShouldBe(methodARid);
        outSecondType.FindMethod("MethodB")!.MDToken.Rid.ShouldBe(methodBRid);
    }

    #endregion

    #region AUD-002

    [Fact]
    public async Task RuntimeHelpers_ContainNoObfyBrandingOrDiagnosticUsStrings()
    {
        const string source = """
            using System;
            public static class BrandingApp
            {
                public static string Greet(string name) => "Hello-Secret-" + name;
                public static int Calc(int x) => (x * 1337) + 9001;
                public static int Main()
                {
                    Console.WriteLine(Greet("World") + "|" + Calc(7));
                    return 0;
                }
            }
            """;

        var exePath = CompileAssembly(source, "BrandingApp", OutputKind.ConsoleApplication);
        var outPath = Path.Combine(_dir, "BrandingApp.obf.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        settings.Virtualization.Enabled = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiDump = true;
        settings.Protection.MethodEncryption = OperatingSystem.IsWindows();

        var (result, _) = await RunFullAssemblyPipelineAsync(exePath, outPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outPath));
        foreach (var type in outMod.GetTypes().Where(t => t.Namespace.String == "Obfy.Runtime"))
        {
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                foreach (var instr in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr))
                {
                    var text = (string)instr.Operand!;
                    text.ShouldNotContain("Obfy", Case.Insensitive, $"Leaked vendor branding in {type.FullName}::{method.Name}: {text}");
                }
            }
        }

        // Verify raw #US heap does not contain "Obfy VM", "Obfy method", "invalid opcode", or "reflection disabled".
        var peBytes = File.ReadAllBytes(outPath);
        var usBytes = ReadUsStream(outMod);
        var usText = Encoding.Unicode.GetString(usBytes);
        usText.ShouldNotContain("Obfy VM");
        usText.ShouldNotContain("Obfy method decryption");
        usText.ShouldNotContain("invalid opcode");
        usText.ShouldNotContain("reflection disabled");
        usText.ShouldNotContain("Invalid XOR payload");
        usText.ShouldNotContain("Invalid salted XOR payload");
        usText.ShouldNotContain("AES payload is shorter");
        usText.ShouldNotContain("Method encryption requires Windows");
        peBytes.Length.ShouldBeGreaterThan(0);

        // Also check DependencyEmbedding Inflate has zero diagnostic ldstr instructions.
        var depDir = Path.Combine(_dir, "dep-check");
        Directory.CreateDirectory(depDir);
        var depSource = "public static class DepLib { public static int V() => 7; }";
        var depCompiled = CompileAssembly(depSource, "DepSample");
        var depInDir = Path.Combine(depDir, "DepSample.dll");
        File.Copy(depCompiled, depInDir, overwrite: true);
        var depRefs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(depInDir));
        var callerComp = CSharpCompilation.Create(
            "DepCaller",
            [CSharpSyntaxTree.ParseText("public static class Caller { public static int Go() => DepLib.V(); }")],
            depRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        var callerDll = Path.Combine(depDir, "DepCaller.dll");
        using (var fs = File.Create(callerDll))
            callerComp.Emit(fs).Success.ShouldBeTrue();
        using var appMod = ModuleDefMD.Load(File.ReadAllBytes(callerDll));
        var depSettings = CoreServicesTestSupport.AllOff();
        depSettings.DependencyEmbedding.Enabled = true;
        var depCtx = PipelineContext.ForAssembly(appMod, depSettings);
        depCtx.InputPath = callerDll;
        (await new DependencyEmbeddingObfuscator(NullLogger<DependencyEmbeddingObfuscator>.Instance)
            .ObfuscateAsync(depCtx)).Success.ShouldBeTrue();
        var embedType = appMod.Types.Single(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<Embed>");
        var inflate = embedType.FindMethod("Inflate")!;
        inflate.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();

        if (OperatingSystem.IsWindows())
        {
            var (exitCode, stdout, stderr) = RunDotNetCapture(outPath);
            exitCode.ShouldBe(0, stderr);
            stdout.ShouldContain($"Hello-Secret-World|{(7 * 1337) + 9001}");
        }
    }

    #endregion

    #region AUD-003

    [Fact]
    public async Task ObfuscationAttribute_AndDescriptionAttribute_StrippedExceptWhenStripAfterObfuscationFalse()
    {
        var module = new ModuleDefUser("AttrStripMod", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var asm = new AssemblyDefUser("AttrStripMod", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);

        var obfAttrType = FrameworkReferences.Type(module, "System.Reflection", "ObfuscationAttribute");
        var obfAttrCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), obfAttrType);
        var descAttrType = FrameworkReferences.Type(module, "System.ComponentModel", "DescriptionAttribute");
        var descAttrCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), descAttrType);

        void AddObf(IHasCustomAttribute target, bool exclude, bool? stripAfter)
        {
            var named = new List<CANamedArgument>
            {
                new(false, module.CorLibTypes.Boolean, "Exclude", new CAArgument(module.CorLibTypes.Boolean, exclude))
            };
            if (stripAfter.HasValue)
            {
                named.Add(new CANamedArgument(false, module.CorLibTypes.Boolean, "StripAfterObfuscation",
                    new CAArgument(module.CorLibTypes.Boolean, stripAfter.Value)));
            }
            target.CustomAttributes.Add(new CustomAttribute(obfAttrCtor, [], named));
        }

        void AddDesc(IHasCustomAttribute target, string text) =>
            target.CustomAttributes.Add(new CustomAttribute(descAttrCtor, [new CAArgument(module.CorLibTypes.String, text)]));

        AddObf(asm, exclude: false, stripAfter: null);
        AddObf(module, exclude: false, stripAfter: true);

        var stripType = new TypeDefUser("Ns", "StripMe", module.CorLibTypes.Object.TypeDefOrRef);
        AddObf(stripType, exclude: true, stripAfter: null);
        var stripMethod = new MethodDefUser("KeepNameMethod", MethodSig.CreateStatic(module.CorLibTypes.Void), dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
        AddObf(stripMethod, exclude: true, stripAfter: null);
        var stripField = new FieldDefUser("KeepNameField", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Private | dnlib.DotNet.FieldAttributes.Static);
        AddObf(stripField, exclude: true, stripAfter: true);
        stripType.Methods.Add(stripMethod);
        stripType.Fields.Add(stripField);
        module.Types.Add(stripType);

        var keepType = new TypeDefUser("Ns", "KeepAttr", module.CorLibTypes.Object.TypeDefOrRef);
        AddObf(keepType, exclude: true, stripAfter: false);
        var keepProp = new PropertyDefUser("KeepProp", PropertySig.CreateStatic(module.CorLibTypes.Int32));
        AddObf(keepProp, exclude: true, stripAfter: false);
        var keepEvent = new EventDefUser("KeepEvent", module.CorLibTypes.Object.TypeDefOrRef);
        AddObf(keepEvent, exclude: true, stripAfter: false);
        keepType.Properties.Add(keepProp);
        keepType.Events.Add(keepEvent);
        module.Types.Add(keepType);

        var descType = new TypeDefUser("Ns", "Described", module.CorLibTypes.Object.TypeDefOrRef);
        AddDesc(descType, "type desc");
        var descMethod = new MethodDefUser("Work", MethodSig.CreateStatic(module.CorLibTypes.Void), dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
        AddDesc(descMethod, "method desc");
        var descField = new FieldDefUser("Value", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Private | dnlib.DotNet.FieldAttributes.Static);
        AddDesc(descField, "field desc");
        descType.Methods.Add(descMethod);
        descType.Fields.Add(descField);
        module.Types.Add(descType);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.Metadata.RemoveAttributes = true;

        var ctx = PipelineContext.ForAssembly(module, settings);
        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(ctx)).Success.ShouldBeTrue();
        (await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
            .ObfuscateAsync(ctx)).Success.ShouldBeTrue();

        // Excluded names preserved by SymbolRenaming before MetadataRemoval stripped the attributes.
        stripType.Name.String.ShouldBe("StripMe");
        stripMethod.Name.String.ShouldBe("KeepNameMethod");
        stripField.Name.String.ShouldBe("KeepNameField");

        // ObfuscationAttribute stripped unless StripAfterObfuscation == false.
        asm.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeFalse();
        module.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeFalse();
        stripType.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeFalse();
        stripMethod.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeFalse();
        stripField.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeFalse();

        keepType.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeTrue();
        keepProp.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeTrue();
        keepEvent.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeTrue();

        // DescriptionAttribute stripped.
        descType.CustomAttributes.Any(a => a.TypeFullName == "System.ComponentModel.DescriptionAttribute").ShouldBeFalse();
        descMethod.CustomAttributes.Any(a => a.TypeFullName == "System.ComponentModel.DescriptionAttribute").ShouldBeFalse();
        descField.CustomAttributes.Any(a => a.TypeFullName == "System.ComponentModel.DescriptionAttribute").ShouldBeFalse();
    }

    [Fact]
    public async Task ObfuscationExcludeAttribute_ProtectsInternalClassAndConstFieldDuringPruningAndConstStripping_ThenIsStripped()
    {
        const string source = """
            using System.Reflection;

            [Obfuscation(Exclude = true)]
            internal class ProtectedConstHolder
            {
                private const string KeepConst = "keep-this-const";
            }

            internal class UnprotectedUnused
            {
                private const string DropConst = "drop-this-const";
            }

            public static class EntryApi
            {
                public static int Ping() => 1;
            }
            """;

        var dllPath = CompileAssembly(source, "ObfAttrProtectPruneLib");
        var outPath = Path.Combine(_dir, "ObfAttrProtectPruneLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Metadata.RemoveAttributes = true;
        settings.Metadata.PruneUnusedMetadata = true;

        var (result, _) = await RunFullAssemblyPipelineAsync(dllPath, outPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outPath));
        outMod.Types.Any(t => t.Name == "UnprotectedUnused").ShouldBeFalse();

        var protectedType = outMod.Types.Single(t => t.Name == "ProtectedConstHolder");
        protectedType.CustomAttributes.Any(a => a.TypeFullName == "System.Reflection.ObfuscationAttribute").ShouldBeFalse();

        var keepField = protectedType.Fields.Single(f => f.Name == "KeepConst");
        keepField.IsLiteral.ShouldBeTrue();
        keepField.Constant.Value.ShouldBe("keep-this-const");
    }

    [Fact]
    public void RewriteBaml_StripsLineNumberRecordsWhenStripDebugInfoTrue_AndRecomputesDeferredOffsets()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1, DebugBaml = true });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "App, Version=1.0.0.0" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "App.View" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });

        var lineBeforeValue = new BamlLineNumberAndPositionRecord { LineNumber = 10, LinePosition = 4 };
        var valueElem = new BamlElementStartRecord { TypeId = 1 };
        var linePos = new BamlLinePositionRecord { LinePosition = 8 };
        var endLineBoundary = new BamlLineNumberAndPositionRecord { LineNumber = 12, LinePosition = 2 };
        var rootEnd = new BamlElementEndRecord();

        var keyRec = new BamlDefAttributeKeyStringRecord { ValueId = 0, Shared = false, SharedSet = false, TargetValueRecord = lineBeforeValue };
        var defer = new BamlDeferableContentStartRecord
        {
            ValuesStartRecord = lineBeforeValue,
            EndBoundaryRecord = endLineBoundary
        };
        defer.Keys.Add(keyRec);

        doc.Records.Add(defer);
        doc.Records.Add(keyRec);
        doc.Records.Add(new BamlStaticResourceStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlStaticResourceEndRecord());
        doc.Records.Add(lineBeforeValue);
        doc.Records.Add(valueElem);
        doc.Records.Add(linePos);
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(endLineBoundary);
        doc.Records.Add(rootEnd);
        doc.Records.Add(new BamlDocumentEndRecord());

        var origBytes = doc.Write();
        var warnings = new List<string>();

        var preserved = XamlResourceRewriter.RewriteBaml(origBytes, "App", new XamlRenameMap(), plan: null, warnings, out var modFalse, stripDebugInfo: false);
        modFalse.ShouldBeFalse();
        BamlDocument.TryRead(preserved, out var preservedDoc, out var err1).ShouldBeTrue(err1);
        preservedDoc!.Records.OfType<BamlLineNumberAndPositionRecord>().Count().ShouldBe(2);
        preservedDoc.Records.OfType<BamlLinePositionRecord>().Count().ShouldBe(1);

        var stripped = XamlResourceRewriter.RewriteBaml(origBytes, "App", new XamlRenameMap(), plan: null, warnings, out var modTrue, stripDebugInfo: true);
        modTrue.ShouldBeTrue();
        warnings.ShouldBeEmpty();
        BamlDocument.TryRead(stripped, out var strippedDoc, out var err2).ShouldBeTrue(err2);
        strippedDoc!.Records.OfType<BamlDocumentStartRecord>().Single().DebugBaml.ShouldBeFalse();
        strippedDoc.Records.OfType<BamlLineNumberAndPositionRecord>().ShouldBeEmpty();
        strippedDoc.Records.OfType<BamlLinePositionRecord>().ShouldBeEmpty();

        var outDefer = strippedDoc.Records.OfType<BamlDeferableContentStartRecord>().Single();
        var outKey = strippedDoc.Records.OfType<BamlDefAttributeKeyStringRecord>().Single();
        var outValueElem = strippedDoc.Records.OfType<BamlElementStartRecord>().Last();
        var outRootEnd = strippedDoc.Records.OfType<BamlElementEndRecord>().Last();

        // Key ValuePosition and Defer ContentSize must match the exact offsets after stripping line records.
        outKey.ValuePosition.ShouldBe(0);
        outDefer.ContentSize.ShouldBe(outRootEnd.OriginalOffset - outDefer.OriginalEndOffset);
        outValueElem.OriginalOffset.ShouldBeGreaterThan(outDefer.OriginalEndOffset);
    }

    #endregion

    #region AUD-004

    [Theory]
    [InlineData(false, EncryptionAlgorithm.Aes256, true)]
    [InlineData(true, EncryptionAlgorithm.Xor, true)]
    [InlineData(false, EncryptionAlgorithm.Xor, false)]
    [InlineData(false, EncryptionAlgorithm.Aes256, false)]
    public async Task PendingFallback_WithAntiTamper_BindsDeferredDecryptorKeyToBridge(
        bool unmanagedStrings,
        EncryptionAlgorithm algorithm,
        bool testStrings)
    {
        const string source = """
            public static class FallbackBridgeHost
            {
                public static void Noop() { }
                public static string DroppedString() => "Deferred-Bridge-Bound-Secret-String";
                public static int DroppedConst() => 0x5A3C7E19;
                public static int Main() => 0;
            }
            """;

        var exePath = CompileAssembly(source, $"FbBridge_{testStrings}_{unmanagedStrings}_{algorithm}", OutputKind.ConsoleApplication);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(exePath));
        var host = module.Types.Single(t => t.Name == "FallbackBridgeHost");
        var noop = host.FindMethod("Noop")!;
        var target = host.FindMethod(testStrings ? "DroppedString" : "DroppedConst")!;

        var settings = CoreServicesTestSupport.AllOff();
        if (testStrings)
        {
            settings.StringEncryption.Enabled = true;
            settings.StringEncryption.UnmanagedStrings = unmanagedStrings;
            settings.StringEncryption.Algorithm = algorithm;
            settings.StringEncryption.MinStringLength = 1;
        }
        else
        {
            settings.ConstantEncryption.Enabled = true;
            settings.ConstantEncryption.Algorithm = algorithm;
        }

        settings.Virtualization.Enabled = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = false;

        var ctx = PipelineContext.ForAssembly(module, settings);
        if (testStrings)
        {
            (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(ctx)).Success.ShouldBeTrue();
        }
        else
        {
            (await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
                .ObfuscateAsync(ctx)).Success.ShouldBeTrue();
        }

        // No decryptor is injected at P10/P11 because all eligible methods were reserved for VM.
        module.Types.Any(t => t.Namespace.String == "Obfy.Runtime" &&
            (t.Name.String is "<StringDecryptor>" or "<UnmanagedStr>" or "<ConstantDecryptor>")).ShouldBeFalse();

        // Run AntiTamper at P22.
        var atRes = await new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance).ObfuscateAsync(ctx);
        atRes.Success.ShouldBeTrue(atRes.ErrorMessage);
        ctx.AntiTamperUnmaskMethod.ShouldNotBeNull();

        // Force target method to drop out at VM final encode into PendingFallback.
        var orig = target.Body.Instructions.ToList();
        var inflated = new CilBody { InitLocals = target.Body.InitLocals, MaxStack = 8 };
        inflated.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        inflated.Instructions.Add(Instruction.Create(OpCodes.Brfalse, orig[0]));
        for (var i = 0; i < 25_000; i++)
            inflated.Instructions.Add(Instruction.Create(OpCodes.Call, noop));
        foreach (var instr in orig)
            inflated.Instructions.Add(instr);
        inflated.UpdateInstructionOffsets();
        target.Body = inflated;

        var vmRes = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance).ObfuscateAsync(ctx);
        vmRes.Success.ShouldBeTrue(vmRes.ErrorMessage);

        var decryptorType = module.Types.Single(t => t.Namespace.String == "Obfy.Runtime" &&
            (t.Name.String is "<StringDecryptor>" or "<UnmanagedStr>" or "<ConstantDecryptor>"));
        var cctor = decryptorType.FindMethod(".cctor")!;
        cctor.Body.Instructions.ShouldContain(i =>
            i.OpCode == OpCodes.Call && ReferenceEquals(i.Operand, ctx.AntiTamperUnmaskMethod));

        var outPath = Path.Combine(_dir, $"FbBridge_{testStrings}_{unmanagedStrings}_{algorithm}.obf.exe");
        SaveWithPostProcessors(module, ctx, outPath);

        // Untampered execution must succeed and return the exact plaintext/constant.
        WithLoadedAssembly(outPath, asm =>
        {
            var t = asm.GetType("FallbackBridgeHost", throwOnError: true)!;
            if (testStrings)
                t.GetMethod("DroppedString")!.Invoke(null, null).ShouldBe("Deferred-Bridge-Bound-Secret-String");
            else
                t.GetMethod("DroppedConst")!.Invoke(null, null).ShouldBe(0x5A3C7E19);
            return 0;
        });

        // Bypassing <AntiTamper>.Verify (turning its body into `ret`) must leave the deferred key masked.
        var tamperedPath = Path.Combine(_dir, $"FbBridge_{testStrings}_{unmanagedStrings}_{algorithm}.tampered.exe");
        using (var tamperedMod = ModuleDefMD.Load(File.ReadAllBytes(outPath)))
        {
            var atType = tamperedMod.Types.Single(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<AntiTamper>");
            var verify = atType.FindMethod("Verify")!;
            verify.Body = new CilBody();
            verify.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            tamperedMod.Write(tamperedPath);
        }

        WithLoadedAssembly(tamperedPath, asm =>
        {
            var t = asm.GetType("FallbackBridgeHost", throwOnError: true)!;
            var m = t.GetMethod(testStrings ? "DroppedString" : "DroppedConst")!;
            try
            {
                var actual = m.Invoke(null, null);
                if (testStrings)
                    actual.ShouldNotBe("Deferred-Bridge-Bound-Secret-String");
                else
                    actual.ShouldNotBe(0x5A3C7E19);
            }
            catch (TargetInvocationException)
            {
                // Expected when masked key corrupts decryption (e.g., AES padding failure).
            }
            return 0;
        });
    }

    #endregion

    #region AUD-005

    [Fact]
    public async Task AntiDump_AndMethodEncryption_UsePageReadWriteForData_AndLoadLibraryExWForDbgCore()
    {
        var module = new ModuleDefUser("AntiDumpRwMod", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var asm = new AssemblyDefUser("AntiDumpRwMod", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);
        var host = new TypeDefUser("Ns", "App", module.CorLibTypes.Object.TypeDefOrRef);
        var m = new MethodDefUser("Run", MethodSig.CreateStatic(module.CorLibTypes.Int32), dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
        m.Body = new CilBody();
        m.Body.Instructions.Add(Instruction.CreateLdcI4(42));
        m.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        host.Methods.Add(m);
        module.Types.Add(host);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDump = true;
        var ctx = PipelineContext.ForAssembly(module, settings);
        (await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance).ObfuscateAsync(ctx)).Success.ShouldBeTrue();

        var antiDump = module.Types.Single(t => t.Name == "<AntiDump>");
        var wipeIns = antiDump.FindMethod("Wipe")!.Body.Instructions;
        var wipeVpIdx = wipeIns.ToList().FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is IMethod im && im.Name == "VirtualProtect");
        wipeVpIdx.ShouldBeGreaterThan(2);
        // Instruction immediately before ldloca oldProtect is the end of EmitSplitInt32(body, protect).
        EvalSimpleStackInt(wipeIns, wipeVpIdx - 2).ShouldBe(0x04);

        var neutralizeIns = antiDump.FindMethod("NeutralizeDumpers")!.Body.Instructions;
        var neutVpIdx = neutralizeIns.ToList().FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is IMethod im && im.Name == "VirtualProtect");
        neutVpIdx.ShouldBeGreaterThan(2);
        EvalSimpleStackInt(neutralizeIns, neutVpIdx - 2).ShouldBe(0x40);

        // Both dbghelp.dll and dbgcore.dll must fall back to LoadLibraryExW (no idx != 0 skip before LoadLibraryExW).
        var loadLibIdx = neutralizeIns.ToList().FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is IMethod im && im.Name == "LoadLibraryExW");
        var getModIdx = neutralizeIns.ToList().FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is IMethod im && im.Name == "GetModuleHandleW");
        loadLibIdx.ShouldBeGreaterThan(getModIdx);
        neutralizeIns.Skip(getModIdx).Take(loadLibIdx - getModIdx)
            .Any(i => i.OpCode == OpCodes.Brtrue || i.OpCode == OpCodes.Brtrue_S)
            .ShouldBeTrue(); // brtrue haveModule only
        neutralizeIns.Skip(getModIdx).Take(loadLibIdx - getModIdx)
            .Count(i => i.OpCode == OpCodes.Brtrue || i.OpCode == OpCodes.Brtrue_S)
            .ShouldBe(1);

        // Check MethodEncryption uses PAGE_READWRITE (0x04) and emits zero ldstr instructions.
        var meSource = """
            using System;
            public static class MeRwTarget
            {
                public static int Main()
                {
                    Console.WriteLine(Compute(10));
                    return 0;
                }
                public static int Compute(int x) => (x * 11) + 7;
            }
            """;
        var meExe = CompileAssembly(meSource, "MeRwTarget", OutputKind.ConsoleApplication);
        var meOut = Path.Combine(_dir, "MeRwTarget.obf.exe");
        var meSettings = CoreServicesTestSupport.AllOff();
        meSettings.Protection.MethodEncryption = true;
        meSettings.Protection.AntiDump = true;

        var (meResult, _) = await RunFullAssemblyPipelineAsync(meExe, meOut, meSettings);
        meResult.Success.ShouldBeTrue(meResult.ErrorMessage);

        using var meMod = ModuleDefMD.Load(File.ReadAllBytes(meOut));
        var mcType = meMod.Types.Single(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String == "<MethodCrypt>");
        foreach (var method in mcType.Methods.Where(mm => mm.HasBody))
        {
            method.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();
            var ins = method.Body.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Call && ins[i].Operand is IMethod im && im.Name == "VirtualProtect" && i >= 2)
                {
                    if (ins[i - 2].OpCode != OpCodes.Ldloc && ins[i - 2].OpCode != OpCodes.Ldloc_S)
                        EvalSimpleStackInt(ins, i - 2).ShouldBe(0x04);
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var (exitCode, stdout, stderr) = RunDotNetCapture(meOut);
            exitCode.ShouldBe(0, stderr);
            stdout.ShouldContain("117");
        }
    }

    #endregion

    #region AUD-006

    [Fact]
    public async Task AntiMetadataPePostProcessor_ScrubsDosStubWithoutBias_ZeroesDebugDirectory_AndRandomizesDecoyHeaps()
    {
        const string source = """
            using System;
            public static class AntiMetaApp
            {
                public static int Main()
                {
                    Console.WriteLine("ok");
                    return 0;
                }
            }
            """;

        var exePath = CompileAssembly(source, "AntiMetaApp", OutputKind.ConsoleApplication);
        var streamSizes = new HashSet<int>();
        var streamCounts = new HashSet<int>();

        for (var run = 0; run < 6; run++)
        {
            var outPath = Path.Combine(_dir, $"AntiMetaApp.{run}.exe");
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.AntiMetadataAnalysis = true;
            settings.Metadata.RemoveDebugInfo = true;

            var (res, _) = await RunFullAssemblyPipelineAsync(exePath, outPath, settings);
            res.Success.ShouldBeTrue(res.ErrorMessage);

            var peBytes = File.ReadAllBytes(outPath);
            var eLfanew = (int)BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(0x3C));
            var stub = peBytes.AsSpan(0x40, eLfanew - 0x40);
            var ascii = Encoding.ASCII.GetString(peBytes, 0, eLfanew);
            ascii.ShouldNotContain("DOS mode");
            ascii.ShouldNotContain("This program");
            stub.ToArray().ShouldContain(b => b < 0x80);

            using var mod = ModuleDefMD.Load(peBytes);
            var standard = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "#~", "#-", "#Strings", "#US", "#GUID", "#Blob", "#Pdb", "#Schema"
            };
            var decoys = mod.Metadata.AllStreams.Where(s => !standard.Contains(s.Name)).ToList();
            decoys.Count.ShouldBeInRange(1, 3);
            streamCounts.Add(decoys.Count);
            foreach (var decoy in decoys)
            {
                var len = (int)decoy.StreamHeader.StreamSize;
                len.ShouldBeInRange(32, 256);
                (len % 4).ShouldBe(0);
                streamSizes.Add(len);
            }
        }

        // Across 6 runs, randomized decoy stream sizing/counts must show variation.
        (streamSizes.Count > 1 || streamCounts.Count > 1).ShouldBeTrue();

        // Explicitly verify Debug Directory (DataDirectory[6]) and its raw region are zeroed.
        var debugPePath = Path.Combine(_dir, "DebugDirSample.exe");
        File.Copy(exePath, debugPePath, overwrite: true);
        var dbgPe = File.ReadAllBytes(debugPePath);
        var peOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(0x3C));
        var opt = peOff + 24;
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(opt));
        var dd = magic == 0x20B ? opt + 112 : opt + 96;
        var textSectionOffset = opt + BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(peOff + 20));
        var textVa = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(textSectionOffset + 12));
        var textRawSize = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(textSectionOffset + 16));
        var textRawPtr = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(textSectionOffset + 20));
        var fakeDbgOffset = (int)(textRawPtr + textRawSize - 64);
        var fakeDbgRva = textVa + textRawSize - 64;
        for (var i = 0; i < 28; i++)
            dbgPe[fakeDbgOffset + i] = (byte)(0x41 + i);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(dd + 6 * 8, 4), fakeDbgRva);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(dd + 6 * 8 + 4, 4), 28u);
        File.WriteAllBytes(debugPePath, dbgPe);

        var ppSettings = CoreServicesTestSupport.AllOff();
        ppSettings.Protection.AntiMetadataAnalysis = true;
        using (var mod = ModuleDefMD.Load(dbgPe))
        {
            var ppCtx = PipelineContext.ForAssembly(mod, ppSettings);
            new AntiMetadataPePostProcessor().Process(debugPePath, ppCtx);
        }

        var scrubbed = File.ReadAllBytes(debugPePath);
        BinaryPrimitives.ReadUInt32LittleEndian(scrubbed.AsSpan(dd + 6 * 8, 4)).ShouldBe(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(scrubbed.AsSpan(dd + 6 * 8 + 4, 4)).ShouldBe(0u);
        scrubbed.AsSpan(fakeDbgOffset, 28).ToArray().ShouldAllBe(b => b == 0);
    }

    [Fact]
    public void AntiMetadataPePostProcessor_ScrubDebugDirectory_ZeroesCodeViewRsdsPayloadAtPointerToRawData()
    {
        const string source = """
            public static class CvApp
            {
                public static int Main() => 0;
            }
            """;

        var exePath = CompileAssembly(source, "CvDebugSample", OutputKind.ConsoleApplication);
        var debugPePath = Path.Combine(_dir, "CvDebugSample.patched.exe");
        var origPe = File.ReadAllBytes(exePath);

        var cvPayload = Encoding.ASCII.GetBytes("RSDS\x01\x02\x03\x04\x05\x06\x07\x08\x09\x0A\x0B\x0C\x0D\x0E\x0F\x10\x01\x00\x00\x00C:\\secret\\CvDebugSample.pdb\0");
        var cvOffset = origPe.Length;
        var dbgPe = new byte[origPe.Length + cvPayload.Length];
        Buffer.BlockCopy(origPe, 0, dbgPe, 0, origPe.Length);
        Buffer.BlockCopy(cvPayload, 0, dbgPe, cvOffset, cvPayload.Length);

        var peOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(0x3C));
        var opt = peOff + 24;
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(opt));
        var dd = magic == 0x20B ? opt + 112 : opt + 96;
        var textSectionOffset = opt + BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(peOff + 20));
        var textVa = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(textSectionOffset + 12));
        var textRawSize = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(textSectionOffset + 16));
        var textRawPtr = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(textSectionOffset + 20));
        var fakeDbgOffset = (int)(textRawPtr + textRawSize - 64);
        var fakeDbgRva = textVa + textRawSize - 64;

        Array.Clear(dbgPe, fakeDbgOffset, 28);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 12, 4), 2u); // IMAGE_DEBUG_TYPE_CODEVIEW
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 16, 4), (uint)cvPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 24, 4), (uint)cvOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(dd + 6 * 8, 4), fakeDbgRva);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(dd + 6 * 8 + 4, 4), 28u);
        File.WriteAllBytes(debugPePath, dbgPe);

        var ppSettings = CoreServicesTestSupport.AllOff();
        ppSettings.Protection.AntiMetadataAnalysis = true;
        using (var mod = ModuleDefMD.Load(dbgPe))
        {
            var ppCtx = PipelineContext.ForAssembly(mod, ppSettings);
            new AntiMetadataPePostProcessor().Process(debugPePath, ppCtx);
        }

        var scrubbed = File.ReadAllBytes(debugPePath);
        BinaryPrimitives.ReadUInt32LittleEndian(scrubbed.AsSpan(dd + 6 * 8, 4)).ShouldBe(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(scrubbed.AsSpan(dd + 6 * 8 + 4, 4)).ShouldBe(0u);
        scrubbed.AsSpan(fakeDbgOffset, 28).ToArray().ShouldAllBe(b => b == 0);
        scrubbed.AsSpan(cvOffset, cvPayload.Length).ToArray().ShouldAllBe(b => b == 0);
        Encoding.ASCII.GetString(scrubbed).ShouldNotContain("CvDebugSample.pdb");
    }

    [Fact]
    public void AntiMetadataPePostProcessor_ScrubDebugDirectory_IgnoresPointerToRawDataInsidePeHeaders()
    {
        const string source = """
            public static class HeaderGuardApp
            {
                public static int Main() => 0;
            }
            """;

        var exePath = CompileAssembly(source, "HeaderGuardDebugSample", OutputKind.ConsoleApplication);
        var debugPePath = Path.Combine(_dir, "HeaderGuardDebugSample.patched.exe");
        var dbgPe = File.ReadAllBytes(exePath);

        var peOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(0x3C));
        var opt = peOff + 24;
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(opt));
        var dd = magic == 0x20B ? opt + 112 : opt + 96;
        var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(peOff + 6));
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(dbgPe.AsSpan(peOff + 20));
        var sectionStart = opt + sizeOfOptional;
        var peHeaderEnd = sectionStart + numberOfSections * 40;
        var textVa = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(sectionStart + 12));
        var textRawSize = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(sectionStart + 16));
        var textRawPtr = BinaryPrimitives.ReadUInt32LittleEndian(dbgPe.AsSpan(sectionStart + 20));

        // Sanity: both crafted pointers are >= DosHeaderEnd (0x40) and < peHeaderEnd.
        peOff.ShouldBeGreaterThanOrEqualTo(0x40);
        sectionStart.ShouldBeLessThan(peHeaderEnd);

        var fakeDbgOffset = (int)(textRawPtr + textRawSize - 64);
        var fakeDbgRva = textVa + textRawSize - 64;

        Array.Clear(dbgPe, fakeDbgOffset, 56);
        // Entry 0 targets the PE/COFF header starting at e_lfanew.
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 12, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 16, 4), 24u);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 24, 4), (uint)peOff);
        // Entry 1 targets the section header table (< peHeaderEnd).
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 28 + 12, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 28 + 16, 4), 40u);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(fakeDbgOffset + 28 + 24, 4), (uint)sectionStart);

        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(dd + 6 * 8, 4), fakeDbgRva);
        BinaryPrimitives.WriteUInt32LittleEndian(dbgPe.AsSpan(dd + 6 * 8 + 4, 4), 56u);
        File.WriteAllBytes(debugPePath, dbgPe);

        var expectedPeSigAndMachine = dbgPe.AsSpan(peOff, 8).ToArray();
        var expectedOptMagic = dbgPe.AsSpan(opt, 2).ToArray();
        var expectedTextSectionMetadata = dbgPe.AsSpan(sectionStart + 8, 32).ToArray();

        var ppSettings = CoreServicesTestSupport.AllOff();
        ppSettings.Protection.AntiMetadataAnalysis = true;
        using (var mod = ModuleDefMD.Load(dbgPe))
        {
            var ppCtx = PipelineContext.ForAssembly(mod, ppSettings);
            new AntiMetadataPePostProcessor().Process(debugPePath, ppCtx);
        }

        var scrubbed = File.ReadAllBytes(debugPePath);
        scrubbed.AsSpan(peOff, 8).ToArray().ShouldBe(expectedPeSigAndMachine);
        scrubbed.AsSpan(opt, 2).ToArray().ShouldBe(expectedOptMagic);
        scrubbed.AsSpan(sectionStart + 8, 32).ToArray().ShouldBe(expectedTextSectionMetadata);
        BinaryPrimitives.ReadUInt32LittleEndian(scrubbed.AsSpan(dd + 6 * 8, 4)).ShouldBe(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(scrubbed.AsSpan(dd + 6 * 8 + 4, 4)).ShouldBe(0u);
        scrubbed.AsSpan(fakeDbgOffset, 56).ToArray().ShouldAllBe(b => b == 0);
    }

    #endregion

    private static byte[] ReadUsStream(ModuleDefMD module)
    {
        var us = module.Metadata.USStream;
        var reader = us.CreateReader();
        return reader.ToArray();
    }

    private static async Task<(ObfuscationResult Result, PipelineContext? Context)> RunFullAssemblyPipelineAsync(
        string inputPath,
        string outputPath,
        ObfySettings settings)
    {
        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        return (result, null);
    }
}
