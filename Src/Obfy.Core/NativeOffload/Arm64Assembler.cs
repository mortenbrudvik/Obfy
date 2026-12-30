using System.Buffers.Binary;

namespace Obfy.Core.NativeOffload;

internal enum Arm64Reg : byte
{
    X0 = 0,
    X1 = 1,
    X2 = 2,
    X3 = 3,
    X4 = 4,
    X5 = 5,
    X6 = 6,
    X7 = 7,
    X8 = 8,
    X9 = 9,
    X10 = 10,
    X11 = 11,
    X12 = 12,
    X13 = 13,
    X14 = 14,
    X15 = 15,
    X16 = 16,
    X17 = 17,
    // X18 is reserved as platform register on Windows/macOS ARM64; never allocate it.
    X19 = 19,
    X20 = 20,
    X21 = 21,
    X22 = 22,
    X23 = 23,
    X24 = 24,
    X25 = 25,
    X26 = 26,
    X27 = 27,
    X28 = 28,
    Fp = 29,
    Lr = 30,
    Sp = 31,
    Xzr = 31
}

internal enum Arm64FpReg : byte
{
    V0 = 0,
    V1 = 1,
    V2 = 2,
    V3 = 3,
    V4 = 4,
    V5 = 5,
    V6 = 6,
    V7 = 7
}

internal enum Arm64Cond : byte
{
    EQ = 0x0,
    NE = 0x1,
    CS = 0x2,
    HS = 0x2,
    CC = 0x3,
    LO = 0x3,
    MI = 0x4,
    PL = 0x5,
    VS = 0x6,
    VC = 0x7,
    HI = 0x8,
    LS = 0x9,
    GE = 0xA,
    LT = 0xB,
    GT = 0xC,
    LE = 0xD,
    AL = 0xE
}

/// <summary>
/// Pure-C# fixed-width 32-bit little-endian AArch64 (ARMv8-A) position-independent machine code emitter
/// for AAPCS64 leaf methods. Uses only caller-saved GPRs (<c>X0..X17</c>, never <c>X18</c> or <c>X19..X28</c>)
/// and caller-saved FP registers (<c>V0..V7</c>) plus <c>FP (X29)</c>/<c>LR (X30)</c>/<c>SP</c>.
/// </summary>
internal sealed class Arm64Assembler
{
    private readonly List<byte> _code = new(256);
    private readonly List<int> _labels = new();
    private readonly List<Fixup> _fixups = new();
    private readonly List<JumpTable> _jumpTables = new();

    private enum FixupKind : byte
    {
        Branch26,
        Branch19,
        Adr21
    }

    private readonly record struct Fixup(int PatchOffset, int TargetLabel, FixupKind Kind);

    private readonly record struct JumpTable(
        int TableLabel,
        int[] TargetLabels,
        int FallthroughLabel,
        int TableLength,
        int OddMult,
        int AddOffset,
        int EntryMask);

    public int Position => _code.Count;

    public int DefineLabel()
    {
        var id = _labels.Count;
        _labels.Add(-1);
        return id;
    }

    public void MarkLabel(int label)
    {
        if (_labels[label] >= 0)
            throw new InvalidOperationException($"Label {label} was already marked.");
        _labels[label] = _code.Count;
    }

    public void EmitPrologue(int frameSize)
    {
        if (frameSize < 0 || frameSize > IlToX64Compiler.MaxFrameSize || (frameSize & 15) != 0)
            throw new ArgumentOutOfRangeException(nameof(frameSize), "Frame size must be non-negative, at most 4096 bytes, and 16-byte aligned.");

        StpPre(Arm64Reg.Fp, Arm64Reg.Lr, Arm64Reg.Sp, -16);
        MovSp(Arm64Reg.Fp, Arm64Reg.Sp);
        if (frameSize > 0)
            SubSpImm(frameSize);
    }

    public void EmitEpilogue()
    {
        MovSp(Arm64Reg.Sp, Arm64Reg.Fp);
        LdpPost(Arm64Reg.Fp, Arm64Reg.Lr, Arm64Reg.Sp, 16);
        Ret();
    }

