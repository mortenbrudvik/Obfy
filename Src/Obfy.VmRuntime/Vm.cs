using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Obfy.Core.Virtualization;

namespace Obfy.Runtime;

public static class Vm
{
    const int LocalSlots = 256;
    const int StackSlots = 64;
    const int InitialFrames = 4;

    // VM frames live on the heap (about 7.7 KB each), so runaway recursion would exhaust memory long
    // before the CLR would overflow its stack. Real programs stay far below this depth.
    // Set in Init: the importer replaces this type's static constructor, so an initializer would be lost.
    const int DefaultMaxCallDepth = 100000;
    internal static int MaxCallDepth;

    static byte[] _code = Array.Empty<byte>();
    static int[] _starts = Array.Empty<int>();
    static byte[] _opMap = Array.Empty<byte>();
    static byte[] _xorKey = Array.Empty<byte>();
    static byte[] _localCounts = Array.Empty<byte>();
    static byte[] _maxStacks = Array.Empty<byte>();
    static int _idMask;
    static ConcurrentDictionary<int, string> _strings = new ConcurrentDictionary<int, string>();
    // Member tables are filled on first use: slot i is resolved through ResolveX(i) the first time the
    // bytecode names it, so a member that cannot be resolved (an optional dependency that is not
    // installed) fails only the methods that use it instead of the whole VM.
    static MethodBase?[] _methods = Array.Empty<MethodBase?>();
    static FieldInfo?[] _fields = Array.Empty<FieldInfo?>();
    static Type?[] _types = Array.Empty<Type?>();
    static Type?[] _returnTypes = Array.Empty<Type?>();
    static Type?[] _argumentTypes = Array.Empty<Type?>();
    static int[] _argumentCounts = Array.Empty<int>();
    static int[] _argumentOffsets = Array.Empty<int>();

    enum VmType : byte { I4, I8, R4, R8, O }

    struct VmValue
    {
        public VmType Type;
        public long Bits;
        public object Ref;
    }

    struct Frame
    {
        public int MethodId;
        public int Ip;
        public VmValue[] Args;
        public VmValue[] Locals;
        public VmValue[] Stack;
        public int Sp;
    }

    public static object Run(int id, object[] args)
    {
        id ^= _idMask;
        if (_xorKey.Length == 0)
            throw Fault("invalid xor key");
        if (id < 0 || id >= _starts.Length)
            throw Fault("invalid method id");
        if (args == null)
            args = new object[0];

        var frames = new Frame[InitialFrames];
        var depth = 0;
        frames[0] = CreateFrame(id, args);

        while (depth >= 0)
        {
            ref var f = ref frames[depth];
            var op = Fetch(ref f);
            switch (op)
            {
                case (byte)VmOp.LdcI4:
                    Push(ref f, I4(ReadI32(ref f)));
                    break;
                case (byte)VmOp.LdcI8:
                    Push(ref f, I8(ReadI64(ref f)));
                    break;
                case (byte)VmOp.LdcR4:
                    Push(ref f, new VmValue { Type = VmType.R4, Bits = ReadI32(ref f) });
                    break;
                case (byte)VmOp.LdcR8:
                    Push(ref f, new VmValue { Type = VmType.R8, Bits = ReadI64(ref f) });
                    break;
                case (byte)VmOp.Ldnull:
                    Push(ref f, O(null!));
                    break;
                case (byte)VmOp.Ldstr:
                    Push(ref f, O(ReadUtf8(ref f)));
                    break;
                case (byte)VmOp.Ldarg:
                    Push(ref f, Arg(ref f, ReadU8(ref f)));
                    break;
                case (byte)VmOp.Starg:
                    SetArg(ref f, ReadU8(ref f), Pop(ref f));
                    break;
                case (byte)VmOp.Ldloc:
                    Push(ref f, Loc(ref f, ReadU8(ref f)));
                    break;
                case (byte)VmOp.Stloc:
                    SetLoc(ref f, ReadU8(ref f), Pop(ref f));
                    break;
                case (byte)VmOp.Dup:
                    Dup(ref f);
                    break;
                case (byte)VmOp.Pop:
                    Pop(ref f);
                    break;
                case (byte)VmOp.Add:
                case (byte)VmOp.Sub:
                case (byte)VmOp.Mul:
                case (byte)VmOp.Div:
                case (byte)VmOp.Rem:
                case (byte)VmOp.DivUn:
                case (byte)VmOp.RemUn:
                case (byte)VmOp.And:
                case (byte)VmOp.Or:
                case (byte)VmOp.Xor:
                    Bin(ref f, op);
                    break;
                case (byte)VmOp.Not:
                    UnaryNot(ref f);
                    break;
                case (byte)VmOp.Neg:
                    UnaryNeg(ref f);
                    break;
                case (byte)VmOp.Shl:
                case (byte)VmOp.Shr:
                case (byte)VmOp.ShrUn:
                    Shift(ref f, op);
                    break;
                case (byte)VmOp.ConvI4:
                case (byte)VmOp.ConvI8:
                case (byte)VmOp.ConvR4:
                case (byte)VmOp.ConvR8:
                case (byte)VmOp.ConvU4:
                case (byte)VmOp.ConvU8:
                    Conv(ref f, op);
                    break;
                case (byte)VmOp.Ceq:
                case (byte)VmOp.Cgt:
                case (byte)VmOp.CgtUn:
                case (byte)VmOp.Clt:
                case (byte)VmOp.CltUn:
                    Compare(ref f, op);
                    break;
                case (byte)VmOp.Br:
                    Branch(ref f, ReadU16(ref f));
                    break;
                case (byte)VmOp.Brtrue:
                    CondBranch(ref f, IsTrue(Pop(ref f)));
                    break;
                case (byte)VmOp.Brfalse:
                    CondBranch(ref f, !IsTrue(Pop(ref f)));
                    break;
                case (byte)VmOp.Beq:
                    BinBranch(ref f, Equal(PopPair(ref f, out var beqR), beqR));
                    break;
                case (byte)VmOp.Bne:
                    BinBranch(ref f, !Equal(PopPair(ref f, out var bneR), bneR));
                    break;
                case (byte)VmOp.Blt:
                    BinBranch(ref f, Less(PopPair(ref f, out var bltR), bltR, unsigned: false));
                    break;
                case (byte)VmOp.Ble:
                    BinBranch(ref f, LessOrEqual(PopPair(ref f, out var bleR), bleR, unsigned: false));
                    break;
                case (byte)VmOp.Bgt:
                    BinBranch(ref f, Greater(PopPair(ref f, out var bgtR), bgtR, unsigned: false));
                    break;
                case (byte)VmOp.Bge:
                    BinBranch(ref f, GreaterOrEqual(PopPair(ref f, out var bgeR), bgeR, unsigned: false));
                    break;
                case (byte)VmOp.BltUn:
                    BinBranch(ref f, Less(PopPair(ref f, out var bltuR), bltuR, unsigned: true));
                    break;
                case (byte)VmOp.BleUn:
                    BinBranch(ref f, LessOrEqual(PopPair(ref f, out var bleuR), bleuR, unsigned: true));
                    break;
                case (byte)VmOp.BgtUn:
                    BinBranch(ref f, Greater(PopPair(ref f, out var bgtuR), bgtuR, unsigned: true));
                    break;
                case (byte)VmOp.BgeUn:
                    BinBranch(ref f, GreaterOrEqual(PopPair(ref f, out var bgeuR), bgeuR, unsigned: true));
                    break;
                case (byte)VmOp.Newobj:
                    NewObj(ref f);
                    break;
                case (byte)VmOp.Call:
                case (byte)VmOp.Callvirt:
                    Call(ref f);
                    break;
                case (byte)VmOp.CallVm:
                    CallVm(ref frames, ref depth);
                    break;
                case (byte)VmOp.Ldfld:
                    LdFld(ref f, isStatic: false);
                    break;
                case (byte)VmOp.Stfld:
                    StFld(ref f, isStatic: false);
                    break;
                case (byte)VmOp.Ldsfld:
                    LdFld(ref f, isStatic: true);
                    break;
                case (byte)VmOp.Stsfld:
                    StFld(ref f, isStatic: true);
                    break;
                case (byte)VmOp.Box:
                    Box(ref f);
                    break;
                case (byte)VmOp.UnboxAny:
                    UnboxAny(ref f);
                    break;
                case (byte)VmOp.Castclass:
                    CastObj(ref f, throwOnFail: true);
                    break;
                case (byte)VmOp.Isinst:
                    CastObj(ref f, throwOnFail: false);
                    break;
                case (byte)VmOp.Newarr:
                    Newarr(ref f);
                    break;
                case (byte)VmOp.Ldlen:
                    Ldlen(ref f);
                    break;
                case (byte)VmOp.LdelemI4:
                case (byte)VmOp.LdelemI8:
                case (byte)VmOp.LdelemR4:
                case (byte)VmOp.LdelemR8:
                case (byte)VmOp.LdelemRef:
                    Ldelem(ref f);
                    break;
                case (byte)VmOp.StelemI4:
                case (byte)VmOp.StelemI8:
                case (byte)VmOp.StelemR4:
                case (byte)VmOp.StelemR8:
                case (byte)VmOp.StelemRef:
                    Stelem(ref f);
                    break;
                case (byte)VmOp.Throw:
                    DoThrow(ref f);
                    break;
                case (byte)VmOp.Switch:
                    DoSwitch(ref f);
                    break;
                case (byte)VmOp.Ret:
                {
                    var boxed = DoRet(ref frames, ref depth, out var done);
                    if (done)
                        return boxed;
                    break;
                }
                default:
                    throw Fault("invalid opcode");
            }
        }

