using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using dnlib.DotNet;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Replaces a managed entry-point assembly with the embedded win-x64 native host plus an
/// AES-256-GCM authenticated overlay of the obfuscated managed PE (148-byte v3 header + ciphertext;
/// host-bound key shares, nonce, runtimeconfig SHA-256, flags, and GCM tag live in the header with
/// the header prefix authenticated as AAD). Writes a sibling <c>.runtimeconfig.json</c>. Not a
/// sibling launcher: the managed PE is gone on success. Runtimeconfig TFM prefers
/// <c>TargetFrameworkAttribute</c> / the input sibling JSON, then the framework references of the
/// payload. The payload must target .NET 8 or newer; anything else is refused before any file
/// changes (use <c>packing.rid: portable</c>).
/// </summary>
public static class NativePacker
{
    public const string EmbeddedName = "Obfy.NativeHost.exe";

    /// <summary>
    /// Lowest .NET (Microsoft.NETCore.App) major the packed host can run: the bootstrap it loads
    /// into the payload's runtime (<c>Obfy.PackedBootstrap</c>) targets net8.0.
    /// </summary>
    internal const uint MinPayloadMajor = 8;

    public static ReadOnlySpan<byte> Magic => "OBP1"u8;
    public static ReadOnlySpan<byte> Sentinel => "OBPYOVL1"u8;

    /// <summary>Overlay header layout matching <c>ObfyOverlayHeader</c> in host.c.</summary>
    internal static class OverlayHeader
    {
        public const int Size = 148;
        public const uint Version = 3;
        public const uint FlagAesGcm = 1u << 0;
        public const uint FlagVerifyRuntimeConfig = 1u << 1;
        public const uint FlagAntiDebug = 1u << 2;
        public const uint FlagJitHook = 1u << 3;
        public const uint FlagRequired = FlagAesGcm | FlagVerifyRuntimeConfig;
        public const uint FlagAllValid = FlagAesGcm | FlagVerifyRuntimeConfig | FlagAntiDebug | FlagJitHook;
        public const int NonceSize = 12;
        public const int KeySize = 32;
        public const int HashSize = 32;
        public const int TagSize = 16;
        public const int MagicOffset = 0;
        public const int VersionOffset = 4;
        public const int HeaderSizeOffset = 8;
        public const int FlagsOffset = 12;
        public const int TfmMajorOffset = 16;
        public const int PayloadLengthOffset = 20;
        public const int NonceOffset = 24;
        public const int KeyShareAOffset = 36;
        public const int KeyShareBOffset = 68;
        public const int RuntimeConfigSha256Offset = 100;
        public const int TagOffset = 132;
        public const int AadSize = TagOffset;
    }

    /// <summary>On-demand JIT-hook table layout matching <c>ObfyJitTableHeader</c> / <c>ObfyJitMethodEntry</c> in host.c.</summary>
    internal static class JitTableHeader
    {
        public const uint Magic = 0x31544A4Fu; // "OJT1" LE
        public const uint Version = 1u;
        public const int HeaderSize = 48;
        public const int EntrySize = 48;
        public const int MasterKeyOffset = 16;
        public const int CipherHashOffset = 8;
        public const int NonceLoOffset = 40;
        public const int NonceHiOffset = 44;
    }

    public static string RuntimeConfigPathFor(string assemblyPath) =>
        Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");

