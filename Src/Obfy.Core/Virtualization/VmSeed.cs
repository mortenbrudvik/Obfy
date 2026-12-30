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
    internal const int OpCount = 125;
    internal const int BogusSwitchSlotCount = 12;

    /// <summary>
    /// Hot canonical opcodes that receive cloned and diversified handler switch arms (AUD-016).
    /// </summary>
    internal static readonly VmOp[] CloneableOps =
    [
        VmOp.LdcI4,
        VmOp.Ldarg,
        VmOp.Starg,
        VmOp.Ldloc,
        VmOp.Stloc,
        VmOp.Dup,
        VmOp.Pop,
        VmOp.Add,
        VmOp.Sub,
        VmOp.Mul,
        VmOp.And,
        VmOp.Or,
        VmOp.Xor,
        VmOp.Not,
        VmOp.Neg,
        VmOp.Shl,
        VmOp.Shr,
        VmOp.Ceq,
        VmOp.Clt,
        VmOp.Cgt
    ];

    internal static int CloneSlotCount => CloneableOps.Length;
    internal static int TotalSwitchSlotCount => OpCount + BogusSwitchSlotCount + CloneSlotCount;

    private const uint ConstantPoolDomain = 0x434F4E53u;
    private const uint StringPoolDomain = 0x53545250u;
    private static readonly byte[] OpMapLabel = Encoding.UTF8.GetBytes("opmap");
    private static readonly byte[] OpMapCloneLabel = Encoding.UTF8.GetBytes("opmap-clone");
    private static readonly byte[] PolySwitchLabel = Encoding.UTF8.GetBytes("poly-switch");
    private static readonly byte[] XorLabel = Encoding.UTF8.GetBytes("xor");
    private static readonly byte[] MasksLabel = Encoding.UTF8.GetBytes("masks");
    private static readonly byte[] StaticMetaLabel = Encoding.UTF8.GetBytes("static-meta");
    private static readonly byte[] PoolLabel = Encoding.UTF8.GetBytes("pool");
    private static readonly byte[] PoolMaskLabel = Encoding.UTF8.GetBytes("poolmask");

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

    /// <summary>
    /// Derives an independent 32-byte VM seed for partition <paramref name="instanceIndex"/>
    /// in multi-VM mode (<see cref="Models.VirtualizationSettings.VmInstances"/> &gt; 1).
    /// Each instance receives an independent opcode permutation, handler switch layout,
    /// cloned-opcode mapping, rolling XOR key, masks, and encrypted pool key.
    /// </summary>
    public static byte[] DeriveInstanceSeed(byte[] baseSeed, int instanceIndex)
    {
        ArgumentNullException.ThrowIfNull(baseSeed);
        if (instanceIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(instanceIndex));

        return HMACSHA256.HashData(baseSeed, Encoding.UTF8.GetBytes($"vm-instance-{instanceIndex}"));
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

    /// <summary>
    /// Builds a per-build polymorphic jump-table permutation of <see cref="TotalSwitchSlotCount"/>
    /// switch slots derived from <c>HMACSHA256(seed, "poly-switch")</c>. Indices <c>0..OpCount-1</c>
    /// hold the randomized switch slot for each canonical <see cref="VmOp"/> (<c>(byte)op - 1</c>);
    /// indices <c>OpCount..OpCount+BogusSwitchSlotCount-1</c> hold the randomized slots for decoy
    /// trap blocks; remaining indices hold cloned/diversified handler slots for <see cref="CloneableOps"/>.
    /// </summary>
    public static int[] CreateHandlerPermutation(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var totalSlots = TotalSwitchSlotCount;
        var perm = new int[totalSlots];
        for (var i = 0; i < totalSlots; i++)
            perm[i] = i;

        using var hmac = new HMACSHA256(seed);
        var stream = new HmacByteStream(hmac, PolySwitchLabel);
        for (var i = totalSlots - 1; i >= 1; i--)
        {
            var j = stream.NextByte() % (i + 1);
            (perm[i], perm[j]) = (perm[j], perm[i]);
        }

        return perm;
    }

    /// <summary>
    /// Allocates a distinct secondary encoded wire byte from unused <paramref name="opMap"/> slots
    /// for each canonical opcode in <see cref="CloneableOps"/>. Returns a 256-byte lookup table
    /// indexed by canonical opcode value (<c>0</c> when not cloned).
    /// </summary>
    internal static byte[] CreateCloneEncodedBytes(byte[] seed, byte[] opMap)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(opMap);
        if (opMap.Length != 256)
            throw new ArgumentException("opMap must be 256 bytes.", nameof(opMap));

        var free = new List<byte>(256 - OpCount);
        for (var b = 1; b < 255; b++)
        {
            if (opMap[b] == 0xFF)
                free.Add((byte)b);
        }

        using var hmac = new HMACSHA256(seed);
        var stream = new HmacByteStream(hmac, OpMapCloneLabel);
        for (var i = free.Count - 1; i >= 1; i--)
        {
            var j = stream.NextByte() % (i + 1);
            (free[i], free[j]) = (free[j], free[i]);
        }

        var cloneByCanonical = new byte[256];
        for (var c = 0; c < CloneableOps.Length; c++)
            cloneByCanonical[(byte)CloneableOps[c]] = free[c];
        return cloneByCanonical;
    }

    internal static (byte ByteMask, int IntMask) CreateStaticMetaMasks(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var hash = HMACSHA256.HashData(seed, StaticMetaLabel);
        var byteMask = hash[0] == 0 ? (byte)0x6D : hash[0];
        var intMask = BinaryPrimitives.ReadInt32LittleEndian(hash.AsSpan(4, 4));
        if (intMask == 0)
            intMask = unchecked((int)0x4B7A39E5);
        return (byteMask, intMask);
    }

    internal static byte[] MaskStaticMetaBytes(byte[] src, byte mask, int salt)
    {
        if (src.Length == 0 || mask == 0)
            return src;

        var dst = new byte[src.Length];
        var saltByte = unchecked((byte)(salt * 53));
        for (var i = 0; i < src.Length; i++)
            dst[i] = (byte)(src[i] ^ unchecked((byte)(mask ^ saltByte ^ (i * 37))));
        return dst;
    }

    internal static int[] MaskStaticMetaInts(int[] src, int mask, int salt)
    {
        if (src.Length == 0 || mask == 0)
            return src;

        var dst = new int[src.Length];
        var saltMix = unchecked(salt * 0x517CC1B7);
        for (var i = 0; i < src.Length; i++)
            dst[i] = src[i] ^ (mask ^ unchecked((int)((uint)(i + 1) * 0x9E3779B9u)) ^ saltMix);
        return dst;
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
    /// Derives a separate 32-byte pool encryption key via HMAC-SHA256(seed, "pool").
    /// </summary>
    public static byte[] CreatePoolKey(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        return HMACSHA256.HashData(seed, PoolLabel);
    }

    public static byte CreatePoolKeyMask(byte[] seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var hash = HMACSHA256.HashData(seed, PoolMaskLabel);
        return hash[0] == 0 ? (byte)0x3C : hash[0];
    }

    /// <summary>
    /// Per-entry 64-bit ARX mask matching <c>Obfy.Runtime.Vm.PoolMask64</c>.
    /// </summary>
    internal static long PoolMask64(byte[] poolKey, int entryIndex)
    {
        ArgumentNullException.ThrowIfNull(poolKey);
        if (poolKey.Length != 32)
            throw new ArgumentException("poolKey must be 32 bytes.", nameof(poolKey));

        unchecked
        {
            return (long)Arx64(poolKey, ConstantPoolDomain, entryIndex, (uint)entryIndex * 0x85EBCA6Bu, 0u);
        }
    }

    public static byte[] EncryptStringPool(IReadOnlyList<byte[]> entries, byte[] poolKey)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(poolKey);
        if (poolKey.Length != 32)
            throw new ArgumentException("poolKey must be 32 bytes.", nameof(poolKey));
        if (entries.Count == 0)
            return Array.Empty<byte>();

        var headerBytes = checked(4 + entries.Count * 4);
        var totalBytes = headerBytes;
        for (var i = 0; i < entries.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(entries[i]);
            totalBytes = checked(totalBytes + 8 + entries[i].Length);
        }

        var blob = new byte[totalBytes];
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(0, 4), entries.Count);
        var cursor = headerBytes;
        for (var i = 0; i < entries.Count; i++)
        {
            var utf8 = entries[i];
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(4 + i * 4, 4), cursor);

            var salt = unchecked((uint)PoolMask64(poolKey, i ^ unchecked((int)0x517CC1B7)));
            var maskedLen = utf8.Length ^ unchecked((int)(PoolMask64(poolKey, i) ^ salt));
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(cursor, 4), salt);
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(cursor + 4, 4), maskedLen);

            var dataPos = cursor + 8;
            for (var j = 0; j < utf8.Length; j += 8)
            {
                var block = Arx64(poolKey, StringPoolDomain, i, salt, (uint)(j >> 3));
                var limit = Math.Min(8, utf8.Length - j);
                for (var k = 0; k < limit; k++)
                    blob[dataPos + j + k] = (byte)(utf8[j + k] ^ (byte)(block >> (k * 8)));
            }

            cursor = dataPos + utf8.Length;
        }

        return blob;
    }

    public static byte[] EncryptConstantPool(IReadOnlyList<long> entries, byte[] poolKey)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(poolKey);
        if (poolKey.Length != 32)
            throw new ArgumentException("poolKey must be 32 bytes.", nameof(poolKey));
        if (entries.Count == 0)
            return Array.Empty<byte>();

        var blob = new byte[checked(entries.Count * 8)];
        for (var i = 0; i < entries.Count; i++)
        {
            var masked = entries[i] ^ PoolMask64(poolKey, i);
            BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(i * 8, 8), masked);
        }

        return blob;
    }

    private static ulong Arx64(byte[] poolKey, uint domain, int entryIndex, uint salt, uint blockIndex)
    {
        unchecked
        {
            var a = ReadU32(poolKey, 0) ^ ReadU32(poolKey, 16) ^ domain;
            var b = ReadU32(poolKey, 4) ^ ReadU32(poolKey, 20) ^ (uint)entryIndex;
            var c = ReadU32(poolKey, 8) ^ ReadU32(poolKey, 24) ^ salt;
            var d = ReadU32(poolKey, 12) ^ ReadU32(poolKey, 28) ^ blockIndex;

            for (var r = 0; r < 8; r++)
            {
                a += b; d ^= a; d = (d << 16) | (d >> 16);
                c += d; b ^= c; b = (b << 12) | (b >> 20);
                a += b; d ^= a; d = (d << 8) | (d >> 24);
                c += d; b ^= c; b = (b << 7) | (b >> 25);
                a ^= ReadU32(poolKey, (r & 7) * 4);
                c += ReadU32(poolKey, ((r + 3) & 7) * 4) + 0x9E3779B9u;
            }

            var lo = a ^ c;
            var hi = b ^ d;
            return (ulong)lo | ((ulong)hi << 32);
        }
    }

    private static uint ReadU32(byte[] key, int offset) =>
        (uint)(key[offset] | (key[offset + 1] << 8) | (key[offset + 2] << 16) | (key[offset + 3] << 24));

    /// <summary>
    /// Deterministic basic-block rolling cipher seed matching <c>Obfy.Runtime.Vm.InitRoll</c>.
    /// </summary>
    internal static uint InitRoll(byte[] xorKey, int methodStart, int relIp)
    {
        unchecked
        {
            uint k0 = (uint)(xorKey[0] | (xorKey[1] << 8) | (xorKey[2] << 16) | (xorKey[3] << 24));
            uint k1 = (uint)(xorKey[4] | (xorKey[5] << 8) | (xorKey[6] << 16) | (xorKey[7] << 24));
            uint s = k0 ^ ((uint)methodStart * 0x85EBCA6Bu) ^ ((uint)relIp * 0x9E3779B9u) ^ 0xA5A5F00Du;
            s ^= s >> 16;
            s *= 0x7FEB352Du;
            s ^= k1;
            s ^= s >> 15;
            return s;
        }
    }

    /// <summary>
    /// Advances the rolling cipher state using the decrypted wire opcode byte and relative instruction IP,
    /// matching <c>Obfy.Runtime.Vm.MixRoll</c>.
    /// </summary>
    internal static uint MixRoll(uint roll, byte wireOp, int relIp)
    {
        unchecked
        {
            uint s = roll ^ ((uint)wireOp * 0x9E3779B9u) ^ ((uint)relIp * 0x85EBCA6Bu) ^ 0x517CC1B7u;
            s = (s << 13) | (s >> 19);
            s *= 0x7FEB352Du;
            s ^= s >> 16;
            return s;
        }
    }

    /// <summary>
    /// IP- and instruction-chain-dependent rolling keystream byte matching <c>Obfy.Runtime.Vm.KeyByte</c>.
    /// </summary>
    internal static byte KeyByte(byte[] xorKey, int ip, int methodStart) =>
        KeyByte(xorKey, ip, methodStart, InitRoll(xorKey, methodStart, 0));

    internal static byte KeyByte(byte[] xorKey, int ip, int methodStart, uint roll)
    {
        ArgumentNullException.ThrowIfNull(xorKey);
        if (xorKey.Length != 8)
            throw new ArgumentException("xorKey must be 8 bytes.", nameof(xorKey));

        unchecked
        {
            uint h = ((uint)ip * 0x9E3779B9u)
                   ^ ((uint)methodStart * 0x85EBCA6Bu)
                   ^ roll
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

    public static void Apply(
        byte[] blob,
        int[] starts,
        byte[] opMap,
        byte[] xorKey,
        byte[]? cloneEncodedByCanonical = null,
        byte[]? seed = null,
        int[]? ehStarts = null,
        int[]? ehTable = null)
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

        var cloneSelectorSeed = seed is { Length: >= 4 }
            ? BinaryPrimitives.ReadUInt32LittleEndian(seed.AsSpan(0, 4))
            : 0u;

        for (var m = 0; m < starts.Length; m++)
        {
            var start = starts[m];
            var end = m + 1 < starts.Length ? starts[m + 1] : blob.Length;

            // Collect basic-block entry relative offsets (branch/switch/leave targets and EH entries)
            // so the rolling keystream resets deterministically at every control-flow entry point.
            var leaders = CollectMethodBlockLeaders(blob, start, end, m, ehStarts, ehTable);

            var roll = InitRoll(xorKey, start, 0);
            for (var i = start; i < end;)
            {
                var relIp = i - start;
                if (relIp > 0 && leaders.Contains(relIp))
                    roll = InitRoll(xorKey, start, relIp);

                var size = VmIsa.EncodedSize(blob, i);
                if (i + size > end)
                    throw new ArgumentException("Instruction crosses method boundary.", nameof(blob));

                var canonical = blob[i];
                var useClone = cloneEncodedByCanonical is { Length: 256 } &&
                               cloneEncodedByCanonical[canonical] != 0 &&
                               (unchecked((cloneSelectorSeed ^ ((uint)i * 0x9E3779B9u) ^ ((uint)m * 0x85EBCA6Bu)) >> 15) & 1u) != 0;
                var wireOp = useClone ? cloneEncodedByCanonical![canonical] : inverse[canonical];

                // Encrypt opcode with current rolling state, then advance rolling state with wireOp
                // so operands and subsequent instructions in the basic block chain off the decrypted opcode.
                blob[i] = (byte)(wireOp ^ KeyByte(xorKey, i, start, roll));
                roll = MixRoll(roll, wireOp, relIp);

                for (var k = 1; k < size; k++)
                    blob[i + k] ^= KeyByte(xorKey, i + k, start, roll);

                if (canonical == (byte)VmOp.SyncRoll)
                    roll = InitRoll(xorKey, start, (i + size) - start);

                i += size;
            }
        }
    }

    private static HashSet<int> CollectMethodBlockLeaders(
        byte[] blob,
        int start,
        int end,
        int methodIndex,
        int[]? ehStarts,
        int[]? ehTable)
    {
        var leaders = new HashSet<int> { 0 };
        for (var i = start; i < end;)
        {
            var size = VmIsa.EncodedSize(blob, i);
            if (i + size > end)
                throw new ArgumentException("Instruction crosses method boundary.", nameof(blob));

            switch ((VmOp)blob[i])
            {
                case VmOp.Br:
                case VmOp.Brtrue:
                case VmOp.Brfalse:
                case VmOp.Beq:
                case VmOp.Bne:
                case VmOp.Blt:
                case VmOp.Ble:
                case VmOp.Bgt:
                case VmOp.Bge:
                case VmOp.BltUn:
                case VmOp.BleUn:
                case VmOp.BgtUn:
                case VmOp.BgeUn:
                case VmOp.Leave:
                    leaders.Add(BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i + 1)));
                    break;
                case VmOp.LdlocLdcI4Blt:
                    leaders.Add(BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i + 6)));
                    break;
                case VmOp.LdlocLdlocBlt:
                    leaders.Add(BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i + 3)));
                    break;
                case VmOp.Switch:
                    var count = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i + 1));
                    for (var k = 0; k < count; k++)
                        leaders.Add(BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i + 3 + k * 2)));
                    break;
            }

            i += size;
        }

        if (ehStarts is not null && ehTable is not null && methodIndex + 1 < ehStarts.Length)
        {
            var ehBegin = ehStarts[methodIndex];
            var ehEnd = ehStarts[methodIndex + 1];
            for (var c = ehBegin; c < ehEnd; c++)
            {
                var w0 = ehTable[c * 3 + 0];
                var w1 = ehTable[c * 3 + 1];
                var w2 = ehTable[c * 3 + 2];
                leaders.Add(w0 & 0xFFFF); // TryStart
                leaders.Add(w1 & 0xFFFF); // HandlerStart
                if ((w2 & 0xFF) == VmEhClause.KindFilter)
                    leaders.Add((w2 >> 16) & 0xFFFF); // FilterStart
            }
        }

        return leaders;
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
