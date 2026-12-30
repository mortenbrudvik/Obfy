using Obfy.Core.Utilities;
using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.NativeOffload;

/// <summary>
/// Pure-C# ahead-of-time IL-to-AArch64 (AAPCS64) compiler for pure static primitive
/// integer/boolean/native-int/floating-point leaf methods. Reuses the verified
/// <see cref="NativeOffloadPlan"/> produced by <see cref="IlToX64Compiler.TryVerify"/>.
/// </summary>
internal static class IlToArm64Compiler
{
    private static readonly Arm64Reg[] IntArgRegs =
        [Arm64Reg.X0, Arm64Reg.X1, Arm64Reg.X2, Arm64Reg.X3, Arm64Reg.X4, Arm64Reg.X5, Arm64Reg.X6, Arm64Reg.X7];

    // Caller-saved scratch GPRs on all ARM64 platforms (Windows/Linux/macOS); never touches X18 or X19..X28.
    private static readonly Arm64Reg[] ScratchRegPool =
        [Arm64Reg.X9, Arm64Reg.X10, Arm64Reg.X11, Arm64Reg.X12, Arm64Reg.X13, Arm64Reg.X14, Arm64Reg.X15];

    // Caller-saved FP registers on all ARM64 platforms.
    private static readonly Arm64FpReg[] ScratchFpPool =
        [Arm64FpReg.V0, Arm64FpReg.V1, Arm64FpReg.V2, Arm64FpReg.V3, Arm64FpReg.V4, Arm64FpReg.V5, Arm64FpReg.V6, Arm64FpReg.V7];

    public static bool TryCompile(
        MethodDef method,
        ModuleDef module,
        out byte[] code,
        out string? skipReason) =>
        TryCompile(method, module, out code, out _, out skipReason);

    public static bool TryCompile(
        MethodDef method,
        ModuleDef module,
        out byte[] code,
        out bool hasDivRem,
        out string? skipReason)
    {
        code = [];
        hasDivRem = false;
        if (!IlToX64Compiler.TryVerify(method, module, out var plan, out skipReason))
            return false;

        hasDivRem = plan!.HasDivRem;
        code = Emit(plan);
        skipReason = null;
        return true;
    }

