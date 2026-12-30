using System.Buffers.Binary;

namespace Obfy.Core.NativeOffload;

internal enum X64Reg : byte
{
    Rax = 0,
    Rcx = 1,
    Rdx = 2,
    Rbx = 3,
    Rsp = 4,
    Rbp = 5,
    Rsi = 6,
    Rdi = 7,
    R8 = 8,
    R9 = 9,
    R10 = 10,
    R11 = 11,
    R12 = 12,
    R13 = 13,
    R14 = 14,
    R15 = 15
}

internal enum X64XmmReg : byte
{
    Xmm0 = 0,
    Xmm1 = 1,
    Xmm2 = 2,
    Xmm3 = 3,
    Xmm4 = 4,
    Xmm5 = 5,
    Xmm6 = 6,
    Xmm7 = 7
}

internal enum X64Cond : byte
{
    B = 0x2,
    AE = 0x3,
    E = 0x4,
    NE = 0x5,
    BE = 0x6,
    A = 0x7,
    P = 0xA,
    NP = 0xB,
    L = 0xC,
    GE = 0xD,
    LE = 0xE,
    G = 0xF
}

/// <summary>
/// Minimal position-independent x86-64 machine code emitter for pure leaf methods.
/// The compiler uses only caller-saved GPRs (<c>RAX, RCX, RDX, R8..R11</c>) plus <c>RBP/RSP</c>,
/// avoiding callee-saved register clobbers on both Win64 and SysV AMD64 ABIs.
/// </summary>
internal sealed class X64Assembler
{
    private readonly List<byte> _code = new(256);
    private readonly List<int> _labels = new();
    private readonly List<Rel32Fixup> _rel32Fixups = new();
    private readonly List<JumpTable> _jumpTables = new();

    private readonly record struct Rel32Fixup(int PatchOffset, int TargetLabel);

    private readonly record struct JumpTable(
        int LeaDispOffset,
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

        Push(X64Reg.Rbp);
        MovR64R64(X64Reg.Rbp, X64Reg.Rsp);
        if (frameSize > 0)
            SubRspImm32(frameSize);
    }

    public void EmitEpilogue()
    {
        MovR64R64(X64Reg.Rsp, X64Reg.Rbp);
        Pop(X64Reg.Rbp);
        Ret();
    }

    public void Push(X64Reg reg)
    {
        if (IsExt(reg))
            EmitByte(0x41);
        EmitByte((byte)(0x50 + Low3(reg)));
    }

    public void Pop(X64Reg reg)
    {
        if (IsExt(reg))
            EmitByte(0x41);
        EmitByte((byte)(0x58 + Low3(reg)));
    }

    public void Ret() => EmitByte(0xC3);

    public void SubRspImm32(int imm)
    {
        EmitByte(0x48);
        EmitByte(0x81);
        EmitByte(0xEC);
        EmitInt32(imm);
    }

    public void MovR64R64(X64Reg dst, X64Reg src)
    {
        EmitRexW(src, X64Reg.Rax, dst);
        EmitByte(0x89);
        EmitModRm(0b11, src, dst);
    }

    public void MovR32R32(X64Reg dst, X64Reg src)
    {
        EmitRexOpt(src, X64Reg.Rax, dst);
        EmitByte(0x89);
        EmitModRm(0b11, src, dst);
    }

    public void MovR32Imm(X64Reg dst, int imm)
    {
        if (imm == 0)
        {
            Xor32(dst, dst);
            return;
        }

        if (IsExt(dst))
            EmitByte(0x41);
        EmitByte((byte)(0xB8 + Low3(dst)));
        EmitInt32(imm);
    }

    public void MovR64Imm(X64Reg dst, long imm)
    {
        if (imm == 0)
        {
            Xor32(dst, dst);
            return;
        }

        if (imm >= 0 && imm <= uint.MaxValue)
        {
            MovR32Imm(dst, unchecked((int)(uint)imm));
            return;
        }

        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte((byte)(0xB8 + Low3(dst)));
        EmitInt64(imm);
    }

    public void MovR64FromRbp(X64Reg dst, int disp32)
    {
        EmitRexW(dst, X64Reg.Rax, X64Reg.Rbp);
        EmitByte(0x8B);
        EmitModRm(0b10, dst, X64Reg.Rbp);
        EmitInt32(disp32);
    }