        throw Fault("missing ret");
    }

    internal static void Init(
        byte[] code,
        int[] starts,
        byte[] opMap,
        byte[] xorKey,
        int methodCount,
        int fieldCount,
        int typeCount,
        int[] argumentCounts,
        byte[] localCounts,
        byte[] maxStacks,
        byte opMapMask,
        byte xorKeyMask,
        int idMask)
    {
        if (code == null) throw new ArgumentNullException(nameof(code));
        if (starts == null) throw new ArgumentNullException(nameof(starts));
        if (opMap == null) throw new ArgumentNullException(nameof(opMap));
        if (xorKey == null) throw new ArgumentNullException(nameof(xorKey));
        if (argumentCounts == null) throw new ArgumentNullException(nameof(argumentCounts));
        if (localCounts == null) throw new ArgumentNullException(nameof(localCounts));
        if (maxStacks == null) throw new ArgumentNullException(nameof(maxStacks));
        if (xorKey.Length != 8)
            throw new ArgumentException("xorKey must be 8 bytes.", nameof(xorKey));
        if (opMap.Length != 256)
            throw new ArgumentException("opMap must be 256 bytes.", nameof(opMap));
        if (methodCount < 0 || fieldCount < 0 || typeCount < 0)
            throw new ArgumentException("member counts cannot be negative.");
        if (argumentCounts.Length != starts.Length)
            throw new ArgumentException("argumentCounts length must match starts.", nameof(argumentCounts));
        if (localCounts.Length != starts.Length)
            throw new ArgumentException("localCounts length must match starts.", nameof(localCounts));
        if (maxStacks.Length != starts.Length)
            throw new ArgumentException("maxStacks length must match starts.", nameof(maxStacks));
        for (var i = 0; i < starts.Length; i++)
        {
            if (starts[i] < 0 || starts[i] > code.Length)
                throw new ArgumentException("starts are out of range.", nameof(starts));
            if (i > 0 && starts[i] <= starts[i - 1])
                throw new ArgumentException("starts must be strictly increasing.", nameof(starts));
        }

        var unmaskedOpMap = new byte[opMap.Length];
        for (var i = 0; i < opMap.Length; i++)
            unmaskedOpMap[i] = (byte)(opMap[i] ^ (byte)(opMapMask ^ (i * 31)));

        var unmaskedXorKey = new byte[xorKey.Length];
        for (var i = 0; i < xorKey.Length; i++)
            unmaskedXorKey[i] = (byte)(xorKey[i] ^ (byte)(xorKeyMask ^ (i * 17)));

        _code = code;
        _starts = starts;
        _opMap = unmaskedOpMap;
        _xorKey = unmaskedXorKey;
        _localCounts = localCounts;
        _maxStacks = maxStacks;
        _idMask = idMask;
        _strings = new ConcurrentDictionary<int, string>();
        _methods = new MethodBase?[methodCount];
        _fields = new FieldInfo?[fieldCount];
        _types = new Type?[typeCount];
        _returnTypes = new Type?[starts.Length];
        _argumentCounts = argumentCounts;
        MaxCallDepth = DefaultMaxCallDepth;
        var offsets = new int[argumentCounts.Length];
        var total = 0;
        for (var i = 0; i < argumentCounts.Length; i++)
        {
            if (argumentCounts[i] < 0)
                throw new ArgumentException("argumentCounts cannot be negative.", nameof(argumentCounts));
            offsets[i] = total;
            total += argumentCounts[i];
        }

        _argumentTypes = new Type?[total];
        _argumentOffsets = offsets;
    }

