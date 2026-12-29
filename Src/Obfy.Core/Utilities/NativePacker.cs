using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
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
/// Replaces a managed entry-point assembly with a native host (<c>win-x64</c>, <c>win-arm64</c>,
/// <c>linux-x64</c>, or <c>osx-arm64</c>) plus an AES-256-GCM authenticated overlay of the obfuscated
/// managed PE (148-byte v3 header + ciphertext; host-bound key shares, nonce, runtimeconfig SHA-256,
/// flags, and GCM tag live in the header with the header prefix authenticated as AAD). Writes a
/// sibling <c>.runtimeconfig.json</c>. Supports PE32+, ELF64, and Mach-O 64-bit host binaries.
/// Runtimeconfig TFM prefers <c>TargetFrameworkAttribute</c> / the input sibling JSON, then the
/// framework references of the payload. The payload must target .NET 8 or newer; anything else is
/// refused before any file changes (use <c>packing.rid: portable</c>).
/// </summary>
public static class NativePacker
{
    public const string EmbeddedName = "Obfy.NativeHost.exe";
    public const string EmbeddedWinArm64Name = "Obfy.NativeHost.win-arm64.exe";
    public const string EmbeddedLinuxX64Name = "Obfy.NativeHost.linux-x64";
    public const string EmbeddedOsxArm64Name = "Obfy.NativeHost.osx-arm64";
    public const string HostPathEnvironmentVariable = "OBFY_NATIVE_HOST_PATH";

    private const uint MachOMagic64Le = 0xFEEDFACFu;
    private const uint MachOLcSegment64 = 0x19u;
    private const uint MachOLcCodeSignature = 0x1Du;
    private const ulong MachOLinkEditAlign = 0x4000UL;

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
        public const uint FlagSelfContained = 1u << 4;
        public const uint FlagSingleFileBundle = 1u << 5;
        public const uint FlagPolyKdf = 1u << 6;
        public const uint FlagNativeVm = 1u << 7;
        public const uint FlagRequired = FlagAesGcm | FlagVerifyRuntimeConfig;
        public const uint FlagAllValid = FlagAesGcm | FlagVerifyRuntimeConfig | FlagAntiDebug | FlagJitHook | FlagSelfContained | FlagSingleFileBundle | FlagPolyKdf | FlagNativeVm;
        public const int PolyKdfSize = 64;
        public const int PolyKdfOps = 16;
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

    /// <summary>Authenticated single-file runtime bundle prefix matching <c>ObfyBundleRefHeader</c> in host_core.h.</summary>
    internal static class BundleRefHeader
    {
        public const uint Magic = 0x3152424Fu; // "OBR1" LE
        public const uint Version = 1u;
        public const int Size = 48;
        public const int BundleLengthOffset = 8;
        public const int BundleSha256Offset = 16;
    }

    /// <summary>Trailing single-file runtime archive format matching <c>ObfyBundleArchiveHeader</c> / <c>ObfyBundleEntryHeader</c> in host_core.h.</summary>
    internal static class BundleArchive
    {
        public const uint Magic = 0x3142424Fu; // "OBB1" LE
        public const uint Version = 1u;
        public const int HeaderSize = 16;
        public const int EntryHeaderSize = 16;
        public const uint MethodStored = 0u;
        public const uint MethodDeflate = 1u;
        public const int MaxPathBytes = 260;
    }

    public static string RuntimeConfigPathFor(string assemblyPath) =>
        StripAssemblyExtension(assemblyPath) + ".runtimeconfig.json";

    private static string StripAssemblyExtension(string assemblyPath)
    {
        var ext = Path.GetExtension(assemblyPath);
        if (string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return assemblyPath[..^ext.Length];
        }

        return assemblyPath;
    }

    internal static string NormalizeRid(string? rid) =>
        string.IsNullOrWhiteSpace(rid) ? "win-x64" : rid.Trim().ToLowerInvariant();

    internal static bool IsPosixRid(string? rid) =>
        NormalizeRid(rid) is "linux-x64" or "osx-arm64";

    internal static string EmbeddedNameForRid(string? rid) => NormalizeRid(rid) switch
    {
        "win-x64" => EmbeddedName,
        "win-arm64" => EmbeddedWinArm64Name,
        "linux-x64" => EmbeddedLinuxX64Name,
        "osx-arm64" => EmbeddedOsxArm64Name,
        var other => throw new InvalidOperationException($"Unsupported native packing RID '{other}'.")
    };

    /// <summary>
    /// Computes the output binary path for <paramref name="assemblyPath"/> under <paramref name="rid"/>.
    /// Windows RIDs keep the input path; POSIX RIDs strip a trailing <c>.dll</c> or <c>.exe</c> extension.
    /// </summary>
    public static string OutputPathFor(string assemblyPath, string? rid) =>
        IsPosixRid(rid) ? StripAssemblyExtension(assemblyPath) : assemblyPath;

    /// <summary>
    /// True when <paramref name="path"/> looks like a stamped native host (PE32+, ELF64, or Mach-O 64-bit
    /// + valid overlay header). Used by incremental cache hits so a leftover managed PE plus dummy JSON is not a hit.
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

