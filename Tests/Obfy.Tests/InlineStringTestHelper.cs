using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Test helpers for verifying <c>InlineStringEmitter</c> output: zero plaintext <c>ldstr</c>,
/// decoding emitted <c>&lt;dsN&gt;()</c> string helpers, and locating XOR-split 32-bit constants.
/// </summary>
internal static class InlineStringTestHelper
{
    public static void AssertZeroLdstrInType(TypeDef type)
    {
        foreach (var method in type.Methods.Where(m => m.HasBody))
        {
            method.Body.Instructions.ShouldNotContain(
                i => i.OpCode == OpCodes.Ldstr,
                $"{type.FullName}.{method.Name} leaked a plaintext OpCodes.Ldstr.");
        }
    }

    public static List<string> GetDecodedStrings(MethodDef caller)
    {
        var results = new List<string>();
        foreach (var instr in caller.Body.Instructions)
        {
            if (instr.OpCode == OpCodes.Call &&
                instr.Operand is MethodDef callee &&
                callee.Name.String.StartsWith("<ds", StringComparison.Ordinal))
            {
                results.Add(DecodeInlineStringMethod(callee));
            }
        }

        return results;
    }

    public static string DecodeInlineStringMethod(MethodDef decoder)
    {
        var ins = decoder.Body.Instructions;
        ins.ShouldNotContain(i => i.OpCode == OpCodes.Ldstr);
        ins[0].IsLdcI4().ShouldBeTrue();
        var len = ins[0].GetLdcI4Value();
        if (len == 0)
            return string.Empty;

        var chars = new char[len];
        var offset = 3; // after: ldc.i4 len, newarr System.Char, stloc
        if (len <= 24)
        {
            for (var p = 0; p < len; p++, offset += 11)
            {
                var idx = ins[offset + 1].GetLdcI4Value();
                var encoded = (ushort)ins[offset + 2].GetLdcI4Value();
                var k0 = (ushort)ins[offset + 3].GetLdcI4Value();
                var k1 = (ushort)ins[offset + 5].GetLdcI4Value();
                chars[idx] = (char)(encoded ^ unchecked((ushort)(k0 + idx * k1)));
            }
        }
        else
        {
            var raw = new ushort[len];
            for (var p = 0; p < len; p++, offset += 4)
            {
                var idx = ins[offset + 1].GetLdcI4Value();
                raw[idx] = (ushort)ins[offset + 2].GetLdcI4Value();
            }

            var mulIdx = -1;
            for (var i = offset; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Mul)
                {
                    mulIdx = i;
                    break;
                }
            }

            mulIdx.ShouldBeGreaterThanOrEqualTo(3);
            var k0 = (ushort)ins[mulIdx - 3].GetLdcI4Value();
            var k1 = (ushort)ins[mulIdx - 1].GetLdcI4Value();
            for (var idx = 0; idx < len; idx++)
                chars[idx] = (char)(raw[idx] ^ unchecked((ushort)(k0 + idx * k1)));
        }

        return new string(chars);
    }

    public static int FindSplitInt32XorIndex(IList<Instruction> instructions, int expectedValue)
    {
        for (var i = 0; i <= instructions.Count - 3; i++)
        {
            if (instructions[i].OpCode == OpCodes.Ldc_I4 &&
                instructions[i + 1].OpCode == OpCodes.Ldc_I4 &&
                instructions[i + 2].OpCode == OpCodes.Xor &&
                (instructions[i].GetLdcI4Value() ^ instructions[i + 1].GetLdcI4Value()) == expectedValue)
            {
                return i + 2;
            }
        }

        return -1;
    }
}
