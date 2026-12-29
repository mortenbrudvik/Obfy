using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.Utilities;

/// <summary>
/// Emits private static per-literal string decoder methods and XOR-split 32-bit constants
/// directly onto an injected runtime helper type without <see cref="OpCodes.Ldstr"/> or
/// external dependencies. Safe across all target frameworks (net461–net10.0, NativeAOT,
/// Unity IL2CPP, Blazor WASM) regardless of string encryption phase ordering.
/// </summary>
internal sealed class InlineStringEmitter
{
    private const int UnrollThreshold = 24;

    private readonly ModuleDef _module;
    private readonly TypeDef _ownerType;
    private readonly ITypeDefOrRef _charTypeRef;
    private readonly MemberRefUser _stringCharArrayCtor;
    private readonly Dictionary<string, MethodDef> _decoders = new(StringComparer.Ordinal);
    private int _nextId;

    public InlineStringEmitter(ModuleDef module, TypeDef ownerType)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(ownerType);
        _module = module;
        _ownerType = ownerType;
        _charTypeRef = FrameworkReferences.Type(module, "System", "Char");
        var stringTypeRef = FrameworkReferences.Type(module, "System", "String");
        _stringCharArrayCtor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Char)),
            stringTypeRef);
    }

    /// <summary>
    /// Gets or creates a private static <c>string &lt;dsN&gt;()</c> decoder method on the owning
    /// helper type that reconstructs <paramref name="value"/> from XOR/affine-masked UTF-16 code units.
    /// </summary>
    public MethodDef Emit(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_decoders.TryGetValue(value, out var existing))
            return existing;

        var method = CreateDecoderMethod(_nextId++, value);
        _ownerType.Methods.Add(method);
        _decoders[value] = method;
        return method;
    }

    /// <summary>
    /// Emits <c>ldc.i4 (value ^ mask); ldc.i4 mask; xor</c> using full <see cref="OpCodes.Ldc_I4"/>
    /// instructions and a per-build CSPRNG 32-bit mask, returning the first emitted instruction.
    /// </summary>
    public static Instruction EmitSplitInt32(CilBody body, int value)
    {
        ArgumentNullException.ThrowIfNull(body);
        var mask = NextMask(value);
        var first = Instruction.Create(OpCodes.Ldc_I4, value ^ mask);
        body.Instructions.Add(first);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, mask));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        return first;
    }

    /// <summary>
    /// Emits <c>ldc.i8 (value ^ mask); ldc.i8 mask; xor</c> using a per-build CSPRNG 64-bit mask so
    /// sensitive timestamps or constants never appear in plaintext IL.
    /// </summary>
    public static Instruction EmitSplitInt64(CilBody body, long value)
    {
        ArgumentNullException.ThrowIfNull(body);
        Span<byte> bytes = stackalloc byte[8];
        long mask;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            mask = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        }
        while (mask == 0L || mask == value || (value ^ mask) == 0L);

        var first = Instruction.Create(OpCodes.Ldc_I8, value ^ mask);
        body.Instructions.Add(first);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, mask));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        return first;
    }

    private MethodDef CreateDecoderMethod(int id, string value)
    {
        var method = new MethodDefUser(
            $"<ds{id}>",
            MethodSig.CreateStatic(_module.CorLibTypes.String),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody
        {
            InitLocals = true,
            KeepOldMaxStack = false,
            MaxStack = 8
        };
        method.Body = body;

        var len = value.Length;
        if (len == 0)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, _charTypeRef));
            body.Instructions.Add(Instruction.Create(OpCodes.Newobj, _stringCharArrayCtor));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            body.UpdateInstructionOffsets();
            return method;
        }

        var arrLocal = new Local(new SZArraySig(_module.CorLibTypes.Char));
        body.Variables.Add(arrLocal);

        var k0 = RandomNonZeroUInt16();
        var k1 = (ushort)(RandomNumberGenerator.GetInt32(0x10000) | 1);

        body.Instructions.Add(Instruction.CreateLdcI4(len));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, _charTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, arrLocal));

        var order = CreateShuffledOrder(len);
        if (len <= UnrollThreshold)
        {
            for (var p = 0; p < len; p++)
            {
                var idx = order[p];
                var mask = unchecked((ushort)(k0 + idx * k1));
                var encoded = (ushort)(value[idx] ^ mask);

                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(idx));
                body.Instructions.Add(Instruction.CreateLdcI4(encoded));
                body.Instructions.Add(Instruction.CreateLdcI4(k0));
                body.Instructions.Add(Instruction.CreateLdcI4(idx));
                body.Instructions.Add(Instruction.CreateLdcI4(k1));
                body.Instructions.Add(Instruction.Create(OpCodes.Mul));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_U2));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));
            }
        }
        else
        {
            var iLocal = new Local(_module.CorLibTypes.Int32);
            body.Variables.Add(iLocal);

            for (var p = 0; p < len; p++)
            {
                var idx = order[p];
                var mask = unchecked((ushort)(k0 + idx * k1));
                var encoded = (ushort)(value[idx] ^ mask);

                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(idx));
                body.Instructions.Add(Instruction.CreateLdcI4(encoded));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));
            }

            var loopHead = Instruction.Create(OpCodes.Ldloc, arrLocal);
            var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);

            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

            body.Instructions.Add(loopHead);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U2));
            body.Instructions.Add(Instruction.CreateLdcI4(k0));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            body.Instructions.Add(Instruction.CreateLdcI4(k1));
            body.Instructions.Add(Instruction.Create(OpCodes.Mul));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_U2));
            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));

            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

            body.Instructions.Add(loopCheck);
            body.Instructions.Add(Instruction.CreateLdcI4(len));
            body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopHead));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, _stringCharArrayCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static int NextMask(int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        int mask;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            mask = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        }
        while (mask is >= -128 and <= 127 || (value ^ mask) is >= -128 and <= 127 || mask == value);

        return mask;
    }

    private static ushort RandomNonZeroUInt16()
    {
        ushort value;
        do
        {
            value = (ushort)RandomNumberGenerator.GetInt32(0x10000);
        }
        while (value == 0);
        return value;
    }

    private static int[] CreateShuffledOrder(int length)
    {
        var order = new int[length];
        for (var i = 0; i < length; i++)
            order[i] = i;

        for (var i = length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        return order;
    }
}