    public void MovRbpFromR64(int disp32, X64Reg src)
    {
        EmitRexW(src, X64Reg.Rax, X64Reg.Rbp);
        EmitByte(0x89);
        EmitModRm(0b10, src, X64Reg.Rbp);
        EmitInt32(disp32);
    }

    public void MovR32FromRbp(X64Reg dst, int disp32)
    {
        EmitRexOpt(dst, X64Reg.Rax, X64Reg.Rbp);
        EmitByte(0x8B);
        EmitModRm(0b10, dst, X64Reg.Rbp);
        EmitInt32(disp32);
    }

    public void MovRbpFromR32(int disp32, X64Reg src)
    {
        EmitRexOpt(src, X64Reg.Rax, X64Reg.Rbp);
        EmitByte(0x89);
        EmitModRm(0b10, src, X64Reg.Rbp);
        EmitInt32(disp32);
    }

    public void LeaR64FromRbp(X64Reg dst, int disp32)
    {
        EmitRexW(dst, X64Reg.Rax, X64Reg.Rbp);
        EmitByte(0x8D);
        EmitModRm(0b10, dst, X64Reg.Rbp);
        EmitInt32(disp32);
    }

    public void MovR64FromPtr(X64Reg dst, X64Reg baseReg)
    {
        EmitRexW(dst, X64Reg.Rax, baseReg);
        EmitByte(0x8B);
        EmitMemBase0(dst, baseReg);
    }

    public void MovR32FromPtr(X64Reg dst, X64Reg baseReg)
    {
        EmitRexOpt(dst, X64Reg.Rax, baseReg);
        EmitByte(0x8B);
        EmitMemBase0(dst, baseReg);
    }

    public void MovzxR32FromPtr8(X64Reg dst, X64Reg baseReg)
    {
        EmitRexOpt(dst, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0xB6);
        EmitMemBase0(dst, baseReg);
    }

    public void MovsxR32FromPtr8(X64Reg dst, X64Reg baseReg)
    {
        EmitRexOpt(dst, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0xBE);
        EmitMemBase0(dst, baseReg);
    }

    public void MovzxR32FromPtr16(X64Reg dst, X64Reg baseReg)
    {
        EmitRexOpt(dst, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0xB7);
        EmitMemBase0(dst, baseReg);
    }

    public void MovsxR32FromPtr16(X64Reg dst, X64Reg baseReg)
    {
        EmitRexOpt(dst, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0xBF);
        EmitMemBase0(dst, baseReg);
    }

    public void MovPtrFromR64(X64Reg baseReg, X64Reg src)
    {
        EmitRexW(src, X64Reg.Rax, baseReg);
        EmitByte(0x89);
        EmitMemBase0(src, baseReg);
    }

    public void MovPtrFromR32(X64Reg baseReg, X64Reg src)
    {
        EmitRexOpt(src, X64Reg.Rax, baseReg);
        EmitByte(0x89);
        EmitMemBase0(src, baseReg);
    }

    public void MovPtrFromR16(X64Reg baseReg, X64Reg src)
    {
        EmitByte(0x66);
        EmitRexOpt(src, X64Reg.Rax, baseReg);
        EmitByte(0x89);
        EmitMemBase0(src, baseReg);
    }

    public void MovPtrFromR8(X64Reg baseReg, X64Reg src)
    {
        byte rex = 0x40;
        if (IsExt(src)) rex |= 0x04;
        if (IsExt(baseReg)) rex |= 0x01;
        if (rex != 0x40 || src is X64Reg.Rsp or X64Reg.Rbp or X64Reg.Rsi or X64Reg.Rdi)
            EmitByte(rex);
        EmitByte(0x88);
        EmitMemBase0(src, baseReg);
    }

    public void MovssLoadPtr(X64XmmReg dst, X64Reg baseReg)
    {
        EmitByte(0xF3);
        EmitRexOpt((X64Reg)(int)dst, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0x10);
        EmitMemBase0((X64Reg)(int)dst, baseReg);
    }

    public void MovsdLoadPtr(X64XmmReg dst, X64Reg baseReg)
    {
        EmitByte(0xF2);
        EmitRexOpt((X64Reg)(int)dst, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0x10);
        EmitMemBase0((X64Reg)(int)dst, baseReg);
    }

