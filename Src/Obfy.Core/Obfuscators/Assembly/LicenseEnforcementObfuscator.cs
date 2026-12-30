using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Obfy.Core.Virtualization;
using Obfy.Licensing;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Injects opt-in offline RSA-3072 license verification gates (<c>licensing.enabled: true</c>) directly
/// into the protected assembly with zero runtime dependency on <c>Obfy.Licensing.dll</c>.
/// Stores the RSA public key XOR-masked, enforces entry-point / module-initializer / <c>[ObfyRequireLicense]</c>
/// feature gates, routes failures through <see cref="RaspCallbackResolver"/> (<c>ObfyRaspEvent.LicenseInvalid</c>),
/// and registers the gate type so downstream StringEncryption, ControlFlow, SymbolRenaming, AntiTamper,
/// and MethodEncryption passes automatically harden it.
/// </summary>
public sealed class LicenseEnforcementObfuscator : IObfuscator
{
    private const string EmbeddedRuntimeResource = "Obfy.Licensing.Runtime.dll";
    private const string OriginGateTypeName = "Obfy.Licensing.ObfyEmbeddedLicenseGate";
    private const string RequireLicenseAttributeFullName = "Obfy.Attributes.ObfyRequireLicenseAttribute";

    private readonly ILogger<LicenseEnforcementObfuscator> _logger;

