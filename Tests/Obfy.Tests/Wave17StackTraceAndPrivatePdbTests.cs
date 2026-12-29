using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using Autofac;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Unit and end-to-end tests for COMP-01: <see cref="StackTraceDecoder"/> (overload induction,
/// nested/generic/async frames, multi-map merging, report JSON maps, Portable PDB line lookup)
/// and remapped private Portable PDB emission (<c>metadata.emitPrivatePdb</c>).
/// </summary>
public sealed class Wave17StackTraceAndPrivatePdbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-w17-comp01-" + Guid.NewGuid().ToString("N"));

    public Wave17StackTraceAndPrivatePdbTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void StackTraceDecoder_DisambiguatesOverloadInduction_NestedGenericAsync_AndExceptionHeaders()
    {
        var map = new Dictionary<string, string>
        {
            ["Namespace:Acme.Billing"] = "n0",
            ["Type:Acme.Billing.InvoiceException"] = "e0",
            ["Type:Acme.Billing.Order"] = "t1",
            ["Type:Acme.Billing.OrderProcessor"] = "t0",
            ["Type:Acme.Billing.OrderProcessor/<ChargeAsync>d__4"] = "sm0",
            // Overload induction: two distinct methods on OrderProcessor share obfuscated name "a".
            ["Method:Acme.Billing.OrderProcessor.ChargeById(System.Void (System.Int32))"] = "a",
            ["Method:Acme.Billing.OrderProcessor.ChargeOrder(System.Void (Acme.Billing.Order,System.String))"] = "a",
            // Two methods with same arity AND identical signature-stripped ambiguity test:
            ["Method:Acme.Billing.OrderProcessor.AuditAlpha(System.Void (System.Object))"] = "b",
            ["Method:Acme.Billing.OrderProcessor.AuditBeta(System.Void (System.Decimal))"] = "b",
            ["Property:Acme.Billing.OrderProcessor.TotalAmount"] = "p0"
        };

        const string trace = """
            n0.e0: Payment declined
               at n0.t0.a(t1 x0, String x1)
               at n0.t0.a(Int32 id)
               at n0.t0.get_p0()
               at n0.t0+sm0.MoveNext()
               at n0.t0.b(UnknownType raw)
               at System.Threading.Tasks.Task.Execute()
            """;

        var decoder = new StackTraceDecoder();
        var result = decoder.Decode(trace, map);

        result.TotalFrames.ShouldBe(6);
        result.ResolvedFrames.ShouldBe(4);
        result.AmbiguousFrames.ShouldBe(1);
        result.UnmappedFrames.ShouldBe(1);

        result.DecodedText.ShouldContain("Acme.Billing.InvoiceException: Payment declined");
        result.DecodedText.ShouldContain("at Acme.Billing.OrderProcessor.ChargeOrder(Order x0, String x1)");
        result.DecodedText.ShouldContain("at Acme.Billing.OrderProcessor.ChargeById(Int32 id)");
        result.DecodedText.ShouldContain("at Acme.Billing.OrderProcessor.get_TotalAmount()");
        result.DecodedText.ShouldContain("at Acme.Billing.OrderProcessor+<ChargeAsync>d__4.MoveNext()");
        result.DecodedText.ShouldContain("[ambiguous: AuditAlpha(Object) | AuditBeta(Decimal)]");
        result.DecodedText.ShouldContain("at System.Threading.Tasks.Task.Execute()");

        result.Frames[0].Status.ShouldBe(StackFrameMatchKind.Resolved);
        result.Frames[0].OriginalMethod.ShouldBe("ChargeOrder");
        result.Frames[1].OriginalMethod.ShouldBe("ChargeById");
        result.Frames[4].Status.ShouldBe(StackFrameMatchKind.Ambiguous);
        result.Frames[4].Candidates.Count.ShouldBe(2);
        result.Frames[5].Status.ShouldBe(StackFrameMatchKind.Unmapped);
    }

    [Fact]
    public async Task StackTraceDecoder_LoadSymbolMapsAsync_MergesDirectoryAndReportJson()
    {
        var mapsDir = Path.Combine(_dir, "maps");
        Directory.CreateDirectory(mapsDir);

        var map1 = new Dictionary<string, string>
        {
            ["Namespace:App.Core"] = "a",
            ["Type:App.Core.Engine"] = "A"
        };
        var report2 = new
        {
            version = "2.1.0",
            symbolMap = new Dictionary<string, string>
            {
                ["Method:App.Core.Engine.Execute(System.Void ())"] = "m0"
            }
        };

        await File.WriteAllTextAsync(Path.Combine(mapsDir, "a.map.json"), JsonSerializer.Serialize(map1));
        await File.WriteAllTextAsync(Path.Combine(mapsDir, "b.report.json"), JsonSerializer.Serialize(report2));

        var decoder = new StackTraceDecoder();
        var merged = await decoder.LoadSymbolMapsAsync([mapsDir]);

        merged.Count.ShouldBe(3);
        var decoded = decoder.Decode("   at a.A.m0()", merged);
        decoded.ResolvedFrames.ShouldBe(1);
        decoded.DecodedText.ShouldContain("at App.Core.Engine.Execute()");
    }

    [Fact]
    public async Task LiveE2E_ObfuscatedAppCrashStackTrace_DecodesOverloadedAndAsyncFrames()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;

            namespace DemoApp
            {
                internal sealed class Payload
                {
                    public string Tag { get; }
                    public Payload(string tag) => Tag = tag;
                }

                internal static class Pipeline
                {
                    public static Task RunAsync(Payload payload) => ProcessPayloadAsync(payload);

                    private static async Task ProcessPayloadAsync(Payload payload)
                    {
                        await Task.Yield();
                        Dispatch(payload, 99);
                    }

                    private static void Dispatch(int code)
                    {
                        throw new InvalidOperationException("code=" + code);
                    }

                    private static void Dispatch(Payload payload, int weight)
                    {
                        ValidateSecret(payload.Tag, weight);
                    }

                    private static void ValidateSecret(string tag, int weight)
                    {
                        throw new InvalidOperationException("boom:" + tag + ":" + weight);
                    }
                }

                public static class Program
                {
                    public static async Task<int> Main()
                    {
                        try
                        {
                            await Pipeline.RunAsync(new Payload("alpha"));
                            return 0;
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(ex.ToString());
                            return 42;
                        }
                    }
                }
            }
            """;

        var inputExe = CoreServicesTestSupport.CompileExe(_dir, "CrashTraceDemo", source);
        var obfDir = Path.Combine(_dir, "obf");
        Directory.CreateDirectory(obfDir);
        var outputExe = Path.Combine(obfDir, "CrashTraceDemo.dll");
        WriteRuntimeConfig(outputExe);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.OverloadInduction = true;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Intensity = 60;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputExe, outputExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.SymbolMap.Count.ShouldBeGreaterThan(0);

        var psi = new ProcessStartInfo("dotnet", $"\"{outputExe}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(15_000).ShouldBeTrue(stderr);
        proc.ExitCode.ShouldBe(42, $"stdout={stdout}\nstderr={stderr}");

        // Confirm the raw stack trace is genuinely obfuscated (original names absent).
        stdout.ShouldNotContain("ValidateSecret");
        stdout.ShouldNotContain("Pipeline");

        var decoder = new StackTraceDecoder();
        var decoded = decoder.Decode(stdout, result.SymbolMap);
        decoded.ResolvedFrames.ShouldBeGreaterThanOrEqualTo(3);
        decoded.DecodedText.ShouldContain("DemoApp.Pipeline.ValidateSecret");
        decoded.DecodedText.ShouldContain("DemoApp.Pipeline.Dispatch");
        decoded.DecodedText.ShouldContain("ProcessPayloadAsync");
    }

    [Fact]
    public async Task PrivatePortablePdb_EmitsRemappedPdbWithMatchingCodeViewGuid_AndResolvesSequencePoints()
    {
        const string source = """
            using System;
            namespace PrivatePdbSample
            {
                internal static class Calculator
                {
                    public static int Compute(int x, int y)
                    {
                        var sum = x + y;
                        if (sum < 0)
                            throw new InvalidOperationException("negative");
                        return sum * 3;
                    }
                }
            }
            """;

        var inputDll = Path.Combine(_dir, "PrivatePdbSample.dll");
        var inputPdb = Path.Combine(_dir, "PrivatePdbSample.pdb");
        CompileLibraryWithPortablePdb(source, "Calculator.cs", inputDll, inputPdb);
        File.Exists(inputPdb).ShouldBeTrue();

        var outDir = Path.Combine(_dir, "public-out");
        var privatePdbDir = Path.Combine(_dir, "private-symbols");
        Directory.CreateDirectory(outDir);
        var outputDll = Path.Combine(outDir, "PrivatePdbSample.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.ControlFlow.Enabled = true;
        settings.Metadata.RemoveDebugInfo = true;
        settings.Metadata.EmitPrivatePdb = true;
        settings.Metadata.PrivatePdbDirectory = privatePdbDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var expectedPrivatePdb = Path.Combine(privatePdbDir, "PrivatePdbSample.pdb");
        result.PrivatePdbPath.ShouldBe(expectedPrivatePdb);
        File.Exists(expectedPrivatePdb).ShouldBeTrue();

        // No .pdb file was written into the public output directory.
        File.Exists(Path.Combine(outDir, "PrivatePdbSample.pdb")).ShouldBeFalse();
        File.Exists(Path.Combine(outDir, "PrivatePdbSample.private.pdb")).ShouldBeFalse();

        // Inspect public PE CodeView record: filename-only (zero local machine path leak) and GUID matches private PDB.
        Guid peCvGuid;
        int computeToken = 0;
        using (var peReader = new PEReader(File.OpenRead(outputDll)))
        {
            var cvEntries = peReader.ReadDebugDirectory()
                .Where(static e => e.Type == DebugDirectoryEntryType.CodeView)
                .ToList();
            cvEntries.Count.ShouldBe(1);
            var cv = peReader.ReadCodeViewDebugDirectoryData(cvEntries[0]);
            cv.Path.ShouldBe("PrivatePdbSample.pdb");
            cv.Path.ShouldNotContain(Path.DirectorySeparatorChar.ToString());
            cv.Path.ShouldNotContain(":");
            peCvGuid = cv.Guid;

            var md = peReader.GetMetadataReader();
            // DebuggableAttribute was stripped.
            md.CustomAttributes.Select(h => md.GetCustomAttribute(h))
                .Any(a =>
                {
                    if (a.Constructor.Kind != HandleKind.MemberReference) return false;
                    var mr = md.GetMemberReference((MemberReferenceHandle)a.Constructor);
                    if (mr.Parent.Kind != HandleKind.TypeReference) return false;
                    var tr = md.GetTypeReference((TypeReferenceHandle)mr.Parent);
                    return md.GetString(tr.Name) == "DebuggableAttribute";
                })
                .ShouldBeFalse();

            // Find the renamed Compute method token (takes 2 params, non-.ctor).
            foreach (var mh in md.MethodDefinitions)
            {
                var m = md.GetMethodDefinition(mh);
                if (m.GetParameters().Count == 2)
                {
                    computeToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(mh);
                    break;
                }
            }
        }

        computeToken.ShouldNotBe(0);

        // Read the private Portable PDB with System.Reflection.Metadata and verify GUID + sequence points.
        var pdbBytes = await File.ReadAllBytesAsync(expectedPrivatePdb);
        using var pdbProvider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(pdbBytes));
        var pdbReader = pdbProvider.GetMetadataReader();
        var pdbHeaderGuid = new Guid(pdbReader.DebugMetadataHeader!.Id.AsSpan(0, 16));
        pdbHeaderGuid.ShouldBe(peCvGuid);

        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDebugInformationHandle(computeToken & 0x00FFFFFF);
        var debugInfo = pdbReader.GetMethodDebugInformation(handle);
        var seqPoints = debugInfo.GetSequencePoints().Where(static sp => !sp.IsHidden).ToList();
        seqPoints.Count.ShouldBeGreaterThan(0);
        var docName = pdbReader.GetString(pdbReader.GetDocument(seqPoints[0].Document).Name);
        docName.ShouldEndWith("Calculator.cs");

        // Verify StackTraceDecoder can also enrich an IL-offset frame using the private Portable PDB.
        var decoder = new StackTraceDecoder();
        var syntheticTrace = $"   at a.b.c(Int32 x, Int32 y) token 0x{computeToken:x8} IL_{seqPoints[0].Offset:x4}";
        var decoded = decoder.Decode(syntheticTrace, result.SymbolMap, [expectedPrivatePdb]);
        decoded.Frames.Count.ShouldBe(1);
        decoded.Frames[0].SourceFile.ShouldNotBeNull();
        decoded.Frames[0].SourceFile!.ShouldEndWith("Calculator.cs");
        decoded.Frames[0].SourceLine.ShouldBe(seqPoints[0].StartLine);
        decoded.DecodedText.ShouldContain($"Calculator.cs:line {seqPoints[0].StartLine}");
    }

    [Fact]
    public async Task PrivatePortablePdb_DefaultLocationWritesPrivateSuffix_AndWarnsWhenSiblingPdbMissing()
    {
        // Case 1: EmitPrivatePdb = true, PrivatePdbDirectory = null -> writes <Name>.private.pdb
        var inputDll = Path.Combine(_dir, "DefaultLoc.dll");
        var inputPdb = Path.Combine(_dir, "DefaultLoc.pdb");
        CompileLibraryWithPortablePdb("public static class S { public static int F(int x) => x + 1; }", "S.cs", inputDll, inputPdb);

        var outDll = Path.Combine(_dir, "out-default", "DefaultLoc.dll");
        var settings = CoreServicesTestSupport.AllOff();
        settings.Metadata.EmitPrivatePdb = true;
        settings.Metadata.PrivatePdbDirectory = null;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var res1 = await service.ObfuscateAsync(inputDll, outDll, settings);
        res1.Success.ShouldBeTrue(res1.ErrorMessage);
        var expectedPrivate = Path.Combine(_dir, "out-default", "DefaultLoc.private.pdb");
        res1.PrivatePdbPath.ShouldBe(expectedPrivate);
        File.Exists(expectedPrivate).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, "out-default", "DefaultLoc.pdb")).ShouldBeFalse();

        // Case 2: No sibling .pdb next to input -> succeeds with warning.
        var noPdbInput = CoreServicesTestSupport.CompileLibrary(_dir, "NoPdbInput", "public static class N { public static int G() => 1; }");
        var noPdbOut = Path.Combine(_dir, "out-nopdb", "NoPdbInput.dll");
        var res2 = await service.ObfuscateAsync(noPdbInput, noPdbOut, settings.Clone());
        res2.Success.ShouldBeTrue(res2.ErrorMessage);
        res2.PrivatePdbPath.ShouldBeNull();
        res2.Warnings.ShouldContain(w => w.Contains("no sibling .pdb", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SettingsAndSchema_SupportEmitPrivatePdbAndDirectory()
    {
        var loaded = ObfyConfigLoader.LoadFromJson("""
            {
              "level": "Standard",
              "metadata": {
                "emitPrivatePdb": true,
                "privatePdbDirectory": "symbols/private"
              }
            }
            """);

        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Metadata.EmitPrivatePdb.ShouldBeTrue();
        loaded.Settings.Metadata.PrivatePdbDirectory.ShouldBe("symbols/private");
        ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue();

        var cloned = loaded.Settings.Clone();
        cloned.Metadata.EmitPrivatePdb.ShouldBeTrue();
        cloned.Metadata.PrivatePdbDirectory.ShouldBe("symbols/private");
    }

    private static void CompileLibraryWithPortablePdb(string source, string fileName, string dllPath, string pdbPath)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: fileName, encoding: Encoding.UTF8);
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))
        };
        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(dllPath),
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var dllStream = File.Create(dllPath);
        using var pdbStream = File.Create(pdbPath);
        var emit = compilation.Emit(
            dllStream,
            pdbStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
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