            Span<byte> head = stackalloc byte[4];
            fs.ReadExactly(head[..2]);
            var isPe = head[0] == (byte)'M' && head[1] == (byte)'Z';
            if (!isPe)
            {
                if (fs.Length < 4 + OverlayHeader.Size + 1)
                    return false;
                fs.ReadExactly(head[2..]);
                var isElf = head[0] == 0x7Fu && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F';
                var isMachO64 = BinaryPrimitives.ReadUInt32LittleEndian(head) == MachOMagic64Le;
                if (!isElf && !isMachO64)
                    return false;
            }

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
            ((flags & OverlayHeader.FlagSingleFileBundle) != 0 &&
             (flags & OverlayHeader.FlagSelfContained) == 0) ||
            tfmMajor < MinPayloadMajor ||
            payloadLength == 0 ||
            payloadLength > int.MaxValue)
        {
            return false;
        }

        var extraHdr = (flags & OverlayHeader.FlagPolyKdf) != 0 ? OverlayHeader.PolyKdfSize : 0;
        var remaining = fileLength - filePos - headerSize;
        return remaining >= extraHdr + (long)payloadLength;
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
    internal readonly record struct SelfContainedRuntimeInfo(
        string SourceRoot,
        string? BundledVersion,
        bool IsFlat,
        string HostfxrFileName,
        string Rid,
        IReadOnlyDictionary<string, string>? BundledFrameworkVersions = null,
        bool CollapseToNetCoreAppOnly = false);

    internal sealed class SelfContainedRuntimeTransaction : IDisposable
    {
        private readonly string? _targetRuntimeDir;
        private readonly string? _tempStageDir;
        private readonly string? _backupDir;
        private readonly bool _stagedNew;
        private readonly bool _hadOld;
        private bool _completed;
        private bool _disposed;

        private SelfContainedRuntimeTransaction(
            string? targetRuntimeDir,
            string? tempStageDir,
            string? backupDir,
            bool stagedNew,
            bool hadOld)
        {
            _targetRuntimeDir = targetRuntimeDir;
            _tempStageDir = tempStageDir;
            _backupDir = backupDir;
            _stagedNew = stagedNew;
            _hadOld = hadOld;
        }

        public static SelfContainedRuntimeTransaction NoOp { get; } =
            new(targetRuntimeDir: null, tempStageDir: null, backupDir: null, stagedNew: false, hadOld: false);

        public bool StagedNew => _stagedNew;

        public static SelfContainedRuntimeTransaction Begin(
            string targetRuntimeDir,
            string tempStageDir,
            string backupDir,
            bool hadOld) =>
            new(targetRuntimeDir, tempStageDir, backupDir, stagedNew: true, hadOld);

        public void Complete(IList<string>? warnings = null)
        {
            if (!_stagedNew || _disposed)
                return;
            _completed = true;

            if (_hadOld && !string.IsNullOrEmpty(_backupDir) && Directory.Exists(_backupDir))
            {
                try
                {
                    Directory.Delete(_backupDir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings?.Add(
                        $"Could not delete previous self-contained runtime backup '{_backupDir}' ({ex.GetType().Name}); remove it once unlocked.");
                    Trace.WriteLine($"NativePacker: failed to delete previous runtime backup ({ex.GetType().Name})");
                }
            }
        }

        public void Dispose()
        {
            if (!_stagedNew || _disposed)
                return;
            _disposed = true;

            if (_completed)
                return;

            if (!string.IsNullOrEmpty(_targetRuntimeDir))
                TryDeleteDirectory(_targetRuntimeDir);

            if (_hadOld &&
                !string.IsNullOrEmpty(_backupDir) &&
                !string.IsNullOrEmpty(_targetRuntimeDir) &&
                Directory.Exists(_backupDir) &&
                !Directory.Exists(_targetRuntimeDir))
            {
                try
                {
                    Directory.Move(_backupDir, _targetRuntimeDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine($"NativePacker: failed to restore previous runtime directory ({ex.GetType().Name})");
                }
            }

            if (!string.IsNullOrEmpty(_tempStageDir))
                TryDeleteDirectory(_tempStageDir);
        }
    }

    internal static string HostfxrFileNameForRid(string? rid) => NormalizeRid(rid) switch
    {
        "win-x64" or "win-arm64" => "hostfxr.dll",
        "linux-x64" => "libhostfxr.so",
        "osx-arm64" => "libhostfxr.dylib",
        var other => throw new InvalidOperationException($"Unsupported native packing RID '{other}'.")
    };

    private const int MethodCryptEnvelopeSize = 60;
    private static ReadOnlySpan<byte> MethodCryptEnvelopeTag => [0x4F, 0x4D, 0x33, 0x01]; // "OM3\x01"

    public static string Pack(string assemblyPath, ObfySettings settings, string runtimeConfigSourcePath) =>
        Pack(assemblyPath, settings, runtimeConfigSourcePath, methodEncryption: null);

    public static string Pack(
        string assemblyPath,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        MethodEncryptionMetadata? methodEncryption) =>
        Pack(
            assemblyPath,
            settings,
            runtimeConfigSourcePath,
            methodEncryption,
            selfContainedOutputDirectory: null,
            deferRuntimeStaging: false,
            out _,
            methodEncryptionParams: methodEncryption?.BuildParams,
            hostDigestMarker: null);

    internal static string Pack(
        string assemblyPath,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        MethodEncryptionMetadata? methodEncryption,
        string? selfContainedOutputDirectory,
        bool deferRuntimeStaging,
        out SelfContainedRuntimeInfo? deferredRuntime,
        MethodEncryptionBuildParams? methodEncryptionParams = null,
        byte[]? hostDigestMarker = null,
        IReadOnlyCollection<string>? runtimeExcludeStems = null,
        NativeVmPayload? nativeVmPayload = null)
    {
        deferredRuntime = null;
        var rid = NormalizeRid(settings?.Packing?.Rid);
        var hostPath = settings?.Packing?.HostPath;
        var selfContained = settings?.Packing?.SelfContained == true;
        var singleFileBundle = selfContained && settings?.Packing?.SingleFileBundle == true;
        var runtimeRoot = settings?.Packing?.RuntimeRoot;
        var isJitHook = methodEncryption is { IsJitHook: true };
        var hasNativeVm = nativeVmPayload is not null;
        var usePolyKdf = hasNativeVm || settings?.Packing?.PolymorphicKeySchedule == true;
        var effectiveMethodCryptParams = methodEncryptionParams ?? methodEncryption?.BuildParams;
        try
        {
            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
                throw new InvalidOperationException("Packing requires an existing assembly file.");

            // Validates RID up front before touching files.
            _ = EmbeddedNameForRid(rid);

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

            SelfContainedRuntimeInfo? resolvedRuntime = null;
            if (selfContained)
                resolvedRuntime = ResolveSelfContainedRuntimeRoot(runtimeRoot, runtimeConfigSourcePath, rid);

            var targetPath = OutputPathFor(assemblyPath, rid);
            var tempPath = targetPath + ".obfypack";
            var bundleTempPath = targetPath + ".obfybundle";
            var runtimeConfigPath = RuntimeConfigPathFor(targetPath);
            var runtimeConfigTemp = runtimeConfigPath + ".obfytmp";
            byte[]? combinedPlaintext = null;
            byte[]? nativeVmWrappedPlaintext = null;
            byte[]? bundleWrappedPlaintext = null;
            ulong bundleLength = 0UL;
            byte[]? bundleSha256 = null;
            try
            {
                ushort subsystem;
                using (var pe = new PEReader(new MemoryStream(managed)))
                {
                    var peHeader = pe.PEHeaders.PEHeader
                        ?? throw new InvalidOperationException("Packing requires a valid PE optional header.");
                    subsystem = (ushort)peHeader.Subsystem;
                }

                var stub = StripMachOCodeSignature(LoadStub(rid, hostPath));
                StampStub(stub, subsystem);

                if (singleFileBundle && resolvedRuntime is { } rtBundle)
                {
                    var excludeStems = new HashSet<string>(
                        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    if (runtimeExcludeStems is not null)
                    {
                        foreach (var stem in runtimeExcludeStems)
                        {
                            if (!string.IsNullOrWhiteSpace(stem))
                                excludeStems.Add(stem.Trim());
                        }
                    }

                    var targetStem = Path.GetFileNameWithoutExtension(targetPath);
                    if (!string.IsNullOrWhiteSpace(targetStem))
                        excludeStems.Add(targetStem);

                    BuildSingleFileRuntimeBundle(
                        rtBundle,
                        Path.GetFileNameWithoutExtension(runtimeConfigSourcePath),
                        excludeStems,
                        bundleTempPath,
                        out bundleLength,
                        out bundleSha256);
                }

                var runtimeConfigBytes = Encoding.UTF8.GetBytes(
                    BuildRuntimeConfig(
                        tfmMajor,
                        runtimeConfigSourcePath,
                        selfContained,
                        resolvedRuntime?.BundledVersion,
                        resolvedRuntime?.BundledFrameworkVersions,
                        resolvedRuntime?.CollapseToNetCoreAppOnly == true));
                var runtimeConfigSha256 = SHA256.HashData(runtimeConfigBytes);
                var flags = OverlayHeader.FlagRequired |
                            (settings?.Protection?.AntiDebug == true ? OverlayHeader.FlagAntiDebug : 0u) |
                            (isJitHook ? OverlayHeader.FlagJitHook : 0u) |
                            (selfContained ? OverlayHeader.FlagSelfContained : 0u) |
                            (singleFileBundle ? OverlayHeader.FlagSingleFileBundle : 0u) |
                            (usePolyKdf ? OverlayHeader.FlagPolyKdf : 0u) |
                            (hasNativeVm ? OverlayHeader.FlagNativeVm : 0u);

                byte[] header;
                byte[] ciphertext;
                byte[] overlayPlaintext;
                var bindingHash = ComputeHostBindingHash(stub);
                try
                {
                    if (hostDigestMarker is not null)
                        StampHostDigest(managed, hostDigestMarker, bindingHash);

                    overlayPlaintext = managed;
                    if (isJitHook)
                    {
                        combinedPlaintext = BuildJitTablePayload(managed, methodEncryption!);
                        overlayPlaintext = combinedPlaintext;
                    }
                    else if (effectiveMethodCryptParams is not null)
                    {
                        combinedPlaintext = BuildMethodCryptEnvelopePayload(managed, effectiveMethodCryptParams);
                        overlayPlaintext = combinedPlaintext;
                    }

                    if (hasNativeVm)
                    {
                        var vmBlob = nativeVmPayload!.Serialize();
                        nativeVmWrappedPlaintext = new byte[checked(vmBlob.Length + overlayPlaintext.Length)];
                        Buffer.BlockCopy(vmBlob, 0, nativeVmWrappedPlaintext, 0, vmBlob.Length);
                        Buffer.BlockCopy(overlayPlaintext, 0, nativeVmWrappedPlaintext, vmBlob.Length, overlayPlaintext.Length);
                        CryptographicOperations.ZeroMemory(vmBlob);
                        overlayPlaintext = nativeVmWrappedPlaintext;
                    }

                    if (singleFileBundle)
                    {
                        bundleWrappedPlaintext = PrependBundleRefHeader(overlayPlaintext, bundleLength, bundleSha256!);
                        overlayPlaintext = bundleWrappedPlaintext;
                    }

                    EncryptOverlay(overlayPlaintext, tfmMajor, bindingHash, runtimeConfigSha256, flags, out header, out ciphertext);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bindingHash);
                }

                ExtendMachOLinkEdit(
                    stub,
                    checked((ulong)stub.Length + (ulong)header.Length + (ulong)ciphertext.Length + bundleLength));

                using (var output = File.Create(tempPath))
                {
                    output.Write(stub);
                    output.Write(header);
                    output.Write(ciphertext);
                    if (singleFileBundle)
                    {
                        using var bundleStream = File.OpenRead(bundleTempPath);
                        bundleStream.CopyTo(output);
                    }
                }

                File.WriteAllBytes(runtimeConfigTemp, runtimeConfigBytes);

                SelfContainedRuntimeTransaction? runtimeTx = null;
                try
                {
                    if (!singleFileBundle && !deferRuntimeStaging && resolvedRuntime is { } rtPre)
                    {
                        var stageTargetDir = !string.IsNullOrWhiteSpace(selfContainedOutputDirectory)
                            ? selfContainedOutputDirectory
                            : Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? string.Empty;
                        runtimeTx = StageSelfContainedRuntime(
                            rtPre,
                            stageTargetDir,
                            Path.GetFileNameWithoutExtension(runtimeConfigSourcePath),
                            runtimeExcludeStems ?? [Path.GetFileNameWithoutExtension(targetPath)]);
                    }

                    Publish(tempPath, assemblyPath, targetPath, runtimeConfigTemp, runtimeConfigPath);
                    runtimeTx?.Complete();

                    if (!singleFileBundle && deferRuntimeStaging && resolvedRuntime is { } rtDeferred)
                        deferredRuntime = rtDeferred;
                }
                finally
                {
                    runtimeTx?.Dispose();
                }

                if (!OperatingSystem.IsWindows() && IsPosixRid(rid))
                    TryMakeExecutable(targetPath);

                if (OperatingSystem.IsMacOS() && string.Equals(rid, "osx-arm64", StringComparison.Ordinal))
                    RunMacOsAdHocCodesign(targetPath);

                return targetPath;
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
                TryDelete(bundleTempPath);
                if (bundleWrappedPlaintext is not null)
                    CryptographicOperations.ZeroMemory(bundleWrappedPlaintext);
                if (nativeVmWrappedPlaintext is not null)
                    CryptographicOperations.ZeroMemory(nativeVmWrappedPlaintext);
                if (combinedPlaintext is not null)
                    CryptographicOperations.ZeroMemory(combinedPlaintext);
                CryptographicOperations.ZeroMemory(managed);
            }
        }
        finally
        {
            if (isJitHook)
                methodEncryption!.ClearMasterKey();
        }
    }

    internal static byte[] PrependBundleRefHeader(
        ReadOnlySpan<byte> innerPayload,
        ulong bundleLength,
        ReadOnlySpan<byte> bundleSha256)
    {
        if (bundleSha256.Length != OverlayHeader.HashSize)
            throw new ArgumentException($"Bundle SHA-256 must be {OverlayHeader.HashSize} bytes.", nameof(bundleSha256));
        if (bundleLength < BundleArchive.HeaderSize)
            throw new ArgumentOutOfRangeException(nameof(bundleLength), "Bundle archive is smaller than the OBB1 header.");

        var totalSize = (long)BundleRefHeader.Size + innerPayload.Length;
        if (totalSize > int.MaxValue)
            throw new InvalidOperationException("Single-file bundle overlay payload exceeds supported size.");

        var payload = new byte[(int)totalSize];
        try
        {
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), BundleRefHeader.Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4, 4), BundleRefHeader.Version);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(BundleRefHeader.BundleLengthOffset, 8), bundleLength);
            bundleSha256.CopyTo(payload.AsSpan(BundleRefHeader.BundleSha256Offset, OverlayHeader.HashSize));
            innerPayload.CopyTo(payload.AsSpan(BundleRefHeader.Size));
            return payload;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(payload);
            throw;
        }
    }

    internal static byte[] BuildMethodCryptEnvelopePayload(
        ReadOnlySpan<byte> managed,
        MethodEncryptionBuildParams buildParams)
    {
        var totalSize = (long)MethodCryptEnvelopeSize + managed.Length;
        if (totalSize > int.MaxValue)
            throw new InvalidOperationException("Method-encryption envelope payload exceeds supported size.");

        var payload = new byte[(int)totalSize];
        try
        {
            MethodCryptEnvelopeTag.CopyTo(payload.AsSpan(0, 4));
            buildParams.Magic.CopyTo(payload.AsSpan(4, MethodEncryptionMetadata.MagicLength));
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20, 4), buildParams.TableNonceLo);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(24, 4), buildParams.TableNonceHi);
            buildParams.KeyMask.CopyTo(payload.AsSpan(28, MethodEncryptionMetadata.MasterKeySize));
            managed.CopyTo(payload.AsSpan(MethodCryptEnvelopeSize));
            return payload;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(payload);
            throw;
        }
    }

    private static void StampHostDigest(byte[] managed, byte[] marker, byte[] bindingHash)
    {
        if (marker.Length != AntiTamperMetadata.MagicSize)
            throw new ArgumentException($"Host digest marker must be {AntiTamperMetadata.MagicSize} bytes.", nameof(marker));
        if (bindingHash.Length != OverlayHeader.HashSize)
            throw new ArgumentException($"Host binding hash must be {OverlayHeader.HashSize} bytes.", nameof(bindingHash));

        var foundAt = -1;
        var maxStart = managed.Length - AntiTamperMetadata.HostBlobSize;
        for (var i = 0; i <= maxStart; i++)
        {
            if (!managed.AsSpan(i, marker.Length).SequenceEqual(marker))
                continue;

            if (foundAt >= 0)
                throw new InvalidOperationException("Anti-tamper host digest marker appeared more than once; cannot pin host digest.");

            foundAt = i;
        }

        if (foundAt < 0)
            throw new InvalidOperationException("Anti-tamper host digest blob was not found; cannot pin host digest.");

        bindingHash.AsSpan().CopyTo(managed.AsSpan(foundAt + AntiTamperMetadata.MagicSize, OverlayHeader.HashSize));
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
    private static void Publish(
        string packedTemp,
        string assemblyPath,
        string targetPath,
        string runtimeConfigTemp,
        string runtimeConfigPath)
    {
        if (string.Equals(targetPath, assemblyPath, StringComparison.Ordinal))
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
            return;
        }

        var targetBackup = targetPath + ".obfybak";
        var hadTarget = File.Exists(targetPath);
        try
        {
            if (hadTarget)
                File.Copy(targetPath, targetBackup, overwrite: true);
            File.Move(packedTemp, targetPath, overwrite: true);
            File.Move(runtimeConfigTemp, runtimeConfigPath, overwrite: true);
            TryDelete(assemblyPath);
        }
        catch (Exception ex)
        {
            if (hadTarget)
            {
                TryRestore(targetBackup, targetPath);
            }
            else
            {
                TryDelete(targetPath);
            }

            TryDelete(targetBackup);
            throw new InvalidOperationException(
                $"{ex.GetType().Name}: {ex.Message} The original assembly was restored.",
                ex);
        }

        TryDelete(targetBackup);
    }

    private static void TryMakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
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

    internal static byte[] LoadStub(string rid, string? hostPath = null)
    {
        var normalizedRid = NormalizeRid(rid);
        var resourceName = EmbeddedNameForRid(normalizedRid);

        var explicitPath = !string.IsNullOrWhiteSpace(hostPath) ? hostPath : null;
        var envPath = explicitPath is null ? Environment.GetEnvironmentVariable(HostPathEnvironmentVariable) : null;
        var overridePath = explicitPath ?? (!string.IsNullOrWhiteSpace(envPath) ? envPath : null);
        if (overridePath is not null)
        {
            if (!File.Exists(overridePath))
            {
                var source = explicitPath is not null ? "packing.hostPath" : HostPathEnvironmentVariable;
                throw new InvalidOperationException(
                    $"The native host specified by {source} was not found: {overridePath}");
            }

            return File.ReadAllBytes(overridePath);
        }

        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            var buildHint = IsPosixRid(normalizedRid)
                ? $"Src/Obfy.NativeHost/build.sh --rid {normalizedRid}"
                : $"Src/Obfy.NativeHost/build.ps1 -Rid {normalizedRid}";
            throw new InvalidOperationException(
                $"The native host for '{normalizedRid}' is not embedded in this build. " +
                $"Build it with '{buildHint}' or supply packing.hostPath / {HostPathEnvironmentVariable}.");
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static void RunMacOsAdHocCodesign(string targetPath)
    {
        var psi = new ProcessStartInfo("codesign")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--force");
        psi.ArgumentList.Add("--sign");
        psi.ArgumentList.Add("-");
        psi.ArgumentList.Add(targetPath);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("codesign failed: could not start process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        _ = stdoutTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"codesign failed (exit {process.ExitCode}): {stderr.Trim()}");
        }
    }

    internal static byte[] StripMachOCodeSignature(byte[] stub)
    {
        if (stub.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(stub) != MachOMagic64Le)
            return stub;

        if (stub.Length < 32)
            throw new InvalidOperationException("The native host is not a valid little-endian Mach-O 64-bit binary.");

        var ncmds = BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(16));
        var sizeofcmds = BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(20));
        if (ncmds == 0 || ncmds > 4096 || sizeofcmds > (ulong)(stub.Length - 32))
            throw new InvalidOperationException("The native host Mach-O load commands are out of bounds.");

        var cmdsStart = 32;
        var origSizeOfCmds = (int)sizeofcmds;
        var cmdsEnd = cmdsStart + origSizeOfCmds;
        var consumed = 0u;
        var writePos = cmdsStart;
        var newNcmds = 0u;
        var removedCount = 0;
        var hasTailSig = false;
        uint tailSigDataOff = 0u;
        uint tailSigDataSize = 0u;

        for (uint i = 0; i < ncmds; i++)
        {
            if (sizeofcmds - consumed < 8u)
                throw new InvalidOperationException("The native host Mach-O load command is truncated.");

            var cmdOff = cmdsStart + (int)consumed;
            var cmd = BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(cmdOff));
            var cmdSize = BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(cmdOff + 4));
            if (cmdSize < 8u || cmdSize > sizeofcmds - consumed)
                throw new InvalidOperationException("The native host Mach-O load command size is invalid.");

            if (cmd == MachOLcCodeSignature)
            {
                if (cmdSize < 16u)
                    throw new InvalidOperationException("The native host Mach-O LC_CODE_SIGNATURE command is truncated.");

                var dataOff = BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(cmdOff + 8));
                var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(cmdOff + 12));
                if (!hasTailSig || dataOff >= tailSigDataOff)
                {
                    hasTailSig = true;
                    tailSigDataOff = dataOff;
                    tailSigDataSize = dataSize;
                }
                removedCount++;
            }
            else
            {
                if (writePos != cmdOff)
                    Buffer.BlockCopy(stub, cmdOff, stub, writePos, (int)cmdSize);
                writePos += (int)cmdSize;
                newNcmds++;
            }

            consumed += cmdSize;
        }

        if (removedCount == 0)
            return stub;

        if (writePos < cmdsEnd)
            stub.AsSpan(writePos, cmdsEnd - writePos).Clear();

        var newSizeOfCmds = (uint)(writePos - cmdsStart);
        BinaryPrimitives.WriteUInt32LittleEndian(stub.AsSpan(16), newNcmds);
        BinaryPrimitives.WriteUInt32LittleEndian(stub.AsSpan(20), newSizeOfCmds);

        var hasLinkEdit = TryFindMachOLinkEdit(stub, out var linkEditCmdOff, out var linkEditFileOff, out _);
        var newLength = stub.Length;
        if (hasTailSig &&
            tailSigDataOff >= (ulong)cmdsEnd &&
            (!hasLinkEdit || tailSigDataOff >= linkEditFileOff) &&
            (ulong)tailSigDataOff + tailSigDataSize == (ulong)stub.Length)
        {
            newLength = (int)tailSigDataOff;
        }

        if (newLength != stub.Length)
        {
            var trimmed = new byte[newLength];
            Buffer.BlockCopy(stub, 0, trimmed, 0, newLength);
            stub = trimmed;

            if (hasLinkEdit)
            {
                if (linkEditFileOff > (ulong)stub.Length)
                    throw new InvalidOperationException("The native host Mach-O __LINKEDIT segment is out of bounds.");
                BinaryPrimitives.WriteUInt64LittleEndian(stub.AsSpan(linkEditCmdOff + 48), (ulong)stub.Length - linkEditFileOff);
            }
        }

        return stub;
    }

    internal static void ExtendMachOLinkEdit(byte[] stub, ulong finalFileLength)
    {
        if (stub.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(stub) != MachOMagic64Le)
            return;

        if (!TryFindMachOLinkEdit(stub, out var linkEditCmdOff, out var linkEditFileOff, out _))
            return;

        if (finalFileLength < linkEditFileOff)
            throw new InvalidOperationException("The native host Mach-O __LINKEDIT offset exceeds final file length.");

        var newFileSize = finalFileLength - linkEditFileOff;
        var newVmSize = checked(newFileSize + (MachOLinkEditAlign - 1UL)) & ~(MachOLinkEditAlign - 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(stub.AsSpan(linkEditCmdOff + 32), newVmSize);
        BinaryPrimitives.WriteUInt64LittleEndian(stub.AsSpan(linkEditCmdOff + 48), newFileSize);
    }

    private static bool TryFindMachOLinkEdit(
        ReadOnlySpan<byte> macho,
        out int cmdOff,
        out ulong fileOff,
        out ulong fileSize)
    {
        cmdOff = -1;
        fileOff = 0UL;
        fileSize = 0UL;

        if (macho.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(macho) != MachOMagic64Le)
            return false;

        var ncmds = BinaryPrimitives.ReadUInt32LittleEndian(macho[16..]);
        var sizeofcmds = BinaryPrimitives.ReadUInt32LittleEndian(macho[20..]);
        if (ncmds == 0 || ncmds > 4096 || sizeofcmds > (ulong)(macho.Length - 32))
            throw new InvalidOperationException("The native host Mach-O load commands are out of bounds.");

        var consumed = 0u;
        for (uint i = 0; i < ncmds; i++)
        {
            if (sizeofcmds - consumed < 8u)
                throw new InvalidOperationException("The native host Mach-O load command is truncated.");

            var off = 32 + (int)consumed;
            var cmd = BinaryPrimitives.ReadUInt32LittleEndian(macho[off..]);
            var cmdSize = BinaryPrimitives.ReadUInt32LittleEndian(macho[(off + 4)..]);
            if (cmdSize < 8u || cmdSize > sizeofcmds - consumed)
                throw new InvalidOperationException("The native host Mach-O load command size is invalid.");

            if (cmd == MachOLcSegment64)
            {
                if (cmdSize < 72u)
                    throw new InvalidOperationException("The native host Mach-O LC_SEGMENT_64 command is truncated.");

                if (MachONameEquals(macho.Slice(off + 8, 16), "__LINKEDIT"u8))
                {
                    cmdOff = off;
                    fileOff = BinaryPrimitives.ReadUInt64LittleEndian(macho[(off + 40)..]);
                    fileSize = BinaryPrimitives.ReadUInt64LittleEndian(macho[(off + 48)..]);
                    return true;
                }
            }

            consumed += cmdSize;
        }

        return false;
    }

    internal static void StampStub(byte[] stub, ushort subsystem)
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

        if (stub.Length >= 2 && stub[0] == (byte)'M' && stub[1] == (byte)'Z')
        {
            int subsystemOffset;
            using (var pe = new PEReader(new MemoryStream(stub)))
            {
                // IMAGE_OPTIONAL_HEADER.Subsystem is at offset 68 for both PE32 and PE32+.
                subsystemOffset = pe.PEHeaders.PEHeaderStartOffset + 68;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(stub.AsSpan(subsystemOffset), subsystem);
        }
    }

    internal static byte[] ComputeHostBindingHash(ReadOnlySpan<byte> image)
    {
        if (image.Length >= 2 && image[0] == (byte)'M' && image[1] == (byte)'Z')
            return ComputePeBindingHash(image);

        if (image.Length >= 4 && image[0] == 0x7Fu && image[1] == (byte)'E' && image[2] == (byte)'L' && image[3] == (byte)'F')
            return ComputeElf64BindingHash(image);

        if (image.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(image) == MachOMagic64Le)
            return ComputeMachO64BindingHash(image);

        throw new InvalidOperationException(
            "The native host has an unrecognized binary format (expected PE32+, ELF64, or Mach-O 64-bit).");
    }

    private static byte[] ComputePeBindingHash(ReadOnlySpan<byte> pe)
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

        var foundText = false;
        var foundRdata = false;
        var foundPdata = false;
        var foundRsrc = false;
        Span<(int Offset, int Size)> ranges = stackalloc (int, int)[4];
        var rangeCount = 0;

        for (var i = 0; i < numberOfSections; i++)
        {
            var s = (int)(sectionTableOffset + (long)i * sectionSize);
            var name = pe.Slice(s, 8);
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe[(s + 16)..]);
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe[(s + 20)..]);

            if (name.SequenceEqual(".text\0\0\0"u8) && !foundText)
            {
                if (rawSize == 0 || (ulong)rawPtr + rawSize > (ulong)pe.Length || rawPtr > int.MaxValue || rawSize > int.MaxValue)
                    throw new InvalidOperationException("The native host .text section is invalid.");
                foundText = true;
                ranges[rangeCount++] = ((int)rawPtr, (int)rawSize);
            }
            else if (name.SequenceEqual(".rdata\0\0"u8) && !foundRdata)
            {
                foundRdata = true;
                if (rawSize > 0)
                {
                    if ((ulong)rawPtr + rawSize > (ulong)pe.Length || rawPtr > int.MaxValue || rawSize > int.MaxValue)
                        throw new InvalidOperationException("The native host .rdata section is invalid.");
                    ranges[rangeCount++] = ((int)rawPtr, (int)rawSize);
                }
            }
            else if (name.SequenceEqual(".pdata\0\0"u8) && !foundPdata)
            {
                foundPdata = true;
                if (rawSize > 0)
                {
                    if ((ulong)rawPtr + rawSize > (ulong)pe.Length || rawPtr > int.MaxValue || rawSize > int.MaxValue)
                        throw new InvalidOperationException("The native host .pdata section is invalid.");
                    ranges[rangeCount++] = ((int)rawPtr, (int)rawSize);
                }
            }
            else if (name.SequenceEqual(".rsrc\0\0\0"u8) && !foundRsrc)
            {
                if (rawSize == 0 || (ulong)rawPtr + rawSize > (ulong)pe.Length || rawPtr > int.MaxValue || rawSize > int.MaxValue)
                    throw new InvalidOperationException("The native host .rsrc section is invalid.");
                foundRsrc = true;
                ranges[rangeCount++] = ((int)rawPtr, (int)rawSize);
            }
        }

        if (!foundText || !foundRsrc)
            throw new InvalidOperationException("The native host is missing required .text or .rsrc sections.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var r = 0; r < rangeCount; r++)
            sha.AppendData(pe.Slice(ranges[r].Offset, ranges[r].Size));
        return sha.GetHashAndReset();
    }

    private static byte[] ComputeElf64BindingHash(ReadOnlySpan<byte> elf)
    {
        if (elf.Length < 64 ||
            elf[0] != 0x7Fu || elf[1] != (byte)'E' || elf[2] != (byte)'L' || elf[3] != (byte)'F' ||
            elf[4] != 2 || elf[5] != 1)
        {
            throw new InvalidOperationException("The native host is not a valid little-endian ELF64 binary.");
        }

        var shOff = BinaryPrimitives.ReadUInt64LittleEndian(elf[40..]);
        var shEntSize = BinaryPrimitives.ReadUInt16LittleEndian(elf[58..]);
        var shNum = BinaryPrimitives.ReadUInt16LittleEndian(elf[60..]);
        var shStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(elf[62..]);

        if (shEntSize < 64 || shNum == 0 || shNum > 4096 || shStrNdx >= shNum ||
            shOff > (ulong)elf.Length || (ulong)shNum * shEntSize > (ulong)elf.Length - shOff)
        {
            throw new InvalidOperationException("The native host ELF64 section table is out of bounds.");
        }

        var strShOff = (int)(shOff + (ulong)shStrNdx * shEntSize);
        var strTabOff = BinaryPrimitives.ReadUInt64LittleEndian(elf[(strShOff + 24)..]);
        var strTabSize = BinaryPrimitives.ReadUInt64LittleEndian(elf[(strShOff + 32)..]);
        if (strTabSize == 0 || strTabSize > 16UL * 1024UL * 1024UL ||
            strTabOff > (ulong)elf.Length || strTabSize > (ulong)elf.Length - strTabOff)
        {
            throw new InvalidOperationException("The native host ELF64 section string table is out of bounds.");
        }

        var strTab = elf.Slice((int)strTabOff, (int)strTabSize);
        var foundText = false;
        var foundRodata = false;
        var foundDataRelRo = false;
        var foundInitArray = false;
        Span<(int Offset, int Size)> ranges = stackalloc (int, int)[4];
        var rangeCount = 0;

        for (var i = 0; i < shNum; i++)
        {
            var s = (int)(shOff + (ulong)i * shEntSize);
            var shName = BinaryPrimitives.ReadUInt32LittleEndian(elf[s..]);
            var shType = BinaryPrimitives.ReadUInt32LittleEndian(elf[(s + 4)..]);
            var secOff = BinaryPrimitives.ReadUInt64LittleEndian(elf[(s + 24)..]);
            var secSize = BinaryPrimitives.ReadUInt64LittleEndian(elf[(s + 32)..]);

            if (shType == 8u || shName >= (uint)strTab.Length) // SHT_NOBITS
                continue;

            var tail = strTab[(int)shName..];
            var nul = tail.IndexOf((byte)0);
            if (nul < 0)
                continue;

            var name = tail[..nul];
            if (!foundText && name.SequenceEqual(".text"u8))
            {
                if (secSize == 0 || secOff > (ulong)elf.Length || secSize > (ulong)elf.Length - secOff ||
                    secOff > int.MaxValue || secSize > int.MaxValue)
                {
                    throw new InvalidOperationException("The native host ELF64 .text section is invalid.");
                }
                foundText = true;
                ranges[rangeCount++] = ((int)secOff, (int)secSize);
            }
            else if (!foundRodata && name.SequenceEqual(".rodata"u8))
            {
                if (secSize == 0 || secOff > (ulong)elf.Length || secSize > (ulong)elf.Length - secOff ||
                    secOff > int.MaxValue || secSize > int.MaxValue)
                {
                    throw new InvalidOperationException("The native host ELF64 .rodata section is invalid.");
                }
                foundRodata = true;
                ranges[rangeCount++] = ((int)secOff, (int)secSize);
            }
            else if (!foundDataRelRo && name.SequenceEqual(".data.rel.ro"u8))
            {
                foundDataRelRo = true;
                if (secSize > 0)
                {
                    if (secOff > (ulong)elf.Length || secSize > (ulong)elf.Length - secOff ||
                        secOff > int.MaxValue || secSize > int.MaxValue)
                    {
                        throw new InvalidOperationException("The native host ELF64 .data.rel.ro section is invalid.");
                    }
                    ranges[rangeCount++] = ((int)secOff, (int)secSize);
                }
            }
            else if (!foundInitArray && name.SequenceEqual(".init_array"u8))
            {
                foundInitArray = true;
                if (secSize > 0)
                {
                    if (secOff > (ulong)elf.Length || secSize > (ulong)elf.Length - secOff ||
                        secOff > int.MaxValue || secSize > int.MaxValue)
                    {
                        throw new InvalidOperationException("The native host ELF64 .init_array section is invalid.");
                    }
                    ranges[rangeCount++] = ((int)secOff, (int)secSize);
                }
            }
        }

        if (!foundText || !foundRodata)
            throw new InvalidOperationException("The native host ELF64 binary is missing required .text or .rodata sections.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var r = 0; r < rangeCount; r++)
            sha.AppendData(elf.Slice(ranges[r].Offset, ranges[r].Size));
        return sha.GetHashAndReset();
    }

    private static byte[] ComputeMachO64BindingHash(ReadOnlySpan<byte> macho)
    {
        if (macho.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(macho) != MachOMagic64Le)
            throw new InvalidOperationException("The native host is not a valid little-endian Mach-O 64-bit binary.");

        var ncmds = BinaryPrimitives.ReadUInt32LittleEndian(macho[16..]);
        var sizeofcmds = BinaryPrimitives.ReadUInt32LittleEndian(macho[20..]);
        if (ncmds == 0 || ncmds > 4096 || sizeofcmds > (ulong)(macho.Length - 32))
            throw new InvalidOperationException("The native host Mach-O load commands are out of bounds.");

        var consumed = 0u;
        var foundText = false;
        var foundTextConst = false;
        var foundDataConst = false;
        var foundModInitFunc = false;
        Span<(int Offset, int Size)> ranges = stackalloc (int, int)[4];
        var rangeCount = 0;

        for (uint i = 0; i < ncmds; i++)
        {
            if (sizeofcmds - consumed < 8u)
                throw new InvalidOperationException("The native host Mach-O load command is truncated.");

            var cmdOff = 32 + (int)consumed;
            var cmd = BinaryPrimitives.ReadUInt32LittleEndian(macho[cmdOff..]);
            var cmdSize = BinaryPrimitives.ReadUInt32LittleEndian(macho[(cmdOff + 4)..]);
            if (cmdSize < 8u || cmdSize > sizeofcmds - consumed)
                throw new InvalidOperationException("The native host Mach-O load command size is invalid.");

            if (cmd == MachOLcSegment64)
            {
                if (cmdSize < 72u)
                    throw new InvalidOperationException("The native host Mach-O LC_SEGMENT_64 command is truncated.");

                var nsects = BinaryPrimitives.ReadUInt32LittleEndian(macho[(cmdOff + 64)..]);
                if ((ulong)nsects > ((ulong)cmdSize - 72UL) / 80UL)
                    throw new InvalidOperationException("The native host Mach-O section count is out of bounds.");

                if (MachONameEquals(macho.Slice(cmdOff + 8, 16), "__TEXT"u8))
                {
                    for (uint s = 0; s < nsects; s++)
                    {
                        var secOff = cmdOff + 72 + (int)(s * 80u);
                        var secSize = BinaryPrimitives.ReadUInt64LittleEndian(macho[(secOff + 40)..]);
                        var secFileOff = BinaryPrimitives.ReadUInt32LittleEndian(macho[(secOff + 48)..]);

                        if (!foundText && MachONameEquals(macho.Slice(secOff, 16), "__text"u8))
                        {
                            if (secSize == 0 || secFileOff > (ulong)macho.Length || secSize > (ulong)macho.Length - secFileOff ||
                                secFileOff > int.MaxValue || secSize > int.MaxValue)
                            {
                                throw new InvalidOperationException("The native host Mach-O __TEXT,__text section is invalid.");
                            }
                            foundText = true;
                            ranges[rangeCount++] = ((int)secFileOff, (int)secSize);
                        }
                        else if (!foundTextConst && MachONameEquals(macho.Slice(secOff, 16), "__const"u8))
                        {
                            foundTextConst = true;
                            if (secSize > 0)
                            {
                                if (secFileOff > (ulong)macho.Length || secSize > (ulong)macho.Length - secFileOff ||
                                    secFileOff > int.MaxValue || secSize > int.MaxValue)
                                {
                                    throw new InvalidOperationException("The native host Mach-O __TEXT,__const section is invalid.");
                                }
                                ranges[rangeCount++] = ((int)secFileOff, (int)secSize);
                            }
                        }
                    }
                }
                else if (MachONameEquals(macho.Slice(cmdOff + 8, 16), "__DATA_CONST"u8))
                {
                    for (uint s = 0; s < nsects; s++)
                    {
                        var secOff = cmdOff + 72 + (int)(s * 80u);
                        var secSize = BinaryPrimitives.ReadUInt64LittleEndian(macho[(secOff + 40)..]);
                        var secFileOff = BinaryPrimitives.ReadUInt32LittleEndian(macho[(secOff + 48)..]);

                        if (!foundDataConst && MachONameEquals(macho.Slice(secOff, 16), "__const"u8))
                        {
                            foundDataConst = true;
                            if (secSize > 0)
                            {
                                if (secFileOff > (ulong)macho.Length || secSize > (ulong)macho.Length - secFileOff ||
                                    secFileOff > int.MaxValue || secSize > int.MaxValue)
                                {
                                    throw new InvalidOperationException("The native host Mach-O __DATA_CONST,__const section is invalid.");
                                }
                                ranges[rangeCount++] = ((int)secFileOff, (int)secSize);
                            }
                        }
                        else if (!foundModInitFunc && MachONameEquals(macho.Slice(secOff, 16), "__mod_init_func"u8))
                        {
                            foundModInitFunc = true;
                            if (secSize > 0)
                            {
                                if (secFileOff > (ulong)macho.Length || secSize > (ulong)macho.Length - secFileOff ||
                                    secFileOff > int.MaxValue || secSize > int.MaxValue)
                                {
                                    throw new InvalidOperationException("The native host Mach-O __DATA_CONST,__mod_init_func section is invalid.");
                                }
                                ranges[rangeCount++] = ((int)secFileOff, (int)secSize);
                            }
                        }
                    }
                }
            }

            consumed += cmdSize;
        }

        if (!foundText)
            throw new InvalidOperationException("The native host Mach-O binary is missing the required __TEXT,__text section.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var r = 0; r < rangeCount; r++)
            sha.AppendData(macho.Slice(ranges[r].Offset, ranges[r].Size));
        return sha.GetHashAndReset();
    }

    private static bool MachONameEquals(ReadOnlySpan<byte> field, ReadOnlySpan<byte> expected) =>
        expected.Length < field.Length &&
        field[..expected.Length].SequenceEqual(expected) &&
        field[expected.Length] == 0;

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
        var usePolyKdf = (flags & OverlayHeader.FlagPolyKdf) != 0;
        byte[]? polyProgram = null;
        try
        {
            if (usePolyKdf)
            {
                polyProgram = RandomNumberGenerator.GetBytes(OverlayHeader.PolyKdfSize);
                var mask = EvaluatePolyKdfMask(shareA, nonce, bindingHash, polyProgram);
                try
                {
                    for (var i = 0; i < OverlayHeader.KeySize; i++)
                        shareB[i] = (byte)(key[i] ^ mask[i]);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(mask);
                }
            }
            else
            {
                for (var i = 0; i < OverlayHeader.KeySize; i++)
                    shareB[i] = (byte)(key[i] ^ shareA[i] ^ nonce[i % OverlayHeader.NonceSize] ^ bindingHash[i]);
            }

            ciphertext = new byte[plaintext.Length];
            var baseHeader = BuildHeader((uint)ciphertext.Length, nonce, shareA, shareB, tfmMajor, runtimeConfigSha256, flags);

            if (usePolyKdf)
            {
                var aad = new byte[OverlayHeader.AadSize + OverlayHeader.PolyKdfSize];
                Buffer.BlockCopy(baseHeader, 0, aad, 0, OverlayHeader.AadSize);
                Buffer.BlockCopy(polyProgram!, 0, aad, OverlayHeader.AadSize, OverlayHeader.PolyKdfSize);

                using var aes = new AesGcm(key, OverlayHeader.TagSize);
                aes.Encrypt(
                    nonce,
                    plaintext,
                    ciphertext,
                    baseHeader.AsSpan(OverlayHeader.TagOffset, OverlayHeader.TagSize),
                    aad);

                header = new byte[OverlayHeader.Size + OverlayHeader.PolyKdfSize];
                Buffer.BlockCopy(baseHeader, 0, header, 0, OverlayHeader.Size);
                Buffer.BlockCopy(polyProgram!, 0, header, OverlayHeader.Size, OverlayHeader.PolyKdfSize);
            }
            else
            {
                header = baseHeader;
                using var aes = new AesGcm(key, OverlayHeader.TagSize);
                aes.Encrypt(
                    nonce,
                    plaintext,
                    ciphertext,
                    header.AsSpan(OverlayHeader.TagOffset, OverlayHeader.TagSize),
                    header.AsSpan(0, OverlayHeader.AadSize));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(shareA);
            CryptographicOperations.ZeroMemory(shareB);
            if (polyProgram is not null)
                CryptographicOperations.ZeroMemory(polyProgram);
        }
    }

    internal static byte[] EvaluatePolyKdfMask(
        ReadOnlySpan<byte> shareA,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> bindingHash,
        ReadOnlySpan<byte> program)
    {
        if (shareA.Length != OverlayHeader.KeySize)
            throw new ArgumentException($"shareA must be {OverlayHeader.KeySize} bytes.", nameof(shareA));
        if (nonce.Length != OverlayHeader.NonceSize)
            throw new ArgumentException($"nonce must be {OverlayHeader.NonceSize} bytes.", nameof(nonce));
        if (bindingHash.Length != OverlayHeader.HashSize)
            throw new ArgumentException($"bindingHash must be {OverlayHeader.HashSize} bytes.", nameof(bindingHash));
        if (program.Length != OverlayHeader.PolyKdfSize)
            throw new ArgumentException($"program must be {OverlayHeader.PolyKdfSize} bytes.", nameof(program));

        Span<byte> seedBytes = stackalloc byte[OverlayHeader.KeySize];
        for (var i = 0; i < OverlayHeader.KeySize; i++)
            seedBytes[i] = (byte)(shareA[i] ^ nonce[i % OverlayHeader.NonceSize] ^ bindingHash[i]);

        Span<uint> state = stackalloc uint[8];
        for (var i = 0; i < 8; i++)
            state[i] = BinaryPrimitives.ReadUInt32LittleEndian(seedBytes.Slice(i * 4, 4));

        for (var i = 0; i < OverlayHeader.PolyKdfOps; i++)
        {
            var op = program[i * 4 + 0] & 7;
            var d = program[i * 4 + 1] & 7;
            var s = program[i * 4 + 2] & 7;
            var imm = program[i * 4 + 3];
            unchecked
            {
                switch (op)
                {
                    case 0:
                        state[d] = state[d] + state[s] + ((uint)imm * 0x9E3779B9u);
                        break;
                    case 1:
                        state[d] = state[d] - state[s] - ((uint)imm * 0x85EBCA6Bu);
                        break;
                    case 2:
                        state[d] ^= System.Numerics.BitOperations.RotateLeft(state[s], (imm & 31) | 1);
                        break;
                    case 3:
                        state[d] = System.Numerics.BitOperations.RotateLeft(state[d], (imm & 31) | 1) ^ imm;
                        break;
                    case 4:
                        state[d] *= (((uint)(imm | 1) * 0x01000193u) | 1u);
                        break;
                    case 5:
                        state[d] ^= (state[s] >> ((imm & 15) + 1)) ^ (state[d] << ((imm & 7) + 1));
                        break;
                    case 6:
                    {
                        var v = state[d];
                        static byte SboxByte(byte x, byte k)
                        {
                            var a = (byte)(x * 0xB5 + 0x63);
                            return (byte)(((a << 3) | (a >> 5)) ^ k);
                        }

                        var b0 = SboxByte((byte)(v & 0xFFu), imm);
                        var b1 = SboxByte((byte)((v >> 8) & 0xFFu), imm);
                        var b2 = SboxByte((byte)((v >> 16) & 0xFFu), imm);
                        var b3 = SboxByte((byte)((v >> 24) & 0xFFu), imm);
                        state[d] = (uint)b0 | ((uint)b1 << 8) | ((uint)b2 << 16) | ((uint)b3 << 24);
                        break;
                    }
                    default:
                        state[d] = (state[d] + System.Numerics.BitOperations.RotateLeft(state[s], 13)) ^ 0x517CC1B7u ^ ((uint)imm << 24);
                        break;
                }
            }
        }

        Span<byte> hashIn = stackalloc byte[OverlayHeader.KeySize + OverlayHeader.NonceSize];
        for (var i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(hashIn.Slice(i * 4, 4), state[i]);
        nonce.CopyTo(hashIn.Slice(OverlayHeader.KeySize, OverlayHeader.NonceSize));

        var mask = SHA256.HashData(hashIn);
        CryptographicOperations.ZeroMemory(seedBytes);
        CryptographicOperations.ZeroMemory(hashIn);
        return mask;
    }

    internal static byte[] DeriveKeyPoly(
        ReadOnlySpan<byte> shareA,
        ReadOnlySpan<byte> shareB,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> bindingHash,
        ReadOnlySpan<byte> program)
    {
        var mask = EvaluatePolyKdfMask(shareA, nonce, bindingHash, program);
        var key = new byte[OverlayHeader.KeySize];
        try
        {
            for (var i = 0; i < OverlayHeader.KeySize; i++)
                key[i] = (byte)(shareB[i] ^ mask[i]);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mask);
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

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[OverlayHeader.FlagsOffset..]);
        var nonce = header.Slice(OverlayHeader.NonceOffset, OverlayHeader.NonceSize);
        var shareA = header.Slice(OverlayHeader.KeyShareAOffset, OverlayHeader.KeySize);
        var shareB = header.Slice(OverlayHeader.KeyShareBOffset, OverlayHeader.KeySize);
        if ((flags & OverlayHeader.FlagPolyKdf) != 0)
        {
            if (header.Length < OverlayHeader.Size + OverlayHeader.PolyKdfSize)
                throw new ArgumentException("Header with FlagPolyKdf must include the 64-byte key-schedule program.", nameof(header));
            var effBinding = bindingHash.IsEmpty ? new byte[OverlayHeader.HashSize] : bindingHash;
            return DeriveKeyPoly(shareA, shareB, nonce, effBinding, header.Slice(OverlayHeader.Size, OverlayHeader.PolyKdfSize));
        }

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

    internal static SelfContainedRuntimeInfo ResolveSelfContainedRuntimeRoot(
        string? explicitRuntimeRoot,
        string inputAssemblyPath,
        string rid)
    {
        var hostfxrName = HostfxrFileNameForRid(rid);
        if (!string.IsNullOrWhiteSpace(explicitRuntimeRoot))
        {
            var fullExplicit = Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitRuntimeRoot.Trim()));
            if (!Directory.Exists(fullExplicit))
            {
                throw new InvalidOperationException(
                    $"The self-contained runtime root specified by packing.runtimeRoot was not found: {explicitRuntimeRoot}");
            }

            if (TryInspectSelfContainedRoot(fullExplicit, hostfxrName, inputAssemblyPath, rid, out var explicitInfo))
                return explicitInfo;

            throw new InvalidOperationException(
                $"The directory specified by packing.runtimeRoot does not contain a valid self-contained runtime " +
                $"(expected '{hostfxrName}' or 'host/fxr' + 'shared/Microsoft.NETCore.App'): {fullExplicit}");
        }

        var inputDir = Path.GetDirectoryName(Path.GetFullPath(inputAssemblyPath));
        if (!string.IsNullOrEmpty(inputDir))
        {
            if (TryInspectSelfContainedRoot(inputDir, hostfxrName, inputAssemblyPath, rid, out var adjacentInfo))
                return adjacentInfo;

            var runtimeSubdir = Path.Combine(inputDir, "runtime");
            if (TryInspectSelfContainedRoot(runtimeSubdir, hostfxrName, inputAssemblyPath, rid, out var subdirInfo))
                return subdirInfo;
        }

        throw new InvalidOperationException(
            $"Self-contained packing requires a bundled .NET runtime ('{hostfxrName}' or 'host/fxr' + 'shared/Microsoft.NETCore.App'), " +
            $"but none was found adjacent to '{inputAssemblyPath}' or in its 'runtime' subdirectory. " +
            "Publish the app with '--self-contained true' first or set packing.runtimeRoot.");
    }

    internal static bool HasLocalSelfContainedRuntime(string packedOutputPath, string? rid)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(packedOutputPath))
                return false;

            var outDir = Path.GetDirectoryName(Path.GetFullPath(packedOutputPath));
            if (string.IsNullOrEmpty(outDir))
                return false;

            var normalizedRid = NormalizeRid(rid);
            var hostfxrName = HostfxrFileNameForRid(normalizedRid);
            return TryInspectSelfContainedRoot(Path.Combine(outDir, "runtime"), hostfxrName, packedOutputPath, normalizedRid, out _) ||
                   TryInspectSelfContainedRoot(outDir, hostfxrName, packedOutputPath, normalizedRid, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static (string? Version, string? HostFxrPath) TryProbeSelfContainedRuntimeForCache(
        string? inputAssemblyPath,
        string? runtimeRoot,
        string? rid)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(runtimeRoot) && string.IsNullOrWhiteSpace(inputAssemblyPath))
                return (null, null);

            var normalizedRid = NormalizeRid(rid);
            var hostfxrName = HostfxrFileNameForRid(normalizedRid);
            var probeInput = inputAssemblyPath ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(runtimeRoot))
            {
                var fullExplicit = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeRoot.Trim()));
                return TryInspectSelfContainedRoot(fullExplicit, hostfxrName, probeInput, normalizedRid, out var explicitInfo)
                    ? (explicitInfo.BundledVersion, FindHostFxrPath(explicitInfo))
                    : (null, null);
            }

            var inputDir = Path.GetDirectoryName(Path.GetFullPath(probeInput));
            if (string.IsNullOrEmpty(inputDir))
                return (null, null);

            if (TryInspectSelfContainedRoot(inputDir, hostfxrName, probeInput, normalizedRid, out var adjacentInfo))
                return (adjacentInfo.BundledVersion, FindHostFxrPath(adjacentInfo));

            if (TryInspectSelfContainedRoot(Path.Combine(inputDir, "runtime"), hostfxrName, probeInput, normalizedRid, out var subdirInfo))
                return (subdirInfo.BundledVersion, FindHostFxrPath(subdirInfo));

            return (null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private static string? FindHostFxrPath(SelfContainedRuntimeInfo info)
    {
        if (info.IsFlat)
        {
            var flat = Path.Combine(info.SourceRoot, info.HostfxrFileName);
            return File.Exists(flat) ? flat : null;
        }

        var fxrRoot = Path.Combine(info.SourceRoot, "host", "fxr");
        var fxrVer = FindHighestVersionSubdir(fxrRoot, requiredFile: info.HostfxrFileName);
        return fxrVer is not null ? Path.Combine(fxrRoot, fxrVer, info.HostfxrFileName) : null;
    }

    private static bool TryInspectSelfContainedRoot(
        string directory,
        string hostfxrName,
        string inputAssemblyPath,
        string rid,
        out SelfContainedRuntimeInfo info)
    {
        info = default;
        if (!Directory.Exists(directory))
            return false;

        var normalizedRid = NormalizeRid(rid);
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (File.Exists(Path.Combine(fullDir, hostfxrName)))
        {
            var inputStem = !string.IsNullOrWhiteSpace(inputAssemblyPath)
                ? Path.GetFileNameWithoutExtension(inputAssemblyPath)
                : null;
            var packs = ReadFlatRuntimePacks(fullDir, inputStem, normalizedRid);
            if (packs.Count > 0)
            {
                var fwVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pack in packs)
                    fwVersions[pack.FrameworkName] = pack.Version;
                var coreVer = fwVersions.TryGetValue("Microsoft.NETCore.App", out var cv) ? cv : packs[0].Version;
                info = new SelfContainedRuntimeInfo(
                    fullDir,
                    coreVer,
                    IsFlat: true,
                    hostfxrName,
                    normalizedRid,
                    fwVersions,
                    CollapseToNetCoreAppOnly: false);
                return true;
            }

            var flatVer = DetectBundledNetCoreVersion(fullDir, isFlat: true, hostfxrName, inputAssemblyPath);
            info = new SelfContainedRuntimeInfo(
                fullDir,
                flatVer,
                IsFlat: true,
                hostfxrName,
                normalizedRid,
                BundledFrameworkVersions: null,
                CollapseToNetCoreAppOnly: true);
            return true;
        }

        var fxrRoot = Path.Combine(fullDir, "host", "fxr");
        var sharedRoot = Path.Combine(fullDir, "shared");
        var coreSharedRoot = Path.Combine(sharedRoot, "Microsoft.NETCore.App");
        if (Directory.Exists(fxrRoot) &&
            Directory.Exists(coreSharedRoot) &&
            FindHighestVersionSubdir(fxrRoot, requiredFile: hostfxrName) is not null &&
            FindHighestVersionSubdir(coreSharedRoot, requiredFile: null) is not null)
        {
            var fwVersions = ReadStandardFrameworkVersions(sharedRoot);
            var stdVer = fwVersions.TryGetValue("Microsoft.NETCore.App", out var sv)
                ? sv
                : DetectBundledNetCoreVersion(fullDir, isFlat: false, hostfxrName, inputAssemblyPath);
            info = new SelfContainedRuntimeInfo(
                fullDir,
                stdVer,
                IsFlat: false,
                hostfxrName,
                normalizedRid,
                fwVersions.Count > 0 ? fwVersions : null,
                CollapseToNetCoreAppOnly: false);
            return true;
        }

        return false;
    }

    private static Dictionary<string, string> ReadStandardFrameworkVersions(string sharedRoot)
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(sharedRoot))
            {
                var name = Path.GetFileName(dir);
                var ver = FindHighestVersionSubdir(dir, requiredFile: null);
                if (!string.IsNullOrEmpty(name) && ver is not null)
                    versions[name] = ver;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return versions;
    }

    private static string? DetectBundledNetCoreVersion(
        string rootDir,
        bool isFlat,
        string hostfxrName,
        string inputAssemblyPath)
    {
        if (!isFlat)
        {
            var sharedVer = FindHighestVersionSubdir(Path.Combine(rootDir, "shared", "Microsoft.NETCore.App"), requiredFile: null);
            return sharedVer ?? FindHighestVersionSubdir(Path.Combine(rootDir, "host", "fxr"), requiredFile: hostfxrName);
        }

        var inputStem = !string.IsNullOrWhiteSpace(inputAssemblyPath)
            ? Path.GetFileNameWithoutExtension(inputAssemblyPath)
            : null;
        var rcCandidates = new List<string>();
        if (!string.IsNullOrEmpty(inputStem))
            rcCandidates.Add(Path.Combine(rootDir, inputStem + ".runtimeconfig.json"));
        if (!string.IsNullOrWhiteSpace(inputAssemblyPath))
        {
            var sourceRc = Path.ChangeExtension(inputAssemblyPath, ".runtimeconfig.json");
            if (!string.IsNullOrEmpty(sourceRc))
                rcCandidates.Add(sourceRc);
        }
        try
        {
            rcCandidates.AddRange(Directory.GetFiles(rootDir, "*.runtimeconfig.json").OrderBy(static p => p, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (var rcPath in rcCandidates)
        {
            if (TryReadIncludedNetCoreVersion(rcPath, out var ver))
                return ver;
        }

        var depsCandidates = new List<string>();
        if (!string.IsNullOrEmpty(inputStem))
            depsCandidates.Add(Path.Combine(rootDir, inputStem + ".deps.json"));
        try
        {
            depsCandidates.AddRange(Directory.GetFiles(rootDir, "*.deps.json").OrderBy(static p => p, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (var depsPath in depsCandidates)
        {
            if (TryReadNetCoreVersionFromDeps(depsPath, out var ver))
                return ver;
        }

        foreach (var binary in new[] { "System.Private.CoreLib.dll", hostfxrName })
        {
            var ver = TryReadFileProductVersion(Path.Combine(rootDir, binary));
            if (ver is not null)
                return ver;
        }

        return null;
    }

    private static string? FindHighestVersionSubdir(string parentDir, string? requiredFile)
    {
        if (!Directory.Exists(parentDir))
            return null;

        string? bestName = null;
        ParsedSemVer bestVer = default;
        foreach (var dir in Directory.EnumerateDirectories(parentDir))
        {
            var name = Path.GetFileName(dir);
            if (!TryParseSemVer(name, out var ver))
                continue;
            if (requiredFile is not null && !File.Exists(Path.Combine(dir, requiredFile)))
                continue;
            if (bestName is null || CompareSemVer(ver, bestVer) > 0)
            {
                bestName = name;
                bestVer = ver;
            }
        }

        return bestName;
    }

    private static bool TryReadIncludedNetCoreVersion(string runtimeConfigPath, out string? version)
    {
        version = null;
        if (!File.Exists(runtimeConfigPath))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
            if (!doc.RootElement.TryGetProperty("runtimeOptions", out var opts))
                return false;
            if (opts.TryGetProperty("includedFrameworks", out var included) && included.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in included.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("name", out var nameEl) &&
                        string.Equals(nameEl.GetString(), "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) &&
                        item.TryGetProperty("version", out var verEl))
                    {
                        var v = verEl.GetString();
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            version = v.Trim();
                            return true;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static bool TryReadNetCoreVersionFromDeps(string depsPath, out string? version)
    {
        version = null;
        if (!File.Exists(depsPath))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(depsPath));
            if (!doc.RootElement.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var lib in target.Value.EnumerateObject())
                {
                    const string prefix = "runtimepack.Microsoft.NETCore.App.Runtime.";
                    if (!lib.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var slash = lib.Name.LastIndexOf('/');
                    if (slash > 0 && slash + 1 < lib.Name.Length)
                    {
                        var v = lib.Name[(slash + 1)..].Trim();
                        if (TryParseSemVer(v, out _))
                        {
                            version = v;
                            return true;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static string? TryReadFileProductVersion(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var product = FileVersionInfo.GetVersionInfo(path).ProductVersion;
            if (string.IsNullOrWhiteSpace(product))
                return null;
            var plus = product.IndexOf('+');
            var clean = (plus >= 0 ? product[..plus] : product).Trim();
            return TryParseSemVer(clean, out _) ? clean : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private readonly record struct ParsedSemVer(uint Major, uint Minor, uint Patch, bool IsStable, string Prerelease);

    private static bool TryParseSemVer(string? text, out ParsedSemVer version)
    {
        version = default;
        if (string.IsNullOrEmpty(text))
            return false;

        var dash = text.IndexOf('-');
        var core = dash >= 0 ? text[..dash] : text;
        var pre = dash >= 0 ? text[(dash + 1)..] : string.Empty;
        if (dash >= 0 && pre.Length == 0)
            return false;

        var parts = core.Split('.');
        if (parts.Length != 3 ||
            !uint.TryParse(parts[0], out var major) ||
            !uint.TryParse(parts[1], out var minor) ||
            !uint.TryParse(parts[2], out var patch))
        {
            return false;
        }

        version = new ParsedSemVer(major, minor, patch, dash < 0, pre);
        return true;
    }

    private static int CompareSemVer(ParsedSemVer a, ParsedSemVer b)
    {
        var cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        cmp = a.Patch.CompareTo(b.Patch);
        if (cmp != 0) return cmp;
        cmp = a.IsStable.CompareTo(b.IsStable);
        if (cmp != 0) return cmp;
        return string.CompareOrdinal(a.Prerelease, b.Prerelease);
    }

    private sealed record FlatRuntimePackInfo(
        string FrameworkName,
        string Version,
        string AssetRid,
        string RuntimeTargetName,
        string FrameworkKey,
        Dictionary<string, string> RuntimeAssets,
        Dictionary<string, string> NativeAssets);

    /// <summary>
    /// Stages a self-contained runtime into <c>&lt;targetDir&gt;/runtime/</c> using standard
    /// <c>dotnet_root</c> layout (<c>host/fxr/&lt;ver&gt;/hostfxr</c> +
    /// <c>shared/&lt;Framework&gt;/&lt;ver&gt;/</c>), which <c>hostfxr_initialize_for_runtime_config</c>
    /// supports without dropping any managed payload to disk. Returns a two-phase
    /// <see cref="SelfContainedRuntimeTransaction"/>: any pre-existing <c>runtime/</c> is moved aside
    /// to <c>.obfy-rt-old-&lt;guid&gt;</c> and kept until <see cref="SelfContainedRuntimeTransaction.Complete"/>
    /// is called; disposing an uncompleted transaction restores the previous <c>runtime/</c>.
    /// No-ops when <paramref name="runtime"/> is already a standard <c>dotnet_root</c> at
    /// <paramref name="targetDir"/> or <c>&lt;targetDir&gt;/runtime</c>.
    /// </summary>
    internal static SelfContainedRuntimeTransaction StageSelfContainedRuntime(
        SelfContainedRuntimeInfo runtime,
        string targetDir,
        string? inputStem,
        IReadOnlyCollection<string>? additionalExcludeStems = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtime.SourceRoot));
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir));
        var fullTargetRuntime = Path.Combine(fullTarget, "runtime");

        if (!runtime.IsFlat &&
            (string.Equals(fullSource, fullTarget, comparison) ||
             string.Equals(fullSource, fullTargetRuntime, comparison)))
        {
            return SelfContainedRuntimeTransaction.NoOp;
        }

        Directory.CreateDirectory(fullTarget);
        var tempStageDir = Path.Combine(fullTarget, $".obfy-rt-{Guid.NewGuid():N}");
        var backupDir = Path.Combine(fullTarget, $".obfy-rt-old-{Guid.NewGuid():N}");
        var hadOld = Directory.Exists(fullTargetRuntime);

        var excludedFiles = new HashSet<string>(comparer);
        if (runtime.IsFlat)
        {
            excludedFiles.Add(runtime.HostfxrFileName);

            void AddStem(string? stem)
            {
                if (string.IsNullOrWhiteSpace(stem))
                    return;
                var s = stem.Trim();
                excludedFiles.Add(s + ".dll");
                excludedFiles.Add(s + ".exe");
                excludedFiles.Add(s);
                excludedFiles.Add(s + ".pdb");
                excludedFiles.Add(s + ".runtimeconfig.json");
                excludedFiles.Add(s + ".deps.json");
            }

            AddStem(inputStem);
            if (additionalExcludeStems is not null)
            {
                foreach (var stem in additionalExcludeStems)
                    AddStem(stem);
            }
        }

        var committedStage = false;
        try
        {
            PopulateStagedRuntimeDirectory(
                runtime,
                fullSource,
                tempStageDir,
                fullTarget,
                fullTargetRuntime,
                inputStem,
                excludedFiles,
                comparison);

            if (hadOld)
                Directory.Move(fullTargetRuntime, backupDir);

            try
            {
                Directory.Move(tempStageDir, fullTargetRuntime);
            }
            catch
            {
                if (hadOld && Directory.Exists(backupDir) && !Directory.Exists(fullTargetRuntime))
                    Directory.Move(backupDir, fullTargetRuntime);
                throw;
            }

            committedStage = true;
            return SelfContainedRuntimeTransaction.Begin(fullTargetRuntime, tempStageDir, backupDir, hadOld);
        }
        finally
        {
            if (!committedStage)
                TryDeleteDirectory(tempStageDir);
        }
    }

    private static void PopulateStagedRuntimeDirectory(
        SelfContainedRuntimeInfo runtime,
        string fullSource,
        string tempStageDir,
        string skipStandardTargetDir,
        string skipFlatTargetDir,
        string? inputStem,
        HashSet<string> excludedFiles,
        StringComparison comparison)
    {
        Directory.CreateDirectory(tempStageDir);
        if (runtime.IsFlat)
        {
            var packs = ReadFlatRuntimePacks(fullSource, inputStem, runtime.Rid);
            if (packs.Count > 0)
            {
                StageFlatRuntimePacks(fullSource, tempStageDir, runtime, packs, excludedFiles, comparison);
            }
            else
            {
                var version = !string.IsNullOrWhiteSpace(runtime.BundledVersion)
                    ? runtime.BundledVersion
                    : $"{MinPayloadMajor}.0.0";
                var major = TryParseSemVer(version, out var parsed) ? parsed.Major : MinPayloadMajor;

                var fxrDestDir = Path.Combine(tempStageDir, "host", "fxr", version);
                var sharedDestDir = Path.Combine(tempStageDir, "shared", "Microsoft.NETCore.App", version);
                Directory.CreateDirectory(fxrDestDir);
                Directory.CreateDirectory(sharedDestDir);

                File.Copy(
                    Path.Combine(fullSource, runtime.HostfxrFileName),
                    Path.Combine(fxrDestDir, runtime.HostfxrFileName),
                    overwrite: true);

                CopyDirectoryFiltered(
                    fullSource,
                    sharedDestDir,
                    skipFlatTargetDir,
                    tempStageDir,
                    rootExcludedFiles: excludedFiles,
                    excludeTempAndDebugExtensions: true,
                    isRoot: true,
                    comparison);

                WriteSharedFrameworkMetadata(
                    "Microsoft.NETCore.App",
                    major,
                    coreVersion: null,
                    runtimeTargetName: $".NETCoreApp,Version=v{major}.0/{runtime.Rid}",
                    frameworkKey: $"Microsoft.NETCore.App.Runtime.{runtime.Rid}/{version}",
                    sharedDestDir,
                    runtimeAssets: null,
                    nativeAssets: null);
            }
        }
        else
        {
            foreach (var subdir in new[] { "host", "shared" })
            {
                var srcSub = Path.Combine(fullSource, subdir);
                if (Directory.Exists(srcSub))
                {
                    CopyDirectoryFiltered(
                        srcSub,
                        Path.Combine(tempStageDir, subdir),
                        skipStandardTargetDir,
                        tempStageDir,
                        rootExcludedFiles: null,
                        excludeTempAndDebugExtensions: false,
                        isRoot: false,
                        comparison);
                }
            }
        }
    }

    private static void BuildSingleFileRuntimeBundle(
        SelfContainedRuntimeInfo runtime,
        string? inputStem,
        IReadOnlyCollection<string>? additionalExcludeStems,
        string bundleOutputPath,
        out ulong bundleLength,
        out byte[] bundleSha256)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtime.SourceRoot));

        string? tempStageDir = null;
        try
        {
            string packRoot;
            string[]? rootSubdirs;
            if (!runtime.IsFlat)
            {
                packRoot = fullSource;
                rootSubdirs = ["host", "shared"];
            }
            else
            {
                var excludedFiles = new HashSet<string>(comparer) { runtime.HostfxrFileName };
                void AddStem(string? stem)
                {
                    if (string.IsNullOrWhiteSpace(stem))
                        return;
                    var s = stem.Trim();
                    excludedFiles.Add(s + ".dll");
                    excludedFiles.Add(s + ".exe");
                    excludedFiles.Add(s);
                    excludedFiles.Add(s + ".pdb");
                    excludedFiles.Add(s + ".runtimeconfig.json");
                    excludedFiles.Add(s + ".deps.json");
                }

                AddStem(inputStem);
                if (additionalExcludeStems is not null)
                {
                    foreach (var stem in additionalExcludeStems)
                        AddStem(stem);
                }

                tempStageDir = Path.Combine(Path.GetTempPath(), $".obfy-bundle-stage-{Guid.NewGuid():N}");
                PopulateStagedRuntimeDirectory(
                    runtime,
                    fullSource,
                    tempStageDir,
                    skipStandardTargetDir: tempStageDir,
                    skipFlatTargetDir: tempStageDir,
                    inputStem,
                    excludedFiles,
                    comparison);
                packRoot = tempStageDir;
                rootSubdirs = null;
            }

            using var output = File.Create(bundleOutputPath);
            WriteBundleArchiveFromDirectory(packRoot, runtime.Rid, output, out bundleLength, out bundleSha256, rootSubdirs);
        }
        finally
        {
            if (tempStageDir is not null)
                TryDeleteDirectory(tempStageDir);
        }
    }

    internal static void WriteBundleArchiveFromDirectory(
        string rootDir,
        string rid,
        Stream output,
        out ulong bundleLength,
        out byte[] bundleSha256,
        string[]? onlyTopLevelSubdirs = null)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
        var files = new List<(string RelativePosixPath, string FullPath)>();

        void Collect(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
                if (!IsBundlePathSafe(rel))
                    throw new InvalidOperationException($"Unsafe relative path in runtime bundle: '{rel}'.");
                files.Add((rel, file));
            }

            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith(".obfy-pack-", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".obfy-rt-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                Collect(sub);
            }
        }

        if (onlyTopLevelSubdirs is { Length: > 0 })
        {
            foreach (var sub in onlyTopLevelSubdirs)
            {
                var subPath = Path.Combine(fullRoot, sub);
                if (Directory.Exists(subPath))
                    Collect(subPath);
            }
        }
        else
        {
            Collect(fullRoot);
        }

        if (files.Count == 0)
            throw new InvalidOperationException("Single-file runtime bundle cannot be empty.");

        files.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.RelativePosixPath, b.RelativePosixPath));

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ulong totalBytes = 0UL;

        void WriteHashed(ReadOnlySpan<byte> span)
        {
            if (span.IsEmpty)
                return;
            output.Write(span);
            sha.AppendData(span);
            totalBytes = checked(totalBytes + (ulong)span.Length);
        }

        Span<byte> archiveHeader = stackalloc byte[BundleArchive.HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(archiveHeader[0..], BundleArchive.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(archiveHeader[4..], BundleArchive.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(archiveHeader[8..], checked((uint)files.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(archiveHeader[12..], 0u);
        WriteHashed(archiveHeader);

        Span<byte> entryHeader = stackalloc byte[BundleArchive.EntryHeaderSize];
        using var deflateBuf = new MemoryStream();
        var isPosix = IsPosixRid(rid);

        foreach (var (relPath, fullPath) in files)
        {
            var pathBytes = Encoding.UTF8.GetBytes(relPath);
            if (pathBytes.Length == 0 || pathBytes.Length > BundleArchive.MaxPathBytes)
                throw new InvalidOperationException($"Runtime bundle entry path exceeds {BundleArchive.MaxPathBytes} UTF-8 bytes: '{relPath}'.");

            var raw = File.ReadAllBytes(fullPath);
            var mode = DetermineBundleEntryMode(fullPath, relPath, raw, isPosix);
            uint method = BundleArchive.MethodStored;
            ReadOnlySpan<byte> payload = raw;

            if (raw.Length > 0)
            {
                deflateBuf.SetLength(0);
                using (var ds = new DeflateStream(deflateBuf, CompressionLevel.Optimal, leaveOpen: true))
                    ds.Write(raw, 0, raw.Length);

                if (deflateBuf.Length < raw.Length && deflateBuf.TryGetBuffer(out var seg))
                {
                    method = BundleArchive.MethodDeflate;
                    payload = seg.AsSpan();
                }
            }

            BinaryPrimitives.WriteUInt16LittleEndian(entryHeader[0..], checked((ushort)pathBytes.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(entryHeader[2..], mode);
            BinaryPrimitives.WriteUInt32LittleEndian(entryHeader[4..], checked((uint)raw.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(entryHeader[8..], checked((uint)payload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(entryHeader[12..], method);

            WriteHashed(entryHeader);
            WriteHashed(pathBytes);
            WriteHashed(payload);
        }

        bundleLength = totalBytes;
        bundleSha256 = sha.GetHashAndReset();
    }

    internal static bool IsBundlePathSafe(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return false;

        var utf8 = Encoding.UTF8.GetBytes(relativePath);
        if (utf8.Length == 0 || utf8.Length > BundleArchive.MaxPathBytes)
            return false;

        if (relativePath[0] is '/' or '\\' || relativePath[^1] == '/')
            return false;

        var segStart = 0;
        for (var i = 0; i < relativePath.Length; i++)
        {
            var c = relativePath[i];
            if (c < 0x20 || c == 0x7F || c is '\\' or ':')
                return false;

            if (c == '/')
            {
                var segLen = i - segStart;
                if (segLen == 0)
                    return false;
                if (segLen == 1 && relativePath[segStart] == '.')
                    return false;
                if (segLen == 2 && relativePath[segStart] == '.' && relativePath[segStart + 1] == '.')
                    return false;
                segStart = i + 1;
            }
        }

        var tailLen = relativePath.Length - segStart;
        if (tailLen == 0)
            return false;
        if (tailLen == 1 && relativePath[segStart] == '.')
            return false;
        if (tailLen == 2 && relativePath[segStart] == '.' && relativePath[segStart + 1] == '.')
            return false;

        return true;
    }

    private static ushort DetermineBundleEntryMode(string fullPath, string relPath, ReadOnlySpan<byte> content, bool isPosixRid)
    {
        if (!isPosixRid)
            return 0;

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(fullPath);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return 1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var fileName = Path.GetFileName(relPath);
        if (fileName.EndsWith(".so", StringComparison.Ordinal) ||
            fileName.Contains(".so.", StringComparison.Ordinal) ||
            fileName.EndsWith(".dylib", StringComparison.Ordinal) ||
            string.Equals(fileName, "createdump", StringComparison.Ordinal))
        {
            return 1;
        }

        if (content.Length >= 4)
        {
            var isElf = content[0] == 0x7Fu && content[1] == (byte)'E' && content[2] == (byte)'L' && content[3] == (byte)'F';
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(content);
            var isMachO = magic is MachOMagic64Le or 0xCFFAEDFEu or 0xBEBAFECA;
            if (isElf || isMachO)
                return 1;
        }

        return 0;
    }

    private static void StageFlatRuntimePacks(
        string fullSource,
        string tempStageDir,
        SelfContainedRuntimeInfo runtime,
        List<FlatRuntimePackInfo> packs,
        HashSet<string> excludedFiles,
        StringComparison comparison)
    {
        var corePack = packs.FirstOrDefault(static p =>
            string.Equals(p.FrameworkName, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase));
        var coreVersion = corePack?.Version
                          ?? runtime.BundledVersion
                          ?? packs[0].Version;
        var coreMajor = TryParseSemVer(coreVersion, out var parsedCore) ? parsedCore.Major : MinPayloadMajor;

        var fxrDestDir = Path.Combine(tempStageDir, "host", "fxr", coreVersion);
        Directory.CreateDirectory(fxrDestDir);
        File.Copy(
            Path.Combine(fullSource, runtime.HostfxrFileName),
            Path.Combine(fxrDestDir, runtime.HostfxrFileName),
            overwrite: true);

        foreach (var pack in packs)
        {
            var sharedDestDir = Path.Combine(tempStageDir, "shared", pack.FrameworkName, pack.Version);
            Directory.CreateDirectory(sharedDestDir);

            var copiedRuntime = CopyRuntimePackAssets(
                fullSource,
                sharedDestDir,
                pack.RuntimeAssets,
                runtime.HostfxrFileName,
                comparison);
            var copiedNative = CopyRuntimePackAssets(
                fullSource,
                sharedDestDir,
                pack.NativeAssets,
                runtime.HostfxrFileName,
                comparison);

            var isCore = string.Equals(pack.FrameworkName, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase);
            if (isCore)
            {
                foreach (var file in Directory.EnumerateFiles(fullSource))
                {
                    var fileName = Path.GetFileName(file);
                    if (!IsExtraNetCoreRuntimeFile(fileName, runtime.HostfxrFileName, comparison) ||
                        excludedFiles.Contains(fileName))
                    {
                        continue;
                    }

                    var destPath = Path.Combine(sharedDestDir, fileName);
                    if (!File.Exists(destPath))
                        File.Copy(file, destPath, overwrite: true);
                }
            }

            var fwMajor = TryParseSemVer(pack.Version, out var parsedFw) ? parsedFw.Major : coreMajor;
            WriteSharedFrameworkMetadata(
                pack.FrameworkName,
                fwMajor,
                isCore ? null : coreVersion,
                pack.RuntimeTargetName,
                pack.FrameworkKey,
                sharedDestDir,
                copiedRuntime,
                copiedNative);
        }
    }

    private static JsonObject CopyRuntimePackAssets(
        string fullSource,
        string sharedDestDir,
        Dictionary<string, string> assets,
        string hostfxrFileName,
        StringComparison comparison)
    {
        var copied = new JsonObject();
        foreach (var (assetName, rawMeta) in assets)
        {
            var sourcePath = ResolveAssetPath(fullSource, assetName);
            var destPath = ResolveAssetPath(sharedDestDir, assetName);
            if (sourcePath is null || destPath is null)
                continue;

            var fileName = Path.GetFileName(sourcePath);
            if (string.Equals(fileName, hostfxrFileName, comparison) || IsExcludedFallbackExtension(fileName))
                continue;

            if (!File.Exists(sourcePath))
                continue;

            var destParent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destParent))
                Directory.CreateDirectory(destParent);
            File.Copy(sourcePath, destPath, overwrite: true);
            copied[assetName] = JsonNode.Parse(rawMeta);
        }

        return copied;
    }

    private static string? ResolveAssetPath(string rootDir, string assetRelativePath)
    {
        if (string.IsNullOrWhiteSpace(assetRelativePath) || Path.IsPathRooted(assetRelativePath))
            return null;

        var normalized = assetRelativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var segments = normalized.Split(Path.DirectorySeparatorChar);
        foreach (var segment in segments)
        {
            if (segment.Length == 0 ||
                segment == "." ||
                segment == ".." ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, normalized));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison) ? fullPath : null;
    }

    private static List<FlatRuntimePackInfo> ReadFlatRuntimePacks(
        string sourceRoot,
        string? inputStem,
        string rid)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenPaths = new HashSet<string>(comparer);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(inputStem))
        {
            var primary = Path.Combine(sourceRoot, inputStem.Trim() + ".deps.json");
            if (seenPaths.Add(primary))
                candidates.Add(primary);
        }

        try
        {
            foreach (var path in Directory.GetFiles(sourceRoot, "*.deps.json").OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (seenPaths.Add(path))
                    candidates.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var normalizedRid = NormalizeRid(rid);
        foreach (var depsPath in candidates)
        {
            if (!File.Exists(depsPath))
                continue;

            var packs = ParseRuntimePacksFromDeps(depsPath, normalizedRid);
            if (packs.Count > 0)
                return packs;
        }

        return [];
    }

    private static List<FlatRuntimePackInfo> ParseRuntimePacksFromDeps(string depsPath, string rid)
    {
        var discovered = new List<FlatRuntimePackInfo>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(depsPath));
            if (!doc.RootElement.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                return discovered;

            string? runtimeTargetName = null;
            if (doc.RootElement.TryGetProperty("runtimeTarget", out var rtEl) &&
                rtEl.TryGetProperty("name", out var rtNameEl) &&
                !string.IsNullOrWhiteSpace(rtNameEl.GetString()))
            {
                runtimeTargetName = rtNameEl.GetString()!;
            }

            IEnumerable<JsonProperty> targetEntries = runtimeTargetName is not null && targets.TryGetProperty(runtimeTargetName, out _)
                ? targets.EnumerateObject().Where(t => string.Equals(t.Name, runtimeTargetName, StringComparison.Ordinal))
                : targets.EnumerateObject();

            foreach (var target in targetEntries)
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var effectiveTargetName = runtimeTargetName ?? target.Name;
                foreach (var lib in target.Value.EnumerateObject())
                {
                    if (!TryParseRuntimePackName(lib.Name, out var frameworkName, out var assetRid, out var version, out var frameworkKey))
                        continue;

                    var runtimeAssets = ReadAssetDictionary(lib.Value, "runtime");
                    var nativeAssets = ReadAssetDictionary(lib.Value, "native");
                    discovered.Add(new FlatRuntimePackInfo(
                        frameworkName,
                        version,
                        assetRid,
                        effectiveTargetName,
                        frameworkKey,
                        runtimeAssets,
                        nativeAssets));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }

        if (discovered.Count <= 1)
            return discovered;

        // Deduplicate by framework name, preferring an exact RID match and then highest SemVer.
        var byFramework = new Dictionary<string, FlatRuntimePackInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in discovered)
        {
            if (!byFramework.TryGetValue(pack.FrameworkName, out var existing))
            {
                byFramework[pack.FrameworkName] = pack;
                continue;
            }

            var packRidMatch = string.Equals(pack.AssetRid, rid, StringComparison.OrdinalIgnoreCase);
            var existingRidMatch = string.Equals(existing.AssetRid, rid, StringComparison.OrdinalIgnoreCase);
            if (packRidMatch && !existingRidMatch)
            {
                byFramework[pack.FrameworkName] = pack;
                continue;
            }

            if (packRidMatch == existingRidMatch &&
                TryParseSemVer(pack.Version, out var packVer) &&
                TryParseSemVer(existing.Version, out var existingVer) &&
                CompareSemVer(packVer, existingVer) > 0)
            {
                byFramework[pack.FrameworkName] = pack;
            }
        }

        return byFramework.Values
            .OrderBy(static p => string.Equals(p.FrameworkName, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(static p => p.FrameworkName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryParseRuntimePackName(
        string libraryName,
        out string frameworkName,
        out string assetRid,
        out string version,
        out string frameworkKey)
    {
        frameworkName = string.Empty;
        assetRid = string.Empty;
        version = string.Empty;
        frameworkKey = string.Empty;

        const string prefix = "runtimepack.";
        const string marker = ".Runtime.";
        if (!libraryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var slash = libraryName.LastIndexOf('/');
        if (slash <= prefix.Length || slash + 1 >= libraryName.Length)
            return false;

        var ver = libraryName[(slash + 1)..].Trim();
        if (!TryParseSemVer(ver, out _))
            return false;

        var withoutPrefix = libraryName[prefix.Length..];
        var beforeSlash = libraryName[prefix.Length..slash];
        var markerIdx = beforeSlash.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx <= 0 || markerIdx + marker.Length >= beforeSlash.Length)
            return false;

        frameworkName = beforeSlash[..markerIdx].Trim();
        assetRid = beforeSlash[(markerIdx + marker.Length)..].Trim();
        if (string.IsNullOrEmpty(frameworkName) || string.IsNullOrEmpty(assetRid))
            return false;

        version = ver;
        frameworkKey = withoutPrefix;
        return true;
    }

    private static Dictionary<string, string> ReadAssetDictionary(JsonElement libValue, string propertyName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (libValue.TryGetProperty(propertyName, out var obj) && obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var asset in obj.EnumerateObject())
                result[asset.Name] = asset.Value.GetRawText();
        }

        return result;
    }

    private static void WriteSharedFrameworkMetadata(
        string frameworkName,
        uint major,
        string? coreVersion,
        string runtimeTargetName,
        string frameworkKey,
        string sharedDestDir,
        JsonObject? runtimeAssets,
        JsonObject? nativeAssets)
    {
        var frameworkRcPath = Path.Combine(sharedDestDir, $"{frameworkName}.runtimeconfig.json");
        if (!File.Exists(frameworkRcPath))
        {
            var runtimeOptions = new JsonObject
            {
                ["tfm"] = $"net{major}.0"
            };
            if (!string.IsNullOrWhiteSpace(coreVersion))
            {
                runtimeOptions["framework"] = new JsonObject
                {
                    ["name"] = "Microsoft.NETCore.App",
                    ["version"] = coreVersion
                };
            }

            File.WriteAllText(
                frameworkRcPath,
                new JsonObject { ["runtimeOptions"] = runtimeOptions }
                    .ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        var frameworkDepsPath = Path.Combine(sharedDestDir, $"{frameworkName}.deps.json");
        if (!File.Exists(frameworkDepsPath))
        {
            var rt = runtimeAssets ?? new JsonObject();
            var nat = nativeAssets ?? new JsonObject();
            if (runtimeAssets is null && nativeAssets is null)
            {
                foreach (var file in Directory.EnumerateFiles(sharedDestDir, "*.dll"))
                    rt[Path.GetFileName(file)] = new JsonObject();
            }

            File.WriteAllText(
                frameworkDepsPath,
                FormatFrameworkDepsJson(runtimeTargetName, frameworkKey, rt, nat));
        }
    }

    private static string FormatFrameworkDepsJson(
        string runtimeTargetName,
        string frameworkKey,
        JsonObject runtimeAssets,
        JsonObject nativeAssets)
    {
        var libEntry = new JsonObject();
        if (runtimeAssets.Count > 0)
            libEntry["runtime"] = runtimeAssets;
        if (nativeAssets.Count > 0)
            libEntry["native"] = nativeAssets;

        var root = new JsonObject
        {
            ["runtimeTarget"] = new JsonObject
            {
                ["name"] = runtimeTargetName,
                ["signature"] = ""
            },
            ["compilationOptions"] = new JsonObject(),
            ["targets"] = new JsonObject
            {
                [runtimeTargetName] = new JsonObject
                {
                    [frameworkKey] = libEntry
                }
            },
            ["libraries"] = new JsonObject
            {
                [frameworkKey] = new JsonObject
                {
                    ["type"] = "runtimepack",
                    ["serviceable"] = false,
                    ["sha512"] = ""
                }
            }
        };

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static bool IsExtraNetCoreRuntimeFile(string fileName, string hostfxrName, StringComparison comparison)
    {
        if (string.Equals(fileName, hostfxrName, comparison) || IsExcludedFallbackExtension(fileName))
            return false;

        return fileName.StartsWith("hostpolicy.", comparison) ||
               fileName.StartsWith("libhostpolicy.", comparison) ||
               (fileName.StartsWith("icudt", comparison) && fileName.EndsWith(".dat", comparison)) ||
               fileName.StartsWith("createdump", comparison);
    }

    private static bool IsExcludedFallbackExtension(string fileName) =>
        fileName.EndsWith(".obfycache", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".obfytmp", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".obfybak", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".obfypack", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase);

    private static void CopyDirectoryFiltered(
        string sourceDir,
        string destDir,
        string skipTargetDir,
        string skipStageDir,
        HashSet<string>? rootExcludedFiles,
        bool excludeTempAndDebugExtensions,
        bool isRoot,
        StringComparison comparison)
    {
        Directory.CreateDirectory(destDir);
        var fullSkipTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(skipTargetDir));
        var fullSkipStage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(skipStageDir));

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            if (isRoot && rootExcludedFiles is not null && rootExcludedFiles.Contains(fileName))
                continue;
            if (excludeTempAndDebugExtensions && IsExcludedFallbackExtension(fileName))
                continue;
            File.Copy(file, Path.Combine(destDir, fileName), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var fullSub = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            var name = Path.GetFileName(fullSub);
            if (string.Equals(fullSub, fullSkipTarget, comparison) ||
                string.Equals(fullSub, fullSkipStage, comparison) ||
                name.StartsWith(".obfy-pack-", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(".obfy-rt-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyDirectoryFiltered(
                fullSub,
                Path.Combine(destDir, name),
                skipTargetDir,
                skipStageDir,
                rootExcludedFiles: null,
                excludeTempAndDebugExtensions,
                isRoot: false,
                comparison);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"NativePacker: failed to delete temporary directory ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// Runtimeconfig for a packed payload. When the input has a sibling <c>.runtimeconfig.json</c>
    /// that names its frameworks, its <c>runtimeOptions</c> (frameworks such as
    /// <c>Microsoft.WindowsDesktop.App</c> / <c>Microsoft.AspNetCore.App</c>, <c>configProperties</c>,
    /// roll-forward policy) are kept, with any <c>Microsoft.*</c> framework raised to at least
    /// <paramref name="major"/>. When <paramref name="selfContained"/> is true, converts
    /// <c>includedFrameworks</c> to <c>framework</c>/<c>frameworks</c> (because
    /// <c>hostfxr_initialize_for_runtime_config</c> rejects <c>includedFrameworks</c> with
    /// <c>0x80008093</c>), pins staged framework versions from <paramref name="bundledFrameworkVersions"/>
    /// (or <paramref name="bundledRuntimeVersion"/>) with <c>"rollForward": "Disable"</c>, and
    /// collapses to <c>Microsoft.NETCore.App</c> only when <paramref name="collapseToNetCoreAppOnly"/> is true.
    /// </summary>
    internal static string BuildRuntimeConfig(
        uint major,
        string runtimeConfigSourcePath,
        bool selfContained = false,
        string? bundledRuntimeVersion = null,
        IReadOnlyDictionary<string, string>? bundledFrameworkVersions = null,
        bool collapseToNetCoreAppOnly = false)
    {
        var original = TryReadRuntimeOptions(
            Path.ChangeExtension(runtimeConfigSourcePath, ".runtimeconfig.json"),
            selfContained);
        if (original is not null)
        {
            original["tfm"] = $"net{major}.0";
            if (selfContained)
            {
                NormalizeSelfContainedFrameworks(
                    original,
                    major,
                    bundledRuntimeVersion,
                    bundledFrameworkVersions,
                    collapseToNetCoreAppOnly);
            }
            else
            {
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
            }

            return new JsonObject { ["runtimeOptions"] = original }
                .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        if (selfContained)
        {
            var version = !string.IsNullOrWhiteSpace(bundledRuntimeVersion)
                ? bundledRuntimeVersion
                : (bundledFrameworkVersions is not null &&
                   bundledFrameworkVersions.TryGetValue("Microsoft.NETCore.App", out var fwCore) &&
                   !string.IsNullOrWhiteSpace(fwCore)
                    ? fwCore
                    : $"{major}.0.0");
            var hasPinned = !string.IsNullOrWhiteSpace(bundledRuntimeVersion) ||
                            (bundledFrameworkVersions is not null && bundledFrameworkVersions.ContainsKey("Microsoft.NETCore.App"));
            var rollForward = hasPinned ? "Disable" : "LatestMinor";
            return $$"""
                {
                  "runtimeOptions": {
                    "tfm": "net{{major}}.0",
                    "rollForward": "{{rollForward}}",
                    "framework": {
                      "name": "Microsoft.NETCore.App",
                      "version": "{{version}}"
                    }
                  }
                }
                """;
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

    private static void NormalizeSelfContainedFrameworks(
        JsonObject options,
        uint major,
        string? bundledRuntimeVersion,
        IReadOnlyDictionary<string, string>? bundledFrameworkVersions,
        bool collapseToNetCoreAppOnly)
    {
        // hostfxr_initialize_for_runtime_config rejects "includedFrameworks" (0x80008093).
        // Convert to "framework" / "frameworks" pinned to the bundled runtime version(s) so hostfxr
        // binds strictly against the app-local dotnet_root (with DOTNET_ROOT* cleared and
        // DOTNET_MULTILEVEL_LOOKUP=0 in the native host).
        var items = new List<JsonObject>();
        if (options["includedFrameworks"] is JsonArray existingIncluded)
        {
            foreach (var node in existingIncluded)
            {
                if (node is JsonObject fw)
                    items.Add((JsonObject)fw.DeepClone());
            }
        }
        else if (options["frameworks"] is JsonArray many)
        {
            foreach (var node in many)
            {
                if (node is JsonObject fw)
                    items.Add((JsonObject)fw.DeepClone());
            }
        }
        else if (options["framework"] is JsonObject single)
        {
            items.Add((JsonObject)single.DeepClone());
        }

        options.Remove("includedFrameworks");
        options.Remove("framework");
        options.Remove("frameworks");

        if (collapseToNetCoreAppOnly)
        {
            items.RemoveAll(static fw =>
                !string.Equals(fw["name"]?.GetValue<string>(), "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase));
        }

        var hasNetCoreApp = false;
        var hasPinnedVersion = !string.IsNullOrWhiteSpace(bundledRuntimeVersion) ||
                               bundledFrameworkVersions is { Count: > 0 };
        foreach (var framework in items)
        {
            var name = framework["name"]?.GetValue<string>();
            if (name is not null &&
                bundledFrameworkVersions is not null &&
                bundledFrameworkVersions.TryGetValue(name, out var fwVer) &&
                !string.IsNullOrWhiteSpace(fwVer))
            {
                framework["version"] = fwVer;
                if (string.Equals(name, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase))
                    hasNetCoreApp = true;
            }
            else if (string.Equals(name, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase))
            {
                hasNetCoreApp = true;
                if (!string.IsNullOrWhiteSpace(bundledRuntimeVersion))
                    framework["version"] = bundledRuntimeVersion;
                else
                    RaiseFramework(framework, major);
            }
            else
            {
                RaiseFramework(framework, major);
            }
        }

        if (!hasNetCoreApp)
        {
            var coreVer = !string.IsNullOrWhiteSpace(bundledRuntimeVersion)
                ? bundledRuntimeVersion
                : (bundledFrameworkVersions is not null &&
                   bundledFrameworkVersions.TryGetValue("Microsoft.NETCore.App", out var mappedCore) &&
                   !string.IsNullOrWhiteSpace(mappedCore)
                    ? mappedCore
                    : $"{major}.0.0");
            items.Insert(0, new JsonObject
            {
                ["name"] = "Microsoft.NETCore.App",
                ["version"] = coreVer
            });
        }

        options["rollForward"] = hasPinnedVersion ? "Disable" : "LatestMinor";
        if (items.Count == 1)
        {
            options["framework"] = items[0];
        }
        else
        {
            var frameworks = new JsonArray();
            foreach (var item in items)
                frameworks.Add(item);
            options["frameworks"] = frameworks;
        }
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

    private static JsonObject? TryReadRuntimeOptions(string path, bool selfContained = false)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root?["runtimeOptions"] is not JsonObject options)
                return null;

            var hasSharedFramework = options["framework"] is JsonObject || options["frameworks"] is JsonArray;
            var hasIncludedFrameworks = options["includedFrameworks"] is JsonArray;
            if (selfContained)
            {
                if (!hasIncludedFrameworks && !hasSharedFramework)
                    return null;
            }
            else if (!hasSharedFramework)
            {
                // A self-contained config has neither; fall back to the generated shared-framework config.
                return null;
            }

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
