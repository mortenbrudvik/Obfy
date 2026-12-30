using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Result of automatic framework detection across one or more modules.
/// All preservations are rename-only: method bodies remain eligible for string/constant encryption,
/// control-flow obfuscation, virtualization, and method encryption.
/// </summary>
public sealed class FrameworkPreservationPlan
{
    public static readonly FrameworkPreservationPlan Empty = new(
        new HashSet<TypeDef>(),
        new HashSet<MethodDef>(),
        new HashSet<PropertyDef>(),
        new HashSet<FieldDef>(),
        new HashSet<EventDef>(),
        []);

    private readonly HashSet<TypeDef> _fwPreservedTypes;
    private readonly HashSet<MethodDef> _fwPreservedMethods;
    private readonly HashSet<PropertyDef> _fwPreservedProperties;
    private readonly HashSet<FieldDef> _fwPreservedFields;
    private readonly HashSet<EventDef> _fwPreservedEvents;

    internal FrameworkPreservationPlan(
        HashSet<TypeDef> preservedTypes,
        HashSet<MethodDef> preservedMethods,
        HashSet<PropertyDef> preservedProperties,
        HashSet<FieldDef> preservedFields,
        HashSet<EventDef> preservedEvents,
        IReadOnlyList<DetectedFrameworkSummary> summaries)
    {
        _fwPreservedTypes = preservedTypes;
        _fwPreservedMethods = preservedMethods;
        _fwPreservedProperties = preservedProperties;
        _fwPreservedFields = preservedFields;
        _fwPreservedEvents = preservedEvents;
        Summaries = summaries;
    }

    public IReadOnlyList<DetectedFrameworkSummary> Summaries { get; }

    public bool IsEmpty =>
        _fwPreservedTypes.Count == 0 &&
        _fwPreservedMethods.Count == 0 &&
        _fwPreservedProperties.Count == 0 &&
        _fwPreservedFields.Count == 0 &&
        _fwPreservedEvents.Count == 0;

    public bool ShouldPreserveType(TypeDef? type) => type is not null && _fwPreservedTypes.Contains(type);

    public bool ShouldPreserveMethod(MethodDef? method) => method is not null && _fwPreservedMethods.Contains(method);

    public bool ShouldPreserveProperty(PropertyDef? property) => property is not null && _fwPreservedProperties.Contains(property);

    public bool ShouldPreserveField(FieldDef? field) => field is not null && _fwPreservedFields.Contains(field);

    public bool ShouldPreserveEvent(EventDef? evt) => evt is not null && _fwPreservedEvents.Contains(evt);

    public IReadOnlyCollection<TypeDef> PreservedTypes => _fwPreservedTypes;
}

/// <summary>
/// Inspects one or more dnlib modules for well-known .NET frameworks and reflection-bound conventions
/// (EF Core, ASP.NET Core MVC/Web API, SignalR, Serialization/RPC, MediatR, AutoMapper, Orleans,
/// LINQ expression trees, and Avalonia UI) and builds a rename-only <see cref="FrameworkPreservationPlan"/>.
/// </summary>
public static class FrameworkAutoExclusionAnalyzer
{
    private const string FwEfCore = "Entity Framework Core";
    private const string FwAspNetCore = "ASP.NET Core";
    private const string FwSignalR = "SignalR";
    private const string FwSerializationRpc = "Serialization & RPC";
    private const string FwMediatR = "MediatR";
    private const string FwAutoMapper = "AutoMapper";
    private const string FwOrleans = "Microsoft Orleans";
    private const string FwLinqExpressions = "LINQ Expression Trees";
    private const string FwAvalonia = "Avalonia UI";
    private const string FwDapper = "Dapper";
    private const string FwGodot = "Godot C#";
    private const string FwRefit = "Refit";
    private const string FwMassTransit = "MassTransit";
    private const string FwFluentValidation = "FluentValidation";

    private static readonly HashSet<string> EfCoreDbContextBases = new(StringComparer.Ordinal)
    {
        "Microsoft.EntityFrameworkCore.DbContext",
        "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext",
        "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext`1",
        "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext`3",
        "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext`8",
        "System.Data.Entity.DbContext"
    };

    private static readonly HashSet<string> EfCoreMigrationBases = new(StringComparer.Ordinal)
    {
        "Microsoft.EntityFrameworkCore.Migrations.Migration",
        "System.Data.Entity.Migrations.DbMigration"
    };

    private static readonly HashSet<string> EfCoreTypeAttributes = new(StringComparer.Ordinal)
    {
        "System.ComponentModel.DataAnnotations.Schema.TableAttribute",
        "System.ComponentModel.DataAnnotations.Schema.ComplexTypeAttribute",
        "Microsoft.EntityFrameworkCore.OwnedAttribute",
        "Microsoft.EntityFrameworkCore.KeylessAttribute",
        "Microsoft.EntityFrameworkCore.IndexAttribute",
        "Microsoft.EntityFrameworkCore.PrimaryKeyAttribute",
        "Microsoft.EntityFrameworkCore.EntityTypeConfigurationAttribute",
        "Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute",
        "Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute"
    };

    private static readonly HashSet<string> EfCoreMemberAttributes = new(StringComparer.Ordinal)
    {
        "System.ComponentModel.DataAnnotations.KeyAttribute",
        "System.ComponentModel.DataAnnotations.Schema.ColumnAttribute",
        "System.ComponentModel.DataAnnotations.Schema.ForeignKeyAttribute",
        "System.ComponentModel.DataAnnotations.Schema.InversePropertyAttribute",
        "System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute",
        "System.ComponentModel.DataAnnotations.Schema.DatabaseGeneratedAttribute",
        "Microsoft.EntityFrameworkCore.BackingFieldAttribute"
    };

