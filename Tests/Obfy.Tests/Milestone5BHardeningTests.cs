using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using FieldAttributes = dnlib.DotNet.FieldAttributes;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Milestone5BHardeningTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-m5b");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ConstantEncryption_UsesRvaFieldAndIndexSaltedXor_ProducingDistinctCiphertextAndCorrectValues(EncryptionAlgorithm algorithm)
    {
        const string source = """
            public static class ConstantsHost
            {
                public static int A() => 424242;
                public static int B() => 424242;
                public static int C() => 424242;
                public static long L1() => 1234567890123L;
                public static long L2() => 1234567890123L;
                public static float F() => 3.25f;
                public static double D() => 6.5;
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, $"ConstRva_{algorithm}", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ConstantEncryption = { Enabled = true, Algorithm = algorithm }
        });

        var result = await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBe(7);

        var decryptor = module.Types.Single(t => t.Name == "<ConstantDecryptor>");
        var cctor = decryptor.FindStaticConstructor()!;
        // Only the 32-byte key uses inline stelem.i1.
        cctor.Body.Instructions.Count(i => i.OpCode == OpCodes.Stelem_I1).ShouldBe(32);

        if (algorithm == EncryptionAlgorithm.Aes256)
        {
            cctor.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Call && ((IMethod)i.Operand).Name == "InitializeArray");

            var rvaField = decryptor.Fields.Single(f => f.HasFieldRVA);
            var blobs = UnpackBlobs(rvaField.InitialValue, cctor);
            blobs.Count.ShouldBe(7);
            blobs[0].ShouldNotBe(blobs[1]);
            blobs[1].ShouldNotBe(blobs[2]);
            blobs[0].ShouldNotBe(blobs[2]);
            blobs[3].ShouldNotBe(blobs[4]);
        }
        else
        {
            decryptor.Fields.ShouldNotContain(f => f.HasFieldRVA);
            cctor.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Call && ((IMethod)i.Operand).Name == "InitializeArray");
            for (var r = 0; r < 4; r++)
                decryptor.FindField($"_r{r}").ShouldNotBeNull();

            var hostType = module.Types.Single(t => t.Name == "ConstantsHost");
            static (int Encoded, int Salt) ReadStatelessInt32Call(MethodDef m)
            {
                var ins = m.Body.Instructions;
                var callIdx = ins.ToList().FindIndex(i => i.OpCode == OpCodes.Call);
                callIdx.ShouldBeGreaterThanOrEqualTo(2);
                ((IMethod)ins[callIdx].Operand).MethodSig.Params.Count.ShouldBe(2);
                return (ins[callIdx - 2].GetLdcI4Value(), ins[callIdx - 1].GetLdcI4Value());
            }

            static (long Encoded, long Salt) ReadStatelessInt64Call(MethodDef m)
            {
                var ins = m.Body.Instructions;
                var callIdx = ins.ToList().FindIndex(i => i.OpCode == OpCodes.Call);
                callIdx.ShouldBeGreaterThanOrEqualTo(2);
                ((IMethod)ins[callIdx].Operand).MethodSig.Params.Count.ShouldBe(2);
                return ((long)ins[callIdx - 2].Operand, (long)ins[callIdx - 1].Operand);
            }

            var a = ReadStatelessInt32Call(hostType.FindMethod("A")!);
            var b = ReadStatelessInt32Call(hostType.FindMethod("B")!);
            var c = ReadStatelessInt32Call(hostType.FindMethod("C")!);
            new[] { a.Encoded, b.Encoded, c.Encoded }.Distinct().Count().ShouldBe(3);
            new[] { a.Salt, b.Salt, c.Salt }.Distinct().Count().ShouldBe(3);
            a.Encoded.ShouldNotBe(424242);
            b.Encoded.ShouldNotBe(424242);
            c.Encoded.ShouldNotBe(424242);

            var l1 = ReadStatelessInt64Call(hostType.FindMethod("L1")!);
            var l2 = ReadStatelessInt64Call(hostType.FindMethod("L2")!);
            l1.Encoded.ShouldNotBe(l2.Encoded);
            l1.Salt.ShouldNotBe(l2.Salt);
            l1.Encoded.ShouldNotBe(1234567890123L);
            l2.Encoded.ShouldNotBe(1234567890123L);
        }

        var output = Path.Combine(_dir, $"ConstRva_{algorithm}.obf.dll");
        module.Write(output);

        WithLoadedAssembly(output, asm =>
        {
            var host = asm.GetType("ConstantsHost")!;
            host.GetMethod("A")!.Invoke(null, null).ShouldBe(424242);
            host.GetMethod("B")!.Invoke(null, null).ShouldBe(424242);
            host.GetMethod("C")!.Invoke(null, null).ShouldBe(424242);
            host.GetMethod("L1")!.Invoke(null, null).ShouldBe(1234567890123L);
            host.GetMethod("L2")!.Invoke(null, null).ShouldBe(1234567890123L);
            host.GetMethod("F")!.Invoke(null, null).ShouldBe(3.25f);
            host.GetMethod("D")!.Invoke(null, null).ShouldBe(6.5);
        });
    }

    [Fact]
    public async Task ConstantEncryption_And_StringEncryption_ZeroItems_InjectNoDeadDecryptor()
    {
        const string source = """
            public static class Minimal
            {
                public static int Small() => 1;
                public static string Short() => "ok";
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "ZeroDecryptors", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 5 },
            ConstantEncryption = { Enabled = true, IntegerThreshold = 2 }
        });

        var strResult = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        var constResult = await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);

        strResult.Success.ShouldBeTrue(strResult.ErrorMessage);
        constResult.Success.ShouldBeTrue(constResult.ErrorMessage);
        strResult.Statistics.StringsEncrypted.ShouldBe(0);
        constResult.Statistics.ConstantsEncrypted.ShouldBe(0);

        module.Types.ShouldNotContain(t => t.Name == "<StringDecryptor>");
        module.Types.ShouldNotContain(t => t.Name == "<ConstantDecryptor>");
        context.InjectedHelpers.ShouldBeEmpty();
    }

    [Fact]
    public async Task Virtualization_PendingFallback_InjectsDeferredDecryptorsWhenPhase10And11EncryptedZeroItems()
    {
        const string source = """
            public static class Lib
            {
                public static void Noop() { }
                public static string GetSecret() => "DeferredVmString";
                public static int GetMagic() => 987654;
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "DeferredFallback", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var lib = module.Types.Single(t => t.Name == "Lib");
        var noop = lib.FindMethod("Noop")!;
        var getSecret = lib.FindMethod("GetSecret")!;
        var getMagic = lib.FindMethod("GetMagic")!;

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor },
            Virtualization = { Enabled = true }
        });

        (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        // All literals were in VM-selected methods, so 0 items were encrypted and no dead decryptors exist yet.
        module.Types.ShouldNotContain(t => t.Name == "<StringDecryptor>");
        module.Types.ShouldNotContain(t => t.Name == "<ConstantDecryptor>");

        // Push both methods past the VM u16 branch offset limit so EncodeFinal drops them.
        foreach (var m in new[] { getSecret, getMagic })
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

        var vmResult = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        vmResult.Success.ShouldBeTrue(vmResult.ErrorMessage);

        var strDecryptor = module.Types.Single(t => t.Name == "<StringDecryptor>");
        var constDecryptor = module.Types.Single(t => t.Name == "<ConstantDecryptor>");
        context.InjectedHelpers.ContainsKey(strDecryptor).ShouldBeTrue();
        context.InjectedHelpers.ContainsKey(constDecryptor).ShouldBeTrue();
        getSecret.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "DeferredVmString"));
        getMagic.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldc_I4 && Equals(i.Operand, 987654));

        var output = Path.Combine(_dir, "DeferredFallback.obf.dll");
        module.Write(output);

        WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("Lib")!;
            t.GetMethod("GetSecret")!.Invoke(null, null).ShouldBe("DeferredVmString");
            t.GetMethod("GetMagic")!.Invoke(null, null).ShouldBe(987654);
        });
    }

    [Fact]
    public async Task ReferenceProxy_NonVirtualCallvirt_EmitsNullCheckAndLdftn_AndThrowsNullReferenceException()
    {
        const string source = """
            public class Receiver
            {
                public string NonVirtualEcho(string value) => "ok:" + value;
                public virtual string VirtualEcho(string value) => "virt:" + value;
            }

            public static class Callers
            {
                public static string CallNonVirtual(Receiver? r, string value) => r!.NonVirtualEcho(value);
                public static string CallVirtual(Receiver? r, string value) => r!.VirtualEcho(value);
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "RefProxyNonVirt", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection = { ReferenceProxy = true }
        });

        var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var callers = module.Types.Single(t => t.Name == "Callers");
        var nonVirtProxy = FindProxyCalledBy(callers.FindMethod("CallNonVirtual")!);
        nonVirtProxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Throw);
        nonVirtProxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldelem_I);
        nonVirtProxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Calli);
        nonVirtProxy.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldvirtftn);
        var nonVirtCctor = nonVirtProxy.DeclaringType.FindStaticConstructor()!;
        nonVirtCctor.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldftn && i.Operand is IMethod m && m.Name == "NonVirtualEcho").ShouldBeTrue();

        var virtProxy = FindProxyCalledBy(callers.FindMethod("CallVirtual")!);
        virtProxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldvirtftn);

        var output = Path.Combine(_dir, "RefProxyNonVirt.obf.dll");
        module.Write(output);

        WithLoadedAssembly(output, asm =>
        {
            var receiverType = asm.GetType("Receiver")!;
            var instance = Activator.CreateInstance(receiverType)!;
            var callersType = asm.GetType("Callers")!;
            var callNonVirt = callersType.GetMethod("CallNonVirtual")!;
            var callVirt = callersType.GetMethod("CallVirtual")!;

            callNonVirt.Invoke(null, [instance, "x"]).ShouldBe("ok:x");
            callVirt.Invoke(null, [instance, "y"]).ShouldBe("virt:y");

            var nonVirtEx = Should.Throw<TargetInvocationException>(() => callNonVirt.Invoke(null, [null, "x"]));
            nonVirtEx.InnerException.ShouldBeOfType<NullReferenceException>();

            var virtEx = Should.Throw<TargetInvocationException>(() => callVirt.Invoke(null, [null, "y"]));
            virtEx.InnerException.ShouldBeOfType<NullReferenceException>();
        });
    }

    [Fact]
    public async Task ResourceEncryption_WithSymbolRenaming_UpdatesDecryptorAndDecryptsRenamedDerivedResource()
    {
        const string source = """
            using System.IO;
            using System.Text;

            namespace Demo.Forms
            {
                public class MainView
                {
                    public static string ReadOwnResource()
                    {
                        var asm = typeof(MainView).Assembly;
                        var name = typeof(MainView).FullName + ".resources";
                        using var stream = asm.GetManifestResourceStream(name);
                        if (stream == null)
                            return "<missing:" + name + ">";
                        using var reader = new StreamReader(stream, Encoding.UTF8);
                        return reader.ReadToEnd();
                    }
                }
            }
            """;

        var dllPath = CompileWithResource(
            _dir,
            "DerivedRes",
            source,
            "Demo.Forms.MainView.resources",
            "derived-resource-secret"u8.ToArray());

        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ResourceEncryption =
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Aes256,
                IncludePatterns = ["*"],
                ExcludePatterns = ["Obfy.Embedded.*"]
            },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                RenameTypes = true,
                RenameNamespaces = true,
                RenameMethods = true
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var renamedResourceName = module.Resources.Single().Name.String;
        renamedResourceName.ShouldNotBe("Demo.Forms.MainView.resources");
        renamedResourceName.ShouldEndWith(".resources");

        var cctor = context.ResourceDecryptorCctors[module];
        cctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr).ShouldBeEmpty();
        var hashName = cctor.DeclaringType.Methods.Single(m =>
            m.HasBody &&
            m.MethodSig?.RetType.ElementType == ElementType.I8 &&
            m.MethodSig.Params.Count == 1 &&
            m.MethodSig.Params[0].ElementType == ElementType.String);
        var initSeed = (long)hashName.Body.Instructions.First(i => i.OpCode == OpCodes.Ldc_I8).Operand!;
        var salt = unchecked((long)(14695981039346656037UL ^ (ulong)initSeed));
        var cctorHashes = cctor.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Ldc_I8)
            .Select(i => (long)i.Operand)
            .ToList();
        cctorHashes.ShouldContain(ResourceEncryptionObfuscator.ComputeSaltedNameHash(renamedResourceName, salt));
        cctorHashes.ShouldNotContain(ResourceEncryptionObfuscator.ComputeSaltedNameHash("Demo.Forms.MainView.resources", salt));

        var output = Path.Combine(_dir, "DerivedRes.obf.dll");
        module.Write(output);

        WithLoadedAssembly(output, asm =>
        {
            var type = asm.GetTypes().Single(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Any(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0));
            var method = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0);
            method.Invoke(null, null).ShouldBe("derived-resource-secret");
        });
    }

    [Fact]
    public async Task ResourceEncryption_WithClosedSetSymbolRenaming_UpdatesCctorAndDecryptsRenamedDerivedResource()
    {
        const string source = """
            using System.IO;
            using System.Text;

            namespace ClosedForms
            {
                public class PanelView
                {
                    public static string ReadResource()
                    {
                        var name = typeof(PanelView).FullName + ".resources";
                        using var stream = typeof(PanelView).Assembly.GetManifestResourceStream(name);
                        if (stream == null)
                            return "<missing:" + name + ">";
                        using var reader = new StreamReader(stream, Encoding.UTF8);
                        return reader.ReadToEnd();
                    }
                }
            }
            """;

        var dllPath = CompileWithResource(
            _dir,
            "ClosedDerivedRes",
            source,
            "ClosedForms.PanelView.resources",
            "closed-derived-secret"u8.ToArray());

        using var module = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ResourceEncryption =
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Xor,
                IncludePatterns = ["*"],
                ExcludePatterns = ["Obfy.Embedded.*"]
            },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                RenameTypes = true,
                RenameNamespaces = true,
                RenameMethods = true
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .RenameClosedSet([(module, settings, context)]);

        var renamedResourceName = module.Resources.Single().Name.String;
        renamedResourceName.ShouldNotBe("ClosedForms.PanelView.resources");
        var cctor = context.ResourceDecryptorCctors[module];
        cctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr).ShouldBeEmpty();
        var hashName = cctor.DeclaringType.Methods.Single(m =>
            m.HasBody &&
            m.MethodSig?.RetType.ElementType == ElementType.I8 &&
            m.MethodSig.Params.Count == 1 &&
            m.MethodSig.Params[0].ElementType == ElementType.String);
        var initSeed = (long)hashName.Body.Instructions.First(i => i.OpCode == OpCodes.Ldc_I8).Operand!;
        var salt = unchecked((long)(14695981039346656037UL ^ (ulong)initSeed));
        var cctorHashes = cctor.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Ldc_I8)
            .Select(i => (long)i.Operand)
            .ToList();
        cctorHashes.ShouldContain(ResourceEncryptionObfuscator.ComputeSaltedNameHash(renamedResourceName, salt));
        cctorHashes.ShouldNotContain(ResourceEncryptionObfuscator.ComputeSaltedNameHash("ClosedForms.PanelView.resources", salt));

        var output = Path.Combine(_dir, "ClosedDerivedRes.obf.dll");
        module.Write(output);

        WithLoadedAssembly(output, asm =>
        {
            var method = asm.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0);
            method.Invoke(null, null).ShouldBe("closed-derived-secret");
        });
    }

    [Fact]
    public void ControlFlowFlattener_Flatten_LeavesVariablesAndInitLocalsUntouchedOnBailout()
    {
        var module = new ModuleDefUser("Bailout", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("Bailout", new Version(1, 0, 0, 0)).Modules.Add(module);
        var type = new TypeDefUser("N", "C", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(type);

        // Two blocks ending with a Cond_Branch on the final instruction (no fallthrough block).
        // ComputeDepthBefore succeeds, then Flatten bails out when checking fallthrough bounds.
        var method = new MethodDefUser(
            "Bail",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = false };
        var retBlock = Instruction.Create(OpCodes.Ret);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, retBlock));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(retBlock);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, retBlock));
        method.Body = body;
        type.Methods.Add(method);

        var originalInstructions = body.Instructions.ToList();
        var flattened = ControlFlowFlattener.Flatten(method, new Random(1));

        flattened.ShouldBeFalse();
        body.Variables.ShouldBeEmpty();
        body.InitLocals.ShouldBeFalse();
        body.Instructions.ToList().ShouldBe(originalInstructions);
    }

    [Fact]
    public async Task SymbolRenaming_ImplementsInterface_PreservesInheritedAndGenericInterfaceMethods()
    {
        // Part A: synthetic non-virtual methods so ImplementsInterface (not IsVirtual) is the sole guard.
        var module = new ModuleDefUser("IfaceTest", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("IfaceTest", new Version(1, 0, 0, 0)).Modules.Add(module);

        var iBase = new TypeDefUser("N", "IBase`1", null)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract
        };
        iBase.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        var baseMethod = new MethodDefUser(
            "Transform",
            MethodSig.CreateInstance(new GenericVar(0), new GenericVar(0)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot);
        iBase.Methods.Add(baseMethod);
        module.Types.Add(iBase);

        var iDerived = new TypeDefUser("N", "IDerived", null)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract
        };
        var iBaseIntSpec = new TypeSpecUser(new GenericInstSig(new ClassSig(iBase), module.CorLibTypes.Int32));
        iDerived.Interfaces.Add(new InterfaceImplUser(iBaseIntSpec));
        module.Types.Add(iDerived);

        var iGenMethod = new TypeDefUser("N", "IConverter`1", null)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract
        };
        iGenMethod.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "TIn"));
        var convSig = MethodSig.CreateInstanceGeneric(1, new GenericMVar(0), new GenericVar(0));
        var convMethod = new MethodDefUser(
            "Convert",
            convSig,
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot);
        convMethod.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "TOut"));
        iGenMethod.Methods.Add(convMethod);
        module.Types.Add(iGenMethod);

        var impl = new TypeDefUser("N", "Impl", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Class
        };
        impl.Interfaces.Add(new InterfaceImplUser(iDerived));
        impl.Interfaces.Add(new InterfaceImplUser(new TypeSpecUser(new GenericInstSig(new ClassSig(iGenMethod), module.CorLibTypes.String))));

        var implTransform = new MethodDefUser(
            "Transform",
            MethodSig.CreateInstance(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public); // deliberately non-virtual
        implTransform.Body = new CilBody();
        implTransform.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        implTransform.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        impl.Methods.Add(implTransform);

        var implConvert = new MethodDefUser(
            "Convert",
            MethodSig.CreateInstanceGeneric(1, new GenericMVar(0), module.CorLibTypes.String),
            MethodImplAttributes.IL,
            MethodAttributes.Public); // deliberately non-virtual
        implConvert.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "TOut"));
        implConvert.Body = new CilBody();
        implConvert.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        implConvert.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        impl.Methods.Add(implConvert);

        var helper = new MethodDefUser(
            "HelperOnly",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Private);
        helper.Body = new CilBody();
        helper.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        impl.Methods.Add(helper);
        module.Types.Add(impl);

        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming = { Enabled = true, Mode = NamingMode.Sequential, PreservePublicApi = false }
        });

        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        implTransform.Name.String.ShouldBe("Transform");
        implConvert.Name.String.ShouldBe("Convert");
        helper.Name.String.ShouldNotBe("HelperOnly");

        // Part B: compiled runtime interface dispatch across inherited generic interfaces.
        const string compiledSource = """
            public interface IBase<T>
            {
                T Transform(T value);
            }

            public interface IDerived : IBase<int> { }

            public interface IConverter<TIn>
            {
                string Format<TOut>(TIn input, TOut tag);
            }

            internal class Worker : IDerived, IConverter<string>
            {
                public int Transform(int value) => value + 10;
                public string Format<TOut>(string input, TOut tag) => input + ":" + tag;
            }

            public static class Entry
            {
                public static string Run()
                {
                    IDerived d = new Worker();
                    IConverter<string> c = (IConverter<string>)d;
                    return d.Transform(5) + "|" + c.Format("ok", 7);
                }
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "IfaceCompiled", compiledSource);
        using var compiledModule = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
        var compiledCtx = PipelineContext.ForAssembly(compiledModule, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming = { Enabled = true, Mode = NamingMode.Sequential, PreservePublicApi = false }
        });
        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(compiledCtx)).Success.ShouldBeTrue();

        var outPath = Path.Combine(_dir, "IfaceCompiled.obf.dll");
        compiledModule.Write(outPath);

        WithLoadedAssembly(outPath, asm =>
        {
            var run = asm.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0);
            run.Invoke(null, null).ShouldBe("15|ok:7");
        });
    }

    [Theory]
    [InlineData(OutputKind.WindowsApplication, Subsystem.WindowsGui, false)]
    [InlineData(OutputKind.WindowsApplication, Subsystem.WindowsGui, true)]
    [InlineData(OutputKind.ConsoleApplication, Subsystem.WindowsCui, false)]
    public void ManagedLauncherPacker_MatchesPayloadSubsystem(
        OutputKind payloadKind,
        Subsystem expectedSubsystem,
        bool signed)
    {
        var appDir = Path.Combine(_dir, $"sub-{payloadKind}-{signed}");
        var payloadPath = CoreServicesTestSupport.Compile(
            appDir,
            "SubApp",
            "public static class Program { public static int Main() => 0; }",
            payloadKind);

        StrongNameKey? signingKey = null;
        if (signed)
        {
            var snkPath = CoreServicesTestSupport.WriteSnk(Path.Combine(appDir, "test.snk"));
            signingKey = new StrongNameKey(snkPath);
        }

        var launcherPath = ManagedLauncherPacker.Pack(payloadPath, runtimeConfigSourcePath: null, signingKey);
        using var peReader = new PEReader(File.OpenRead(launcherPath));
        peReader.PEHeaders.PEHeader.ShouldNotBeNull();
        peReader.PEHeaders.PEHeader!.Subsystem.ShouldBe(expectedSubsystem);
    }

    [Fact]
    public void ManagedLauncherPacker_PortableLauncher_ProbesBaseDirAndNativeSubdir()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var appDir = Path.Combine(_dir, "portable-native");
        var rid = RuntimeInformation.RuntimeIdentifier;
        var nativeSubdir = Path.Combine(appDir, "runtimes", rid, "native");
        Directory.CreateDirectory(nativeSubdir);

        var rootDllName = $"obfy_port_root_{Guid.NewGuid():N}";
        var subDllName = $"obfy_port_sub_{Guid.NewGuid():N}";
        var sourceNative = Path.Combine(
            Path.GetDirectoryName(typeof(object).Assembly.Location)!,
            "System.IO.Compression.Native.dll");
        File.Exists(sourceNative).ShouldBeTrue();

        File.Copy(sourceNative, Path.Combine(appDir, rootDllName + ".dll"));
        File.Copy(sourceNative, Path.Combine(nativeSubdir, subDllName + ".dll"));

        var source = $$"""
            using System;
            using System.Runtime.InteropServices;

            public static class Program
            {
                public static int Main()
                {
                    var h1 = NativeLibrary.Load("{{rootDllName}}", typeof(Program).Assembly, null);
                    var h2 = NativeLibrary.Load("{{subDllName}}.dll", typeof(Program).Assembly, null);
                    return h1 != IntPtr.Zero && h2 != IntPtr.Zero ? 23 : 9;
                }
            }
            """;

        var payloadPath = CoreServicesTestSupport.CompileExe(appDir, "PortableNativeApp", source);
        var launcherPath = ManagedLauncherPacker.Pack(payloadPath);

        var (exitCode, stderr) = RunDotnet(launcherPath, Path.GetTempPath());
        exitCode.ShouldBe(23, stderr);
    }

    [Fact]
    public void MethodBodyPeEncryptor_MatchesPreservedRids_FallsBackByFullNameOnShiftedRids_AndThrowsOnMissingMethod()
    {
        const string source = """
            public static class Target
            {
                public static int First(int x) => x + 111;
                public static int Second(int x) => x + 222;
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "RidMatch", source);
        var preservedPath = Path.Combine(_dir, "RidMatch.preserved.dll");
        var shiftedPath = Path.Combine(_dir, "RidMatch.shifted.dll");

        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
        var targetType = module.Types.Single(t => t.Name == "Target");
        var second = targetType.FindMethod("Second")!;
        var originalSecondRid = second.Rid;
        originalSecondRid.ShouldNotBe(0u);

        var blob = new byte[MethodEncryptionMetadata.BlobSize(1)];
        MethodEncryptionMetadata.Magic.CopyTo(blob);
        var blobType = new TypeDefUser("Obfy.Runtime", "<Blob>",
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)blob.Length)
        };
        var holder = new TypeDefUser("Obfy.Runtime", "<MethodCrypt>", module.CorLibTypes.Object.TypeDefOrRef);
        holder.NestedTypes.Add(blobType);
        holder.Fields.Add(new FieldDefUser("_blob", new FieldSig(blobType.ToTypeSig()),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA) { InitialValue = blob });
        module.Types.Add(holder);

        var metadata = new MethodEncryptionMetadata([new EncryptedMethodBody(second, 0x3C)]);

        module.Write(preservedPath, new ModuleWriterOptions(module)
        {
            MetadataOptions = { Flags = MetadataFlags.PreserveRids }
        });
        byte[] plaintextSecondIl;
        using (var beforeMod = ModuleDefMD.Load(File.ReadAllBytes(preservedPath)))
        {
            plaintextSecondIl = beforeMod.ResolveMethod(originalSecondRid)!.Body.Instructions.Select(i => (byte)i.OpCode.Value).ToArray();
        }

        MethodBodyPeEncryptor.Encrypt(preservedPath, metadata);

        var encryptedPe = File.ReadAllBytes(preservedPath);
        using (var encMod = ModuleDefMD.Load(encryptedPe))
        {
            var encIl = encMod.ResolveMethod(originalSecondRid)!.Body.Instructions.Select(i => (byte)i.OpCode.Value).ToArray();
            encIl.ShouldNotBe(plaintextSecondIl);
        }

        var decryptedPe = (byte[])encryptedPe.Clone();
        Obfy.Runtime.MethodImageDecryptor.Decrypt(decryptedPe);
        using (var checkMod = ModuleDefMD.Load(decryptedPe))
        {
            var resolved = checkMod.ResolveMethod(originalSecondRid);
            resolved.ShouldNotBeNull();
            resolved!.Name.String.ShouldBe("Second");
            resolved.Body.Instructions.Select(i => (byte)i.OpCode.Value).ToArray().ShouldBe(plaintextSecondIl);
        }

        var alc = new AssemblyLoadContext($"rid-match-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(new MemoryStream(decryptedPe));
            asm.GetType("Target")!.GetMethod("Second")!.Invoke(null, [5]).ShouldBe(227);
            asm.GetType("Target")!.GetMethod("First")!.Invoke(null, [5]).ShouldBe(116);
        }
        finally
        {
            alc.Unload();
        }

        // Insert a brand-new method before Second and write WITHOUT PreserveRids so RIDs shift;
        // full-name fallback maps Second at its compacted RID and still encrypts cleanly.
        var inserted = new MethodDefUser(
            "Zero",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        inserted.Body = new CilBody();
        inserted.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        inserted.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        targetType.Methods.Insert(0, inserted);

        module.Write(shiftedPath, new ModuleWriterOptions(module));
        MethodBodyPeEncryptor.Encrypt(shiftedPath, metadata);

        var shiftedDecryptedPe = File.ReadAllBytes(shiftedPath);
        Obfy.Runtime.MethodImageDecryptor.Decrypt(shiftedDecryptedPe);
        var shiftedAlc = new AssemblyLoadContext($"rid-shifted-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = shiftedAlc.LoadFromStream(new MemoryStream(shiftedDecryptedPe));
            asm.GetType("Target")!.GetMethod("Second")!.Invoke(null, [5]).ShouldBe(227);
        }
        finally
        {
            shiftedAlc.Unload();
        }

        // When the target method is genuinely absent from the written PE, Encrypt still fails loudly.
        var missingPath = Path.Combine(_dir, "RidMatch.missing.dll");
        targetType.Methods.Remove(second);
        module.Write(missingPath, new ModuleWriterOptions(module));
        Should.Throw<InvalidOperationException>(() => MethodBodyPeEncryptor.Encrypt(missingPath, metadata));
    }

    private static MethodDef FindProxyCalledBy(MethodDef caller)
    {
        var call = caller.Body.Instructions.First(i => i.OpCode == OpCodes.Call &&
            i.Operand is IMethod m && m.DeclaringType?.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal) == true);
        return ((IMethod)call.Operand).ResolveMethodDef()!;
    }

    private static List<byte[]> UnpackBlobs(byte[] packed, MethodDef cctor)
    {
        var ins = cctor.Body.Instructions.ToList();
        var initIdx = ins.FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "InitializeArray");
        var xorIdx = ins.FindIndex(initIdx + 1, i => i.OpCode == OpCodes.Xor);
        var frameMask = ins[xorIdx - 1].GetLdcI4Value();

        var count = BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(0, 4)) ^ frameMask;
        var result = new List<byte[]>(count);
        var offset = 4;
        for (var i = 0; i < count; i++)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(offset, 4)) ^ unchecked(frameMask + i * 0x45D9F3B);
            offset += 4;
            result.Add(packed.AsSpan(offset, len).ToArray());
            offset += len;
        }
        return result;
    }

    private static void WithLoadedAssembly(string path, Action<Assembly> assert)
    {
        var alc = new AssemblyLoadContext($"m5b-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(path);
            assert(asm);
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string CompileWithResource(
        string directory, string assemblyName, string source, string resourceName, byte[] resourceData)
    {
        Directory.CreateDirectory(directory);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(directory, assemblyName + ".dll");
        var emit = compilation.Emit(
            path,
            manifestResources: [new ResourceDescription(resourceName, () => new MemoryStream(resourceData), isPublic: true)]);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static (int ExitCode, string StdErr) RunDotnet(string launcherPath, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo("dotnet", $"\"{launcherPath}\"")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(startInfo)!;
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(30_000).ShouldBeTrue("launcher timed out");
        return (process.ExitCode, stderr);
    }
}