    static VmValue[] AllocateLocals(int id)
    {
        var localCount = (uint)id < (uint)_localCounts.Length ? (int)_localCounts[id] : LocalSlots;
        if (localCount == 255)
            localCount = LocalSlots;
        return localCount > 0 ? new VmValue[localCount] : Array.Empty<VmValue>();
    }

    static VmValue[] AllocateStack(int id)
    {
        var maxStack = (uint)id < (uint)_maxStacks.Length ? (int)_maxStacks[id] : StackSlots;
        return new VmValue[Math.Max(1, maxStack)];
    }

    static Frame CreateFrame(int id, object[] args)
    {
        var vmArgs = new VmValue[args.Length];
        var count = id < _argumentCounts.Length ? _argumentCounts[id] : 0;
        var offset = id < _argumentOffsets.Length ? _argumentOffsets[id] : 0;
        for (var i = 0; i < args.Length; i++)
        {
            vmArgs[i] = i < count
                ? FromClr(args[i], ArgumentTypeAt(offset + i))
                : UnboxArg(args[i]);
        }
        return new Frame
        {
            MethodId = id,
            Ip = _starts[id],
            Args = vmArgs,
            Locals = AllocateLocals(id),
            Stack = AllocateStack(id),
            Sp = 0
        };
    }

    static VmValue UnboxArg(object arg)
    {
        if (arg == null)
            return O(null!);
        var type = arg.GetType();
        if (type.IsEnum)
            arg = Convert.ChangeType(arg, Enum.GetUnderlyingType(type));
        switch (Type.GetTypeCode(arg.GetType()))
        {
            case TypeCode.Boolean:
                return I4((bool)arg ? 1 : 0);
            case TypeCode.Char:
                return I4((char)arg);
            case TypeCode.SByte:
                return I4((sbyte)arg);
            case TypeCode.Byte:
                return I4((byte)arg);
            case TypeCode.Int16:
                return I4((short)arg);
            case TypeCode.UInt16:
                return I4((ushort)arg);
            case TypeCode.Int32:
                return I4((int)arg);
            case TypeCode.UInt32:
                return I4(unchecked((int)(uint)arg));
            case TypeCode.Int64:
                return I8((long)arg);
            case TypeCode.UInt64:
                return I8(unchecked((long)(ulong)arg));
            case TypeCode.Single:
                return R4((float)arg);
            case TypeCode.Double:
                return R8((double)arg);
            default:
                return O(arg);
        }
    }

    /// <summary>
    /// Loads a CLR value into a slot of the IL type. Reference slots keep the
    /// boxed object, so a boxed int in an <c>object</c> parameter, field, array
    /// element, or call return stays a reference.
    /// </summary>
    static VmValue FromClr(object? value, Type? expected)
    {
        if (value == null || expected == null)
            return O(value!);

        if (expected.IsByRef || expected.IsPointer)
            expected = expected.GetElementType() ?? expected;

        if (!expected.IsValueType)
            return O(value);

        var nullable = Nullable.GetUnderlyingType(expected);
        if (nullable != null)
            return FromClr(value, nullable);

        if (expected.IsEnum)
            value = Convert.ChangeType(value, Enum.GetUnderlyingType(expected));

        return CoerceFloatSlot(UnboxArg(value), expected);
    }

    static VmValue CoerceFloatSlot(VmValue v, VmType slotType)
    {
        if (slotType == VmType.R8 && v.Type == VmType.R4)
            return R8(ToDouble(v));
        if (slotType == VmType.R4 && v.Type == VmType.R8)
            return R4(ToFloat(v));
        return v;
    }

    static VmValue CoerceFloatSlot(VmValue v, Type expected)
    {
        if (expected == typeof(double))
            return CoerceFloatSlot(v, VmType.R8);
        if (expected == typeof(float))
            return CoerceFloatSlot(v, VmType.R4);
        return v;
    }

    static void WidenFloatPair(ref VmValue l, ref VmValue r)
    {
        if (l.Type == VmType.R4 && r.Type == VmType.R8)
            l = R8(ToDouble(l));
        else if (l.Type == VmType.R8 && r.Type == VmType.R4)
            r = R8(ToDouble(r));
    }

    static long RequireIntBits(VmValue v)
    {
        if (v.Type is not (VmType.I4 or VmType.I8))
            throw Fault("type mismatch");
        return v.Bits;
    }

    static object BoxReturn(VmValue v, Type rt)
    {
        if (rt == null || rt == typeof(void))
            return null!;
        switch (Type.GetTypeCode(rt))
        {
            case TypeCode.Boolean:
                return ((int)RequireIntBits(v)) != 0;
            case TypeCode.Char:
                return (char)(int)RequireIntBits(v);
            case TypeCode.SByte:
                return (sbyte)(int)RequireIntBits(v);
            case TypeCode.Byte:
                return (byte)(int)RequireIntBits(v);
            case TypeCode.Int16:
                return (short)(int)RequireIntBits(v);
            case TypeCode.UInt16:
                return (ushort)(int)RequireIntBits(v);
            case TypeCode.Int32:
                return (int)RequireIntBits(v);
            case TypeCode.UInt32:
                return unchecked((uint)(int)RequireIntBits(v));
            case TypeCode.Int64:
                return RequireIntBits(v);
            case TypeCode.UInt64:
                return unchecked((ulong)RequireIntBits(v));
            case TypeCode.Single:
                return ToFloat(v);
            case TypeCode.Double:
                return ToDouble(v);
            default:
                if (v.Type != VmType.O)
                    throw Fault("type mismatch");
                return v.Ref;
        }
    }

    static object DoRet(ref Frame[] frames, ref int depth, out bool done)
    {
        ref var f = ref frames[depth];
        var id = f.MethodId;
        if (id < 0 || id >= _returnTypes.Length)
            throw Fault("invalid method id");
        var rt = ReturnTypeAt(id);
        var isVoid = rt == null || rt == typeof(void);
        VmValue value = default;
        if (!isVoid)
            value = Pop(ref f);
        depth--;
        if (depth < 0)
        {
            done = true;
            return isVoid ? null! : BoxReturn(value, rt!);
        }

        if (!isVoid)
            Push(ref frames[depth], CoerceFloatSlot(value, rt!));
        done = false;
        return null!;
    }

    static void NewObj(ref Frame f)
    {
        var method = ReadMethod(ref f);
        var args = PopArgs(ref f, method.GetParameters());
        Push(ref f, FromClr(Invoke(method, null!, args), method.DeclaringType!));
    }

