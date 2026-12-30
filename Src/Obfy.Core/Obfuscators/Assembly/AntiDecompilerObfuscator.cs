using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Confuses decompilers by wrapping eligible live methods with valid ECMA-335 filter-based
/// opaque traps and irreducible dead switch loops, and by injecting anti-decompiler junk types
/// and optional decoy ConfuserEx/Dotfuscator attributes. Decoy type names are pinned against
/// renaming so name-based detectors can still see them.
/// </summary>
public class AntiDecompilerObfuscator : IObfuscator
{
    public const string ConfusedByAttributeName = ObfuscatorHelpers.PinnedAttributeNames.ConfusedBy;
    public const string DotfuscatorAttributeName = ObfuscatorHelpers.PinnedAttributeNames.Dotfuscator;

    private readonly ILogger<AntiDecompilerObfuscator> _logger;

    // Characters that look similar or are hard to read (for junk names)
    private static readonly char[] _confusingChars =
    {
        '\u200B', '\u200C', '\u200D', '\u2060', '\uFEFF',
        'l', '1', 'I', 'O', '0',
        '\u0131', '\u0399', '\u03B9'
    };

    public AntiDecompilerObfuscator(ILogger<AntiDecompilerObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "AntiDecompiler";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.AntiDecompiler;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.Protection.AntiDecompiler.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.Protection.AntiDecompiler;
        var stats = new ObfuscationStatistics();

        cancellationToken.ThrowIfCancellationRequested();
        _logger.LogDebug("Starting anti-decompiler protection injection");

        try
        {
            var confusedMethods = InjectLiveMethodConfusion(context, module, settings, cancellationToken);
            stats.ProtectionsApplied += confusedMethods;
            if (confusedMethods > 0)
                _logger.LogDebug("Injected anti-decompiler IL confusion into {Count} methods", confusedMethods);

            // Add SuppressIldasm attribute
            if (settings.AddSuppressIldasmAttribute)
            {
                if (InjectSuppressIldasmAttribute(module))
                {
                    stats.ProtectionsApplied++;
                    _logger.LogDebug("Added SuppressIldasm attribute");
                }
            }

            // Inject junk types
            if (settings.InjectJunkTypes)
            {
                var junkCount = InjectJunkTypes(context, module, settings, cancellationToken);
                stats.ProtectionsApplied += junkCount;
                _logger.LogDebug("Injected {Count} junk types", junkCount);
            }

            if (settings.AddDecoyAttributes)
            {
                var decoys = InjectDecoyAttributes(context, module);
                stats.ProtectionsApplied += decoys;
                if (decoys > 0)
                    _logger.LogDebug("Injected decoy obfuscator attributes");
                else
                {
                    const string warning =
                        "Anti-decompiler: decoy ConfusedBy/Dotfuscator attributes were already present; none injected.";
                    context.Warnings.Add(warning);
                    _logger.LogWarning("{Warning}", warning);
                }
            }

            _logger.LogInformation("Applied {Count} anti-decompiler protections", stats.ProtectionsApplied);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Anti-decompiler injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Anti-decompiler injection failed: {ex.Message}", ex));
        }
    }

    private static int InjectLiveMethodConfusion(
        PipelineContext context,
        ModuleDef module,
        AntiDecompilerSettings settings,
        CancellationToken cancellationToken)
    {
        var vmSelected = VirtualizationObfuscator.SelectSet(context);
        var nativeOffloadSelected = NativeOffloadObfuscator.SelectEligibleSet(context);
        var environmentRef = FrameworkReferences.Type(module, "System", "Environment");
        var getTickCount = new MemberRefUser(
            module,
            "get_TickCount",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            environmentRef);

        var applied = 0;
        foreach (var type in module.GetTypes().ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (type.IsGlobalModuleType || type.IsInterface || RuntimeInjection.IsInjectedHelper(context, type))
                continue;

            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.AntiDecompiler, context.Warnings))
                continue;

