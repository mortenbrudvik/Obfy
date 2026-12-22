using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Resources;
using System.Runtime.Loader;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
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

public class Wave2CryptoAndDataHardeningTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave2a");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Helpers

    private static ModuleDefUser CreateModule(string name = "Wave2ATest")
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

        if (referencePaths is { Length: > 0 })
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
                writer.AddResource(key, value);
            writer.Generate();
        }

        return ms.ToArray();
    }

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> body, params string[] preloadPaths)
    {
        var alc = new AssemblyLoadContext($"wave2a-{Guid.NewGuid():N}", isCollectible: true);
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

    private static int? TryReadLdcI4(Instruction instr) => instr.OpCode.Code switch
    {
        Code.Ldc_I4_M1 => -1,
        Code.Ldc_I4_0 => 0,
        Code.Ldc_I4_1 => 1,
        Code.Ldc_I4_2 => 2,
        Code.Ldc_I4_3 => 3,
        Code.Ldc_I4_4 => 4,
        Code.Ldc_I4_5 => 5,
        Code.Ldc_I4_6 => 6,
        Code.Ldc_I4_7 => 7,
        Code.Ldc_I4_8 => 8,
        Code.Ldc_I4_S when instr.Operand is sbyte sb => sb,
        Code.Ldc_I4 when instr.Operand is int v => v,
        _ => null
    };

    #endregion

    #region OBF-017: EncryptionHelper & DecryptorIl

    [Theory]
    [InlineData("")]
    [InlineData("Hello, Salted World!")]
    [InlineData("héllo • 世界 • 🚀 • Ω")]
    [InlineData("A\uD800B")]
    public void EncryptionHelper_SaltedXor_RoundTripsStrings(string plaintext)
    {
        var key = EncryptionHelper.GenerateKey(EncryptionAlgorithm.Xor);

        var encrypted = EncryptionHelper.EncryptSaltedXor(plaintext, key);
        encrypted.Length.ShouldBe(8 + (plaintext.Length * 2));

        var decrypted = EncryptionHelper.DecryptSaltedXor(encrypted, key);
        decrypted.ShouldBe(plaintext);
    }

    [Fact]
    public void EncryptionHelper_SaltedXor_ProducesDistinctCiphertextsForIdenticalPlaintexts()
    {
        var key = EncryptionHelper.GenerateKey(EncryptionAlgorithm.Xor);
        const string plaintext = "RepeatedSensitiveLiteralValue";

        var c1 = EncryptionHelper.EncryptSaltedXor(plaintext, key);
        var c2 = EncryptionHelper.EncryptSaltedXor(plaintext, key);

        c1.ShouldNotBe(c2);
        c1.AsSpan(0, 8).SequenceEqual(c2.AsSpan(0, 8)).ShouldBeFalse();
        c1.AsSpan(8).SequenceEqual(c2.AsSpan(8)).ShouldBeFalse();

        EncryptionHelper.DecryptSaltedXor(c1, key).ShouldBe(plaintext);
        EncryptionHelper.DecryptSaltedXor(c2, key).ShouldBe(plaintext);
    }

    [Fact]
    public void EncryptionHelper_SaltedXor_Utf16NullHighBytesAndKnownHeadersDoNotLeakKeyBytes()
    {
        var key = EncryptionHelper.GenerateKey(EncryptionAlgorithm.Xor);
        var ascii = new string('A', 64);

        var c1 = EncryptionHelper.EncryptSaltedXor(ascii, key);
        var c2 = EncryptionHelper.EncryptSaltedXor(ascii, key);

        // Odd payload bytes correspond to UTF-16LE 0x00 high bytes. Neither raw ciphertext
        // nor XORing salt[i & 7] recovers key[i % key.Length], and two ciphertexts differ everywhere.
        var oddPayloadBytes1 = Enumerable.Range(0, ascii.Length).Select(i => c1[8 + (i * 2) + 1]).ToArray();
        var oddPayloadBytes2 = Enumerable.Range(0, ascii.Length).Select(i => c2[8 + (i * 2) + 1]).ToArray();
        oddPayloadBytes1.ShouldNotBe(oddPayloadBytes2);

        var expectedKeyOddPositions = Enumerable.Range(0, ascii.Length).Select(i => key[((i * 2) + 1) % key.Length]).ToArray();
        oddPayloadBytes1.ShouldNotBe(expectedKeyOddPositions);
        var unkeyedSaltXor1 = Enumerable.Range(0, ascii.Length).Select(i => (byte)(c1[8 + (i * 2) + 1] ^ c1[((i * 2) + 1) & 7])).ToArray();
        unkeyedSaltXor1.ShouldNotBe(expectedKeyOddPositions);

        // Fixed binary headers (PE MZ, PNG) must not leak key or match across encryptions.
        var mzPayload = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00 };
        var enc1 = EncryptionHelper.EncryptBytesSaltedXor(mzPayload, key);
        var enc2 = EncryptionHelper.EncryptBytesSaltedXor(mzPayload, key);
        enc1.ShouldNotBe(enc2);
        EncryptionHelper.DecryptBytesSaltedXor(enc1, key).ShouldBe(mzPayload);
        EncryptionHelper.DecryptBytesSaltedXor(enc2, key).ShouldBe(mzPayload);
    }

    [Fact]
    public void EncryptionHelper_EmptyKeyAndShortSaltedPayload_ThrowArgumentException()
    {
        var emptyKey = Array.Empty<byte>();
        var validKey = EncryptionHelper.GenerateKey(EncryptionAlgorithm.Xor);

        Should.Throw<ArgumentException>(() => EncryptionHelper.EncryptSaltedXor("abc", emptyKey));
        Should.Throw<ArgumentException>(() => EncryptionHelper.DecryptSaltedXor(new byte[16], emptyKey));
        Should.Throw<ArgumentException>(() => EncryptionHelper.EncryptBytesSaltedXor(new byte[] { 1, 2, 3 }, emptyKey));
        Should.Throw<ArgumentException>(() => EncryptionHelper.DecryptBytesSaltedXor(new byte[16], emptyKey));
        Should.Throw<ArgumentException>(() => EncryptionHelper.Encrypt("abc", emptyKey, EncryptionAlgorithm.Xor));
        Should.Throw<ArgumentException>(() => EncryptionHelper.Decrypt(new byte[6], emptyKey, EncryptionAlgorithm.Xor));

        Should.Throw<ArgumentException>(() => EncryptionHelper.DecryptSaltedXor(new byte[7], validKey));
        Should.Throw<ArgumentException>(() => EncryptionHelper.DecryptBytesSaltedXor(new byte[7], validKey));
    }

    [Fact]
    public void DecryptorIl_EmitEncodedKey_ProducesRandomizedShuffledIlAndRoundTripsAtRuntime()
    {
        var key = RandomNumberGenerator.GetBytes(32);

        static List<int> CaptureWrittenIndices(byte[] k)
        {
            var module = CreateModule("KeyShuffleProbe");
            var type = new TypeDefUser("Probe", "Holder", module.CorLibTypes.Object.TypeDefOrRef);
            var field = new FieldDefUser("_k", new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
                FieldAttributes.Public | FieldAttributes.Static);
            type.Fields.Add(field);
            module.Types.Add(type);

            var body = new CilBody { InitLocals = true };
            DecryptorIl.EmitEncodedKey(body, module, field, k);
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));

            var indices = new List<int>();
            var ins = body.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Dup && i + 1 < ins.Count && TryReadLdcI4(ins[i + 1]) is { } idx)
                    indices.Add(idx);
            }

            return indices;
        }

        var order1 = CaptureWrittenIndices(key);
        var order2 = CaptureWrittenIndices(key);
        order1.Count.ShouldBe(32);
        order2.Count.ShouldBe(32);
        order1.OrderBy(x => x).ShouldBe(Enumerable.Range(0, 32));
        order2.OrderBy(x => x).ShouldBe(Enumerable.Range(0, 32));
        order1.ShouldNotBe(Enumerable.Range(0, 32).ToList());
        order1.ShouldNotBe(order2);

        // Compile real module and verify EmitEncodedKey + CreateSaltedXorDecryptBytes + CreateAesDecryptBytes execute cleanly.
        var hostPath = CompileAssembly("public static class Anchor { }", "DecryptorIlRuntime");
        var outPath = Path.Combine(_dir, "DecryptorIlRuntime.obf.dll");
        var plainBytes = "BinaryPayload\0\x01\x02\xFF"u8.ToArray();
        var saltedCipher = EncryptionHelper.EncryptBytesSaltedXor(plainBytes, key);
        var aesCipher = EncryptionHelper.EncryptBytes(plainBytes, key, EncryptionAlgorithm.Aes256);

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(hostPath)))
        {
            var probe = new TypeDefUser("RuntimeProbe", "Codec", module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
            };
            var keyField = new FieldDefUser("_k", new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
                FieldAttributes.Public | FieldAttributes.Static);
            var blobsField = new FieldDefUser("_b", new FieldSig(new SZArraySig(new SZArraySig(module.CorLibTypes.Byte))),
                FieldAttributes.Public | FieldAttributes.Static);
            probe.Fields.Add(keyField);
            probe.Fields.Add(blobsField);

            var cctor = new MethodDefUser(
                ".cctor",
                MethodSig.CreateStatic(module.CorLibTypes.Void),
                MethodAttributes.Private | MethodAttributes.Static |
                MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
            var cctorBody = new CilBody { InitLocals = true };
            cctor.Body = cctorBody;
            DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, key);
            DecryptorIl.EmitByteArrayArray(cctorBody, module, blobsField, [saltedCipher, aesCipher, Array.Empty<byte>()]);
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
            cctorBody.UpdateInstructionOffsets();
            probe.Methods.Add(cctor);

            probe.Methods.Add(DecryptorIl.CreateSaltedXorDecryptBytes(
                module, "DecryptSalted", MethodAttributes.Public | MethodAttributes.Static));
            probe.Methods.Add(DecryptorIl.CreateAesDecryptBytes(
                module, "DecryptAes", MethodAttributes.Public | MethodAttributes.Static));
            module.Types.Add(probe);

            // RVA framing must hide plaintext count (3) and entry lengths.
            var rvaField = probe.Fields.Single(f => f.HasFieldRVA);
            BinaryPrimitives.ReadInt32LittleEndian(rvaField.InitialValue.AsSpan(0, 4)).ShouldNotBe(3);
            BinaryPrimitives.ReadInt32LittleEndian(rvaField.InitialValue.AsSpan(4, 4)).ShouldNotBe(saltedCipher.Length);

            module.Write(outPath);
        }

        WithLoadedAssembly(outPath, asm =>
        {
            var codec = asm.GetType("RuntimeProbe.Codec")!;
            var decodedKey = (byte[])codec.GetField("_k")!.GetValue(null)!;
            decodedKey.ShouldBe(key);

            var blobs = (byte[][])codec.GetField("_b")!.GetValue(null)!;
            blobs.Length.ShouldBe(3);
            blobs[0].ShouldBe(saltedCipher);
            blobs[1].ShouldBe(aesCipher);
            blobs[2].ShouldBeEmpty();

            var decryptSalted = codec.GetMethod("DecryptSalted")!;
            ((byte[])decryptSalted.Invoke(null, [saltedCipher, decodedKey])!).ShouldBe(plainBytes);
            var shortSaltedEx = Should.Throw<TargetInvocationException>(() => decryptSalted.Invoke(null, [new byte[7], decodedKey]));
            shortSaltedEx.InnerException.ShouldBeOfType<ArgumentException>();

            var decryptAes = codec.GetMethod("DecryptAes")!;
            ((byte[])decryptAes.Invoke(null, [aesCipher, decodedKey])!).ShouldBe(plainBytes);
            var shortAesEx = Should.Throw<TargetInvocationException>(() => decryptAes.Invoke(null, [new byte[15], decodedKey]));
            shortAesEx.InnerException.ShouldBeOfType<ArgumentException>();

            return 0;
        });
    }

    #endregion

    #region OBF-018: StringEncryption Hardening

    [Fact]
    public async Task StringEncryption_MultiDecryptorDistinctMasksSaltedXorAndControlCharResourceStrings_RoundTrip()
    {
        const string source = """
            using System.Resources;

            public static class StringSuite
            {
                public static string S0() => "FirstSecretString";
                public static string S1() => "SecondSecretString";
                public static string S2() => "ThirdSecretString";
                public static string S3() => "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
                public static string S4() => "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
                public static string GetRes(string key) =>
                    new ResourceManager("Test.Strings", typeof(StringSuite).Assembly).GetString(key)!;
            }
            """;

        var resBytes = BuildResources(
            ("sohText", "\u0001hello"),
            ("sohBase64Like", "\u0001AAAA"),
            ("normal", "PlainResourceSecretValue"));

        var input = CompileAssembly(
            source,
            "StrHardened",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("Test.Strings.resources", () => new MemoryStream(resBytes), isPublic: true));
        var output = Path.Combine(_dir, "StrHardened.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption =
                {
                    Enabled = true,
                    Algorithm = EncryptionAlgorithm.Xor,
                    EncryptConstantStrings = true,
                    EncryptResourceStrings = true,
                    MinStringLength = 3
                }
            });

            var result = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var decryptor = module.Types.Single(t => t.Name == "<StringDecryptor>");
            decryptor.FindField("_x").ShouldNotBeNull();
            decryptor.FindField("_x2").ShouldNotBeNull();
            decryptor.FindField("_x3").ShouldNotBeNull();

            // Verify S0, S1, S2 call Decrypt, Decrypt2, Decrypt3 with distinct masked indices != raw index.
            var suit = module.Types.Single(t => t.Name == "StringSuite");
            var calls = new[] { "S0", "S1", "S2" }.Select(name =>
            {
                var m = suit.FindMethod(name)!;
                var call = m.Body.Instructions.Single(i => i.OpCode == OpCodes.Call);
                var ldc = m.Body.Instructions.First(i => TryReadLdcI4(i).HasValue);
                return (Target: ((IMethod)call.Operand).Name.String, Arg: TryReadLdcI4(ldc)!.Value);
            }).ToList();

            calls.Select(c => c.Target).ShouldBe(["Decrypt", "Decrypt2", "Decrypt3"]);
            calls[0].Arg.ShouldNotBe(0);
            calls[1].Arg.ShouldNotBe(1);
            calls[2].Arg.ShouldNotBe(2);

            // S3 and S4 load the identical literal "AAAA...": round-robin gives them distinct entry points and args.
            var s3Call = (IMethod)suit.FindMethod("S3")!.Body.Instructions.Single(i => i.OpCode == OpCodes.Call).Operand;
            var s4Call = (IMethod)suit.FindMethod("S4")!.Body.Instructions.Single(i => i.OpCode == OpCodes.Call).Operand;
            s3Call.Name.String.ShouldNotBe(s4Call.Name.String);

            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("StringSuite")!;
            t.GetMethod("S0")!.Invoke(null, null).ShouldBe("FirstSecretString");
            t.GetMethod("S1")!.Invoke(null, null).ShouldBe("SecondSecretString");
            t.GetMethod("S2")!.Invoke(null, null).ShouldBe("ThirdSecretString");
            t.GetMethod("S3")!.Invoke(null, null).ShouldBe("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
            t.GetMethod("S4")!.Invoke(null, null).ShouldBe("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

            var getRes = t.GetMethod("GetRes")!;
            getRes.Invoke(null, ["sohText"]).ShouldBe("\u0001hello");
            getRes.Invoke(null, ["sohBase64Like"]).ShouldBe("\u0001AAAA");
            getRes.Invoke(null, ["normal"]).ShouldBe("PlainResourceSecretValue");
            return 0;
        });
    }

    #endregion

    #region OBF-019: ConstantEncryption Hardening

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ConstantEncryption_MasksIndicesAndRoundTripsAllTypesWithZeroWarmAllocations(EncryptionAlgorithm algorithm)
    {
        const string source = """
            public static class ConstSuite
            {
                public static int IntVal(int iterations)
                {
                    int acc = 0;
                    for (int i = 0; i < iterations; i++)
                        acc += 0x13572468;
                    return acc;
                }

                public static int IntMin() => int.MinValue;
                public static long LongVal() => 0x1122334455667788L;
                public static long LongMin() => long.MinValue;
                public static float FloatVal() => 123.625f;
                public static float NegZeroF() => -0.0f;
                public static double DoubleVal() => -98765.4321;
                public static double NegZeroD() => -0.0;
            }
            """;

        var input = CompileAssembly(source, $"ConstHardened_{algorithm}");
        var output = Path.Combine(_dir, $"ConstHardened_{algorithm}.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ConstantEncryption =
                {
                    Enabled = true,
                    Algorithm = algorithm,
                    IntegerThreshold = 2,
                    LongThreshold = 2,
                    SkipCommonFloats = true,
                    SkipCommonDoubles = true
                }
            });

            var result = await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.ConstantsEncrypted.ShouldBe(8);

            var decryptor = module.Types.Single(t => t.Name == "<ConstantDecryptor>");
            decryptor.FindField("_x").ShouldNotBeNull();
            var suit = module.Types.Single(t => t.Name == "ConstSuite");

            if (algorithm == EncryptionAlgorithm.Xor)
            {
                decryptor.FindField("_d").ShouldBeNull();
                decryptor.FindField("_cm").ShouldBeNull();
                decryptor.FindField("_ci").ShouldBeNull();
                decryptor.FindField("_cl").ShouldBeNull();
                decryptor.FindField("_cf").ShouldBeNull();
                decryptor.FindField("_cd").ShouldBeNull();
                for (var r = 0; r < 4; r++)
                    decryptor.FindField($"_r{r}").ShouldNotBeNull();

                // Verify every call site passes 2-arg (encoded, maskedSalt) with distinct per-site salts.
                var passedSalts = new List<long>();
                foreach (var m in suit.Methods.Where(m => m.HasBody))
                {
                    var ins = m.Body.Instructions;
                    for (var idx = 0; idx < ins.Count; idx++)
                    {
                        if (ins[idx].OpCode != OpCodes.Call ||
                            ins[idx].Operand is not IMethod called ||
                            called.DeclaringType?.Name != "<ConstantDecryptor>")
                        {
                            continue;
                        }

                        called.MethodSig.Params.Count.ShouldBe(2);
                        idx.ShouldBeGreaterThanOrEqualTo(2);
                        if (ins[idx - 1].OpCode == OpCodes.Ldc_I8)
                        {
                            ins[idx - 2].OpCode.ShouldBe(OpCodes.Ldc_I8);
                            passedSalts.Add((long)ins[idx - 1].Operand);
                        }
                        else
                        {
                            TryReadLdcI4(ins[idx - 2]).HasValue.ShouldBeTrue();
                            passedSalts.Add(TryReadLdcI4(ins[idx - 1])!.Value);
                        }
                    }
                }

                passedSalts.Count.ShouldBe(8);
                passedSalts.Distinct().Count().ShouldBe(8);
            }
            else
            {
                decryptor.FindField("_cm").ShouldNotBeNull();
                decryptor.FindField("_ci").ShouldNotBeNull();
                decryptor.FindField("_cl").ShouldNotBeNull();
                decryptor.FindField("_cf").ShouldNotBeNull();
                decryptor.FindField("_cd").ShouldNotBeNull();

                // Verify every call site passes index ^ _x (not raw 0..7).
                var passedArgs = suit.Methods
                    .Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions
                        .Select((instr, idx) => (instr, prev: idx > 0 ? m.Body.Instructions[idx - 1] : null))
                        .Where(p => p.instr.OpCode == OpCodes.Call &&
                                    p.instr.Operand is IMethod called &&
                                    called.DeclaringType?.Name == "<ConstantDecryptor>"))
                    .Select(p => TryReadLdcI4(p.prev!)!.Value)
                    .ToList();

                passedArgs.Count.ShouldBe(8);
                passedArgs.ShouldNotBe([0, 1, 2, 3, 4, 5, 6, 7]);
                passedArgs.Distinct().Count().ShouldBe(8);
            }

            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("ConstSuite")!;
            var intLoop = t.GetMethod("IntVal")!.CreateDelegate<Func<int, int>>();
            intLoop(1).ShouldBe(0x13572468);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var total = intLoop(100);
            var after = GC.GetAllocatedBytesForCurrentThread();
            total.ShouldBe(unchecked(0x13572468 * 100));
            (after - before).ShouldBe(0);

            ((int)t.GetMethod("IntMin")!.Invoke(null, null)!).ShouldBe(int.MinValue);
            ((long)t.GetMethod("LongVal")!.Invoke(null, null)!).ShouldBe(0x1122334455667788L);
            ((long)t.GetMethod("LongMin")!.Invoke(null, null)!).ShouldBe(long.MinValue);
            ((float)t.GetMethod("FloatVal")!.Invoke(null, null)!).ShouldBe(123.625f);
            (1.0f / (float)t.GetMethod("NegZeroF")!.Invoke(null, null)!).ShouldBe(float.NegativeInfinity);
            ((double)t.GetMethod("DoubleVal")!.Invoke(null, null)!).ShouldBe(-98765.4321);
            (1.0 / (double)t.GetMethod("NegZeroD")!.Invoke(null, null)!).ShouldBe(double.NegativeInfinity);
            return 0;
        });
    }

    #endregion

    #region OBF-020: ResourceEncryption & DependencyEmbedding Hardening

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ResourceEncryption_HashesNamesInCctorUsesPerResourceKeysAndDecryptsAtRuntime(EncryptionAlgorithm algorithm)
    {
        const string source = """
            using System.IO;
            public static class ResClient
            {
                public static byte[] Read(string name)
                {
                    using var s = typeof(ResClient).Assembly.GetManifestResourceStream(name)!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }

                public static byte[] ReadViaModule(string name)
                {
                    using var s = typeof(ResClient).Module.Assembly.GetManifestResourceStream(name)!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            """;

        var identicalSecret = "PNG\x89\x50\x4E\x47-identical-resource-payload-1234567890"u8.ToArray();
        var otherSecret = "second-unique-secret-blob-bytes"u8.ToArray();
        var input = CompileAssembly(
            source,
            $"ResHardened_{algorithm}",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("alpha.png", () => new MemoryStream(identicalSecret), isPublic: true),
            new ResourceDescription("beta.png", () => new MemoryStream(identicalSecret), isPublic: true),
            new ResourceDescription("gamma.bin", () => new MemoryStream(otherSecret), isPublic: true));

        var output = Path.Combine(_dir, $"ResHardened_{algorithm}.obf.dll");
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ResourceEncryption = { Enabled = true, Algorithm = algorithm }
            });

            var result = await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.ResourcesEncrypted.ShouldBe(3);

            var decryptor = module.Types.Single(t => t.Name == "<ResourceDecryptor>");
            decryptor.FindField("_h").ShouldNotBeNull();
            decryptor.FindField("_n").ShouldBeNull();
            decryptor.FindMethod("HashName").ShouldNotBeNull();
            decryptor.FindMethod("DeriveKey").ShouldNotBeNull();

            // Zero plaintext resource names in <ResourceDecryptor>.cctor.
            var cctor = decryptor.FindStaticConstructor()!;
            cctor.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldstr);

            // Per-resource keys mean identical plaintext payloads produce distinct ciphertexts.
            var alphaCipher = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "alpha.png").CreateReader().ToArray();
            var betaCipher = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "beta.png").CreateReader().ToArray();
            alphaCipher.ShouldNotBe(identicalSecret);
            betaCipher.ShouldNotBe(identicalSecret);
            alphaCipher.ShouldNotBe(betaCipher);

            ResourceEncryptionObfuscator.ContainsObfyResourceLoader(module).ShouldBeTrue();
            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var client = asm.GetType("ResClient")!;
            var read = client.GetMethod("Read")!;
            var readMod = client.GetMethod("ReadViaModule")!;

            ((byte[])read.Invoke(null, ["alpha.png"])!).ShouldBe(identicalSecret);
            ((byte[])read.Invoke(null, ["beta.png"])!).ShouldBe(identicalSecret);
            ((byte[])readMod.Invoke(null, ["gamma.bin"])!).ShouldBe(otherSecret);
            return 0;
        });
    }

    [Fact]
    public async Task DependencyEmbedding_EncryptsPayloadsWalksTransitiveRefsAndExecutesInIsolatedProcess()
    {
        var libBPath = CompileAssembly(
            "public static class LeafLibB { public static int Value() => 29; }",
            "LeafLibB");
        var libAPath = CompileAssembly(
            "public static class MidLibA { public static int Compute() => LeafLibB.Value() + 13; }",
            "MidLibA",
            OutputKind.DynamicallyLinkedLibrary,
            [libBPath]);
        var appInputPath = CompileAssembly(
            """
            public static class TransitiveApp
            {
                public static int Main() => MidLibA.Compute();
            }
            """,
            "TransitiveApp",
            OutputKind.ConsoleApplication,
            [libAPath]);

        var outDir = Path.Combine(_dir, "isolated-transitive");
        Directory.CreateDirectory(outDir);
        var appOutput = Path.Combine(outDir, "TransitiveApp.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(appInputPath)))
        {
            // Verify TransitiveApp has NO direct AssemblyRef to LeafLibB.
            module.GetAssemblyRefs().ShouldNotContain(r => r.Name == "LeafLibB");

            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                DependencyEmbedding = { Enabled = true, IncludePatterns = ["*"] }
            });
            context.InputPath = appInputPath;

            var result = await new DependencyEmbeddingObfuscator(NullLogger<DependencyEmbeddingObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.AssembliesEmbedded.ShouldBe(2);

            var resA = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "Obfy.Embedded.MidLibA.dll");
            var resB = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "Obfy.Embedded.LeafLibB.dll");
            var bytesA = resA.CreateReader().ToArray();
            var bytesB = resB.CreateReader().ToArray();

            // Embedded payloads must NOT start with plaintext PE "MZ" header (0x4D, 0x5A).
            (bytesA[0] == 0x4D && bytesA[1] == 0x5A).ShouldBeFalse();
            (bytesB[0] == 0x4D && bytesB[1] == 0x5A).ShouldBeFalse();
            bytesA.ShouldNotBe(File.ReadAllBytes(libAPath));
            bytesB.ShouldNotBe(File.ReadAllBytes(libBPath));

            var embed = module.Types.Single(t => t.Name == "<Embed>");
            embed.FindField("_k").ShouldNotBeNull();
            embed.FindMethod(".cctor").ShouldNotBeNull();
            embed.FindMethod("D").ShouldNotBeNull();

            module.Write(appOutput);
        }

        // Run in an isolated child process with neither MidLibA.dll nor LeafLibB.dll present in outDir.
        File.Exists(Path.Combine(outDir, "MidLibA.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(outDir, "LeafLibB.dll")).ShouldBeFalse();

        var hostRcSrc = Path.ChangeExtension(typeof(Wave2CryptoAndDataHardeningTests).Assembly.Location, ".runtimeconfig.json");
        var hostRcDest = Path.ChangeExtension(appOutput, ".runtimeconfig.json");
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
        psi.ArgumentList.Add(appOutput);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet child process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue("Isolated transitive dependency process timed out.");
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        proc.ExitCode.ShouldBe(42, $"stdout: {stdout}\nstderr: {stderr}");
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ResourceEncryption_CombinedWithSymbolRenaming_ReencryptsRenamedDerivedResourceAndUpdatesHash(
        EncryptionAlgorithm algorithm)
    {
        const string source = """
            using System.IO;
            using System.Reflection;

            namespace Demo
            {
                internal sealed class FormWidget
                {
                    public static byte[] ReadDerived()
                    {
                        var name = typeof(FormWidget).FullName + ".resources";
                        using var s = typeof(FormWidget).Assembly.GetManifestResourceStream(name)!;
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        return ms.ToArray();
                    }

                    public static byte[] ReadStatic()
                    {
                        using var s = typeof(FormWidget).Assembly.GetManifestResourceStream("config.bin")!;
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        return ms.ToArray();
                    }
                }

                [Obfuscation(Exclude = true, ApplyToMembers = true)]
                public static class Runner
                {
                    public static byte[] ReadForm() => FormWidget.ReadDerived();
                    public static byte[] ReadConfig() => FormWidget.ReadStatic();
                }
            }
            """;

        var derivedSecret = "DERIVED_FORM_WIDGET_RESOURCE_PAYLOAD_12345"u8.ToArray();
        var staticSecret = "STATIC_CONFIG_RESOURCE_PAYLOAD_67890"u8.ToArray();
        var input = CompileAssembly(
            source,
            $"ResRename_{algorithm}",
            OutputKind.DynamicallyLinkedLibrary,
            null,
            new ResourceDescription("Demo.FormWidget.resources", () => new MemoryStream(derivedSecret), isPublic: true),
            new ResourceDescription("config.bin", () => new MemoryStream(staticSecret), isPublic: true));
        var output = Path.Combine(_dir, $"ResRename_{algorithm}.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ResourceEncryption = { Enabled = true, Algorithm = algorithm },
                SymbolRenaming =
                {
                    Enabled = true,
                    Mode = NamingMode.Sequential,
                    RenameTypes = true,
                    RenameNamespaces = true,
                    RenameMethods = true,
                    PreservePublicApi = false
                }
            };

            var context = PipelineContext.ForAssembly(module, settings);
            (await new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();
            (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(context)).Success.ShouldBeTrue();

            var resourceNames = module.Resources.OfType<EmbeddedResource>().Select(r => r.Name.String).ToList();
            resourceNames.ShouldNotContain("Demo.FormWidget.resources");
            resourceNames.ShouldContain("config.bin");
            resourceNames.Count.ShouldBe(2);

            // Decryptor type itself was renamed and retains zero plaintext resource names.
            module.Types.ShouldNotContain(t => t.Name == "<ResourceDecryptor>");
            module.Types.SelectMany(t => t.Methods)
                .Where(m => m.IsStaticConstructor && m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string)
                .Select(i => (string)i.Operand)
                .ShouldNotContain("config.bin");

            module.Write(output);
        }

        WithLoadedAssembly(output, asm =>
        {
            var runner = asm.GetType("Demo.Runner")!;
            ((byte[])runner.GetMethod("ReadForm")!.Invoke(null, null)!).ShouldBe(derivedSecret);
            ((byte[])runner.GetMethod("ReadConfig")!.Invoke(null, null)!).ShouldBe(staticSecret);
            return 0;
        });
    }

    #endregion
}
