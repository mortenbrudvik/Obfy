using System.Buffers.Binary;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Spots an assembly that already carries Obfy's injected runtime helpers (<c>Obfy.Runtime.*</c>)
/// or structural protection markers left after symbol renaming.
/// Every injector adds a hard-coded-name helper type unconditionally, so a second run would duplicate
/// those types and, for resource strings, encrypt twice, which corrupts values at runtime. The guard stops
/// the run before anything is written.
/// Benign metadata attributes (<c>Obfy.Runtime.WatermarkAttribute</c>) are ignored so re-obfuscating a
/// watermarked assembly triggers watermark replacement rather than failing.
/// The repo's own self-obfuscation inputs (obfy, Obfy.Core, Logging.Core, etc.) define no blocking
/// <c>Obfy.Runtime</c> types or protection blobs: Obfy.VmRuntime travels as an embedded resource.
/// </summary>
internal static class ProtectedInputGuard
{
    public static bool ContainsInjectedHelpers(ModuleDef module) =>
        module.GetTypes().Any(IsBlockingRuntimeHelper) || HasProtectedStructuralMarker(module);

    /// <summary>
    /// Scans non-excluded input files before merging and returns the path of the first input that
    /// contains blocking <c>Obfy.Runtime</c> helpers, or <c>null</c> when none do. Missing or unreadable
    /// files are left for the merger to report.
    /// </summary>
    public static async Task<string?> FindProtectedInputAsync(
        IReadOnlyList<string> inputPaths,
        IReadOnlyList<string> excludePatterns,
        CancellationToken cancellationToken)
    {
        foreach (var path in inputPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AssemblyMerger.IsExcluded(path, excludePatterns) || !File.Exists(path))
                continue;

            try
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                if (WebcilContainer.IsWebcilWasm(bytes))
                {
                    if (!WebcilContainer.TryUnwrap(bytes, out var unwrapped, out _))
                        continue;
                    bytes = unwrapped;
                }
                using var module = ModuleDefMD.Load(bytes);
                if (ContainsInjectedHelpers(module))
                    return path;
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Unreadable or invalid PEs are handled by AssemblyMerger.
            }
        }

        return null;
    }

    private static bool HasProtectedStructuralMarker(ModuleDef module)
    {
        if (ResourceEncryptionObfuscator.ContainsObfyResourceLoader(module))
            return true;

        foreach (var resource in module.Resources)
        {
            if (resource is EmbeddedResource &&
                resource.Name.String.StartsWith(DependencyEmbeddingObfuscator.ResourcePrefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var type in module.GetTypes())
        {
            if (!type.IsAbstract || !type.IsSealed)
                continue;

            var typeName = type.Name?.String;
            if (!string.IsNullOrEmpty(typeName) &&
                typeName.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal))
            {
                continue;
            }

            if (HasProtectedHelperShape(type))
                return true;
        }

        return false;
    }

    private static bool HasProtectedHelperShape(TypeDef type)
    {
        var byteArrayCount = 0;
        var byteArrayArrayCount = 0;
        var int32Count = 0;
        var uint64Count = 0;
        var intArrayCount = 0;
        var longArrayCount = 0;
        var floatArrayCount = 0;
        var doubleArrayCount = 0;
        var intPtrArrayCount = 0;
        var hasRvaBlob = false;
        var hasAntiTamperSizedBlob = false;

        foreach (var field in type.Fields)
        {
            if (!field.IsStatic)
                continue;

            if (field.HasFieldRVA)
            {
                if (field.InitialValue is { Length: > 0 } init &&
                    (IsAntiTamperBlob(init) || IsMethodEncryptionBlob(init)))
                {
                    return true;
                }

                var blobSize = AssemblyHashComputer.GetRvaBlobSize(field);
                if (blobSize > 0)
                {
                    hasRvaBlob = true;
                    if (blobSize is AssemblyHashComputer.BlobSize or AssemblyHashComputer.BridgeBlobSize)
                        hasAntiTamperSizedBlob = true;
                }
            }

            var sig = field.FieldSig?.Type?.RemovePinnedAndModifiers();
            if (sig is null)
                continue;

            if (sig.ElementType == ElementType.I4)
            {
                int32Count++;
                continue;
            }

            if (sig.ElementType == ElementType.U8)
            {
                uint64Count++;
                continue;
            }

            if (sig is not SZArraySig arraySig)
                continue;

            var elemSig = arraySig.Next?.RemovePinnedAndModifiers();
            if (elemSig is null)
                continue;

            switch (elemSig.ElementType)
            {
                case ElementType.U1:
                    byteArrayCount++;
                    break;
                case ElementType.I4:
                    intArrayCount++;
                    break;
                case ElementType.I8:
                    longArrayCount++;
                    break;
                case ElementType.R4:
                    floatArrayCount++;
                    break;
                case ElementType.R8:
                    doubleArrayCount++;
                    break;
                case ElementType.I:
                    intPtrArrayCount++;
                    break;
                case ElementType.SZArray when IsByteArraySig(elemSig):
                    byteArrayArrayCount++;
                    break;
            }
        }

        if (hasAntiTamperSizedBlob && AssemblyHashComputer.IsAntiTamperVerifierType(type))
            return true;

        var hasIntToString = false;
        var hasBytesToString = false;
        var hasIntToInt = false;
        var hasIntToLong = false;
        var hasIntToFloat = false;
        var hasIntToDouble = false;
        var hasTwoIntToInt = false;
        var hasTwoLongToLong = false;
        var hasTwoIntToFloat = false;
        var hasTwoLongToDouble = false;
        var hasVmRun = false;
        var hasVirtualAlloc = false;
        var hasVirtualProtect = false;
        var hasMmap = false;
        var hasMprotect = false;
        var threeIntToStringCount = 0;
        var hasMethodCryptKeyByte = false;
        var hasMethodCryptReadUInt32 = false;

        foreach (var method in type.Methods)
        {
            if (method.IsPinvokeImpl)
            {
                switch (method.ImplMap?.Name.String)
                {
                    case "VirtualAlloc":
                        hasVirtualAlloc = true;
                        break;
                    case "VirtualProtect":
                        hasVirtualProtect = true;
                        break;
                    case "mmap":
                        hasMmap = true;
                        break;
                    case "mprotect":
                        hasMprotect = true;
                        break;
                }
            }

            if (!method.IsStatic || method.MethodSig is not { HasThis: false } sig)
                continue;

            var ret = sig.RetType?.RemovePinnedAndModifiers();
            if (ret is null)
                continue;

            if (sig.Params.Count == 1)
            {
                var p0 = sig.Params[0]?.RemovePinnedAndModifiers();
                if (p0 is null)
                    continue;

                if (p0.ElementType == ElementType.I4)
                {
                    switch (ret.ElementType)
                    {
                        case ElementType.String:
                            hasIntToString = true;
                            break;
                        case ElementType.I4:
                            hasIntToInt = true;
                            break;
                        case ElementType.I8:
                            hasIntToLong = true;
                            break;
                        case ElementType.R4:
                            hasIntToFloat = true;
                            break;
                        case ElementType.R8:
                            hasIntToDouble = true;
                            break;
                    }
                }
                else if (IsByteArraySig(p0) && ret.ElementType == ElementType.String)
                {
                    hasBytesToString = true;
                }
            }
            else if (sig.Params.Count == 2)
            {
                var p0 = sig.Params[0]?.RemovePinnedAndModifiers();
                var p1 = sig.Params[1]?.RemovePinnedAndModifiers();
                if (p0?.ElementType == ElementType.I4 &&
                    IsArrayOf(p1, ElementType.Object) &&
                    ret.ElementType == ElementType.Object)
                {
                    hasVmRun = true;
                }
                else if (p0?.ElementType == ElementType.I4 && p1?.ElementType == ElementType.I4)
                {
                    switch (ret.ElementType)
                    {
                        case ElementType.String:
                            hasIntToString = true;
                            break;
                        case ElementType.I4:
                            hasTwoIntToInt = true;
                            break;
                        case ElementType.R4:
                            hasTwoIntToFloat = true;
                            break;
                    }
                }
                else if (p0?.ElementType == ElementType.I8 && p1?.ElementType == ElementType.I8)
                {
                    switch (ret.ElementType)
                    {
                        case ElementType.I8:
                            hasTwoLongToLong = true;
                            break;
                        case ElementType.R8:
                            hasTwoLongToDouble = true;
                            break;
                    }
                }
                else if (IsByteArraySig(p0) && p1?.ElementType == ElementType.I4 && ret.ElementType == ElementType.U4)
                {
                    hasMethodCryptReadUInt32 = true;
                }
            }
            else if (sig.Params.Count == 3)
            {
                var p0 = sig.Params[0]?.RemovePinnedAndModifiers();
                var p1 = sig.Params[1]?.RemovePinnedAndModifiers();
                var p2 = sig.Params[2]?.RemovePinnedAndModifiers();
                if (p0?.ElementType == ElementType.I4 &&
                    p1?.ElementType == ElementType.I4 &&
                    p2?.ElementType == ElementType.I4 &&
                    ret.ElementType == ElementType.String)
                {
                    threeIntToStringCount++;
                }
            }
            else if (sig.Params.Count == 4)
            {
                var p0 = sig.Params[0]?.RemovePinnedAndModifiers();
                var p1 = sig.Params[1]?.RemovePinnedAndModifiers();
                var p2 = sig.Params[2]?.RemovePinnedAndModifiers();
                var p3 = sig.Params[3]?.RemovePinnedAndModifiers();
                if (IsByteArraySig(p0) &&
                    p1?.ElementType == ElementType.I4 &&
                    p2?.ElementType == ElementType.U4 &&
                    p3?.ElementType == ElementType.U4 &&
                    ret.ElementType == ElementType.U1)
                {
                    hasMethodCryptKeyByte = true;
                }
            }
        }

        // CacheStrings == false omits the string[] _c field, so string[] is optional here.
        var isStringDecryptor =
            byteArrayCount >= 1 &&
            byteArrayArrayCount >= 1 &&
            int32Count >= 3 &&
            hasIntToString &&
            hasBytesToString;

        var isAesConstantDecryptor =
            byteArrayCount >= 2 &&
            byteArrayArrayCount >= 1 &&
            intArrayCount >= 1 &&
            longArrayCount >= 1 &&
            floatArrayCount >= 1 &&
            doubleArrayCount >= 1 &&
            hasIntToInt &&
            hasIntToLong &&
            hasIntToFloat &&
            hasIntToDouble;

        var isStatelessConstantDecryptor =
            byteArrayCount >= 1 &&
            uint64Count >= 4 &&
            int32Count >= 1 &&
            hasTwoIntToInt &&
            hasTwoLongToLong &&
            hasTwoIntToFloat &&
            hasTwoLongToDouble;

        var isConstantDecryptor = isAesConstantDecryptor || isStatelessConstantDecryptor;

        var isVirtualizationVm =
            byteArrayCount >= 3 &&
            intArrayCount >= 1 &&
            hasVmRun;

        var isUnmanagedStringDecryptor =
            hasRvaBlob &&
            byteArrayCount >= 1 &&
            int32Count >= 2 &&
            threeIntToStringCount >= 1;

        var isNativeOffloadHelper =
            byteArrayCount >= 1 &&
            hasRvaBlob &&
            intPtrArrayCount >= 1 &&
            hasVirtualAlloc &&
            hasVirtualProtect &&
            hasMmap &&
            hasMprotect;

        var isMethodCryptHelper =
            hasRvaBlob &&
            hasVirtualProtect &&
            hasMethodCryptKeyByte &&
            hasMethodCryptReadUInt32;

        return isStringDecryptor || isConstantDecryptor || isVirtualizationVm || isUnmanagedStringDecryptor || isNativeOffloadHelper || isMethodCryptHelper;
    }

    private static bool IsByteArraySig(TypeSig? sig) => IsArrayOf(sig, ElementType.U1);

    private static bool IsArrayOf(TypeSig? sig, ElementType elementType) =>
        sig?.RemovePinnedAndModifiers() is SZArraySig { Next: var next } &&
        next?.RemovePinnedAndModifiers()?.ElementType == elementType;

    private static bool IsAntiTamperBlob(byte[] init) =>
        (init.Length == AssemblyHashComputer.BlobSize &&
         init.AsSpan(0, AssemblyHashComputer.Magic.Length).SequenceEqual(AssemblyHashComputer.Magic)) ||
        (init.Length == AssemblyHashComputer.BridgeBlobSize &&
         init.AsSpan(0, AssemblyHashComputer.BridgeMagic.Length).SequenceEqual(AssemblyHashComputer.BridgeMagic));

    private static bool IsMethodEncryptionBlob(byte[] init)
    {
        if (init.Length < MethodEncryptionMetadata.MagicLength + MethodEncryptionMetadata.HeaderBytes ||
            !init.AsSpan(0, MethodEncryptionMetadata.MagicLength).SequenceEqual(MethodEncryptionMetadata.Magic))
        {
            return false;
        }

        var formatVersion = BinaryPrimitives.ReadInt32LittleEndian(
            init.AsSpan(MethodEncryptionMetadata.FormatVersionOffset));
        if (formatVersion == MethodEncryptionMetadata.FormatVersion)
        {
            return init.Length >= MethodEncryptionMetadata.V2BlobSize(1) &&
                   (init.Length - MethodEncryptionMetadata.V2HeaderSize) % MethodEncryptionMetadata.V2EntrySize == 0;
        }

        return formatVersion == 0 &&
               init.Length >= MethodEncryptionMetadata.BlobSize(1) &&
               (init.Length - MethodEncryptionMetadata.MagicLength - MethodEncryptionMetadata.HeaderBytes) %
               MethodEncryptionMetadata.EntryBytes == 0;
    }

    private static bool IsBlockingRuntimeHelper(TypeDef type) =>
        RuntimeInjection.IsRuntimeHelperFamily(type) && !IsBenignWatermarkAttribute(type);

    private static bool IsBenignWatermarkAttribute(TypeDef type) =>
        type.DeclaringType is null &&
        !type.HasNestedTypes &&
        string.Equals(type.BaseType?.FullName, "System.Attribute", StringComparison.Ordinal) &&
        string.Equals(
            type.Namespace?.String ?? string.Empty,
            ObfuscatorHelpers.PinnedAttributeNames.WatermarkNamespace,
            StringComparison.Ordinal) &&
        string.Equals(
            type.Name?.String ?? string.Empty,
            ObfuscatorHelpers.PinnedAttributeNames.Watermark,
            StringComparison.Ordinal);

    /// <summary>The user-facing refusal. It names the file, never the full path.</summary>
    public static string Refusal(string inputPath) =>
        $"'{Path.GetFileName(inputPath)}' is already protected: it contains Obfy runtime helper types " +
        "(Obfy.Runtime.*) or structural protection markers. Running Obfy on its own output would inject " +
        "them twice and can corrupt the result. Protect the original build instead.";
}