    /// <summary>
    /// True when <paramref name="path"/> looks like a stamped native host (MZ + valid overlay header).
    /// Used by incremental cache hits so a leftover managed PE plus dummy JSON is not a hit.
    /// </summary>
    public static bool LooksLikePackedHost(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;
            using var fs = File.OpenRead(path);
            if (fs.Length < 2 + OverlayHeader.Size + 1)
                return false;

            Span<byte> mz = stackalloc byte[2];
            fs.ReadExactly(mz);
            if (mz[0] != (byte)'M' || mz[1] != (byte)'Z')
                return false;

            const int chunkSize = 64 * 1024;
            var buffer = new byte[chunkSize + OverlayHeader.Size];
            var buffered = 0;
            long bufferFileOffset = fs.Position;

            while (true)
            {
                var toRead = buffer.Length - buffered;
                var bytesRead = ReadUpTo(fs, buffer.AsSpan(buffered, toRead));
                buffered += bytesRead;
                if (buffered < OverlayHeader.Size)
                    return false;

                var searchLimit = buffered - OverlayHeader.Size + 1;
                var searchEnd = buffered - OverlayHeader.Size + Magic.Length;
                var pos = 0;
                while (pos < searchLimit)
                {
                    var rel = buffer.AsSpan(pos, searchEnd - pos).IndexOf(Magic);
                    if (rel < 0)
                        break;

                    var candidateAt = pos + rel;
                    var filePos = bufferFileOffset + candidateAt;
                    if (IsValidHeader(buffer.AsSpan(candidateAt, OverlayHeader.Size), filePos, fs.Length))
                        return true;

                    pos = candidateAt + 1;
                }

                if (bytesRead < toRead)
                    return false;

                const int keep = OverlayHeader.Size - 1;
                buffer.AsSpan(buffered - keep, keep).CopyTo(buffer);
                bufferFileOffset += buffered - keep;
                buffered = keep;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or EndOfStreamException)
        {
            return false;
        }
    }