    static void Call(ref Frame f)
    {
        var method = ReadMethod(ref f);
        var args = PopArgs(ref f, method.GetParameters());
        object target = null!;
        if (!method.IsStatic)
        {
            target = ToClr(Pop(ref f), method.DeclaringType!);
            if (target == null)
                throw new NullReferenceException();
        }

        var result = Invoke(method, target, args);
        var info = method as MethodInfo;
        if (info == null || info.ReturnType == typeof(void))
            return;
        Push(ref f, FromClr(result!, info.ReturnType));
    }

    static void CallVm(ref Frame[] frames, ref int depth)
    {
        ref var f = ref frames[depth];
        var id = ReadU16(ref f);
        var argc = ReadU8(ref f);
        if (id < 0 || id >= _starts.Length)
            throw Fault("invalid method id");
        var args = new VmValue[argc];
        var count = id < _argumentCounts.Length ? _argumentCounts[id] : 0;
        var offset = id < _argumentOffsets.Length ? _argumentOffsets[id] : 0;
        for (var i = argc - 1; i >= 0; i--)
        {
            var arg = Pop(ref f);
            if (i < count)
                arg = CoerceFloatSlot(arg, ArgumentTypeAt(offset + i));
            args[i] = arg;
        }

        var next = depth + 1;
        if (next >= MaxCallDepth)
            throw new InsufficientExecutionStackException("Obfy VM: call depth limit exceeded");
        if (next >= frames.Length)
        {
            var grown = new Frame[frames.Length * 2];
            Array.Copy(frames, grown, frames.Length);
            frames = grown;
        }

        frames[next] = new Frame
        {
            MethodId = id,
            Ip = _starts[id],
            Args = args,
            Locals = AllocateLocals(id),
            Stack = AllocateStack(id),
            Sp = 0
        };
        depth = next;
    }

    static void Box(ref Frame f)
    {
        var type = ReadType(ref f);
        var v = Pop(ref f);
        Push(ref f, O(type.IsValueType ? ToClr(v, type) : v.Ref!));
    }

    static void UnboxAny(ref Frame f)
    {
        var type = ReadType(ref f);
        var v = Pop(ref f);
        if (v.Type != VmType.O)
            throw Fault("type mismatch");
        if (type.IsValueType)
        {
            if (v.Ref == null)
                throw new NullReferenceException();
            if (!type.IsInstanceOfType(v.Ref) && !SameUnderlyingType(v.Ref.GetType(), type))
                throw new InvalidCastException();
            Push(ref f, FromClr(v.Ref, type));
            return;
        }

        Push(ref f, O(CastRef(v.Ref, type, throwOnFail: true)));
    }

    /// <summary>
    /// The CLR unboxes an enum as its underlying type and the reverse, and between enums of the
    /// same underlying type (<c>(int)(object)color</c>, <c>(Color)(object)2</c>).
    /// </summary>
    static bool SameUnderlyingType(Type boxed, Type target)
    {
        if (!boxed.IsEnum && !target.IsEnum)
            return false;
        if (!(boxed.IsEnum || boxed.IsPrimitive) || !(target.IsEnum || target.IsPrimitive))
            return false;
        return UnderlyingOrSelf(boxed) == UnderlyingOrSelf(target);
    }

    static Type UnderlyingOrSelf(Type type) => type.IsEnum ? Enum.GetUnderlyingType(type) : type;

    static void CastObj(ref Frame f, bool throwOnFail)
    {
        var type = ReadType(ref f);
        var v = Pop(ref f);
        if (v.Type != VmType.O)
            throw Fault("type mismatch");
        Push(ref f, O(CastRef(v.Ref, type, throwOnFail)));
    }

    static object CastRef(object obj, Type type, bool throwOnFail)
    {
        if (obj == null)
            return null!;
        if (type.IsInstanceOfType(obj))
            return obj;
        if (throwOnFail)
            throw new InvalidCastException();
        return null!;
    }

    static void Newarr(ref Frame f)
    {
        var type = ReadType(ref f);
        var len = ToI4(Pop(ref f));
        if (len < 0)
            throw new OverflowException();
        Push(ref f, O(Array.CreateInstance(type, len)));
    }

    static void Ldlen(ref Frame f)
    {
        Push(ref f, I4(RequireArray(Pop(ref f)).Length));
    }

    static void Ldelem(ref Frame f)
    {
        var index = ToI4(Pop(ref f));
        var arr = RequireArray(Pop(ref f));
        var elemType = arr.GetType().GetElementType();
        Push(ref f, FromClr(arr.GetValue(index), elemType));
    }

    static void Stelem(ref Frame f)
    {
        var value = Pop(ref f);
        var index = ToI4(Pop(ref f));
        var arr = RequireArray(Pop(ref f));
        var elemType = arr.GetType().GetElementType();
        if (elemType == null)
            throw Fault("type mismatch");
        var stored = ToClr(value, elemType);
        try
        {
            arr.SetValue(stored, index);
        }
        catch (InvalidCastException)
        {
            throw new ArrayTypeMismatchException();
        }
    }

    static void DoThrow(ref Frame f)
    {
        var v = Pop(ref f);
        if (v.Type != VmType.O)
            throw Fault("type mismatch");
        if (v.Ref == null)
            throw new NullReferenceException();
        var ex = v.Ref as Exception;
        if (ex == null)
            throw Fault("type mismatch");
        ExceptionDispatchInfo.Capture(ex).Throw();
    }

    static Array RequireArray(VmValue v)
    {
        if (v.Type == VmType.O && v.Ref == null)
            throw new NullReferenceException();
        var arr = v.Ref as Array;
        if (v.Type != VmType.O || arr == null)
            throw Fault("type mismatch");
        return arr;
    }

    static void LdFld(ref Frame f, bool isStatic)
    {
        var field = ReadField(ref f);
        object receiver = null!;
        if (!isStatic)
        {
            receiver = ToClr(Pop(ref f), field.DeclaringType!);
            if (receiver == null)
                throw new NullReferenceException();
        }

        Push(ref f, FromClr(field.GetValue(receiver), field.FieldType));
    }

    static void StFld(ref Frame f, bool isStatic)
    {
        var field = ReadField(ref f);
        var value = ToClr(Pop(ref f), field.FieldType);
        object receiver = null!;
        if (!isStatic)
        {
            receiver = ToClr(Pop(ref f), field.DeclaringType!);
            if (receiver == null)
                throw new NullReferenceException();
        }

        field.SetValue(receiver, value);
    }

