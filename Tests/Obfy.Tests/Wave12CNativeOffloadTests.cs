using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.NativeOffload;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using Xunit;

namespace Obfy.Tests;

public class Wave12CNativeOffloadTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("ObfyWave12C");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "schemas", "obfy.schema.json")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(Microsoft.Extensions.Logging.ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    private static async Task<ObfuscationResult> RunObfuscateAsync(
        string inputPath,
        string outputPath,
        ObfySettings settings)
    {
        using var container = BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        return await service.ObfuscateAsync(inputPath, outputPath, settings);
    }

    private static T WithStreamLoadedAssembly<T>(string path, Func<Assembly, T> body)
    {
        var bytes = File.ReadAllBytes(path);
        var alc = new AssemblyLoadContext($"Wave12C_{Guid.NewGuid():N}", isCollectible: true);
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

    private static (int ExitCode, string StdOut, string StdErr) RunDotNetCapture(string exePath)
    {
        var configPath = Path.ChangeExtension(exePath, ".runtimeconfig.json");
        var version = Environment.Version;
        File.WriteAllText(
            configPath,
            $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{version.Major}}.{{version.Minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{version.Major}}.{{version.Minor}}.0"
                }
              }
            }
            """);

        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\"")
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQuery(IntPtr lpAddress, out MemoryBasicInformation lpBuffer, UIntPtr dwLength);

    [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate byte RawBoolFn(int value);

    private static readonly Code[] AllowedStubOpcodes =
    [
        Code.Ldarg_0, Code.Ldarg_1, Code.Ldarg_2, Code.Ldarg_3, Code.Ldarg_S, Code.Ldarg,
        Code.Ldsfld,
        Code.Ldc_I4, Code.Ldc_I4_S, Code.Ldc_I4_0, Code.Ldc_I4_1, Code.Ldc_I4_2, Code.Ldc_I4_3,
        Code.Ldc_I4_4, Code.Ldc_I4_5, Code.Ldc_I4_6, Code.Ldc_I4_7, Code.Ldc_I4_8,
        Code.Ldelem_I,
        Code.Calli,
        Code.Ret
    ];

    private static readonly Code[] AllowedDivRemStubOpcodes =
    [
        Code.Ldarg_0, Code.Ldarg_1, Code.Ldarg_2, Code.Ldarg_3, Code.Ldarg_S, Code.Ldarg,
        Code.Ldloca_S, Code.Ldloca, Code.Conv_U,
        Code.Ldsfld,
        Code.Ldc_I4, Code.Ldc_I4_S, Code.Ldc_I4_0, Code.Ldc_I4_1, Code.Ldc_I4_2, Code.Ldc_I4_3,
        Code.Ldc_I4_4, Code.Ldc_I4_5, Code.Ldc_I4_6, Code.Ldc_I4_7, Code.Ldc_I4_8,
        Code.Ldelem_I,
        Code.Calli,
        Code.Stloc, Code.Stloc_S, Code.Stloc_0, Code.Stloc_1, Code.Stloc_2, Code.Stloc_3,
        Code.Ldloc, Code.Ldloc_S, Code.Ldloc_0, Code.Ldloc_1, Code.Ldloc_2, Code.Ldloc_3,
        Code.Bne_Un, Code.Bne_Un_S,
        Code.Newobj, Code.Throw,
        Code.Ret
    ];

    private static bool ContainsDivRem(MethodDef method) =>
        method.Body.Instructions.Any(static i =>
            i.OpCode.Code is Code.Div or Code.Rem or Code.Div_Un or Code.Rem_Un);

    private static bool IsSupportedNativeOffloadArch =>
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    private static void AssertUnsupportedArchitectureInvoke(MethodInfo method, object?[]? args)
    {
        var ex = Should.Throw<TargetInvocationException>(() => method.Invoke(null, args));
        var typeInit = ex.InnerException.ShouldBeOfType<TypeInitializationException>();
        typeInit.InnerException.ShouldBeOfType<PlatformNotSupportedException>();
    }

    #region Settings, Schema, Gating, ProtectedInputGuard

    [Fact]
    public void Settings_NativeOffload_DefaultsClonePresetConfigLoaderAndSchema()
    {
        var defaults = new ObfySettings();
        defaults.Protection.NativeOffload.ShouldBeFalse();

        foreach (var preset in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var s = ObfySettings.ForLevel(preset);
            s.Protection.NativeOffload.ShouldBeFalse();

            s.Protection.NativeOffload = true;
            ObfyConfigLoader.DiffersFromPreset(s).ShouldBeTrue();

            s.ApplyLevel();
            s.Protection.NativeOffload.ShouldBeFalse();
        }

        var custom = ObfySettings.ForLevel(ObfuscationLevel.Custom);
        custom.Protection.NativeOffload = true;
        custom.ApplyLevel();
        custom.Protection.NativeOffload.ShouldBeTrue();

        var cloned = custom.Clone();
        cloned.Protection.NativeOffload.ShouldBeTrue();
        cloned.Protection.NativeOffload = false;
        custom.Protection.NativeOffload.ShouldBeTrue();

        var loaded = ObfyConfigLoader.LoadFromJson("""
            {
              "level": "Standard",
              "protection": {
                "nativeOffload": true
              }
            }
            """);
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Protection.NativeOffload.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue();

        var schemaPath = Path.Combine(FindRepoRoot(), "schemas", "obfy.schema.json");
        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var prop = schemaDoc.RootElement
            .GetProperty("properties")
            .GetProperty("protection")
            .GetProperty("properties")
            .GetProperty("nativeOffload");
        prop.GetProperty("type").GetString().ShouldBe("boolean");
        prop.GetProperty("default").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public void RuntimeProfileGating_DisablesNativeOffloadOffDefault(RuntimeProfile profile)
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Protection = { NativeOffload = true }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.Protection.NativeOffload.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("Native offloading disabled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProtectedInputGuard_BlocksReobfuscationAfterFullSymbolRenaming()
    {
        const string code = """
            public static class LeafMath
            {
                public static int Mix(int a, int b) => (a * 31) ^ (b + 17);
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "GuardInput", code);
        var protectedPath = Path.Combine(_dir, "GuardInput.obf.dll");
        var secondPath = Path.Combine(_dir, "GuardInput.obf2.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;

        var first = await RunObfuscateAsync(input, protectedPath, settings);
        first.Success.ShouldBeTrue(first.ErrorMessage);
        first.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);

        using (var mod = ModuleDefMD.Load(protectedPath))
        {
            ProtectedInputGuard.ContainsInjectedHelpers(mod).ShouldBeTrue();
        }

        var second = await RunObfuscateAsync(protectedPath, secondPath, CoreServicesTestSupport.AllOff());
        second.Success.ShouldBeFalse();
        second.ErrorMessage.ShouldNotBeNull();
        second.ErrorMessage.ShouldContain("already protected");
    }

    #endregion

    #region Differential Execution, Fuzzing, Concurrency & W^X Proof

    private const string ComprehensiveLeafSource = """
        public static class LeafSuite
        {
            public static int NegInt(int x) => -x;
            public static long NegLong(long x) => -x;
            public static int NotInt(int x) => ~x;
            public static long NotLong(long x) => ~x;

            public static int AddSubMulInt(int a, int b, int c) => unchecked((a + b) * (c - a));
            public static long AddSubMulLong(long a, long b, long c) => unchecked((a + b) * (c - a));
            public static int DivRemSignedInt(int a, int b) => unchecked((a / b) * 13 + (a % b));
            public static uint DivRemUnsignedInt(uint a, uint b) => unchecked((a / b) * 13u + (a % b));
            public static long DivRemSignedLong(long a, long b) => unchecked((a / b) * 13L + (a % b));
            public static ulong DivRemUnsignedLong(ulong a, ulong b) => unchecked((a / b) * 13UL + (a % b));

            public static int BitwiseShiftsInt(int a, int b) => unchecked(((a & 0x0F0F0F0F) | (b ^ 0x5A5A5A5A)) << (b & 7) ^ (a >> (b & 3)) ^ (int)((uint)a >> (b & 5)));
            public static long BitwiseShiftsLong(long a, int shift) => unchecked(((a << (shift & 15)) ^ (a >> (shift & 7))) | (long)((ulong)a >> (shift & 9)));

            public static int ComparisonsInt(int a, int b)
            {
                int r = 0;
                if (a == b) r |= 1;
                if (a > b) r |= 2;
                if ((uint)a > (uint)b) r |= 4;
                if (a < b) r |= 8;
                if ((uint)a < (uint)b) r |= 16;
                return r;
            }

            public static int ComparisonsLong(long a, long b)
            {
                int r = 0;
                if (a == b) r |= 1;
                if (a > b) r |= 2;
                if ((ulong)a > (ulong)b) r |= 4;
                if (a < b) r |= 8;
                if ((ulong)a < (ulong)b) r |= 16;
                return r;
            }

            public static bool BoolOps(bool a, bool b, bool c) => (a && !b) || (b == c);
            public static sbyte SByteOp(sbyte a, sbyte b) => unchecked((sbyte)(a - b));
            public static byte ByteOp(byte a, byte b) => unchecked((byte)(a + b * 3));
            public static short ShortOp(short a, short b) => unchecked((short)(a * 3 - b));
            public static ushort UShortOp(ushort a, ushort b) => unchecked((ushort)((a ^ b) + 7));
            public static char CharOp(char a, int delta) => unchecked((char)(a + delta));
            public static nint NIntOp(nint a, nint b) => unchecked((a * 5) - (b >> 1) + 11);
            public static nuint NUIntOp(nuint a, nuint b) => unchecked((a ^ (b << 3)) + 19u);
            public static void VoidSink(int x) { x = unchecked(x + 1); }

            public static long Conversions(int s, uint u, sbyte sb, byte b, short sh, ushort ush)
            {
                long a = s;
                ulong x = u;
                long c = sb + b + sh + ush;
                return unchecked(a ^ (long)x ^ (c << 8) ^ (long)(uint)s);
            }

            public static int FiveArgs(int a, int b, int c, int d, int e)
                => unchecked(a * 2 + b * 3 + c * 5 + d * 7 + e * 11);

            public static long SixArgs(long a, int b, long c, byte d, long e, short f)
                => unchecked(a + (b * 3L) - c + (d * 17L) + (e ^ f));

            public static int SevenArgs(int a, int b, int c, int d, int e, int f, int g)
                => unchecked((a ^ b) + (c * d) - (e | f) + (g * 13));

            public static long EightArgs(long a, long b, long c, long d, long e, long f, long g, long h)
                => unchecked(a * 1 + b * 2 + c * 3 + d * 4 + e * 5 + f * 6 + g * 7 + h * 8);

            public static int SwitchDispatch(int x)
            {
                switch (x)
                {
                    case 0: return 101;
                    case 1: return 202;
                    case 2: return 303;
                    case 3: return 404;
                    case 4: return 505;
                    case 5: return 606;
                    default: return -999;
                }
            }

            public static int UninitLocals(int flag)
            {
                int a = 0;
                long b = 0;
                if (flag != 0)
                {
                    a = 42;
                    b = 100L;
                }
                return unchecked(a + (int)b + flag);
            }

            public static ulong Fnv1a64(ulong seed, int count)
            {
                ulong hash = 14695981039346656037UL ^ seed;
                for (int i = 0; i < count; i++)
                {
                    hash ^= (ulong)(uint)(i * 131 + 17);
                    hash = unchecked(hash * 1099511628211UL);
                }
                return hash;
            }

            public static uint XteaEncryptLow(uint v0, uint v1, uint k0, uint k1, uint k2, uint k3)
            {
                uint sum = 0;
                const uint delta = 0x9E3779B9u;
                for (int i = 0; i < 32; i++)
                {
                    uint ks0 = (sum & 3) switch { 0 => k0, 1 => k1, 2 => k2, _ => k3 };
                    v0 = unchecked(v0 + ((((v1 << 4) ^ (v1 >> 5)) + v1) ^ (sum + ks0)));
                    sum = unchecked(sum + delta);
                    uint ks1 = ((sum >> 11) & 3) switch { 0 => k0, 1 => k1, 2 => k2, _ => k3 };
                    v1 = unchecked(v1 + ((((v0 << 4) ^ (v0 >> 5)) + v0) ^ (sum + ks1)));
                }
                return v0 ^ v1;
            }

            public static uint Crc32Step(uint crc, byte value)
            {
                crc ^= value;
                for (int i = 0; i < 8; i++)
                {
                    if ((crc & 1) != 0)
                        crc = (crc >> 1) ^ 0xEDB88320u;
                    else
                        crc >>= 1;
                }
                return crc;
            }

            public static int Fibonacci(int n)
            {
                if (n <= 1) return n;
                int prev = 0, curr = 1;
                for (int i = 2; i <= n; i++)
                {
                    int next = unchecked(prev + curr);
                    prev = curr;
                    curr = next;
                }
                return curr;
            }

            public static int Gcd(int a, int b)
            {
                if (a < 0) a = -a;
                if (b < 0) b = -b;
                while (b != 0)
                {
                    int t = a % b;
                    a = b;
                    b = t;
                }
                return a;
            }
        }
        """;

    [Fact]
    public async Task NativeOffload_DifferentialExecution_Fuzzing_Concurrency_AndStrictWX()
    {
        var input = CoreServicesTestSupport.CompileLibrary(_dir, "LeafSuite", ComprehensiveLeafSource);
        var output = Path.Combine(_dir, "LeafSuite.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Warnings.ShouldNotContain(ObfuscationWarnings.NoTransformations);
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThanOrEqualTo(25);

        // Verify stubs contain ONLY calli dispatch instructions and both Win64/SysV blobs have valid prologues/epilogues.
        using (var origMod = ModuleDefMD.Load(input))
        using (var obfMod = ModuleDefMD.Load(output))
        {
            var origType = origMod.Find("LeafSuite", false)!;
            var divRemMethods = new HashSet<string>(StringComparer.Ordinal);
            foreach (var origMethod in origType.Methods.Where(static m => m.IsStatic && m.HasBody))
            {
                if (ContainsDivRem(origMethod))
                    divRemMethods.Add(origMethod.Name);

                IlToX64Compiler.TryCompile(origMethod, origMod, NativeAbi.Win64, out var win64, out var wHasDivRem, out var wReason)
                    .ShouldBeTrue($"{origMethod.Name} Win64 failed: {wReason}");
                IlToX64Compiler.TryCompile(origMethod, origMod, NativeAbi.SysVAmd64, out var sysv, out var sHasDivRem, out var sReason)
                    .ShouldBeTrue($"{origMethod.Name} SysV failed: {sReason}");
                wHasDivRem.ShouldBe(divRemMethods.Contains(origMethod.Name));
                sHasDivRem.ShouldBe(wHasDivRem);

                win64[..4].ShouldBe(new byte[] { 0x55, 0x48, 0x89, 0xE5 });
                sysv[..4].ShouldBe(new byte[] { 0x55, 0x48, 0x89, 0xE5 });
                win64.ShouldContain(b => b == 0xC3);
                sysv.ShouldContain(b => b == 0xC3);
            }

            var obfType = obfMod.Find("LeafSuite", false)!;
            foreach (var obfMethod in obfType.Methods.Where(static m => m.IsStatic && m.HasBody))
            {
                var ops = obfMethod.Body.Instructions.Select(static i => i.OpCode.Code).ToList();
                ops.ShouldContain(Code.Calli, $"Method {obfMethod.Name} was not offloaded.");
                if (divRemMethods.Contains(obfMethod.Name))
                {
                    ops.ShouldAllBe(op => AllowedDivRemStubOpcodes.Contains(op));
                    ops.ShouldContain(Code.Newobj);
                    ops.ShouldContain(Code.Throw);
                    obfMethod.Body.Variables.Count.ShouldBeGreaterThanOrEqualTo(1);
                }
                else
                {
                    ops.ShouldAllBe(op => AllowedStubOpcodes.Contains(op));
                    obfMethod.Body.Variables.Count.ShouldBe(0);
                }
                obfMethod.Body.ExceptionHandlers.Count.ShouldBe(0);
                (obfMethod.ImplAttributes & dnlib.DotNet.MethodImplAttributes.NoInlining).ShouldNotBe((dnlib.DotNet.MethodImplAttributes)0);
            }
        }

        // Compare live original IL vs live offloaded native x64 on boundary cases, 1,000-iter PRNG fuzz, 8-thread stress, and VirtualQuery W^X proof.
        var origBytes = File.ReadAllBytes(input);
        var obfBytes = File.ReadAllBytes(output);
        var origAlc = new AssemblyLoadContext($"Orig_{Guid.NewGuid():N}", isCollectible: true);
        var obfAlc = new AssemblyLoadContext($"Obf_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var origMs = new MemoryStream(origBytes, writable: false);
            using var obfMs = new MemoryStream(obfBytes, writable: false);
            var origAsm = origAlc.LoadFromStream(origMs);
            var obfAsm = obfAlc.LoadFromStream(obfMs);
            var oType = origAsm.GetType("LeafSuite")!;
            var nType = obfAsm.GetType("LeafSuite")!;

            if (IsSupportedNativeOffloadArch)
            {
                void AssertSame(string name, params object[] args)
                {
                    var oMethod = oType.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
                    var nMethod = nType.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
                    var expected = oMethod.Invoke(null, args);
                    var actual = nMethod.Invoke(null, args);
                    actual.ShouldBe(expected, $"Mismatch on {name}({string.Join(", ", args)})");
                }

                // Boundary checks across all supported types and ops.
                foreach (var v in new[] { 0, 1, -1, 42, -42, int.MinValue + 1, int.MaxValue })
                {
                    AssertSame("NegInt", v);
                    AssertSame("NotInt", v);
                    AssertSame("UninitLocals", v);
                }

                foreach (var v in new[] { 0L, 1L, -1L, long.MinValue + 1, long.MaxValue, 0x0123456789ABCDEFL })
                {
                    AssertSame("NegLong", v);
                    AssertSame("NotLong", v);
                }

                AssertSame("AddSubMulInt", int.MinValue, int.MaxValue, -7);
                AssertSame("AddSubMulLong", long.MinValue, long.MaxValue, -13L);
                AssertSame("DivRemSignedInt", -12345, 7);
                AssertSame("DivRemSignedInt", int.MinValue + 1, -3);
                AssertSame("DivRemUnsignedInt", uint.MaxValue, 7u);
                AssertSame("DivRemSignedLong", -98765432101L, 97L);
                AssertSame("DivRemUnsignedLong", ulong.MaxValue, 97UL);
                AssertSame("BitwiseShiftsInt", -123456789, 31);
                AssertSame("BitwiseShiftsLong", unchecked((long)0xFEDCBA9876543210UL), 13);

                AssertSame("ComparisonsInt", -1, 1);
                AssertSame("ComparisonsInt", 5, 5);
                AssertSame("ComparisonsInt", int.MinValue, int.MaxValue);
                AssertSame("ComparisonsLong", -1L, 1L);
                AssertSame("ComparisonsLong", 5L, 5L);
                AssertSame("ComparisonsLong", long.MinValue, long.MaxValue);

                foreach (var a in new[] { false, true })
                    foreach (var b in new[] { false, true })
                        foreach (var c in new[] { false, true })
                            AssertSame("BoolOps", a, b, c);

                AssertSame("SByteOp", sbyte.MinValue, (sbyte)1);
                AssertSame("ByteOp", byte.MaxValue, (byte)17);
                AssertSame("ShortOp", short.MinValue, (short)123);
                AssertSame("UShortOp", ushort.MaxValue, (ushort)0x1234);
                AssertSame("CharOp", 'A', 25);
                AssertSame("NIntOp", unchecked((nint)(-1234567890123L)), (nint)99999);
                AssertSame("NUIntOp", unchecked((nuint)0xDEADBEEFCAFEBABEUL), (nuint)0x12345678UL);
                nType.GetMethod("VoidSink")!.Invoke(null, [123]);

                AssertSame("Conversions", -1, uint.MaxValue, (sbyte)-5, (byte)250, (short)-300, (ushort)65000);
                AssertSame("FiveArgs", 1, -2, 3, -4, 5);
                AssertSame("SixArgs", 10000000000L, -7, 999999999L, (byte)200, -55555555555L, (short)-321);
                AssertSame("SevenArgs", 11, 22, 33, -44, 55, 66, -77);
                AssertSame("EightArgs", 1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L);

                for (var s = -2; s <= 8; s++)
                    AssertSame("SwitchDispatch", s);

                AssertSame("Fnv1a64", 0xCAFEBABEDEADBEEFUL, 64);
                AssertSame("XteaEncryptLow", 0x11223344u, 0x55667788u, 0x01020304u, 0x05060708u, 0x090A0B0Cu, 0x0D0E0F10u);
                AssertSame("Crc32Step", 0xFFFFFFFFu, (byte)0xA5);
                AssertSame("Fibonacci", 30);
                AssertSame("Gcd", -1071, 462);

                // Proof of strict W^X on the live mapped function pointer in <NativeOffload>._fns[0].
                if (OperatingSystem.IsWindows())
                {
                    var helperType = obfAsm.GetType("Obfy.Runtime.<NativeOffload>")!;
                    var fnsField = helperType.GetField("_fns", BindingFlags.NonPublic | BindingFlags.Static)!;
                    var fns = (IntPtr[])fnsField.GetValue(null)!;
                    fns.Length.ShouldBeGreaterThan(0);
                    var querySize = (UIntPtr)Marshal.SizeOf<MemoryBasicInformation>();
                    VirtualQuery(fns[0], out var mbi, querySize).ShouldNotBe(UIntPtr.Zero);
                    mbi.Protect.ShouldBe(0x20u); // PAGE_EXECUTE_READ (strict W^X, NOT 0x40 PAGE_EXECUTE_READWRITE)
                }

                // 1,000-iteration deterministic PRNG fuzzing.
                var rng = new Random(0x0BF7_12C);
                var oAdd = oType.GetMethod("AddSubMulInt")!.CreateDelegate<Func<int, int, int, int>>();
                var nAdd = nType.GetMethod("AddSubMulInt")!.CreateDelegate<Func<int, int, int, int>>();
                var oEight = oType.GetMethod("EightArgs")!.CreateDelegate<Func<long, long, long, long, long, long, long, long, long>>();
                var nEight = nType.GetMethod("EightArgs")!.CreateDelegate<Func<long, long, long, long, long, long, long, long, long>>();
                var oXtea = oType.GetMethod("XteaEncryptLow")!.CreateDelegate<Func<uint, uint, uint, uint, uint, uint, uint>>();
                var nXtea = nType.GetMethod("XteaEncryptLow")!.CreateDelegate<Func<uint, uint, uint, uint, uint, uint, uint>>();
                var oSwitch = oType.GetMethod("SwitchDispatch")!.CreateDelegate<Func<int, int>>();
                var nSwitch = nType.GetMethod("SwitchDispatch")!.CreateDelegate<Func<int, int>>();
                var oDivU = oType.GetMethod("DivRemUnsignedLong")!.CreateDelegate<Func<ulong, ulong, ulong>>();
                var nDivU = nType.GetMethod("DivRemUnsignedLong")!.CreateDelegate<Func<ulong, ulong, ulong>>();

                for (var i = 0; i < 1000; i++)
                {
                    var a = rng.Next(int.MinValue, int.MaxValue);
                    var b = rng.Next(int.MinValue, int.MaxValue);
                    var c = rng.Next(int.MinValue, int.MaxValue);
                    nAdd(a, b, c).ShouldBe(oAdd(a, b, c));

                    var l0 = rng.NextInt64();
                    var l1 = rng.NextInt64();
                    var l2 = rng.NextInt64();
                    var l3 = rng.NextInt64();
                    var l4 = rng.NextInt64();
                    var l5 = rng.NextInt64();
                    var l6 = rng.NextInt64();
                    var l7 = rng.NextInt64();
                    nEight(l0, l1, l2, l3, l4, l5, l6, l7).ShouldBe(oEight(l0, l1, l2, l3, l4, l5, l6, l7));

                    var u0 = unchecked((uint)rng.NextInt64());
                    var u1 = unchecked((uint)rng.NextInt64());
                    nXtea(u0, u1, unchecked((uint)a), unchecked((uint)b), unchecked((uint)c), unchecked((uint)i))
                        .ShouldBe(oXtea(u0, u1, unchecked((uint)a), unchecked((uint)b), unchecked((uint)c), unchecked((uint)i)));

                    var sw = rng.Next(-5, 12);
                    nSwitch(sw).ShouldBe(oSwitch(sw));

                    var den = (ulong)rng.Next(1, 10_000);
                    var num = unchecked((ulong)l0);
                    nDivU(num, den).ShouldBe(oDivU(num, den));
                }

                // 8-thread concurrent stress test.
                Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, threadId =>
                {
                    for (var iter = 0; iter < 200; iter++)
                    {
                        var x = (uint)(threadId * 1000 + iter);
                        nXtea(x, x ^ 0x12345678u, 1u, 2u, 3u, 4u)
                            .ShouldBe(oXtea(x, x ^ 0x12345678u, 1u, 2u, 3u, 4u));
                        nAdd(threadId, iter, iter - threadId)
                            .ShouldBe(oAdd(threadId, iter, iter - threadId));
                    }
                });
            }
            else
            {
                AssertUnsupportedArchitectureInvoke(nType.GetMethod("NegInt", BindingFlags.Public | BindingFlags.Static)!, [42]);
            }
        }
        finally
        {
            origAlc.Unload();
            obfAlc.Unload();
        }
    }

    #endregion

    #region Eligibility & Full Pipeline Composition

    [Fact]
    public async Task NativeOffload_SkipsIneligibleMethods_WithClearReasons_AndPreservesBehavior()
    {
        const string code = """
            public struct Pair { public int A; public int B; }

            public static class Mixed
            {
                public static int EligibleLeaf(int x, int y) => unchecked((x + y) * 3 - x);
                public static string ReturnsString(int x) => "v=" + x;
                public static object ReturnsObject(object o) => o ?? new object();
                public static int TakesStruct(Pair p) => p.A + p.B;
                public static float FloatMath(float a, float b) => a + b * 2f;
                public static double DoubleMath(double a, double b) => a + b * 2d;
                public static float FloatRem(float a, float b) => a % b;
                public static decimal DecimalMath(decimal a, decimal b) => a + b;
                public static int ByRefParam(ref int x) { x += 5; return x; }
                public static int WithEh(int x) { try { return 100 / x; } catch { return -1; } }
                public static T GenericMethod<T>(T value) => value;
                public static int CallsHelper(int x) => EligibleLeaf(x, 1) + 2;
                public static int NineArgs(int a, int b, int c, int d, int e, int f, int g, int h, int i)
                    => a + b + c + d + e + f + g + h + i;
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "MixedLib", code);
        var output = Path.Combine(_dir, "MixedLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        // EligibleLeaf, FloatMath, DoubleMath, and ByRefParam (supported since NativeOffload v2)
        result.Statistics.ProtectionsApplied.ShouldBe(4);

        var reasons = result.SkippedItems.Select(static s => $"{s.ItemName}: {s.Details}").ToList();
        reasons.ShouldContain(r => r.Contains("ReturnsString", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("ReturnsObject", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("TakesStruct", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("FloatRem", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("DecimalMath", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("WithEh", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("GenericMethod", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("CallsHelper", StringComparison.Ordinal));
        reasons.ShouldContain(r => r.Contains("NineArgs", StringComparison.Ordinal));

        WithStreamLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("Mixed")!;
            if (IsSupportedNativeOffloadArch)
            {
                t.GetMethod("EligibleLeaf")!.Invoke(null, [4, 7]).ShouldBe(29);
                t.GetMethod("CallsHelper")!.Invoke(null, [5]).ShouldBe(15);
                var refArgs = new object?[] { 10 };
                t.GetMethod("ByRefParam")!.Invoke(null, refArgs).ShouldBe(15);
                refArgs[0].ShouldBe(15);
            }
            else
            {
                AssertUnsupportedArchitectureInvoke(t.GetMethod("EligibleLeaf")!, [4, 7]);
            }
            t.GetMethod("ReturnsString")!.Invoke(null, [9]).ShouldBe("v=9");
            t.GetMethod("FloatMath")!.Invoke(null, [1.5f, 2.0f]).ShouldBe(5.5f);
            t.GetMethod("DoubleMath")!.Invoke(null, [1.5d, 2.0d]).ShouldBe(5.5d);
            t.GetMethod("WithEh")!.Invoke(null, [0]).ShouldBe(-1);
            t.GetMethod("NineArgs")!.Invoke(null, [1, 2, 3, 4, 5, 6, 7, 8, 9]).ShouldBe(45);
            return 0;
        });
    }

    [Fact]
    public async Task NativeOffload_CombinedWithAllProtections_ExecutesAccurately()
    {
        const string code = """
            using System;

            internal static class Program
            {
                private static int LeafKernel(int a, int b) => unchecked((a ^ b) + (a - b) * 1);

                private static int VmTarget(int x)
                {
                    int acc = x + 123456;
                    return unchecked(acc * 3 - 789);
                }

                private static string Greeting() => "wave12c-native-ok";

                private static int Main()
                {
                    int leaf = LeafKernel(42, 19);
                    int vm = VmTarget(7);
                    string s = Greeting();
                    Console.WriteLine($"{leaf}|{vm}|{s}");
                    return leaf == ((42 ^ 19) + (42 - 19)) && vm == ((7 + 123456) * 3 - 789) && s == "wave12c-native-ok" ? 0 : 1;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave12CApp", code);
        var outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(outDir);
        var output = Path.Combine(outDir, "Wave12CApp.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.StringEncryption.Enabled = true;
        settings.ConstantEncryption.Enabled = true;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.Virtualization.Enabled = true;
        settings.Protection.MethodEncryption = OperatingSystem.IsWindows();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);

        using (var obfMod = ModuleDefMD.Load(output))
        {
            obfMod.GetTypes()
                .SelectMany(static t => t.Methods)
                .Any(static m => m.HasBody && m.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli))
                .ShouldBeTrue("Expected at least one NativeOffload calli stub in combined output.");
        }

        var (exitCode, stdout, stderr) = RunDotNetCapture(output);
        if (IsSupportedNativeOffloadArch)
        {
            exitCode.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
            stdout.Trim().ShouldBe("80|369600|wave12c-native-ok");
        }
        else
        {
            exitCode.ShouldNotBe(0, $"Expected PlatformNotSupportedException on unsupported arch.\nstdout={stdout}\nstderr={stderr}");
            stderr.ShouldContain("PlatformNotSupportedException");
        }
    }

    [Fact]
    public async Task NativeOffload_DivRem_ThrowsCatchableManagedExceptions_AndSkipsEightArgDivRem()
    {
        const string code = """
            public static class DivRemSuite
            {
                public static int SafeDiv(int a, int b) => a / b;
                public static int SafeRem(int a, int b) => a % b;
                public static uint SafeDivU(uint a, uint b) => a / b;
                public static uint SafeRemU(uint a, uint b) => a % b;
                public static long SafeDiv64(long a, long b) => a / b;
                public static long SafeRem64(long a, long b) => a % b;
                public static ulong SafeDivU64(ulong a, ulong b) => a / b;
                public static ulong SafeRemU64(ulong a, ulong b) => a % b;
                public static void VoidDiv(int a, int b) { if ((a / b) == 999999) { int x = a + b; } }
                public static int SevenArgDiv(int a, int b, int c, int d, int e, int f, int g)
                    => unchecked(a + b + c + d + e + f) / g;
                public static int EightArgDiv(int a, int b, int c, int d, int e, int f, int g, int h)
                    => unchecked(a + b + c + d + e + f + g) / h;
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "DivRemLib", code);
        var output = Path.Combine(_dir, "DivRemLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(10);

        var skipped = result.SkippedItems.Select(static s => $"{s.ItemName}: {s.Details}").ToList();
        skipped.ShouldContain(r => r.Contains("EightArgDiv", StringComparison.Ordinal) && r.Contains("more than 7 parameters", StringComparison.Ordinal));

        using (var obfMod = ModuleDefMD.Load(output))
        {
            var t = obfMod.Find("DivRemSuite", false)!;
            t.FindMethod("SevenArgDiv")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeTrue();
            t.FindMethod("EightArgDiv")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeFalse();
            t.FindMethod("VoidDiv")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeTrue();
        }

        WithStreamLoadedAssembly(output, asm =>
        {
            var t = asm.GetType("DivRemSuite")!;
            var safeDiv = t.GetMethod("SafeDiv")!.CreateDelegate<Func<int, int, int>>();
            var eightArgDiv = t.GetMethod("EightArgDiv")!.CreateDelegate<Func<int, int, int, int, int, int, int, int, int>>();
            eightArgDiv(1, 2, 3, 4, 5, 6, 7, 7).ShouldBe(4);

            if (IsSupportedNativeOffloadArch)
            {
                var safeRem = t.GetMethod("SafeRem")!.CreateDelegate<Func<int, int, int>>();
                var safeDivU = t.GetMethod("SafeDivU")!.CreateDelegate<Func<uint, uint, uint>>();
                var safeRemU = t.GetMethod("SafeRemU")!.CreateDelegate<Func<uint, uint, uint>>();
                var safeDiv64 = t.GetMethod("SafeDiv64")!.CreateDelegate<Func<long, long, long>>();
                var safeRem64 = t.GetMethod("SafeRem64")!.CreateDelegate<Func<long, long, long>>();
                var safeDivU64 = t.GetMethod("SafeDivU64")!.CreateDelegate<Func<ulong, ulong, ulong>>();
                var safeRemU64 = t.GetMethod("SafeRemU64")!.CreateDelegate<Func<ulong, ulong, ulong>>();
                var voidDiv = t.GetMethod("VoidDiv")!.CreateDelegate<Action<int, int>>();
                var sevenArgDiv = t.GetMethod("SevenArgDiv")!.CreateDelegate<Func<int, int, int, int, int, int, int, int>>();

                safeDiv(int.MinValue, 1).ShouldBe(int.MinValue);
                safeDiv(42, -7).ShouldBe(-6);
                safeRem(-43, 7).ShouldBe(-1);
                safeDivU(uint.MaxValue, uint.MaxValue).ShouldBe(1u);
                safeRemU(25u, 4u).ShouldBe(1u);
                safeDiv64(long.MinValue, 1L).ShouldBe(long.MinValue);
                safeRem64(-100L, 9L).ShouldBe(-1L);
                safeDivU64(ulong.MaxValue, 1UL).ShouldBe(ulong.MaxValue);
                safeRemU64(100UL, 7UL).ShouldBe(2UL);
                voidDiv(10, 2);
                sevenArgDiv(1, 2, 3, 4, 5, 6, 7).ShouldBe(3);

                Should.Throw<DivideByZeroException>(() => safeDiv(1, 0));
                Should.Throw<DivideByZeroException>(() => safeDivU(1u, 0u));
                Should.Throw<DivideByZeroException>(() => safeRemU(1u, 0u));
                Should.Throw<DivideByZeroException>(() => safeRem64(1L, 0L));
                Should.Throw<DivideByZeroException>(() => safeDivU64(1UL, 0UL));
                Should.Throw<DivideByZeroException>(() => safeRemU64(1UL, 0UL));
                Should.Throw<DivideByZeroException>(() => voidDiv(1, 0));
                Should.Throw<DivideByZeroException>(() => sevenArgDiv(1, 2, 3, 4, 5, 6, 0));

                Should.Throw<OverflowException>(() => safeDiv(int.MinValue, -1));
                Should.Throw<OverflowException>(() => safeRem(int.MinValue, -1));
                Should.Throw<OverflowException>(() => safeDiv64(long.MinValue, -1L));
                Should.Throw<OverflowException>(() => safeRem64(long.MinValue, -1L));
                Should.Throw<OverflowException>(() => voidDiv(int.MinValue, -1));
            }
            else
            {
                var typeInit = Should.Throw<TypeInitializationException>(() => safeDiv(42, -7));
                typeInit.InnerException.ShouldBeOfType<PlatformNotSupportedException>();
            }
            return 0;
        });
    }

    [Fact]
    public async Task NativeOffload_BoolDirtyUpperBits_NonAsciiChar_I8Branch_AndNegativeConvNative()
    {
        var input = Path.Combine(_dir, "EdgeSemantics.dll");
        var output = Path.Combine(_dir, "EdgeSemantics.obf.dll");

        var asmDef = new AssemblyDefUser("EdgeSemantics", new Version(1, 0, 0, 0));
        var mod = new ModuleDefUser("EdgeSemantics.dll") { Kind = ModuleKind.Dll };
        asmDef.Modules.Add(mod);
        var corlib = mod.CorLibTypes;

        var type = new TypeDefUser("", "EdgeOps", corlib.Object.TypeDefOrRef)
        {
            Attributes = dnlib.DotNet.TypeAttributes.Public | dnlib.DotNet.TypeAttributes.Abstract | dnlib.DotNet.TypeAttributes.Sealed | dnlib.DotNet.TypeAttributes.BeforeFieldInit
        };
        mod.Types.Add(type);

        MethodDef AddStatic(string name, MethodSig sig, params Instruction[] instrs)
        {
            var m = new MethodDefUser(name, sig, dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static | dnlib.DotNet.MethodAttributes.HideBySig);
            var body = new CilBody { InitLocals = true, MaxStack = 8 };
            foreach (var instr in instrs)
                body.Instructions.Add(instr);
            body.UpdateInstructionOffsets();
            m.Body = body;
            type.Methods.Add(m);
            return m;
        }

        AddStatic("BoolIdentity", MethodSig.CreateStatic(corlib.Boolean, corlib.Boolean),
            Instruction.Create(OpCodes.Nop),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ret));

        AddStatic("BoolNot", MethodSig.CreateStatic(corlib.Boolean, corlib.Boolean),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Ceq),
            Instruction.Create(OpCodes.Ret));

        AddStatic("CharAdd", MethodSig.CreateStatic(corlib.Char, corlib.Char, corlib.Int32),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Conv_U2),
            Instruction.Create(OpCodes.Ret));

        var brFalseRet = Instruction.Create(OpCodes.Ldc_I4, 11);
        AddStatic("I8Brfalse", MethodSig.CreateStatic(corlib.Int32, corlib.Int64),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Brfalse, brFalseRet),
            Instruction.Create(OpCodes.Ldc_I4, 22),
            Instruction.Create(OpCodes.Ret),
            brFalseRet,
            Instruction.Create(OpCodes.Ret));

        var brTrueRet = Instruction.Create(OpCodes.Ldc_I4, 33);
        AddStatic("I8Brtrue", MethodSig.CreateStatic(corlib.Int32, corlib.Int64),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Brtrue, brTrueRet),
            Instruction.Create(OpCodes.Ldc_I4, 44),
            Instruction.Create(OpCodes.Ret),
            brTrueRet,
            Instruction.Create(OpCodes.Ret));

        AddStatic("NegI4ConvI", MethodSig.CreateStatic(corlib.IntPtr, corlib.Int32),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Conv_I),
            Instruction.Create(OpCodes.Nop),
            Instruction.Create(OpCodes.Ret));

        AddStatic("NegI4ConvU", MethodSig.CreateStatic(corlib.UIntPtr, corlib.Int32),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Conv_U),
            Instruction.Create(OpCodes.Nop),
            Instruction.Create(OpCodes.Ret));

        mod.Write(input);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(7);

        var boolIdIndex = -1;
        var boolNotIndex = -1;
        using (var obfMod = ModuleDefMD.Load(output))
        {
            var obfType = obfMod.Find("EdgeOps", false)!;
            foreach (var m in obfType.Methods)
            {
                var calliIdx = -1;
                var instrs = m.Body.Instructions;
                for (var i = 0; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode.Code == Code.Ldelem_I && i > 0)
                        calliIdx = instrs[i - 1].GetLdcI4Value();
                }

                calliIdx.ShouldBeGreaterThanOrEqualTo(0, $"{m.Name} was not offloaded.");
                if (m.Name == "BoolIdentity") boolIdIndex = calliIdx;
                if (m.Name == "BoolNot") boolNotIndex = calliIdx;
            }
        }

        var origBytes = File.ReadAllBytes(input);
        var obfBytes = File.ReadAllBytes(output);
        var origAlc = new AssemblyLoadContext($"EdgeOrig_{Guid.NewGuid():N}", isCollectible: true);
        var obfAlc = new AssemblyLoadContext($"EdgeObf_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var origMs = new MemoryStream(origBytes, writable: false);
            using var obfMs = new MemoryStream(obfBytes, writable: false);
            var origType = origAlc.LoadFromStream(origMs).GetType("EdgeOps")!;
            var obfAsm = obfAlc.LoadFromStream(obfMs);
            var obfType = obfAsm.GetType("EdgeOps")!;

            if (IsSupportedNativeOffloadArch)
            {
                // Invoke raw native pointers with dirty upper bits (0x100 / 0x101 / 0x102) in ECX/EDI/W0.
                var helperType = obfAsm.GetType("Obfy.Runtime.<NativeOffload>")!;
                var fns = (IntPtr[])helperType.GetField("_fns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                var rawBoolId = Marshal.GetDelegateForFunctionPointer<RawBoolFn>(fns[boolIdIndex]);
                var rawBoolNot = Marshal.GetDelegateForFunctionPointer<RawBoolFn>(fns[boolNotIndex]);

                rawBoolId(0x100).ShouldBe((byte)0);
                rawBoolId(0x101).ShouldBe((byte)1);
                rawBoolId(0x102).ShouldBe((byte)1);
                rawBoolNot(0x100).ShouldBe((byte)1);
                rawBoolNot(0x101).ShouldBe((byte)0);

                void AssertSame(string name, params object[] args)
                {
                    var expected = origType.GetMethod(name)!.Invoke(null, args);
                    var actual = obfType.GetMethod(name)!.Invoke(null, args);
                    actual.ShouldBe(expected, $"Mismatch on {name}({string.Join(", ", args)})");
                }

                AssertSame("CharAdd", '\u4E2D', 0);
                AssertSame("CharAdd", '\uFFFF', 0);
                AssertSame("CharAdd", '\uFFFF', 1);

                foreach (var v in new[] { 0L, 1L, -1L, 0x1_0000_0000L, -0x1_0000_0000L, long.MinValue })
                {
                    AssertSame("I8Brfalse", v);
                    AssertSame("I8Brtrue", v);
                }

                foreach (var v in new[] { 0, 1, -1, int.MinValue, int.MaxValue })
                {
                    AssertSame("NegI4ConvI", v);
                    AssertSame("NegI4ConvU", v);
                }
            }
            else
            {
                AssertUnsupportedArchitectureInvoke(obfType.GetMethod("BoolIdentity")!, [true]);
            }
        }
        finally
        {
            origAlc.Unload();
            obfAlc.Unload();
        }
    }

    [Theory]
    [InlineData(ObfuscationLevel.Standard)]
    [InlineData(ObfuscationLevel.Aggressive)]
    public async Task NativeOffload_StandardAndAggressive_OffloadsCryptoAndHashKernels(ObfuscationLevel level)
    {
        var input = CoreServicesTestSupport.CompileLibrary(_dir, $"PresetSuite_{level}", ComprehensiveLeafSource);
        var output = Path.Combine(_dir, $"PresetSuite_{level}.obf.dll");

        var settings = ObfySettings.ForLevel(level);
        settings.Level = ObfuscationLevel.Custom;
        settings.Protection.NativeOffload = true;
        settings.Virtualization.Enabled = false;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDecompiler.Enabled = true;
        settings.ConstantEncryption.Enabled = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Metadata.PruneUnusedMetadata = true;
        settings.SymbolRenaming.PreservePublicApi = true;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var targetNames = new[] { "XteaEncryptLow", "Fnv1a64", "Crc32Step" };
        using (var obfMod = ModuleDefMD.Load(output))
        {
            var leafType = obfMod.Find("LeafSuite", false)!;
            foreach (var name in targetNames)
            {
                var method = leafType.FindMethod(name);
                method.ShouldNotBeNull($"Expected {name} to remain present.");
                method.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli)
                    .ShouldBeTrue($"Expected {name} to be offloaded to native x64 under {level}.");
            }
        }

        var origBytes = File.ReadAllBytes(input);
        var obfBytes = File.ReadAllBytes(output);
        var origAlc = new AssemblyLoadContext($"PresetOrig_{Guid.NewGuid():N}", isCollectible: true);
        var obfAlc = new AssemblyLoadContext($"PresetObf_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var origMs = new MemoryStream(origBytes, writable: false);
            using var obfMs = new MemoryStream(obfBytes, writable: false);
            var origType = origAlc.LoadFromStream(origMs).GetType("LeafSuite")!;
            var obfType = obfAlc.LoadFromStream(obfMs).GetType("LeafSuite")!;

            if (IsSupportedNativeOffloadArch)
            {
                var origXtea = origType.GetMethod("XteaEncryptLow")!.Invoke(null, [0x11223344u, 0x55667788u, 1u, 2u, 3u, 4u]);
                var obfXtea = obfType.GetMethod("XteaEncryptLow")!.Invoke(null, [0x11223344u, 0x55667788u, 1u, 2u, 3u, 4u]);
                obfXtea.ShouldBe(origXtea);

                var origFnv = origType.GetMethod("Fnv1a64")!.Invoke(null, [0xCAFEBABEDEADBEEFUL, 64]);
                var obfFnv = obfType.GetMethod("Fnv1a64")!.Invoke(null, [0xCAFEBABEDEADBEEFUL, 64]);
                obfFnv.ShouldBe(origFnv);

                var origCrc = origType.GetMethod("Crc32Step")!.Invoke(null, [0xFFFFFFFFu, (byte)0xA5]);
                var obfCrc = obfType.GetMethod("Crc32Step")!.Invoke(null, [0xFFFFFFFFu, (byte)0xA5]);
                obfCrc.ShouldBe(origCrc);
            }
            else
            {
                AssertUnsupportedArchitectureInvoke(
                    obfType.GetMethod("XteaEncryptLow")!,
                    [0x11223344u, 0x55667788u, 1u, 2u, 3u, 4u]);
            }
        }
        finally
        {
            origAlc.Unload();
            obfAlc.Unload();
        }
    }

    [Fact]
    public async Task NativeOffload_SkipsOversizedStackFrame_AndAssemblerEnforcesGuard()
    {
        var asm = new X64Assembler();
        asm.EmitPrologue(IlToX64Compiler.MaxFrameSize);
        Should.Throw<ArgumentOutOfRangeException>(() => new X64Assembler().EmitPrologue(IlToX64Compiler.MaxFrameSize + 16));

        var input = Path.Combine(_dir, "HugeFrame.dll");
        var output = Path.Combine(_dir, "HugeFrame.obf.dll");

        var asmDef = new AssemblyDefUser("HugeFrame", new Version(1, 0, 0, 0));
        var mod = new ModuleDefUser("HugeFrame.dll") { Kind = ModuleKind.Dll };
        asmDef.Modules.Add(mod);
        var corlib = mod.CorLibTypes;

        var type = new TypeDefUser("", "Frames", corlib.Object.TypeDefOrRef)
        {
            Attributes = dnlib.DotNet.TypeAttributes.Public | dnlib.DotNet.TypeAttributes.Abstract | dnlib.DotNet.TypeAttributes.Sealed | dnlib.DotNet.TypeAttributes.BeforeFieldInit
        };
        mod.Types.Add(type);

        var hugeMethod = new MethodDefUser(
            "OversizedLocals",
            MethodSig.CreateStatic(corlib.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static | dnlib.DotNet.MethodAttributes.HideBySig);
        var body = new CilBody { InitLocals = true, MaxStack = 4 };
        for (var i = 0; i < 513; i++)
            body.Variables.Add(new Local(corlib.Int32));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 77));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        hugeMethod.Body = body;
        type.Methods.Add(hugeMethod);

        mod.Write(input);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(0);
        result.SkippedItems.ShouldContain(s =>
            s.ItemName.Contains("OversizedLocals", StringComparison.Ordinal) &&
            s.Details == "stack frame exceeds 4096-byte leaf limit");

        WithStreamLoadedAssembly(output, loaded =>
        {
            loaded.GetType("Frames")!.GetMethod("OversizedLocals")!.Invoke(null, null).ShouldBe(77);
            return 0;
        });
    }

    [Fact]
    public async Task NativeOffload_TamperedHashBlob_FailsIntegrityBeforePopulateFns()
    {
        if (!IsSupportedNativeOffloadArch)
            return;

        const string code = """
            public static class Kernel
            {
                public static int Calc(int x, int y) => unchecked((x * 13) + (y ^ 0x5A));
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "TamperHashLib", code);
        var output = Path.Combine(_dir, "TamperHashLib.obf.dll");
        var tampered = Path.Combine(_dir, "TamperHashLib.tampered.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var bytes = await File.ReadAllBytesAsync(output);
        using (var mod = ModuleDefMD.Load(bytes))
        {
            var helper = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<NativeOffload>");
            var hashField = helper.FindField("_h").ShouldNotBeNull();
            hashField.InitialValue.Length.ShouldBe(96);
            var fileOff = (int)mod.Metadata.PEImage.ToFileOffset(hashField.RVA);
            var activeOff = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? 64
                : (OperatingSystem.IsWindows() ? 0 : 32);
            bytes[fileOff + activeOff] ^= 0x01;

            // Confirm Init verifies SHA-256 against _h and throws before VirtualProtect/mprotect and before storing _fns.
            var initIns = helper.FindMethod("Init")!.Body.Instructions;
            var hashIdx = initIns.ToList().FindIndex(i => i.OpCode == OpCodes.Ldsflda && Equals(i.Operand, hashField));
            var rxIdx = initIns.ToList().FindIndex(i => i.Operand is IMethod m && m.Name == (OperatingSystem.IsWindows() ? "VirtualProtect" : "mprotect"));
            var fnsIdx = initIns.ToList().FindIndex(i => i.OpCode == OpCodes.Stsfld && i.Operand is IField f && f.Name == "_fns");
            hashIdx.ShouldBeGreaterThan(0);
            rxIdx.ShouldBeGreaterThan(hashIdx);
            fnsIdx.ShouldBeGreaterThan(rxIdx);
        }

        await File.WriteAllBytesAsync(tampered, bytes);
        WithStreamLoadedAssembly(tampered, loaded =>
        {
            var ex = Should.Throw<TargetInvocationException>(() =>
                loaded.GetType("Kernel")!.GetMethod("Calc")!.Invoke(null, [3, 4]));
            var typeInit = ex.InnerException.ShouldBeOfType<TypeInitializationException>();
            var inner = typeInit.InnerException.ShouldBeOfType<InvalidOperationException>();
            inner.ShouldNotBeNull();
            return 0;
        });
    }

    #endregion
}