    internal static byte[] Emit(NativeOffloadPlan plan)
    {
        var asm = new Arm64Assembler();
        var paramCount = plan.ParamTypes.Length;
        var totalParamCount = paramCount + (plan.HasDivRem ? 1 : 0);
        var localCount = plan.LocalTypes.Length;
        var maxStack = plan.MaxStack;

        var paramOff = new int[totalParamCount];
        var localOff = new int[localCount];
        var evalOff = new int[maxStack];

        // Randomize frame slot offsets relative to SP with optional decoy padding slots while staying within MaxFrameSize.
        var usedSlots = totalParamCount + localCount + maxStack;
        var maxSlotsAllowed = IlToX64Compiler.MaxFrameSize / 8;
        var maxExtraPad = Math.Min(4, Math.Max(0, maxSlotsAllowed - usedSlots));
        var padSlots = maxExtraPad > 0 ? ObfyRandom.GetInt32(1, maxExtraPad + 1) : 0;
        var totalSlots = usedSlots + padSlots;
        var allOffsets = new int[totalSlots];
        for (var i = 0; i < totalSlots; i++)
            allOffsets[i] = i * 8;
        for (var i = totalSlots - 1; i > 0; i--)
        {
            var j = ObfyRandom.GetInt32(i + 1);
            (allOffsets[i], allOffsets[j]) = (allOffsets[j], allOffsets[i]);
        }

        var slotCursor = 0;
        for (var i = 0; i < totalParamCount; i++)
            paramOff[i] = allOffsets[slotCursor++];

        var faultSlotOff = plan.HasDivRem ? paramOff[paramCount] : 0;

        for (var i = 0; i < localCount; i++)
            localOff[i] = allOffsets[slotCursor++];

        for (var i = 0; i < maxStack; i++)
            evalOff[i] = allOffsets[slotCursor++];

        var usedBytes = totalSlots * 8;
        var frameSize = (usedBytes + 15) & ~15;

        asm.EmitPrologue(frameSize);

        // Save incoming AAPCS64 register arguments to their randomized frame slots.
        // MaxParameters = 8 and MaxDivRemParameters = 7 guarantees intIdx <= 8 and fpIdx <= 8 (all in registers).
        var intIdx = 0;
        var fpIdx = 0;
        for (var i = 0; i < totalParamCount; i++)
        {
            if (i < paramCount && plan.ParamTypes[i] == ElementType.R4)
                asm.StrS((Arm64FpReg)fpIdx++, Arm64Reg.Sp, paramOff[i]);
            else if (i < paramCount && plan.ParamTypes[i] == ElementType.R8)
                asm.StrD((Arm64FpReg)fpIdx++, Arm64Reg.Sp, paramOff[i]);
            else
                asm.Str64(IntArgRegs[intIdx++], Arm64Reg.Sp, paramOff[i]);
        }

        var faultEpilogueLabel = plan.HasDivRem ? asm.DefineLabel() : -1;

        // Normalize sub-32-bit incoming integer parameters once in their frame slots.
        for (var i = 0; i < paramCount; i++)
        {
            var pType = plan.ParamTypes[i];
            if (pType is ElementType.I8 or ElementType.U8 or ElementType.I or ElementType.U or ElementType.R4 or ElementType.R8)
                continue;

            var rNorm = PickScratchReg();
            asm.Ldr64(rNorm, Arm64Reg.Sp, paramOff[i]);
            NormalizeValueInReg(asm, rNorm, pType, canonicalizeBool: true);
            asm.Str64(rNorm, Arm64Reg.Sp, paramOff[i]);
        }

        // Zero-initialize all locals (.locals init semantics).
        for (var i = 0; i < localCount; i++)
            asm.Str64(Arm64Reg.Xzr, Arm64Reg.Sp, localOff[i]);

        var labels = new int[plan.Instructions.Length];
        for (var i = 0; i < labels.Length; i++)
            labels[i] = asm.DefineLabel();

        for (var idx = 0; idx < plan.Instructions.Length; idx++)
        {
            asm.MarkLabel(labels[idx]);
            var instr = plan.Instructions[idx];
            var entry = plan.EntryStates[idx];
            var depth = entry.Depth;
            var code = instr.OpCode.Code;

            switch (code)
            {
                case Code.Nop:
                    break;

                case Code.Ldarg:
                case Code.Ldarg_S:
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                    {
                        IlToX64Compiler.TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        var r = PickScratchReg();
                        asm.Ldr64(r, Arm64Reg.Sp, paramOff[argIdx]);
                        NormalizeValueInReg(asm, r, plan.ParamTypes[argIdx], canonicalizeBool: false);
                        asm.Str64(r, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Starg:
                case Code.Starg_S:
                    {
                        IlToX64Compiler.TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        EmitStoreSlot(asm, evalOff[depth - 1], paramOff[argIdx], entry.Stack[depth - 1], plan.ParamTypes[argIdx]);
                        break;
                    }

                case Code.Ldloc:
                case Code.Ldloc_S:
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                    {
                        IlToX64Compiler.TryGetLocalIndex(instr, code, localCount, out var locIdx, out _);
                        var r = PickScratchReg();
                        asm.Ldr64(r, Arm64Reg.Sp, localOff[locIdx]);
                        NormalizeValueInReg(asm, r, plan.LocalTypes[locIdx], canonicalizeBool: false);
                        asm.Str64(r, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Stloc:
                case Code.Stloc_S:
                case Code.Stloc_0:
                case Code.Stloc_1:
                case Code.Stloc_2:
                case Code.Stloc_3:
                    {
                        IlToX64Compiler.TryGetLocalIndex(instr, code, localCount, out var locIdx, out _);
                        EmitStoreSlot(asm, evalOff[depth - 1], localOff[locIdx], entry.Stack[depth - 1], plan.LocalTypes[locIdx]);
                        break;
                    }

                case Code.Ldarga:
                case Code.Ldarga_S:
                    {
                        IlToX64Compiler.TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        var rAddr = PickScratchReg();
                        asm.AddImm64(rAddr, Arm64Reg.Sp, paramOff[argIdx]);
                        asm.Str64(rAddr, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Ldloca:
                case Code.Ldloca_S:
                    {
                        IlToX64Compiler.TryGetLocalIndex(instr, code, localCount, out var locIdx, out _);
                        var rAddr = PickScratchReg();
                        asm.AddImm64(rAddr, Arm64Reg.Sp, localOff[locIdx]);
                        asm.Str64(rAddr, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Ldind_I1:
                case Code.Ldind_U1:
                case Code.Ldind_I2:
                case Code.Ldind_U2:
                case Code.Ldind_I4:
                case Code.Ldind_U4:
                case Code.Ldind_I8:
                case Code.Ldind_I:
                    {
                        PickTwoScratchRegs(out var rAddr, out var rVal);
                        asm.Ldr64(rAddr, Arm64Reg.Sp, evalOff[depth - 1]);
                        switch (code)
                        {
                            case Code.Ldind_I1: asm.Ldrsb32(rVal, rAddr); break;
                            case Code.Ldind_U1: asm.Ldrb(rVal, rAddr); break;
                            case Code.Ldind_I2: asm.Ldrsh32(rVal, rAddr); break;
                            case Code.Ldind_U2: asm.Ldrh(rVal, rAddr); break;
                            case Code.Ldind_I4:
                            case Code.Ldind_U4: asm.Ldr32(rVal, rAddr, 0); break;
                            default: asm.Ldr64(rVal, rAddr, 0); break;
                        }
                        asm.Str64(rVal, Arm64Reg.Sp, evalOff[depth - 1]);
                        break;
                    }

                case Code.Ldind_R4:
                    {
                        var rAddr = PickScratchReg();
                        var fVal = PickScratchFp();
                        asm.Ldr64(rAddr, Arm64Reg.Sp, evalOff[depth - 1]);
                        asm.LdrS(fVal, rAddr, 0);
                        asm.StrS(fVal, Arm64Reg.Sp, evalOff[depth - 1]);
                        break;
                    }

                case Code.Ldind_R8:
                    {
                        var rAddr = PickScratchReg();
                        var fVal = PickScratchFp();
                        asm.Ldr64(rAddr, Arm64Reg.Sp, evalOff[depth - 1]);
                        asm.LdrD(fVal, rAddr, 0);
                        asm.StrD(fVal, Arm64Reg.Sp, evalOff[depth - 1]);
                        break;
                    }

                case Code.Stind_I1:
                case Code.Stind_I2:
                case Code.Stind_I4:
                case Code.Stind_I8:
                case Code.Stind_I:
                    {
                        PickTwoScratchRegs(out var rAddr, out var rVal);
                        asm.Ldr64(rAddr, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr64(rVal, Arm64Reg.Sp, evalOff[depth - 1]);
                        switch (code)
                        {
                            case Code.Stind_I1: asm.Strb(rVal, rAddr); break;
                            case Code.Stind_I2: asm.Strh(rVal, rAddr); break;
                            case Code.Stind_I4: asm.Str32(rVal, rAddr, 0); break;
                            default: asm.Str64(rVal, rAddr, 0); break;
                        }
                        break;
                    }

                case Code.Stind_R4:
                    {
                        var rAddr = PickScratchReg();
                        var fVal = PickScratchFp();
                        asm.Ldr64(rAddr, Arm64Reg.Sp, evalOff[depth - 2]);
                        if (entry.Stack[depth - 1] == NativeStackKind.R8)
                        {
                            asm.LdrD(fVal, Arm64Reg.Sp, evalOff[depth - 1]);
                            asm.FcvtD2S(fVal, fVal);
                        }
                        else
                        {
                            asm.LdrS(fVal, Arm64Reg.Sp, evalOff[depth - 1]);
                        }
                        asm.StrS(fVal, rAddr, 0);
                        break;
                    }

                case Code.Stind_R8:
                    {
                        var rAddr = PickScratchReg();
                        var fVal = PickScratchFp();
                        asm.Ldr64(rAddr, Arm64Reg.Sp, evalOff[depth - 2]);
                        if (entry.Stack[depth - 1] == NativeStackKind.R4)
                        {
                            asm.LdrS(fVal, Arm64Reg.Sp, evalOff[depth - 1]);
                            asm.FcvtS2D(fVal, fVal);
                        }
                        else
                        {
                            asm.LdrD(fVal, Arm64Reg.Sp, evalOff[depth - 1]);
                        }
                        asm.StrD(fVal, rAddr, 0);
                        break;
                    }

                case Code.Ldc_I4:
                case Code.Ldc_I4_S:
                case Code.Ldc_I4_0:
                case Code.Ldc_I4_1:
                case Code.Ldc_I4_2:
                case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:
                case Code.Ldc_I4_5:
                case Code.Ldc_I4_6:
                case Code.Ldc_I4_7:
                case Code.Ldc_I4_8:
                case Code.Ldc_I4_M1:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst32(asm, rDst, rTmp, instr.GetLdcI4Value());
                        asm.Str64(rDst, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Ldc_I8:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst64(asm, rDst, rTmp, (long)instr.Operand);
                        asm.Str64(rDst, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Ldc_R4:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst32(asm, rDst, rTmp, BitConverter.SingleToInt32Bits((float)instr.Operand));
                        asm.Str64(rDst, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Ldc_R8:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst64(asm, rDst, rTmp, BitConverter.DoubleToInt64Bits((double)instr.Operand));
                        asm.Str64(rDst, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Dup:
                    {
                        var r = PickScratchReg();
                        asm.Ldr64(r, Arm64Reg.Sp, evalOff[depth - 1]);
                        asm.Str64(r, Arm64Reg.Sp, evalOff[depth]);
                        break;
                    }

                case Code.Pop:
                    break;

                case Code.Add:
                case Code.Sub:
                case Code.And:
                case Code.Or:
                case Code.Xor:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IlToX64Compiler.IsFloat(lhsKind))
                        {
                            EmitFloatBinaryOp(asm, code, lhsKind, rhsKind, evalOff[depth - 2], evalOff[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8 || rhsKind == NativeStackKind.I8;
                        PickFourScratchRegs(out var rLhs, out var rRhs, out var rT1, out var rT2);
                        asm.Ldr64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr64(rRhs, Arm64Reg.Sp, evalOff[depth - 1]);
                        if (is64 && lhsKind == NativeStackKind.I4)
                            asm.Sxtw(rLhs, rLhs);
                        if (is64 && rhsKind == NativeStackKind.I4)
                            asm.Sxtw(rRhs, rRhs);
                        EmitMbaBinaryOp(asm, code, is64, rLhs, rRhs, rT1, rT2);
                        asm.Str64(rT1, Arm64Reg.Sp, evalOff[depth - 2]);
                        break;
                    }

                case Code.Mul:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IlToX64Compiler.IsFloat(lhsKind))
                        {
                            EmitFloatBinaryOp(asm, code, lhsKind, rhsKind, evalOff[depth - 2], evalOff[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8 || rhsKind == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rLhs, out var rRhs);
                        asm.Ldr64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr64(rRhs, Arm64Reg.Sp, evalOff[depth - 1]);
                        if (is64 && lhsKind == NativeStackKind.I4)
                            asm.Sxtw(rLhs, rLhs);
                        if (is64 && rhsKind == NativeStackKind.I4)
                            asm.Sxtw(rRhs, rRhs);
                        if (is64) asm.Mul64(rLhs, rLhs, rRhs); else asm.Mul32(rLhs, rLhs, rRhs);
                        asm.Str64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        break;
                    }

                case Code.Div:
                case Code.Div_Un:
                case Code.Rem:
                case Code.Rem_Un:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IlToX64Compiler.IsFloat(lhsKind))
                        {
                            EmitFloatBinaryOp(asm, code, lhsKind, rhsKind, evalOff[depth - 2], evalOff[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8;
                        PickFourScratchRegs(out var rLhs, out var rRhs, out var rQ, out var rTmp);
                        asm.Ldr64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr64(rRhs, Arm64Reg.Sp, evalOff[depth - 1]);
                        EmitDivRemFaultGuards(asm, code, is64, rLhs, rRhs, rTmp, rQ, faultSlotOff, faultEpilogueLabel);
                        EmitDivRemOp(asm, code, is64, rLhs, rRhs, rQ);
                        asm.Str64(rQ, Arm64Reg.Sp, evalOff[depth - 2]);
                        break;
                    }

                case Code.Neg:
                    {
                        var kind = entry.Stack[depth - 1];
                        if (kind == NativeStackKind.R4)
                        {
                            var f = PickScratchFp();
                            asm.LdrS(f, Arm64Reg.Sp, evalOff[depth - 1]);
                            asm.FnegS(f, f);
                            asm.StrS(f, Arm64Reg.Sp, evalOff[depth - 1]);
                        }
                        else if (kind == NativeStackKind.R8)
                        {
                            var f = PickScratchFp();
                            asm.LdrD(f, Arm64Reg.Sp, evalOff[depth - 1]);
                            asm.FnegD(f, f);
                            asm.StrD(f, Arm64Reg.Sp, evalOff[depth - 1]);
                        }
                        else
                        {
                            var is64 = kind == NativeStackKind.I8;
                            var r = PickScratchReg();
                            asm.Ldr64(r, Arm64Reg.Sp, evalOff[depth - 1]);
                            if (is64) asm.Neg64(r, r); else asm.Neg32(r, r);
                            asm.Str64(r, Arm64Reg.Sp, evalOff[depth - 1]);
                        }
                        break;
                    }

                case Code.Not:
                    {
                        var is64 = entry.Stack[depth - 1] == NativeStackKind.I8;
                        var r = PickScratchReg();
                        asm.Ldr64(r, Arm64Reg.Sp, evalOff[depth - 1]);
                        if (is64) asm.Mvn64(r, r); else asm.Mvn32(r, r);
                        asm.Str64(r, Arm64Reg.Sp, evalOff[depth - 1]);
                        break;
                    }

                case Code.Shl:
                case Code.Shr:
                case Code.Shr_Un:
                    {
                        var is64 = entry.Stack[depth - 2] == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rVal, out var rShift);
                        asm.Ldr64(rVal, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr32(rShift, Arm64Reg.Sp, evalOff[depth - 1]);
                        switch (code)
                        {
                            case Code.Shl:
                                if (is64) asm.Lslv64(rVal, rVal, rShift); else asm.Lslv32(rVal, rVal, rShift);
                                break;
                            case Code.Shr:
                                if (is64) asm.Asrv64(rVal, rVal, rShift); else asm.Asrv32(rVal, rVal, rShift);
                                break;
                            case Code.Shr_Un:
                                if (is64) asm.Lsrv64(rVal, rVal, rShift); else asm.Lsrv32(rVal, rVal, rShift);
                                break;
                        }
                        asm.Str64(rVal, Arm64Reg.Sp, evalOff[depth - 2]);
                        break;
                    }

                case Code.Conv_I1:
                case Code.Conv_U1:
                case Code.Conv_I2:
                case Code.Conv_U2:
                case Code.Conv_I4:
                case Code.Conv_U4:
                case Code.Conv_I8:
                case Code.Conv_U8:
                case Code.Conv_I:
                case Code.Conv_U:
                case Code.Conv_R4:
                case Code.Conv_R8:
                case Code.Conv_R_Un:
                    EmitConversion(asm, code, entry.Stack[depth - 1], evalOff[depth - 1]);
                    break;

                case Code.Ceq:
                case Code.Cgt:
                case Code.Cgt_Un:
                case Code.Clt:
                case Code.Clt_Un:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IlToX64Compiler.IsFloat(lhsKind))
                        {
                            EmitFloatCompare(asm, code, lhsKind, rhsKind, evalOff[depth - 2], evalOff[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rLhs, out var rRhs);
                        asm.Ldr64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr64(rRhs, Arm64Reg.Sp, evalOff[depth - 1]);
                        if (is64) asm.Cmp64(rLhs, rRhs); else asm.Cmp32(rLhs, rRhs);
                        asm.Cset(rLhs, GetIntCompareCondition(code));
                        asm.Str64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        break;
                    }

                case Code.Br:
                case Code.Br_S:
                    asm.B(labels[plan.IndexByInstr[(Instruction)instr.Operand]]);
                    break;

                case Code.Brfalse:
                case Code.Brfalse_S:
                case Code.Brtrue:
                case Code.Brtrue_S:
                    {
                        var is64 = entry.Stack[depth - 1] == NativeStackKind.I8;
                        var r = PickScratchReg();
                        var targetLabel = labels[plan.IndexByInstr[(Instruction)instr.Operand]];
                        asm.Ldr64(r, Arm64Reg.Sp, evalOff[depth - 1]);
                        var isFalse = code is Code.Brfalse or Code.Brfalse_S;
                        if (is64)
                        {
                            if (isFalse) asm.Cbz64(r, targetLabel); else asm.Cbnz64(r, targetLabel);
                        }
                        else
                        {
                            if (isFalse) asm.Cbz32(r, targetLabel); else asm.Cbnz32(r, targetLabel);
                        }
                        break;
                    }

                case Code.Beq:
                case Code.Beq_S:
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                case Code.Bge:
                case Code.Bge_S:
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                case Code.Bgt:
                case Code.Bgt_S:
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                case Code.Ble:
                case Code.Ble_S:
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                case Code.Blt:
                case Code.Blt_S:
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        var targetLabel = labels[plan.IndexByInstr[(Instruction)instr.Operand]];
                        if (IlToX64Compiler.IsFloat(lhsKind))
                        {
                            EmitFloatBranch(asm, code, lhsKind, rhsKind, evalOff[depth - 2], evalOff[depth - 1], targetLabel);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rLhs, out var rRhs);
                        asm.Ldr64(rLhs, Arm64Reg.Sp, evalOff[depth - 2]);
                        asm.Ldr64(rRhs, Arm64Reg.Sp, evalOff[depth - 1]);
                        if (is64) asm.Cmp64(rLhs, rRhs); else asm.Cmp32(rLhs, rRhs);
                        asm.BCond(GetIntBranchCondition(code), targetLabel);
                        break;
                    }

                case Code.Switch:
                    {
                        var targets = (Instruction[])instr.Operand;
                        var targetLabels = new int[targets.Length];
                        for (var i = 0; i < targets.Length; i++)
                            targetLabels[i] = labels[plan.IndexByInstr[targets[i]]];
                        asm.Ldr32(Arm64Reg.X0, Arm64Reg.Sp, evalOff[depth - 1]);
                        var oddMult = (NextNonZeroInt32() | 1) & 0x7FFFFFFF;
                        var addOff = NextNonZeroInt32();
                        var entryMask = NextNonZeroInt32();
                        asm.EmitSwitchDispatch(targetLabels, labels[idx + 1], oddMult, addOff, entryMask);
                        break;
                    }

                case Code.Ret:
                    if (plan.ReturnType != ElementType.Void)
                    {
                        var retSrcKind = entry.Stack[0];
                        if (plan.ReturnType == ElementType.R4)
                        {
                            if (retSrcKind == NativeStackKind.R8)
                            {
                                asm.LdrD(Arm64FpReg.V0, Arm64Reg.Sp, evalOff[0]);
                                asm.FcvtD2S(Arm64FpReg.V0, Arm64FpReg.V0);
                            }
                            else
                            {
                                asm.LdrS(Arm64FpReg.V0, Arm64Reg.Sp, evalOff[0]);
                            }
                        }
                        else if (plan.ReturnType == ElementType.R8)
                        {
                            if (retSrcKind == NativeStackKind.R4)
                            {
                                asm.LdrS(Arm64FpReg.V0, Arm64Reg.Sp, evalOff[0]);
                                asm.FcvtS2D(Arm64FpReg.V0, Arm64FpReg.V0);
                            }
                            else
                            {
                                asm.LdrD(Arm64FpReg.V0, Arm64Reg.Sp, evalOff[0]);
                            }
                        }
                        else
                        {
                            asm.Ldr64(Arm64Reg.X0, Arm64Reg.Sp, evalOff[0]);
                            NormalizeValueInReg(asm, Arm64Reg.X0, plan.ReturnType, canonicalizeBool: true);
                        }
                    }
                    asm.EmitEpilogue();
                    break;
            }
        }

        if (plan.HasDivRem)
        {
            asm.MarkLabel(faultEpilogueLabel);
            if (plan.ReturnType is ElementType.R4 or ElementType.R8)
                asm.FmovGprToD(Arm64FpReg.V0, Arm64Reg.Xzr);
            else
                asm.Movz64(Arm64Reg.X0, 0, 0);
            asm.EmitEpilogue();
        }

        return asm.ToArray();
    }

    private static int NextNonZeroInt32()
    {
        int value;
        do
        {
            value = BinaryPrimitives.ReadInt32LittleEndian(ObfyRandom.GetBytes(4));
        }
        while (value == 0);
        return value;
    }

    private static long NextNonZeroInt64()
    {
        long value;
        do
        {
            value = BinaryPrimitives.ReadInt64LittleEndian(ObfyRandom.GetBytes(8));
        }
        while (value == 0);
        return value;
    }

    private static Arm64Reg PickScratchReg() =>
        ScratchRegPool[ObfyRandom.GetInt32(ScratchRegPool.Length)];

    private static void PickTwoScratchRegs(out Arm64Reg r0, out Arm64Reg r1)
    {
        var i0 = ObfyRandom.GetInt32(ScratchRegPool.Length);
        var i1 = (i0 + 1 + ObfyRandom.GetInt32(ScratchRegPool.Length - 1)) % ScratchRegPool.Length;
        r0 = ScratchRegPool[i0];
        r1 = ScratchRegPool[i1];
    }

    private static void PickFourScratchRegs(out Arm64Reg r0, out Arm64Reg r1, out Arm64Reg r2, out Arm64Reg r3)
    {
        Span<int> idx = [0, 1, 2, 3, 4, 5, 6];
        for (var i = 0; i < 4; i++)
        {
            var j = i + ObfyRandom.GetInt32(idx.Length - i);
            (idx[i], idx[j]) = (idx[j], idx[i]);
        }
        r0 = ScratchRegPool[idx[0]];
        r1 = ScratchRegPool[idx[1]];
        r2 = ScratchRegPool[idx[2]];
        r3 = ScratchRegPool[idx[3]];
    }

    private static Arm64FpReg PickScratchFp() =>
        ScratchFpPool[ObfyRandom.GetInt32(ScratchFpPool.Length)];

    private static void PickTwoScratchFps(out Arm64FpReg f0, out Arm64FpReg f1)
    {
        var i0 = ObfyRandom.GetInt32(ScratchFpPool.Length);
        var i1 = (i0 + 1 + ObfyRandom.GetInt32(ScratchFpPool.Length - 1)) % ScratchFpPool.Length;
        f0 = ScratchFpPool[i0];
        f1 = ScratchFpPool[i1];
    }

    private static void EmitStoreSlot(
        Arm64Assembler asm,
        int srcOff,
        int dstOff,
        NativeStackKind srcKind,
        ElementType dstType)
    {
        if (dstType == ElementType.R4 && srcKind == NativeStackKind.R8)
        {
            var f = PickScratchFp();
            asm.LdrD(f, Arm64Reg.Sp, srcOff);
            asm.FcvtD2S(f, f);
            asm.StrS(f, Arm64Reg.Sp, dstOff);
            return;
        }

        if (dstType == ElementType.R8 && srcKind == NativeStackKind.R4)
        {
            var f = PickScratchFp();
            asm.LdrS(f, Arm64Reg.Sp, srcOff);
            asm.FcvtS2D(f, f);
            asm.StrD(f, Arm64Reg.Sp, dstOff);
            return;
        }

        var r = PickScratchReg();
        asm.Ldr64(r, Arm64Reg.Sp, srcOff);
        NormalizeValueInReg(asm, r, dstType, canonicalizeBool: true);
        asm.Str64(r, Arm64Reg.Sp, dstOff);
    }

    private static void EmitSplitConst32(Arm64Assembler asm, Arm64Reg dst, Arm64Reg tmp, int imm)
    {
        var k = NextNonZeroInt32();
        switch (ObfyRandom.GetInt32(3))
        {
            case 0:
                asm.MovImm32(dst, imm ^ k);
                asm.MovImm32(tmp, k);
                asm.Eor32(dst, dst, tmp);
                break;
            case 1:
                asm.MovImm32(dst, unchecked(imm - k));
                asm.MovImm32(tmp, k);
                asm.Add32(dst, dst, tmp);
                break;
            default:
                asm.MovImm32(dst, ~unchecked(imm + k));
                asm.Mvn32(dst, dst);
                asm.MovImm32(tmp, k);
                asm.Sub32(dst, dst, tmp);
                break;
        }
    }

    private static void EmitSplitConst64(Arm64Assembler asm, Arm64Reg dst, Arm64Reg tmp, long imm)
    {
        var k = NextNonZeroInt64();
        switch (ObfyRandom.GetInt32(3))
        {
            case 0:
                asm.MovImm64(dst, imm ^ k);
                asm.MovImm64(tmp, k);
                asm.Eor64(dst, dst, tmp);
                break;
            case 1:
                asm.MovImm64(dst, unchecked(imm - k));
                asm.MovImm64(tmp, k);
                asm.Add64(dst, dst, tmp);
                break;
            default:
                asm.MovImm64(dst, ~unchecked(imm + k));
                asm.Mvn64(dst, dst);
                asm.MovImm64(tmp, k);
                asm.Sub64(dst, dst, tmp);
                break;
        }
    }

    private static void EmitMbaBinaryOp(
        Arm64Assembler asm,
        Code code,
        bool is64,
        Arm64Reg a,
        Arm64Reg b,
        Arm64Reg t1,
        Arm64Reg t2)
    {
        void Add(Arm64Reg d, Arm64Reg x, Arm64Reg y) { if (is64) asm.Add64(d, x, y); else asm.Add32(d, x, y); }
        void Sub(Arm64Reg d, Arm64Reg x, Arm64Reg y) { if (is64) asm.Sub64(d, x, y); else asm.Sub32(d, x, y); }
        void And(Arm64Reg d, Arm64Reg x, Arm64Reg y) { if (is64) asm.And64(d, x, y); else asm.And32(d, x, y); }
        void Orr(Arm64Reg d, Arm64Reg x, Arm64Reg y) { if (is64) asm.Orr64(d, x, y); else asm.Orr32(d, x, y); }
        void Eor(Arm64Reg d, Arm64Reg x, Arm64Reg y) { if (is64) asm.Eor64(d, x, y); else asm.Eor32(d, x, y); }
        void Mvn(Arm64Reg d, Arm64Reg x) { if (is64) asm.Mvn64(d, x); else asm.Mvn32(d, x); }

        switch (code)
        {
            case Code.Add:
                switch (ObfyRandom.GetInt32(3))
                {
                    case 0:
                        Eor(t1, a, b);
                        And(t2, a, b);
                        Add(t2, t2, t2);
                        Add(t1, t1, t2);
                        break;
                    case 1:
                        Orr(t1, a, b);
                        And(t2, a, b);
                        Add(t1, t1, t2);
                        break;
                    default:
                        Orr(t1, a, b);
                        Add(t1, t1, t1);
                        Eor(t2, a, b);
                        Sub(t1, t1, t2);
                        break;
                }
                break;

            case Code.Sub:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        Eor(t1, a, b);
                        Mvn(t2, a);
                        And(t2, t2, b);
                        Add(t2, t2, t2);
                        Sub(t1, t1, t2);
                        break;
                    default:
                        Mvn(t1, b);
                        And(t1, t1, a);
                        Mvn(t2, a);
                        And(t2, t2, b);
                        Sub(t1, t1, t2);
                        break;
                }
                break;

            case Code.Xor:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        Orr(t1, a, b);
                        And(t2, a, b);
                        Sub(t1, t1, t2);
                        break;
                    default:
                        Add(t1, a, b);
                        And(t2, a, b);
                        Add(t2, t2, t2);
                        Sub(t1, t1, t2);
                        break;
                }
                break;

            case Code.Or:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        Eor(t1, a, b);
                        And(t2, a, b);
                        Add(t1, t1, t2);
                        break;
                    default:
                        Add(t1, a, b);
                        And(t2, a, b);
                        Sub(t1, t1, t2);
                        break;
                }
                break;

            case Code.And:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        Add(t1, a, b);
                        Orr(t2, a, b);
                        Sub(t1, t1, t2);
                        break;
                    default:
                        Orr(t1, a, b);
                        Eor(t2, a, b);
                        Sub(t1, t1, t2);
                        break;
                }
                break;
        }
    }

    private static void EmitDivRemFaultGuards(
        Arm64Assembler asm,
        Code code,
        bool is64,
        Arm64Reg rLhs,
        Arm64Reg rRhs,
        Arm64Reg rTmp,
        Arm64Reg rFaultPtr,
        int faultSlotOff,
        int faultEpilogueLabel)
    {
        var divOkLabel = asm.DefineLabel();
        if (is64) asm.Cbnz64(rRhs, divOkLabel); else asm.Cbnz32(rRhs, divOkLabel);
        asm.Ldr64(rFaultPtr, Arm64Reg.Sp, faultSlotOff);
        asm.MovImm32(rTmp, 1);
        asm.Str32(rTmp, rFaultPtr, 0);
        asm.B(faultEpilogueLabel);
        asm.MarkLabel(divOkLabel);

        if (code is not (Code.Div or Code.Rem))
            return;

        var noOverflowLabel = asm.DefineLabel();
        if (is64)
        {
            asm.MovImm64(rTmp, -1L);
            asm.Cmp64(rRhs, rTmp);
            asm.BCond(Arm64Cond.NE, noOverflowLabel);
            asm.MovImm64(rTmp, long.MinValue);
            asm.Cmp64(rLhs, rTmp);
        }
        else
        {
            asm.MovImm32(rTmp, -1);
            asm.Cmp32(rRhs, rTmp);
            asm.BCond(Arm64Cond.NE, noOverflowLabel);
            asm.MovImm32(rTmp, int.MinValue);
            asm.Cmp32(rLhs, rTmp);
        }

        asm.BCond(Arm64Cond.NE, noOverflowLabel);
        asm.Ldr64(rFaultPtr, Arm64Reg.Sp, faultSlotOff);
        asm.MovImm32(rTmp, 2);
        asm.Str32(rTmp, rFaultPtr, 0);
        asm.B(faultEpilogueLabel);
        asm.MarkLabel(noOverflowLabel);
    }

    private static void EmitDivRemOp(
        Arm64Assembler asm,
        Code code,
        bool is64,
        Arm64Reg rLhs,
        Arm64Reg rRhs,
        Arm64Reg rDst)
    {
        switch (code)
        {
            case Code.Div:
                if (is64) asm.Sdiv64(rDst, rLhs, rRhs); else asm.Sdiv32(rDst, rLhs, rRhs);
                break;
            case Code.Rem:
                if (is64)
                {
                    asm.Sdiv64(rDst, rLhs, rRhs);
                    asm.Msub64(rDst, rDst, rRhs, rLhs);
                }
                else
                {
                    asm.Sdiv32(rDst, rLhs, rRhs);
                    asm.Msub32(rDst, rDst, rRhs, rLhs);
                }
                break;
            case Code.Div_Un:
                if (is64) asm.Udiv64(rDst, rLhs, rRhs); else asm.Udiv32(rDst, rLhs, rRhs);
                break;
            case Code.Rem_Un:
                if (is64)
                {
                    asm.Udiv64(rDst, rLhs, rRhs);
                    asm.Msub64(rDst, rDst, rRhs, rLhs);
                }
                else
                {
                    asm.Udiv32(rDst, rLhs, rRhs);
                    asm.Msub32(rDst, rDst, rRhs, rLhs);
                }
                break;
        }
    }

    private static void LoadFloatOperands(
        Arm64Assembler asm,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsOff,
        int rhsOff,
        out Arm64FpReg fLhs,
        out Arm64FpReg fRhs,
        out bool isDouble)
    {
        isDouble = lhsKind == NativeStackKind.R8 || rhsKind == NativeStackKind.R8;
        PickTwoScratchFps(out fLhs, out fRhs);

        if (lhsKind == NativeStackKind.R8)
        {
            asm.LdrD(fLhs, Arm64Reg.Sp, lhsOff);
        }
        else
        {
            asm.LdrS(fLhs, Arm64Reg.Sp, lhsOff);
            if (isDouble)
                asm.FcvtS2D(fLhs, fLhs);
        }

        if (rhsKind == NativeStackKind.R8)
        {
            asm.LdrD(fRhs, Arm64Reg.Sp, rhsOff);
        }
        else
        {
            asm.LdrS(fRhs, Arm64Reg.Sp, rhsOff);
            if (isDouble)
                asm.FcvtS2D(fRhs, fRhs);
        }
    }

    private static void EmitFloatBinaryOp(
        Arm64Assembler asm,
        Code code,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsOff,
        int rhsOff)
    {
        LoadFloatOperands(asm, lhsKind, rhsKind, lhsOff, rhsOff, out var fLhs, out var fRhs, out var isDouble);
        switch (code)
        {
            case Code.Add:
                if (isDouble) asm.FaddD(fLhs, fLhs, fRhs); else asm.FaddS(fLhs, fLhs, fRhs);
                break;
            case Code.Sub:
                if (isDouble) asm.FsubD(fLhs, fLhs, fRhs); else asm.FsubS(fLhs, fLhs, fRhs);
                break;
            case Code.Mul:
                if (isDouble) asm.FmulD(fLhs, fLhs, fRhs); else asm.FmulS(fLhs, fLhs, fRhs);
                break;
            case Code.Div:
                if (isDouble) asm.FdivD(fLhs, fLhs, fRhs); else asm.FdivS(fLhs, fLhs, fRhs);
                break;
        }

        if (isDouble)
            asm.StrD(fLhs, Arm64Reg.Sp, lhsOff);
        else
            asm.StrS(fLhs, Arm64Reg.Sp, lhsOff);
    }

    private static void EmitFloatCompare(
        Arm64Assembler asm,
        Code code,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsOff,
        int rhsOff)
    {
        LoadFloatOperands(asm, lhsKind, rhsKind, lhsOff, rhsOff, out var fLhs, out var fRhs, out var isDouble);
        if (isDouble) asm.FcmpD(fLhs, fRhs); else asm.FcmpS(fLhs, fRhs);
        var rDst = PickScratchReg();
        asm.Cset(rDst, GetFloatCompareCondition(code));
        asm.Str64(rDst, Arm64Reg.Sp, lhsOff);
    }

    private static void EmitFloatBranch(
        Arm64Assembler asm,
        Code code,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsOff,
        int rhsOff,
        int targetLabel)
    {
        LoadFloatOperands(asm, lhsKind, rhsKind, lhsOff, rhsOff, out var fLhs, out var fRhs, out var isDouble);
        if (isDouble) asm.FcmpD(fLhs, fRhs); else asm.FcmpS(fLhs, fRhs);
        asm.BCond(GetFloatBranchCondition(code), targetLabel);
    }

    private static void EmitConversion(Arm64Assembler asm, Code code, NativeStackKind srcKind, int slotOff)
    {
        switch (code)
        {
            case Code.Conv_R4:
                {
                    if (srcKind == NativeStackKind.R4)
                        return;
                    var f = PickScratchFp();
                    if (srcKind == NativeStackKind.R8)
                    {
                        asm.LdrD(f, Arm64Reg.Sp, slotOff);
                        asm.FcvtD2S(f, f);
                    }
                    else
                    {
                        var r = PickScratchReg();
                        if (srcKind == NativeStackKind.I8)
                        {
                            asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                            asm.ScvtfS64(f, r);
                        }
                        else
                        {
                            asm.Ldr32(r, Arm64Reg.Sp, slotOff);
                            asm.ScvtfS32(f, r);
                        }
                    }
                    asm.StrS(f, Arm64Reg.Sp, slotOff);
                    return;
                }

            case Code.Conv_R8:
                {
                    if (srcKind == NativeStackKind.R8)
                        return;
                    var f = PickScratchFp();
                    if (srcKind == NativeStackKind.R4)
                    {
                        asm.LdrS(f, Arm64Reg.Sp, slotOff);
                        asm.FcvtS2D(f, f);
                    }
                    else
                    {
                        var r = PickScratchReg();
                        if (srcKind == NativeStackKind.I8)
                        {
                            asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                            asm.ScvtfD64(f, r);
                        }
                        else
                        {
                            asm.Ldr32(r, Arm64Reg.Sp, slotOff);
                            asm.ScvtfD32(f, r);
                        }
                    }
                    asm.StrD(f, Arm64Reg.Sp, slotOff);
                    return;
                }

            case Code.Conv_R_Un:
                {
                    var f = PickScratchFp();
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.I8)
                    {
                        asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                        asm.UcvtfD64(f, r);
                    }
                    else
                    {
                        asm.Ldr32(r, Arm64Reg.Sp, slotOff);
                        asm.UcvtfD32(f, r);
                    }
                    asm.StrD(f, Arm64Reg.Sp, slotOff);
                    return;
                }

            case Code.Conv_I1:
            case Code.Conv_U1:
            case Code.Conv_I2:
            case Code.Conv_U2:
            case Code.Conv_I4:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var f = PickScratchFp();
                        asm.LdrS(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzs32S(r, f);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var f = PickScratchFp();
                        asm.LdrD(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzs32D(r, f);
                    }
                    else
                    {
                        asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                    }

                    switch (code)
                    {
                        case Code.Conv_I1: asm.Sxtb(r, r); break;
                        case Code.Conv_U1: asm.Uxtb(r, r); break;
                        case Code.Conv_I2: asm.Sxth(r, r); break;
                        case Code.Conv_U2: asm.Uxth(r, r); break;
                        case Code.Conv_I4: asm.Mov32(r, r); break;
                    }
                    asm.Str64(r, Arm64Reg.Sp, slotOff);
                    return;
                }

            case Code.Conv_U4:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var f = PickScratchFp();
                        asm.LdrS(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzs64S(r, f);
                        asm.Mov32(r, r);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var f = PickScratchFp();
                        asm.LdrD(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzs64D(r, f);
                        asm.Mov32(r, r);
                    }
                    else
                    {
                        asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                        asm.Mov32(r, r);
                    }
                    asm.Str64(r, Arm64Reg.Sp, slotOff);
                    return;
                }

            case Code.Conv_I8:
            case Code.Conv_I:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var f = PickScratchFp();
                        asm.LdrS(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzs64S(r, f);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var f = PickScratchFp();
                        asm.LdrD(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzs64D(r, f);
                    }
                    else
                    {
                        asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                        if (srcKind == NativeStackKind.I4)
                            asm.Sxtw(r, r);
                    }
                    asm.Str64(r, Arm64Reg.Sp, slotOff);
                    return;
                }

            case Code.Conv_U8:
            case Code.Conv_U:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var f = PickScratchFp();
                        asm.LdrS(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzu64S(r, f);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var f = PickScratchFp();
                        asm.LdrD(f, Arm64Reg.Sp, slotOff);
                        asm.Fcvtzu64D(r, f);
                    }
                    else
                    {
                        asm.Ldr64(r, Arm64Reg.Sp, slotOff);
                        if (srcKind == NativeStackKind.I4)
                            asm.Mov32(r, r);
                    }
                    asm.Str64(r, Arm64Reg.Sp, slotOff);
                    return;
                }
        }
    }

    private static void NormalizeValueInReg(Arm64Assembler asm, Arm64Reg reg, ElementType type, bool canonicalizeBool)
    {
        switch (type)
        {
            case ElementType.Boolean:
                asm.Uxtb(reg, reg);
                if (canonicalizeBool)
                {
                    asm.Cmp32(reg, Arm64Reg.Xzr);
                    asm.Cset(reg, Arm64Cond.NE);
                }
                break;
            case ElementType.U1:
                asm.Uxtb(reg, reg);
                break;
            case ElementType.I1:
                asm.Sxtb(reg, reg);
                break;
            case ElementType.U2:
            case ElementType.Char:
                asm.Uxth(reg, reg);
                break;
            case ElementType.I2:
                asm.Sxth(reg, reg);
                break;
            case ElementType.I4:
            case ElementType.U4:
                asm.Mov32(reg, reg);
                break;
        }
    }

    private static Arm64Cond GetIntCompareCondition(Code code) => code switch
    {
        Code.Ceq => Arm64Cond.EQ,
        Code.Cgt => Arm64Cond.GT,
        Code.Cgt_Un => Arm64Cond.HI,
        Code.Clt => Arm64Cond.LT,
        Code.Clt_Un => Arm64Cond.CC,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };

    private static Arm64Cond GetIntBranchCondition(Code code) => code switch
    {
        Code.Beq or Code.Beq_S => Arm64Cond.EQ,
        Code.Bne_Un or Code.Bne_Un_S => Arm64Cond.NE,
        Code.Bge or Code.Bge_S => Arm64Cond.GE,
        Code.Bge_Un or Code.Bge_Un_S => Arm64Cond.CS,
        Code.Bgt or Code.Bgt_S => Arm64Cond.GT,
        Code.Bgt_Un or Code.Bgt_Un_S => Arm64Cond.HI,
        Code.Ble or Code.Ble_S => Arm64Cond.LE,
        Code.Ble_Un or Code.Ble_Un_S => Arm64Cond.LS,
        Code.Blt or Code.Blt_S => Arm64Cond.LT,
        Code.Blt_Un or Code.Blt_Un_S => Arm64Cond.CC,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };

    // ARMv8-A FCMP NZCV: == -> 0110, < -> 1000, > -> 0010, NaN -> 0011.
    private static Arm64Cond GetFloatCompareCondition(Code code) => code switch
    {
        Code.Ceq => Arm64Cond.EQ,       // ordered ==
        Code.Cgt => Arm64Cond.GT,       // ordered >
        Code.Cgt_Un => Arm64Cond.HI,    // > or unordered
        Code.Clt => Arm64Cond.MI,       // ordered <
        Code.Clt_Un => Arm64Cond.LT,    // < or unordered
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };

    private static Arm64Cond GetFloatBranchCondition(Code code) => code switch
    {
        Code.Beq or Code.Beq_S => Arm64Cond.EQ,         // ordered ==
        Code.Bne_Un or Code.Bne_Un_S => Arm64Cond.NE,   // != or unordered
        Code.Bge or Code.Bge_S => Arm64Cond.GE,         // ordered >=
        Code.Bge_Un or Code.Bge_Un_S => Arm64Cond.PL,   // >= or unordered
        Code.Bgt or Code.Bgt_S => Arm64Cond.GT,         // ordered >
        Code.Bgt_Un or Code.Bgt_Un_S => Arm64Cond.HI,   // > or unordered
        Code.Ble or Code.Ble_S => Arm64Cond.LS,         // ordered <=
        Code.Ble_Un or Code.Ble_Un_S => Arm64Cond.LE,   // <= or unordered
        Code.Blt or Code.Blt_S => Arm64Cond.MI,         // ordered <
        Code.Blt_Un or Code.Blt_Un_S => Arm64Cond.LT,   // < or unordered
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };
}