    /// <summary>STP Xt1, Xt2, [Xn, #imm]! (64-bit signed pre-index, imm multiple of 8 in [-512, 504]).</summary>
    public void StpPre(Arm64Reg rt1, Arm64Reg rt2, Arm64Reg rn, int imm)
    {
        if ((imm & 7) != 0 || imm < -512 || imm > 504)
            throw new ArgumentOutOfRangeException(nameof(imm));
        var imm7 = (uint)((imm >> 3) & 0x7F);
        EmitWord(0xA9800000u | (imm7 << 15) | ((uint)rt2 << 10) | ((uint)rn << 5) | (uint)rt1);
    }

    /// <summary>LDP Xt1, Xt2, [Xn], #imm (64-bit signed post-index, imm multiple of 8 in [-512, 504]).</summary>
    public void LdpPost(Arm64Reg rt1, Arm64Reg rt2, Arm64Reg rn, int imm)
    {
        if ((imm & 7) != 0 || imm < -512 || imm > 504)
            throw new ArgumentOutOfRangeException(nameof(imm));
        var imm7 = (uint)((imm >> 3) & 0x7F);
        EmitWord(0xA8C00000u | (imm7 << 15) | ((uint)rt2 << 10) | ((uint)rn << 5) | (uint)rt1);
    }

    /// <summary>MOV Xd/SP, Xn/SP (encoded as ADD Xd, Xn, #0 so SP=31 is valid).</summary>
    public void MovSp(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x91000000u | ((uint)src << 5) | (uint)dst);

    /// <summary>SUB SP, SP, #imm (supports 0..16777215 via optional LSL #12 split).</summary>
    public void SubSpImm(int imm)
    {
        if (imm < 0 || imm > 0xFFFFFF)
            throw new ArgumentOutOfRangeException(nameof(imm));
        var hi = (uint)(imm >> 12);
        var lo = (uint)(imm & 0xFFF);
        if (hi != 0)
            EmitWord(0xD1400000u | (hi << 10) | ((uint)Arm64Reg.Sp << 5) | (uint)Arm64Reg.Sp);
        if (lo != 0 || hi == 0)
            EmitWord(0xD1000000u | (lo << 10) | ((uint)Arm64Reg.Sp << 5) | (uint)Arm64Reg.Sp);
    }

    /// <summary>ADD SP, SP, #imm (supports 0..16777215 via optional LSL #12 split).</summary>
    public void AddSpImm(int imm)
    {
        if (imm < 0 || imm > 0xFFFFFF)
            throw new ArgumentOutOfRangeException(nameof(imm));
        var hi = (uint)(imm >> 12);
        var lo = (uint)(imm & 0xFFF);
        if (hi != 0)
            EmitWord(0x91400000u | (hi << 10) | ((uint)Arm64Reg.Sp << 5) | (uint)Arm64Reg.Sp);
        if (lo != 0 || hi == 0)
            EmitWord(0x91000000u | (lo << 10) | ((uint)Arm64Reg.Sp << 5) | (uint)Arm64Reg.Sp);
    }

    /// <summary>RET (returns to X30/LR).</summary>
    public void Ret() => EmitWord(0xD65F03C0u);

    /// <summary>BR Xn.</summary>
    public void Br(Arm64Reg rn) => EmitWord(0xD61F0000u | ((uint)rn << 5));

    /// <summary>MOV Wd, Wm (zero-extends low 32 bits into Xd; encoded as ORR Wd, WZR, Wm).</summary>
    public void Mov32(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x2A0003E0u | ((uint)src << 16) | (uint)dst);

    /// <summary>MOV Xd, Xm (encoded as ORR Xd, XZR, Xm; do not use with SP).</summary>
    public void Mov64(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0xAA0003E0u | ((uint)src << 16) | (uint)dst);