            foreach (var method in type.Methods)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.AntiDecompiler, context.Warnings))
                    continue;

                if (vmSelected.Contains(method) || nativeOffloadSelected.Contains(method))
                    continue;

                if (!IsLiveConfusionCandidate(method))
                    continue;

                var family = settings.PolymorphicConfusion ? ObfyRandom.GetInt32(5) : 0;
                ApplyLiveMethodConfusion(module, method, getTickCount, family, settings.PolymorphicConfusion);
                applied++;
            }
        }

        return applied;
    }

    private static bool IsLiveConfusionCandidate(MethodDef method)
    {
        if (method.IsConstructor || method.IsStaticConstructor)
            return false;

        if (method.IsAbstract || method.IsPinvokeImpl || method.IsNative || method.IsRuntime || method.IsUnmanaged)
            return false;

        if (!method.HasBody || method.Body is not { } body)
            return false;

        if (body.HasExceptionHandlers || body.Instructions.Count < 4)
            return false;

        foreach (var instr in body.Instructions)
        {
            if (instr.OpCode.Code is Code.Jmp or Code.Calli or Code.Localloc or Code.Endfilter)
                return false;
        }

        return true;
    }

    private static void ApplyLiveMethodConfusion(
        ModuleDef module,
        MethodDef method,
        IMethod getTickCount,
        int predicateFamily = 0,
        bool polymorphic = false)
    {
        var body = method.Body;
        body.SimplifyBranches();

        var originalStart = body.Instructions[0];
        var stateLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(stateLocal);
        body.InitLocals = true;
        if (body.MaxStack < 8)
            body.MaxStack = 8;

        Parameter? intParam = null;
        foreach (var param in method.Parameters)
        {
            if (param.IsHiddenThisParameter)
                continue;

            if (param.Type?.RemovePinnedAndModifiers()?.ElementType == ElementType.I4)
            {
                intParam = param;
                break;
            }
        }

        var tryStart = Instruction.Create(OpCodes.Ldloc, stateLocal);
        var trapHead = Instruction.Create(OpCodes.Ldloc, stateLocal);
        var arm0 = Instruction.Create(OpCodes.Ldloc, stateLocal);
        var arm1 = Instruction.Create(OpCodes.Ldloc, stateLocal);
        var arm2 = polymorphic ? Instruction.Create(OpCodes.Ldloc, stateLocal) : null;
        var trapThrow = Instruction.Create(OpCodes.Ldnull);
        var filterStart = Instruction.Create(OpCodes.Pop);
        var handlerStart = Instruction.Create(OpCodes.Pop);

        // Keep seed outside the EH region so later preambles (e.g. AntiTamper Verify on entry points)
        // or entry-point transfers never cross an EH boundary. All 5 predicate families evaluate to 0
        // identically across all 2^32 Int32 values under two's-complement wrap-around arithmetic while
        // diversifying IL shape per method to resist signature-based deobfuscators.
        var preamble = new List<Instruction>
        {
            intParam is not null
                ? Instruction.Create(OpCodes.Ldarg, intParam)
                : Instruction.Create(OpCodes.Call, getTickCount),
            Instruction.Create(OpCodes.Stloc, stateLocal),

            tryStart
        };

        AppendAlwaysZeroPredicate(preamble, stateLocal, predicateFamily);
        preamble.Add(Instruction.Create(OpCodes.Brtrue, trapHead));
        preamble.Add(Instruction.Create(OpCodes.Leave, originalStart));

        var mask0 = polymorphic ? (ObfyRandom.GetInt32(1, 0x7FFF) | 1) : 2;
        var mask1 = polymorphic ? (ObfyRandom.GetInt32(1, 0x7FFF) | 2) : 1;
        var includeArm2 = polymorphic && (ObfyRandom.GetInt32(2) == 1);
        var switchTargets = includeArm2
            ? new[] { arm0, arm1, arm2!, trapThrow }
            : new[] { arm0, arm1, trapThrow };

        preamble.Add(trapHead);
        preamble.Add(Instruction.CreateLdcI4(3));
        preamble.Add(Instruction.Create(OpCodes.And));
        preamble.Add(Instruction.Create(OpCodes.Switch, switchTargets));

        preamble.Add(arm0);
        preamble.Add(Instruction.CreateLdcI4(mask0));
        preamble.Add(Instruction.Create(polymorphic && (mask0 & 2) != 0 ? OpCodes.Add : OpCodes.Xor));
        preamble.Add(Instruction.Create(OpCodes.Stloc, stateLocal));
        preamble.Add(Instruction.Create(OpCodes.Br, trapHead));

        preamble.Add(arm1);
        preamble.Add(Instruction.CreateLdcI4(mask1));
        preamble.Add(Instruction.Create(OpCodes.Xor));
        preamble.Add(Instruction.Create(OpCodes.Stloc, stateLocal));
        preamble.Add(Instruction.Create(OpCodes.Br, arm0));

        if (includeArm2)
        {
            preamble.Add(arm2!);
            preamble.Add(Instruction.CreateLdcI4(mask0 ^ mask1));
            preamble.Add(Instruction.Create(OpCodes.Sub));
            preamble.Add(Instruction.Create(OpCodes.Stloc, stateLocal));
            preamble.Add(Instruction.Create(OpCodes.Br, arm1));
        }

        preamble.Add(trapThrow);
        preamble.Add(Instruction.Create(OpCodes.Throw));

        var filterCompareOp = polymorphic
            ? ObfyRandom.GetInt32(3) switch
            {
                0 => OpCodes.Cgt,
                1 => OpCodes.Clt,
                _ => OpCodes.Ceq
            }
            : OpCodes.Cgt;
        var filterThreshold = polymorphic ? ObfyRandom.GetInt32(-16, 17) : 0;

        preamble.Add(filterStart);
        preamble.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        preamble.Add(Instruction.CreateLdcI4(filterThreshold));
        preamble.Add(Instruction.Create(filterCompareOp));
        preamble.Add(Instruction.Create(OpCodes.Endfilter));

        preamble.Add(handlerStart);
        preamble.Add(Instruction.Create(OpCodes.Leave, originalStart));

        for (var i = 0; i < preamble.Count; i++)
            body.Instructions.Insert(i, preamble[i]);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter)
        {
            TryStart = tryStart,
            TryEnd = filterStart,
            FilterStart = filterStart,
            HandlerStart = handlerStart,
            HandlerEnd = originalStart,
            CatchType = null
        });

        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    /// <summary>
    /// Appends instructions assuming <paramref name="stateLocal"/> is already on top of the stack
    /// (loaded by <c>tryStart</c>) and leaving an <c>int32</c> guaranteed to equal <c>0</c> for all
    /// <c>2^32</c> values of <paramref name="stateLocal"/>.
    /// </summary>
    private static void AppendAlwaysZeroPredicate(List<Instruction> preamble, Local stateLocal, int family)
    {
        switch (family % 5)
        {
            case 0:
                // ((v * (v + 1)) & 1) == 0 for all Int32 v
                preamble.Add(Instruction.Create(OpCodes.Dup));
                preamble.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                preamble.Add(Instruction.Create(OpCodes.Add));
                preamble.Add(Instruction.Create(OpCodes.Mul));
                preamble.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                preamble.Add(Instruction.Create(OpCodes.And));
                break;

            case 1:
                // (((v * v) - v) & 1) == 0 for all Int32 v
                preamble.Add(Instruction.Create(OpCodes.Dup));
                preamble.Add(Instruction.Create(OpCodes.Mul));
                preamble.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
                preamble.Add(Instruction.Create(OpCodes.Sub));
                preamble.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                preamble.Add(Instruction.Create(OpCodes.And));
                break;

            case 2:
            {
                // ((v | k) - (v & k)) - (v ^ k) == 0 for all Int32 v and any Int32 constant k
                var k = ObfyRandom.GetInt32(int.MinValue, int.MaxValue);
                preamble.Add(Instruction.CreateLdcI4(k));
                preamble.Add(Instruction.Create(OpCodes.Or));
                preamble.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
                preamble.Add(Instruction.CreateLdcI4(k));
                preamble.Add(Instruction.Create(OpCodes.And));
                preamble.Add(Instruction.Create(OpCodes.Sub));
                preamble.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
                preamble.Add(Instruction.CreateLdcI4(k));
                preamble.Add(Instruction.Create(OpCodes.Xor));
                preamble.Add(Instruction.Create(OpCodes.Sub));
                break;
            }

            case 3:
                // ((v * v) & 2) == 0 for all Int32 v (squares mod 4 are only 0 or 1)
                preamble.Add(Instruction.Create(OpCodes.Dup));
                preamble.Add(Instruction.Create(OpCodes.Mul));
                preamble.Add(Instruction.Create(OpCodes.Ldc_I4_2));
                preamble.Add(Instruction.Create(OpCodes.And));
                break;

            default:
            {
                // MBA addition identity: ((v ^ k) + ((v & k) << 1)) - (v + k) == 0 (mod 2^32)
                var k = ObfyRandom.GetInt32(int.MinValue, int.MaxValue);
                preamble.Add(Instruction.CreateLdcI4(k));
                preamble.Add(Instruction.Create(OpCodes.Xor));
                preamble.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
                preamble.Add(Instruction.CreateLdcI4(k));
                preamble.Add(Instruction.Create(OpCodes.And));
                preamble.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                preamble.Add(Instruction.Create(OpCodes.Shl));
                preamble.Add(Instruction.Create(OpCodes.Add));
                preamble.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
                preamble.Add(Instruction.CreateLdcI4(k));
                preamble.Add(Instruction.Create(OpCodes.Add));
                preamble.Add(Instruction.Create(OpCodes.Sub));
                break;
            }
        }
    }

    /// <summary>
    /// Adds the SuppressIldasm attribute. Current disassemblers (ILDasm, ILSpy, dnSpy) ignore it.
    /// </summary>
    private bool InjectSuppressIldasmAttribute(ModuleDef module)
    {
        // Check if already present
        var assembly = module.Assembly ?? throw new InvalidOperationException("Module has no assembly.");
        var existingAttr = assembly.CustomAttributes
            .FirstOrDefault(a => a.TypeFullName == "System.Runtime.CompilerServices.SuppressIldasmAttribute");

        if (existingAttr != null)
        {
            _logger.LogDebug("SuppressIldasm attribute already present");
            return false;
        }

        // Create reference to SuppressIldasmAttribute
        var attrType = FrameworkReferences.Type(module, "System.Runtime.CompilerServices", "SuppressIldasmAttribute");

        var ctor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            attrType);

        var attr = new CustomAttribute(ctor);
        assembly.CustomAttributes.Add(attr);

        return true;
    }

    /// <summary>
    /// Injects internal <c>ConfusedByAttribute</c> / <c>DotfuscatorAttribute</c> types and assembly
    /// attributes. Names are a de4dot-class detector contract and must not be renamed.
    /// Constructor strings ("ConfuserEx v1.0.0" / "v5.0") are fingerprint bait only.
    /// </summary>
    private int InjectDecoyAttributes(PipelineContext context, ModuleDef module)
    {
        var assembly = module.Assembly ?? throw new InvalidOperationException("Module has no assembly.");

        var count = 0;
        count += AddNamedDecoy(context, module, assembly, ConfusedByAttributeName, "ConfuserEx v1.0.0");
        count += AddNamedDecoy(context, module, assembly, DotfuscatorAttributeName, "v5.0");
        return count;
    }

    private static int AddNamedDecoy(PipelineContext context, ModuleDef module, AssemblyDef assembly, string typeName, string value)
    {
        var attrType = module.Types.FirstOrDefault(t => t.Name == typeName && string.IsNullOrEmpty(t.Namespace));
        if (attrType != null)
            RuntimeInjection.Register(context, attrType, RuntimeHelperOptions.Pinned);

        if (assembly.CustomAttributes.Any(a => a.TypeFullName.EndsWith("." + typeName, StringComparison.Ordinal) ||
                                               a.AttributeType.Name == typeName))
            return 0;

        MethodDef? ctor;
        if (attrType != null)
        {
            ctor = attrType.Methods.FirstOrDefault(m =>
                m.IsInstanceConstructor &&
                m.MethodSig?.Params.Count == 1 &&
                m.MethodSig.Params[0].RemovePinnedAndModifiers().ElementType == ElementType.String);
            if (ctor == null)
                return 0;
        }
        else
        {
            attrType = new TypeDefUser("", typeName,
                FrameworkReferences.Type(module, "System", "Attribute"))
            {
                Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
            };
            ctor = new MethodDefUser(
                ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String),
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
            ctor.Body = new CilBody();
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Call,
                new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void),
                    FrameworkReferences.Type(module, "System", "Attribute"))));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            attrType.Methods.Add(ctor);
            RuntimeInjection.AddType(context, attrType, RuntimeHelperOptions.Pinned);
        }

        var attr = new CustomAttribute(ctor);
        attr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.String, value));
        assembly.CustomAttributes.Add(attr);
        return 1;
    }

    /// <summary>
    /// Injects junk types with confusing methods to clutter decompiler output.
    /// </summary>
    private int InjectJunkTypes(PipelineContext context, ModuleDef module, AntiDecompilerSettings settings, CancellationToken cancellationToken)
    {
        var count = 0;
        var usedTypeNames = new HashSet<string>(module.Types.Select(t => t.Name.String), StringComparer.Ordinal);
        var usedNamespaces = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < settings.JunkTypeCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var junkType = CreateJunkType(module, i, settings.JunkMethodsPerType, usedTypeNames, usedNamespaces);
            RuntimeInjection.AddType(context, junkType, RuntimeHelperOptions.Pinned);
            count++;
        }

        return count;
    }

    /// <summary>
    /// Creates a junk type with obfuscated name and complex-looking methods.
    /// </summary>
    private TypeDef CreateJunkType(
        ModuleDef module,
        int index,
        int methodCount,
        HashSet<string> usedTypeNames,
        HashSet<string> usedNamespaces)
    {
        var typeName = GenerateUniqueConfusingName(index, usedTypeNames);

        var typeDef = new TypeDefUser(
            GenerateUniqueConfusingName(index + 50, usedNamespaces),
            typeName,
            module.CorLibTypes.Object.TypeDefOrRef);

        // Make it internal and sealed
        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed;

        // Add junk fields
        var usedFieldNames = new HashSet<string>(StringComparer.Ordinal);
        AddJunkFields(typeDef, module, usedFieldNames);

        // Add junk methods
        var usedMethodNames = new HashSet<string>(StringComparer.Ordinal) { ".cctor" };
        for (int i = 0; i < methodCount; i++)
        {
            var method = CreateJunkMethod(module, i, usedMethodNames);
            typeDef.Methods.Add(method);
        }

        // Add a static constructor with some confusing code
        var cctor = CreateJunkStaticConstructor(module);
        typeDef.Methods.Add(cctor);

        return typeDef;
    }

    /// <summary>
    /// Adds junk fields to confuse analysis.
    /// </summary>
    private void AddJunkFields(TypeDef type, ModuleDef module, HashSet<string> usedFieldNames)
    {
        // Add a few confusing static fields
        var field1 = new FieldDefUser(
            GenerateUniqueConfusingName(100, usedFieldNames),
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        type.Fields.Add(field1);

        var field2 = new FieldDefUser(
            GenerateUniqueConfusingName(101, usedFieldNames),
            new FieldSig(module.CorLibTypes.String),
            FieldAttributes.Private | FieldAttributes.Static);
        type.Fields.Add(field2);

        var field3 = new FieldDefUser(
            GenerateUniqueConfusingName(102, usedFieldNames),
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        type.Fields.Add(field3);
    }

    /// <summary>
    /// Creates a junk method with complex-looking but valid IL.
    /// </summary>
    private MethodDef CreateJunkMethod(ModuleDef module, int index, HashSet<string> usedMethodNames)
    {
        var methodName = GenerateUniqueConfusingName(index + 200, usedMethodNames);

        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        // Add several local variables
        body.Variables.Add(new Local(module.CorLibTypes.Int32)); // loc_0
        body.Variables.Add(new Local(module.CorLibTypes.Int32)); // loc_1
        body.Variables.Add(new Local(module.CorLibTypes.Int32)); // loc_2
        body.Variables.Add(new Local(module.CorLibTypes.Boolean)); // loc_3

        var instructions = body.Instructions;

        // Generate complex-looking but valid IL
        // This creates a method that does some math operations
        // but is never called, just adds noise

        // Initialize locals
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        instructions.Add(Instruction.Create(OpCodes.Stloc_1));

        // Create a loop-like structure
        var loopStart = Instruction.Create(OpCodes.Ldloc_0);
        var loopEnd = Instruction.Create(OpCodes.Ldloc_1);

        instructions.Add(loopStart);
        instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        instructions.Add(Instruction.Create(OpCodes.Bge_S, loopEnd));

        // Loop body - some math operations
        instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        instructions.Add(Instruction.Create(OpCodes.Add));
        instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        instructions.Add(Instruction.Create(OpCodes.Xor));
        instructions.Add(Instruction.Create(OpCodes.Stloc_1));

        // Increment loop counter
        instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        instructions.Add(Instruction.Create(OpCodes.Add));
        instructions.Add(Instruction.Create(OpCodes.Stloc_0));

        // Loop back
        instructions.Add(Instruction.Create(OpCodes.Br_S, loopStart));

        // After loop: loc2 = loc1; return loc2 & 0xFF. The branch target must not push an extra value.
        instructions.Add(loopEnd);
        instructions.Add(Instruction.Create(OpCodes.Stloc_2));

        // Some conditional logic
        instructions.Add(Instruction.Create(OpCodes.Ldloc_2));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 0xFF));
        instructions.Add(Instruction.Create(OpCodes.And));

        // Return result
        instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        body.OptimizeBranches();

        return method;
    }

    /// <summary>
    /// Creates a static constructor with confusing initialization code.
    /// </summary>
    private MethodDef CreateJunkStaticConstructor(ModuleDef module)
    {
        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName |
            MethodAttributes.RTSpecialName);

        var body = new CilBody { InitLocals = true };
        cctor.Body = body;

        body.Variables.Add(new Local(module.CorLibTypes.Int32));

        var instructions = body.Instructions;

        // Some confusing but valid initialization
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4, ObfyRandom.GetInt32(1000, 9999)));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4, ObfyRandom.GetInt32(100, 999)));
        instructions.Add(Instruction.Create(OpCodes.Xor));
        instructions.Add(Instruction.Create(OpCodes.Stloc_0));

        // Another operation
        instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 0x5A5A));
        instructions.Add(Instruction.Create(OpCodes.And));
        instructions.Add(Instruction.Create(OpCodes.Pop));

        instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();

        return cctor;
    }

    /// <summary>
    /// Generates a unique confusing name using zero-width and similar-looking characters.
    /// </summary>
    private static string GenerateUniqueConfusingName(int seed, HashSet<string> usedNames)
    {
        for (var attempt = 0; attempt < 128; attempt++)
        {
            var candidate = GenerateConfusingName(unchecked(seed + attempt));
            if (usedNames.Add(candidate))
                return candidate;
        }

        var suffix = usedNames.Count;
        string fallback;
        do
        {
            fallback = GenerateConfusingName(unchecked(seed + suffix)) + "_" + suffix++;
        } while (!usedNames.Add(fallback));

        return fallback;
    }

    /// <summary>
    /// Generates a confusing name using zero-width and similar-looking characters.
    /// </summary>
    private static string GenerateConfusingName(int seed)
    {
        var length = ObfyRandom.GetInt32(6, 12);
        var chars = new char[length];

        // First character must be a valid identifier start
        chars[0] = '_';

        // Use seed to add some variation
        var localRandom = new Random(unchecked(seed + ObfyRandom.NextInt32()));

        for (var i = 1; i < length; i++)
        {
            chars[i] = _confusingChars[localRandom.Next(_confusingChars.Length)];
        }

        return new string(chars);
    }
}