    public LicenseEnforcementObfuscator(ILogger<LicenseEnforcementObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "LicenseEnforcement";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.LicenseEnforcement;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.Licensing.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var cfg = context.Settings.Licensing;
        var stats = new ObfuscationStatistics();

        try
        {
            var publicKeyPem = ResolvePublicKeyPem(cfg);
            if (string.IsNullOrWhiteSpace(publicKeyPem))
            {
                return Task.FromResult(ObfuscationResult.Failed(
                    "LicenseEnforcement failed: licensing.enabled is true but neither licensing.publicKeyPem nor licensing.publicKeyFile was provided."));
            }

            var rsaParams = ObfyPemCodec.ImportRsaPublicKeyPem(publicKeyPem);
            var modulus = rsaParams.Modulus!;
            var exponent = rsaParams.Exponent!;

            var mask = ObfyRandom.GetBytes(32);
            var maskedModulus = MaskBytes(modulus, mask);
            var maskedExponent = MaskBytes(exponent, mask);

            var runtimeBytes = ReadEmbeddedLicensingRuntime();
            var gateType = VmImporter.CopyRuntimeType(
                module,
                runtimeBytes,
                OriginGateTypeName,
                "Obfy.Runtime",
                "<LicenseGate>");

            var raspCallback = RaspCallbackResolver.Resolve(module, context, RaspEventKind.LicenseInvalid);
            var allCallbacks = RaspCallbackResolver.CollectAllCallbackMethods(module, context);

            PatchByteArrayGetter(module, gateType, "GetMaskedModulus", maskedModulus);
            PatchByteArrayGetter(module, gateType, "GetMaskedExponent", maskedExponent);
            PatchByteArrayGetter(module, gateType, "GetKeyMask", mask);
            PatchStringGetter(gateType, "GetProductName", cfg.ProductName ?? string.Empty);
            PatchStringGetter(gateType, "GetLicenseFileName", string.IsNullOrWhiteSpace(cfg.LicenseFileName) ? "license.obfylic" : cfg.LicenseFileName.Trim());
            PatchStringGetter(gateType, "GetHardwareSalt", cfg.HardwareSalt ?? string.Empty);
            PatchBoolGetter(gateType, "RequireHardwareId", cfg.EnforceHardwareId);
            PatchIntGetter(gateType, "GetCurrentMajorVersion", Math.Max(0, cfg.CurrentMajorVersion));
            PatchIntGetter(gateType, "GetClockSkewMinutes", Math.Clamp(cfg.AllowClockSkewMinutes, 0, 1440));
            PatchBoolGetter(gateType, "SuppressDefaultAction", cfg.SuppressDefaultAction);

            if (raspCallback is not null)
            {
                PatchRaspCallbackHook(module, gateType, raspCallback, cfg.SuppressDefaultAction);
            }

            // Register so StringEncryption, ConstantEncryption, ControlFlow, SymbolRenaming, and MethodEncryption harden the gate.
            RuntimeInjection.Register(context, gateType);

            var verifyMethod = gateType.FindMethod("Verify")
                ?? throw new InvalidOperationException("License gate Verify method was not imported.");

            var injectedSites = 0;

            if (cfg.CheckAtModuleInitializer)
            {
                var cctorHook = CreateZeroArgVerifyWrapper(module, gateType, verifyMethod, feature: null);
                RuntimeInjection.AppendHelperModuleInitializerCall(context, module, cctorHook);
                injectedSites++;
            }

            if (cfg.CheckAtEntryPoint && module.EntryPoint is { HasBody: true } entryPoint && !allCallbacks.Contains(entryPoint))
            {
                PrependLicenseVerifyCall(entryPoint, verifyMethod, feature: null);
                injectedSites++;
            }

            // Enforce assembly-level [ObfyRequireLicense] features at entry point if declared.
            if (module.Assembly is { HasCustomAttributes: true } && module.EntryPoint is { HasBody: true } asmEp && !allCallbacks.Contains(asmEp))
            {
                foreach (var feature in ReadRequiredFeatures(module.Assembly.CustomAttributes))
                {
                    if (!string.IsNullOrWhiteSpace(feature))
                    {
                        PrependLicenseVerifyCall(asmEp, verifyMethod, feature);
                        injectedSites++;
                    }
                }
            }

            // Enforce type-level and method-level [ObfyRequireLicense] attributes.
            foreach (var type in module.GetTypes())
            {
                if (RuntimeInjection.IsInjectedHelper(context, type) || type.IsGlobalModuleType)
                    continue;

                var typeFeatures = ReadRequiredFeatures(type.CustomAttributes);
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody || method.Body is null || allCallbacks.Contains(method))
                        continue;

                    var methodFeatures = ReadRequiredFeatures(method.CustomAttributes);
                    if (typeFeatures.Count == 0 && methodFeatures.Count == 0)
                        continue;

                    // Apply type-level gates to public/internal non-static-ctor methods, and method-level gates directly.
                    var combined = new List<string?>();
                    if (typeFeatures.Count > 0 && !method.IsStaticConstructor && !method.IsSpecialName)
                        combined.AddRange(typeFeatures);
                    combined.AddRange(methodFeatures);

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var feat in combined)
                    {
                        var key = feat ?? string.Empty;
                        if (!seen.Add(key))
                            continue;
                        PrependLicenseVerifyCall(method, verifyMethod, feat);
                        injectedSites++;
                    }
                }
            }

            stats.ProtectionsApplied = injectedSites;
            _logger.LogInformation("Injected offline RSA license enforcement gate at {Sites} call site(s).", injectedSites);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "License enforcement obfuscation failed");
            return Task.FromResult(ObfuscationResult.Failed($"LicenseEnforcement failed: {ex.Message}"));
        }
    }

    private static string? ResolvePublicKeyPem(LicensingSettings cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.PublicKeyPem))
            return cfg.PublicKeyPem;

        if (!string.IsNullOrWhiteSpace(cfg.PublicKeyFile))
        {
            if (!File.Exists(cfg.PublicKeyFile))
                throw new FileNotFoundException($"Licensing public key file not found: '{cfg.PublicKeyFile}'.", cfg.PublicKeyFile);
            return File.ReadAllText(cfg.PublicKeyFile);
        }

        return null;
    }

    private static byte[] ReadEmbeddedLicensingRuntime()
    {
        using var stream = typeof(LicenseEnforcementObfuscator).Assembly
            .GetManifestResourceStream(EmbeddedRuntimeResource)
            ?? throw new InvalidOperationException(
                $"Embedded licensing runtime resource '{EmbeddedRuntimeResource}' was not found in Obfy.Core.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] MaskBytes(byte[] raw, byte[] mask)
    {
        var masked = new byte[raw.Length];
        for (var i = 0; i < raw.Length; i++)
            masked[i] = (byte)(raw[i] ^ mask[i % mask.Length] ^ (byte)(i * 31 + 17));
        return masked;
    }

    private static void PatchByteArrayGetter(ModuleDef module, TypeDef gateType, string methodName, byte[] data)
    {
        var method = gateType.FindMethod(methodName)
            ?? throw new InvalidOperationException($"Missing gate method '{methodName}'.");
        var body = new CilBody { MaxStack = 4 };
        body.Instructions.Add(Instruction.CreateLdcI4(data.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.ToTypeDefOrRef()));
        for (var i = 0; i < data.Length; i++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Dup));
            body.Instructions.Add(Instruction.CreateLdcI4(i));
            body.Instructions.Add(Instruction.CreateLdcI4(data[i]));
            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static void PatchStringGetter(TypeDef gateType, string methodName, string value)
    {
        var method = gateType.FindMethod(methodName)
            ?? throw new InvalidOperationException($"Missing gate method '{methodName}'.");
        var body = new CilBody { MaxStack = 2 };
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, value));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static void PatchBoolGetter(TypeDef gateType, string methodName, bool value)
    {
        var method = gateType.FindMethod(methodName)
            ?? throw new InvalidOperationException($"Missing gate method '{methodName}'.");
        var body = new CilBody { MaxStack = 2 };
        body.Instructions.Add(Instruction.CreateLdcI4(value ? 1 : 0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static void PatchIntGetter(TypeDef gateType, string methodName, int value)
    {
        var method = gateType.FindMethod(methodName)
            ?? throw new InvalidOperationException($"Missing gate method '{methodName}'.");
        var body = new CilBody { MaxStack = 2 };
        body.Instructions.Add(Instruction.CreateLdcI4(value));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static void PatchRaspCallbackHook(
        ModuleDef module,
        TypeDef gateType,
        ResolvedRaspCallback callback,
        bool suppressDefaultAction)
    {
        var hook = gateType.FindMethod("InvokeRaspCallback")
            ?? throw new InvalidOperationException("Missing gate method 'InvokeRaspCallback'.");

        var inCbField = new FieldDefUser(
            "_inLicenseCb",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        gateType.Fields.Add(inCbField);

        var body = new CilBody { InitLocals = true, MaxStack = 4 };
        var handledLocal = new Local(module.CorLibTypes.Boolean);
        body.Variables.Add(handledLocal);

        var interlockedType = FrameworkReferences.Type(module, "System.Threading", "Interlocked");
        var compareExchange = new MemberRefUser(
            module,
            "CompareExchange",
            MethodSig.CreateStatic(
                module.CorLibTypes.Int32,
                new ByRefSig(module.CorLibTypes.Int32),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            interlockedType);

        var enterTry = Instruction.Create(OpCodes.Nop);
        var finallyStart = Instruction.Create(OpCodes.Ldc_I4_0);
        var afterTry = Instruction.Create(OpCodes.Ldloc, handledLocal);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsflda, inCbField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, compareExchange));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, enterTry));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(enterTry);
        switch (callback.ArgKind)
        {
            case RaspCallbackArgKind.Int32:
                body.Instructions.Add(Instruction.CreateLdcI4(4)); // ObfyRaspEvent.LicenseInvalid event code 4
                break;
            case RaspCallbackArgKind.String:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0)); // forward dynamic failure reason!
                break;
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Call, callback.Method));
        if (callback.ReturnsBool)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, handledLocal));
        }
        else
        {
            body.Instructions.Add(suppressDefaultAction
                ? Instruction.Create(OpCodes.Ldc_I4_1)
                : Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, handledLocal));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, inCbField));
        body.Instructions.Add(Instruction.Create(OpCodes.Endfinally));

        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = enterTry,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = afterTry
        });

        body.UpdateInstructionOffsets();
        hook.Body = body;
    }

    private static MethodDef CreateZeroArgVerifyWrapper(ModuleDef module, TypeDef gateType, MethodDef verifyMethod, string? feature)
    {
        var wrapper = new MethodDefUser(
            "<InitLicense>",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { MaxStack = 2 };
        body.Instructions.Add(feature is null
            ? Instruction.Create(OpCodes.Ldnull)
            : Instruction.Create(OpCodes.Ldstr, feature));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, verifyMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        wrapper.Body = body;
        gateType.Methods.Add(wrapper);
        return wrapper;
    }

    private static void PrependLicenseVerifyCall(MethodDef target, MethodDef verifyMethod, string? feature)
    {
        var body = target.Body;
        if (body is null || body.Instructions.Count == 0)
            return;

        // For instance constructors, inject AFTER the base/this constructor call so verification stays ECMA-335 valid.
        var insertIndex = 0;
        if (target.IsInstanceConstructor)
        {
            for (var i = 0; i < body.Instructions.Count; i++)
            {
                if (body.Instructions[i].OpCode == OpCodes.Call &&
                    body.Instructions[i].Operand is IMethod m &&
                    m.Name == ".ctor")
                {
                    insertIndex = i + 1;
                    break;
                }
            }
        }

        var loadArg = feature is null
            ? Instruction.Create(OpCodes.Ldnull)
            : Instruction.Create(OpCodes.Ldstr, feature);
        var call = Instruction.Create(OpCodes.Call, verifyMethod);

        body.Instructions.Insert(insertIndex, loadArg);
        body.Instructions.Insert(insertIndex + 1, call);
        if (body.MaxStack < 2)
            body.MaxStack = 2;
        body.UpdateInstructionOffsets();
    }

    private static List<string?> ReadRequiredFeatures(CustomAttributeCollection attributes)
    {
        var features = new List<string?>();
        if (attributes is null || attributes.Count == 0)
            return features;

        foreach (var attr in attributes)
        {
            if (!string.Equals(attr.TypeFullName, RequireLicenseAttributeFullName, StringComparison.Ordinal))
                continue;

            string? feature = null;
            if (attr.ConstructorArguments.Count == 1 && attr.ConstructorArguments[0].Value is UTF8String ctorVal)
                feature = ctorVal.String;
            else if (attr.ConstructorArguments.Count == 1 && attr.ConstructorArguments[0].Value is string ctorStr)
                feature = ctorStr;

            foreach (var named in attr.NamedArguments)
            {
                if (string.Equals(named.Name, "Feature", StringComparison.Ordinal))
                {
                    if (named.Value is UTF8String u) feature = u.String;
                    else if (named.Value is string s) feature = s;
                }
            }

            features.Add(string.IsNullOrWhiteSpace(feature) ? null : feature!.Trim());
        }

        return features;
    }
}
