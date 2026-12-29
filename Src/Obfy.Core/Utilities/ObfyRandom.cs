using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Central randomness provider for all Obfy obfuscation passes, helpers, and packers.
/// Outside a deterministic scope, delegates directly to <see cref="RandomNumberGenerator"/> /
/// <see cref="Random.Shared"/>. Inside an <see cref="EnterScope"/> block (used when
/// <see cref="ObfySettings.Reproducible"/> or <see cref="ObfySettings.Seed"/> is set), draws from an
/// isolated <see cref="AsyncLocal{T}"/> SHA-256-CTR deterministic byte stream so repeated builds are
/// 100% byte-for-byte reproducible without cross-thread interference.
/// </summary>
internal static class ObfyRandom
{
    private static readonly AsyncLocal<DeterministicStream?> Current = new();

    /// <summary>
    /// Gets whether the current async execution flow is inside a deterministic reproducible scope.
    /// </summary>
    public static bool IsDeterministic => Current.Value is not null;

    /// <summary>
    /// Resolves the effective deterministic seed for <paramref name="settings"/>, returning
    /// <see langword="null"/> when reproducible mode is disabled. When <see cref="ObfySettings.Reproducible"/>
    /// is enabled without an explicit <see cref="ObfySettings.Seed"/>, derives a stable seed from
    /// <paramref name="contentFingerprint"/>.
    /// </summary>
    public static string? ResolveSeed(ObfySettings settings, string contentFingerprint)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!string.IsNullOrWhiteSpace(settings.Seed))
            return settings.Seed.Trim();
        if (!settings.Reproducible)
            return null;
        return "auto:" + contentFingerprint;
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hex fingerprint over one or more files on disk.
    /// </summary>
    public static string ComputeFilesFingerprint(IEnumerable<string> paths)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var zero = new byte[] { 0 };
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                var nameBytes = Encoding.UTF8.GetBytes(Path.GetFileName(path));
                sha.AppendData(nameBytes);
                sha.AppendData(zero);
                sha.AppendData(File.ReadAllBytes(path));
                sha.AppendData(zero);
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hex fingerprint over raw bytes.
    /// </summary>
    public static string ComputeBytesFingerprint(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Enters a deterministic randomness scope for the current async execution flow. Disposing the
    /// returned token restores the previous scope (supporting nested per-module scopes cleanly).
    /// Passing <see langword="null"/> for <paramref name="seed"/> is a no-op.
    /// </summary>
    public static IDisposable EnterScope(string? seed, string scopeTag = "")
    {
        if (string.IsNullOrWhiteSpace(seed))
            return NoopScope.Instance;

        var previous = Current.Value;
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"obfy-repro-v1|{seed}|{scopeTag}"));
        Current.Value = new DeterministicStream(key);
        return new ScopeGuard(previous);
    }

    public static void Fill(Span<byte> data)
    {
        if (data.IsEmpty)
            return;

        if (Current.Value is { } stream)
            stream.Fill(data);
        else
            RandomNumberGenerator.Fill(data);
    }

    public static byte[] GetBytes(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
            return Array.Empty<byte>();

        var buffer = new byte[count];
        Fill(buffer);
        return buffer;
    }

    public static int GetInt32(int toExclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toExclusive);
        if (Current.Value is not { } stream)
            return RandomNumberGenerator.GetInt32(toExclusive);

        return stream.NextInt32(toExclusive);
    }

    public static int GetInt32(int fromInclusive, int toExclusive)
    {
        if (fromInclusive >= toExclusive)
            throw new ArgumentOutOfRangeException(nameof(toExclusive));
        if (Current.Value is not { } stream)
            return RandomNumberGenerator.GetInt32(fromInclusive, toExclusive);

        var range = (uint)((long)toExclusive - fromInclusive);
        return (int)(fromInclusive + stream.NextUInt32(range));
    }

    public static int NextInt32()
    {
        Span<byte> buf = stackalloc byte[4];
        Fill(buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }

    public static uint NextUInt32()
    {
        Span<byte> buf = stackalloc byte[4];
        Fill(buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    public static long NextInt64()
    {
        Span<byte> buf = stackalloc byte[8];
        Fill(buf);
        return BinaryPrimitives.ReadInt64LittleEndian(buf);
    }

    public static Guid NextGuid()
    {
        Span<byte> buf = stackalloc byte[16];
        Fill(buf);
        // Set RFC 4122 version 4 & variant bits for standards-compliant deterministic GUIDs.
        buf[7] = (byte)((buf[7] & 0x0F) | 0x40);
        buf[8] = (byte)((buf[8] & 0x3F) | 0x80);
        return new Guid(buf);
    }

    public static void Shuffle<T>(Span<T> values)
    {
        for (var i = values.Length - 1; i > 0; i--)
        {
            var j = GetInt32(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    public static void Shuffle<T>(IList<T> values)
    {
        for (var i = values.Count - 1; i > 0; i--)
        {
            var j = GetInt32(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    public static Random CreateRandom() =>
        Current.Value is not null ? new Random(NextInt32()) : Random.Shared;

    private sealed class DeterministicStream
    {
        private readonly byte[] _key;
        private readonly byte[] _block = new byte[32];
        private readonly byte[] _input = new byte[40];
        private readonly object _gate = new();
        private ulong _counter;
        private int _offset = 32;

        public DeterministicStream(byte[] key)
        {
            _key = key;
            Buffer.BlockCopy(_key, 0, _input, 0, 32);
        }

        public void Fill(Span<byte> destination)
        {
            lock (_gate)
            {
                var pos = 0;
                while (pos < destination.Length)
                {
                    if (_offset >= _block.Length)
                        RefillLocked();

                    var take = Math.Min(_block.Length - _offset, destination.Length - pos);
                    _block.AsSpan(_offset, take).CopyTo(destination.Slice(pos, take));
                    _offset += take;
                    pos += take;
                }
            }
        }

        public int NextInt32(int toExclusive) => (int)NextUInt32((uint)toExclusive);

        public uint NextUInt32(uint exclusiveUpperBound)
        {
            if (exclusiveUpperBound <= 1u)
                return 0u;

            // Rejection sampling for unbiased uniform range reduction.
            var threshold = (uint)(0x1_0000_0000UL % exclusiveUpperBound);
            Span<byte> buf = stackalloc byte[4];
            while (true)
            {
                Fill(buf);
                var sample = BinaryPrimitives.ReadUInt32LittleEndian(buf);
                if (sample >= threshold)
                    return sample % exclusiveUpperBound;
            }
        }

        private void RefillLocked()
        {
            BinaryPrimitives.WriteUInt64LittleEndian(_input.AsSpan(32, 8), _counter++);
            SHA256.HashData(_input, _block);
            _offset = 0;
        }
    }

    private sealed class ScopeGuard(DeterministicStream? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Current.Value = previous;
        }
    }

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();
        public void Dispose() { }
    }
}