    public void Movz32(Arm64Reg dst, ushort imm16, int shift16 = 0)
    {
        if ((uint)shift16 > 1)
            throw new ArgumentOutOfRangeException(nameof(shift16));
        EmitWord(0x52800000u | ((uint)shift16 << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void Movk32(Arm64Reg dst, ushort imm16, int shift16)
    {
        if ((uint)shift16 > 1)
            throw new ArgumentOutOfRangeException(nameof(shift16));
        EmitWord(0x72800000u | ((uint)shift16 << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void Movz64(Arm64Reg dst, ushort imm16, int shift16 = 0)
    {
        if ((uint)shift16 > 3)
            throw new ArgumentOutOfRangeException(nameof(shift16));
        EmitWord(0xD2800000u | ((uint)shift16 << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void Movk64(Arm64Reg dst, ushort imm16, int shift16)
    {
        if ((uint)shift16 > 3)
            throw new ArgumentOutOfRangeException(nameof(shift16));
        EmitWord(0xF2800000u | ((uint)shift16 << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void MovImm32(Arm64Reg dst, int value)
    {
        var u = unchecked((uint)value);
        var lo = (ushort)(u & 0xFFFF);
        var hi = (ushort)(u >> 16);
        if (hi == 0)
        {
            Movz32(dst, lo, 0);
        }
        else if (lo == 0)
        {
            Movz32(dst, hi, 1);
        }
        else
        {
            Movz32(dst, lo, 0);
            Movk32(dst, hi, 1);
        }
    }

    public void MovImm64(Arm64Reg dst, long value)
    {
        var u = unchecked((ulong)value);
        if (u == 0)
        {
            Movz64(dst, 0, 0);
            return;
        }

        var emittedFirst = false;
        for (var hw = 0; hw < 4; hw++)
        {
            var chunk = (ushort)((u >> (hw * 16)) & 0xFFFF);
            if (chunk == 0)
                continue;

            if (!emittedFirst)
            {
                Movz64(dst, chunk, hw);
                emittedFirst = true;
            }
            else
            {
                Movk64(dst, chunk, hw);
            }
        }
    }

    /// <summary>LDR Wt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 4 in [0, 16380]).</summary>
    public void Ldr32(Arm64Reg dst, Arm64Reg baseReg, int offset)
    {
        if ((offset & 3) != 0 || offset < 0 || offset > 16380)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xB9400000u | ((uint)(offset >> 2) << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>STR Wt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 4 in [0, 16380]).</summary>
    public void Str32(Arm64Reg src, Arm64Reg baseReg, int offset)
    {
        if ((offset & 3) != 0 || offset < 0 || offset > 16380)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xB9000000u | ((uint)(offset >> 2) << 10) | ((uint)baseReg << 5) | (uint)src);
    }

    /// <summary>LDR Xt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 8 in [0, 32760]).</summary>
    public void Ldr64(Arm64Reg dst, Arm64Reg baseReg, int offset)
    {
        if ((offset & 7) != 0 || offset < 0 || offset > 32760)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xF9400000u | ((uint)(offset >> 3) << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>STR Xt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 8 in [0, 32760]).</summary>
    public void Str64(Arm64Reg src, Arm64Reg baseReg, int offset)
    {
        if ((offset & 7) != 0 || offset < 0 || offset > 32760)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xF9000000u | ((uint)(offset >> 3) << 10) | ((uint)baseReg << 5) | (uint)src);
    }

    /// <summary>LDRB Wt, [Xn, #offset] (unsigned 12-bit offset in [0, 4095]).</summary>
    public void Ldrb(Arm64Reg dst, Arm64Reg baseReg, int offset = 0)
    {
        if (offset < 0 || offset > 4095)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0x39400000u | ((uint)offset << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>LDRSB Wt, [Xn, #offset] (sign-extending byte load to 32-bit).</summary>
    public void Ldrsb32(Arm64Reg dst, Arm64Reg baseReg, int offset = 0)
    {
        if (offset < 0 || offset > 4095)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0x39C00000u | ((uint)offset << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>STRB Wt, [Xn, #offset].</summary>
    public void Strb(Arm64Reg src, Arm64Reg baseReg, int offset = 0)
    {
        if (offset < 0 || offset > 4095)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0x39000000u | ((uint)offset << 10) | ((uint)baseReg << 5) | (uint)src);
    }

    /// <summary>LDRH Wt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 2 in [0, 8190]).</summary>
    public void Ldrh(Arm64Reg dst, Arm64Reg baseReg, int offset = 0)
    {
        if ((offset & 1) != 0 || offset < 0 || offset > 8190)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0x79400000u | ((uint)(offset >> 1) << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>LDRSH Wt, [Xn, #offset] (sign-extending 16-bit load to 32-bit).</summary>
    public void Ldrsh32(Arm64Reg dst, Arm64Reg baseReg, int offset = 0)
    {
        if ((offset & 1) != 0 || offset < 0 || offset > 8190)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0x79C00000u | ((uint)(offset >> 1) << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>STRH Wt, [Xn, #offset].</summary>
    public void Strh(Arm64Reg src, Arm64Reg baseReg, int offset = 0)
    {
        if ((offset & 1) != 0 || offset < 0 || offset > 8190)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0x79000000u | ((uint)(offset >> 1) << 10) | ((uint)baseReg << 5) | (uint)src);
    }

    /// <summary>ADD Xd, Xn, #imm12 (supports SP as Xn for frame-slot addressing).</summary>
    public void AddImm64(Arm64Reg dst, Arm64Reg src, int imm12)
    {
        if (imm12 < 0 || imm12 > 4095)
            throw new ArgumentOutOfRangeException(nameof(imm12));
        EmitWord(0x91000000u | ((uint)imm12 << 10) | ((uint)src << 5) | (uint)dst);
    }

    /// <summary>LDR Wt, [Xn, Xm] (unscaled register offset).</summary>
    public void Ldr32RegOffset(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg indexReg) =>
        EmitWord(0xB8606800u | ((uint)indexReg << 16) | ((uint)baseReg << 5) | (uint)dst);

    /// <summary>STR Wt, [Xn, Xm] (unscaled register offset).</summary>
    public void Str32RegOffset(Arm64Reg src, Arm64Reg baseReg, Arm64Reg indexReg) =>
        EmitWord(0xB8206800u | ((uint)indexReg << 16) | ((uint)baseReg << 5) | (uint)src);

    /// <summary>LDR Xt, [Xn, Xm] (unscaled register offset).</summary>
    public void Ldr64RegOffset(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg indexReg) =>
        EmitWord(0xF8606800u | ((uint)indexReg << 16) | ((uint)baseReg << 5) | (uint)dst);

    /// <summary>STR Xt, [Xn, Xm] (unscaled register offset).</summary>
    public void Str64RegOffset(Arm64Reg src, Arm64Reg baseReg, Arm64Reg indexReg) =>
        EmitWord(0xF8206800u | ((uint)indexReg << 16) | ((uint)baseReg << 5) | (uint)src);

    /// <summary>LDR Wt, [Xn, Xm, LSL #2] (32-bit scaled table load).</summary>
    public void LdrWRegOffsetScaled(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg indexReg) =>
        EmitWord(0xB8607800u | ((uint)indexReg << 16) | ((uint)baseReg << 5) | (uint)dst);

    /// <summary>LDRSW Xt, [Xn, Xm, LSL #2] (signed 32-bit scaled table load, sign-extended to 64-bit).</summary>
    public void LdrswRegOffsetScaled(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg indexReg) =>
        EmitWord(0xB8A07800u | ((uint)indexReg << 16) | ((uint)baseReg << 5) | (uint)dst);

    public void Add32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x0B000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Add64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x8B000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Sub32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x4B000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Sub64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0xCB000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Neg32(Arm64Reg dst, Arm64Reg src) => Sub32(dst, Arm64Reg.Xzr, src);
    public void Neg64(Arm64Reg dst, Arm64Reg src) => Sub64(dst, Arm64Reg.Xzr, src);

    public void Mul32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x1B007C00u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Mul64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x9B007C00u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    /// <summary>MSUB Wd, Wn, Wm, Wa => Wd = Wa - Wn * Wm.</summary>
    public void Msub32(Arm64Reg dst, Arm64Reg rn, Arm64Reg rm, Arm64Reg ra) =>
        EmitWord(0x1B008000u | ((uint)rm << 16) | ((uint)ra << 10) | ((uint)rn << 5) | (uint)dst);

    /// <summary>MSUB Xd, Xn, Xm, Xa => Xd = Xa - Xn * Xm.</summary>
    public void Msub64(Arm64Reg dst, Arm64Reg rn, Arm64Reg rm, Arm64Reg ra) =>
        EmitWord(0x9B008000u | ((uint)rm << 16) | ((uint)ra << 10) | ((uint)rn << 5) | (uint)dst);

    public void Sdiv32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x1AC00C00u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Sdiv64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x9AC00C00u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Udiv32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x1AC00800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Udiv64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x9AC00800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void And32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x0A000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void And64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x8A000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Orr32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x2A000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Orr64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0xAA000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Eor32(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x4A000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Eor64(Arm64Reg dst, Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0xCA000000u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void Mvn32(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x2A2003E0u | ((uint)src << 16) | (uint)dst);

    public void Mvn64(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0xAA2003E0u | ((uint)src << 16) | (uint)dst);

    public void Lslv32(Arm64Reg dst, Arm64Reg val, Arm64Reg shift) =>
        EmitWord(0x1AC02000u | ((uint)shift << 16) | ((uint)val << 5) | (uint)dst);

    public void Lslv64(Arm64Reg dst, Arm64Reg val, Arm64Reg shift) =>
        EmitWord(0x9AC02000u | ((uint)shift << 16) | ((uint)val << 5) | (uint)dst);

    public void Lsrv32(Arm64Reg dst, Arm64Reg val, Arm64Reg shift) =>
        EmitWord(0x1AC02400u | ((uint)shift << 16) | ((uint)val << 5) | (uint)dst);

    public void Lsrv64(Arm64Reg dst, Arm64Reg val, Arm64Reg shift) =>
        EmitWord(0x9AC02400u | ((uint)shift << 16) | ((uint)val << 5) | (uint)dst);

    public void Asrv32(Arm64Reg dst, Arm64Reg val, Arm64Reg shift) =>
        EmitWord(0x1AC02800u | ((uint)shift << 16) | ((uint)val << 5) | (uint)dst);

    public void Asrv64(Arm64Reg dst, Arm64Reg val, Arm64Reg shift) =>
        EmitWord(0x9AC02800u | ((uint)shift << 16) | ((uint)val << 5) | (uint)dst);

    public void Sxtb(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x13001C00u | ((uint)src << 5) | (uint)dst);

    public void Sxth(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x13003C00u | ((uint)src << 5) | (uint)dst);

    public void Sxtw(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x93407C00u | ((uint)src << 5) | (uint)dst);

    public void Uxtb(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x53001C00u | ((uint)src << 5) | (uint)dst);

    public void Uxth(Arm64Reg dst, Arm64Reg src) =>
        EmitWord(0x53003C00u | ((uint)src << 5) | (uint)dst);

    public void Cmp32(Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0x6B00001Fu | ((uint)rhs << 16) | ((uint)lhs << 5));

    public void Cmp64(Arm64Reg lhs, Arm64Reg rhs) =>
        EmitWord(0xEB00001Fu | ((uint)rhs << 16) | ((uint)lhs << 5));

    public void Cset(Arm64Reg dst, Arm64Cond cond) =>
        EmitWord(0x1A9F07E0u | (((uint)cond ^ 1u) << 12) | (uint)dst);

    public void B(int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Branch26));
        EmitWord(0x14000000u);
    }

    public void BCond(Arm64Cond cond, int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Branch19));
        EmitWord(0x54000000u | (uint)cond);
    }

    public void Cbz32(Arm64Reg reg, int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Branch19));
        EmitWord(0x34000000u | (uint)reg);
    }

    public void Cbnz32(Arm64Reg reg, int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Branch19));
        EmitWord(0x35000000u | (uint)reg);
    }

    public void Cbz64(Arm64Reg reg, int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Branch19));
        EmitWord(0xB4000000u | (uint)reg);
    }

    public void Cbnz64(Arm64Reg reg, int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Branch19));
        EmitWord(0xB5000000u | (uint)reg);
    }

    public void Adr(Arm64Reg dst, int label)
    {
        _fixups.Add(new Fixup(_code.Count, label, FixupKind.Adr21));
        EmitWord(0x10000000u | (uint)dst);
    }

    // --- Scalar Floating-Point (Single S and Double D) ---

    /// <summary>LDR St, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 4 in [0, 16380]).</summary>
    public void LdrS(Arm64FpReg dst, Arm64Reg baseReg, int offset)
    {
        if ((offset & 3) != 0 || offset < 0 || offset > 16380)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xBD400000u | ((uint)(offset >> 2) << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>STR St, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 4 in [0, 16380]).</summary>
    public void StrS(Arm64FpReg src, Arm64Reg baseReg, int offset)
    {
        if ((offset & 3) != 0 || offset < 0 || offset > 16380)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xBD000000u | ((uint)(offset >> 2) << 10) | ((uint)baseReg << 5) | (uint)src);
    }

    /// <summary>LDR Dt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 8 in [0, 32760]).</summary>
    public void LdrD(Arm64FpReg dst, Arm64Reg baseReg, int offset)
    {
        if ((offset & 7) != 0 || offset < 0 || offset > 32760)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xFD400000u | ((uint)(offset >> 3) << 10) | ((uint)baseReg << 5) | (uint)dst);
    }

    /// <summary>STR Dt, [Xn, #offset] (unsigned scaled 12-bit offset, multiple of 8 in [0, 32760]).</summary>
    public void StrD(Arm64FpReg src, Arm64Reg baseReg, int offset)
    {
        if ((offset & 7) != 0 || offset < 0 || offset > 32760)
            throw new ArgumentOutOfRangeException(nameof(offset));
        EmitWord(0xFD000000u | ((uint)(offset >> 3) << 10) | ((uint)baseReg << 5) | (uint)src);
    }

    public void FmovGprToS(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x1E270000u | ((uint)src << 5) | (uint)dst);

    public void FmovSToGpr(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x1E260000u | ((uint)src << 5) | (uint)dst);

    public void FmovGprToD(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x9E670000u | ((uint)src << 5) | (uint)dst);

    public void FmovDToGpr(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x9E660000u | ((uint)src << 5) | (uint)dst);

    public void FaddS(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E202800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FsubS(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E203800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FmulS(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E200800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FdivS(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E201800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FnegS(Arm64FpReg dst, Arm64FpReg src) =>
        EmitWord(0x1E214000u | ((uint)src << 5) | (uint)dst);

    public void FaddD(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E602800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FsubD(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E603800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FmulD(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E600800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FdivD(Arm64FpReg dst, Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E601800u | ((uint)rhs << 16) | ((uint)lhs << 5) | (uint)dst);

    public void FnegD(Arm64FpReg dst, Arm64FpReg src) =>
        EmitWord(0x1E614000u | ((uint)src << 5) | (uint)dst);

    public void FcmpS(Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E202000u | ((uint)rhs << 16) | ((uint)lhs << 5));

    public void FcmpD(Arm64FpReg lhs, Arm64FpReg rhs) =>
        EmitWord(0x1E602000u | ((uint)rhs << 16) | ((uint)lhs << 5));

    public void ScvtfS32(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x1E220000u | ((uint)src << 5) | (uint)dst);

    public void ScvtfS64(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x9E220000u | ((uint)src << 5) | (uint)dst);

    public void ScvtfD32(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x1E620000u | ((uint)src << 5) | (uint)dst);

    public void ScvtfD64(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x9E620000u | ((uint)src << 5) | (uint)dst);

    public void UcvtfD32(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x1E630000u | ((uint)src << 5) | (uint)dst);

    public void UcvtfD64(Arm64FpReg dst, Arm64Reg src) =>
        EmitWord(0x9E630000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzs32S(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x1E380000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzs64S(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x9E380000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzs32D(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x1E780000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzs64D(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x9E780000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzu32S(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x1E390000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzu64S(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x9E390000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzu32D(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x1E790000u | ((uint)src << 5) | (uint)dst);

    public void Fcvtzu64D(Arm64Reg dst, Arm64FpReg src) =>
        EmitWord(0x9E790000u | ((uint)src << 5) | (uint)dst);

    public void FcvtS2D(Arm64FpReg dst, Arm64FpReg src) =>
        EmitWord(0x1E22C000u | ((uint)src << 5) | (uint)dst);

    public void FcvtD2S(Arm64FpReg dst, Arm64FpReg src) =>
        EmitWord(0x1E624000u | ((uint)src << 5) | (uint)dst);

    /// <summary>
    /// Emits a position-independent ADR-relative switch dispatch for index in <c>W0</c>,
    /// with power-of-2 affine slot permutation and XOR-masked 32-bit jump-table displacements.
    /// Clobbers <c>X0</c>, <c>X10</c>, <c>X11</c>, and <c>X12</c>.
    /// </summary>
    public void EmitSwitchDispatch(
        int[] targetLabels,
        int fallthroughLabel,
        int oddMult = 1,
        int addOffset = 0,
        int entryMask = 0)
    {
        // Zero-extend W0 -> X0 and bounds check unsigned index < targetLabels.Length.
        Mov32(Arm64Reg.X0, Arm64Reg.X0);
        MovImm32(Arm64Reg.X10, targetLabels.Length);
        Cmp32(Arm64Reg.X0, Arm64Reg.X10);
        BCond(Arm64Cond.CS, fallthroughLabel);

        var useScrambled = targetLabels.Length <= 2048 && (oddMult != 1 || addOffset != 0 || entryMask != 0);
        var tableLen = targetLabels.Length;
        if (useScrambled)
        {
            oddMult |= 1;
            tableLen = 4;
            while (tableLen < targetLabels.Length + 2)
                tableLen <<= 1;
            var mask = tableLen - 1;

            // slot = ((idx * oddMult) + addOffset) & (tableLen - 1)
            MovImm32(Arm64Reg.X10, oddMult);
            Mul32(Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X10);
            MovImm32(Arm64Reg.X10, addOffset);
            Add32(Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X10);
            MovImm32(Arm64Reg.X10, mask);
            And32(Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X10);
        }

        var tableLabel = DefineLabel();
        Adr(Arm64Reg.X10, tableLabel);
        _jumpTables.Add(new JumpTable(
            tableLabel,
            targetLabels,
            fallthroughLabel,
            tableLen,
            useScrambled ? oddMult : 1,
            useScrambled ? addOffset : 0,
            useScrambled ? entryMask : 0));

        if (useScrambled && entryMask != 0)
        {
            LdrWRegOffsetScaled(Arm64Reg.X11, Arm64Reg.X10, Arm64Reg.X0);
            MovImm32(Arm64Reg.X12, entryMask);
            Eor32(Arm64Reg.X11, Arm64Reg.X11, Arm64Reg.X12);
            Sxtw(Arm64Reg.X11, Arm64Reg.X11);
        }
        else
        {
            LdrswRegOffsetScaled(Arm64Reg.X11, Arm64Reg.X10, Arm64Reg.X0);
        }

        Add64(Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X11);
        Br(Arm64Reg.X10);
    }

    public byte[] ToArray()
    {
        foreach (var table in _jumpTables)
        {
            var tableStart = _code.Count;
            MarkLabel(table.TableLabel);

            if (table.TableLength != table.TargetLabels.Length ||
                table.OddMult != 1 ||
                table.AddOffset != 0 ||
                table.EntryMask != 0)
            {
                var fallthroughOffset = ResolveLabel(table.FallthroughLabel);
                var decoyEntry = checked(fallthroughOffset - tableStart) ^ table.EntryMask;
                var entries = new int[table.TableLength];
                Array.Fill(entries, decoyEntry);

                var mask = table.TableLength - 1;
                for (var i = 0; i < table.TargetLabels.Length; i++)
                {
                    var slot = unchecked((i * table.OddMult) + table.AddOffset) & mask;
                    var targetOffset = ResolveLabel(table.TargetLabels[i]);
                    entries[slot] = checked(targetOffset - tableStart) ^ table.EntryMask;
                }

                for (var i = 0; i < entries.Length; i++)
                    EmitWord(unchecked((uint)entries[i]));
            }
            else
            {
                foreach (var targetLabel in table.TargetLabels)
                {
                    var targetOffset = ResolveLabel(targetLabel);
                    EmitWord(unchecked((uint)checked(targetOffset - tableStart)));
                }
            }
        }

        foreach (var fixup in _fixups)
        {
            var targetOffset = ResolveLabel(fixup.TargetLabel);
            var deltaBytes = checked(targetOffset - fixup.PatchOffset);
            var word = ReadWord(fixup.PatchOffset);

            switch (fixup.Kind)
            {
                case FixupKind.Branch26:
                    {
                        if ((deltaBytes & 3) != 0)
                            throw new InvalidOperationException("AArch64 branch target must be 4-byte aligned.");
                        var imm26 = deltaBytes >> 2;
                        if (imm26 < -(1 << 25) || imm26 >= (1 << 25))
                            throw new InvalidOperationException($"AArch64 B offset out of range: {deltaBytes}");
                        word |= (uint)imm26 & 0x03FFFFFFu;
                        break;
                    }
                case FixupKind.Branch19:
                    {
                        if ((deltaBytes & 3) != 0)
                            throw new InvalidOperationException("AArch64 conditional branch target must be 4-byte aligned.");
                        var imm19 = deltaBytes >> 2;
                        if (imm19 < -(1 << 18) || imm19 >= (1 << 18))
                            throw new InvalidOperationException($"AArch64 B.cond/CBZ offset out of range: {deltaBytes}");
                        word |= ((uint)imm19 & 0x7FFFFu) << 5;
                        break;
                    }
                case FixupKind.Adr21:
                    {
                        if (deltaBytes < -(1 << 20) || deltaBytes >= (1 << 20))
                            throw new InvalidOperationException($"AArch64 ADR offset out of range: {deltaBytes}");
                        var immlo = (uint)(deltaBytes & 3);
                        var immhi = (uint)((deltaBytes >> 2) & 0x7FFFF);
                        word |= (immlo << 29) | (immhi << 5);
                        break;
                    }
            }

            PatchWord(fixup.PatchOffset, word);
        }

        return _code.ToArray();
    }

    private int ResolveLabel(int label)
    {
        if ((uint)label >= (uint)_labels.Count || _labels[label] < 0)
            throw new InvalidOperationException($"Label {label} was not marked before assembly.");
        return _labels[label];
    }

    private void EmitWord(uint word)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, word);
        _code.Add(buf[0]);
        _code.Add(buf[1]);
        _code.Add(buf[2]);
        _code.Add(buf[3]);
    }

    private uint ReadWord(int offset)
    {
        Span<byte> buf = stackalloc byte[4];
        buf[0] = _code[offset];
        buf[1] = _code[offset + 1];
        buf[2] = _code[offset + 2];
        buf[3] = _code[offset + 3];
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private void PatchWord(int offset, uint word)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, word);
        _code[offset] = buf[0];
        _code[offset + 1] = buf[1];
        _code[offset + 2] = buf[2];
        _code[offset + 3] = buf[3];
    }
}
