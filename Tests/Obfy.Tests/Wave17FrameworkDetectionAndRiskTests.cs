using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Unit and end-to-end tests for COMP-03: automatic rename-only framework exclusions
/// (EF Core, ASP.NET Core, SignalR, Serialization/RPC, MediatR, AutoMapper, Orleans,
/// LINQ expression trees, Avalonia UI) and the pre-flight <see cref="ReflectionRiskAnalyzer"/>.
/// </summary>
public sealed class Wave17FrameworkDetectionAndRiskTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-w17-comp03-" + Guid.NewGuid().ToString("N"));

    public Wave17FrameworkDetectionAndRiskTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task FrameworkAutoExclusion_PreservesEfCoreAspNetSignalRSerializationMediatRAutoMapperAvalonia_RenameOnly()
    {
        // Build a synthetic C# assembly using stub framework types matching the exact full names
        // of EF Core, ASP.NET Core, SignalR, MessagePack, Protobuf, MediatR, AutoMapper, Orleans,
        // and Avalonia UI so Roslyn emits genuine metadata and IL without needing external NuGet packages.
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.ComponentModel.DataAnnotations;
            using System.ComponentModel.DataAnnotations.Schema;
            using System.Linq.Expressions;

            namespace Microsoft.EntityFrameworkCore
            {
                public class DbContext { }
                public class DbSet<T> { }
                public interface IEntityTypeConfiguration<T> { }
            }
            namespace Microsoft.EntityFrameworkCore.Migrations
            {
                public abstract class Migration { protected virtual void Up() { } }
            }
            namespace Microsoft.AspNetCore.Mvc
            {
                public class ControllerBase { }
                public sealed class ApiControllerAttribute : Attribute { }
                public sealed class HttpGetAttribute : Attribute { }
                public sealed class FromBodyAttribute : Attribute { }
            }
            namespace Microsoft.AspNetCore.SignalR
            {
                public class Hub<TClient> { }
            }
            namespace MessagePack
            {
                public sealed class MessagePackObjectAttribute : Attribute { }
                public sealed class KeyAttribute : Attribute { public KeyAttribute(int i) { } }
            }
            namespace MediatR
            {
                public interface IRequestHandler<TReq, TRes> { TRes Handle(TReq req); }
            }
            namespace AutoMapper
            {
                public class Profile { protected void CreateMap<TSrc, TDst>() { } }
            }
            namespace Avalonia
            {
                public class AvaloniaObject { }
                public class StyledProperty<T> { }
                public static class AvaloniaProperty
                {
                    public static StyledProperty<T> Register<TOwner, T>(string name) => new();
                }
            }

            namespace EnterpriseApp
            {
                // 1. EF Core DbContext + Entity + Navigation + Migration
                public sealed class Customer
                {
                    public int CustomerId { get; set; }
                    public string DisplayName { get; set; } = "";
                }

                public sealed class Order
                {
                    public int OrderId { get; set; }
                    public decimal TotalAmount { get; set; }
                    public Customer? Buyer { get; set; }
                }

                public sealed class AppDbContext : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<Order>? Orders { get; set; }
                }

                public sealed class InitialCreate : Microsoft.EntityFrameworkCore.Migrations.Migration
                {
                    protected override void Up() { }
                }

                // 2. ASP.NET Core Controller + DTO
                public sealed class CreateOrderRequest
                {
                    public string Sku { get; set; } = "";
                }

                [Microsoft.AspNetCore.Mvc.ApiController]
                public sealed class OrdersController : Microsoft.AspNetCore.Mvc.ControllerBase
                {
                    [Microsoft.AspNetCore.Mvc.HttpGet]
                    public string GetOrder([Microsoft.AspNetCore.Mvc.FromBody] CreateOrderRequest req)
                    {
                        var secret = "SENSITIVE_CONTROLLER_LITERAL";
                        return req.Sku + secret;
                    }
                }

                // 3. SignalR Hub + Client interface
                public interface IOrderClient
                {
                    void OrderUpdated(int id);
                }

                public sealed class OrdersHub : Microsoft.AspNetCore.SignalR.Hub<IOrderClient>
                {
                    public void SubscribeOrder(int id) { }
                }

                // 4. MessagePack contract
                [MessagePack.MessagePackObject]
                public sealed class CacheEnvelope
                {
                    [MessagePack.Key(0)]
                    public string PayloadKey { get; set; } = "";
                }

                // 5. MediatR handler
                public sealed class PlaceOrderHandler : MediatR.IRequestHandler<string, int>
                {
                    public int Handle(string req) => req.Length;
                }

                // 6. AutoMapper Profile
                public sealed class SourceModel { public string Code { get; set; } = ""; }
                public sealed class DestModel { public string Code { get; set; } = ""; }

                public sealed class MappingProfile : AutoMapper.Profile
                {
                    public MappingProfile() => CreateMap<SourceModel, DestModel>();
                }

                // 7. LINQ Expression Tree property binding
                public sealed class InvoiceRecord
                {
                    public decimal GrandTotal { get; set; }
                    public string InternalScratch { get; set; } = "";
                }

                public static class ExpressionQuery
                {
                    public static Expression<Func<InvoiceRecord, decimal>> Selector() => x => x.GrandTotal;
                }

                // 8. Avalonia control with StyledProperty
                public sealed class StatusBadge : Avalonia.AvaloniaObject
                {
                    public static readonly Avalonia.StyledProperty<string> CaptionProperty =
                        Avalonia.AvaloniaProperty.Register<StatusBadge, string>("Caption");

                    public string Caption { get; set; } = "";
                    public void InitializeComponent() { }
                }

                // 9. Plain non-framework internal service — MUST still be renamed!
                internal sealed class PlainInternalHelper
                {
                    public int ComputeSecretHash(int x) => x * 31 + 7;
                }
            }
            """;

        var dllPath = CompileAssembly(source, "EnterpriseApp.dll", outputKind: OutputKind.DynamicallyLinkedLibrary);

        // Also inject a synthetic !AvaloniaResources embedded resource pointing at Views/StatusBadge.axaml
        var withResPath = Path.Combine(_dir, "EnterpriseApp.WithRes.dll");
        using (var mod = ModuleDefMD.Load(dllPath))
        {
            var payload = Encoding.UTF8.GetBytes("header\0/EnterpriseApp/StatusBadge.axaml\0footer");
            mod.Resources.Add(new EmbeddedResource("!AvaloniaResources", payload, ManifestResourceAttributes.Public));
            mod.Write(withResPath);
        }

        // Obfuscate with AutoDetectFrameworks=true (default) + StringEncryption=true + PreservePublicApi=false
        var outPath = Path.Combine(_dir, "EnterpriseApp.obf.dll");
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                AutoDetectFrameworks = true
            },
            Exclusions =
            {
                Namespaces = ["Microsoft.*", "MessagePack", "MediatR", "AutoMapper", "Avalonia"]
            }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(withResPath, outPath, settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.DetectedFrameworks.ShouldNotBeEmpty();
        var detectedNames = result.DetectedFrameworks.Select(static f => f.Framework).ToHashSet(StringComparer.Ordinal);
        detectedNames.ShouldContain("Entity Framework Core");
        detectedNames.ShouldContain("ASP.NET Core");
        detectedNames.ShouldContain("SignalR");
        detectedNames.ShouldContain("Serialization & RPC");
        detectedNames.ShouldContain("MediatR");
        detectedNames.ShouldContain("AutoMapper");
        detectedNames.ShouldContain("LINQ Expression Trees");
        detectedNames.ShouldContain("Avalonia UI");

        using var obf = ModuleDefMD.Load(outPath);

        // EF Core: DbContext, DbSet, Entity, Navigation entity, Migration preserved
        obf.Find("EnterpriseApp.AppDbContext", false).ShouldNotBeNull()
            .Properties.Any(p => p.Name == "Orders").ShouldBeTrue();
        obf.Find("EnterpriseApp.Order", false).ShouldNotBeNull()
            .Properties.Any(p => p.Name == "TotalAmount").ShouldBeTrue();
        obf.Find("EnterpriseApp.Customer", false).ShouldNotBeNull()
            .Properties.Any(p => p.Name == "DisplayName").ShouldBeTrue();
        obf.Find("EnterpriseApp.InitialCreate", false).ShouldNotBeNull();

        // ASP.NET Core: Controller, action method, and DTO property preserved — AND controller string encrypted!
        var controller = obf.Find("EnterpriseApp.OrdersController", false).ShouldNotBeNull();
        var getOrder = controller.FindMethod("GetOrder").ShouldNotBeNull();
        getOrder.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "SENSITIVE_CONTROLLER_LITERAL"))
            .ShouldBeFalse("rename-only framework preservation must still allow string encryption inside method bodies");
        obf.Types.SelectMany(t => t.Properties).Any(p => p.Name == "Sku").ShouldBeTrue();

        // SignalR: Hub, hub method, client interface preserved
        var hub = obf.Find("EnterpriseApp.OrdersHub", false).ShouldNotBeNull();
        hub.FindMethod("SubscribeOrder").ShouldNotBeNull();
        obf.Find("EnterpriseApp.IOrderClient", false).ShouldNotBeNull()
            .FindMethod("OrderUpdated").ShouldNotBeNull();

        // MessagePack, MediatR, AutoMapper preserved
        obf.Find("EnterpriseApp.CacheEnvelope", false).ShouldNotBeNull()
            .Properties.Any(p => p.Name == "PayloadKey").ShouldBeTrue();
        obf.Find("EnterpriseApp.PlaceOrderHandler", false).ShouldNotBeNull();
        obf.Types.SelectMany(t => t.Properties).Count(p => p.Name == "Code").ShouldBe(2);

        // LINQ Expression Tree: InvoiceRecord.GrandTotal preserved while sibling unreferenced property is renamed!
        obf.Types.SelectMany(t => t.Properties).Any(p => p.Name == "GrandTotal").ShouldBeTrue();
        obf.Types.SelectMany(t => t.Properties).Any(p => p.Name == "InternalScratch").ShouldBeFalse();

        // Avalonia UI: control, StyledProperty field, CLR property, InitializeComponent preserved
        var badge = obf.Find("EnterpriseApp.StatusBadge", false).ShouldNotBeNull();
        badge.FindField("CaptionProperty").ShouldNotBeNull();
        badge.Properties.Any(p => p.Name == "Caption").ShouldBeTrue();
        badge.FindMethod("InitializeComponent").ShouldNotBeNull();

        // Plain non-framework helper MUST still be renamed!
        obf.Find("EnterpriseApp.PlainInternalHelper", false).ShouldBeNull();
        obf.Types.SelectMany(t => t.Methods).Any(m => m.Name == "ComputeSecretHash").ShouldBeFalse();

        // Verify AutoDetectFrameworks=false disables auto-preservation
        var outDisabledPath = Path.Combine(_dir, "EnterpriseApp.noauto.dll");
        var disabledSettings = settings.Clone();
        disabledSettings.SymbolRenaming.AutoDetectFrameworks = false;
        var disabledResult = await service.ObfuscateAsync(withResPath, outDisabledPath, disabledSettings);
        disabledResult.Success.ShouldBeTrue(disabledResult.ErrorMessage);
        disabledResult.DetectedFrameworks.ShouldBeEmpty();
        using var noAuto = ModuleDefMD.Load(outDisabledPath);
        noAuto.Find("EnterpriseApp.AppDbContext", false).ShouldBeNull();
        noAuto.Find("EnterpriseApp.OrdersController", false).ShouldBeNull();
    }

    [Fact]
    public async Task ReflectionRiskAnalyzer_DetectsAllSixRiskCategories_AndRespectsExclusions()
    {
        const string source = """
            using System;
            using System.ComponentModel;
            using System.Text.Json;

            namespace RiskDemo
            {
                public enum OrderState { Draft, Paid }

                public sealed class DynamicTarget
                {
                    public int Value { get; set; }
                }

                public sealed class ReflectedService
                {
                    public string SecretAction() => "ok";
                }

                public sealed class DynamicBox
                {
                    public int DynamicCompute() => 42;
                }

                public sealed class PlainDto
                {
                    public string Title { get; set; } = "";
                }

                public sealed class NamedType { }

                public sealed class StatusNotifier : INotifyPropertyChanged
                {
                    public event PropertyChangedEventHandler? PropertyChanged;
                    public string StatusText { get; set; } = "";
                    public void Touch() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("StatusText"));
                }

                public static class RiskyCaller
                {
                    public static object? Run(object obj, string json, string state)
                    {
                        var t = Type.GetType("RiskDemo.DynamicTarget");
                        var m = typeof(ReflectedService).GetMethod("SecretAction");
                        dynamic d = obj;
                        var r = d.DynamicCompute();
                        var dto = JsonSerializer.Deserialize<PlainDto>(json);
                        var name = typeof(NamedType).FullName;
                        var parsed = Enum.Parse<OrderState>(state);
                        return (t, m, r, dto, name, parsed);
                    }
                }
            }
            """;

        var dllPath = CompileAssembly(source, "RiskDemo.dll", OutputKind.DynamicallyLinkedLibrary, includeDynamic: true);

        var analyzer = new ReflectionRiskAnalyzer();
        var defaultSettings = ObfySettings.ForLevel(ObfuscationLevel.Standard);

        var analysis = await analyzer.AnalyzeFileAsync(dllPath, defaultSettings);
        analysis.TotalTypes.ShouldBeGreaterThanOrEqualTo(7);
        analysis.TotalMethods.ShouldBeGreaterThan(0);

        var categories = analysis.Risks.Select(static r => r.Category).ToHashSet(StringComparer.Ordinal);
        categories.ShouldContain("DynamicTypeLookup");
        categories.ShouldContain("ReflectionMemberLookup");
        categories.ShouldContain("DynamicDispatch");
        categories.ShouldContain("SerializationByName");
        categories.ShouldContain("TypeNameAccess");
        categories.ShouldContain("EnumStringParsing");
        categories.ShouldContain("PropertyChangedLiteral");

        var typeLookup = analysis.Risks.First(static r => r.Category == "DynamicTypeLookup");
        typeLookup.Severity.ShouldBe(ReflectionRiskSeverity.High);
        typeLookup.SuggestedExclusionKind.ShouldBe("type");
        typeLookup.SuggestedExclusionPattern.ShouldBe("RiskDemo.DynamicTarget");

        var memberLookup = analysis.Risks.First(static r => r.Category == "ReflectionMemberLookup");
        memberLookup.Severity.ShouldBe(ReflectionRiskSeverity.High);
        memberLookup.SuggestedExclusionKind.ShouldBe("type");
        memberLookup.SuggestedExclusionPattern.ShouldBe("RiskDemo.ReflectedService");

        var serializer = analysis.Risks.First(static r => r.Category == "SerializationByName");
        serializer.Severity.ShouldBe(ReflectionRiskSeverity.Medium);
        serializer.SuggestedExclusionPattern.ShouldBe("RiskDemo.PlainDto");

        // Adding the suggested exclusions clears those findings immediately!
        var withExclusions = defaultSettings.Clone();
        withExclusions.Exclusions.Types.AddRange([
            "RiskDemo.DynamicTarget",
            "RiskDemo.ReflectedService",
            "RiskDemo.DynamicBox",
            "RiskDemo.PlainDto",
            "RiskDemo.NamedType",
            "RiskDemo.OrderState",
            "RiskDemo.StatusNotifier"
        ]);

        var reanalyzed = await analyzer.AnalyzeFileAsync(dllPath, withExclusions);
        reanalyzed.Risks.ShouldBeEmpty();
    }

    [Fact]
    public async Task Reports_IncludeDetectedFrameworksAndReflectionRisks_InJsonAndHtml()
    {
        var result = ObfuscationResult.Successful(
            new ObfuscationStatistics { TypesRenamed = 4 },
            inputPath: Path.Combine(_dir, "Demo.dll"),
            outputPath: Path.Combine(_dir, "Demo.obf.dll"),
            detectedFrameworks:
            [
                new DetectedFrameworkSummary("Entity Framework Core", 2, 5, ["DbContext subclass", "EF Core entity property"])
            ],
            reflectionRisks:
            [
                new ReflectionRiskFinding(
                    ReflectionRiskSeverity.High,
                    "DynamicTypeLookup",
                    "Demo.Loader.Load",
                    "Type.GetType",
                    "Demo.Plugin",
                    "Looks up Demo.Plugin by name.",
                    "type",
                    "Demo.Plugin")
            ]);

        var htmlGen = new HtmlReportGenerator(NullLogger<HtmlReportGenerator>.Instance);
        var jsonGen = new JsonReportGenerator(NullLogger<JsonReportGenerator>.Instance);
        var reportService = new ReportService(NullLogger<ReportService>.Instance, htmlGen, jsonGen);

        var report = reportService.BuildCombinedReport([result], ObfySettings.ForLevel(ObfuscationLevel.Standard));
        report.DetectedFrameworks.Count.ShouldBe(1);
        report.ReflectionRisks.Count.ShouldBe(1);

        var html = await htmlGen.GenerateToStringAsync(report);
        html.ShouldContain("Auto-Detected Frameworks");
        html.ShouldContain("Entity Framework Core");
        html.ShouldContain("Pre-Flight Reflection");
        html.ShouldContain("Demo.Plugin");

        var json = await jsonGen.GenerateToStringAsync(report);
        json.ShouldContain("Entity Framework Core");
        json.ShouldContain("DynamicTypeLookup");
        json.ShouldContain("Demo.Plugin");
    }

    private string CompileAssembly(string source, string fileName, OutputKind outputKind, bool includeDynamic = false)
    {
        var outPath = Path.Combine(_dir, fileName);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.ComponentModel.INotifyPropertyChanged).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.ComponentModel.DataAnnotations.KeyAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.JsonSerializer).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location)
        };

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (var extra in new[] { "System.Runtime.dll", "System.Collections.dll", "System.ObjectModel.dll", "netstandard.dll", "Microsoft.CSharp.dll" })
        {
            var candidate = Path.Combine(runtimeDir, extra);
            if (File.Exists(candidate) && (includeDynamic || extra != "Microsoft.CSharp.dll"))
                refs.Add(MetadataReference.CreateFromFile(candidate));
        }

        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(fileName),
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(outputKind, optimizationLevel: OptimizationLevel.Release));

        var emit = compilation.Emit(outPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return outPath;
    }
}