    public void MovssStorePtr(X64Reg baseReg, X64XmmReg src)
    {
        EmitByte(0xF3);
        EmitRexOpt((X64Reg)(int)src, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0x11);
        EmitMemBase0((X64Reg)(int)src, baseReg);
    }

    public void MovsdStorePtr(X64Reg baseReg, X64XmmReg src)
    {
        EmitByte(0xF2);
        EmitRexOpt((X64Reg)(int)src, X64Reg.Rax, baseReg);
        EmitByte(0x0F);
        EmitByte(0x11);
        EmitMemBase0((X64Reg)(int)src, baseReg);
    }

    private void EmitMemBase0(X64Reg reg, X64Reg baseReg)
    {
        var low = Low3(baseReg);
        if (low == 4)
        {
            // RSP/R12 require SIB byte 0x24 ([base])
            EmitModRm(0b00, reg, baseReg);
            EmitByte(0x24);
        }
        else if (low == 5)
        {
            // RBP/R13 require disp8=0 ([base + 0])
            EmitModRm(0b01, reg, baseReg);
            EmitByte(0x00);
        }
        else
        {
            EmitModRm(0b00, reg, baseReg);
        }
    }

    public void MovDwordPtrR64Imm32(X64Reg baseReg, int imm)
    {
        if (Low3(baseReg) is 4 or 5)
            throw new ArgumentOutOfRangeException(nameof(baseReg), "RSP/RBP/R12/R13 require SIB or displacement encoding.");

        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, baseReg);
        EmitByte(0xC7);
        EmitModRm(0b00, 0, Low3(baseReg));
        EmitInt32(imm);
    }

    public void MovsxR64R32(X64Reg dst, X64Reg src)
    {
        EmitRexW(dst, X64Reg.Rax, src);
        EmitByte(0x63);
        EmitModRm(0b11, dst, src);
    }

    public void MovsxR64R16(X64Reg dst, X64Reg src)
    {
        EmitRexW(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xBF);
        EmitModRm(0b11, dst, src);
    }

    public void MovsxR64R8(X64Reg dst, X64Reg src)
    {
        EmitRexW(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xBE);
        EmitModRm(0b11, dst, src);
    }

    public void MovsxR32R16(X64Reg dst, X64Reg src)
    {
        EmitRexOpt(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xBF);
        EmitModRm(0b11, dst, src);
    }

    public void MovsxR32R8(X64Reg dst, X64Reg src)
    {
        EmitRexByteRegOpt(dst, src);
        EmitByte(0x0F);
        EmitByte(0xBE);
        EmitModRm(0b11, dst, src);
    }

    public void MovzxR64R16(X64Reg dst, X64Reg src)
    {
        EmitRexW(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xB7);
        EmitModRm(0b11, dst, src);
    }

    public void MovzxR64R8(X64Reg dst, X64Reg src)
    {
        EmitRexW(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xB6);
        EmitModRm(0b11, dst, src);
    }

    public void MovzxR32R16(X64Reg dst, X64Reg src)
    {
        EmitRexOpt(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xB7);
        EmitModRm(0b11, dst, src);
    }

    public void MovzxR32R8(X64Reg dst, X64Reg src)
    {
        EmitRexByteRegOpt(dst, src);
        EmitByte(0x0F);
        EmitByte(0xB6);
        EmitModRm(0b11, dst, src);
    }

    public void Add32(X64Reg dst, X64Reg src) => EmitAlu32(0x01, dst, src);
    public void Add64(X64Reg dst, X64Reg src) => EmitAlu64(0x01, dst, src);
    public void Sub32(X64Reg dst, X64Reg src) => EmitAlu32(0x29, dst, src);
    public void Sub64(X64Reg dst, X64Reg src) => EmitAlu64(0x29, dst, src);
    public void And32(X64Reg dst, X64Reg src) => EmitAlu32(0x21, dst, src);
    public void And64(X64Reg dst, X64Reg src) => EmitAlu64(0x21, dst, src);
    public void Or32(X64Reg dst, X64Reg src) => EmitAlu32(0x09, dst, src);
    public void Or64(X64Reg dst, X64Reg src) => EmitAlu64(0x09, dst, src);
    public void Xor32(X64Reg dst, X64Reg src) => EmitAlu32(0x31, dst, src);
    public void Xor64(X64Reg dst, X64Reg src) => EmitAlu64(0x31, dst, src);

    public void Imul32(X64Reg dst, X64Reg src)
    {
        EmitRexOpt(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xAF);
        EmitModRm(0b11, dst, src);
    }

    public void Imul64(X64Reg dst, X64Reg src)
    {
        EmitRexW(dst, X64Reg.Rax, src);
        EmitByte(0x0F);
        EmitByte(0xAF);
        EmitModRm(0b11, dst, src);
    }

    public void ImulR32Imm32(X64Reg dst, X64Reg src, int imm)
    {
        EmitRexOpt(dst, X64Reg.Rax, src);
        EmitByte(0x69);
        EmitModRm(0b11, dst, src);
        EmitInt32(imm);
    }

    public void AddR32Imm32(X64Reg dst, int imm)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0x81);
        EmitModRm(0b11, 0, Low3(dst));
        EmitInt32(imm);
    }

    public void AndR32Imm32(X64Reg dst, int imm)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0x81);
        EmitModRm(0b11, 4, Low3(dst));
        EmitInt32(imm);
    }

    public void AndR64Imm8(X64Reg dst, sbyte imm)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0x83);
        EmitModRm(0b11, 4, Low3(dst));
        EmitByte(unchecked((byte)imm));
    }

    public void Shr64Imm8(X64Reg dst, byte shift)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xC1);
        EmitModRm(0b11, 5, Low3(dst));
        EmitByte(shift);
    }

    public void XorR32Imm32(X64Reg dst, int imm)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0x81);
        EmitModRm(0b11, 6, Low3(dst));
        EmitInt32(imm);
    }

    public void Neg32(X64Reg dst)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xF7);
        EmitModRm(0b11, 3, Low3(dst));
    }

    public void Neg64(X64Reg dst)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xF7);
        EmitModRm(0b11, 3, Low3(dst));
    }

    public void Not32(X64Reg dst)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xF7);
        EmitModRm(0b11, 2, Low3(dst));
    }

    public void Not64(X64Reg dst)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xF7);
        EmitModRm(0b11, 2, Low3(dst));
    }

    public void Cdq() => EmitByte(0x99);

    public void Cqo()
    {
        EmitByte(0x48);
        EmitByte(0x99);
    }

    public void Idiv32(X64Reg divisor)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, divisor);
        EmitByte(0xF7);
        EmitModRm(0b11, 7, Low3(divisor));
    }

    public void Idiv64(X64Reg divisor)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, divisor);
        EmitByte(0xF7);
        EmitModRm(0b11, 7, Low3(divisor));
    }

    public void Div32(X64Reg divisor)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, divisor);
        EmitByte(0xF7);
        EmitModRm(0b11, 6, Low3(divisor));
    }

    public void Div64(X64Reg divisor)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, divisor);
        EmitByte(0xF7);
        EmitModRm(0b11, 6, Low3(divisor));
    }

    public void Shl32ByCl(X64Reg dst)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xD3);
        EmitModRm(0b11, 4, Low3(dst));
    }

    public void Shl64ByCl(X64Reg dst)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xD3);
        EmitModRm(0b11, 4, Low3(dst));
    }

    public void Shr32ByCl(X64Reg dst)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xD3);
        EmitModRm(0b11, 5, Low3(dst));
    }

    public void Shr64ByCl(X64Reg dst)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xD3);
        EmitModRm(0b11, 5, Low3(dst));
    }

    public void Sar32ByCl(X64Reg dst)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xD3);
        EmitModRm(0b11, 7, Low3(dst));
    }

    public void Sar64ByCl(X64Reg dst)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, dst);
        EmitByte(0xD3);
        EmitModRm(0b11, 7, Low3(dst));
    }

    public void Cmp32(X64Reg lhs, X64Reg rhs) => EmitAlu32(0x39, lhs, rhs);
    public void Cmp64(X64Reg lhs, X64Reg rhs) => EmitAlu64(0x39, lhs, rhs);

    public void CmpR32Imm32(X64Reg lhs, int imm)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, lhs);
        EmitByte(0x81);
        EmitModRm(0b11, 7, Low3(lhs));
        EmitInt32(imm);
    }

    public void CmpR32Imm8(X64Reg lhs, sbyte imm)
    {
        EmitRexOpt(X64Reg.Rax, X64Reg.Rax, lhs);
        EmitByte(0x83);
        EmitModRm(0b11, 7, Low3(lhs));
        EmitByte(unchecked((byte)imm));
    }

    public void CmpR64Imm8(X64Reg lhs, sbyte imm)
    {
        EmitRexW(X64Reg.Rax, X64Reg.Rax, lhs);
        EmitByte(0x83);
        EmitModRm(0b11, 7, Low3(lhs));
        EmitByte(unchecked((byte)imm));
    }

    public void Test32(X64Reg lhs, X64Reg rhs) => EmitAlu32(0x85, lhs, rhs);
    public void Test64(X64Reg lhs, X64Reg rhs) => EmitAlu64(0x85, lhs, rhs);

    public void SetccAl(X64Cond cond) => SetccR8(cond, X64Reg.Rax);

    public void Setp(X64Reg dst) => SetccR8(X64Cond.P, dst);
    public void Setnp(X64Reg dst) => SetccR8(X64Cond.NP, dst);
    public void Setbe(X64Reg dst) => SetccR8(X64Cond.BE, dst);
    public void Setae(X64Reg dst) => SetccR8(X64Cond.AE, dst);

    public void SetccR8(X64Cond cond, X64Reg dst)
    {
        EmitRexByteRegOpt(X64Reg.Rax, dst);
        EmitByte(0x0F);
        EmitByte((byte)(0x90 | (byte)cond));
        EmitModRm(0b11, 0, Low3(dst));
    }

    public void MovzxEaxAl() => MovzxR32R8(X64Reg.Rax, X64Reg.Rax);

    public void Jmp(int label)
    {
        EmitByte(0xE9);
        _rel32Fixups.Add(new Rel32Fixup(_code.Count, label));
        EmitInt32(0);
    }

    public void Jp(int label) => Jcc(X64Cond.P, label);
    public void Jnp(int label) => Jcc(X64Cond.NP, label);
    public void Jbe(int label) => Jcc(X64Cond.BE, label);
    public void Jae(int label) => Jcc(X64Cond.AE, label);

    public void Jcc(X64Cond cond, int label)
    {
        EmitByte(0x0F);
        EmitByte((byte)(0x80 | (byte)cond));
        _rel32Fixups.Add(new Rel32Fixup(_code.Count, label));
        EmitInt32(0);
    }

    public void MovssLoad(X64XmmReg dst, X64Reg baseReg, int disp)
    {
        EmitByte(0xF3);
        EmitRexOptXmm((byte)dst, baseReg);
        EmitByte(0x0F);
        EmitByte(0x10);
        EmitMemDisp32((byte)dst, baseReg, disp);
    }

    public void MovssStore(X64Reg baseReg, int disp, X64XmmReg src)
    {
        EmitByte(0xF3);
        EmitRexOptXmm((byte)src, baseReg);
        EmitByte(0x0F);
        EmitByte(0x11);
        EmitMemDisp32((byte)src, baseReg, disp);
    }

    public void MovsdLoad(X64XmmReg dst, X64Reg baseReg, int disp)
    {
        EmitByte(0xF2);
        EmitRexOptXmm((byte)dst, baseReg);
        EmitByte(0x0F);
        EmitByte(0x10);
        EmitMemDisp32((byte)dst, baseReg, disp);
    }

    public void MovsdStore(X64Reg baseReg, int disp, X64XmmReg src)
    {
        EmitByte(0xF2);
        EmitRexOptXmm((byte)src, baseReg);
        EmitByte(0x0F);
        EmitByte(0x11);
        EmitMemDisp32((byte)src, baseReg, disp);
    }

    public void MovdToXmm(X64XmmReg dst, X64Reg src)
    {
        EmitByte(0x66);
        EmitRexOptXmm((byte)dst, src);
        EmitByte(0x0F);
        EmitByte(0x6E);
        EmitModRm(0b11, (byte)((byte)dst & 7), Low3(src));
    }

    public void MovqToXmm(X64XmmReg dst, X64Reg src)
    {
        EmitByte(0x66);
        EmitRexWXmm((byte)dst, src);
        EmitByte(0x0F);
        EmitByte(0x6E);
        EmitModRm(0b11, (byte)((byte)dst & 7), Low3(src));
    }

    public void MovdFromXmm(X64Reg dst, X64XmmReg src)
    {
        EmitByte(0x66);
        EmitRexOptXmm((byte)src, dst);
        EmitByte(0x0F);
        EmitByte(0x7E);
        EmitModRm(0b11, (byte)((byte)src & 7), Low3(dst));
    }

    public void MovqFromXmm(X64Reg dst, X64XmmReg src)
    {
        EmitByte(0x66);
        EmitRexWXmm((byte)src, dst);
        EmitByte(0x0F);
        EmitByte(0x7E);
        EmitModRm(0b11, (byte)((byte)src & 7), Low3(dst));
    }

    public void Addss(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF3, 0x58, dst, src);
    public void Subss(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF3, 0x5C, dst, src);
    public void Mulss(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF3, 0x59, dst, src);
    public void Divss(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF3, 0x5E, dst, src);

    public void Addsd(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF2, 0x58, dst, src);
    public void Subsd(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF2, 0x5C, dst, src);
    public void Mulsd(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF2, 0x59, dst, src);
    public void Divsd(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF2, 0x5E, dst, src);

    public void Ucomiss(X64XmmReg lhs, X64XmmReg rhs)
    {
        EmitRexOptXmmPair((byte)lhs, (byte)rhs);
        EmitByte(0x0F);
        EmitByte(0x2E);
        EmitModRm(0b11, (byte)((byte)lhs & 7), (byte)((byte)rhs & 7));
    }

    public void Ucomisd(X64XmmReg lhs, X64XmmReg rhs)
    {
        EmitByte(0x66);
        EmitRexOptXmmPair((byte)lhs, (byte)rhs);
        EmitByte(0x0F);
        EmitByte(0x2E);
        EmitModRm(0b11, (byte)((byte)lhs & 7), (byte)((byte)rhs & 7));
    }

    public void Cvtsi2ss32(X64XmmReg dst, X64Reg src)
    {
        EmitByte(0xF3);
        EmitRexOptXmm((byte)dst, src);
        EmitByte(0x0F);
        EmitByte(0x2A);
        EmitModRm(0b11, (byte)((byte)dst & 7), Low3(src));
    }

    public void Cvtsi2ss64(X64XmmReg dst, X64Reg src)
    {
        EmitByte(0xF3);
        EmitRexWXmm((byte)dst, src);
        EmitByte(0x0F);
        EmitByte(0x2A);
        EmitModRm(0b11, (byte)((byte)dst & 7), Low3(src));
    }

    public void Cvtsi2sd32(X64XmmReg dst, X64Reg src)
    {
        EmitByte(0xF2);
        EmitRexOptXmm((byte)dst, src);
        EmitByte(0x0F);
        EmitByte(0x2A);
        EmitModRm(0b11, (byte)((byte)dst & 7), Low3(src));
    }

    public void Cvtsi2sd64(X64XmmReg dst, X64Reg src)
    {
        EmitByte(0xF2);
        EmitRexWXmm((byte)dst, src);
        EmitByte(0x0F);
        EmitByte(0x2A);
        EmitModRm(0b11, (byte)((byte)dst & 7), Low3(src));
    }

    public void Cvttss2si32(X64Reg dst, X64XmmReg src)
    {
        EmitByte(0xF3);
        EmitRexOptGprXmm(dst, (byte)src);
        EmitByte(0x0F);
        EmitByte(0x2C);
        EmitModRm(0b11, Low3(dst), (byte)((byte)src & 7));
    }

    public void Cvttss2si64(X64Reg dst, X64XmmReg src)
    {
        EmitByte(0xF3);
        EmitRexWGprXmm(dst, (byte)src);
        EmitByte(0x0F);
        EmitByte(0x2C);
        EmitModRm(0b11, Low3(dst), (byte)((byte)src & 7));
    }

    public void Cvttsd2si32(X64Reg dst, X64XmmReg src)
    {
        EmitByte(0xF2);
        EmitRexOptGprXmm(dst, (byte)src);
        EmitByte(0x0F);
        EmitByte(0x2C);
        EmitModRm(0b11, Low3(dst), (byte)((byte)src & 7));
    }

    public void Cvttsd2si64(X64Reg dst, X64XmmReg src)
    {
        EmitByte(0xF2);
        EmitRexWGprXmm(dst, (byte)src);
        EmitByte(0x0F);
        EmitByte(0x2C);
        EmitModRm(0b11, Low3(dst), (byte)((byte)src & 7));
    }

    public void Cvtss2sd(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF3, 0x5A, dst, src);

    public void Cvtsd2ss(X64XmmReg dst, X64XmmReg src) => EmitSseScalarOp(0xF2, 0x5A, dst, src);

    /// <summary>
    /// Emits a position-independent RIP-relative switch dispatch for index in <c>EAX</c>,
    /// with power-of-2 affine slot permutation and XOR-masked 32-bit jump-table displacements (AUD-018).
    /// Clobbers <c>RAX</c>, <c>R10</c>, and <c>R11</c>.
    /// </summary>
    public void EmitSwitchDispatch(
        int[] targetLabels,
        int fallthroughLabel,
        int oddMult = 1,
        int addOffset = 0,
        int entryMask = 0)
    {
        // Zero-extend EAX -> RAX before bounds check and scaled indexing.
        MovR32R32(X64Reg.Rax, X64Reg.Rax);
        CmpR32Imm32(X64Reg.Rax, targetLabels.Length);
        Jcc(X64Cond.AE, fallthroughLabel);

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
            ImulR32Imm32(X64Reg.Rax, X64Reg.Rax, oddMult);
            AddR32Imm32(X64Reg.Rax, addOffset);
            AndR32Imm32(X64Reg.Rax, mask);
        }

        // lea r10, [rip + tableDisp32]
        EmitByte(0x4C);
        EmitByte(0x8D);
        EmitByte(0x15);
        var leaDispOffset = _code.Count;
        EmitInt32(0);
        _jumpTables.Add(new JumpTable(
            leaDispOffset,
            targetLabels,
            fallthroughLabel,
            tableLen,
            useScrambled ? oddMult : 1,
            useScrambled ? addOffset : 0,
            useScrambled ? entryMask : 0));

        if (useScrambled && entryMask != 0)
        {
            // mov r11d, dword ptr [r10 + rax*4]
            EmitByte(0x45);
            EmitByte(0x8B);
            EmitByte(0x1C);
            EmitByte(0x82);

            // xor r11d, entryMask
            XorR32Imm32(X64Reg.R11, entryMask);

            // movsxd r11, r11d
            MovsxR64R32(X64Reg.R11, X64Reg.R11);
        }
        else
        {
            // movsxd r11, dword ptr [r10 + rax*4]
            EmitByte(0x4D);
            EmitByte(0x63);
            EmitByte(0x1C);
            EmitByte(0x82);
        }

        // add r10, r11
        Add64(X64Reg.R10, X64Reg.R11);

        // jmp r10
        EmitByte(0x41);
        EmitByte(0xFF);
        EmitByte(0xE2);
    }

    public byte[] ToArray()
    {
        foreach (var table in _jumpTables)
        {
            while ((_code.Count & 3) != 0)
                EmitByte(0xCC);

            var tableStart = _code.Count;
            var leaDisp = checked(tableStart - (table.LeaDispOffset + 4));
            PatchInt32(table.LeaDispOffset, leaDisp);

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
                    EmitInt32(entries[i]);
            }
            else
            {
                foreach (var targetLabel in table.TargetLabels)
                {
                    var targetOffset = ResolveLabel(targetLabel);
                    EmitInt32(checked(targetOffset - tableStart));
                }
            }
        }

        foreach (var fixup in _rel32Fixups)
        {
            var targetOffset = ResolveLabel(fixup.TargetLabel);
            var rel32 = checked(targetOffset - (fixup.PatchOffset + 4));
            PatchInt32(fixup.PatchOffset, rel32);
        }

        return _code.ToArray();
    }

    private int ResolveLabel(int label)
    {
        if ((uint)label >= (uint)_labels.Count || _labels[label] < 0)
            throw new InvalidOperationException($"Label {label} was not marked before assembly.");
        return _labels[label];
    }

    private void EmitSseScalarOp(byte prefix, byte opcode, X64XmmReg dst, X64XmmReg src)
    {
        EmitByte(prefix);
        EmitRexOptXmmPair((byte)dst, (byte)src);
        EmitByte(0x0F);
        EmitByte(opcode);
        EmitModRm(0b11, (byte)((byte)dst & 7), (byte)((byte)src & 7));
    }

    private void EmitMemDisp32(byte regBits, X64Reg baseReg, int disp32)
    {
        EmitModRm(0b10, (byte)(regBits & 7), Low3(baseReg));
        if (Low3(baseReg) == 4)
            EmitByte(0x24);
        EmitInt32(disp32);
    }

    private void EmitRexOptXmm(byte xmmReg, X64Reg rmGpr)
    {
        byte rex = 0x40;
        if ((xmmReg & 8) != 0) rex |= 0x04;
        if (IsExt(rmGpr)) rex |= 0x01;
        if (rex != 0x40)
            EmitByte(rex);
    }

    private void EmitRexWXmm(byte xmmReg, X64Reg rmGpr)
    {
        byte rex = 0x48;
        if ((xmmReg & 8) != 0) rex |= 0x04;
        if (IsExt(rmGpr)) rex |= 0x01;
        EmitByte(rex);
    }

    private void EmitRexOptGprXmm(X64Reg gprReg, byte rmXmm)
    {
        byte rex = 0x40;
        if (IsExt(gprReg)) rex |= 0x04;
        if ((rmXmm & 8) != 0) rex |= 0x01;
        if (rex != 0x40)
            EmitByte(rex);
    }

    private void EmitRexWGprXmm(X64Reg gprReg, byte rmXmm)
    {
        byte rex = 0x48;
        if (IsExt(gprReg)) rex |= 0x04;
        if ((rmXmm & 8) != 0) rex |= 0x01;
        EmitByte(rex);
    }

    private void EmitRexOptXmmPair(byte xmmReg, byte xmmRm)
    {
        byte rex = 0x40;
        if ((xmmReg & 8) != 0) rex |= 0x04;
        if ((xmmRm & 8) != 0) rex |= 0x01;
        if (rex != 0x40)
            EmitByte(rex);
    }

    private void EmitAlu32(byte opcode, X64Reg dst, X64Reg src)
    {
        EmitRexOpt(src, X64Reg.Rax, dst);
        EmitByte(opcode);
        EmitModRm(0b11, src, dst);
    }

    private void EmitAlu64(byte opcode, X64Reg dst, X64Reg src)
    {
        EmitRexW(src, X64Reg.Rax, dst);
        EmitByte(opcode);
        EmitModRm(0b11, src, dst);
    }

    private void EmitRexOpt(X64Reg reg, X64Reg index, X64Reg rm)
    {
        byte rex = 0x40;
        if (IsExt(reg)) rex |= 0x04;
        if (IsExt(index)) rex |= 0x02;
        if (IsExt(rm)) rex |= 0x01;
        if (rex != 0x40)
            EmitByte(rex);
    }

    private void EmitRexByteRegOpt(X64Reg dst, X64Reg src)
    {
        byte rex = 0x40;
        if (IsExt(dst)) rex |= 0x04;
        if (IsExt(src)) rex |= 0x01;
        // Force REX when reading low bytes of RSP/RBP/RSI/RDI so the encoder picks spl/bpl/sil/dil.
        if (rex != 0x40 || src is X64Reg.Rsp or X64Reg.Rbp or X64Reg.Rsi or X64Reg.Rdi)
            EmitByte(rex);
    }

    private void EmitRexW(X64Reg reg, X64Reg index, X64Reg rm)
    {
        byte rex = 0x48;
        if (IsExt(reg)) rex |= 0x04;
        if (IsExt(index)) rex |= 0x02;
        if (IsExt(rm)) rex |= 0x01;
        EmitByte(rex);
    }

    private void EmitModRm(byte mod, X64Reg reg, X64Reg rm) =>
        EmitModRm(mod, Low3(reg), Low3(rm));

    private void EmitModRm(byte mod, byte regBits, byte rmBits) =>
        EmitByte((byte)((mod << 6) | ((regBits & 7) << 3) | (rmBits & 7)));

    private void EmitByte(byte value) => _code.Add(value);

    private void EmitInt32(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        _code.Add(buf[0]);
        _code.Add(buf[1]);
        _code.Add(buf[2]);
        _code.Add(buf[3]);
    }

    private void EmitInt64(long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        for (var i = 0; i < 8; i++)
            _code.Add(buf[i]);
    }

    private void PatchInt32(int offset, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        _code[offset] = buf[0];
        _code[offset + 1] = buf[1];
        _code[offset + 2] = buf[2];
        _code[offset + 3] = buf[3];
    }

    private static bool IsExt(X64Reg reg) => ((int)reg & 8) != 0;
    private static byte Low3(X64Reg reg) => (byte)((int)reg & 7);
}
