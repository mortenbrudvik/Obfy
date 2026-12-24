using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.Utilities;

/// <summary>
/// Emits runtime decryptor IL that matches <see cref="EncryptionHelper"/>.
/// </summary>
internal static class DecryptorIl
{
    public static MethodDef CreateXorDecryptBytes(ModuleDef module, string name, MethodAttributes attributes) =>
        CreateXorDecryptBytesCore(
            module,
            name,
            attributes,
            MethodSig.CreateStatic(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte)),
            emitKeyByte: (body, iLocal) =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
                body.Instructions.Add(Instruction.Create(OpCodes.Rem));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
            });

    /// <summary>
    /// Emits <c>static byte[] D(byte[] data, byte[] key)</c> matching
    /// <see cref="EncryptionHelper.EncryptBytesSaltedXor"/>.
    /// </summary>
    public static MethodDef CreateSaltedXorDecryptBytes(ModuleDef module, string name, MethodAttributes attributes)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte)),
            attributes);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var resultLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var payloadLenLocal = new Local(module.CorLibTypes.Int32);
        var stateLocal = new Local(module.CorLibTypes.Int32);
        var iLocal = new Local(module.CorLibTypes.Int32);
        var k0Local = new Local(module.CorLibTypes.Int32);
        var saltByteLocal = new Local(module.CorLibTypes.Int32);
        var k1Local = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(resultLocal);
        body.Variables.Add(payloadLenLocal);
        body.Variables.Add(stateLocal);
        body.Variables.Add(iLocal);
        body.Variables.Add(k0Local);
        body.Variables.Add(saltByteLocal);
        body.Variables.Add(k1Local);

        var argExCtor = CreateArgumentExceptionCtor(module);
        var checkKey = Instruction.Create(OpCodes.Ldarg_1);
        var validArgs = Instruction.Create(OpCodes.Ldarg_0);
        var throwInvalid = Instruction.Create(OpCodes.Newobj, argExCtor);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(8));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, throwInvalid));

        body.Instructions.Add(checkKey);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, validArgs));

        body.Instructions.Add(throwInvalid);
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        // payloadLen = data.Length - 8; result = new byte[payloadLen];
        body.Instructions.Add(validArgs);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(8));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, payloadLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, payloadLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

        // state = seed0 ^ (seed1 * 0x9E3779B9)
        EmitArg0LittleEndianInt32(body, 0);
        EmitArg0LittleEndianInt32(body, 4);
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x9E3779B9u)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stateLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        var loopStart = Instruction.Create(OpCodes.Ldarg_1);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        // k0 = key[i % key.Length]
        body.Instructions.Add(loopStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Rem_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k0Local));

        // saltByte = data[i & 7]
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(7));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, saltByteLocal));

        // k1 = key[(i + saltByte) % key.Length]
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, saltByteLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Rem_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k1Local));

        // state ^= (k0 + (i * 0x9E3779B9)) ^ ((k1 << 16) | saltByte)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k0Local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x9E3779B9u)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k1Local));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, saltByteLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stateLocal));

        EmitXorShiftRight(body, stateLocal, 16);
        EmitMulConst(body, stateLocal, unchecked((int)0x85EBCA6Bu));
        EmitXorShiftRight(body, stateLocal, 13);
        EmitMulConst(body, stateLocal, unchecked((int)0xC2B2AE35u));
        EmitXorShiftRight(body, stateLocal, 16);

        // result[i] = (byte)(data[i + 8] ^ (state ^ (state >>> 8)))
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(8));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, payloadLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopStart));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    /// <summary>
    /// Emits <c>static byte[] D(byte[] data, byte[] key, int index)</c> mixing the per-entry
    /// index, per-build <paramref name="saltSeed"/>, and key bytes via a 32-bit ARX permutation.
    /// </summary>
    public static MethodDef CreateIndexedXorDecryptBytes(
        ModuleDef module,
        string name,
        MethodAttributes attributes,
        int saltSeed = 0) =>
        CreateXorDecryptBytesCore(
            module,
            name,
            attributes,
            MethodSig.CreateStatic(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32),
            emitKeyByte: (body, iLocal) =>
            {
                var k0Local = new Local(module.CorLibTypes.Int32);
                var k1Local = new Local(module.CorLibTypes.Int32);
                var sLocal = new Local(module.CorLibTypes.Int32);
                body.Variables.Add(k0Local);
                body.Variables.Add(k1Local);
                body.Variables.Add(sLocal);

                // k0 = key[(i + index) % key.Length]
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
                body.Instructions.Add(Instruction.Create(OpCodes.Rem_Un));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k0Local));

                // k1 = key[(i + index * 7 + 13) % key.Length]
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                body.Instructions.Add(Instruction.CreateLdcI4(7));
                body.Instructions.Add(Instruction.Create(OpCodes.Mul));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.CreateLdcI4(13));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
                body.Instructions.Add(Instruction.Create(OpCodes.Rem_Un));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k1Local));

                // s = (saltSeed ^ (index * 0x9E3779B9) ^ (i * 0x85EBCA6B)) + (k0 ^ (k1 << 8))
                body.Instructions.Add(Instruction.CreateLdcI4(saltSeed));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x9E3779B9u)));
                body.Instructions.Add(Instruction.Create(OpCodes.Mul));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x85EBCA6Bu)));
                body.Instructions.Add(Instruction.Create(OpCodes.Mul));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k0Local));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k1Local));
                body.Instructions.Add(Instruction.CreateLdcI4(8));
                body.Instructions.Add(Instruction.Create(OpCodes.Shl));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

                EmitXorShiftRight(body, sLocal, 15);
                EmitMulConst(body, sLocal, unchecked((int)0x85EBCA6Bu));
                EmitXorShiftRight(body, sLocal, 13);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)((uint)saltSeed >> 7))));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));
                EmitMulConst(body, sLocal, unchecked((int)0xC2B2AE35u));
                EmitXorShiftRight(body, sLocal, 16);

                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(8));
                body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            });

    private static MethodDef CreateXorDecryptBytesCore(
        ModuleDef module,
        string name,
        MethodAttributes attributes,
        MethodSig signature,
        Action<CilBody, Local> emitKeyByte)
    {
        var method = new MethodDefUser(name, signature, attributes);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var resultLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var iLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(resultLocal);
        body.Variables.Add(iLocal);

        var argExCtor = CreateArgumentExceptionCtor(module);
        var throwInvalid = Instruction.Create(OpCodes.Newobj, argExCtor);
        var validArgs = Instruction.Create(OpCodes.Ldarg_0);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, validArgs));

        body.Instructions.Add(throwInvalid);
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        body.Instructions.Add(validArgs);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        var loopStart = Instruction.Create(OpCodes.Ldloc, resultLocal);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);

        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));

        emitKeyByte(body, iLocal);

        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopStart));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    public static MethodDef CreateAesDecryptBytes(ModuleDef module, string name, MethodAttributes attributes)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte)),
            attributes);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var aesType = FrameworkReferences.Type(module, "System.Security.Cryptography", "Aes");
        var bufferType = FrameworkReferences.Type(module, "System", "Buffer");
        var disposableType = FrameworkReferences.Type(module, "System", "IDisposable");
        var transformType = FrameworkReferences.Type(module, "System.Security.Cryptography", "ICryptoTransform");
        var argExCtor = CreateArgumentExceptionCtor(module);

        var aesCreate = new MemberRefUser(module, "Create",
            MethodSig.CreateStatic(new ClassSig(aesType)), aesType);
        var setKey = new MemberRefUser(module, "set_Key",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Byte)), aesType);
        var setIv = new MemberRefUser(module, "set_IV",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Byte)), aesType);
        var createDecryptor = new MemberRefUser(module, "CreateDecryptor",
            MethodSig.CreateInstance(new ClassSig(transformType)), aesType);
        var transformFinal = new MemberRefUser(module, "TransformFinalBlock",
            MethodSig.CreateInstance(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            transformType);
        var arrayType = FrameworkReferences.Type(module, "System", "Array");
        var blockCopy = new MemberRefUser(module, "BlockCopy",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                new ClassSig(arrayType),
                module.CorLibTypes.Int32,
                new ClassSig(arrayType),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            bufferType);
        var dispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void), disposableType);

        var aesLocal = new Local(new ClassSig(aesType));
        var ivLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var cipherLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var transformLocal = new Local(new ClassSig(transformType));
        var resultLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        body.Variables.Add(aesLocal);
        body.Variables.Add(ivLocal);
        body.Variables.Add(cipherLocal);
        body.Variables.Add(transformLocal);
        body.Variables.Add(resultLocal);

        var tryStart = Instruction.Create(OpCodes.Call, aesCreate);
        var throwInvalid = Instruction.Create(OpCodes.Newobj, argExCtor);

        // Guard: if (data == null || data.Length < 16) throw new ArgumentException();
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, tryStart));

        body.Instructions.Add(throwInvalid);
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        // try { aes = Aes.Create(); aes.Key = key; ... result = transform.TransformFinalBlock(...); }
        // finally { transform?.Dispose(); aes?.Dispose(); }
        var finallyStart = Instruction.Create(OpCodes.Ldloc, transformLocal);
        var checkAes = Instruction.Create(OpCodes.Ldloc, aesLocal);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var returnResult = Instruction.Create(OpCodes.Ldloc, resultLocal);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, aesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, aesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, setKey));

        // iv = new byte[16]; Buffer.BlockCopy(data, 0, iv, 0, 16); aes.IV = iv;
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, ivLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ivLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, aesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ivLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, setIv));

        // cipher = new byte[data.Length - 16]; Buffer.BlockCopy(data, 16, cipher, 0, cipher.Length);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, cipherLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cipherLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cipherLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));

        // transform = aes.CreateDecryptor(); result = transform.TransformFinalBlock(cipher, 0, cipher.Length);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, aesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, createDecryptor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, transformLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, transformLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cipherLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cipherLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, transformFinal));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, returnResult));

        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, checkAes));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, transformLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));

        body.Instructions.Add(checkAes);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, aesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        body.Instructions.Add(endFinally);

        body.Instructions.Add(returnResult);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = returnResult
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    /// <summary>
    /// Builds a string from raw UTF-16 code units. <c>Encoding.Unicode.GetString</c> replaces a lone surrogate.
    /// </summary>
    public static MethodDef CreateUtf16ToString(ModuleDef module)
    {
        var method = new MethodDefUser(
            "Utf16",
            MethodSig.CreateStatic(module.CorLibTypes.String, new SZArraySig(module.CorLibTypes.Byte)),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var bytes = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var chars = new Local(new SZArraySig(module.CorLibTypes.Char));
        var index = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(bytes);
        body.Variables.Add(chars);
        body.Variables.Add(index);

        var ctor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Char)),
            module.CorLibTypes.String.TypeDefOrRef);
        var loop = Instruction.Create(OpCodes.Ldloc, chars);
        var check = Instruction.Create(OpCodes.Ldloc, index);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bytes));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytes));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Div));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Char.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, chars));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, index));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, check));

        body.Instructions.Add(loop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, index));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytes));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, index));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytes));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, index));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U2));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, index));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, index));

        body.Instructions.Add(check);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chars));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chars));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    public static MethodDef CreateStringDecrypt(
        ModuleDef module,
        FieldDef keyField,
        FieldDef stringsField,
        FieldDef? cacheField,
        FieldDef indexXorField,
        MethodDef bytesDecrypt,
        MethodDef utf16ToString,
        string name = "Decrypt",
        int indexOffset = 0,
        bool cacheStrings = true,
        bool useSiteSalt = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (cacheStrings)
            ArgumentNullException.ThrowIfNull(cacheField);

        var sig = useSiteSalt
            ? MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.Int32, module.CorLibTypes.Int32)
            : MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.Int32);

        var method = new MethodDefUser(
            name,
            sig,
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var indexLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(indexLocal);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, indexXorField));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        if (useSiteSalt)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        }
        if (indexOffset != 0)
        {
            body.Instructions.Add(Instruction.CreateLdcI4(indexOffset));
            body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, indexLocal));

        if (!cacheStrings)
        {
            // No plaintext cache array: decrypt fresh on each call.
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, stringsField));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, utf16ToString));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));

            body.KeepOldMaxStack = true;
            body.MaxStack = 8;
            body.UpdateInstructionOffsets();
            return method;
        }

        var resultLocal = new Local(module.CorLibTypes.String);
        var cacheLocal = new Local(new SZArraySig(module.CorLibTypes.String));
        body.Variables.Add(resultLocal);
        body.Variables.Add(cacheLocal);

        var decryptLabel = Instruction.Create(OpCodes.Ldsfld, stringsField);
        var afterCacheWrite = Instruction.Create(OpCodes.Ldloc, resultLocal);

        // var cache = _c; if (cache != null) { result = cache[index]; if (result != null) return result; }
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, cacheField!));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, cacheLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cacheLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, decryptLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cacheLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterCacheWrite));

        // result = Utf16(DecryptBytes(_s[index], _k))
        body.Instructions.Add(decryptLabel); // ldsfld _s
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, utf16ToString));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

        // if (cache != null) cache[index] = result;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cacheLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterCacheWrite));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, cacheLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));

        body.Instructions.Add(afterCacheWrite); // ldloc resultLocal
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    /// <summary>
    /// Emits IL that stores <paramref name="key"/> into <paramref name="keyField"/> using
    /// per-build CSPRNG parameters (<c>mask</c>, <c>addend</c>, <c>stride</c>) and a
    /// Fisher-Yates shuffled write order so raw key bytes never follow a fixed pattern.
    /// </summary>
    public static void EmitEncodedKey(CilBody body, ModuleDef module, FieldDef keyField, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        EmitEncodedKeyCore(body, module, key);
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, keyField));
    }

    public static void EmitEncodedKeyToLocal(CilBody body, ModuleDef module, Local destination, ReadOnlySpan<byte> key)
    {
        EmitEncodedKeyCore(body, module, key);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, destination));
    }

    private static void EmitEncodedKeyCore(CilBody body, ModuleDef module, ReadOnlySpan<byte> key)
    {
        var paramsBytes = RandomNumberGenerator.GetBytes(3);
        var mask = paramsBytes[0];
        var addend = paramsBytes[1];
        var stride = (byte)(paramsBytes[2] | 1);

        var order = new int[key.Length];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        for (var i = order.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        body.Instructions.Add(Instruction.CreateLdcI4(key.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));

        foreach (var idx in order)
        {
            var offset = (byte)unchecked(idx * stride + addend);
            var encoded = (byte)(unchecked((byte)(key[idx] + offset)) ^ mask);
            body.Instructions.Add(Instruction.Create(OpCodes.Dup));
            body.Instructions.Add(Instruction.CreateLdcI4(idx));
            body.Instructions.Add(Instruction.CreateLdcI4(encoded));
            body.Instructions.Add(Instruction.CreateLdcI4(mask));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            body.Instructions.Add(Instruction.CreateLdcI4(offset));
            body.Instructions.Add(Instruction.Create(OpCodes.Sub));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
        }
    }

    internal static byte[] MaskKey(byte[] key, byte[]? bridgeSecret)
    {
        if (bridgeSecret is not { Length: > 0 })
            return key;

        var masked = new byte[key.Length];
        for (var i = 0; i < key.Length; i++)
            masked[i] = (byte)(key[i] ^ bridgeSecret[i % bridgeSecret.Length]);
        return masked;
    }

    internal static (Instruction LoadKey, Instruction CallUnmask)? ExtractTrailingUnmask(
        CilBody body,
        int prefixCount,
        FieldDef keyField)
    {
        var ins = body.Instructions;
        if (ins.Count < prefixCount + 3)
            return null;

        var loadKey = ins[^3];
        var callUnmask = ins[^2];
        var ret = ins[^1];
        if (loadKey.OpCode != OpCodes.Ldsfld ||
            !ReferenceEquals(loadKey.Operand, keyField) ||
            callUnmask.OpCode != OpCodes.Call ||
            callUnmask.Operand is not IMethod ||
            ret.OpCode != OpCodes.Ret)
        {
            return null;
        }

        return (loadKey, callUnmask);
    }

    internal static void AppendUnmaskBeforeRet(CilBody body, Instruction loadKey, Instruction callUnmask)
    {
        var ins = body.Instructions;
        if (ins.Count == 0 || ins[^1].OpCode != OpCodes.Ret)
            return;

        var retIndex = ins.Count - 1;
        ins.Insert(retIndex, loadKey);
        ins.Insert(retIndex + 1, callUnmask);
        if (body.MaxStack < 8)
            body.MaxStack = 8;
        body.UpdateInstructionOffsets();
    }

    /// <summary>
    /// Emits IL that builds a <c>byte[][]</c> from <paramref name="blobs"/> and stores it in
    /// <paramref name="field"/>. The bytes live in one RVA field with XOR-masked count and entry
    /// length framing decoded at runtime.
    /// </summary>
    public static void EmitByteArrayArray(CilBody body, ModuleDef module, FieldDef field, IReadOnlyList<byte[]> blobs)
    {
        var byteArrayArray = new SZArraySig(module.CorLibTypes.Byte).ToTypeDefOrRef();
        if (blobs.Count == 0)
        {
            body.Instructions.Add(Instruction.CreateLdcI4(0));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, byteArrayArray));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, field));
            return;
        }

        var frameMask = GenerateFrameMask();
        var packed = PackBlobs(blobs, frameMask);
        var rvaField = CreateRvaField(module, field, packed);
        body.InitLocals = true;

        var packedLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var arraysLocal = new Local(new SZArraySig(new SZArraySig(module.CorLibTypes.Byte)));
        var countLocal = new Local(module.CorLibTypes.Int32);
        var indexLocal = new Local(module.CorLibTypes.Int32);
        var offsetLocal = new Local(module.CorLibTypes.Int32);
        var lengthLocal = new Local(module.CorLibTypes.Int32);
        var itemLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        body.Variables.Add(packedLocal);
        body.Variables.Add(arraysLocal);
        body.Variables.Add(countLocal);
        body.Variables.Add(indexLocal);
        body.Variables.Add(offsetLocal);
        body.Variables.Add(lengthLocal);
        body.Variables.Add(itemLocal);

        var runtimeHelpers = FrameworkReferences.Type(module, "System.Runtime.CompilerServices", "RuntimeHelpers");
        var initArray = new MemberRefUser(
            module,
            "InitializeArray",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                new ClassSig(FrameworkReferences.Type(module, "System", "Array")),
                new ValueTypeSig(FrameworkReferences.Type(module, "System", "RuntimeFieldHandle"))),
            runtimeHelpers);
        var blockCopy = new MemberRefUser(
            module,
            "BlockCopy",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                new ClassSig(FrameworkReferences.Type(module, "System", "Array")),
                module.CorLibTypes.Int32,
                new ClassSig(FrameworkReferences.Type(module, "System", "Array")),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            FrameworkReferences.Type(module, "System", "Buffer"));

        body.Instructions.Add(Instruction.CreateLdcI4(packed.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, rvaField));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, initArray));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, packedLocal));

        // Decode masked entry count from bytes [0..4).
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));
        EmitLittleEndianInt32(body, packedLocal, offsetLocal);
        body.Instructions.Add(Instruction.CreateLdcI4(frameMask));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, countLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, countLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, byteArrayArray));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, arraysLocal));

        body.Instructions.Add(Instruction.CreateLdcI4(4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, indexLocal));

        var loop = EmitLittleEndianInt32(body, packedLocal, offsetLocal);
        body.Instructions.Add(Instruction.CreateLdcI4(frameMask));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0x45D9F3B));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, lengthLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(4));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lengthLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, itemLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, packedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, itemLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lengthLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lengthLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arraysLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, itemLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, indexLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, countLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loop));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arraysLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, field));
    }

    internal static int GenerateFrameMask()
    {
        int mask;
        do
        {
            mask = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        }
        while (mask == 0);
        return mask;
    }

    internal static byte[] PackBlobs(IReadOnlyList<byte[]> blobs, int frameMask)
    {
        var size = 4;
        foreach (var blob in blobs)
            size = checked(size + 4 + blob.Length);

        var packed = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(0, 4), blobs.Count ^ frameMask);
        var offset = 4;
        for (var i = 0; i < blobs.Count; i++)
        {
            var blob = blobs[i];
            var maskedLength = blob.Length ^ unchecked(frameMask + i * 0x45D9F3B);
            BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(offset, 4), maskedLength);
            offset += 4;
            blob.CopyTo(packed.AsSpan(offset));
            offset += blob.Length;
        }

        return packed;
    }

    /// <summary>
    /// Removes previously emitted RVA blob fields, nested <c>&lt;Blob&gt;</c> types, and <c>.cctor</c>
    /// tail instructions/locals past <paramref name="cctorPrefixCount"/> before re-emitting storage.
    /// </summary>
    public static void ResetRvaStorage(
        TypeDef decryptorType,
        CilBody cctorBody,
        int cctorPrefixCount,
        int cctorPrefixLocalCount = 0)
    {
        while (cctorBody.Instructions.Count > cctorPrefixCount)
            cctorBody.Instructions.RemoveAt(cctorBody.Instructions.Count - 1);

        while (cctorBody.Variables.Count > cctorPrefixLocalCount)
            cctorBody.Variables.RemoveAt(cctorBody.Variables.Count - 1);

        for (var i = decryptorType.Fields.Count - 1; i >= 0; i--)
        {
            if (decryptorType.Fields[i].HasFieldRVA)
                decryptorType.Fields.RemoveAt(i);
        }

        for (var i = decryptorType.NestedTypes.Count - 1; i >= 0; i--)
        {
            if (decryptorType.NestedTypes[i].Name.String.StartsWith("<Blob>", StringComparison.Ordinal))
                decryptorType.NestedTypes.RemoveAt(i);
        }
    }

    private static FieldDef CreateRvaField(ModuleDef module, FieldDef destination, byte[] packed)
    {
        if (destination.DeclaringType is not TypeDef owner)
            throw new InvalidOperationException("Encrypted blob field has no declaring type.");

        var blobType = new TypeDefUser(
            owner.Namespace,
            "<Blob>" + owner.NestedTypes.Count,
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)packed.Length)
        };
        owner.NestedTypes.Add(blobType);

        var rvaField = new FieldDefUser(
            "_rva" + owner.Fields.Count,
            new FieldSig(new ValueTypeSig(blobType)),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = packed
        };
        owner.Fields.Add(rvaField);
        return rvaField;
    }

    private static MemberRefUser CreateArgumentExceptionCtor(ModuleDef module)
    {
        var argExType = FrameworkReferences.Type(module, "System", "ArgumentException");
        return new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            argExType);
    }

    private static void EmitArg0LittleEndianInt32(CilBody body, int baseOffset)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.CreateLdcI4(baseOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        for (var shift = 8; shift <= 24; shift += 8)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.CreateLdcI4(baseOffset + (shift / 8)));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
            body.Instructions.Add(Instruction.CreateLdcI4(shift));
            body.Instructions.Add(Instruction.Create(OpCodes.Shl));
            body.Instructions.Add(Instruction.Create(OpCodes.Or));
        }
    }

    private static void EmitXorShiftRight(CilBody body, Local stateLocal, int shift)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(shift));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stateLocal));
    }

    private static void EmitMulConst(CilBody body, Local stateLocal, int factor)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stateLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(factor));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stateLocal));
    }

    /// <summary>
    /// Pushes a little-endian int32 read from <paramref name="packed"/> at <paramref name="offset"/>
    /// and returns the first emitted instruction so loop branches can target it directly.
    /// </summary>
    private static Instruction EmitLittleEndianInt32(CilBody body, Local packed, Local offset)
    {
        var first = Instruction.Create(OpCodes.Ldloc, packed);
        body.Instructions.Add(first);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offset));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        for (var shift = 8; shift <= 24; shift += 8)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, packed));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offset));
            body.Instructions.Add(Instruction.CreateLdcI4(shift / 8));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
            body.Instructions.Add(Instruction.CreateLdcI4(shift));
            body.Instructions.Add(Instruction.Create(OpCodes.Shl));
            body.Instructions.Add(Instruction.Create(OpCodes.Or));
        }

        return first;
    }
}
