using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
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

    const uint ConstantPoolDomain = 0x434F4E53u;
    const uint StringPoolDomain = 0x53545250u;
    const byte EhKindCatch = 0;
    const byte EhKindFinally = 1;
    const byte EhKindFault = 2;

    sealed class VmFaultException : InvalidOperationException
    {
        public VmFaultException(string message) : base(message) { }
    }

    static byte[] _code = Array.Empty<byte>();
    static int[] _starts = Array.Empty<int>();
    static byte[] _opMap = Array.Empty<byte>();
    static byte[] _xorKey = Array.Empty<byte>();
    static byte[] _localCounts = Array.Empty<byte>();
    static byte[] _maxStacks = Array.Empty<byte>();
    static int _idMask;
    static ConcurrentDictionary<int, string> _strings = new ConcurrentDictionary<int, string>();
    static byte[] _strPoolBlob = Array.Empty<byte>();
    static int _strPoolCount;
    static string?[] _poolStrings = Array.Empty<string?>();
    static byte[] _constPoolBlob = Array.Empty<byte>();
    static int _constPoolCount;
    static byte[] _poolKey = Array.Empty<byte>();
    static int[] _ehStarts = Array.Empty<int>();
    static VmEhClause[] _ehClauses = new VmEhClause[0];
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

    // Compact static-dispatch metadata populated by VmImporter via InitStatic.
    // Avoids all reflection/Type lookups during CreateFrame, DoRet, Call, NewObj, LdFld, StFld, Box, UnboxAny, Newarr, Isinst, Castclass.
    static byte[] _returnKinds = Array.Empty<byte>();
    static byte[] _argumentKinds = Array.Empty<byte>();
    static byte[] _methodRetKinds = Array.Empty<byte>();
    static byte[] _methodFlags = Array.Empty<byte>();
    static int[] _methodArgCounts = Array.Empty<int>();
    static int[] _methodArgOffsets = Array.Empty<int>();
    static byte[] _methodArgKinds = Array.Empty<byte>();
    static byte[] _fieldKinds = Array.Empty<byte>();
    static byte[] _typeKinds = Array.Empty<byte>();
    static bool _hasStaticMetadata;
    static bool _staticDispatchOnly;

    enum VmType : byte { I4, I8, R4, R8, O }

    internal enum VmKind : byte
    {
        Void = 0,
        Bool = 1,
        Char = 2,
        I1 = 3,
        U1 = 4,
        I2 = 5,
        U2 = 6,
        I4 = 7,
        U4 = 8,
        I8 = 9,
        U8 = 10,
        R4 = 11,
        R8 = 12,
        Ref = 13,
        Unknown = 0xFF
    }

    struct VmValue
    {
        public VmType Type;
        public long Bits;
        public object Ref;
    }

    struct VmEhClause
    {
        public ushort TryStart;
        public ushort TryEnd;
        public ushort HandlerStart;
        public ushort HandlerEnd;
        public byte Kind;
        public ushort CatchTypeIdx;
    }

    struct UnwindEntry
    {
        public ushort HandlerStart;
        public ushort HandlerEnd;
        public bool IsException;
        public bool HasResumeTarget;
        public ushort ResumeTarget;
        public int CatchClauseAfter;
        public Exception? PendingException;
        public bool Started;
    }

    struct CatchEntry
    {
        public ushort HandlerStart;
        public ushort HandlerEnd;
        public Exception ActiveException;
    }

    struct Frame
    {
        public int MethodId;
        public int Ip;
        public int InstrRelIp;
        public VmValue[] Args;
        public VmValue[] Locals;
        public VmValue[] Stack;
        public int Sp;
        public UnwindEntry[]? UnwindStack;
        public int UnwindCount;
        public CatchEntry[]? CatchStack;
        public int CatchCount;
    }

    public static object Run(int id, object[] args)
    {
        id ^= _idMask;
        if (_xorKey.Length == 0)
            throw new InvalidOperationException("Obfy VM: invalid xor key");
        if (id < 0 || id >= _starts.Length)
            throw new InvalidOperationException("Obfy VM: invalid method id");
        if (args == null)
            args = new object[0];

        var frames = new Frame[InitialFrames];
        var depth = 0;
        frames[0] = CreateFrame(id, args);
        Exception? exitUnhandled = null;

        while (depth >= 0 && exitUnhandled == null)
        {
            try
            {
                while (depth >= 0 && exitUnhandled == null)
                {
                    ref var f = ref frames[depth];
                    f.InstrRelIp = f.Ip - _starts[f.MethodId];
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
                        case (byte)VmOp.LdstrPool:
                            Push(ref f, O(ReadPoolString(ReadU16(ref f))));
                            break;
                        case (byte)VmOp.LdcI4Pool:
                            Push(ref f, I4((int)ReadConstPoolBits(ReadU16(ref f))));
                            break;
                        case (byte)VmOp.LdcI8Pool:
                            Push(ref f, I8(ReadConstPoolBits(ReadU16(ref f))));
                            break;
                        case (byte)VmOp.LdcR4Pool:
                            Push(ref f, new VmValue { Type = VmType.R4, Bits = (int)ReadConstPoolBits(ReadU16(ref f)) });
                            break;
                        case (byte)VmOp.LdcR8Pool:
                            Push(ref f, new VmValue { Type = VmType.R8, Bits = ReadConstPoolBits(ReadU16(ref f)) });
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
                            Call(ref f, isVirt: false);
                            break;
                        case (byte)VmOp.Callvirt:
                            Call(ref f, isVirt: true);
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
                        case (byte)VmOp.Leave:
                            DoLeave(ref f, (ushort)ReadU16(ref f));
                            break;
                        case (byte)VmOp.Endfinally:
                            exitUnhandled = DoEndfinally(ref frames, ref depth);
                            break;
                        case (byte)VmOp.Rethrow:
                            DoRethrow(ref f);
                            break;
                        case (byte)VmOp.Switch:
                            DoSwitch(ref f);
                            break;
                        case (byte)VmOp.LdlocLdcI4Add:
                        {
                            var loc = ReadU8(ref f);
                            var imm = ReadI32(ref f);
                            var lv = Loc(ref f, loc);
                            if (lv.Type != VmType.I4)
                                throw Fault("type mismatch");
                            Push(ref f, I4(unchecked((int)lv.Bits + imm)));
                            break;
                        }
                        case (byte)VmOp.LdlocIncStloc:
                        {
                            var loc = ReadU8(ref f);
                            var lv = Loc(ref f, loc);
                            if (lv.Type != VmType.I4)
                                throw Fault("type mismatch");
                            SetLoc(ref f, loc, I4(unchecked((int)lv.Bits + 1)));
                            break;
                        }
                        case (byte)VmOp.LdlocLdlocAdd:
                        {
                            var locA = ReadU8(ref f);
                            var locB = ReadU8(ref f);
                            var l = Loc(ref f, locA);
                            var r = Loc(ref f, locB);
                            WidenFloatPair(ref l, ref r);
                            if (l.Type != r.Type)
                                throw Fault("type mismatch");
                            Push(ref f, Add(l, r));
                            break;
                        }
                        case (byte)VmOp.Ldarg0Ldarg1Add:
                        {
                            var l = Arg(ref f, 0);
                            var r = Arg(ref f, 1);
                            WidenFloatPair(ref l, ref r);
                            if (l.Type != r.Type)
                                throw Fault("type mismatch");
                            Push(ref f, Add(l, r));
                            break;
                        }
                        case (byte)VmOp.LdlocLdcI4Blt:
                        {
                            var loc = ReadU8(ref f);
                            var imm = ReadI32(ref f);
                            var target = ReadU16(ref f);
                            if (Less(Loc(ref f, loc), I4(imm), unsigned: false))
                                Branch(ref f, target);
                            break;
                        }
                        case (byte)VmOp.LdlocLdlocBlt:
                        {
                            var locA = ReadU8(ref f);
                            var locB = ReadU8(ref f);
                            var target = ReadU16(ref f);
                            if (Less(Loc(ref f, locA), Loc(ref f, locB), unsigned: false))
                                Branch(ref f, target);
                            break;
                        }
                        case (byte)VmOp.LdargLdcI4Add:
                        {
                            var arg = ReadU8(ref f);
                            var imm = ReadI32(ref f);
                            var av = Arg(ref f, arg);
                            if (av.Type != VmType.I4)
                                throw Fault("type mismatch");
                            Push(ref f, I4(unchecked((int)av.Bits + imm)));
                            break;
                        }
                        case (byte)VmOp.LdcI4Stloc:
                        {
                            var imm = ReadI32(ref f);
                            var loc = ReadU8(ref f);
                            SetLoc(ref f, loc, I4(imm));
                            break;
                        }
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
            }
            catch (Exception ex)
            {
                if (!TryHandleException(ref frames, ref depth, ex))
                {
                    if (ex is VmFaultException)
                        throw new InvalidOperationException(ex.Message);
                    ExceptionDispatchInfo.Capture(ex).Throw();
                }
            }
        }

        if (exitUnhandled != null)
        {
            if (exitUnhandled is VmFaultException)
                throw new InvalidOperationException(exitUnhandled.Message);
            ExceptionDispatchInfo.Capture(exitUnhandled).Throw();
        }

        throw new InvalidOperationException("Obfy VM: missing ret");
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
        _strPoolBlob = Array.Empty<byte>();
        _strPoolCount = 0;
        _poolStrings = Array.Empty<string?>();
        _constPoolBlob = Array.Empty<byte>();
        _constPoolCount = 0;
        _poolKey = new byte[32];
        _ehStarts = Array.Empty<int>();
        _ehClauses = new VmEhClause[0];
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
        _returnKinds = Array.Empty<byte>();
        _argumentKinds = Array.Empty<byte>();
        _methodRetKinds = Array.Empty<byte>();
        _methodFlags = Array.Empty<byte>();
        _methodArgCounts = Array.Empty<int>();
        _methodArgOffsets = Array.Empty<int>();
        _methodArgKinds = Array.Empty<byte>();
        _fieldKinds = Array.Empty<byte>();
        _typeKinds = Array.Empty<byte>();
        _hasStaticMetadata = false;
        _staticDispatchOnly = false;
    }

    internal static void InitPools(
        byte[] strPoolBlob,
        byte[] constPoolBlob,
        byte[] poolKey,
        byte poolKeyMask)
    {
        if (strPoolBlob == null) throw new ArgumentNullException(nameof(strPoolBlob));
        if (constPoolBlob == null) throw new ArgumentNullException(nameof(constPoolBlob));
        if (poolKey == null) throw new ArgumentNullException(nameof(poolKey));
        if (poolKey.Length != 32)
            throw new ArgumentException("poolKey must be 32 bytes.", nameof(poolKey));
        if ((constPoolBlob.Length & 7) != 0)
            throw new ArgumentException("constPoolBlob length must be a multiple of 8.", nameof(constPoolBlob));

        var unmaskedPoolKey = new byte[poolKey.Length];
        for (var i = 0; i < poolKey.Length; i++)
            unmaskedPoolKey[i] = (byte)(poolKey[i] ^ (byte)(poolKeyMask ^ (i * 29)));

        var strCount = 0;
        if (strPoolBlob.Length > 0)
        {
            if (strPoolBlob.Length < 4)
                throw new ArgumentException("strPoolBlob is truncated.", nameof(strPoolBlob));
            strCount = ReadBlobI32(strPoolBlob, 0);
            if (strCount < 0 || (long)strPoolBlob.Length < 4L + (long)strCount * 4L)
                throw new ArgumentException("strPoolBlob header is invalid.", nameof(strPoolBlob));
        }

        _strPoolBlob = strPoolBlob;
        _strPoolCount = strCount;
        _poolStrings = strCount > 0 ? new string?[strCount] : Array.Empty<string?>();
        _constPoolBlob = constPoolBlob;
        _constPoolCount = constPoolBlob.Length / 8;
        _poolKey = unmaskedPoolKey;
    }

    internal static void InitEh(int[] ehStarts, int[] ehTable)
    {
        if (ehStarts == null) throw new ArgumentNullException(nameof(ehStarts));
        if (ehTable == null) throw new ArgumentNullException(nameof(ehTable));
        if (ehStarts.Length == 0)
        {
            if (ehTable.Length != 0)
                throw new ArgumentException("ehTable must be empty when ehStarts is empty.", nameof(ehTable));
            _ehStarts = Array.Empty<int>();
            _ehClauses = new VmEhClause[0];
            return;
        }

        if (ehStarts.Length != _starts.Length + 1)
            throw new ArgumentException("ehStarts length must equal methodCount + 1.", nameof(ehStarts));
        if (ehTable.Length % 3 != 0)
            throw new ArgumentException("ehTable length must be a multiple of 3.", nameof(ehTable));

        var clauseCount = ehTable.Length / 3;
        if (ehStarts[0] != 0 || ehStarts[ehStarts.Length - 1] != clauseCount)
            throw new ArgumentException("ehStarts boundaries are invalid.", nameof(ehStarts));
        for (var i = 0; i < ehStarts.Length - 1; i++)
        {
            if (ehStarts[i] > ehStarts[i + 1])
                throw new ArgumentException("ehStarts must be non-decreasing.", nameof(ehStarts));
        }

        var clauses = new VmEhClause[clauseCount];
        for (var i = 0; i < clauseCount; i++)
        {
            var w0 = ehTable[i * 3 + 0];
            var w1 = ehTable[i * 3 + 1];
            var w2 = ehTable[i * 3 + 2];
            clauses[i] = new VmEhClause
            {
                TryStart = unchecked((ushort)(w0 & 0xFFFF)),
                TryEnd = unchecked((ushort)((w0 >> 16) & 0xFFFF)),
                HandlerStart = unchecked((ushort)(w1 & 0xFFFF)),
                HandlerEnd = unchecked((ushort)((w1 >> 16) & 0xFFFF)),
                Kind = unchecked((byte)(w2 & 0xFF)),
                CatchTypeIdx = unchecked((ushort)((w2 >> 16) & 0xFFFF))
            };
        }

        _ehStarts = ehStarts;
        _ehClauses = clauses;
    }

    internal static void InitStatic(
        byte[] returnKinds,
        byte[] argumentKinds,
        byte[] methodRetKinds,
        byte[] methodFlags,
        int[] methodArgCounts,
        byte[] methodArgKinds,
        byte[] fieldKinds,
        byte[] typeKinds,
        bool staticDispatchOnly)
    {
        if (returnKinds == null) throw new ArgumentNullException(nameof(returnKinds));
        if (argumentKinds == null) throw new ArgumentNullException(nameof(argumentKinds));
        if (methodRetKinds == null) throw new ArgumentNullException(nameof(methodRetKinds));
        if (methodFlags == null) throw new ArgumentNullException(nameof(methodFlags));
        if (methodArgCounts == null) throw new ArgumentNullException(nameof(methodArgCounts));
        if (methodArgKinds == null) throw new ArgumentNullException(nameof(methodArgKinds));
        if (fieldKinds == null) throw new ArgumentNullException(nameof(fieldKinds));
        if (typeKinds == null) throw new ArgumentNullException(nameof(typeKinds));

        var offsets = new int[methodArgCounts.Length];
        var total = 0;
        for (var i = 0; i < methodArgCounts.Length; i++)
        {
            if (methodArgCounts[i] < 0)
                throw new ArgumentException("methodArgCounts cannot be negative.", nameof(methodArgCounts));
            offsets[i] = total;
            total += methodArgCounts[i];
        }

        _returnKinds = returnKinds;
        _argumentKinds = argumentKinds;
        _methodRetKinds = methodRetKinds;
        _methodFlags = methodFlags;
        _methodArgCounts = methodArgCounts;
        _methodArgOffsets = offsets;
        _methodArgKinds = methodArgKinds;
        _fieldKinds = fieldKinds;
        _typeKinds = typeKinds;
        _staticDispatchOnly = staticDispatchOnly;
        _hasStaticMetadata = true;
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
            if (_hasStaticMetadata && i < count && (uint)(offset + i) < (uint)_argumentKinds.Length && _argumentKinds[offset + i] != (byte)VmKind.Unknown)
                vmArgs[i] = FromClrKind(args[i], _argumentKinds[offset + i]);
            else
                vmArgs[i] = CreateFrameFallback(i, count, offset, args[i]);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    static VmValue CreateFrameFallback(int index, int count, int offset, object arg) =>
        index < count
            ? FromClr(arg, ArgumentTypeAt(offset + index))
            : UnboxArg(arg);

    static VmValue FromClrKind(object? value, byte kind)
    {
        if (value == null)
            return O(null!);

        switch ((VmKind)kind)
        {
            case VmKind.Bool:
                return I4((bool)value ? 1 : 0);
            case VmKind.Char:
                return I4((char)value);
            case VmKind.I1:
                return I4((sbyte)value);
            case VmKind.U1:
                return I4((byte)value);
            case VmKind.I2:
                return I4((short)value);
            case VmKind.U2:
                return I4((ushort)value);
            case VmKind.I4:
                return I4((int)value);
            case VmKind.U4:
                return I4(unchecked((int)(uint)value));
            case VmKind.I8:
                return I8((long)value);
            case VmKind.U8:
                return I8(unchecked((long)(ulong)value));
            case VmKind.R4:
                return R4((float)value);
            case VmKind.R8:
                return R8((double)value);
            default:
                return O(value);
        }
    }

    static object? ToClrByKind(VmValue v, byte kind)
    {
        switch ((VmKind)kind)
        {
            case VmKind.Bool:
                return ((int)RequireIntBits(v)) != 0;
            case VmKind.Char:
                return (char)(int)RequireIntBits(v);
            case VmKind.I1:
                return (sbyte)(int)RequireIntBits(v);
            case VmKind.U1:
                return (byte)(int)RequireIntBits(v);
            case VmKind.I2:
                return (short)(int)RequireIntBits(v);
            case VmKind.U2:
                return (ushort)(int)RequireIntBits(v);
            case VmKind.I4:
                return (int)RequireIntBits(v);
            case VmKind.U4:
                return unchecked((uint)(int)RequireIntBits(v));
            case VmKind.I8:
                return RequireIntBits(v);
            case VmKind.U8:
                return unchecked((ulong)RequireIntBits(v));
            case VmKind.R4:
                return ToFloat(v);
            case VmKind.R8:
                return ToDouble(v);
            case VmKind.Ref:
                if (v.Type != VmType.O)
                    throw Fault("type mismatch");
                return v.Ref;
            default:
                throw Fault("type mismatch");
        }
    }

    static VmValue CoerceFloatSlotKind(VmValue v, byte kind)
    {
        if (kind == (byte)VmKind.R8)
            return CoerceFloatSlot(v, VmType.R8);
        if (kind == (byte)VmKind.R4)
            return CoerceFloatSlot(v, VmType.R4);
        return v;
    }

    static object BoxReturnKind(VmValue v, byte kind)
    {
        if (kind == (byte)VmKind.Void)
            return null!;
        return ToClrByKind(v, kind)!;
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

        return CoerceFloatSlotType(UnboxArg(value), expected);
    }

    static VmValue CoerceFloatSlot(VmValue v, VmType slotType)
    {
        if (slotType == VmType.R8 && v.Type == VmType.R4)
            return R8(ToDouble(v));
        if (slotType == VmType.R4 && v.Type == VmType.R8)
            return R4(ToFloat(v));
        return v;
    }

    static VmValue CoerceFloatSlotType(VmValue v, Type expected)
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
        if (_hasStaticMetadata)
        {
            ref var f = ref frames[depth];
            var id = f.MethodId;
            if ((uint)id >= (uint)_returnKinds.Length)
                throw Fault("invalid method id");
            var kind = _returnKinds[id];
            if (kind != (byte)VmKind.Unknown)
            {
                var isVoid = kind == (byte)VmKind.Void;
                VmValue value = default;
                if (!isVoid)
                    value = Pop(ref f);
                frames[depth] = default;
                depth--;
                if (depth < 0)
                {
                    done = true;
                    return isVoid ? null! : BoxReturnKind(value, kind);
                }

                if (!isVoid)
                    Push(ref frames[depth], CoerceFloatSlotKind(value, kind));
                done = false;
                return null!;
            }
        }

        return DoRetFallback(ref frames, ref depth, out done);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DoRetFallback(ref Frame[] frames, ref int depth, out bool done)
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
        frames[depth] = default;
        depth--;
        if (depth < 0)
        {
            done = true;
            return isVoid ? null! : BoxReturn(value, rt!);
        }

        if (!isVoid)
            Push(ref frames[depth], CoerceFloatSlotType(value, rt!));
        done = false;
        return null!;
    }

    static object?[] PopArgsByKind(ref Frame f, int methodIndex)
    {
        var argc = _methodArgCounts[methodIndex];
        if (argc == 0)
            return Array.Empty<object?>();
        var offset = _methodArgOffsets[methodIndex];
        var args = new object?[argc];
        for (var i = argc - 1; i >= 0; i--)
            args[i] = ToClrByKind(Pop(ref f), _methodArgKinds[offset + i]);
        return args;
    }

    static void NewObj(ref Frame f)
    {
        if (_hasStaticMetadata)
        {
            var index = ReadU16(ref f);
            if ((uint)index >= (uint)_methodFlags.Length)
                throw Fault("invalid method");
            if ((_methodFlags[index] & 4) != 0)
            {
                var args = PopArgsByKind(ref f, index);
                if (TryNewobjDirect(index, args, out var result))
                {
                    Push(ref f, O(result!));
                    return;
                }

                Push(ref f, O(NewObjDirectFallback(index, args)));
                return;
            }

            NewObjReflectionFallback(index, ref f);
            return;
        }

        NewObjReflectionLegacy(ref f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object NewObjDirectFallback(int index, object?[] args)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var method = ResolveMethodByIndex(index);
        return Invoke(method, null!, args!);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void NewObjReflectionFallback(int index, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var method = ResolveMethodByIndex(index);
        var args = PopArgs(ref f, method.GetParameters());
        Push(ref f, FromClr(Invoke(method, null!, args), method.DeclaringType!));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void NewObjReflectionLegacy(ref Frame f)
    {
        var method = ReadMethod(ref f);
        var args = PopArgs(ref f, method.GetParameters());
        Push(ref f, FromClr(Invoke(method, null!, args), method.DeclaringType!));
    }

    static void Call(ref Frame f, bool isVirt)
    {
        if (_hasStaticMetadata)
        {
            var index = ReadU16(ref f);
            if ((uint)index >= (uint)_methodFlags.Length)
                throw Fault("invalid method");
            var flags = _methodFlags[index];
            if ((flags & 2) != 0)
            {
                var args = PopArgsByKind(ref f, index);
                object? target = null;
                if ((flags & 1) != 0)
                {
                    var tv = Pop(ref f);
                    if (tv.Type != VmType.O)
                        throw Fault("type mismatch");
                    target = tv.Ref;
                    if (target == null)
                        throw new NullReferenceException();
                }

                if (TryInvokeDirect(index, target, args, isVirt, out var result))
                {
                    var retKind = _methodRetKinds[index];
                    if (retKind != (byte)VmKind.Void)
                        Push(ref f, FromClrKind(result, retKind));
                    return;
                }

                CallDirectFallback(index, target, args, ref f);
                return;
            }

            CallReflectionFallback(index, ref f);
            return;
        }

        CallReflectionLegacy(ref f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CallDirectFallback(int index, object? target, object?[] args, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var method = ResolveMethodByIndex(index);
        var result = Invoke(method, target!, args!);
        var info = method as MethodInfo;
        if (info == null || info.ReturnType == typeof(void))
            return;
        Push(ref f, FromClr(result!, info.ReturnType));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CallReflectionFallback(int index, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var method = ResolveMethodByIndex(index);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CallReflectionLegacy(ref Frame f)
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
            {
                arg = _hasStaticMetadata &&
                      (uint)(offset + i) < (uint)_argumentKinds.Length &&
                      _argumentKinds[offset + i] != (byte)VmKind.Unknown
                    ? CoerceFloatSlotKind(arg, _argumentKinds[offset + i])
                    : CoerceArgTypeFallback(arg, offset + i);
            }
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    static VmValue CoerceArgTypeFallback(VmValue v, int argSlotIndex) =>
        CoerceFloatSlotType(v, ArgumentTypeAt(argSlotIndex));

    static void Box(ref Frame f)
    {
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_types.Length)
            throw Fault("invalid type");
        var v = Pop(ref f);
        if (_hasStaticMetadata && (_typeKinds[index] & 0x20) != 0)
        {
            var entry = _typeKinds[index];
            if ((entry & 0x40) == 0)
            {
                if (v.Type != VmType.O)
                    throw Fault("type mismatch");
                Push(ref f, O(v.Ref!));
                return;
            }

            var kind = (byte)(entry & 0x0F);
            if (kind == (byte)VmKind.Ref)
            {
                if (v.Type != VmType.O)
                    throw Fault("type mismatch");
            }
            else
            {
                _ = ToClrByKind(v, kind);
                v = CoerceFloatSlotKind(v, kind);
            }

            if (TryBoxDirect(index, v.Bits, v.Ref, out var boxed))
            {
                Push(ref f, O(boxed!));
                return;
            }
        }

        BoxReflectionFallback(index, v, ref f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void BoxReflectionFallback(int index, VmValue v, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var type = ResolveTypeByIndex(index);
        Push(ref f, O(type.IsValueType ? ToClr(v, type) : v.Ref!));
    }

    static void UnboxAny(ref Frame f)
    {
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_types.Length)
            throw Fault("invalid type");
        var v = Pop(ref f);
        if (v.Type != VmType.O)
            throw Fault("type mismatch");
        if (_hasStaticMetadata && (_typeKinds[index] & 0x80) != 0)
        {
            var entry = _typeKinds[index];
            if ((entry & 0x40) != 0 && v.Ref == null)
                throw new NullReferenceException();
            if (TryUnboxAnyDirect(index, v.Ref, out var bits, out var refVal, out var vmType))
            {
                Push(ref f, new VmValue { Type = (VmType)vmType, Bits = bits, Ref = refVal! });
                return;
            }
        }

        UnboxAnyReflectionFallback(index, v.Ref, ref f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void UnboxAnyReflectionFallback(int index, object? boxed, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var type = ResolveTypeByIndex(index);
        if (type.IsValueType)
        {
            if (boxed == null)
                throw new NullReferenceException();
            if (!type.IsInstanceOfType(boxed) && !SameUnderlyingType(boxed.GetType(), type))
                throw new InvalidCastException();
            Push(ref f, FromClr(boxed, type));
            return;
        }

        Push(ref f, O(CastRef(boxed!, type, throwOnFail: true)));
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
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_types.Length)
            throw Fault("invalid type");
        var v = Pop(ref f);
        if (v.Type != VmType.O)
            throw Fault("type mismatch");
        if (_hasStaticMetadata && (_typeKinds[index] & 0x80) != 0)
        {
            if (throwOnFail)
            {
                if (TryCastclassDirect(index, v.Ref, out var casted))
                {
                    Push(ref f, O(casted!));
                    return;
                }
            }
            else
            {
                if (TryIsinstDirect(index, v.Ref, out var tested))
                {
                    Push(ref f, O(tested!));
                    return;
                }
            }
        }

        CastObjReflectionFallback(index, v.Ref, throwOnFail, ref f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CastObjReflectionFallback(int index, object? obj, bool throwOnFail, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var type = ResolveTypeByIndex(index);
        Push(ref f, O(CastRef(obj!, type, throwOnFail)));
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
        var index = ReadU16(ref f);
        if ((uint)index >= (uint)_types.Length)
            throw Fault("invalid type");
        var len = ToI4(Pop(ref f));
        if (len < 0)
            throw new OverflowException();
        if (_hasStaticMetadata && (_typeKinds[index] & 0x80) != 0 && TryNewarrDirect(index, len, out var arr))
        {
            Push(ref f, O(arr!));
            return;
        }

        NewarrReflectionFallback(index, len, ref f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void NewarrReflectionFallback(int index, int len, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var type = ResolveTypeByIndex(index);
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
        if (arr is int[] i4a) { Push(ref f, I4(i4a[index])); return; }
        if (arr is uint[] u4a) { Push(ref f, I4(unchecked((int)u4a[index]))); return; }
        if (arr is long[] i8a) { Push(ref f, I8(i8a[index])); return; }
        if (arr is ulong[] u8a) { Push(ref f, I8(unchecked((long)u8a[index]))); return; }
        if (arr is float[] r4a) { Push(ref f, R4(r4a[index])); return; }
        if (arr is double[] r8a) { Push(ref f, R8(r8a[index])); return; }
        if (arr is object[] oa) { Push(ref f, O(oa[index])); return; }
        if (arr is bool[] ba) { Push(ref f, I4(ba[index] ? 1 : 0)); return; }
        if (arr is char[] ca) { Push(ref f, I4(ca[index])); return; }
        // Exact runtime type checks prevent CLR array covariance (byte[] is sbyte[], ushort[] is short[])
        // from sign-extending unsigned elements; Array.Empty<T>().GetType() avoids Type.GetTypeFromHandle in AOT.
        var t = arr.GetType();
        if (t == Array.Empty<byte>().GetType()) { var bya = (byte[])arr; Push(ref f, I4(bya[index])); return; }
        if (t == Array.Empty<sbyte>().GetType()) { var sba = (sbyte[])arr; Push(ref f, I4(sba[index])); return; }
        if (t == Array.Empty<ushort>().GetType()) { var usa = (ushort[])arr; Push(ref f, I4(usa[index])); return; }
        if (t == Array.Empty<short>().GetType()) { var sa = (short[])arr; Push(ref f, I4(sa[index])); return; }
        LdelemReflectionFallback(ref f, arr, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LdelemReflectionFallback(ref Frame f, Array arr, int index)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var elemType = arr.GetType().GetElementType();
        Push(ref f, FromClr(arr.GetValue(index), elemType));
    }

    static void Stelem(ref Frame f)
    {
        var value = Pop(ref f);
        var index = ToI4(Pop(ref f));
        var arr = RequireArray(Pop(ref f));
        if (arr is int[] i4a) { i4a[index] = (int)RequireIntBits(value); return; }
        if (arr is uint[] u4a) { u4a[index] = unchecked((uint)(int)RequireIntBits(value)); return; }
        if (arr is long[] i8a) { i8a[index] = RequireIntBits(value); return; }
        if (arr is ulong[] u8a) { u8a[index] = unchecked((ulong)RequireIntBits(value)); return; }
        if (arr is float[] r4a) { r4a[index] = ToFloat(value); return; }
        if (arr is double[] r8a) { r8a[index] = ToDouble(value); return; }
        if (arr is object[] oa) { if (value.Type != VmType.O) throw Fault("type mismatch"); oa[index] = value.Ref; return; }
        if (arr is bool[] ba) { ba[index] = ((int)RequireIntBits(value)) != 0; return; }
        if (arr is char[] ca) { ca[index] = (char)(int)RequireIntBits(value); return; }
        if (arr is sbyte[] sba) { sba[index] = (sbyte)(int)RequireIntBits(value); return; }
        if (arr is byte[] bya) { bya[index] = (byte)(int)RequireIntBits(value); return; }
        if (arr is short[] sa) { sa[index] = (short)(int)RequireIntBits(value); return; }
        if (arr is ushort[] usa) { usa[index] = (ushort)(int)RequireIntBits(value); return; }
        StelemReflectionFallback(arr, index, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StelemReflectionFallback(Array arr, int index, VmValue value)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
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

    static void DoLeave(ref Frame f, ushort target)
    {
        f.Sp = 0;

        var start = _starts[f.MethodId];
        var end = MethodEnd(f.MethodId);
        if ((int)target >= end - start)
            throw Fault("branch out of range");

        var leaveIp = f.InstrRelIp;
        var hasBound = f.UnwindCount > 0 && f.UnwindStack != null && f.UnwindStack[f.UnwindCount - 1].Started;
        var boundStart = hasBound ? f.UnwindStack![f.UnwindCount - 1].HandlerStart : (ushort)0;
        var boundEnd = hasBound ? (int)f.UnwindStack![f.UnwindCount - 1].HandlerEnd : int.MaxValue;

        VmEhClause[]? finallyBatch = null;
        var finallyCount = 0;

        if ((uint)f.MethodId + 1 < (uint)_ehStarts.Length)
        {
            var ehBegin = _ehStarts[f.MethodId];
            var ehEnd = _ehStarts[f.MethodId + 1];
            for (var i = ehBegin; i < ehEnd; i++)
            {
                var c = _ehClauses[i];
                if (c.Kind != EhKindFinally)
                    continue;
                if (c.TryStart < boundStart || c.TryEnd > boundEnd)
                    continue;
                if (c.TryStart <= leaveIp && leaveIp < c.TryEnd
                    && !(c.TryStart <= target && target < c.TryEnd))
                {
                    AppendClause(ref finallyBatch, ref finallyCount, c);
                }
            }
        }

        if (finallyCount == 0)
        {
            PruneCatchStack(ref f, target);
            Branch(ref f, target);
            return;
        }

        PruneCatchStack(ref f, finallyBatch![0].HandlerStart);
        for (var i = finallyCount - 1; i >= 0; i--)
        {
            var c = finallyBatch[i];
            var isOuterLast = i == finallyCount - 1;
            var isInnerFirst = i == 0;
            PushUnwind(ref f, new UnwindEntry
            {
                HandlerStart = c.HandlerStart,
                HandlerEnd = c.HandlerEnd,
                IsException = false,
                HasResumeTarget = isOuterLast,
                ResumeTarget = isOuterLast ? target : (ushort)0,
                CatchClauseAfter = -1,
                PendingException = null,
                Started = isInnerFirst
            });
        }

        Branch(ref f, finallyBatch[0].HandlerStart);
    }

    static Exception? DoEndfinally(ref Frame[] frames, ref int depth)
    {
        ref var f = ref frames[depth];
        if (f.UnwindCount <= 0 || f.UnwindStack == null)
            throw Fault("endfinally outside handler");

        f.Sp = 0;
        f.UnwindCount--;
        var popped = f.UnwindStack[f.UnwindCount];
        f.UnwindStack[f.UnwindCount] = default;

        if (f.UnwindCount > 0 && !f.UnwindStack[f.UnwindCount - 1].Started)
        {
            ref var next = ref f.UnwindStack[f.UnwindCount - 1];
            next.Started = true;
            PruneCatchStack(ref f, next.HandlerStart);
            Branch(ref f, next.HandlerStart);
            return null;
        }

        if (popped.HasResumeTarget)
        {
            PruneCatchStack(ref f, popped.ResumeTarget);
            Branch(ref f, popped.ResumeTarget);
            return null;
        }

        if (popped.CatchClauseAfter >= 0)
        {
            var c = _ehClauses[popped.CatchClauseAfter];
            var caughtEx = popped.PendingException!;
            PruneCatchStack(ref f, c.HandlerStart);
            PushCatch(ref f, new CatchEntry
            {
                HandlerStart = c.HandlerStart,
                HandlerEnd = c.HandlerEnd,
                ActiveException = caughtEx
            });
            Push(ref f, O(caughtEx));
            Branch(ref f, c.HandlerStart);
            return null;
        }

        if (popped.IsException)
        {
            var pending = popped.PendingException!;
            if (f.UnwindCount > 0)
            {
                if (!TryHandleException(ref frames, ref depth, pending, abortTopUnwind: true))
                    return pending;
                return null;
            }

            frames[depth] = default;
            depth--;
            if (depth < 0)
                return pending;
            if (!TryHandleException(ref frames, ref depth, pending))
                return pending;
            return null;
        }

        throw Fault("corrupt unwind entry");
    }

    static void DoRethrow(ref Frame f)
    {
        var ip = f.InstrRelIp;
        if (f.CatchStack != null)
        {
            for (var i = f.CatchCount - 1; i >= 0; i--)
            {
                var ce = f.CatchStack[i];
                if (ce.HandlerStart <= ip && ip < ce.HandlerEnd)
                {
                    ExceptionDispatchInfo.Capture(ce.ActiveException).Throw();
                    return;
                }
            }
        }

        throw Fault("rethrow outside catch");
    }

    static bool TryHandleException(ref Frame[] frames, ref int depth, Exception ex, bool abortTopUnwind = false)
    {
        if (ex is VmFaultException)
            return false;

        while (depth >= 0)
        {
            ref var f = ref frames[depth];
            f.Sp = 0;
            var ip = f.InstrRelIp;

            var ehBegin = (uint)f.MethodId + 1 < (uint)_ehStarts.Length ? _ehStarts[f.MethodId] : 0;
            var ehEnd = (uint)f.MethodId + 1 < (uint)_ehStarts.Length ? _ehStarts[f.MethodId + 1] : 0;

            if (ehBegin < ehEnd)
            {
                VmEhClause[]? batch = null;
                var batchCount = 0;
                var matchedCatchIdx = -1;
                var hasPrevBound = false;
                var prevBoundStart = 0;
                var prevBoundEnd = 0;

                if (abortTopUnwind)
                {
                    abortTopUnwind = false;
                    if (f.UnwindCount > 0 && f.UnwindStack != null && f.UnwindStack[f.UnwindCount - 1].Started)
                    {
                        var aborted = PopCurrentUnwindBatch(ref f);
                        hasPrevBound = true;
                        prevBoundStart = aborted.HandlerStart;
                        prevBoundEnd = aborted.HandlerEnd;
                    }
                }

                while (true)
                {
                    var hasBound = f.UnwindCount > 0 && f.UnwindStack != null && f.UnwindStack[f.UnwindCount - 1].Started;
                    var boundStart = hasBound ? (int)f.UnwindStack![f.UnwindCount - 1].HandlerStart : 0;
                    var boundEnd = hasBound ? (int)f.UnwindStack![f.UnwindCount - 1].HandlerEnd : int.MaxValue;

                    for (var i = ehBegin; i < ehEnd; i++)
                    {
                        var c = _ehClauses[i];
                        if (c.TryStart < boundStart || c.TryEnd > boundEnd)
                            continue;
                        if (hasPrevBound && c.TryStart >= prevBoundStart && c.TryEnd <= prevBoundEnd)
                            continue;
                        if (ip < c.TryStart || ip >= c.TryEnd)
                            continue;

                        if (c.Kind == EhKindCatch)
                        {
                            if (MatchesCatchType(c.CatchTypeIdx, ex))
                            {
                                matchedCatchIdx = i;
                                break;
                            }
                        }
                        else if (c.Kind == EhKindFinally || c.Kind == EhKindFault)
                        {
                            AppendClause(ref batch, ref batchCount, c);
                        }
                    }

                    // Keep enclosing Started unwind entries intact when inner handlers (batch) or an inner catch
                    // keep execution inside their [HandlerStart, HandlerEnd) range.
                    if (matchedCatchIdx >= 0 || batchCount > 0 || !hasBound)
                        break;

                    var aborted = PopCurrentUnwindBatch(ref f);
                    prevBoundStart = aborted.HandlerStart;
                    prevBoundEnd = aborted.HandlerEnd;
                    hasPrevBound = true;
                }

                if (batchCount > 0)
                {
                    PruneCatchStack(ref f, batch![0].HandlerStart);
                    for (var i = batchCount - 1; i >= 0; i--)
                    {
                        var c = batch[i];
                        var isOuterLast = i == batchCount - 1;
                        var isInnerFirst = i == 0;
                        PushUnwind(ref f, new UnwindEntry
                        {
                            HandlerStart = c.HandlerStart,
                            HandlerEnd = c.HandlerEnd,
                            IsException = isOuterLast,
                            HasResumeTarget = false,
                            ResumeTarget = 0,
                            CatchClauseAfter = isOuterLast ? matchedCatchIdx : -1,
                            PendingException = isOuterLast ? ex : null,
                            Started = isInnerFirst
                        });
                    }

                    Branch(ref f, batch[0].HandlerStart);
                    return true;
                }

                if (matchedCatchIdx >= 0)
                {
                    var catchClause = _ehClauses[matchedCatchIdx];
                    PruneCatchStack(ref f, catchClause.HandlerStart);
                    PushCatch(ref f, new CatchEntry
                    {
                        HandlerStart = catchClause.HandlerStart,
                        HandlerEnd = catchClause.HandlerEnd,
                        ActiveException = ex
                    });
                    Push(ref f, O(ex));
                    Branch(ref f, catchClause.HandlerStart);
                    return true;
                }
            }
            else
            {
                abortTopUnwind = false;
                if (f.UnwindCount > 0 && f.UnwindStack != null)
                {
                    Array.Clear(f.UnwindStack, 0, f.UnwindCount);
                    f.UnwindCount = 0;
                }
            }

            frames[depth] = default;
            depth--;
        }

        return false;
    }

    static UnwindEntry PopCurrentUnwindBatch(ref Frame f)
    {
        f.UnwindCount--;
        var popped = f.UnwindStack![f.UnwindCount];
        f.UnwindStack[f.UnwindCount] = default;
        while (f.UnwindCount > 0 && !f.UnwindStack[f.UnwindCount - 1].Started)
        {
            f.UnwindCount--;
            f.UnwindStack[f.UnwindCount] = default;
        }
        return popped;
    }

    static void AppendClause(ref VmEhClause[]? arr, ref int count, VmEhClause clause)
    {
        if (arr == null)
        {
            arr = new VmEhClause[4];
        }
        else if (count >= arr.Length)
        {
            var next = new VmEhClause[arr.Length * 2];
            Array.Copy(arr, next, count);
            arr = next;
        }

        arr[count++] = clause;
    }

    static void PushUnwind(ref Frame f, UnwindEntry entry)
    {
        if (f.UnwindStack == null)
        {
            f.UnwindStack = new UnwindEntry[4];
        }
        else if (f.UnwindCount >= f.UnwindStack.Length)
        {
            var next = new UnwindEntry[f.UnwindStack.Length * 2];
            Array.Copy(f.UnwindStack, next, f.UnwindCount);
            f.UnwindStack = next;
        }

        f.UnwindStack[f.UnwindCount++] = entry;
    }

    static void PushCatch(ref Frame f, CatchEntry entry)
    {
        if (f.CatchStack == null)
        {
            f.CatchStack = new CatchEntry[4];
        }
        else if (f.CatchCount >= f.CatchStack.Length)
        {
            var next = new CatchEntry[f.CatchStack.Length * 2];
            Array.Copy(f.CatchStack, next, f.CatchCount);
            f.CatchStack = next;
        }

        f.CatchStack[f.CatchCount++] = entry;
    }

    static void PruneCatchStack(ref Frame f, ushort ip)
    {
        if (f.CatchStack == null || f.CatchCount == 0)
            return;
        while (f.CatchCount > 0)
        {
            var top = f.CatchStack[f.CatchCount - 1];
            if (top.HandlerStart <= ip && ip < top.HandlerEnd)
                break;
            f.CatchCount--;
            f.CatchStack[f.CatchCount] = default;
        }
    }

    static bool MatchesCatchType(int typeIndex, Exception ex)
    {
        if (typeIndex == 0xFFFF)
            return true;
        if ((uint)typeIndex >= (uint)_types.Length)
            throw Fault("invalid type");
        if (_hasStaticMetadata && (_typeKinds[typeIndex] & 0x80) != 0)
        {
            if (TryIsinstDirect(typeIndex, ex, out var matched))
                return matched != null;
        }

        return MatchesExceptionTypeFallback(typeIndex, ex);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool MatchesExceptionTypeFallback(int typeIndex, Exception ex)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var type = ResolveTypeByIndex(typeIndex);
        return type.IsInstanceOfType(ex);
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
        if (_hasStaticMetadata)
        {
            var index = ReadU16(ref f);
            if ((uint)index >= (uint)_fieldKinds.Length)
                throw Fault("invalid field");
            var kindEntry = _fieldKinds[index];
            if ((kindEntry & 0x80) != 0)
            {
                object? receiver = null;
                if (!isStatic)
                {
                    var rv = Pop(ref f);
                    if (rv.Type != VmType.O)
                        throw Fault("type mismatch");
                    receiver = rv.Ref;
                    if (receiver == null)
                        throw new NullReferenceException();
                }

                if (TryReadFieldDirect(index, receiver, out var result))
                {
                    Push(ref f, FromClrKind(result, (byte)(kindEntry & 0x0F)));
                    return;
                }

                LdFldDirectFallback(index, receiver, ref f);
                return;
            }

            LdFldReflectionFallback(index, isStatic, ref f);
            return;
        }

        LdFldReflectionLegacy(ref f, isStatic);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LdFldDirectFallback(int index, object? receiver, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var field = ResolveFieldByIndex(index);
        Push(ref f, FromClr(field.GetValue(receiver), field.FieldType));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LdFldReflectionFallback(int index, bool isStatic, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var field = ResolveFieldByIndex(index);
        object receiver = null!;
        if (!isStatic)
        {
            receiver = ToClr(Pop(ref f), field.DeclaringType!);
            if (receiver == null)
                throw new NullReferenceException();
        }

        Push(ref f, FromClr(field.GetValue(receiver), field.FieldType));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LdFldReflectionLegacy(ref Frame f, bool isStatic)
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
        if (_hasStaticMetadata)
        {
            var index = ReadU16(ref f);
            if ((uint)index >= (uint)_fieldKinds.Length)
                throw Fault("invalid field");
            var kindEntry = _fieldKinds[index];
            if ((kindEntry & 0x80) != 0)
            {
                var val = ToClrByKind(Pop(ref f), (byte)(kindEntry & 0x0F));
                object? receiver = null;
                if (!isStatic)
                {
                    var rv = Pop(ref f);
                    if (rv.Type != VmType.O)
                        throw Fault("type mismatch");
                    receiver = rv.Ref;
                    if (receiver == null)
                        throw new NullReferenceException();
                }

                if (TryWriteFieldDirect(index, receiver, val))
                    return;

                StFldDirectFallback(index, receiver, val);
                return;
            }

            StFldReflectionFallback(index, isStatic, ref f);
            return;
        }

        StFldReflectionLegacy(ref f, isStatic);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StFldDirectFallback(int index, object? receiver, object? val)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var field = ResolveFieldByIndex(index);
        field.SetValue(receiver, val);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StFldReflectionFallback(int index, bool isStatic, ref Frame f)
    {
        if (_staticDispatchOnly)
            throw Fault("reflection disabled");
        var field = ResolveFieldByIndex(index);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StFldReflectionLegacy(ref Frame f, bool isStatic)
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

    static MethodBase ResolveMethodByIndex(int index)
    {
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

    static FieldInfo ResolveFieldByIndex(int index)
    {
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

    static Type ResolveTypeByIndex(int index)
    {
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

    static MethodBase ReadMethod(ref Frame f) => ResolveMethodByIndex(ReadU16(ref f));
    static FieldInfo ReadField(ref Frame f) => ResolveFieldByIndex(ReadU16(ref f));
    static Type ReadType(ref Frame f) => ResolveTypeByIndex(ReadU16(ref f));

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
    // one tiny helper per member on RuntimeProfile.Default, or leaves them returning null when static-dispatch-only.
    static MethodBase? ResolveMethod(int index) => null;
    static FieldInfo? ResolveField(int index) => null;
    static Type? ResolveType(int index) => null;
    static Type? ResolveReturnType(int index) => null;
    static Type? ResolveArgumentType(int index) => null;

    // Static-dispatch stubs rewritten by VmImporter into switch dispatchers over [NoInlining] direct IL helpers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryInvokeDirect(int methodIndex, object? target, object?[] args, bool isVirt, out object? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryNewobjDirect(int methodIndex, object?[] args, out object? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadFieldDirect(int fieldIndex, object? target, out object? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryWriteFieldDirect(int fieldIndex, object? target, object? value)
    {
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryNewarrDirect(int typeIndex, int length, out Array? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryIsinstDirect(int typeIndex, object? value, out object? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryCastclassDirect(int typeIndex, object? value, out object? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryBoxDirect(int typeIndex, long bits, object? refVal, out object? result)
    {
        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryUnboxAnyDirect(int typeIndex, object? value, out long bits, out object? refVal, out byte vmType)
    {
        bits = 0;
        refVal = null;
        vmType = 0;
        return false;
    }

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

    static string ReadPoolString(int index)
    {
        if ((uint)index >= (uint)_strPoolCount || _poolKey.Length != 32)
            throw Fault("invalid string pool index");
        var cached = Volatile.Read(ref _poolStrings[index]);
        if (cached != null)
            return cached;

        var headerOffset = 4L + (long)index * 4L;
        if (headerOffset > _strPoolBlob.Length - 4)
            throw Fault("corrupt string pool");
        var cursor = ReadBlobI32(_strPoolBlob, (int)headerOffset);
        var tableEnd = 4L + (long)_strPoolCount * 4L;
        if (cursor < tableEnd || cursor > _strPoolBlob.Length - 8)
            throw Fault("corrupt string pool entry");

        var salt = unchecked((uint)ReadBlobI32(_strPoolBlob, cursor));
        var expectedSalt = unchecked((uint)PoolMask64(_poolKey, index ^ unchecked((int)0x517CC1B7)));
        if (salt != expectedSalt)
            throw Fault("invalid string pool key");

        var maskedLen = ReadBlobI32(_strPoolBlob, cursor + 4);
        var len = maskedLen ^ unchecked((int)(PoolMask64(_poolKey, index) ^ salt));
        var dataPos = cursor + 8;
        if (len < 0 || len > _strPoolBlob.Length - dataPos)
            throw Fault("corrupt string pool length");

        var bytes = new byte[len];
        for (var j = 0; j < len; j += 8)
        {
            var block = Arx64(_poolKey, StringPoolDomain, index, salt, (uint)(j >> 3));
            var limit = len - j < 8 ? len - j : 8;
            for (var k = 0; k < limit; k++)
                bytes[j + k] = (byte)(_strPoolBlob[dataPos + j + k] ^ (byte)(block >> (k * 8)));
        }

        var text = string.Intern(Encoding.UTF8.GetString(bytes));
        Volatile.Write(ref _poolStrings[index], text);
        return text;
    }

    static long ReadConstPoolBits(int index)
    {
        if ((uint)index >= (uint)_constPoolCount || _poolKey.Length != 32)
            throw Fault("invalid constant pool index");
        var pos = (long)index * 8L;
        if (pos > _constPoolBlob.Length - 8)
            throw Fault("corrupt constant pool");
        var lo = (uint)ReadBlobI32(_constPoolBlob, (int)pos);
        var hi = (uint)ReadBlobI32(_constPoolBlob, (int)pos + 4);
        var masked = (long)lo | ((long)hi << 32);
        return masked ^ PoolMask64(_poolKey, index);
    }

    static long PoolMask64(byte[] poolKey, int entryIndex)
    {
        unchecked
        {
            return (long)Arx64(poolKey, ConstantPoolDomain, entryIndex, (uint)entryIndex * 0x85EBCA6Bu, 0u);
        }
    }

    static ulong Arx64(byte[] poolKey, uint domain, int entryIndex, uint salt, uint blockIndex)
    {
        unchecked
        {
            var a = ReadKeyU32(poolKey, 0) ^ ReadKeyU32(poolKey, 16) ^ domain;
            var b = ReadKeyU32(poolKey, 4) ^ ReadKeyU32(poolKey, 20) ^ (uint)entryIndex;
            var c = ReadKeyU32(poolKey, 8) ^ ReadKeyU32(poolKey, 24) ^ salt;
            var d = ReadKeyU32(poolKey, 12) ^ ReadKeyU32(poolKey, 28) ^ blockIndex;

            for (var r = 0; r < 8; r++)
            {
                a += b; d ^= a; d = (d << 16) | (d >> 16);
                c += d; b ^= c; b = (b << 12) | (b >> 20);
                a += b; d ^= a; d = (d << 8) | (d >> 24);
                c += d; b ^= c; b = (b << 7) | (b >> 25);
                a ^= ReadKeyU32(poolKey, (r & 7) * 4);
                c += ReadKeyU32(poolKey, ((r + 3) & 7) * 4) + 0x9E3779B9u;
            }

            var lo = a ^ c;
            var hi = b ^ d;
            return (ulong)lo | ((ulong)hi << 32);
        }
    }

    static uint ReadKeyU32(byte[] key, int offset) =>
        (uint)(key[offset] | (key[offset + 1] << 8) | (key[offset + 2] << 16) | (key[offset + 3] << 24));

    static int ReadBlobI32(byte[] blob, int offset) =>
        blob[offset] | (blob[offset + 1] << 8) | (blob[offset + 2] << 16) | (blob[offset + 3] << 24);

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
            ? (_hasStaticMetadata && (uint)(_argumentOffsets[f.MethodId] + index) < (uint)_argumentKinds.Length
                ? CoerceFloatSlotKind(value, _argumentKinds[_argumentOffsets[f.MethodId] + index])
                : CoerceArgTypeFallback(value, _argumentOffsets[f.MethodId] + index))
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

    internal static long PackR4(float v) => FloatBits(v);
    internal static long PackR8(double v) => DoubleBits(v);
    internal static float UnpackR4(long bits) => Int32BitsToSingle((int)bits);
    internal static double UnpackR8(long bits) => Int64BitsToDouble(bits);

    static InvalidOperationException Fault(string message) =>
        new VmFaultException("Obfy VM: " + message);
}