    private static readonly HashSet<string> AspNetControllerBases = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.Mvc.ControllerBase",
        "Microsoft.AspNetCore.Mvc.Controller",
        "Microsoft.AspNetCore.Mvc.RazorPages.PageModel",
        "Microsoft.AspNetCore.Mvc.ViewComponent"
    };

    private static readonly HashSet<string> AspNetTypeAttributes = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.Mvc.ApiControllerAttribute",
        "Microsoft.AspNetCore.Mvc.ControllerAttribute",
        "Microsoft.AspNetCore.Mvc.RouteAttribute",
        "Microsoft.AspNetCore.Mvc.ViewComponentAttribute"
    };

    private static readonly HashSet<string> AspNetActionAttributes = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.Mvc.HttpGetAttribute",
        "Microsoft.AspNetCore.Mvc.HttpPostAttribute",
        "Microsoft.AspNetCore.Mvc.HttpPutAttribute",
        "Microsoft.AspNetCore.Mvc.HttpDeleteAttribute",
        "Microsoft.AspNetCore.Mvc.HttpPatchAttribute",
        "Microsoft.AspNetCore.Mvc.HttpHeadAttribute",
        "Microsoft.AspNetCore.Mvc.HttpOptionsAttribute",
        "Microsoft.AspNetCore.Mvc.RouteAttribute",
        "Microsoft.AspNetCore.Mvc.AcceptVerbsAttribute",
        "Microsoft.AspNetCore.Mvc.ActionNameAttribute"
    };

    private static readonly HashSet<string> AspNetParamAttributes = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.Mvc.FromBodyAttribute",
        "Microsoft.AspNetCore.Mvc.FromQueryAttribute",
        "Microsoft.AspNetCore.Mvc.FromRouteAttribute",
        "Microsoft.AspNetCore.Mvc.FromFormAttribute",
        "Microsoft.AspNetCore.Mvc.FromHeaderAttribute"
    };

    private static readonly HashSet<string> SignalRHubBases = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.SignalR.Hub",
        "Microsoft.AspNetCore.SignalR.Hub`1"
    };

    private static readonly HashSet<string> SerializationTypeAttributes = new(StringComparer.Ordinal)
    {
        "MessagePack.MessagePackObjectAttribute",
        "MessagePack.UnionAttribute",
        "MemoryPack.MemoryPackableAttribute",
        "ProtoBuf.ProtoContractAttribute",
        "System.Runtime.Serialization.DataContractAttribute",
        "System.Xml.Serialization.XmlRootAttribute",
        "System.Xml.Serialization.XmlTypeAttribute",
        "Newtonsoft.Json.JsonObjectAttribute",
        "System.Text.Json.Serialization.JsonSerializableAttribute",
        "System.Text.Json.Serialization.JsonDerivedTypeAttribute"
    };

    private static readonly HashSet<string> SerializationMemberAttributes = new(StringComparer.Ordinal)
    {
        "MessagePack.KeyAttribute",
        "MessagePack.IgnoreMemberAttribute",
        "MemoryPack.MemoryPackIncludeAttribute",
        "MemoryPack.MemoryPackOrderAttribute",
        "ProtoBuf.ProtoMemberAttribute",
        "ProtoBuf.ProtoIncludeAttribute",
        "System.Runtime.Serialization.DataMemberAttribute",
        "System.Xml.Serialization.XmlElementAttribute",
        "System.Xml.Serialization.XmlAttributeAttribute",
        "Newtonsoft.Json.JsonPropertyAttribute",
        "System.Text.Json.Serialization.JsonPropertyNameAttribute",
        "System.Text.Json.Serialization.JsonIncludeAttribute"
    };

    private static readonly HashSet<string> MediatRInterfaces = new(StringComparer.Ordinal)
    {
        "MediatR.IRequestHandler`1",
        "MediatR.IRequestHandler`2",
        "MediatR.INotificationHandler`1",
        "MediatR.IStreamRequestHandler`2",
        "MediatR.IPipelineBehavior`2"
    };

    private static readonly HashSet<string> OrleansInterfaces = new(StringComparer.Ordinal)
    {
        "Orleans.IGrain",
        "Orleans.IGrainWithGuidKey",
        "Orleans.IGrainWithIntegerKey",
        "Orleans.IGrainWithStringKey",
        "Orleans.IGrainWithGuidCompoundKey",
        "Orleans.IGrainWithIntegerCompoundKey",
        "Orleans.IAddressable"
    };

    private static readonly HashSet<string> OrleansBases = new(StringComparer.Ordinal)
    {
        "Orleans.Grain",
        "Orleans.Grain`1"
    };

    private static readonly HashSet<string> AvaloniaBases = new(StringComparer.Ordinal)
    {
        "Avalonia.AvaloniaObject",
        "Avalonia.StyledElement",
        "Avalonia.Visual",
        "Avalonia.Layout.Layoutable",
        "Avalonia.Controls.Control",
        "Avalonia.Controls.ContentControl",
        "Avalonia.Controls.UserControl",
        "Avalonia.Controls.Window",
        "Avalonia.Application"
    };

    private static readonly HashSet<string> GodotBases = new(StringComparer.Ordinal)
    {
        "Godot.GodotObject",
        "Godot.RefCounted",
        "Godot.Node",
        "Godot.Node2D",
        "Godot.Node3D",
        "Godot.Control",
        "Godot.Resource",
        "Godot.CharacterBody2D",
        "Godot.CharacterBody3D",
        "Godot.RigidBody2D",
        "Godot.RigidBody3D",
        "Godot.Area2D",
        "Godot.Area3D"
    };

    private static readonly HashSet<string> GodotTypeAttributes = new(StringComparer.Ordinal)
    {
        "Godot.GlobalClassAttribute",
        "Godot.ToolAttribute",
        "Godot.IconAttribute"
    };

    private static readonly HashSet<string> GodotLifecycleMethods = new(StringComparer.Ordinal)
    {
        "_Init", "_Ready", "_EnterTree", "_ExitTree",
        "_Process", "_PhysicsProcess", "_Input", "_UnhandledInput",
        "_UnhandledKeyInput", "_Notification", "_Draw",
        "_GetPropertyList", "_Get", "_Set", "_ValidateProperty"
    };

    private static readonly HashSet<string> RefitMethodAttributes = new(StringComparer.Ordinal)
    {
        "Refit.GetAttribute",
        "Refit.PostAttribute",
        "Refit.PutAttribute",
        "Refit.DeleteAttribute",
        "Refit.PatchAttribute",
        "Refit.HeadAttribute",
        "Refit.MultipartAttribute",
        "Refit.HeadersAttribute"
    };

    private static readonly HashSet<string> DapperMethodNames = new(StringComparer.Ordinal)
    {
        "Query", "QueryAsync", "QueryFirst", "QueryFirstAsync",
        "QueryFirstOrDefault", "QueryFirstOrDefaultAsync",
        "QuerySingle", "QuerySingleAsync", "QuerySingleOrDefault", "QuerySingleOrDefaultAsync",
        "QueryMultiple", "QueryMultipleAsync",
        "Execute", "ExecuteAsync", "ExecuteScalar", "ExecuteScalarAsync",
        "Read", "ReadAsync", "ReadFirst", "ReadFirstAsync",
        "ReadFirstOrDefault", "ReadFirstOrDefaultAsync",
        "ReadSingle", "ReadSingleAsync", "ReadSingleOrDefault", "ReadSingleOrDefaultAsync"
    };

    private static readonly HashSet<string> ExpressionMemberBuilders = new(StringComparer.Ordinal)
    {
        "Property",
        "Field",
        "PropertyOrField",
        "MakeMemberAccess",
        "Bind"
    };

    /// <summary>
    /// Analyzes <paramref name="modules"/> and returns a rename-only <see cref="FrameworkPreservationPlan"/>.
    /// </summary>
    public static FrameworkPreservationPlan Analyze(IReadOnlyList<ModuleDef> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        if (modules.Count == 0)
            return FrameworkPreservationPlan.Empty;

        var inSetTypesByFullName = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
        var allTypes = new List<TypeDef>();
        foreach (var module in modules)
        {
            foreach (var type in module.GetTypes())
            {
                if (type.IsGlobalModuleType || ObfuscatorHelpers.IsRuntimeHelper(type))
                    continue;
                allTypes.Add(type);
                inSetTypesByFullName.TryAdd(type.FullName, type);
                if (type.FullName.Contains('/'))
                    inSetTypesByFullName.TryAdd(type.FullName.Replace('/', '.'), type);
            }
        }

        var builder = new PlanBuilder(inSetTypesByFullName);

        foreach (var type in allTypes)
        {
            AnalyzeEfCore(type, builder);
            AnalyzeAspNetAndSignalR(type, builder);
            AnalyzeSerializationAndRpc(type, builder);
            AnalyzeMediatRAndOrleans(type, builder);
            AnalyzeAutoMapper(type, builder);
            AnalyzeAvaloniaType(type, builder);
            AnalyzeGodot(type, builder);
            AnalyzeRefit(type, builder);
            AnalyzeMessagingAndValidation(type, builder);
            AnalyzeDapper(type, builder);
        }

        foreach (var module in modules)
            AnalyzeAvaloniaResources(module, builder);

        AnalyzeLinqExpressionTrees(allTypes, builder);

        return builder.Build();
    }

    private static void AnalyzeGodot(TypeDef type, PlanBuilder builder)
    {
        var isGodotType = InheritsAny(type, GodotBases) || HasAnyAttribute(type, GodotTypeAttributes);
        if (isGodotType)
        {
            builder.PreserveType(FwGodot, type, "Godot Node/Resource subclass");
            foreach (var method in type.Methods)
            {
                if (GodotLifecycleMethods.Contains(method.Name.String))
                    builder.PreserveMethod(FwGodot, method, "Godot engine callback");
            }
        }

        foreach (var field in type.Fields)
        {
            if (HasGodotExportOrSignalAttribute(field))
            {
                builder.PreserveType(FwGodot, type, "Godot exported/signal member");
                builder.PreserveField(FwGodot, field, "Godot [Export]/[Signal] field");
            }
        }

        foreach (var prop in type.Properties)
        {
            if (HasGodotExportOrSignalAttribute(prop))
            {
                builder.PreserveType(FwGodot, type, "Godot exported property");
                builder.PreserveProperty(FwGodot, prop, "Godot [Export] property");
            }
        }

        foreach (var nested in type.NestedTypes)
        {
            if (HasAnyAttribute(nested, ["Godot.SignalAttribute"]))
                builder.PreserveType(FwGodot, nested, "Godot [Signal] delegate");
        }
    }

    private static bool HasGodotExportOrSignalAttribute(IHasCustomAttribute provider)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            var full = attr.TypeFullName;
            if (full.StartsWith("Godot.Export", StringComparison.Ordinal) ||
                string.Equals(full, "Godot.SignalAttribute", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeRefit(TypeDef type, PlanBuilder builder)
    {
        var hasRefit = HasAnyAttribute(type, RefitMethodAttributes) ||
                       type.Methods.Any(m => HasAnyAttribute(m, RefitMethodAttributes));
        if (!hasRefit)
            return;

        builder.PreserveType(FwRefit, type, "Refit REST client contract");
        foreach (var method in type.Methods)
        {
            builder.PreserveMethod(FwRefit, method, "Refit API method");
            if (method.MethodSig is not { } sig)
                continue;

            foreach (var dto in ExtractInSetTypes(sig.RetType, builder.InSetTypes))
            {
                builder.PreserveType(FwRefit, dto, "Refit response DTO");
                PreservePublicDataMembers(FwRefit, dto, builder, "Refit DTO member");
            }

            foreach (var paramSig in sig.Params)
            {
                foreach (var dto in ExtractInSetTypes(paramSig, builder.InSetTypes))
                {
                    builder.PreserveType(FwRefit, dto, "Refit request DTO");
                    PreservePublicDataMembers(FwRefit, dto, builder, "Refit DTO member");
                }
            }
        }
    }

    private static void AnalyzeMessagingAndValidation(TypeDef type, PlanBuilder builder)
    {
        if (TryExtractGenericInterfaceArg(type, "MassTransit.IConsumer`1", 0, builder.InSetTypes, out var messageType))
        {
            builder.PreserveType(FwMassTransit, type, "MassTransit IConsumer<T>");
            builder.PreserveType(FwMassTransit, messageType, "MassTransit message contract");
            PreservePublicDataMembers(FwMassTransit, messageType, builder, "MassTransit message property");
        }
        else if (ImplementsAny(type, ["MassTransit.IConsumer", "MassTransit.ISaga"]))
        {
            builder.PreserveType(FwMassTransit, type, "MassTransit consumer/saga");
        }

        if (TryExtractBaseGenericArg(type, "FluentValidation.AbstractValidator`1", 0, builder.InSetTypes, out var validatedModel) ||
            TryExtractGenericInterfaceArg(type, "FluentValidation.IValidator`1", 0, builder.InSetTypes, out validatedModel))
        {
            builder.PreserveType(FwFluentValidation, type, "FluentValidation validator");
            builder.PreserveType(FwFluentValidation, validatedModel, "FluentValidation target model");
            PreservePublicDataMembers(FwFluentValidation, validatedModel, builder, "FluentValidation model property");
        }
    }

    private static void AnalyzeDapper(TypeDef type, PlanBuilder builder)
    {
        foreach (var method in type.Methods)
        {
            if (!method.HasBody)
                continue;

            foreach (var instr in method.Body.Instructions)
            {
                if (instr.OpCode.Code is not (Code.Call or Code.Callvirt))
                    continue;

                IMethod? target = instr.Operand as IMethod;
                if (target is null)
                    continue;

                var declaringName = target.DeclaringType?.FullName;
                if (declaringName is null ||
                    (!declaringName.Equals("Dapper.SqlMapper", StringComparison.Ordinal) &&
                     !declaringName.StartsWith("Dapper.SqlMapper/", StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!DapperMethodNames.Contains(target.Name.String))
                    continue;

                if (target is MethodSpec { GenericInstMethodSig: { } genSig })
                {
                    foreach (var gArg in genSig.GenericArguments)
                    {
                        foreach (var dto in ExtractInSetTypes(gArg, builder.InSetTypes))
                        {
                            builder.PreserveType(FwDapper, dto, "Dapper Query<T> result DTO");
                            PreservePublicDataMembers(FwDapper, dto, builder, "Dapper mapped column property");
                        }
                    }
                }
            }
        }
    }

    private static void AnalyzeEfCore(TypeDef type, PlanBuilder builder)
    {
        if (InheritsAny(type, EfCoreDbContextBases))
        {
            builder.PreserveType(FwEfCore, type, "DbContext subclass");
            foreach (var prop in type.Properties)
            {
                if (TryExtractDbSetEntityType(prop, builder.InSetTypes, out var entityType))
                {
                    builder.PreserveProperty(FwEfCore, prop, "DbSet<T> property");
                    PreserveEntityGraph(entityType, builder, new HashSet<TypeDef>());
                }
            }
        }

        if (InheritsAny(type, EfCoreMigrationBases))
        {
            builder.PreserveType(FwEfCore, type, "EF Core migration");
            foreach (var method in type.Methods)
            {
                if (method.Name.String is "Up" or "Down" or "BuildTargetModel")
                    builder.PreserveMethod(FwEfCore, method, "EF Core migration method");
            }
        }

        if (HasAnyAttribute(type, EfCoreTypeAttributes))
        {
            builder.PreserveType(FwEfCore, type, "EF Core schema attribute");
            PreservePublicDataMembers(FwEfCore, type, builder, "EF Core entity member");
        }

        if (TryExtractGenericInterfaceArg(type, "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration`1", 0, builder.InSetTypes, out var configuredEntity))
        {
            builder.PreserveType(FwEfCore, type, "IEntityTypeConfiguration<T>");
            PreserveEntityGraph(configuredEntity, builder, new HashSet<TypeDef>());
        }

        foreach (var prop in type.Properties)
        {
            if (HasAnyAttribute(prop, EfCoreMemberAttributes))
                builder.PreserveProperty(FwEfCore, prop, "EF Core DataAnnotation");
        }

        foreach (var field in type.Fields)
        {
            if (HasAnyAttribute(field, EfCoreMemberAttributes))
                builder.PreserveField(FwEfCore, field, "EF Core DataAnnotation");
        }
    }

    private static void PreserveEntityGraph(TypeDef entityType, PlanBuilder builder, HashSet<TypeDef> visited)
    {
        if (!visited.Add(entityType))
            return;

        builder.PreserveType(FwEfCore, entityType, "EF Core entity type");
        PreservePublicDataMembers(FwEfCore, entityType, builder, "EF Core entity property");

        foreach (var prop in entityType.Properties)
        {
            var propType = prop.PropertySig?.RetType;
            if (propType is null)
                continue;

            foreach (var referenced in ExtractInSetTypes(propType, builder.InSetTypes))
            {
                if (!referenced.IsEnum && !referenced.IsValueType)
                    PreserveEntityGraph(referenced, builder, visited);
            }
        }
    }

    private static void AnalyzeAspNetAndSignalR(TypeDef type, PlanBuilder builder)
    {
        var isController = InheritsAny(type, AspNetControllerBases) || HasAnyAttribute(type, AspNetTypeAttributes);
        if (isController)
        {
            builder.PreserveType(FwAspNetCore, type, "ASP.NET Core controller/page");
            foreach (var method in type.Methods)
            {
                if (method.IsConstructor || method.IsStaticConstructor || method.IsSpecialName)
                    continue;
                if (method.IsPublic || HasAnyAttribute(method, AspNetActionAttributes))
                {
                    builder.PreserveMethod(FwAspNetCore, method, "ASP.NET Core action method");
                    PreserveActionDtos(method, builder);
                }
            }
        }

        if (ImplementsAny(type, ["Microsoft.AspNetCore.Razor.TagHelpers.ITagHelper"]) ||
            InheritsAny(type, ["Microsoft.AspNetCore.Razor.TagHelpers.TagHelper"]))
        {
            builder.PreserveType(FwAspNetCore, type, "Razor TagHelper");
            PreservePublicDataMembers(FwAspNetCore, type, builder, "TagHelper property");
        }

        if (InheritsAny(type, SignalRHubBases))
        {
            builder.PreserveType(FwSignalR, type, "SignalR Hub");
            foreach (var method in type.Methods)
            {
                if (method.IsPublic && !method.IsConstructor && !method.IsStaticConstructor && !method.IsSpecialName)
                {
                    builder.PreserveMethod(FwSignalR, method, "SignalR Hub method");
                    PreserveActionDtos(method, builder, FwSignalR);
                }
            }

            if (TryExtractBaseGenericArg(type, "Microsoft.AspNetCore.SignalR.Hub`1", 0, builder.InSetTypes, out var clientInterface))
            {
                builder.PreserveType(FwSignalR, clientInterface, "SignalR strongly-typed client interface");
                foreach (var method in clientInterface.Methods)
                    builder.PreserveMethod(FwSignalR, method, "SignalR client method");
            }
        }
    }

    private static void PreserveActionDtos(MethodDef method, PlanBuilder builder, string framework = FwAspNetCore)
    {
        if (method.MethodSig is null)
            return;

        foreach (var dto in ExtractInSetTypes(method.MethodSig.RetType, builder.InSetTypes))
        {
            if (!dto.IsEnum)
                PreservePublicDataMembers(framework, dto, builder, "API/RPC DTO member");
        }

        foreach (var param in method.MethodSig.Params)
        {
            foreach (var dto in ExtractInSetTypes(param, builder.InSetTypes))
            {
                if (!dto.IsEnum)
                    PreservePublicDataMembers(framework, dto, builder, "API/RPC DTO member");
            }
        }

        if (!method.HasParamDefs)
            return;

        foreach (var paramDef in method.ParamDefs)
        {
            if (HasAnyAttribute(paramDef, AspNetParamAttributes) &&
                paramDef.Sequence > 0 &&
                paramDef.Sequence <= method.MethodSig.Params.Count)
            {
                var sig = method.MethodSig.Params[paramDef.Sequence - 1];
                foreach (var dto in ExtractInSetTypes(sig, builder.InSetTypes))
                    PreservePublicDataMembers(framework, dto, builder, "Bound parameter DTO");
            }
        }
    }

    private static void AnalyzeSerializationAndRpc(TypeDef type, PlanBuilder builder)
    {
        var isSerializerType = HasAnyAttribute(type, SerializationTypeAttributes) ||
                               ImplementsAny(type, ["Google.Protobuf.IMessage", "Google.Protobuf.IMessage`1"]);
        if (isSerializerType)
        {
            builder.PreserveType(FwSerializationRpc, type, "Serialization/Protobuf contract type");
            PreservePublicDataMembers(FwSerializationRpc, type, builder, "Serialization contract member");
        }

        if (HasAnyAttribute(type, ["Grpc.Core.BindServiceMethodAttribute"]) || IsGrpcServiceBase(type))
        {
            builder.PreserveType(FwSerializationRpc, type, "gRPC service");
            foreach (var method in type.Methods)
            {
                if (method.IsPublic && !method.IsConstructor && !method.IsStaticConstructor && !method.IsSpecialName)
                    builder.PreserveMethod(FwSerializationRpc, method, "gRPC RPC method");
            }
        }

        foreach (var prop in type.Properties)
        {
            if (HasAnyAttribute(prop, SerializationMemberAttributes))
                builder.PreserveProperty(FwSerializationRpc, prop, "Serialization member attribute");
        }

        foreach (var field in type.Fields)
        {
            if (HasAnyAttribute(field, SerializationMemberAttributes))
                builder.PreserveField(FwSerializationRpc, field, "Serialization member attribute");
        }
    }

    private static void AnalyzeMediatRAndOrleans(TypeDef type, PlanBuilder builder)
    {
        if (ImplementsAny(type, MediatRInterfaces))
        {
            builder.PreserveType(FwMediatR, type, "MediatR handler/behavior");
            foreach (var method in type.Methods)
            {
                if (method.Name.String is "Handle")
                    builder.PreserveMethod(FwMediatR, method, "MediatR Handle method");
            }
        }

        if (InheritsAny(type, OrleansBases) ||
            ImplementsAny(type, OrleansInterfaces) ||
            HasAnyAttribute(type, ["Orleans.GenerateSerializerAttribute"]))
        {
            builder.PreserveType(FwOrleans, type, "Orleans grain/serializer");
            PreservePublicDataMembers(FwOrleans, type, builder, "Orleans member");
            foreach (var method in type.Methods)
            {
                if (method.IsPublic && !method.IsConstructor && !method.IsStaticConstructor && !method.IsSpecialName)
                    builder.PreserveMethod(FwOrleans, method, "Orleans grain method");
            }
        }
    }

    private static void AnalyzeAutoMapper(TypeDef type, PlanBuilder builder)
    {
        if (!InheritsAny(type, ["AutoMapper.Profile"]))
            return;

        builder.PreserveType(FwAutoMapper, type, "AutoMapper Profile");
        foreach (var method in type.Methods)
        {
            if (!method.HasBody)
                continue;

            foreach (var instr in method.Body.Instructions)
            {
                if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                    continue;
                if (instr.Operand is not MethodSpec { Method.Name.String: "CreateMap", GenericInstMethodSig: { } genSig })
                    continue;

                foreach (var arg in genSig.GenericArguments)
                {
                    foreach (var mapped in ExtractInSetTypes(arg, builder.InSetTypes))
                        PreservePublicDataMembers(FwAutoMapper, mapped, builder, "AutoMapper mapped DTO member");
                }
            }
        }
    }

    private static void AnalyzeAvaloniaType(TypeDef type, PlanBuilder builder)
    {
        var isAvalonia = InheritsAny(type, AvaloniaBases);
        var declaredAvaloniaProps = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in type.Fields)
        {
            var fieldTypeName = field.FieldType?.FullName ?? string.Empty;
            if (fieldTypeName.StartsWith("Avalonia.StyledProperty`1", StringComparison.Ordinal) ||
                fieldTypeName.StartsWith("Avalonia.DirectProperty`2", StringComparison.Ordinal) ||
                fieldTypeName.StartsWith("Avalonia.AttachedProperty`1", StringComparison.Ordinal) ||
                fieldTypeName == "Avalonia.AvaloniaProperty")
            {
                isAvalonia = true;
                builder.PreserveField(FwAvalonia, field, "AvaloniaProperty field");
                var name = field.Name.String;
                if (name.EndsWith("Property", StringComparison.Ordinal) && name.Length > "Property".Length)
                    declaredAvaloniaProps.Add(name[..^"Property".Length]);
            }
        }

        // Scan static constructor for AvaloniaProperty.Register*("Name", ...)
        var cctor = type.FindStaticConstructor();
        if (cctor?.HasBody == true)
        {
            var instrs = cctor.Body.Instructions;
            for (var i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode != OpCodes.Call)
                    continue;
                if (instrs[i].Operand is not IMethod target)
                    continue;

                var declaring = target.DeclaringType?.FullName;
                if (declaring != "Avalonia.AvaloniaProperty" ||
                    !target.Name.String.StartsWith("Register", StringComparison.Ordinal))
                {
                    continue;
                }

                isAvalonia = true;
                for (var back = Math.Max(0, i - 4); back < i; back++)
                {
                    if (instrs[back].OpCode == OpCodes.Ldstr && instrs[back].Operand is string propName && propName.Length > 0)
                        declaredAvaloniaProps.Add(propName);
                }
            }
        }

        if (!isAvalonia)
            return;

        builder.PreserveType(FwAvalonia, type, "Avalonia control/object");
        foreach (var prop in type.Properties)
        {
            if (declaredAvaloniaProps.Contains(prop.Name.String) ||
                (prop.GetMethod?.IsPublic ?? false) ||
                (prop.SetMethod?.IsPublic ?? false))
            {
                builder.PreserveProperty(FwAvalonia, prop, "Avalonia property");
            }
        }

        foreach (var method in type.Methods)
        {
            if (method.Name.String == "InitializeComponent" || IsLikelyAvaloniaEventHandler(method))
                builder.PreserveMethod(FwAvalonia, method, "Avalonia XAML/event method");
        }
    }

    private static void AnalyzeAvaloniaResources(ModuleDef module, PlanBuilder builder)
    {
        if (!module.HasResources)
            return;

        var assemblyName = module.Assembly?.Name.String ?? string.Empty;
        foreach (var resource in module.Resources)
        {
            if (resource is not EmbeddedResource embedded)
                continue;

            if (!string.Equals(embedded.Name.String, "!AvaloniaResources", StringComparison.Ordinal) &&
                !embedded.Name.String.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (embedded.Name.String.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            {
                TryMatchAxamlPath(embedded.Name.String, assemblyName, builder);
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = embedded.CreateReader().ToArray();
            }
            catch
            {
                continue;
            }

            // Scan UTF-8/ASCII runs inside !AvaloniaResources index for *.axaml / *.xaml paths.
            foreach (var path in ExtractAxamlPaths(bytes))
                TryMatchAxamlPath(path, assemblyName, builder);
        }
    }

    internal static IReadOnlyList<string> ExtractAxamlPaths(ReadOnlySpan<byte> data)
    {
        var paths = new List<string>();
        var text = Encoding.UTF8.GetString(data);
        var idx = 0;
        while (idx < text.Length)
        {
            var hit = text.IndexOf(".axaml", idx, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
                break;

            var start = hit;
            while (start > 0 && IsPathChar(text[start - 1]))
                start--;

            var candidate = text[start..(hit + ".axaml".Length)].TrimStart('/');
            if (candidate.Length > ".axaml".Length)
                paths.Add(candidate);

            idx = hit + ".axaml".Length;
        }

        return paths;
    }

    private static bool IsPathChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '/' or '\\' or '.' or '_' or '-';

    private static void TryMatchAxamlPath(string rawPath, string assemblyName, PlanBuilder builder)
    {
        var normalized = rawPath.Replace('\\', '/').TrimStart('/');
        if (normalized.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^".axaml".Length];
        if (normalized.Length == 0)
            return;

        var dotted = normalized.Replace('/', '.');
        TypeDef? matched = null;
        if (builder.InSetTypes.TryGetValue(dotted, out var exact))
        {
            matched = exact;
        }
        else if (!string.IsNullOrEmpty(assemblyName) &&
                 builder.InSetTypes.TryGetValue($"{assemblyName}.{dotted}", out var prefixed))
        {
            matched = prefixed;
        }
        else
        {
            var suffix = "." + dotted;
            foreach (var (fullName, type) in builder.InSetTypes)
            {
                if (fullName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    matched = type;
                    break;
                }
            }
        }

        if (matched is null)
            return;

        builder.PreserveType(FwAvalonia, matched, $"!AvaloniaResources ({rawPath})");
        PreservePublicDataMembers(FwAvalonia, matched, builder, "AXAML-backed member");
        foreach (var method in matched.Methods)
        {
            if (method.Name.String == "InitializeComponent" || IsLikelyAvaloniaEventHandler(method))
                builder.PreserveMethod(FwAvalonia, method, "AXAML-backed method");
        }
    }

    private static void AnalyzeLinqExpressionTrees(IReadOnlyList<TypeDef> allTypes, PlanBuilder builder)
    {
        foreach (var type in allTypes)
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                var instrs = method.Body.Instructions;
                for (var i = 0; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode != OpCodes.Call)
                        continue;
                    if (instrs[i].Operand is not IMethod called)
                        continue;

                    if (called.DeclaringType?.FullName != "System.Linq.Expressions.Expression" ||
                        !ExpressionMemberBuilders.Contains(called.Name.String))
                    {
                        continue;
                    }

                    // Walk backwards through the small window feeding this Expression.* call to find
                    // ldtoken <MethodDef|FieldDef> (compiler-emitted Expression<Func<T, ...>> bindings)
                    // or literal property/field names in Expression.Property(param, "Name").
                    for (var back = Math.Max(0, i - 8); back < i; back++)
                    {
                        var prev = instrs[back];
                        if (prev.OpCode == OpCodes.Ldtoken)
                        {
                            if (prev.Operand is IMethod tokenMethod)
                            {
                                var resolvedMethod = tokenMethod.ResolveMethodDef();
                                if (resolvedMethod is not null && builder.InSetTypes.ContainsKey(resolvedMethod.DeclaringType.FullName))
                                {
                                    builder.PreserveMethod(FwLinqExpressions, resolvedMethod, "LINQ Expression member token");
                                    var owningProp = FindOwningProperty(resolvedMethod);
                                    if (owningProp is not null)
                                        builder.PreserveProperty(FwLinqExpressions, owningProp, "LINQ Expression property binding");
                                }
                            }
                            else if (prev.Operand is IField tokenField)
                            {
                                var resolvedField = tokenField.ResolveFieldDef();
                                if (resolvedField is not null && builder.InSetTypes.ContainsKey(resolvedField.DeclaringType.FullName))
                                    builder.PreserveField(FwLinqExpressions, resolvedField, "LINQ Expression field binding");
                            }
                        }
                        else if (prev.OpCode == OpCodes.Ldstr &&
                                 prev.Operand is string memberName &&
                                 memberName.Length > 0 &&
                                 called.Name.String is "Property" or "Field" or "PropertyOrField")
                        {
                            // Try to narrow to a type token in the same expression window; otherwise match in-set properties/fields.
                            TypeDef? targetType = TryFindPrecedingTypeToken(instrs, back, builder.InSetTypes);
                            if (targetType is not null)
                            {
                                PreserveNamedMemberOnType(FwLinqExpressions, targetType, memberName, builder, "LINQ Expression string lookup");
                            }
                        }
                    }
                }
            }
        }
    }

    private static TypeDef? TryFindPrecedingTypeToken(IList<Instruction> instrs, int index, Dictionary<string, TypeDef> inSetTypes)
    {
        for (var j = Math.Max(0, index - 12); j < index; j++)
        {
            if (instrs[j].OpCode == OpCodes.Ldtoken && instrs[j].Operand is ITypeDefOrRef typeRef)
            {
                var unwrapped = UnwrapTypeDefOrRef(typeRef);
                if (unwrapped is not null && inSetTypes.TryGetValue(unwrapped.FullName, out var found))
                    return found;
            }
        }

        return null;
    }

    private static void PreserveNamedMemberOnType(string framework, TypeDef type, string memberName, PlanBuilder builder, string reason)
    {
        foreach (var prop in type.Properties)
        {
            if (string.Equals(prop.Name.String, memberName, StringComparison.Ordinal))
                builder.PreserveProperty(framework, prop, reason);
        }

        foreach (var field in type.Fields)
        {
            if (string.Equals(field.Name.String, memberName, StringComparison.Ordinal))
                builder.PreserveField(framework, field, reason);
        }
    }

    private static PropertyDef? FindOwningProperty(MethodDef accessor)
    {
        var declaring = accessor.DeclaringType;
        if (declaring is null)
            return null;

        foreach (var prop in declaring.Properties)
        {
            if (prop.GetMethod == accessor || prop.SetMethod == accessor)
                return prop;
        }

        return null;
    }

    private static void PreservePublicDataMembers(string framework, TypeDef type, PlanBuilder builder, string reason)
    {
        foreach (var prop in type.Properties)
        {
            if ((prop.GetMethod?.IsPublic ?? false) || (prop.SetMethod?.IsPublic ?? false))
                builder.PreserveProperty(framework, prop, reason);
        }

        foreach (var field in type.Fields)
        {
            if (field.IsPublic && !field.IsSpecialName && !field.IsRuntimeSpecialName)
                builder.PreserveField(framework, field, reason);
        }
    }

    private static bool TryExtractDbSetEntityType(
        PropertyDef prop,
        Dictionary<string, TypeDef> inSetTypes,
        out TypeDef entityType)
    {
        entityType = null!;
        if (prop.PropertySig?.RetType is not GenericInstSig { GenericType: { } generic, GenericArguments.Count: 1 } inst)
            return false;

        var genericName = generic.FullName;
        if (genericName is not ("Microsoft.EntityFrameworkCore.DbSet`1" or
            "Microsoft.EntityFrameworkCore.DbQuery`1" or
            "System.Data.Entity.DbSet`1" or
            "System.Data.Entity.IDbSet`1"))
        {
            return false;
        }

        foreach (var extracted in ExtractInSetTypes(inst.GenericArguments[0], inSetTypes))
        {
            entityType = extracted;
            return true;
        }

        return false;
    }

    private static bool TryExtractGenericInterfaceArg(
        TypeDef type,
        string interfaceFullName,
        int argIndex,
        Dictionary<string, TypeDef> inSetTypes,
        out TypeDef argType)
    {
        argType = null!;
        foreach (var iface in type.Interfaces)
        {
            if (iface.Interface is TypeSpec { TypeSig: GenericInstSig { GenericType: { } g } inst } &&
                string.Equals(g.FullName, interfaceFullName, StringComparison.Ordinal) &&
                argIndex < inst.GenericArguments.Count)
            {
                foreach (var extracted in ExtractInSetTypes(inst.GenericArguments[argIndex], inSetTypes))
                {
                    argType = extracted;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryExtractBaseGenericArg(
        TypeDef type,
        string baseFullName,
        int argIndex,
        Dictionary<string, TypeDef> inSetTypes,
        out TypeDef argType)
    {
        argType = null!;
        if (type.BaseType is TypeSpec { TypeSig: GenericInstSig { GenericType: { } g } inst } &&
            string.Equals(g.FullName, baseFullName, StringComparison.Ordinal) &&
            argIndex < inst.GenericArguments.Count)
        {
            foreach (var extracted in ExtractInSetTypes(inst.GenericArguments[argIndex], inSetTypes))
            {
                argType = extracted;
                return true;
            }
        }

        return false;
    }

    internal static IEnumerable<TypeDef> ExtractInSetTypes(TypeSig? sig, Dictionary<string, TypeDef> inSetTypes)
    {
        if (sig is null)
            yield break;

        var unwrapped = sig.RemovePinnedAndModifiers();
        switch (unwrapped)
        {
            case GenericInstSig generic:
                if (generic.GenericType?.TypeDefOrRef is { } gRef &&
                    inSetTypes.TryGetValue(gRef.FullName, out var gType))
                {
                    yield return gType;
                }

                foreach (var arg in generic.GenericArguments)
                {
                    foreach (var inner in ExtractInSetTypes(arg, inSetTypes))
                        yield return inner;
                }

                break;

            case SZArraySig array:
                foreach (var inner in ExtractInSetTypes(array.Next, inSetTypes))
                    yield return inner;
                break;

            case ArraySig array:
                foreach (var inner in ExtractInSetTypes(array.Next, inSetTypes))
                    yield return inner;
                break;

            case ByRefSig byRef:
                foreach (var inner in ExtractInSetTypes(byRef.Next, inSetTypes))
                    yield return inner;
                break;

            case ClassOrValueTypeSig plain:
                if (plain.TypeDefOrRef is { } plainRef &&
                    inSetTypes.TryGetValue(plainRef.FullName, out var found))
                {
                    yield return found;
                }

                break;
        }
    }

    private static bool IsGrpcServiceBase(TypeDef type)
    {
        var baseName = UnwrapTypeDefOrRef(type.BaseType)?.FullName;
        if (string.IsNullOrEmpty(baseName))
            return false;

        // Generated Grpc.Tools base classes end in "Base" and carry [BindServiceMethod] on their declaring service class.
        if (baseName.Contains("Grpc.", StringComparison.Ordinal) && baseName.EndsWith("Base", StringComparison.Ordinal))
            return true;

        var resolvedBase = UnwrapTypeDefOrRef(type.BaseType)?.ResolveTypeDef();
        return resolvedBase?.DeclaringType is { } enclosing &&
               HasAnyAttribute(enclosing, ["Grpc.Core.BindServiceMethodAttribute"]);
    }

    private static bool IsLikelyAvaloniaEventHandler(MethodDef method)
    {
        var sig = method.MethodSig;
        if (sig is null || sig.Params.Count != 2 || sig.RetType.RemovePinnedAndModifiers()?.ElementType != ElementType.Void)
            return false;

        var first = sig.Params[0].RemovePinnedAndModifiers()?.FullName;
        if (!string.Equals(first, "System.Object", StringComparison.Ordinal))
            return false;

        var second = sig.Params[1].RemovePinnedAndModifiers()?.FullName;
        return second is not null &&
               (second.EndsWith("EventArgs", StringComparison.Ordinal) ||
                second.EndsWith("RoutedEventArgs", StringComparison.Ordinal));
    }

    private static bool HasAnyAttribute(IHasCustomAttribute provider, IReadOnlySet<string> fullNames)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            if (fullNames.Contains(attr.TypeFullName))
                return true;
        }

        return false;
    }

    private static bool HasAnyAttribute(IHasCustomAttribute provider, IReadOnlyList<string> fullNames)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            for (var i = 0; i < fullNames.Count; i++)
            {
                if (string.Equals(attr.TypeFullName, fullNames[i], StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static bool InheritsAny(TypeDef type, IReadOnlyCollection<string> baseFullNames)
    {
        var visited = new HashSet<TypeDef>();
        ITypeDefOrRef? current = type.BaseType;
        while (current is not null)
        {
            var unwrapped = UnwrapTypeDefOrRef(current);
            if (unwrapped is null)
                break;

            if (baseFullNames.Contains(unwrapped.FullName))
                return true;

            var resolved = unwrapped.ResolveTypeDef();
            if (resolved is null || !visited.Add(resolved))
                break;

            current = resolved.BaseType;
        }

        return false;
    }

    private static bool ImplementsAny(TypeDef type, IReadOnlyCollection<string> interfaceFullNames)
    {
        if (type.Interfaces.Count == 0)
            return false;

        var queue = new Queue<ITypeDefOrRef>();
        foreach (var iface in type.Interfaces)
        {
            if (iface.Interface is not null)
                queue.Enqueue(iface.Interface);
        }

        var visited = new HashSet<TypeDef>();
        while (queue.Count > 0)
        {
            var unwrapped = UnwrapTypeDefOrRef(queue.Dequeue());
            if (unwrapped is null)
                continue;

            if (interfaceFullNames.Contains(unwrapped.FullName))
                return true;

            var resolved = unwrapped.ResolveTypeDef();
            if (resolved is null || !visited.Add(resolved))
                continue;

            foreach (var baseIface in resolved.Interfaces)
            {
                if (baseIface.Interface is not null)
                    queue.Enqueue(baseIface.Interface);
            }
        }

        return false;
    }

    private static ITypeDefOrRef? UnwrapTypeDefOrRef(ITypeDefOrRef? typeRef) =>
        typeRef switch
        {
            TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } => generic.TypeDefOrRef,
            TypeSpec { TypeSig: ClassOrValueTypeSig plain } => plain.TypeDefOrRef,
            _ => typeRef
        };

    private sealed class PlanBuilder
    {
        private readonly HashSet<TypeDef> _fwPlanTypes = new();
        private readonly HashSet<MethodDef> _fwPlanMethods = new();
        private readonly HashSet<PropertyDef> _fwPlanProperties = new();
        private readonly HashSet<FieldDef> _fwPlanFields = new();
        private readonly HashSet<EventDef> _fwPlanEvents = new();
        private readonly Dictionary<string, FrameworkBucket> _fwPlanBuckets = new(StringComparer.Ordinal);

        public PlanBuilder(Dictionary<string, TypeDef> inSetTypes)
        {
            InSetTypes = inSetTypes;
        }

        public Dictionary<string, TypeDef> InSetTypes { get; }

        public void PreserveType(string framework, TypeDef type, string reason)
        {
            _fwPlanTypes.Add(type);
            var bucket = GetBucket(framework);
            bucket.Types.Add(type);
            bucket.Reasons.Add(reason);
        }

        public void PreserveMethod(string framework, MethodDef method, string reason)
        {
            _fwPlanMethods.Add(method);
            var bucket = GetBucket(framework);
            bucket.Members.Add(method);
            bucket.Reasons.Add(reason);
        }

        public void PreserveProperty(string framework, PropertyDef property, string reason)
        {
            _fwPlanProperties.Add(property);
            if (property.GetMethod is not null)
                _fwPlanMethods.Add(property.GetMethod);
            if (property.SetMethod is not null)
                _fwPlanMethods.Add(property.SetMethod);
            var bucket = GetBucket(framework);
            bucket.Members.Add(property);
            bucket.Reasons.Add(reason);
        }

        public void PreserveField(string framework, FieldDef field, string reason)
        {
            _fwPlanFields.Add(field);
            var bucket = GetBucket(framework);
            bucket.Members.Add(field);
            bucket.Reasons.Add(reason);
        }

        public FrameworkPreservationPlan Build()
        {
            var summaries = _fwPlanBuckets
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new DetectedFrameworkSummary(
                    kv.Key,
                    kv.Value.Types.Count,
                    kv.Value.Members.Count,
                    kv.Value.Reasons.OrderBy(static r => r, StringComparer.Ordinal).ToList()))
                .ToList();

            return new FrameworkPreservationPlan(
                _fwPlanTypes,
                _fwPlanMethods,
                _fwPlanProperties,
                _fwPlanFields,
                _fwPlanEvents,
                summaries);
        }

        private FrameworkBucket GetBucket(string framework)
        {
            if (!_fwPlanBuckets.TryGetValue(framework, out var bucket))
            {
                bucket = new FrameworkBucket();
                _fwPlanBuckets[framework] = bucket;
            }

            return bucket;
        }

        private sealed class FrameworkBucket
        {
            public HashSet<TypeDef> Types { get; } = new();
            public HashSet<IMemberDef> Members { get; } = new();
            public HashSet<string> Reasons { get; } = new(StringComparer.Ordinal);
        }
    }
}