    static object[] PopArgs(ref Frame f, ParameterInfo[] parameters)
    {
        var args = new object[parameters.Length];
        for (var i = parameters.Length - 1; i >= 0; i--)
            args[i] = ToClr(Pop(ref f), parameters[i].ParameterType!);
        return args;
    }

    static MethodBase ReadMethod(ref Frame f)
    {
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_methods.Length)
            throw Fault("invalid method");
        var method = _methods[index];
        if (method == null)
        {
            method = ResolveMethod(index);
            if (method == null)
                throw Fault("invalid method");
            _methods[index] = method;
        }

        return method;
    }

    static FieldInfo ReadField(ref Frame f)
    {
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_fields.Length)
            throw Fault("invalid field");
        var field = _fields[index];
        if (field == null)
        {
            field = ResolveField(index);
            if (field == null)
                throw Fault("invalid field");
            _fields[index] = field;
        }

        return field;
    }

    static Type ReadType(ref Frame f)
    {
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_types.Length)
            throw Fault("invalid type");
        var type = _types[index];
        if (type == null)
        {
            type = ResolveType(index);
            if (type == null)
                throw Fault("invalid type");
            _types[index] = type;
        }

        return type;
    }

    static Type ReturnTypeAt(int id)
    {
        var type = _returnTypes[id];
        if (type == null)
        {
            type = ResolveReturnType(id);
            if (type == null)
                throw Fault("invalid type");
            _returnTypes[id] = type;
        }

        return type;
    }

    static Type ArgumentTypeAt(int index)
    {
        var type = _argumentTypes[index];
        if (type == null)
        {
            type = ResolveArgumentType(index);
            if (type == null)
                throw Fault("invalid type");
            _argumentTypes[index] = type;
        }

        return type;
    }

    // The five resolvers below are placeholders. The importer replaces each body with a switch over
    // one tiny helper per member, and each helper holds the ldtoken for exactly that member. The CLR
    // resolves a token when it compiles the method holding it, so keeping every ldtoken in its own
    // method confines a missing dependency to the use of that member. A table with no entries keeps
    // the placeholder, which resolves nothing.
    static MethodBase? ResolveMethod(int index) => null;
    static FieldInfo? ResolveField(int index) => null;
    static Type? ResolveType(int index) => null;
    static Type? ResolveReturnType(int index) => null;
    static Type? ResolveArgumentType(int index) => null;

    static object Invoke(MethodBase method, object target, object[] args)
    {
        try
        {
            var ctor = method as ConstructorInfo;
            if (ctor != null)
                return ctor.Invoke(args)!;
            return method.Invoke(target, args)!;
        }
        catch (TargetInvocationException ex)
        {
            var inner = ex.InnerException;
            if (inner == null)
                throw;
            ExceptionDispatchInfo.Capture(inner).Throw();
            return null!;
        }
        catch (TargetException) when (target == null)
        {
            throw new NullReferenceException();
        }
    }

    static object ToClr(VmValue v, Type expected)
    {
        if (expected == null)
            throw Fault("invalid type");
        if (expected.IsEnum)
        {
            if (v.Type is not (VmType.I4 or VmType.I8))
                throw Fault("type mismatch");
            if (v.Type == VmType.I8)
                return Enum.ToObject(expected, v.Bits);
            return Enum.ToObject(expected, (int)v.Bits);
        }
        if (!expected.IsPrimitive)
        {
            if (v.Type != VmType.O)
                throw Fault("type mismatch");
            return v.Ref!;
        }
        var boxed = BoxReturn(v, expected);
        if (boxed == null)
            throw Fault("type mismatch");
        return Convert.ChangeType(boxed, expected)!;
    }

    static byte Fetch(ref Frame f)
    {
        var ip = f.Ip;
        var start = _starts[f.MethodId];
        var end = MethodEnd(f.MethodId);
        if (ip < start || ip >= end)
            throw Fault("unexpected end of code");
        var idx = (byte)(_code[ip] ^ KeyByte(ip, start));
        f.Ip = ip + 1;
        if (idx >= _opMap.Length)
            throw Fault("invalid opcode");
        var mapped = _opMap[idx];
        if (mapped == 0xFF)
            throw Fault("invalid opcode");
        return mapped;
    }

    static int MethodEnd(int id) =>
        id + 1 < _starts.Length ? _starts[id + 1] : _code.Length;

    static byte KeyByte(int ip, int methodStart)
    {
        unchecked
        {
            uint h = ((uint)ip * 0x9E3779B9u)
                   ^ ((uint)methodStart * 0x85EBCA6Bu)
                   ^ (uint)(_xorKey[ip & 7]
                          | (_xorKey[(ip + 3) & 7] << 8)
                          | (_xorKey[(ip + 5) & 7] << 16)
                          | (_xorKey[(ip + 7) & 7] << 24));
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            return (byte)(_xorKey[ip & 7] ^ (h & 0xFFu));
        }
    }

    static byte ReadU8(ref Frame f)
    {
        var ip = f.Ip;
        var start = _starts[f.MethodId];
        if (ip < start || ip >= MethodEnd(f.MethodId))
            throw Fault("unexpected end of code");
        var b = (byte)(_code[ip] ^ KeyByte(ip, start));
        f.Ip = ip + 1;
        return b;
    }

    static int ReadU16(ref Frame f)
    {
        var b0 = ReadU8(ref f);
        var b1 = ReadU8(ref f);
        return b0 | (b1 << 8);
    }

    static int ReadI32(ref Frame f)
    {
        var b0 = ReadU8(ref f);
        var b1 = ReadU8(ref f);
        var b2 = ReadU8(ref f);
        var b3 = ReadU8(ref f);
        return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
    }

    static long ReadI64(ref Frame f)
    {
        var lo = (uint)ReadI32(ref f);
        var hi = (uint)ReadI32(ref f);
        return (long)lo | ((long)hi << 32);
    }

    static string ReadUtf8(ref Frame f)
    {
        var ip = f.Ip;
        var len = ReadU16(ref f);
        var end = MethodEnd(f.MethodId);
        if (f.Ip + len > end)
            throw Fault("unexpected end of code");
        if (_strings.TryGetValue(ip, out var cached))
        {
            f.Ip += len;
            return cached;
        }

        var bytes = new byte[len];
        for (var i = 0; i < len; i++)
            bytes[i] = ReadU8(ref f);
        var text = string.Intern(Encoding.UTF8.GetString(bytes));
        _strings.TryAdd(ip, text);
        return text;
    }

    static void Push(ref Frame f, VmValue v)
    {
        if (f.Sp >= f.Stack.Length)
            throw Fault("stack overflow");
        f.Stack[f.Sp] = v;
        f.Sp++;
    }

    static VmValue Pop(ref Frame f)
    {
        if (f.Sp <= 0)
            throw Fault("stack underflow");
        f.Sp--;
        return f.Stack[f.Sp];
    }

    static VmValue PopPair(ref Frame f, out VmValue right)
    {
        right = Pop(ref f);
        return Pop(ref f);
    }

    static void Dup(ref Frame f)
    {
        if (f.Sp <= 0)
            throw Fault("stack underflow");
        Push(ref f, f.Stack[f.Sp - 1]);
    }

    static VmValue Arg(ref Frame f, int index)
    {
        if ((uint)index >= (uint)f.Args.Length)
            throw Fault("argument index out of range");
        return f.Args[index];
    }

    static void SetArg(ref Frame f, int index, VmValue value)
    {
        if ((uint)index >= (uint)f.Args.Length)
            throw Fault("argument index out of range");
        var count = (uint)f.MethodId < (uint)_argumentCounts.Length ? _argumentCounts[f.MethodId] : 0;
        var coerced = index < count
            ? CoerceFloatSlot(value, ArgumentTypeAt(_argumentOffsets[f.MethodId] + index))
            : value;
        f.Args[index] = CoerceFloatSlot(coerced, f.Args[index].Type);
    }

    static VmValue Loc(ref Frame f, int index)
    {
        if ((uint)index >= (uint)f.Locals.Length)
            throw Fault("local index out of range");
        return f.Locals[index];
    }

    static void SetLoc(ref Frame f, int index, VmValue value)
    {
        if ((uint)index >= (uint)f.Locals.Length)
            throw Fault("local index out of range");
        f.Locals[index] = CoerceFloatSlot(value, f.Locals[index].Type);
    }

    static void CondBranch(ref Frame f, bool take)
    {
        var offset = ReadU16(ref f);
        if (take)
            Branch(ref f, offset);
    }

    static void BinBranch(ref Frame f, bool take) => CondBranch(ref f, take);

    static void Branch(ref Frame f, int offset)
    {
        var start = _starts[f.MethodId];
        var end = MethodEnd(f.MethodId);
        var target = start + offset;
        if (target < start || target >= end)
            throw Fault("branch out of range");
        f.Ip = target;
    }

    static void DoSwitch(ref Frame f)
    {
        var val = Pop(ref f);
        if (val.Type != VmType.I4)
            throw Fault("type mismatch");
        var index = (uint)(int)val.Bits;
        var count = ReadU16(ref f);
        var tableStart = f.Ip;
        var tableBytes = count * 2;
        if (tableStart + tableBytes > MethodEnd(f.MethodId))
            throw Fault("unexpected end of code");
        if (index < (uint)count)
        {
            f.Ip = tableStart + (int)index * 2;
            var offset = ReadU16(ref f);
            Branch(ref f, offset);
        }
        else
        {
            f.Ip = tableStart + tableBytes;
        }
    }

    static bool IsTrue(VmValue v)
    {
        switch (v.Type)
        {
            case VmType.I4:
                return (int)v.Bits != 0;
            case VmType.I8:
                return v.Bits != 0;
            case VmType.R4:
                return ToR4(v) != 0;
            case VmType.R8:
                return ToR8(v) != 0;
            case VmType.O:
                return v.Ref != null;
            default:
                throw Fault("type mismatch");
        }
    }

    static bool Equal(VmValue l, VmValue r)
    {
        WidenFloatPair(ref l, ref r);
        if (l.Type != r.Type)
            throw Fault("type mismatch");
        switch (l.Type)
        {
            case VmType.I4:
                return (int)l.Bits == (int)r.Bits;
            case VmType.I8:
                return l.Bits == r.Bits;
            case VmType.R4:
                return ToR4(l) == ToR4(r);
            case VmType.R8:
                return ToR8(l) == ToR8(r);
            case VmType.O:
                return ReferenceEquals(l.Ref, r.Ref);
            default:
                throw Fault("type mismatch");
        }
    }

    static bool Greater(VmValue l, VmValue r, bool unsigned)
    {
        WidenFloatPair(ref l, ref r);
        if (l.Type != r.Type)
            throw Fault("type mismatch");
        if (unsigned)
            return GreaterUnsigned(l, r);

        switch (l.Type)
        {
            case VmType.I4:
                return (int)l.Bits > (int)r.Bits;
            case VmType.I8:
                return l.Bits > r.Bits;
            case VmType.R4:
                return ToR4(l) > ToR4(r);
            case VmType.R8:
                return ToR8(l) > ToR8(r);
            default:
                throw Fault("type mismatch");
        }
    }

    static bool Less(VmValue l, VmValue r, bool unsigned)
    {
        WidenFloatPair(ref l, ref r);
        if (l.Type != r.Type)
            throw Fault("type mismatch");
        if (unsigned)
            return LessUnsigned(l, r);

        switch (l.Type)
        {
            case VmType.I4:
                return (int)l.Bits < (int)r.Bits;
            case VmType.I8:
                return l.Bits < r.Bits;
            case VmType.R4:
                return ToR4(l) < ToR4(r);
            case VmType.R8:
                return ToR8(l) < ToR8(r);
            default:
                throw Fault("type mismatch");
        }
    }

    /// <summary>
    /// <c>ble</c> / <c>ble.un</c>. For integers and references this is "not greater". Floats differ
    /// on NaN: the ordered <c>ble</c> is <c>l &lt;= r</c> (not taken when either is NaN), while
    /// <c>ble.un</c> is "<c>l &lt;= r</c> or unordered", that is <c>!(l &gt; r)</c>.
    /// </summary>
    static bool LessOrEqual(VmValue l, VmValue r, bool unsigned)
    {
        WidenFloatPair(ref l, ref r);
        if (l.Type != r.Type)
            throw Fault("type mismatch");
        switch (l.Type)
        {
            case VmType.R4:
                return unsigned ? !(ToR4(l) > ToR4(r)) : ToR4(l) <= ToR4(r);
            case VmType.R8:
                return unsigned ? !(ToR8(l) > ToR8(r)) : ToR8(l) <= ToR8(r);
            default:
                return !Greater(l, r, unsigned);
        }
    }

    /// <summary>
    /// <c>bge</c> / <c>bge.un</c>; see <see cref="LessOrEqual"/> for the NaN rules.
    /// </summary>
    static bool GreaterOrEqual(VmValue l, VmValue r, bool unsigned)
    {
        WidenFloatPair(ref l, ref r);
        if (l.Type != r.Type)
            throw Fault("type mismatch");
        switch (l.Type)
        {
            case VmType.R4:
                return unsigned ? !(ToR4(l) < ToR4(r)) : ToR4(l) >= ToR4(r);
            case VmType.R8:
                return unsigned ? !(ToR8(l) < ToR8(r)) : ToR8(l) >= ToR8(r);
            default:
                return !Less(l, r, unsigned);
        }
    }

    static bool GreaterUnsigned(VmValue l, VmValue r)
    {
        switch (l.Type)
        {
            case VmType.I4:
                return (uint)(int)l.Bits > (uint)(int)r.Bits;
            case VmType.I8:
                return (ulong)l.Bits > (ulong)r.Bits;
            case VmType.R4:
            {
                var lf = ToR4(l);
                var rf = ToR4(r);
                return lf > rf || float.IsNaN(lf) || float.IsNaN(rf);
            }
            case VmType.R8:
            {
                var lf = ToR8(l);
                var rf = ToR8(r);
                return lf > rf || double.IsNaN(lf) || double.IsNaN(rf);
            }
            case VmType.O:
                return l.Ref != null && r.Ref == null;
            default:
                throw Fault("type mismatch");
        }
    }

    static bool LessUnsigned(VmValue l, VmValue r)
    {
        switch (l.Type)
        {
            case VmType.I4:
                return (uint)(int)l.Bits < (uint)(int)r.Bits;
            case VmType.I8:
                return (ulong)l.Bits < (ulong)r.Bits;
            case VmType.R4:
            {
                var lf = ToR4(l);
                var rf = ToR4(r);
                return lf < rf || float.IsNaN(lf) || float.IsNaN(rf);
            }
            case VmType.R8:
            {
                var lf = ToR8(l);
                var rf = ToR8(r);
                return lf < rf || double.IsNaN(lf) || double.IsNaN(rf);
            }
            case VmType.O:
                return l.Ref == null && r.Ref != null;
            default:
                throw Fault("type mismatch");
        }
    }

    static void Compare(ref Frame f, byte op)
    {
        var r = Pop(ref f);
        var l = Pop(ref f);
        bool result;
        switch (op)
        {
            case (byte)VmOp.Ceq:
                result = Equal(l, r);
                break;
            case (byte)VmOp.Cgt:
                result = Greater(l, r, unsigned: false);
                break;
            case (byte)VmOp.CgtUn:
                result = Greater(l, r, unsigned: true);
                break;
            case (byte)VmOp.Clt:
                result = Less(l, r, unsigned: false);
                break;
            default:
                result = Less(l, r, unsigned: true);
                break;
        }

        Push(ref f, I4(result ? 1 : 0));
    }

    static void Bin(ref Frame f, byte op)
    {
        var r = Pop(ref f);
        var l = Pop(ref f);
        WidenFloatPair(ref l, ref r);
        if (l.Type != r.Type)
            throw Fault("type mismatch");
        Push(ref f, BinValue(l, r, op));
    }

    static VmValue BinValue(VmValue l, VmValue r, byte op)
    {
        switch (op)
        {
            case (byte)VmOp.Add:
                return Add(l, r);
            case (byte)VmOp.Sub:
                return Sub(l, r);
            case (byte)VmOp.Mul:
                return Mul(l, r);
            case (byte)VmOp.Div:
                return Div(l, r, unsigned: false);
            case (byte)VmOp.Rem:
                return Rem(l, r, unsigned: false);
            case (byte)VmOp.DivUn:
                return Div(l, r, unsigned: true);
            case (byte)VmOp.RemUn:
                return Rem(l, r, unsigned: true);
            case (byte)VmOp.And:
            case (byte)VmOp.Or:
            case (byte)VmOp.Xor:
                return Bit(l, r, op);
            default:
                throw Fault("invalid opcode");
        }
    }

    static VmValue Add(VmValue l, VmValue r)
    {
        switch (l.Type)
        {
            case VmType.I4:
                return I4(unchecked((int)l.Bits + (int)r.Bits));
            case VmType.I8:
                return I8(unchecked(l.Bits + r.Bits));
            case VmType.R4:
                return R4(ToR4(l) + ToR4(r));
            case VmType.R8:
                return R8(ToR8(l) + ToR8(r));
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue Sub(VmValue l, VmValue r)
    {
        switch (l.Type)
        {
            case VmType.I4:
                return I4(unchecked((int)l.Bits - (int)r.Bits));
            case VmType.I8:
                return I8(unchecked(l.Bits - r.Bits));
            case VmType.R4:
                return R4(ToR4(l) - ToR4(r));
            case VmType.R8:
                return R8(ToR8(l) - ToR8(r));
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue Mul(VmValue l, VmValue r)
    {
        switch (l.Type)
        {
            case VmType.I4:
                return I4(unchecked((int)l.Bits * (int)r.Bits));
            case VmType.I8:
                return I8(unchecked(l.Bits * r.Bits));
            case VmType.R4:
                return R4(ToR4(l) * ToR4(r));
            case VmType.R8:
                return R8(ToR8(l) * ToR8(r));
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue Div(VmValue l, VmValue r, bool unsigned)
    {
        if (unsigned)
        {
            if (l.Type == VmType.I4)
                return I4(unchecked((int)((uint)(int)l.Bits / (uint)(int)r.Bits)));
            if (l.Type == VmType.I8)
                return I8(unchecked((long)((ulong)l.Bits / (ulong)r.Bits)));
            throw Fault("type mismatch");
        }

        switch (l.Type)
        {
            case VmType.I4:
                return I4((int)l.Bits / (int)r.Bits);
            case VmType.I8:
                return I8(l.Bits / r.Bits);
            case VmType.R4:
                return R4(ToR4(l) / ToR4(r));
            case VmType.R8:
                return R8(ToR8(l) / ToR8(r));
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue Rem(VmValue l, VmValue r, bool unsigned)
    {
        if (unsigned)
        {
            if (l.Type == VmType.I4)
                return I4(unchecked((int)((uint)(int)l.Bits % (uint)(int)r.Bits)));
            if (l.Type == VmType.I8)
                return I8(unchecked((long)((ulong)l.Bits % (ulong)r.Bits)));
            throw Fault("type mismatch");
        }

        switch (l.Type)
        {
            case VmType.I4:
                return I4((int)l.Bits % (int)r.Bits);
            case VmType.I8:
                return I8(l.Bits % r.Bits);
            case VmType.R4:
                return R4(ToR4(l) % ToR4(r));
            case VmType.R8:
                return R8(ToR8(l) % ToR8(r));
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue Bit(VmValue l, VmValue r, byte op)
    {
        if (l.Type == VmType.I4)
        {
            var a = (int)l.Bits;
            var b = (int)r.Bits;
            if (op == (byte)VmOp.And) return I4(a & b);
            if (op == (byte)VmOp.Or) return I4(a | b);
            return I4(a ^ b);
        }

        if (l.Type == VmType.I8)
        {
            if (op == (byte)VmOp.And) return I8(l.Bits & r.Bits);
            if (op == (byte)VmOp.Or) return I8(l.Bits | r.Bits);
            return I8(l.Bits ^ r.Bits);
        }

        throw Fault("type mismatch");
    }

    static void UnaryNot(ref Frame f)
    {
        var v = Pop(ref f);
        if (v.Type == VmType.I4)
            Push(ref f, I4(~(int)v.Bits));
        else if (v.Type == VmType.I8)
            Push(ref f, I8(~v.Bits));
        else
            throw Fault("type mismatch");
    }

    static void UnaryNeg(ref Frame f)
    {
        var v = Pop(ref f);
        switch (v.Type)
        {
            case VmType.I4:
                Push(ref f, I4(unchecked(-(int)v.Bits)));
                break;
            case VmType.I8:
                Push(ref f, I8(unchecked(-v.Bits)));
                break;
            case VmType.R4:
                Push(ref f, R4(-ToR4(v)));
                break;
            case VmType.R8:
                Push(ref f, R8(-ToR8(v)));
                break;
            default:
                throw Fault("type mismatch");
        }
    }

    static void Shift(ref Frame f, byte op)
    {
        var countVal = Pop(ref f);
        var value = Pop(ref f);
        if (countVal.Type != VmType.I4)
            throw Fault("type mismatch");
        var count = (int)countVal.Bits;
        if (value.Type == VmType.I4)
        {
            var a = (int)value.Bits;
            if (op == (byte)VmOp.Shl) Push(ref f, I4(a << count));
            else if (op == (byte)VmOp.Shr) Push(ref f, I4(a >> count));
            else Push(ref f, I4(unchecked((int)((uint)a >> count))));
            return;
        }

        if (value.Type == VmType.I8)
        {
            if (op == (byte)VmOp.Shl) Push(ref f, I8(value.Bits << count));
            else if (op == (byte)VmOp.Shr) Push(ref f, I8(value.Bits >> count));
            else Push(ref f, I8(unchecked((long)((ulong)value.Bits >> count))));
            return;
        }

        throw Fault("type mismatch");
    }

    static void Conv(ref Frame f, byte op)
    {
        var v = Pop(ref f);
        switch (op)
        {
            case (byte)VmOp.ConvI4:
                Push(ref f, I4(ToI4(v)));
                break;
            case (byte)VmOp.ConvI8:
                Push(ref f, I8(ToI8(v, unsigned: false)));
                break;
            case (byte)VmOp.ConvR4:
                Push(ref f, R4(ToFloat(v)));
                break;
            case (byte)VmOp.ConvR8:
                Push(ref f, R8(ToDouble(v)));
                break;
            case (byte)VmOp.ConvU4:
                Push(ref f, I4(unchecked((int)ToU4(v))));
                break;
            default:
                Push(ref f, I8(ToI8(v, unsigned: true)));
                break;
        }
    }

    static uint ToU4(VmValue v)
    {
        switch (v.Type)
        {
            case VmType.I4:
                return (uint)(int)v.Bits;
            case VmType.I8:
                return (uint)v.Bits;
            case VmType.R4:
                return (uint)ToR4(v);
            case VmType.R8:
                return (uint)ToR8(v);
            default:
                throw Fault("type mismatch");
        }
    }

    static int ToI4(VmValue v)
    {
        switch (v.Type)
        {
            case VmType.I4:
                return (int)v.Bits;
            case VmType.I8:
                return (int)v.Bits;
            case VmType.R4:
                return (int)ToR4(v);
            case VmType.R8:
                return (int)ToR8(v);
            default:
                throw Fault("type mismatch");
        }
    }

    static long ToI8(VmValue v, bool unsigned)
    {
        switch (v.Type)
        {
            case VmType.I4:
                return unsigned ? (long)(uint)(int)v.Bits : (int)v.Bits;
            case VmType.I8:
                return v.Bits;
            case VmType.R4:
                return unsigned ? unchecked((long)(ulong)ToR4(v)) : (long)ToR4(v);
            case VmType.R8:
                return unsigned ? unchecked((long)(ulong)ToR8(v)) : (long)ToR8(v);
            default:
                throw Fault("type mismatch");
        }
    }

    static float ToFloat(VmValue v)
    {
        switch (v.Type)
        {
            case VmType.I4:
                return (int)v.Bits;
            case VmType.I8:
                return v.Bits;
            case VmType.R4:
                return ToR4(v);
            case VmType.R8:
                return (float)ToR8(v);
            default:
                throw Fault("type mismatch");
        }
    }

    static double ToDouble(VmValue v)
    {
        switch (v.Type)
        {
            case VmType.I4:
                return (int)v.Bits;
            case VmType.I8:
                return v.Bits;
            case VmType.R4:
                return ToR4(v);
            case VmType.R8:
                return ToR8(v);
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue I4(int v) => new VmValue { Type = VmType.I4, Bits = v };
    static VmValue I8(long v) => new VmValue { Type = VmType.I8, Bits = v };
    static VmValue R4(float v) => new VmValue { Type = VmType.R4, Bits = FloatBits(v) };
    static VmValue R8(double v) => new VmValue { Type = VmType.R8, Bits = DoubleBits(v) };
    static VmValue O(object v) => new VmValue { Type = VmType.O, Ref = v };

    static float ToR4(VmValue v) => Int32BitsToSingle((int)v.Bits);
    static double ToR8(VmValue v) => Int64BitsToDouble(v.Bits);

    static int FloatBits(float v) => BitConverter.ToInt32(BitConverter.GetBytes(v), 0);
    static long DoubleBits(double v) => BitConverter.ToInt64(BitConverter.GetBytes(v), 0);
    static float Int32BitsToSingle(int bits) => BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
    static double Int64BitsToDouble(long bits) => BitConverter.ToDouble(BitConverter.GetBytes(bits), 0);

    static InvalidOperationException Fault(string message) =>
        new InvalidOperationException("Obfy VM: " + message);
}
