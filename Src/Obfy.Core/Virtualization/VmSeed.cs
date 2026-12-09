using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Virtualization;

/// <summary>
/// Per-build VM opcode permutation and XOR key derived from the incremental-cache seed.
/// </summary>
public static class VmSeed
{
    private const int OpCount = 78;
    private static readonly byte[] OpMapLabel = Encoding.UTF8.GetBytes("opmap");
    private static readonly byte[] XorLabel = Encoding.UTF8.GetBytes("xor");
    private static readonly byte[] MasksLabel = Encoding.UTF8.GetBytes("masks");

    public static byte[] Compute(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.IsNullOrEmpty(context.InputPath))
            return Convert.FromHexString(IncrementalCache.ComputeKey(context.InputPath, context.Settings));

        var module = context.RequireModule();
        using var ms = new MemoryStream();
        module.Write(ms);
        var input = ms.ToArray();
        var json = JsonSerializer.Serialize(context.Settings, IncrementalCache.JsonOptions);
        var version = typeof(IncrementalCache).Assembly.GetName().Version?.ToString() ?? "0";
        var stamp = Encoding.UTF8.GetBytes("obfy-cache|" + version + "|");
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var payload = new byte[stamp.Length + input.Length + jsonBytes.Length];
        Buffer.BlockCopy(stamp, 0, payload, 0, stamp.Length);
        Buffer.BlockCopy(input, 0, payload, stamp.Length, input.Length);
        Buffer.BlockCopy(jsonBytes, 0, payload, stamp.Length + input.Length, jsonBytes.Length);
        return SHA256.HashData(payload);
    }

    public static byte[] CreateOpMap(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var shuffled = new byte[OpCount];
        for (var i = 0; i < OpCount; i++)
            shuffled[i] = (byte)(i + 1);

        using var hmac = new HMACSHA256(seed);
        var stream = new HmacByteStream(hmac, OpMapLabel);
        for (var i = OpCount - 1; i >= 1; i--)
        {
            var j = stream.NextByte() % (i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        var map = new byte[256];
        Array.Fill(map, (byte)0xFF);
        for (var i = 0; i < OpCount; i++)
            map[shuffled[i]] = (byte)(i + 1);
        return map;
    }

    public static byte[] CreateXorKey(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var hash = HMACSHA256.HashData(seed, XorLabel);
        var key = new byte[8];
        Buffer.BlockCopy(hash, 0, key, 0, 8);
        return key;
    }

    public static (byte OpMapMask, byte XorKeyMask, int IdMask) CreateMasks(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var hash = HMACSHA256.HashData(seed, MasksLabel);
        var opMapMask = hash[0] == 0 ? (byte)0x5A : hash[0];
        var xorKeyMask = hash[1] == 0 ? (byte)0xA5 : hash[1];
        var idMask = BinaryPrimitives.ReadInt32LittleEndian(hash.AsSpan(2, 4));
        if ((uint)idMask < 256u)
            idMask ^= unchecked((int)0x5A3C9600);
        return (opMapMask, xorKeyMask, idMask);
    }

    /// <summary>
    /// IP-dependent rolling keystream byte matching <c>Obfy.Runtime.Vm.KeyByte</c>.
    /// </summary>
    internal static byte KeyByte(byte[] xorKey, int ip, int methodStart)
    {
        ArgumentNullException.ThrowIfNull(xorKey);
        if (xorKey.Length != 8)
            throw new ArgumentException("xorKey must be 8 bytes.", nameof(xorKey));

        unchecked
        {
            uint h = ((uint)ip * 0x9E3779B9u)
                   ^ ((uint)methodStart * 0x85EBCA6Bu)
                   ^ (uint)(xorKey[ip & 7]
                          | (xorKey[(ip + 3) & 7] << 8)
                          | (xorKey[(ip + 5) & 7] << 16)
                          | (xorKey[(ip + 7) & 7] << 24));
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            return (byte)(xorKey[ip & 7] ^ (h & 0xFFu));
        }
    }

    public static void Apply(byte[] blob, byte[] opMap, byte[] xorKey)
    {
        ArgumentNullException.ThrowIfNull(blob);
        var starts = blob.Length == 0 ? Array.Empty<int>() : [0];
        Apply(blob, starts, opMap, xorKey);
    }

    public static void Apply(byte[] blob, int[] starts, byte[] opMap, byte[] xorKey)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(starts);
        ArgumentNullException.ThrowIfNull(opMap);
        ArgumentNullException.ThrowIfNull(xorKey);
        if (opMap.Length != 256)
            throw new ArgumentException("opMap must be 256 bytes.", nameof(opMap));
        if (xorKey.Length != 8)
            throw new ArgumentException("xorKey must be 8 bytes.", nameof(xorKey));
        if (blob.Length > 0 && starts.Length == 0)
            throw new ArgumentException("starts cannot be empty when blob is non-empty.", nameof(starts));

        for (var m = 0; m < starts.Length; m++)
        {
            if (starts[m] < 0 || starts[m] > blob.Length)
                throw new ArgumentException("starts are out of range.", nameof(starts));
            if (m == 0 && starts[0] != 0)
                throw new ArgumentException("starts[0] must be 0.", nameof(starts));
            if (m > 0 && starts[m] <= starts[m - 1])
                throw new ArgumentException("starts must be strictly increasing.", nameof(starts));
        }

        if (blob.Length == 0)
            return;

        var inverse = new byte[256];
        Array.Fill(inverse, (byte)0xFF);
        for (var encoded = 0; encoded < 256; encoded++)
        {
            var internalOp = opMap[encoded];
            if (internalOp != 0xFF)
                inverse[internalOp] = (byte)encoded;
        }

        for (var m = 0; m < starts.Length; m++)
        {
            var start = starts[m];
            var end = m + 1 < starts.Length ? starts[m + 1] : blob.Length;
            for (var i = start; i < end;)
            {
                var size = VmIsa.EncodedSize(blob, i);
                if (i + size > end)
                    throw new ArgumentException("Instruction crosses method boundary.", nameof(blob));
                blob[i] = inverse[blob[i]];
                i += size;
            }

            for (var ip = start; ip < end; ip++)
                blob[ip] ^= KeyByte(xorKey, ip, start);
        }
    }

    private sealed class HmacByteStream
    {
        private readonly HMACSHA256 _hmac;
        private readonly byte[] _label;
        private byte[] _block = Array.Empty<byte>();
        private int _index;
        private uint _counter;

        public HmacByteStream(HMACSHA256 hmac, byte[] label)
        {
            _hmac = hmac;
            _label = label;
        }

        public byte NextByte()
        {
            if (_index >= _block.Length)
            {
                var msg = new byte[_label.Length + 4];
                Buffer.BlockCopy(_label, 0, msg, 0, _label.Length);
                BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(_label.Length), _counter);
                _block = _hmac.ComputeHash(msg);
                _index = 0;
                _counter++;
            }

            return _block[_index++];
        }
    }
}
