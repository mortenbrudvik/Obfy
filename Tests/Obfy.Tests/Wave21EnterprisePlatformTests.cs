using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Obfy.Core.Utilities;
using Obfy.Diagnostics;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 21: Enterprise Platform &amp; Zero-Config Safety tests covering:
/// - BEST-03: Dapper, Godot C#, Refit, MassTransit, FluentValidation auto-detection &amp; ExclusionLockfileGenerator
/// - BEST-04: Obfy.Diagnostics encrypted symbol-map vaults (OBFYMAP1) &amp; Sentry/AppInsights/Datadog/OpenTelemetry bridges
/// - BEST-05: SARIF 2.1.0 &amp; CycloneDX 1.5 SBOM compliance report generators
/// - BEST-08: Mobile RASP (Android/iOS root/jailbreak/Frida checks) &amp; ReadyToRun (R2R) PE detection/stripping
/// </summary>
public sealed class Wave21EnterprisePlatformTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-wave21-{Guid.NewGuid():N}");

    public Wave21EnterprisePlatformTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task FrameworkAutoExclusion_DetectsDapperGodotRefitMassTransitAndFluentValidation_AndGeneratesLockfile()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            namespace Dapper { public static class SqlMapper { public static IEnumerable<T> Query<T>(object conn, string sql) => Array.Empty<T>(); } }
            namespace Godot { public class Node {} [AttributeUsage(AttributeTargets.All)] public sealed class ExportAttribute : Attribute {} }
            namespace Refit { [AttributeUsage(AttributeTargets.Method)] public sealed class GetAttribute : Attribute { public GetAttribute(string p) {} } }
            namespace MassTransit { public interface IConsumer<T> {} }
            namespace FluentValidation { public abstract class AbstractValidator<T> {} }

            namespace SampleEnterpriseApp
            {
                public sealed class InvoiceRow { public int InvoiceId { get; set; } public string Code { get; set; } = ""; }
                public sealed class InvoiceRepository
                {
                    public IEnumerable<InvoiceRow> Load(object conn) => Dapper.SqlMapper.Query<InvoiceRow>(conn, "SELECT * FROM Invoices");
                }

                public sealed class PlayerController : Godot.Node
                {
                    [Godot.Export] public float MoveSpeed = 5f;
                    public void _Ready() {}
                    public void _Process(double delta) {}
                }

                public sealed class WeatherDto { public int TempC { get; set; } }
                public interface IWeatherApi
                {
                    [Refit.Get("/weather")] Task<WeatherDto> GetWeatherAsync();
                }

                public sealed class OrderPlacedEvent { public string OrderId { get; set; } = ""; }
                public sealed class OrderPlacedConsumer : MassTransit.IConsumer<OrderPlacedEvent> {}

                public sealed class SignupRequest { public string Email { get; set; } = ""; }
                public sealed class SignupValidator : FluentValidation.AbstractValidator<SignupRequest> {}
            }
            """;

        var dll = Compile(source, "EnterpriseFrameworks.dll");

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(dll)))
        {
            var plan = FrameworkAutoExclusionAnalyzer.Analyze([mod]);
            var names = plan.Summaries.Select(s => s.Framework).ToHashSet(StringComparer.Ordinal);
            names.ShouldContain("Dapper");
            names.ShouldContain("Godot C#");
            names.ShouldContain("Refit");
            names.ShouldContain("MassTransit");
            names.ShouldContain("FluentValidation");

            plan.PreservedTypes.Select(t => t.FullName).ShouldContain("SampleEnterpriseApp.InvoiceRow");
            plan.PreservedTypes.Select(t => t.FullName).ShouldContain("SampleEnterpriseApp.PlayerController");
            plan.PreservedTypes.Select(t => t.FullName).ShouldContain("SampleEnterpriseApp.IWeatherApi");
            plan.PreservedTypes.Select(t => t.FullName).ShouldContain("SampleEnterpriseApp.WeatherDto");
            plan.PreservedTypes.Select(t => t.FullName).ShouldContain("SampleEnterpriseApp.OrderPlacedEvent");
            plan.PreservedTypes.Select(t => t.FullName).ShouldContain("SampleEnterpriseApp.SignupRequest");
        }

        // Generate lockfile + merge into obfy.json
        var generator = new ExclusionLockfileGenerator(new ReflectionRiskAnalyzer());
        var settings = new ObfySettings { Level = ObfuscationLevel.Standard };
        settings.ApplyLevel();

        var lockfile = await generator.GenerateAsync([dll], settings, ["SampleEnterpriseApp.InvoiceRepository"]);
        lockfile.ExcludedTypes.ShouldContain("SampleEnterpriseApp.InvoiceRow");
        lockfile.ExcludedTypes.ShouldContain("SampleEnterpriseApp.InvoiceRepository");
        lockfile.DetectedFrameworks.Count.ShouldBeGreaterThanOrEqualTo(5);

        var configPath = Path.Combine(_tempDir, "obfy.json");
        await File.WriteAllTextAsync(configPath, """{ "level": "Standard" }""");
        var addedFirst = await ExclusionLockfileGenerator.MergeIntoConfigAsync(configPath, lockfile);
        addedFirst.ShouldBeGreaterThan(0);

        // Idempotent second merge adds 0 duplicates
        var addedSecond = await ExclusionLockfileGenerator.MergeIntoConfigAsync(configPath, lockfile);
        addedSecond.ShouldBe(0);
    }

    [Fact]
    public void Diagnostics_VaultAndAllFourTelemetryBridges_DeobfuscateFramesCleanly()
    {
        const string rawJsonMap = """
            {
              "version": "2.2.0",
              "mappings": {
                "Type:Acme.Billing.PaymentProcessor": "a.b",
                "Method:Acme.Billing.PaymentProcessor.ChargeCard(System.Int32)": "c",
                "Type:Acme.Billing.PaymentDeclinedException": "a.e"
              }
            }
            """;

        // 1. Encrypt & decrypt OBFYMAP1 AES-256-GCM vault
        var vault = ObfySymbolMapVault.EncryptVault(rawJsonMap, "s3cr3t-ci-passphrase");
        vault.ShouldStartWith("OBFYMAP1.");
        Should.Throw<CryptographicException>(() => ObfySymbolMapVault.DecryptVault(vault, "wrong-pass"));

        var loaded = ObfySymbolMapVault.LoadText(vault, "s3cr3t-ci-passphrase");
        loaded.MapVersion.ShouldBe("2.2.0");

        var deobf = new ObfyCrashDeobfuscator(loaded);
        const string obfTrace =
            "a.e: Card declined\n" +
            "   at a.b.c(Int32 amount)\n" +
            "   at System.Threading.Tasks.Task.Execute()";

        // 2. Sentry bridge (stack trace + JSON event)
        var sentry = new ObfySentryBridge(deobf);
        var sentryTrace = sentry.DeobfuscateStackTrace(obfTrace);
        sentryTrace.FramesDecoded.ShouldBe(1);
        sentryTrace.DecodedStackTrace.ShouldContain("Acme.Billing.PaymentDeclinedException: Card declined");
        sentryTrace.DecodedStackTrace.ShouldContain("at Acme.Billing.PaymentProcessor.ChargeCard(Int32 amount)");

        const string sentryEvent = """{"exception":{"values":[{"type":"a.e","stacktrace":{"frames":[{"module":"a.b","function":"a.b.c"}]}}]}}""";
        var decodedSentryJson = sentry.ProcessEventJson(sentryEvent);
        decodedSentryJson.ShouldContain("Acme.Billing.PaymentDeclinedException");
        decodedSentryJson.ShouldContain("Acme.Billing.PaymentProcessor.ChargeCard");

        // 3. Datadog bridge
        var datadog = new ObfyDatadogBridge(deobf);
        var ddAttrs = new Dictionary<string, object?>();
        datadog.EnrichErrorAttributes(obfTrace, "a.e", ddAttrs);
        ddAttrs["error.type"].ShouldBe("Acme.Billing.PaymentDeclinedException");
        ((string)ddAttrs["error.stack"]!).ShouldContain("Acme.Billing.PaymentProcessor.ChargeCard");
        ddAttrs["obfy.deobfuscated"].ShouldBe(true);

        // 4. App Insights & OpenTelemetry bridges
        var appInsights = new ObfyAppInsightsBridge(deobf);
        var aiProps = new Dictionary<string, string>();
        var ex = new InvalidOperationException("boom");
        appInsights.EnrichTelemetryProperties(ex, aiProps);
        aiProps.ShouldContainKey("obfy.deobfuscated.stack");
        aiProps["obfy.symbol_map.version"].ShouldBe("2.2.0");

        var otel = new ObfyOpenTelemetryBridge(deobf);
        var otelTags = new Dictionary<string, object?>();
        otel.EnrichSpan(ex, (k, v) => otelTags[k] = v);
        otelTags["exception.message"].ShouldBe("boom");
        otelTags["obfy.symbol_map.version"].ShouldBe("2.2.0");
    }

    [Fact]
    public async Task ComplianceReports_GenerateValidSarif210AndCycloneDx15Sbom()
    {
        var sampleDll = Compile("namespace SampleSbom { public class A { public int X() => 1; } }", "SampleSbom.dll");

        var report = new ObfuscationReport
        {
            Metadata = new ReportMetadata
            {
                ObfyVersion = "2.2.0",
                GeneratedAt = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc),
                Level = ObfuscationLevel.Aggressive,
                TotalElapsedTime = TimeSpan.FromMilliseconds(240)
            },
            FileInfo = new FileInfoSection
            {
                InputPath = sampleDll,
                OutputPath = sampleDll,
                InputSizeBytes = new FileInfo(sampleDll).Length,
                OutputSizeBytes = new FileInfo(sampleDll).Length
            },
            Statistics = new ObfuscationStatistics
            {
                TypesRenamed = 4,
                MethodsRenamed = 12,
                StringsEncrypted = 9,
                ConstantsEncrypted = 6,
                MethodsControlFlowObfuscated = 8,
                ProtectionsApplied = 15
            },
            DetectedFrameworks = [new DetectedFrameworkSummary("Dapper", 2, 6, ["Dapper Query<T> result DTO"])],
            ReflectionRisks =
            [
                new ReflectionRiskFinding(
                    ReflectionRiskSeverity.Medium,
                    "Reflection",
                    "SampleSbom.A::X()",
                    "Type.GetType",
                    "SampleSbom.A",
                    "Dynamic Type.GetType call detected",
                    "type",
                    "SampleSbom.A")
            ]
        };

        var sarifPath = Path.Combine(_tempDir, "audit.sarif");
        var sbomPath = Path.Combine(_tempDir, "output.cdx.json");

        var sarifGen = new SarifReportGenerator(NullLogger<SarifReportGenerator>.Instance);
        var sbomGen = new CycloneDxSbomGenerator(NullLogger<CycloneDxSbomGenerator>.Instance);
        var reportService = new ReportService(NullLogger<ReportService>.Instance, [sarifGen, sbomGen]);

        await reportService.GenerateReportAsync(report, sarifPath, ReportFormat.Sarif);
        await reportService.GenerateReportAsync(report, sbomPath, ReportFormat.CycloneDxSbom);

        using var sarifDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath));
        sarifDoc.RootElement.GetProperty("version").GetString().ShouldBe("2.1.0");
        var run0 = sarifDoc.RootElement.GetProperty("runs")[0];
        run0.GetProperty("tool").GetProperty("driver").GetProperty("name").GetString().ShouldBe("Obfy");
        run0.GetProperty("results").GetArrayLength().ShouldBeGreaterThanOrEqualTo(2);

        using var sbomDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sbomPath));
        sbomDoc.RootElement.GetProperty("bomFormat").GetString().ShouldBe("CycloneDX");
        sbomDoc.RootElement.GetProperty("specVersion").GetString().ShouldBe("1.5");
        var comp = sbomDoc.RootElement.GetProperty("metadata").GetProperty("component");
        comp.GetProperty("hashes")[0].GetProperty("alg").GetString().ShouldBe("SHA-256");
        comp.GetProperty("hashes")[0].GetProperty("content").GetString()!.Length.ShouldBe(64);
    }

    [Fact]
    public async Task MobileRasp_InjectsInlineEncryptedRootAndFridaChecks_AndRunsCleanly()
    {
        const string source = """
            namespace MobileRaspFixture;
            public static class AppLogic
            {
                public static int Compute(int x)
                {
                    int acc = x * 7;
                    for (int i = 0; i < 4; i++) acc ^= (i + 13);
                    return acc;
                }
            }
            """;

        var inputDll = Compile(source, "MobileRaspFixture.dll");
        var outputDll = Path.Combine(_tempDir, "MobileRaspFixture.obf.dll");

        var settings = new ObfySettings { Level = ObfuscationLevel.Custom };
        settings.SymbolRenaming.Enabled = false;
        settings.StringEncryption.Enabled = false;
        settings.ControlFlow.Enabled = false;
        settings.Protection.AntiDebug = true;
        settings.Protection.Rasp.EnableMobileRasp = true;

        using var container = BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var res = await service.ObfuscateAsync(inputDll, outputDll, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        // Verify IsMobileCompromised was emitted and indicator strings are NOT plaintext in #US!
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(outputDll)))
        {
            var adType = mod.Find("Obfy.Runtime.<AntiDebug>", false);
            adType.ShouldNotBeNull();
            adType.FindMethod("IsMobileCompromised").ShouldNotBeNull();

            var allLdstr = mod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode.Code == Code.Ldstr && i.Operand is string)
                .Select(i => (string)i.Operand)
                .ToList();
            allLdstr.ShouldNotContain(s => s.Contains("frida", StringComparison.OrdinalIgnoreCase));
            allLdstr.ShouldNotContain(s => s.Contains("Cydia", StringComparison.OrdinalIgnoreCase));
            allLdstr.ShouldNotContain(s => s.Contains("/sbin/su", StringComparison.OrdinalIgnoreCase));
        }

        // Executes cleanly on desktop hosts without throwing when not attached to a debugger
        if (!System.Diagnostics.Debugger.IsAttached)
        {
            var alc = new AssemblyLoadContext("w21-mobile-rasp", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outputDll);
                var compute = asm.GetType("MobileRaspFixture.AppLogic")!.GetMethod("Compute")!;
                var val = (int)compute.Invoke(null, [10])!;
                val.ShouldBe(70 ^ 13 ^ 14 ^ 15 ^ 16);
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public void ReadyToRunInspector_DetectsAndStripsSyntheticRtrHeader()
    {
        // Build a minimal valid PE32+ image with COR20 header pointing at a synthetic "RTR\0" ReadyToRun header.
        var pe = new byte[0x400];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), 0x80); // e_lfanew = 0x80
        pe[0x80] = (byte)'P'; pe[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x86, 2), 1);    // NumberOfSections = 1
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x94, 2), 0xF0); // SizeOfOptionalHeader = 240 (PE32+)
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x98, 2), 0x020B); // PE32+ magic

        // DataDirectory[14] (COM descriptor) at 0x98 + 112 + 14*8 = 0x178
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x178, 4), 0x2000); // COR20 RVA
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x17C, 4), 72);     // COR20 Size

        // Section[0] at 0x98 + 0xF0 = 0x188: VA = 0x2000, RawPtr = 0x200, Size = 0x200
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x188 + 8, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x188 + 12, 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x188 + 16, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x188 + 20, 4), 0x200);

        // COR20 header at file offset 0x200; ManagedNativeHeader at +64 = 0x240 -> RVA 0x2080
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x240, 4), 0x2080);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x244, 4), 16);

        // "RTR\0" signature at file offset 0x280
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x280, 4), ReadyToRunInspector.ReadyToRunMagic);

        ReadyToRunInspector.IsReadyToRun(pe).ShouldBeTrue();
        ReadyToRunInspector.StripReadyToRunHeader(pe).ShouldBeTrue();
        ReadyToRunInspector.IsReadyToRun(pe).ShouldBeFalse();
        ReadyToRunInspector.StripReadyToRunHeader(pe).ShouldBeFalse();
    }

    private string Compile(string source, string fileName)
    {
        var outputPath = Path.Combine(_tempDir, fileName);
        var refs = new List<MetadataReference>();
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        foreach (var p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(p))
                refs.Add(MetadataReference.CreateFromFile(p));
        }

        var comp = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(fileName),
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Release));

        var emit = comp.Emit(outputPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));
        return outputPath;
    }

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance<ILoggerFactory>(NullLoggerFactory.Instance).SingleInstance();
        builder.RegisterGeneric(typeof(Logger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }
}
