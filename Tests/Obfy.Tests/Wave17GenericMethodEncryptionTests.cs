using System.Diagnostics;
using Autofac;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave17GenericMethodEncryptionTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave17-genenc");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    private const string GenericWorkloadSource = """
        using System;
        using System.Threading.Tasks;

        public readonly struct TagVal
        {
            public readonly int Code;
            public TagVal(int code) { Code = code; }
        }

        public sealed class Box<T>
        {
            private readonly T _value;

            public Box(T value)
            {
                _value = value;
            }

            public int ComputeHashMix(int salt)
            {
                int h = _value is null ? 17 : _value.GetHashCode();
                return unchecked(((h ^ salt) * 31) + 7);
            }

            public string Combine<U>(U other, int weight)
            {
                int a = weight * 3 + 1;
                return $"{_value}:{other}:{a}";
            }
        }

        public static class OuterGeneric<T>
        {
            public static class NestedWorker
            {
                public static int Scale(int n)
                {
                    int acc = n * 13 + 5;
                    return acc ^ 0x1F;
                }
            }
        }

        public static class GenericHelpers
        {
            public static TOut Transform<TIn, TOut>(TIn input, Func<TIn, TOut> map)
            {
                if (map is null)
                    throw new ArgumentNullException(nameof(map));
                return map(input);
            }

            public static int CountNonNull<T>(T[] items)
            {
                int count = 0;
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i] is not null)
                        count++;
                }
                return count;
            }
        }

        public static class NeverCalledGeneric<T>
        {
            public static int DeadPath(int x) => (x * 97 + 13) ^ 0x55;
        }

        public static class Program
        {
            public static int Main()
            {
                var intBox = new Box<int>(42);
                var strBox = new Box<string>("obfy");
                var tagBox = new Box<TagVal>(new TagVal(9));

                string c1 = intBox.Combine("ok", 4);
                string c2 = strBox.Combine(99, 2);
                int nested1 = OuterGeneric<int>.NestedWorker.Scale(10);
                int nested2 = OuterGeneric<string>.NestedWorker.Scale(10);
                long transformed = GenericHelpers.Transform<int, long>(25, x => x * 100L + 3L);
                int nonNull = GenericHelpers.CountNonNull(new string?[] { "a", null, "b", "c" });
                int tagMix = tagBox.ComputeHashMix(5);

                // Concurrent multi-instantiation stress (verifies lazy/eager/JIT-hook thread safety).
                int[] results = new int[16];
                Parallel.For(0, results.Length, i =>
                {
                    var b = new Box<int>(i + 1);
                    int m = b.ComputeHashMix(i * 7);
                    int n = OuterGeneric<double>.NestedWorker.Scale(i);
                    long t = GenericHelpers.Transform<int, long>(i, v => v * 2L + 1L);
                    results[i] = unchecked(m ^ n ^ (int)t);
                });

                int parallelCheck = 0;
                for (int i = 0; i < results.Length; i++)
                    parallelCheck ^= results[i];

                Console.WriteLine($"C1={c1}|C2={c2}|N1={nested1}|N2={nested2}|TR={transformed}|NN={nonNull}|TM={tagMix != 0}|PC={parallelCheck != 0}");
                return 0;
            }
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MethodEncryption_EagerAndLazy_EncryptsGenericsAndNested_AndRunsConcurrently(bool lazy)
    {
        var label = lazy ? "lazy" : "eager";
        var inDir = Path.Combine(_dir, $"in-{label}");
        var outDir = Path.Combine(_dir, $"out-{label}");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir);

        var inputPath = CoreServicesTestSupport.CompileExe(inDir, $"GenEncApp_{label}", GenericWorkloadSource);
        var outputPath = Path.Combine(outDir, $"GenEncApp_{label}.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = lazy;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        var preCtx = await processor.LoadAsync(inputPath, settings);
        var preRes = await pipeline.ExecuteAsync(preCtx);
        preRes.Success.ShouldBeTrue(preRes.ErrorMessage);

        // Zero generic skips — generic types, generic methods, and nested types in generic parents are all encrypted.
        preCtx.SkippedItems.ShouldNotContain(s => s.Reason == SkipReason.GenericMethod);
        preCtx.MethodEncryptionMetadata.ShouldNotBeNull();
        var encryptedNames = preCtx.MethodEncryptionMetadata!.Entries
            .Select(e => $"{e.Method.DeclaringType?.Name}::{e.Method.Name}")
            .ToList();

        encryptedNames.ShouldContain("Box`1::ComputeHashMix");
        encryptedNames.ShouldContain("Box`1::Combine");
        encryptedNames.ShouldContain("NestedWorker::Scale");
        encryptedNames.ShouldContain("GenericHelpers::Transform");
        encryptedNames.ShouldContain("GenericHelpers::CountNonNull");
        encryptedNames.ShouldContain("NeverCalledGeneric`1::DeadPath");

        if (lazy)
        {
            preCtx.MethodEncryptionMetadata.Groups.Count.ShouldBeGreaterThan(0);
        }

        var obfRes = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        obfRes.Success.ShouldBeTrue(obfRes.ErrorMessage);

        if (!OperatingSystem.IsWindows())
            return;

        WriteRuntimeConfig(outputPath);
        var (exit, stdout, stderr) = RunDotnet(outputPath);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");

        int expectedNested = (10 * 13 + 5) ^ 0x1F;
        stdout.ShouldContain($"C1=42:ok:13|C2=obfy:99:7|N1={expectedNested}|N2={expectedNested}|TR=2503|NN=3|TM=True|PC=True");
    }

    [Fact]
    public async Task MethodEncryption_JitHook_EncryptsGenericsAndNested_WithZeroGenericSkips()
    {
        var inDir = Path.Combine(_dir, "in-jithook");
        var outDir = Path.Combine(_dir, "out-jithook");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir);

        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "GenEncJitApp", GenericWorkloadSource);
        var outputPath = Path.Combine(outDir, "GenEncJitApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        var ctx = await processor.LoadAsync(inputPath, settings);
        var res = await pipeline.ExecuteAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        ctx.SkippedItems.ShouldNotContain(s => s.Reason == SkipReason.GenericMethod);
        ctx.MethodEncryptionMetadata.ShouldNotBeNull();
        ctx.MethodEncryptionMetadata!.IsJitHook.ShouldBeTrue();
        var names = ctx.MethodEncryptionMetadata.Entries
            .Select(e => $"{e.Method.DeclaringType?.Name}::{e.Method.Name}")
            .ToList();
        names.ShouldContain("Box`1::ComputeHashMix");
        names.ShouldContain("Box`1::Combine");
        names.ShouldContain("NestedWorker::Scale");
        names.ShouldContain("GenericHelpers::Transform");

        var saveRes = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        saveRes.Success.ShouldBeTrue(saveRes.ErrorMessage);
    }

    private static void WriteRuntimeConfig(string assemblyPath)
    {
        var runtimeConfigPath = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");
        var version = Environment.Version;
        var tfm = $"net{version.Major}.{version.Minor}";
        var fwVersion = $"{version.Major}.{version.Minor}.0";
        File.WriteAllText(runtimeConfigPath, $$"""
            {
              "runtimeOptions": {
                "tfm": "{{tfm}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{fwVersion}}"
                }
              }
            }
            """);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunDotnet(string dllPath)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Child process timed out: {dllPath}");
        }

        return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
    }
}
