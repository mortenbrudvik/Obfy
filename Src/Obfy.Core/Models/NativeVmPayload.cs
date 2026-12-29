using System.Buffers.Binary;

namespace Obfy.Core.Models;

/// <summary>
/// Serialized native-hosted VM bytecode and metadata payload (<c>ONV1</c>) transferred from
/// <see cref="Obfuscators.Assembly.VirtualizationObfuscator"/> into <see cref="Utilities.NativePacker"/>
/// when <see cref="VirtualizationSettings.NativeVm"/> is enabled.
/// </summary>
internal sealed class NativeVmPayload
{
    public const uint Magic = 0x31564E4Fu; // "ONV1" LE
    public const uint Version = 1u;
    public const int HeaderSize = 36;

    public required byte[] Code { get; init; }
    public required int[] Starts { get; init; }
    public required byte[] OpMap { get; init; }
    public required byte[] XorKey { get; init; }
    public required byte OpMapMask { get; init; }
    public required byte XorKeyMask { get; init; }
    public required int IdMask { get; init; }
    public required byte[] LocalCounts { get; init; }
    public required byte[] MaxStacks { get; init; }
    public required byte[] ReturnKinds { get; init; }
    public required int[] ArgumentCounts { get; init; }
    public required ushort[] MethodSigInfo { get; init; }
    public required int[] EhStarts { get; init; }
    public required int[] EhTable { get; init; }
    public uint HostFlags { get; init; }

    /// <summary>
    /// Encodes the <c>ONV1</c> binary record matching <c>obfy_vm_parse_and_load</c> in
    /// <c>Src/Obfy.NativeHost/vm_core.c</c>.
    /// </summary>
    public byte[] Serialize()
    {
        var methodCount = Starts.Length;
        var ehClauseCount = EhTable.Length / 3;
        var methodTableCount = MethodSigInfo.Length;

        var totalSize = checked(
            HeaderSize +
            256 + 8 + 4 +
            methodCount * (4 + 1 + 1 + 1 + 4) +
            methodTableCount * 2 +
            (ehClauseCount > 0 ? (methodCount + 1) * 4 + ehClauseCount * 12 : 0) +
            Code.Length);

        var buf = new byte[totalSize];
        var span = buf.AsSpan();
        var pos = 0;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), Magic); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), Version); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), (uint)totalSize); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), (uint)methodCount); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), (uint)Code.Length); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), (uint)ehClauseCount); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), (uint)methodTableCount); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), unchecked((uint)IdMask)); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), HostFlags); pos += 4;

        for (var i = 0; i < 256; i++)
            buf[pos + i] = (byte)(OpMap[i] ^ (byte)(OpMapMask ^ (byte)(i * 31)));
        pos += 256;

        for (var i = 0; i < 8; i++)
            buf[pos + i] = (byte)(XorKey[i] ^ (byte)(XorKeyMask ^ (byte)(i * 17)));
        pos += 8;

        buf[pos + 0] = OpMapMask;
        buf[pos + 1] = XorKeyMask;
        buf[pos + 2] = 0;
        buf[pos + 3] = 0;
        pos += 4;

        for (var i = 0; i < methodCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), Starts[i]);
            pos += 4;
        }

        Buffer.BlockCopy(LocalCounts, 0, buf, pos, methodCount); pos += methodCount;
        Buffer.BlockCopy(MaxStacks, 0, buf, pos, methodCount); pos += methodCount;
        Buffer.BlockCopy(ReturnKinds, 0, buf, pos, methodCount); pos += methodCount;

        for (var i = 0; i < methodCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), ArgumentCounts[i]);
            pos += 4;
        }

        for (var i = 0; i < methodTableCount; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(pos, 2), MethodSigInfo[i]);
            pos += 2;
        }

        if (ehClauseCount > 0)
        {
            for (var i = 0; i <= methodCount; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), EhStarts[i]);
                pos += 4;
            }

            for (var i = 0; i < EhTable.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), EhTable[i]);
                pos += 4;
            }
        }

        Buffer.BlockCopy(Code, 0, buf, pos, Code.Length);
        return buf;
    }
}