    private static int ReadUpTo(Stream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read == 0)
                break;
            total += read;
        }

        return total;
    }

    internal static bool IsValidHeader(ReadOnlySpan<byte> header, long filePos, long fileLength)
    {
        if (header.Length < OverlayHeader.Size)
            return false;
        if (!header[..Magic.Length].SequenceEqual(Magic))
            return false;

        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[OverlayHeader.VersionOffset..]);
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header[OverlayHeader.HeaderSizeOffset..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[OverlayHeader.FlagsOffset..]);
        var tfmMajor = BinaryPrimitives.ReadUInt32LittleEndian(header[OverlayHeader.TfmMajorOffset..]);
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(header[OverlayHeader.PayloadLengthOffset..]);

        if (version != OverlayHeader.Version ||
            headerSize != OverlayHeader.Size ||
            (flags & OverlayHeader.FlagRequired) != OverlayHeader.FlagRequired ||
            (flags & ~OverlayHeader.FlagAllValid) != 0 ||
            tfmMajor < MinPayloadMajor ||
            payloadLength == 0 ||
            payloadLength > int.MaxValue)
        {
            return false;
        }

        var remaining = fileLength - filePos - headerSize;
        return remaining >= payloadLength;
    }

    /// <summary>
    /// Encrypts the obfuscated PE at <paramref name="assemblyPath"/> into an overlay, stamps the
    /// embedded native host, and replaces the managed PE in place. The AES key is random for
    /// this pack and is not the <c>.obfycache</c> digest. <paramref name="runtimeConfigSourcePath"/>
    /// identifies the assembly whose sibling <c>.runtimeconfig.json</c> (and fallback TFM) is
    /// preserved in the generated runtime configuration. Throws
    /// <see cref="InvalidOperationException"/> without a <c>Packing failed:</c> prefix.
    /// The swap is transactional: if the runtimeconfig cannot be published the original PE is
    /// restored, and a payload the host cannot run is refused before any file is touched.
    /// </summary>
    public static string Pack(string assemblyPath, ObfySettings settings, string runtimeConfigSourcePath) =>
        Pack(assemblyPath, settings, runtimeConfigSourcePath, methodEncryption: null);

    public static string Pack(
        string assemblyPath,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        MethodEncryptionMetadata? methodEncryption)
    {
        var isJitHook = methodEncryption is { IsJitHook: true };
        try
        {
            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
                throw new InvalidOperationException("Packing requires an existing assembly file.");

            var managed = File.ReadAllBytes(assemblyPath);
            using (var module = ModuleDefMD.Load(managed))
            {
                if (module.EntryPoint == null)
                    throw new InvalidOperationException("Packing requires an assembly with an entry point.");
            }

            // Decide whether the payload can run under the packed host before anything on disk changes.
            var target = ResolvePayloadTarget(managed, runtimeConfigSourcePath);
            ValidatePayloadTarget(target);
            var tfmMajor = target.Major;

            var tempPath = assemblyPath + ".obfypack";
            var runtimeConfigPath = RuntimeConfigPathFor(assemblyPath);
            var runtimeConfigTemp = runtimeConfigPath + ".obfytmp";
            byte[]? combinedPlaintext = null;
            try
            {
                ushort subsystem;
                using (var pe = new PEReader(new MemoryStream(managed)))
                {
                    var peHeader = pe.PEHeaders.PEHeader
                        ?? throw new InvalidOperationException("Packing requires a valid PE optional header.");
                    subsystem = (ushort)peHeader.Subsystem;
                }

                var stub = LoadEmbeddedStub();
                StampStub(stub, subsystem);

                var runtimeConfigBytes = Encoding.UTF8.GetBytes(BuildRuntimeConfig(tfmMajor, runtimeConfigSourcePath));
                var runtimeConfigSha256 = SHA256.HashData(runtimeConfigBytes);
                var flags = OverlayHeader.FlagRequired |
                            (settings?.Protection?.AntiDebug == true ? OverlayHeader.FlagAntiDebug : 0u) |
                            (isJitHook ? OverlayHeader.FlagJitHook : 0u);

                var overlayPlaintext = managed;
                if (isJitHook)
                {
                    combinedPlaintext = BuildJitTablePayload(managed, methodEncryption!);
                    overlayPlaintext = combinedPlaintext;
                }

                byte[] header;
                byte[] ciphertext;
                var bindingHash = ComputeHostBindingHash(stub);
                try
                {
                    EncryptOverlay(overlayPlaintext, tfmMajor, bindingHash, runtimeConfigSha256, flags, out header, out ciphertext);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bindingHash);
                }

                using (var output = File.Create(tempPath))
                {
                    output.Write(stub);
                    output.Write(header);
                    output.Write(ciphertext);
                }

                File.WriteAllBytes(runtimeConfigTemp, runtimeConfigBytes);

                Publish(tempPath, assemblyPath, runtimeConfigTemp, runtimeConfigPath);
                return assemblyPath;
            }
            catch (Exception ex)
            {
                TryDelete(tempPath);
                TryDelete(runtimeConfigTemp);
                if (ex is InvalidOperationException)
                    throw;
                throw new InvalidOperationException($"{ex.GetType().Name}: {ex.Message}", ex);
            }
            finally
            {
                if (combinedPlaintext is not null)
                    CryptographicOperations.ZeroMemory(combinedPlaintext);
            }
        }
        finally
        {
            if (isJitHook)
                methodEncryption!.ClearMasterKey();
        }
    }

    internal static byte[] BuildJitTablePayload(ReadOnlySpan<byte> managed, MethodEncryptionMetadata metadata)
    {
        if (metadata.MasterKey is not { Length: MethodEncryptionMetadata.MasterKeySize } masterKey)
            throw new InvalidOperationException("JIT-hook packing requires an initialized 32-byte master key.");
        if (metadata.JitEntries.Count != metadata.Entries.Count)
            throw new InvalidOperationException("JIT-hook entry table does not match encrypted method count.");

        var sorted = metadata.JitEntries
            .OrderBy(static e => e.IlSize)
            .ThenBy(static e => e.NonceLo)
            .ThenBy(static e => e.NonceHi)
            .ToArray();

        for (var i = 0; i < sorted.Length; i++)
        {
            var entry = sorted[i];
            if (entry.IlSize == 0)
                throw new InvalidOperationException("JIT-hook entry has an empty IL body size.");
            if (entry.CipherSha256 is not { Length: OverlayHeader.HashSize })
                throw new InvalidOperationException("JIT-hook entry is missing its 32-byte ciphertext SHA-256 hash.");
        }

        var tableSize = (long)JitTableHeader.HeaderSize + (long)sorted.Length * JitTableHeader.EntrySize;
        var totalSize = tableSize + managed.Length;
        if (totalSize > int.MaxValue)
            throw new InvalidOperationException("JIT-hook overlay payload exceeds supported size.");

        var payload = new byte[(int)totalSize];
        try
        {
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), JitTableHeader.Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), JitTableHeader.Version);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8), (uint)sorted.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), (uint)managed.Length);
            masterKey.AsSpan().CopyTo(payload.AsSpan(JitTableHeader.MasterKeyOffset, MethodEncryptionMetadata.MasterKeySize));

            var offset = JitTableHeader.HeaderSize;
            for (var i = 0; i < sorted.Length; i++)
            {
                var entry = sorted[i];
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset), entry.IlSize);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset + 4), 0u);
                entry.CipherSha256.AsSpan().CopyTo(payload.AsSpan(offset + JitTableHeader.CipherHashOffset, OverlayHeader.HashSize));
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset + JitTableHeader.NonceLoOffset), entry.NonceLo);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset + JitTableHeader.NonceHiOffset), entry.NonceHi);
                offset += JitTableHeader.EntrySize;
            }

            managed.CopyTo(payload.AsSpan(offset));
            return payload;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(payload);
            throw;
        }
    }

    /// <summary>
    /// Swaps the packed host in for the managed PE and then publishes the runtimeconfig. The runtimeconfig
    /// move is the only step after the swap and replaces its target atomically, so when it fails the
    /// original PE is put back from its backup: the output is never an unrunnable native stub with no
    /// (or a stale) configuration.
    /// </summary>
    private static void Publish(string packedTemp, string assemblyPath, string runtimeConfigTemp, string runtimeConfigPath)
    {
        var peBackup = assemblyPath + ".obfybak";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.Replace(packedTemp, assemblyPath, peBackup);
            }
            else
            {
                File.Copy(assemblyPath, peBackup, overwrite: true);
                File.Move(packedTemp, assemblyPath, overwrite: true);
            }

            File.Move(runtimeConfigTemp, runtimeConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            var restored = TryRestore(peBackup, assemblyPath);
            TryDelete(peBackup);
            throw new InvalidOperationException(
                restored
                    ? $"{ex.GetType().Name}: {ex.Message} The original assembly was restored."
                    : $"{ex.GetType().Name}: {ex.Message} Restoring the original assembly failed; the output may be an unusable packed host.",
                ex);
        }

        TryDelete(peBackup);
    }

    private static bool TryRestore(string backupPath, string destination)
    {
        try
        {
            if (!File.Exists(backupPath))
                return true; // the swap itself failed, so nothing was replaced
            File.Move(backupPath, destination, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"NativePacker: failed to restore original assembly ({ex.GetType().Name})");
            return false;
        }
    }

    private static byte[] LoadEmbeddedStub()
    {
        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(EmbeddedName);
        if (stream is null)
            throw new InvalidOperationException("The native host is missing.");

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static void StampStub(byte[] stub, ushort subsystem)
    {
        var sentinelAt = -1;
        var count = 0;
        for (var i = 0; i <= stub.Length - Sentinel.Length; i++)
        {
            if (stub.AsSpan(i, Sentinel.Length).SequenceEqual(Sentinel))
            {
                sentinelAt = i;
                count++;
            }
        }

        if (count != 1)
            throw new InvalidOperationException("The native host is corrupt.");

        BinaryPrimitives.WriteUInt64LittleEndian(stub.AsSpan(sentinelAt), (ulong)stub.Length);

        int subsystemOffset;
        using (var pe = new PEReader(new MemoryStream(stub)))
        {
            // IMAGE_OPTIONAL_HEADER.Subsystem is at offset 68 for both PE32 and PE32+.
            subsystemOffset = pe.PEHeaders.PEHeaderStartOffset + 68;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(stub.AsSpan(subsystemOffset), subsystem);
    }

    internal static byte[] ComputeHostBindingHash(ReadOnlySpan<byte> pe)
    {
        if (pe.Length < 0x40 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
            throw new InvalidOperationException("The native host has an invalid DOS header.");

        var eLfanew = BinaryPrimitives.ReadUInt32LittleEndian(pe[0x3C..]);
        if (eLfanew < 0x40 || eLfanew > (uint)pe.Length - 24u)
            throw new InvalidOperationException("The native host has an invalid PE header offset.");

        var peOff = (int)eLfanew;
        if (pe[peOff] != (byte)'P' || pe[peOff + 1] != (byte)'E' || pe[peOff + 2] != 0 || pe[peOff + 3] != 0)
            throw new InvalidOperationException("The native host is missing the PE signature.");

        var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe[(peOff + 6)..]);
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe[(peOff + 20)..]);
        var sectionTableOffset = (long)peOff + 24 + sizeOfOptional;
        const int sectionSize = 40;
        if (numberOfSections == 0 ||
            numberOfSections > 96 ||
            sectionTableOffset < 0 ||
            sectionTableOffset + (long)numberOfSections * sectionSize > pe.Length)
        {
            throw new InvalidOperationException("The native host section table is out of bounds.");
        }

        var textOffset = -1;
        var textSize = 0;
        var rsrcOffset = -1;
        var rsrcSize = 0;

        for (var i = 0; i < numberOfSections; i++)
        {
            var s = (int)(sectionTableOffset + (long)i * sectionSize);
            var name = pe.Slice(s, 8);
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe[(s + 16)..]);
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe[(s + 20)..]);

            if (name.SequenceEqual(".text\0\0\0"u8) && textOffset < 0)
            {
                if (rawSize == 0 || (ulong)rawPtr + rawSize > (ulong)pe.Length || rawPtr > int.MaxValue || rawSize > int.MaxValue)
                    throw new InvalidOperationException("The native host .text section is invalid.");
                textOffset = (int)rawPtr;
                textSize = (int)rawSize;
            }
            else if (name.SequenceEqual(".rsrc\0\0\0"u8) && rsrcOffset < 0)
            {
                if (rawSize == 0 || (ulong)rawPtr + rawSize > (ulong)pe.Length || rawPtr > int.MaxValue || rawSize > int.MaxValue)
                    throw new InvalidOperationException("The native host .rsrc section is invalid.");
                rsrcOffset = (int)rawPtr;
                rsrcSize = (int)rawSize;
            }
        }

        if (textOffset < 0 || rsrcOffset < 0)
            throw new InvalidOperationException("The native host is missing required .text or .rsrc sections.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(pe.Slice(textOffset, textSize));
        sha.AppendData(pe.Slice(rsrcOffset, rsrcSize));
        return sha.GetHashAndReset();
    }

    private static void EncryptOverlay(
        byte[] plaintext,
        uint tfmMajor,
        ReadOnlySpan<byte> bindingHash,
        ReadOnlySpan<byte> runtimeConfigSha256,
        uint flags,
        out byte[] header,
        out byte[] ciphertext)
    {
        if (bindingHash.Length != OverlayHeader.HashSize)
            throw new ArgumentException($"Binding hash must be {OverlayHeader.HashSize} bytes.", nameof(bindingHash));
        if (runtimeConfigSha256.Length != OverlayHeader.HashSize)
            throw new ArgumentException($"Runtimeconfig hash must be {OverlayHeader.HashSize} bytes.", nameof(runtimeConfigSha256));

        var key = RandomNumberGenerator.GetBytes(OverlayHeader.KeySize);
        var nonce = RandomNumberGenerator.GetBytes(OverlayHeader.NonceSize);
        var shareA = RandomNumberGenerator.GetBytes(OverlayHeader.KeySize);
        var shareB = new byte[OverlayHeader.KeySize];
        try
        {
            for (var i = 0; i < OverlayHeader.KeySize; i++)
                shareB[i] = (byte)(key[i] ^ shareA[i] ^ nonce[i % OverlayHeader.NonceSize] ^ bindingHash[i]);

            ciphertext = new byte[plaintext.Length];
            header = BuildHeader((uint)ciphertext.Length, nonce, shareA, shareB, tfmMajor, runtimeConfigSha256, flags);

            using var aes = new AesGcm(key, OverlayHeader.TagSize);
            aes.Encrypt(
                nonce,
                plaintext,
                ciphertext,
                header.AsSpan(OverlayHeader.TagOffset, OverlayHeader.TagSize),
                header.AsSpan(0, OverlayHeader.AadSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(shareA);
            CryptographicOperations.ZeroMemory(shareB);
        }
    }

    internal static byte[] BuildHeader(
        uint payloadLength,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> shareA,
        ReadOnlySpan<byte> shareB,
        uint tfmMajor,
        ReadOnlySpan<byte> runtimeConfigSha256 = default,
        uint flags = OverlayHeader.FlagRequired)
    {
        var header = new byte[OverlayHeader.Size];
        Magic.CopyTo(header.AsSpan(OverlayHeader.MagicOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(OverlayHeader.VersionOffset), OverlayHeader.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(OverlayHeader.HeaderSizeOffset), (uint)OverlayHeader.Size);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(OverlayHeader.FlagsOffset), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(OverlayHeader.TfmMajorOffset), tfmMajor);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(OverlayHeader.PayloadLengthOffset), payloadLength);
        nonce.CopyTo(header.AsSpan(OverlayHeader.NonceOffset, OverlayHeader.NonceSize));
        shareA.CopyTo(header.AsSpan(OverlayHeader.KeyShareAOffset, OverlayHeader.KeySize));
        shareB.CopyTo(header.AsSpan(OverlayHeader.KeyShareBOffset, OverlayHeader.KeySize));
        if (!runtimeConfigSha256.IsEmpty)
            runtimeConfigSha256.CopyTo(header.AsSpan(OverlayHeader.RuntimeConfigSha256Offset, OverlayHeader.HashSize));
        return header;
    }

    internal static byte[] ReconstructKey(ReadOnlySpan<byte> header, ReadOnlySpan<byte> bindingHash = default)
    {
        if (!bindingHash.IsEmpty && bindingHash.Length != OverlayHeader.HashSize)
            throw new ArgumentException($"Binding hash must be {OverlayHeader.HashSize} bytes.", nameof(bindingHash));

        var nonce = header.Slice(OverlayHeader.NonceOffset, OverlayHeader.NonceSize);
        var shareA = header.Slice(OverlayHeader.KeyShareAOffset, OverlayHeader.KeySize);
        var shareB = header.Slice(OverlayHeader.KeyShareBOffset, OverlayHeader.KeySize);
        var key = new byte[OverlayHeader.KeySize];
        var hasBinding = !bindingHash.IsEmpty;
        for (var i = 0; i < OverlayHeader.KeySize; i++)
        {
            var b = (byte)(shareA[i] ^ shareB[i] ^ nonce[i % OverlayHeader.NonceSize]);
            if (hasBinding)
                b ^= bindingHash[i];
            key[i] = b;
        }
        return key;
    }

    /// <summary>
    /// Runtimeconfig for a packed payload. When the input has a sibling <c>.runtimeconfig.json</c>
    /// that names its frameworks, its <c>runtimeOptions</c> (frameworks such as
    /// <c>Microsoft.WindowsDesktop.App</c> / <c>Microsoft.AspNetCore.App</c>, <c>configProperties</c>,
    /// roll-forward policy) are kept, with any <c>Microsoft.*</c> framework raised to at least
    /// <paramref name="major"/>. Otherwise a minimal <c>Microsoft.NETCore.App</c> config is generated.
    /// </summary>
    internal static string BuildRuntimeConfig(uint major, string runtimeConfigSourcePath)
    {
        var original = TryReadRuntimeOptions(Path.ChangeExtension(runtimeConfigSourcePath, ".runtimeconfig.json"));
        if (original is not null)
        {
            original["tfm"] = $"net{major}.0";
            if (original["framework"] is JsonObject single)
                RaiseFramework(single, major);
            if (original["frameworks"] is JsonArray many)
            {
                foreach (var node in many)
                {
                    if (node is JsonObject framework)
                        RaiseFramework(framework, major);
                }
            }

            return new JsonObject { ["runtimeOptions"] = original }
                .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        return $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.0",
                "rollForward": "LatestMinor",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.0.0"
                }
              }
            }
            """;
    }

    private static void RaiseFramework(JsonObject framework, uint major)
    {
        var name = framework["name"]?.GetValue<string>();
        var version = framework["version"]?.GetValue<string>();
        if (name is null || !name.StartsWith("Microsoft.", StringComparison.Ordinal) || version is null)
            return;
        if (Version.TryParse(version, out var parsed) && parsed.Major < major)
            framework["version"] = $"{major}.0.0";
    }

    private static JsonObject? TryReadRuntimeOptions(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root?["runtimeOptions"] is not JsonObject options)
                return null;
            // A self-contained config has neither; fall back to the generated shared-framework config.
            if (options["framework"] is not JsonObject && options["frameworks"] is not JsonArray)
                return null;
            return (JsonObject)options.DeepClone();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    internal readonly record struct PayloadTarget(string Framework, uint Major, string? FullVersion = null)
    {
        public bool IsNetCoreApp => string.Equals(Framework, ".NETCoreApp", StringComparison.OrdinalIgnoreCase);

        public override string ToString() => $"{Framework} {FullVersion ?? $"{Major}.0"}";
    }

    internal static uint ResolveTfmMajor(byte[] managed, string runtimeConfigSourcePath) =>
        ResolvePayloadTarget(managed, runtimeConfigSourcePath).Major;

    internal static PayloadTarget ResolvePayloadTarget(byte[] managed, string runtimeConfigSourcePath)
    {
        if (TryTargetFromAttribute(managed, out var target))
            return target;
        if (TryTfmFromRuntimeConfig(Path.ChangeExtension(runtimeConfigSourcePath, ".runtimeconfig.json"), out var major))
            return new PayloadTarget(".NETCoreApp", major);
        if (TryTfmFromFrameworkReference(managed, out major))
            return new PayloadTarget(".NETCoreApp", major);
        throw new InvalidOperationException(
            "Cannot determine the payload target framework. Packing will not write a runtimeconfig from the Obfy host version.");
    }

    /// <summary>
    /// Fails, before the managed PE is touched, when the packed host cannot run the payload:
    /// .NET Framework / .NET Standard assemblies, and .NET Core apps older than the net8.0 bootstrap.
    /// </summary>
    internal static void ValidatePayloadTarget(PayloadTarget target)
    {
        if (target.IsNetCoreApp && target.Major >= MinPayloadMajor)
            return;

        throw new InvalidOperationException(
            $"Native packing cannot run this assembly: it targets {target}, but the packed host needs " +
            $".NET {MinPayloadMajor}.0 or newer (Microsoft.NETCore.App). " +
            "Set packing.rid to 'portable' to use the managed launcher, or retarget the assembly.");
    }

    private static bool TryTfmFromFrameworkReference(byte[] managed, out uint major)
    {
        major = 0;
        try
        {
            using var module = ModuleDefMD.Load(managed);
            uint runtime = 0;
            uint coreLib = 0;
            foreach (var reference in module.GetAssemblyRefs())
            {
                var name = reference.Name.String;
                var referenceMajor = (uint)reference.Version.Major;
                if (referenceMajor == 0)
                    continue;
                if (name == "System.Runtime")
                    runtime = referenceMajor;
                else if (name == "System.Private.CoreLib")
                    coreLib = referenceMajor;
            }

            major = runtime != 0 ? runtime : coreLib;
            return major > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryTargetFromAttribute(byte[] managed, out PayloadTarget target)
    {
        target = default;
        try
        {
            using var module = ModuleDefMD.Load(managed);
            var attr = module.Assembly?.CustomAttributes.FirstOrDefault(static a =>
                a.TypeFullName is "System.Runtime.Versioning.TargetFrameworkAttribute");
            if (attr is null || attr.ConstructorArguments.Count == 0)
                return false;
            var value = attr.ConstructorArguments[0].Value?.ToString();
            if (string.IsNullOrEmpty(value))
                return false;
            var name = new FrameworkName(value);
            if (name.Version.Major <= 0)
                return false;
            target = new PayloadTarget(name.Identifier, (uint)name.Version.Major, name.Version.ToString());
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryTfmFromRuntimeConfig(string path, out uint major)
    {
        major = 0;
        if (!File.Exists(path))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("runtimeOptions", out var opts) ||
                !opts.TryGetProperty("tfm", out var tfmEl))
                return false;
            var tfm = tfmEl.GetString();
            if (tfm is null || !tfm.StartsWith("net", StringComparison.OrdinalIgnoreCase))
                return false;
            // .NET 5+ monikers always carry a dot (net8.0); "net48" is .NET Framework, not a major 48.
            var rest = tfm[3..];
            var dot = rest.IndexOf('.');
            return dot > 0 && uint.TryParse(rest[..dot], out major) && major > 0;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"NativePacker: failed to delete temporary file ({ex.GetType().Name})");
        }
    }
}
