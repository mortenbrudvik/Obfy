using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Shouldly;
using FieldAttributes = dnlib.DotNet.FieldAttributes;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Wave1DataAndRenamingFixesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-wave1b-{Guid.NewGuid():N}");

    public Wave1DataAndRenamingFixesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    #region Helpers

    private static ModuleDefUser CreateModule(string name = "Wave1BTest")
    {
        var module = new ModuleDefUser(name, Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var assembly = new AssemblyDefUser(name, new Version(1, 0, 0, 0));
        assembly.Modules.Add(module);
        return module;
    }

    private string CompileAssembly(
        string source,
        string assemblyName,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        string[]? referencePaths = null,
        params ResourceDescription[] resources)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        if (referencePaths != null)
            refs = refs.Concat(referencePaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var path = Path.Combine(_dir, assemblyName + ext);
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs, manifestResources: resources);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static byte[] BuildResources(params (string Key, object Value)[] entries)
    {
        using var ms = new MemoryStream();
        using (var writer = new ResourceWriter(ms))
        {
            foreach (var (key, value) in entries)
            {
                if (value is byte[] bytes)
                    writer.AddResource(key, new MemoryStream(bytes));
                else
                    writer.AddResource(key, value);
            }

            writer.Generate();
        }

        return ms.ToArray();
    }

    private static T WithLoadedAssembly<T>(string path, Func<System.Reflection.Assembly, T> body, params string[] preloadPaths)
    {
        var alc = new AssemblyLoadContext($"wave1b-{Guid.NewGuid():N}", isCollectible: true);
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

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    #endregion

    #region OBF-007: ConstantEncryption

    [Fact]
    public async Task ConstantEncryption_Aes256_CachesValuesAndAllocatesZeroBytesAfterWarmup()
    {
        const string source = """
            public static class LoopHost
            {
                public static int SumLoop(int iterations)
                {
                    int acc = 0;
                    for (int i = 0; i < iterations; i++)
                        acc += 123456;
                    return acc;
                }

                public static long GetLong() => 9876543210123L;
                public static float GetFloat() => 12.5f;
                public static double GetDouble() => 25.75;
            }
            """;

        var input = CompileAssembly(source, "ConstCacheTest");
        var output = Path.Combine(_dir, "ConstCacheTest.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ConstantEncryption =
                {
                    Enabled = true,
                    Algorithm = EncryptionAlgorithm.Aes256,
                    IntegerThreshold = 2,
                    LongThreshold = 2,
                    SkipCommonFloats = true,
                    SkipCommonDoubles = true
                }
            });

            var result = await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var host = asm.GetType("LoopHost")!;
            var sumLoop = host.GetMethod("SumLoop")!.CreateDelegate<Func<int, int>>();
            sumLoop(1).ShouldBe(123456); // Warm up JIT and cache

            var before = GC.GetAllocatedBytesForCurrentThread();
            var total = sumLoop(200);
            var after = GC.GetAllocatedBytesForCurrentThread();

            total.ShouldBe(123456 * 200);
            (after - before).ShouldBe(0);

            host.GetMethod("GetLong")!.CreateDelegate<Func<long>>()().ShouldBe(9876543210123L);
            host.GetMethod("GetFloat")!.CreateDelegate<Func<float>>()().ShouldBe(12.5f);
            host.GetMethod("GetDouble")!.CreateDelegate<Func<double>>()().ShouldBe(25.75);
            return 0;
        });
    }

    [Fact]
    public async Task ConstantEncryption_Aes256_ConcurrentReadsAreThreadSafe()
    {
        const string source = """
            public static class MtHost
            {
                public static int ValInt() => 777777;
                public static long ValLong() => 777777777777L;
                public static float ValFloat() => 3.5f;
                public static double ValDouble() => 9.25;
            }
            """;

        var input = CompileAssembly(source, "ConstMt");
        var output = Path.Combine(_dir, "ConstMt.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 }
            });
            (await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();
            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var host = asm.GetType("MtHost")!;
            var getI = host.GetMethod("ValInt")!.CreateDelegate<Func<int>>();
            var getL = host.GetMethod("ValLong")!.CreateDelegate<Func<long>>();
            var getF = host.GetMethod("ValFloat")!.CreateDelegate<Func<float>>();
            var getD = host.GetMethod("ValDouble")!.CreateDelegate<Func<double>>();

            Parallel.For(0, 64, _ =>
            {
                getI().ShouldBe(777777);
                getL().ShouldBe(777777777777L);
                getF().ShouldBe(3.5f);
                getD().ShouldBe(9.25);
            });
            return 0;
        });
    }

    [Fact]
    public async Task ConstantEncryption_DoesNotDoubleEncryptStringDecryptorIndices()
    {
        const string source = """
            public static class CombinedHost
            {
                public static string GetSecret() => "HelloFromCombinedHost";
                public static int GetMagic() => 987654;
            }
            """;

        var input = CompileAssembly(source, "NoDoubleEnc");
        var output = Path.Combine(_dir, "NoDoubleEnc.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor, MinStringLength = 3 },
                ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor, IntegerThreshold = 2 }
            };
            var context = PipelineContext.ForAssembly(module, settings);

            (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();
            var constResult = await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            constResult.Success.ShouldBeTrue();

            // Only GetMagic()'s 987654 should be encrypted, NOT GetSecret()'s string decryptor index!
            constResult.Statistics.ConstantsEncrypted.ShouldBe(1);

            var getSecret = module.Types.Single(t => t.Name == "CombinedHost").FindMethod("GetSecret")!;
            getSecret.Body.Instructions.ShouldNotContain(i =>
                i.Operand is IMethod && ((IMethod)i.Operand).DeclaringType != null && ((IMethod)i.Operand).DeclaringType.Name == "<ConstantDecryptor>");

            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var host = asm.GetType("CombinedHost")!;
            host.GetMethod("GetSecret")!.Invoke(null, null).ShouldBe("HelloFromCombinedHost");
            host.GetMethod("GetMagic")!.Invoke(null, null).ShouldBe(987654);
            return 0;
        });
    }

    [Fact]
    public async Task ConstantEncryption_SafeOperandConversionAndNegativeZeroPreservation()
    {
        var module = CreateModule("ConstEdge");
        var type = new TypeDefUser("Ns", "EdgeHost", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        // Method with synthetic non-int operands on ldc.i4 / ldc.i4.s and null operand (should not throw).
        var synthetic = new MethodDefUser(
            "Synthetic",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    new Instruction(OpCodes.Ldc_I4, (uint)0x80001234),
                    Instruction.Create(OpCodes.Pop),
                    new Instruction(OpCodes.Ldc_I4_S, (byte)42),
                    Instruction.Create(OpCodes.Pop),
                    new Instruction(OpCodes.Ldc_I4, null),
                    Instruction.Create(OpCodes.Pop),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(synthetic);

        static MethodDef AddFloatRet(ModuleDef m, TypeDef owner, string name, OpCode op, object val, TypeSig ret)
        {
            var method = new MethodDefUser(name, MethodSig.CreateStatic(ret), MethodAttributes.Public | MethodAttributes.Static)
            {
                Body = new CilBody
                {
                    Instructions =
                    {
                        new Instruction(op, val),
                        Instruction.Create(OpCodes.Ret)
                    }
                }
            };
            owner.Methods.Add(method);
            return method;
        }

        AddFloatRet(module, type, "NegZeroF", OpCodes.Ldc_R4, -0.0f, module.CorLibTypes.Single);
        AddFloatRet(module, type, "PosZeroF", OpCodes.Ldc_R4, 0.0f, module.CorLibTypes.Single);
        AddFloatRet(module, type, "NegZeroD", OpCodes.Ldc_R8, -0.0d, module.CorLibTypes.Double);
        AddFloatRet(module, type, "PosZeroD", OpCodes.Ldc_R8, 0.0d, module.CorLibTypes.Double);

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Xor,
                EncryptIntegers = true,
                EncryptFloats = true,
                EncryptDoubles = true,
                SkipCommonFloats = true,
                SkipCommonDoubles = true
            }
        });

        var result = await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        // 2 synthetic ints + NegZeroF + NegZeroD = 4 (PosZeroF and PosZeroD skipped).
        result.Statistics.ConstantsEncrypted.ShouldBe(4);

        var negZeroF = type.FindMethod("NegZeroF")!;
        var posZeroF = type.FindMethod("PosZeroF")!;
        var negZeroD = type.FindMethod("NegZeroD")!;
        var posZeroD = type.FindMethod("PosZeroD")!;

        negZeroF.Body.Instructions.ShouldContain(i => i.Operand is IMethod && ((IMethod)i.Operand).Name == "DecryptSingle");
        negZeroD.Body.Instructions.ShouldContain(i => i.Operand is IMethod && ((IMethod)i.Operand).Name == "DecryptDouble");
        posZeroF.Body.Instructions.ShouldNotContain(i => i.Operand is IMethod);
        posZeroD.Body.Instructions.ShouldNotContain(i => i.Operand is IMethod);

        // Verify the null-operand synthetic instruction was skipped untouched, then patch it before PE write.
        var nullOperandInstr = synthetic.Body.Instructions.Single(
            i => i.OpCode.Code == Code.Ldc_I4 && i.Operand is null);
        nullOperandInstr.OpCode = OpCodes.Ldc_I4_0;
        nullOperandInstr.Operand = null;
        var output = Path.Combine(_dir, "ConstEdge.obf.dll");
        module.Write(output);

        WithLoadedAssembly(output, asm =>
        {
            var host = asm.GetType("Ns.EdgeHost")!;
            var nf = (float)host.GetMethod("NegZeroF")!.Invoke(null, null)!;
            var pf = (float)host.GetMethod("PosZeroF")!.Invoke(null, null)!;
            var nd = (double)host.GetMethod("NegZeroD")!.Invoke(null, null)!;
            var pd = (double)host.GetMethod("PosZeroD")!.Invoke(null, null)!;

            (1.0f / nf).ShouldBe(float.NegativeInfinity);
            (1.0f / pf).ShouldBe(float.PositiveInfinity);
            (1.0d / nd).ShouldBe(double.NegativeInfinity);
            (1.0d / pd).ShouldBe(double.PositiveInfinity);
            return 0;
        });
    }

    #endregion

    #region OBF-008: StringEncryption & DecryptorIl

    [Fact]
    public async Task StringEncryption_SkipsGResourcesAndDeduplicatesLiteralsWithThreadSafeCache()
    {
        const string source = """
            public static class DupStrings
            {
                public static string First() => "SharedSecretLiteral";
                public static string Second() => "SharedSecretLiteral";
                public static string Third() => "SharedSecretLiteral";
            }
            """;

        var gResourcesBytes = BuildResources(("views/main.baml", new byte[] { 1, 2, 3, 4 }), ("label", "DoNotTouchInGResources"));
        var regularResourcesBytes = BuildResources(("greeting", "RegularResourceSecret"));

        var input = CompileAssembly(
            source,
            "StrDedup",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("StrDedup.g.resources", () => new MemoryStream(gResourcesBytes), isPublic: true),
            new ResourceDescription("StrDedup.Strings.resources", () => new MemoryStream(regularResourcesBytes), isPublic: true));

        var output = Path.Combine(_dir, "StrDedup.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption =
                {
                    Enabled = true,
                    Algorithm = EncryptionAlgorithm.Aes256,
                    EncryptConstantStrings = true,
                    EncryptResourceStrings = true,
                    MinStringLength = 3
                }
            });

            var result = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            // 3 constant ldstr call sites + 1 regular resource string = 4.
            result.Statistics.StringsEncrypted.ShouldBe(4);

            // *.g.resources must remain byte-for-byte untouched.
            var gRes = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "StrDedup.g.resources");
            gRes.CreateReader().ToArray().ShouldBe(gResourcesBytes);

            // Regular *.resources must have been encrypted.
            var regRes = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "StrDedup.Strings.resources");
            regRes.CreateReader().ToArray().ShouldNotBe(regularResourcesBytes);

            // Deduplication: only 1 encrypted entry in <StringDecryptor> RVA table (with masked framing)!
            var decryptor = module.Types.Single(t => t.Name == "<StringDecryptor>");
            var rvaField = decryptor.Fields.Single(f => f.HasFieldRVA);
            var cctor = decryptor.FindStaticConstructor()!;
            var cctorIns = cctor.Body.Instructions;
            var initIdx = cctorIns.ToList().FindIndex(i =>
                i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "InitializeArray");
            var xorIdx = cctorIns.ToList().FindIndex(initIdx + 1, i => i.OpCode == OpCodes.Xor);
            var frameMask = cctorIns[xorIdx - 1].GetLdcI4Value();
            var rawCount = BitConverter.ToInt32(rvaField.InitialValue, 0);
            rawCount.ShouldNotBe(1);
            (rawCount ^ frameMask).ShouldBe(1);

            // Cache field _c is pre-initialized in .cctor (no race on _c initialization).
            cctor.Body.Instructions.ShouldContain(i =>
                i.OpCode == OpCodes.Stsfld && i.Operand is IField && ((IField)i.Operand).Name == "_c");

            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("DupStrings")!;
            var f1 = t.GetMethod("First")!.CreateDelegate<Func<string>>();
            var f2 = t.GetMethod("Second")!.CreateDelegate<Func<string>>();
            var f3 = t.GetMethod("Third")!.CreateDelegate<Func<string>>();

            Parallel.For(0, 64, _ =>
            {
                f1().ShouldBe("SharedSecretLiteral");
                f2().ShouldBe("SharedSecretLiteral");
                f3().ShouldBe("SharedSecretLiteral");
            });
            return 0;
        });
    }

    [Fact]
    public async Task StringEncryption_HandlesTailPrefixedResourceManagerGetStringAndResetRvaStoragePreservesLocals()
    {
        var module = CreateModule("TailRm");
        var type = new TypeDefUser("Ns", "Reader", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var rmType = new TypeRefUser(module, "System.Resources", "ResourceManager",
            FrameworkReferences.Scope(module, "System.Resources", "ResourceManager"));
        var getString = new MemberRefUser(module, "GetString",
            MethodSig.CreateInstance(module.CorLibTypes.String, module.CorLibTypes.String), rmType);

        var tailMethod = new MethodDefUser(
            "TailGet",
            MethodSig.CreateStatic(module.CorLibTypes.String, new ClassSig(rmType), module.CorLibTypes.String),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Tailcall),
                    Instruction.Create(OpCodes.Callvirt, getString),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(tailMethod);

        // Also include a constrained. prefixed callvirt that must NOT be turned into a broken static call.
        var constrainedMethod = new MethodDefUser(
            "ConstrainedGet",
            MethodSig.CreateStatic(module.CorLibTypes.String, new ClassSig(rmType), module.CorLibTypes.String),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarga_S, constrainedMethod.Parameters[0]));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Constrained, rmType));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getString));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(constrainedMethod);

        module.Resources.Add(new EmbeddedResource("Ns.Strings.resources", BuildResources(("k", "SecretResourceValue"))));

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption =
            {
                Enabled = true,
                EncryptConstantStrings = false,
                EncryptResourceStrings = true,
                MinStringLength = 3
            }
        });

        var result = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // tail. callvirt GetString + ret is rewritten to tail. call Ds + ret.
        tailMethod.Body.Instructions[2].OpCode.ShouldBe(OpCodes.Tailcall);
        tailMethod.Body.Instructions[3].OpCode.ShouldBe(OpCodes.Call);
        tailMethod.Body.Instructions[3].Operand.ShouldBeAssignableTo<IMethod>()!.Name.String.ShouldBe("Ds");

        // constrained. callvirt GetString is skipped so IL stays valid.
        constrainedMethod.Body.Instructions[2].OpCode.ShouldBe(OpCodes.Constrained);
        constrainedMethod.Body.Instructions[3].OpCode.ShouldBe(OpCodes.Callvirt);

        // Verify DecryptorIl.ResetRvaStorage preserves prefix locals.
        var dummyOwner = new TypeDefUser("Obfy.Runtime", "<Dummy>", module.CorLibTypes.Object.TypeDefOrRef);
        var body = new CilBody();
        var prefixLocal = new Local(module.CorLibTypes.Int32);
        var tailLocal = new Local(module.CorLibTypes.String);
        body.Variables.Add(prefixLocal);
        body.Variables.Add(tailLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        DecryptorIl.ResetRvaStorage(dummyOwner, body, cctorPrefixCount: 1, cctorPrefixLocalCount: 1);
        body.Instructions.Count.ShouldBe(1);
        body.Variables.Count.ShouldBe(1);
        body.Variables[0].ShouldBeSameAs(prefixLocal);
    }

    #endregion

    #region OBF-009: ResourceEncryption

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ResourceEncryption_DoesNotCorruptForeignAssemblyStreamsWithMatchingName(EncryptionAlgorithm algorithm)
    {
        const string foreignSource = """
            public static class ForeignMarker { }
            """;
        var foreignBytes = new byte[] { 10, 20, 30, 40, 50, 60 };
        var foreignPath = CompileAssembly(
            foreignSource,
            "ForeignResLib",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("shared.bin", () => new MemoryStream(foreignBytes), isPublic: true));

        const string hostSource = """
            using System.IO;
            public static class HostReader
            {
                public static byte[] ReadOwn()
                {
                    using var s = typeof(HostReader).Assembly.GetManifestResourceStream("shared.bin")!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }

                public static byte[] ReadForeign()
                {
                    using var s = typeof(ForeignMarker).Assembly.GetManifestResourceStream("shared.bin")!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            """;
        var ownBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 };
        var hostInput = CompileAssembly(
            hostSource,
            "HostResApp",
            OutputKind.DynamicallyLinkedLibrary,
            [foreignPath],
            new ResourceDescription("shared.bin", () => new MemoryStream(ownBytes), isPublic: true));

        var hostOutput = Path.Combine(_dir, $"HostResApp.{algorithm}.obf.dll");
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(hostInput)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ResourceEncryption = { Enabled = true, Algorithm = algorithm }
            });
            var result = await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.ResourcesEncrypted.ShouldBe(1);
            module.Write(hostOutput);
        }

        WithLoadedAssembly(hostOutput, asm =>
        {
            var t = asm.GetType("HostReader")!;
            ((byte[])t.GetMethod("ReadOwn")!.Invoke(null, null)!).ShouldBe(ownBytes);
            ((byte[])t.GetMethod("ReadForeign")!.Invoke(null, null)!).ShouldBe(foreignBytes);
            return 0;
        }, foreignPath);
    }

    [Fact]
    public async Task ResourceEncryption_TypedLoadHandlesEmptyNamespaceAndNullName()
    {
        const string source = """
            using System.IO;
            public class GlobalType { }

            namespace DemoNs
            {
                public class NamespacedType { }
            }

            public static class TypedReader
            {
                public static byte[] ReadGlobal()
                {
                    using var s = typeof(GlobalType).Assembly.GetManifestResourceStream(typeof(GlobalType), "global.bin")!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }

                public static byte[] ReadNullName()
                {
                    using var s = typeof(DemoNs.NamespacedType).Assembly.GetManifestResourceStream(typeof(DemoNs.NamespacedType), null!)!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            """;

        var globalPayload = new byte[] { 11, 22, 33, 44, 55 };
        var nsPayload = new byte[] { 66, 77, 88, 99 };
        var input = CompileAssembly(
            source,
            "TypedRes",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("global.bin", () => new MemoryStream(globalPayload), isPublic: true),
            new ResourceDescription("DemoNs", () => new MemoryStream(nsPayload), isPublic: true));

        var output = Path.Combine(_dir, "TypedRes.obf.dll");
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ResourceEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 }
            });
            var result = await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.ResourcesEncrypted.ShouldBe(2);
            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var reader = asm.GetType("TypedReader")!;
            ((byte[])reader.GetMethod("ReadGlobal")!.Invoke(null, null)!).ShouldBe(globalPayload);
            ((byte[])reader.GetMethod("ReadNullName")!.Invoke(null, null)!).ShouldBe(nsPayload);
            return 0;
        });
    }

    [Fact]
    public async Task ResourceEncryption_DoesNotFalsePositiveOnUserResourceHelper()
    {
        const string source = """
            using System.IO;
            using System.Reflection;

            public static class UserResourceHelper
            {
                public static Stream? ReadRes(Assembly asm, string name)
                {
                    using var s = asm.GetManifestResourceStream(name);
                    if (s == null) return null;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return new MemoryStream(ms.ToArray());
                }
            }
            """;

        var payload = new byte[] { 1, 2, 3, 4 };
        var input = CompileAssembly(
            source,
            "BenignHelper",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("data.bin", () => new MemoryStream(payload), isPublic: true));

        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
        ResourceEncryptionObfuscator.ContainsObfyResourceLoader(module).ShouldBeFalse();

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ResourceEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor }
        });
        var result = await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ResourcesEncrypted.ShouldBe(1);
    }

    [Fact]
    public async Task ResourceEncryption_HandlesTailPrefixedGetManifestResourceStreamAndSkipsConstrainedPrefix()
    {
        var module = CreateModule("TailRes");
        module.Resources.Add(new EmbeddedResource(
            "data.bin",
            new byte[] { 10, 20, 30, 40 },
            dnlib.DotNet.ManifestResourceAttributes.Public));

        var type = new TypeDefUser("Ns", "ResReader", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var asmType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var getManifestResourceStream = new MemberRefUser(
            module,
            "GetManifestResourceStream",
            MethodSig.CreateInstance(new ClassSig(streamType), module.CorLibTypes.String),
            asmType);

        var tailMethod = new MethodDefUser(
            "TailRead",
            MethodSig.CreateStatic(new ClassSig(streamType), new ClassSig(asmType), module.CorLibTypes.String),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Tailcall),
                    Instruction.Create(OpCodes.Callvirt, getManifestResourceStream),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(tailMethod);

        var constrainedMethod = new MethodDefUser(
            "ConstrainedRead",
            MethodSig.CreateStatic(new ClassSig(streamType), new ClassSig(asmType), module.CorLibTypes.String),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarga_S, constrainedMethod.Parameters[0]));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Constrained, asmType));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getManifestResourceStream));
        constrainedMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(constrainedMethod);

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ResourceEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor }
        });

        var result = await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ResourcesEncrypted.ShouldBe(1);

        // Tailcall callvirt + ret must remain valid tail. call LoadResourceStream + ret.
        tailMethod.Body.Instructions[2].OpCode.Code.ShouldBe(Code.Tailcall);
        tailMethod.Body.Instructions[3].OpCode.Code.ShouldBe(Code.Call);
        tailMethod.Body.Instructions[3].Operand.ShouldBeAssignableTo<IMethod>()!.Name.String.ShouldBe("LoadResourceStream");

        // Constrained callvirt must not be rewritten into a static call.
        constrainedMethod.Body.Instructions[2].OpCode.Code.ShouldBe(Code.Constrained);
        constrainedMethod.Body.Instructions[3].OpCode.Code.ShouldBe(Code.Callvirt);
        constrainedMethod.Body.Instructions[3].Operand.ShouldBeAssignableTo<IMethod>()!.Name.String.ShouldBe("GetManifestResourceStream");
    }

    #endregion

    #region OBF-010: DependencyEmbedding

    [Fact]
    public async Task DependencyEmbedding_SkipsFrameworkAssembliesOnDisk_BumpsMaxStack_AndDisposesResolveStream()
    {
        const string depSource = "public static class CustomDep { public static int Value() => 42; }";
        var depPath = CompileAssembly(depSource, "CustomDep");

        const string hostSource = """
            using System;
            using System.Reflection;
            using System.Runtime.CompilerServices;

            public static class HostApp
            {
                public static int InitVal;

                [ModuleInitializer]
                internal static void Init()
                {
                    InitVal = 1;
                }

                public static int Main()
                {
                    int sum = CustomDep.Value() + InitVal;

                    // Also invoke <Embed>.Resolve with invalid/null args inside the child process
                    // so AppDomain.CurrentDomain.AssemblyResolve is never attached to the test host.
                    var embed = typeof(HostApp).Assembly.GetType("Obfy.Runtime.<Embed>")
                        ?? throw new InvalidOperationException("Missing <Embed>");
                    var resolve = embed.GetMethod("Resolve", BindingFlags.NonPublic | BindingFlags.Static)
                        ?? throw new InvalidOperationException("Missing Resolve");
                    if (resolve.Invoke(null, new object?[] { null, new ResolveEventArgs("invalid, PublicKeyToken=not_hex") }) != null)
                        return 101;
                    if (resolve.Invoke(null, new object?[] { null, null }) != null)
                        return 102;

                    return sum;
                }
            }
            """;
        var hostInput = CompileAssembly(hostSource, "HostWithCctor", OutputKind.ConsoleApplication, [depPath]);

        // Place framework-named DLLs right next to the input assembly (as in self-contained builds).
        File.WriteAllBytes(Path.Combine(_dir, "System.Runtime.dll"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(_dir, "System.Text.Json.dll"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(_dir, "mscorlib.dll"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(_dir, "Microsoft.CSharp.dll"), new byte[] { 1, 2, 3 });

        var outDir = Path.Combine(_dir, "isolated-out");
        Directory.CreateDirectory(outDir);
        var hostOutput = Path.Combine(outDir, "HostWithCctor.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(hostInput)))
        {
            // Force compact MaxStack == 1 with KeepOldMaxStack = true on <Module>.cctor.
            var cctor = ObfuscatorHelpers.FindOrCreateModuleInitializer(module, requireBody: true);
            cctor.Body.KeepOldMaxStack = true;
            cctor.Body.MaxStack = 1;

            // Add explicit references to System.Text.Json and mscorlib to ensure framework probing runs.
            module.GetTypeRefs(); // touch metadata
            var jsonAsmRef = new AssemblyRefUser("System.Text.Json", new Version(8, 0, 0, 0));
            var dummyType = new TypeDefUser("Ns", "RefHolder", module.CorLibTypes.Object.TypeDefOrRef);
            dummyType.Fields.Add(new FieldDefUser(
                "F",
                new FieldSig(new ClassSig(new TypeRefUser(module, "System.Text.Json", "JsonDocument", jsonAsmRef))),
                FieldAttributes.Private | FieldAttributes.Static));
            module.Types.Add(dummyType);

            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                DependencyEmbedding = { Enabled = true, IncludePatterns = ["*"] }
            });
            context.InputPath = hostInput;

            var result = await new DependencyEmbeddingObfuscator(NullLogger<DependencyEmbeddingObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.AssembliesEmbedded.ShouldBe(1);

            module.Resources.ShouldContain(r => r.Name == "Obfy.Embedded.CustomDep.dll");
            module.Resources.ShouldNotContain(r => r.Name == "Obfy.Embedded.System.Text.Json.dll");
            module.Resources.ShouldNotContain(r => r.Name == "Obfy.Embedded.System.Runtime.dll");
            module.Resources.ShouldNotContain(r => r.Name == "Obfy.Embedded.mscorlib.dll");
            module.Resources.ShouldNotContain(r => r.Name == "Obfy.Embedded.Microsoft.CSharp.dll");

            cctor.Body.MaxStack.ShouldBeGreaterThanOrEqualTo((ushort)8);

            var embedType = module.Types.Single(t => t.Name == "<Embed>");
            var resolve = embedType.FindMethod("Resolve")!;
            resolve.Body.ExceptionHandlers.Count.ShouldBe(2);
            resolve.Body.ExceptionHandlers.ShouldContain(eh => eh.HandlerType == ExceptionHandlerType.Catch);
            resolve.Body.ExceptionHandlers.ShouldContain(eh => eh.HandlerType == ExceptionHandlerType.Finally);

            module.Write(hostOutput);
        }

        // Run HostWithCctor.obf.dll in a fresh child process without CustomDep.dll in outDir
        // so <Embed>.Register() never attaches AssemblyResolve to the xUnit test host AppDomain.
        var hostRcSrc = Path.ChangeExtension(typeof(Wave1DataAndRenamingFixesTests).Assembly.Location, ".runtimeconfig.json");
        var hostRcDest = Path.ChangeExtension(hostOutput, ".runtimeconfig.json");
        File.Exists(hostRcSrc).ShouldBeTrue($"Expected runtimeconfig at {hostRcSrc}");
        File.Copy(hostRcSrc, hostRcDest, overwrite: true);

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = outDir
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("--runtimeconfig");
        psi.ArgumentList.Add(hostRcDest);
        psi.ArgumentList.Add(hostOutput);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue("Isolated embedded-dependency process timed out.");
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        proc.ExitCode.ShouldBe(43, $"stdout: {stdout}\nstderr: {stderr}");
    }

    #endregion

    #region OBF-011: SymbolRenaming, NameGenerator & ClosedSet

    [Fact]
    public async Task SymbolRenaming_WithInclusions_StillRenamesInjectedHelpers()
    {
        const string source = """
            public class TargetClass
            {
                public static string GetSecret() => "SecretStringInTarget";
            }
            public class UntouchedClass
            {
                public static string Stay() => "Untouched";
            }
            """;

        var input = CompileAssembly(source, "InclusionsHelpers");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                RenameTypes = true,
                RenameMethods = true,
                RenameNamespaces = true,
                PreservePublicApi = false
            },
            Inclusions = { Types = ["TargetClass"] }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        module.Types.ShouldNotContain(t => t.Name == "<StringDecryptor>");
        module.Types.ShouldNotContain(t => t.Namespace == "Obfy.Runtime");
        module.Types.ShouldContain(t => t.Name == "UntouchedClass");
        module.Types.ShouldNotContain(t => t.Name == "TargetClass");
    }

    [Fact]
    public async Task SymbolRenaming_ReservesExistingNamesToAvoidCollisions()
    {
        var module = CreateModule("CollisionGuard");
        var type = new TypeDefUser("AppNs", "Keeper", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        // Kept method named "a" (excluded via ObfuscationAttribute) and renamable method "Secret".
        var keptA = new MethodDefUser("a", MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        var attrType = new TypeRefUser(module, "System.Reflection", "ObfuscationAttribute",
            FrameworkReferences.Scope(module, "System.Reflection", "ObfuscationAttribute"));
        var attr = new CustomAttribute(new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), attrType));
        attr.NamedArguments.Add(new CANamedArgument(false, module.CorLibTypes.Boolean, "Exclude",
            new CAArgument(module.CorLibTypes.Boolean, true)));
        keptA.CustomAttributes.Add(attr);
        type.Methods.Add(keptA);

        var secret = new MethodDefUser("Secret", MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        type.Methods.Add(secret);

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                RenameTypes = false,
                RenameMethods = true,
                RenameNamespaces = false
            }
        });

        var result = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        keptA.Name.String.ShouldBe("a");
        secret.Name.String.ShouldNotBe("a");
        secret.Name.String.ShouldNotBe("Secret");
        type.Methods.Count(m => m.Name == "a").ShouldBe(1);
    }

    [Fact]
    public void NameGenerator_GenerateForSource_EmitsZeroFormatCharsAndHonorsReserve()
    {
        var generator = new NameGenerator();
        generator.Reserve("a");
        generator.ReserveRange(["b", "c"]);

        generator.Generate(NamingMode.Sequential).ShouldBe("d");

        for (var i = 0; i < 200; i++)
        {
            var id = generator.GenerateForSource($"Symbol{i}", NamingMode.Unreadable);
            id.ShouldStartWith("_");
            id.Length.ShouldBeGreaterThan(1);
            foreach (var ch in id)
            {
                CharUnicodeInfo.GetUnicodeCategory(ch).ShouldNotBe(UnicodeCategory.Format);
            }
            Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(id).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ClosedSet_XamlExcludedTypes_PreserveNamesWhileStillGettingStringProtection()
    {
        const string libSource = """
            namespace WpfLib.Controls
            {
                public sealed class FancyCard
                {
                    public static string SecretText() => "CardSecretShouldBeEncrypted";
                }
            }
            """;
        const string appSource = """
            using WpfLib.Controls;
            namespace WpfApp
            {
                public sealed class MainWindow
                {
                    public static string Show() => FancyCard.SecretText();
                }
            }
            """;

        var libPath = CompileAssembly(libSource, "WpfLib");
        var appPath = CompileAssembly(appSource, "WpfApp", OutputKind.DynamicallyLinkedLibrary, [libPath]);
        var outDir = Path.Combine(_dir, "closed-xaml-out");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                RenameTypes = true,
                RenameMethods = true,
                RenameNamespaces = true,
                PreservePublicApi = false,
                PreserveXaml = false
            },
            Metadata = { RemoveDebugInfo = false, RemoveAttributes = false, StripDocumentation = false }
        };

        using var container = BuildContainer();
        var processor = container.Resolve<IClosedSetProcessor>();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreserveXaml = false } },
                new ClosedSetInput
                {
                    AssemblyPath = appPath,
                    Hints = new ProjectSettingsHints
                    {
                        PreserveXaml = true,
                        XamlTypes = ["WpfApp.MainWindow", "WpfLib.Controls.FancyCard"]
                    }
                }
            ],
            outDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);

        var outLib = Path.Combine(outDir, "WpfLib.dll");
        var outApp = Path.Combine(outDir, "WpfApp.dll");
        using (var libMod = ModuleDefMD.Load(File.ReadAllBytes(outLib)))
        {
            var fancyCard = libMod.GetTypes().Single(t => t.FullName == "WpfLib.Controls.FancyCard");
            var secretMethod = fancyCard.Methods.Single(m => m.Name == "SecretText");
            // StringEncryption MUST still have encrypted the literal inside FancyCard!
            secretMethod.Body.Instructions.ShouldNotContain(i =>
                i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "CardSecretShouldBeEncrypted"));
        }

        WithLoadedAssembly(outApp, asm =>
        {
            asm.GetType("WpfApp.MainWindow")!.GetMethod("Show")!.Invoke(null, null)
                .ShouldBe("CardSecretShouldBeEncrypted");
            return 0;
        }, outLib);
    }

    [Fact]
    public async Task SymbolRenaming_SkipsComImportTypes()
    {
        const string source = """
            using System.Runtime.InteropServices;

            [ComImport]
            [Guid("11111111-2222-3333-4444-555555555555")]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface IComTarget
            {
                void Ping();
            }

            public class RegularType
            {
                public void Work() { }
            }
            """;

        var input = CompileAssembly(source, "ComImportTest");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                RenameTypes = true,
                RenameMethods = true,
                PreservePublicApi = false
            }
        });

        var result = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var comType = module.Types.Single(t => t.Name == "IComTarget");
        comType.IsImport.ShouldBeTrue();
        comType.Methods.Single().Name.String.ShouldBe("Ping");
        module.Types.ShouldNotContain(t => t.Name == "RegularType");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SymbolRenaming_PreservesResxResourceManagerResourcesWhileRenamingWinFormsResources(bool encryptStrings)
    {
        const string source = """
            using System.Reflection;
            using System.Resources;

            namespace App.Properties
            {
                public class Strings
                {
                    public static string? GetGreeting() =>
                        new ResourceManager("App.Properties.Strings", typeof(Strings).Assembly).GetString("Greeting");
                }
            }

            namespace App.Forms
            {
                public class DemoForm { }
            }
            """;

        var resBytes = BuildResources(("Greeting", "HelloFromResx"));
        var input = CompileAssembly(
            source,
            "ResxAndForm",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("App.Properties.Strings.resources", () => new MemoryStream(resBytes), isPublic: true),
            new ResourceDescription("App.Forms.DemoForm.resources", () => new MemoryStream([1, 2, 3]), isPublic: true));

        var output = Path.Combine(_dir, $"ResxAndForm.{encryptStrings}.obf.dll");
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption =
                {
                    Enabled = encryptStrings,
                    EncryptConstantStrings = true,
                    EncryptResourceStrings = false,
                    MinStringLength = 3
                },
                SymbolRenaming =
                {
                    Enabled = true,
                    Mode = NamingMode.Sequential,
                    RenameTypes = true,
                    RenameMethods = true,
                    RenameNamespaces = true,
                    PreservePublicApi = false
                }
            };
            var context = PipelineContext.ForAssembly(module, settings);

            if (encryptStrings)
            {
                (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                    .ObfuscateAsync(context)).Success.ShouldBeTrue();
            }

            (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();

            module.Resources.ShouldContain(r => r.Name == "App.Properties.Strings.resources");
            module.Resources.ShouldNotContain(r => r.Name == "App.Forms.DemoForm.resources");
            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var method = asm.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0);
            method.Invoke(null, null).ShouldBe("HelloFromResx");
            return 0;
        });
    }

    [Fact]
    public async Task SymbolRenaming_PreservesResxResourceManagerResources_WhenShortPlaintextLiteralRemainsUnderStringEncryption()
    {
        const string source = """
            using System.Resources;

            namespace App.Properties
            {
                public class Strings
                {
                    public static string GetGreetingWithShortTag()
                    {
                        var tag = "OK";
                        var rm = new ResourceManager("App.Properties.Strings", typeof(Strings).Assembly);
                        return $"{tag}:{rm.GetString("Greeting")}";
                    }
                }
            }

            namespace App.Forms
            {
                public class DemoForm { }
            }
            """;

        var resBytes = BuildResources(("Greeting", "HelloFromResx"));
        var input = CompileAssembly(
            source,
            "ResxShortLiteral",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("App.Properties.Strings.resources", () => new MemoryStream(resBytes), isPublic: true),
            new ResourceDescription("App.Forms.DemoForm.resources", () => new MemoryStream([1, 2, 3]), isPublic: true));

        var output = Path.Combine(_dir, "ResxShortLiteral.obf.dll");
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption =
                {
                    Enabled = true,
                    EncryptConstantStrings = true,
                    EncryptResourceStrings = false,
                    MinStringLength = 3
                },
                SymbolRenaming =
                {
                    Enabled = true,
                    Mode = NamingMode.Sequential,
                    RenameTypes = true,
                    RenameMethods = true,
                    RenameNamespaces = true,
                    PreservePublicApi = false
                }
            };
            var context = PipelineContext.ForAssembly(module, settings);

            (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();

            // Confirm "OK" remained a plaintext ldstr while "App.Properties.Strings" was encrypted.
            var stringsType = module.Types.Single(t => t.FullName == "App.Properties.Strings");
            var method = stringsType.FindMethod("GetGreetingWithShortTag")!;
            method.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "OK"));
            method.Body.Instructions.ShouldNotContain(i =>
                i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "App.Properties.Strings"));

            (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();

            module.Resources.ShouldContain(r => r.Name == "App.Properties.Strings.resources");
            module.Resources.ShouldNotContain(r => r.Name == "App.Forms.DemoForm.resources");
            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var method = asm.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0);
            method.Invoke(null, null).ShouldBe("OK:HelloFromResx");
            return 0;
        });
    }

    [Fact]
    public async Task SymbolRenaming_OverloadedIndexersShareDefaultMemberName_AndReservesRaisePrefix()
    {
        var module = CreateModule("IndexerAndRaise");
        var type = new TypeDefUser("AppNs", "Bag", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        // Add [DefaultMember("Item")] on Bag and two overloaded indexers ("Item").
        var defaultMemberType = FrameworkReferences.Type(module, "System.Reflection", "DefaultMemberAttribute");
        var dmCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), defaultMemberType);
        var dmAttr = new CustomAttribute(dmCtor);
        dmAttr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.String, "Item"));
        type.CustomAttributes.Add(dmAttr);

        static PropertyDef CreateIndexer(ModuleDef m, TypeDef owner, TypeSig indexParam, string getterName)
        {
            var getter = new MethodDefUser(
                getterName,
                MethodSig.CreateInstance(m.CorLibTypes.Int32, indexParam),
                MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
            {
                Body = new CilBody { Instructions = { Instruction.CreateLdcI4(1), Instruction.Create(OpCodes.Ret) } }
            };
            owner.Methods.Add(getter);
            var prop = new PropertyDefUser("Item", PropertySig.CreateInstance(m.CorLibTypes.Int32, indexParam))
            {
                GetMethod = getter
            };
            owner.Properties.Add(prop);
            return prop;
        }

        var intIndexer = CreateIndexer(module, type, module.CorLibTypes.Int32, "get_Item");
        var strIndexer = CreateIndexer(module, type, module.CorLibTypes.String, "get_Item");

        // Also add an excluded method named "raise_a" and a renamable method "Work".
        var raiseA = new MethodDefUser("raise_a", MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        var obfAttrType = FrameworkReferences.Type(module, "System.Reflection", "ObfuscationAttribute");
        var obfAttr = new CustomAttribute(new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), obfAttrType));
        obfAttr.NamedArguments.Add(new CANamedArgument(false, module.CorLibTypes.Boolean, "Exclude",
            new CAArgument(module.CorLibTypes.Boolean, true)));
        raiseA.CustomAttributes.Add(obfAttr);
        type.Methods.Add(raiseA);

        var work = new MethodDefUser("Work", MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        type.Methods.Add(work);

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                RenameTypes = false,
                RenameMethods = true,
                RenameProperties = true,
                RenameNamespaces = false,
                PreservePublicApi = false
            }
        });

        var result = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Both overloaded indexers must share one new name and match [DefaultMember].
        intIndexer.Name.String.ShouldNotBe("Item");
        strIndexer.Name.String.ShouldBe(intIndexer.Name.String);
        var updatedDm = type.CustomAttributes
            .Single(a => a.TypeFullName.EndsWith(".DefaultMemberAttribute", StringComparison.Ordinal))
            .ConstructorArguments[0].Value.ToString();
        updatedDm.ShouldBe(intIndexer.Name.String);

        // "a" was reserved from "raise_a", so "Work" must not collide with "a".
        work.Name.String.ShouldNotBe("a");
        work.Name.String.ShouldNotBe("Work");
    }

    [Fact]
    public void SymbolRenaming_ClosedSetUpdatesNestedExportedTypesAndOtherMethods()
    {
        var lib = CreateModule("TargetLib");
        var outer = new TypeDefUser("LibNs", "Outer", lib.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        var inner = new TypeDefUser(UTF8String.Empty, "Inner", lib.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NestedPublic | TypeAttributes.Class
        };
        outer.NestedTypes.Add(inner);
        lib.Types.Add(outer);

        // Add PropertyDef with OtherMethods and EventDef with OtherMethods on outer.
        var propGetter = new MethodDefUser("get_Item", MethodSig.CreateInstance(lib.CorLibTypes.Int32),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
        {
            Body = new CilBody { Instructions = { Instruction.CreateLdcI4(1), Instruction.Create(OpCodes.Ret) } }
        };
        var propOther = new MethodDefUser("other_Item", MethodSig.CreateInstance(lib.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        outer.Methods.Add(propGetter);
        outer.Methods.Add(propOther);
        var prop = new PropertyDefUser("Item", PropertySig.CreateInstance(lib.CorLibTypes.Int32))
        {
            GetMethod = propGetter
        };
        prop.OtherMethods.Add(propOther);
        outer.Properties.Add(prop);

        var evtAdd = new MethodDefUser("add_Ping", MethodSig.CreateInstance(lib.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        var evtOther = new MethodDefUser("other_Ping", MethodSig.CreateInstance(lib.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        outer.Methods.Add(evtAdd);
        outer.Methods.Add(evtOther);
        var evt = new EventDefUser("Ping", lib.CorLibTypes.Object.TypeDefOrRef)
        {
            AddMethod = evtAdd
        };
        evt.OtherMethods.Add(evtOther);
        outer.Events.Add(evt);

        var forwarder = CreateModule("Forwarder");
        var libRef = new AssemblyRefUser("TargetLib", new Version(1, 0, 0, 0));
        var exportedOuter = new ExportedTypeUser(forwarder, 0, "LibNs", "Outer", TypeAttributes.Public, libRef);
        var exportedInner = new ExportedTypeUser(forwarder, 0, UTF8String.Empty, "Inner", TypeAttributes.NestedPublic, exportedOuter);
        forwarder.ExportedTypes.Add(exportedOuter);
        forwarder.ExportedTypes.Add(exportedInner);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                RenameTypes = true,
                RenameProperties = true,
                RenameEvents = true,
                RenameNamespaces = true,
                PreservePublicApi = false
            }
        };

        new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .RenameClosedSet(
                [
                    (lib, settings, PipelineContext.ForAssembly(lib, settings)),
                    (forwarder, settings, PipelineContext.ForAssembly(forwarder, settings))
                ]);

        outer.Name.String.ShouldNotBe("Outer");
        inner.Name.String.ShouldNotBe("Inner");
        exportedOuter.TypeName.ShouldBe(outer.Name);
        exportedOuter.TypeNamespace.ShouldBe(outer.Namespace);
        exportedInner.TypeName.ShouldBe(inner.Name);
        exportedInner.TypeNamespace.ShouldBe(UTF8String.Empty);

        propOther.Name.String.ShouldNotBe("other_Item");
        evtOther.Name.String.ShouldNotBe("other_Ping");
    }

    #endregion

    #region OBF-012: MetadataRemoval & Watermark

    [Fact]
    public async Task MetadataRemoval_StripsReturnParamGenericParamTupleElementNamesAndHonorsExclusions()
    {
        const string source = """
            using System.Reflection;
            using System.Runtime.CompilerServices;

            public class GenericHost<[CompilerGenerated] T>
            {
                [return: CompilerGenerated]
                public (int First, string Second) MakeTuple<[CompilerGenerated] U>(U value)
                    => (1, value?.ToString() ?? "");
            }

            [Obfuscation(Exclude = true)]
            public class ExcludedHost
            {
                [CompilerGenerated]
                public int ExcludedField;

                [CompilerGenerated]
                public void ExcludedMethod() { }
            }
            """;

        var input = CompileAssembly(source, "MetaTargets");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Metadata = { RemoveAttributes = true, RemoveDebugInfo = false, StripDocumentation = false }
        });

        var result = await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var host = module.Types.Single(t => t.Name.String.StartsWith("GenericHost", StringComparison.Ordinal));
        host.GenericParameters.Single().CustomAttributes.ShouldNotContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");

        var makeTuple = host.FindMethod("MakeTuple")!;
        makeTuple.GenericParameters.Single().CustomAttributes.ShouldNotContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
        makeTuple.CustomAttributes.ShouldNotContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.TupleElementNamesAttribute");
        var returnParam = makeTuple.ParamDefs.Single(p => p.Sequence == 0);
        returnParam.CustomAttributes.ShouldNotContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
        returnParam.CustomAttributes.ShouldNotContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.TupleElementNamesAttribute");

        var excluded = module.Types.Single(t => t.Name == "ExcludedHost");
        excluded.FindField("ExcludedField")!.CustomAttributes.ShouldContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
        excluded.FindMethod("ExcludedMethod")!.CustomAttributes.ShouldContain(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
    }

    [Fact]
    public async Task MetadataRemoval_MethodOnlyInclusions_PreservesTypeFieldPropertyAndEventAttributesOutsideInclusions()
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;

            public class MixedScopeHost<[CompilerGenerated] T>
            {
                [CompilerGenerated]
                public int UntouchedField;

                [CompilerGenerated]
                public int UntouchedProp { get; set; }

                [CompilerGenerated]
                public event EventHandler? UntouchedEvent;

                [CompilerGenerated]
                public void IncludedMethod() => UntouchedEvent?.Invoke(this, EventArgs.Empty);

                [CompilerGenerated]
                public void UntouchedMethod() { }
            }
            """;

        var input = CompileAssembly(source, "MetaMethodInclusions");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Metadata = { RemoveAttributes = true, RemoveDebugInfo = false, StripDocumentation = false },
            Inclusions = { Methods = ["IncludedMethod"] }
        });

        var result = await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var host = module.Types.Single(t => t.Name.String.StartsWith("MixedScopeHost", StringComparison.Ordinal));
        const string cgAttr = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

        host.FindMethod("IncludedMethod")!.CustomAttributes.ShouldNotContain(a => a.TypeFullName == cgAttr);
        host.FindMethod("UntouchedMethod")!.CustomAttributes.ShouldContain(a => a.TypeFullName == cgAttr);
        host.GenericParameters.Single().CustomAttributes.ShouldContain(a => a.TypeFullName == cgAttr);
        host.FindField("UntouchedField")!.CustomAttributes.ShouldContain(a => a.TypeFullName == cgAttr);
        host.FindProperty("UntouchedProp")!.CustomAttributes.ShouldContain(a => a.TypeFullName == cgAttr);
        host.Events.Single(e => e.Name == "UntouchedEvent").CustomAttributes.ShouldContain(a => a.TypeFullName == cgAttr);
    }

    [Fact]
    public async Task WatermarkObfuscator_DoesNotHijackUserWatermarkAttributeInAnotherNamespace()
    {
        const string source = """
            using System;

            [assembly: MyApp.WatermarkAttribute(42)]

            namespace MyApp
            {
                [AttributeUsage(AttributeTargets.Assembly)]
                public sealed class WatermarkAttribute : Attribute
                {
                    public int Code { get; }
                    public WatermarkAttribute(int code) => Code = code;
                }
            }
            """;

        var input = CompileAssembly(source, "UserWatermark");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Watermark = { Enabled = true, Id = "obfy-build-99" }
        });

        var result = await new WatermarkObfuscator(NullLogger<WatermarkObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(1);

        // User's MyApp.WatermarkAttribute and its assembly attribute must remain intact.
        module.Types.ShouldContain(t => t.Namespace == "MyApp" && t.Name == "WatermarkAttribute");
        module.Assembly.CustomAttributes.ShouldContain(a =>
            a.TypeFullName == "MyApp.WatermarkAttribute" && Equals(a.ConstructorArguments[0].Value, 42));

        // Obfy's Obfy.Runtime.WatermarkAttribute must be injected separately.
        module.Types.ShouldContain(t =>
            t.Namespace == WatermarkObfuscator.AttributeNamespace && t.Name == WatermarkObfuscator.AttributeTypeName);
        var obfyAttr = module.Assembly.CustomAttributes.Single(a =>
            a.TypeFullName == $"{WatermarkObfuscator.AttributeNamespace}.{WatermarkObfuscator.AttributeTypeName}");
        obfyAttr.ConstructorArguments[0].Value.ToString().ShouldBe("obfy-build-99");
    }

    #endregion
}
