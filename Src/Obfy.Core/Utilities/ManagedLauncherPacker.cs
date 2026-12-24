using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Utilities;

/// <summary>
/// Portable packing path only (<c>packing.rid: portable</c>). Compiles and obfuscates a
/// framework-dependent managed host matching the payload's PE subsystem (GUI or console) that
/// embeds the AES-256-GCM encrypted obfuscated assembly as a manifest resource and invokes its
/// entry point via <see cref="System.Runtime.Loader.AssemblyLoadContext"/>. Run with
/// <c>dotnet {name}.launcher.exe</c> next to the generated <c>{name}.launcher.runtimeconfig.json</c>.
/// The original obfuscated assembly is left in place. Default packing is the native win-x64 host.
/// </summary>
public static class ManagedLauncherPacker
{
    private const string LauncherSuffix = ".launcher.exe";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static string BuildHostSource(
        byte[] shareA,
        byte[] shareB,
        string resourceName,
        MethodEncryptionBuildParams? methodEncryptionParams)
    {
        var masks = RandomNumberGenerator.GetBytes(4);
        var maskA = masks[0] == 0 ? (byte)0xA7 : masks[0];
        var maskB = masks[1] == 0 ? (byte)0x5B : masks[1];
        var mcMagicMask = masks[2] == 0 ? (byte)0xC3 : masks[2];
        var mcKeyMaskMask = masks[3] == 0 ? (byte)0x3E : masks[3];

        var maskedA = new byte[KeySize];
        var maskedB = new byte[KeySize];
        byte[]? maskedMcMagic = null;
        byte[]? maskedMcKeyMask = null;
        string aAssignments;
        string bAssignments;
        string methodCryptCall;
        try
        {
            for (var i = 0; i < KeySize; i++)
            {
                maskedA[i] = (byte)(shareA[i] ^ maskA ^ (byte)(i * 13));
                maskedB[i] = (byte)(shareB[i] ^ maskB ^ (byte)(i * 29));
            }

            aAssignments = FormatPinnedAssignments("maskedA", maskedA);
            bAssignments = FormatPinnedAssignments("maskedB", maskedB);

            if (methodEncryptionParams is not null)
            {
                var rawMagic = methodEncryptionParams.Magic;
                var rawKeyMask = methodEncryptionParams.KeyMask;
                maskedMcMagic = new byte[MethodEncryptionMetadata.MagicLength];
                maskedMcKeyMask = new byte[MethodEncryptionMetadata.MasterKeySize];
                for (var i = 0; i < maskedMcMagic.Length; i++)
                    maskedMcMagic[i] = (byte)(rawMagic[i] ^ mcMagicMask ^ (byte)(i * 17));
                for (var i = 0; i < maskedMcKeyMask.Length; i++)
                    maskedMcKeyMask[i] = (byte)(rawKeyMask[i] ^ mcKeyMaskMask ^ (byte)(i * 31));

                var mcMagicAssignments = FormatPinnedAssignments("mcMagicMasked", maskedMcMagic);
                var mcKeyMaskAssignments = FormatPinnedAssignments("mcKeyMaskMasked", maskedMcKeyMask);
                methodCryptCall = $$"""
                                    byte[]? mcMagicMasked = null;
                                    byte[]? mcKeyMaskMasked = null;
                                    byte[]? mcMagic = null;
                                    byte[]? mcKeyMask = null;
                                    try
                                    {
                                        mcMagicMasked = GC.AllocateArray<byte>({{MethodEncryptionMetadata.MagicLength}}, pinned: true);
                                        mcKeyMaskMasked = GC.AllocateArray<byte>({{MethodEncryptionMetadata.MasterKeySize}}, pinned: true);
                    {{mcMagicAssignments}}
                    {{mcKeyMaskAssignments}}
                                        mcMagic = GC.AllocateArray<byte>({{MethodEncryptionMetadata.MagicLength}}, pinned: true);
                                        mcKeyMask = GC.AllocateArray<byte>({{MethodEncryptionMetadata.MasterKeySize}}, pinned: true);
                                        for (var i = 0; i < {{MethodEncryptionMetadata.MagicLength}}; i++)
                                            mcMagic[i] = (byte)(mcMagicMasked[i] ^ {{mcMagicMask}} ^ (byte)(i * 17));
                                        for (var i = 0; i < {{MethodEncryptionMetadata.MasterKeySize}}; i++)
                                            mcKeyMask[i] = (byte)(mcKeyMaskMasked[i] ^ {{mcKeyMaskMask}} ^ (byte)(i * 31));
                                        Obfy.Runtime.MethodImageDecryptor.Decrypt(plain, mcMagic, 0x{{methodEncryptionParams.TableNonceLo:X8}}u, 0x{{methodEncryptionParams.TableNonceHi:X8}}u, mcKeyMask);
                                    }
                                    finally
                                    {
                                        if (mcMagicMasked != null)
                                            CryptographicOperations.ZeroMemory(mcMagicMasked);
                                        if (mcKeyMaskMasked != null)
                                            CryptographicOperations.ZeroMemory(mcKeyMaskMasked);
                                        if (mcMagic != null)
                                            CryptographicOperations.ZeroMemory(mcMagic);
                                        if (mcKeyMask != null)
                                            CryptographicOperations.ZeroMemory(mcKeyMask);
                                    }
                    """;
            }
            else
            {
                methodCryptCall = "                Obfy.Runtime.MethodImageDecryptor.Decrypt(plain);";
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(maskedA);
            CryptographicOperations.ZeroMemory(maskedB);
            if (maskedMcMagic is not null)
                CryptographicOperations.ZeroMemory(maskedMcMagic);
            if (maskedMcKeyMask is not null)
                CryptographicOperations.ZeroMemory(maskedMcKeyMask);
        }

        return $$"""
        #nullable enable
        using System;
        using System.Buffers.Binary;
        using System.IO;
        using System.IO.Compression;
        using System.Reflection;
        using System.Runtime.ExceptionServices;
        using System.Runtime.InteropServices;
        using System.Runtime.Loader;
        using System.Security.Cryptography;
        using System.Threading;
        using System.Threading.Tasks;

        internal static class PackedHost
        {
            private static int _defaultUnmanagedHooked;

            private static int Main(string[] args)
            {
                try
                {
                    Assembly assembly;
                    byte[]? raw = null;
                    byte[]? decrypted = null;
                    byte[]? plain = null;
                    byte[]? shareA = null;
                    byte[]? shareB = null;
                    byte[]? key = null;
                    byte[]? maskedA = null;
                    byte[]? maskedB = null;
                    try
                    {
                        using var stream = typeof(PackedHost).Assembly.GetManifestResourceStream("{{resourceName}}");
                        if (stream == null)
                        {
                            Console.Error.WriteLine("Packed host: embedded payload was not found.");
                            return 1;
                        }

                        if (stream.CanSeek)
                        {
                            raw = GC.AllocateArray<byte>(checked((int)stream.Length), pinned: true);
                            stream.ReadExactly(raw);
                        }
                        else
                        {
                            using var buffer = new MemoryStream();
                            stream.CopyTo(buffer);
                            var unpinnedLen = checked((int)buffer.Length);
                            raw = GC.AllocateArray<byte>(unpinnedLen, pinned: true);
                            if (buffer.TryGetBuffer(out var seg))
                            {
                                seg.AsSpan().CopyTo(raw);
                                CryptographicOperations.ZeroMemory(seg.AsSpan());
                            }
                            else
                            {
                                buffer.Position = 0;
                                buffer.ReadExactly(raw);
                            }
                        }

                        if (raw.Length < {{NonceSize + TagSize + 5}})
                        {
                            Console.Error.WriteLine("Packed host: embedded payload is invalid.");
                            return 1;
                        }

                        var nonce = raw.AsSpan(0, {{NonceSize}});
                        var tag = raw.AsSpan({{NonceSize}}, {{TagSize}});
                        var cipher = raw.AsSpan({{NonceSize + TagSize}});

                        maskedA = GC.AllocateArray<byte>({{KeySize}}, pinned: true);
                        maskedB = GC.AllocateArray<byte>({{KeySize}}, pinned: true);
                {{aAssignments}}
                {{bAssignments}}
                        shareA = GC.AllocateArray<byte>({{KeySize}}, pinned: true);
                        shareB = GC.AllocateArray<byte>({{KeySize}}, pinned: true);
                        key = GC.AllocateArray<byte>({{KeySize}}, pinned: true);
                        for (var i = 0; i < {{KeySize}}; i++)
                        {
                            shareA[i] = (byte)(maskedA[i] ^ {{maskA}} ^ (byte)(i * 13));
                            shareB[i] = (byte)(maskedB[i] ^ {{maskB}} ^ (byte)(i * 29));
                            key[i] = (byte)(shareA[i] ^ shareB[i] ^ nonce[i % {{NonceSize}}] ^ (byte)(i * 37 + 0x5D));
                        }

                        decrypted = GC.AllocateArray<byte>(cipher.Length, pinned: true);
                        using (var aes = new AesGcm(key, {{TagSize}}))
                        {
                            aes.Decrypt(nonce, cipher, tag, decrypted, nonce);
                        }

                        var uncompressedLen = BinaryPrimitives.ReadInt32LittleEndian(decrypted.AsSpan(0, 4));
                        if (uncompressedLen <= 0 || uncompressedLen > 512 * 1024 * 1024)
                        {
                            Console.Error.WriteLine("Packed host: embedded payload is invalid.");
                            return 1;
                        }

                        plain = GC.AllocateArray<byte>(uncompressedLen, pinned: true);
                        using (var compressedStream = new MemoryStream(decrypted, 4, decrypted.Length - 4, writable: false))
                        using (var deflate = new DeflateStream(compressedStream, CompressionMode.Decompress))
                        {
                            deflate.ReadExactly(plain);
                            if (deflate.ReadByte() != -1)
                            {
                                Console.Error.WriteLine("Packed host: embedded payload is invalid.");
                                return 1;
                            }
                        }

                        // LoadFromStream has no mapped image, so the in-assembly decryptor leaves
                        // method IL ciphertext. Undo that stream cipher before the load.
        {{methodCryptCall}}

                        var alc = new AssemblyLoadContext("obfy-packed");
                        alc.Resolving += static (context, name) =>
                        {
                            if (string.IsNullOrEmpty(name.Name))
                                return null;
                            var fileName = name.Name + ".dll";
                            var probe = Path.Combine(AppContext.BaseDirectory, fileName);
                            if (!File.Exists(probe) && !string.IsNullOrEmpty(name.CultureName))
                                probe = Path.Combine(AppContext.BaseDirectory, name.CultureName, fileName);
                            return File.Exists(probe) ? context.LoadFromAssemblyPath(probe) : null;
                        };
                        alc.ResolvingUnmanagedDll += ResolveUnmanagedSibling;
                        if (Interlocked.Exchange(ref _defaultUnmanagedHooked, 1) == 0)
                            AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveUnmanagedSibling;

                        using var plainStream = new MemoryStream(plain, writable: false);
                        assembly = alc.LoadFromStream(plainStream);
                    }
                    finally
                    {
                        if (key != null)
                            CryptographicOperations.ZeroMemory(key);
                        if (shareA != null)
                            CryptographicOperations.ZeroMemory(shareA);
                        if (shareB != null)
                            CryptographicOperations.ZeroMemory(shareB);
                        if (maskedA != null)
                            CryptographicOperations.ZeroMemory(maskedA);
                        if (maskedB != null)
                            CryptographicOperations.ZeroMemory(maskedB);
                        if (raw != null)
                            CryptographicOperations.ZeroMemory(raw);
                        if (decrypted != null)
                            CryptographicOperations.ZeroMemory(decrypted);
                        if (plain != null)
                            CryptographicOperations.ZeroMemory(plain);
                    }

                    var entry = assembly.EntryPoint;
                    if (entry == null)
                    {
                        Console.Error.WriteLine("Packed host: payload assembly has no entry point.");
                        return 1;
                    }

                    if (OperatingSystem.IsWindows()
                        && entry.GetCustomAttributes(typeof(STAThreadAttribute), false).Length > 0
                        && Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                    {
                        var exitCode = 1;
                        Exception? failure = null;
                        var thread = new Thread(() =>
                        {
                            try
                            {
                                exitCode = InvokeEntryPoint(entry, args);
                            }
                            catch (Exception ex)
                            {
                                failure = ex;
                            }
                        });
                        thread.SetApartmentState(ApartmentState.STA);
                        thread.Start();
                        thread.Join();
                        if (failure != null)
                            ExceptionDispatchInfo.Capture(failure).Throw();
                        return exitCode;
                    }

                    return InvokeEntryPoint(entry, args);
                }
                catch (TargetInvocationException ex)
                {
                    Console.Error.WriteLine(ex.InnerException ?? ex);
                    return 1;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Packed host failed: " + ex);
                    return 1;
                }
            }

            private static int InvokeEntryPoint(MethodInfo entry, string[] args)
            {
                object?[]? invokeArgs = entry.GetParameters().Length == 0 ? null : new object[] { args };
                var result = entry.Invoke(null, invokeArgs);

                if (result is Task<int> ti)
                    return ti.GetAwaiter().GetResult();
                if (result is Task t)
                {
                    t.GetAwaiter().GetResult();
                    return Environment.ExitCode;
                }

                // A void Main reports its status through Environment.ExitCode.
                return result is int code ? code : Environment.ExitCode;
            }

            private static IntPtr ResolveUnmanagedSibling(Assembly requestingAssembly, string unmanagedDllName) =>
                ResolveUnmanagedFromBaseDirectory(AppContext.BaseDirectory, unmanagedDllName);

            private static IntPtr ResolveUnmanagedFromBaseDirectory(string baseDirectory, string unmanagedDllName)
            {
                if (string.IsNullOrWhiteSpace(baseDirectory)
                    || string.IsNullOrWhiteSpace(unmanagedDllName)
                    || Path.IsPathRooted(unmanagedDllName))
                {
                    return IntPtr.Zero;
                }

                var handle = TryLoadUnmanagedFromDirectory(baseDirectory, unmanagedDllName);
                if (handle != IntPtr.Zero)
                    return handle;

                var runtimeId = RuntimeInformation.RuntimeIdentifier;
                if (!string.IsNullOrWhiteSpace(runtimeId))
                {
                    handle = TryLoadUnmanagedFromDirectory(
                        Path.Combine(baseDirectory, "runtimes", runtimeId, "native"),
                        unmanagedDllName);
                    if (handle != IntPtr.Zero)
                        return handle;
                }

                var portableRid = GetPortableRid();
                if (!string.IsNullOrEmpty(portableRid) &&
                    !string.Equals(portableRid, runtimeId, StringComparison.OrdinalIgnoreCase))
                {
                    return TryLoadUnmanagedFromDirectory(
                        Path.Combine(baseDirectory, "runtimes", portableRid, "native"),
                        unmanagedDllName);
                }

                return IntPtr.Zero;
            }

            private static string? GetPortableRid()
            {
                var arch = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => "x64",
                    Architecture.X86 => "x86",
                    Architecture.Arm64 => "arm64",
                    Architecture.Arm => "arm",
                    _ => null
                };
                if (arch == null)
                    return null;

                string? os = null;
                if (OperatingSystem.IsWindows())
                    os = "win";
                else if (OperatingSystem.IsMacOS())
                    os = "osx";
                else if (OperatingSystem.IsLinux())
                    os = "linux";

                return os == null ? null : os + "-" + arch;
            }

            private static IntPtr TryLoadUnmanagedFromDirectory(string directory, string unmanagedDllName)
            {
                string fullDir;
                string fullCandidate;
                try
                {
                    fullDir = Path.GetFullPath(directory);
                    if (!fullDir.EndsWith(Path.DirectorySeparatorChar))
                        fullDir += Path.DirectorySeparatorChar;

                    fullCandidate = Path.GetFullPath(Path.Combine(fullDir, unmanagedDllName));
                }
                catch (Exception ex) when (ex is ArgumentException
                    or NotSupportedException
                    or PathTooLongException
                    or System.Security.SecurityException)
                {
                    return IntPtr.Zero;
                }

                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!fullCandidate.StartsWith(fullDir, comparison) || Path.EndsInDirectorySeparator(fullCandidate))
                    return IntPtr.Zero;

                if (NativeLibrary.TryLoad(fullCandidate, out var handle))
                    return handle;

                var suffix = OperatingSystem.IsWindows()
                    ? ".dll"
                    : OperatingSystem.IsMacOS()
                        ? ".dylib"
                        : ".so";
                if (!unmanagedDllName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && NativeLibrary.TryLoad(fullCandidate + suffix, out handle))
                {
                    return handle;
                }

                if (!OperatingSystem.IsWindows())
                {
                    var fileName = Path.GetFileName(fullCandidate);
                    var parentDir = Path.GetDirectoryName(fullCandidate);
                    if (!string.IsNullOrEmpty(fileName) && !string.IsNullOrEmpty(parentDir) &&
                        !fileName.StartsWith("lib", StringComparison.Ordinal))
                    {
                        var libPath = Path.Combine(parentDir, "lib" + fileName);
                        if (libPath.StartsWith(fullDir, comparison))
                        {
                            if (NativeLibrary.TryLoad(libPath, out handle))
                                return handle;
                            if (!fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                                && NativeLibrary.TryLoad(libPath + suffix, out handle))
                            {
                                return handle;
                            }
                        }
                    }
                }

                return IntPtr.Zero;
            }
        }
        """;
    }

    private static string FormatPinnedAssignments(string variableName, byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 24);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0)
                sb.AppendLine();
            sb.Append("                ").Append(variableName).Append('[').Append(i).Append("] = 0x")
                .Append(bytes[i].ToString("X2")).Append(';');
        }

        return sb.ToString();
    }

    private static string ReadMethodImageDecryptorSource()
    {
        using var stream = typeof(ManagedLauncherPacker).Assembly
            .GetManifestResourceStream("Obfy.MethodImageDecryptor.cs");
        if (stream == null)
            throw new InvalidOperationException("Method-image decryptor source is missing from Obfy.Core.");

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string LauncherPathFor(string assemblyPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("Assembly path has no directory.");
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(assemblyPath) + LauncherSuffix);
    }

    public static string RuntimeConfigPathFor(string assemblyPath) =>
        Path.ChangeExtension(LauncherPathFor(assemblyPath), ".runtimeconfig.json");

    /// <summary>
    /// Emits an obfuscated <c>{name}.launcher.exe</c> and <c>{name}.launcher.runtimeconfig.json</c>
    /// beside <paramref name="assemblyPath"/>. The embedded payload resource is encrypted with
    /// AES-256-GCM, and the runtimeconfig follows the packed assembly's own target framework
    /// (<c>TargetFrameworkAttribute</c> / sibling JSON of <paramref name="runtimeConfigSourcePath"/>,
    /// falling back to <see cref="Environment.Version"/> only when unparseable or older than .NET 8),
    /// keeping that JSON's other frameworks and <c>configProperties</c>.
    /// Throws <see cref="InvalidOperationException"/> when the module has no entry point or emit fails.
    /// Partial output files are deleted on failure.
    /// </summary>
    public static string Pack(string assemblyPath, string? runtimeConfigSourcePath = null) =>
        Pack(assemblyPath, runtimeConfigSourcePath, signingKey: null);

    internal static string Pack(
        string assemblyPath,
        string? runtimeConfigSourcePath,
        StrongNameKey? signingKey,
        MethodEncryptionBuildParams? methodEncryptionParams = null)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
            throw new InvalidOperationException("Packing requires an existing assembly file.");

        var payloadBytes = File.ReadAllBytes(assemblyPath);
        using (var module = ModuleDefMD.Load(payloadBytes))
        {
            if (module.EntryPoint == null)
                throw new InvalidOperationException("Packing requires an assembly with an entry point.");
        }

        Subsystem subsystem;
        using (var peReader = new PEReader(new MemoryStream(payloadBytes, writable: false)))
        {
            subsystem = peReader.PEHeaders.PEHeader?.Subsystem ?? Subsystem.WindowsCui;
        }

        var outputKind = subsystem == Subsystem.WindowsGui
            ? OutputKind.WindowsApplication
            : OutputKind.ConsoleApplication;

        var launcherPath = LauncherPathFor(assemblyPath);
        var runtimeConfigPath = RuntimeConfigPathFor(assemblyPath);

        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrWhiteSpace(tpa))
            throw new InvalidOperationException(
                "Failed to compile packed launcher: TRUSTED_PLATFORM_ASSEMBLIES is unavailable in this host.");

        var references = tpa
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var configSource = runtimeConfigSourcePath ?? assemblyPath;
        var targetMajor = ResolveLauncherMajor(payloadBytes, configSource);

        var key = RandomNumberGenerator.GetBytes(KeySize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var shareA = RandomNumberGenerator.GetBytes(KeySize);
        var shareB = new byte[KeySize];
        var resourceName = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        byte[]? plaintextPayload = null;
        byte[] encryptedPayload;
        string hostSource;
        try
        {
            for (var i = 0; i < KeySize; i++)
                shareB[i] = (byte)(key[i] ^ shareA[i] ^ nonce[i % NonceSize] ^ (byte)(i * 37 + 0x5D));

            using (var compressedStream = new MemoryStream())
            {
                Span<byte> lenPrefix = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, payloadBytes.Length);
                compressedStream.Write(lenPrefix);
                using (var deflate = new DeflateStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
                {
                    deflate.Write(payloadBytes, 0, payloadBytes.Length);
                }

                plaintextPayload = compressedStream.ToArray();
            }

            encryptedPayload = new byte[NonceSize + TagSize + plaintextPayload.Length];
            nonce.CopyTo(encryptedPayload.AsSpan(0, NonceSize));
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Encrypt(
                    nonce,
                    plaintextPayload,
                    encryptedPayload.AsSpan(NonceSize + TagSize),
                    encryptedPayload.AsSpan(NonceSize, TagSize),
                    nonce);
            }

            hostSource = BuildHostSource(shareA, shareB, resourceName, methodEncryptionParams);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(shareA);
            CryptographicOperations.ZeroMemory(shareB);
            CryptographicOperations.ZeroMemory(payloadBytes);
            if (plaintextPayload is not null)
                CryptographicOperations.ZeroMemory(plaintextPayload);
        }

        var compilation = CSharpCompilation.Create(
            "ObfyLauncher",
            new[]
            {
                CSharpSyntaxTree.ParseText(hostSource),
                CSharpSyntaxTree.ParseText(ReadMethodImageDecryptorSource())
            },
            references,
            new CSharpCompilationOptions(outputKind, optimizationLevel: OptimizationLevel.Release));

        var resource = new ResourceDescription(
            resourceName,
            () => new MemoryStream(encryptedPayload, writable: false),
            isPublic: true);

        try
        {
            using var emittedStream = new MemoryStream();
            EmitLauncher(compilation, resource, emittedStream);

            using var launcherModule = ModuleDefMD.Load(emittedStream.ToArray());
            RetargetLauncherFrameworkRefs(launcherModule, targetMajor);
            ObfuscateLauncher(launcherModule);

            var writerOptions = new ModuleWriterOptions(launcherModule)
            {
                WritePdb = false,
                StrongNameKey = signingKey
            };
            launcherModule.Write(launcherPath, writerOptions);

            File.WriteAllText(
                runtimeConfigPath,
                BuildRuntimeConfigJson(targetMajor, configSource));
            return launcherPath;
        }
        catch
        {
            TryDelete(launcherPath);
            TryDelete(runtimeConfigPath);
            throw;
        }
    }

    internal static string BuildRuntimeConfigJson(uint targetMajor, string configSource) =>
        NativePacker.BuildRuntimeConfig(targetMajor, configSource);

    private static void RetargetLauncherFrameworkRefs(ModuleDefMD launcherModule, uint targetMajor)
    {
        var hostMajor = Environment.Version.Major;
        if (targetMajor >= (uint)hostMajor || targetMajor < NativePacker.MinPayloadMajor)
            return;

        var targetVersion = new Version((int)targetMajor, 0, 0, 0);
        foreach (var assemblyRef in launcherModule.GetAssemblyRefs())
        {
            if (assemblyRef.Version.Major == hostMajor && IsMicrosoftFrameworkToken(assemblyRef.PublicKeyOrToken))
                assemblyRef.Version = targetVersion;
        }
    }

    private static bool IsMicrosoftFrameworkToken(PublicKeyBase? publicKeyOrToken)
    {
        var token = publicKeyOrToken?.Token?.ToString();
        return token is "b03f5f7f11d50a3a" or "7cec85d7bea7798e" or "cc7b13ffcd2ddd51" or "b77a5c561934e089";
    }

    private static void ObfuscateLauncher(ModuleDefMD launcherModule)
    {
        // MethodImageDecryptor.cs shares `namespace Obfy.Runtime` with PackedBootstrap,
        // but inside the generated launcher it is launcher code rather than an obfuscator-injected
        // runtime helper. Move it out of `Obfy.Runtime` so StringEncryption, ConstantEncryption,
        // ControlFlow, and MetadataRemoval harden it instead of skipping it.
        foreach (var type in launcherModule.Types)
        {
            if (string.Equals(type.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal))
                type.Namespace = new UTF8String("Obfy.Launcher");
        }

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption =
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Xor,
                EncryptConstantStrings = true,
                EncryptResourceStrings = false,
                MinStringLength = 3
            },
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Xor
            },
            ControlFlow =
            {
                Enabled = true,
                Mode = ControlFlowMode.OpaquePredicate,
                Intensity = 50
            },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Hash,
                PreservePublicApi = false
            },
            Metadata =
            {
                RemoveDebugInfo = true,
                RemoveAttributes = true,
                StripDocumentation = true
            }
        };

        var context = PipelineContext.ForAssembly(launcherModule, settings);
        (string Stage, IObfuscator Obfuscator)[] passes =
        [
            ("string encryption", new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)),
            ("constant encryption", new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)),
            ("control flow", new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance)),
            ("symbol renaming", new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)),
            ("metadata removal", new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance))
        ];

        foreach (var (stage, obfuscator) in passes)
        {
            var result = obfuscator.ObfuscateAsync(context).GetAwaiter().GetResult();
            if (!result.Success)
                throw new InvalidOperationException($"Failed to obfuscate packed launcher ({stage}): {result.ErrorMessage}");
        }
    }

    private static void EmitLauncher(CSharpCompilation compilation, ResourceDescription resource, Stream output)
    {
        var emitted = compilation.Emit(output, manifestResources: ImmutableArray.Create(resource));
        if (!emitted.Success)
        {
            var errors = string.Join("; ", emitted.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.ToString())
                .DefaultIfEmpty("(no error diagnostics reported)"));
            throw new InvalidOperationException("Failed to compile packed launcher: " + errors);
        }
    }

    // Honor the payload's own .NET 8+ TFM when parseable; fall back to the build host's major
    // only for unparseable targets, non-.NET Core targets, or .NET versions older than 8.
    internal static uint ResolveLauncherMajor(byte[] payloadBytes, string configSource)
    {
        var host = (uint)Environment.Version.Major;
        try
        {
            var target = NativePacker.ResolvePayloadTarget(payloadBytes, configSource);
            return target.IsNetCoreApp && target.Major >= NativePacker.MinPayloadMajor
                ? target.Major
                : host;
        }
        catch (InvalidOperationException)
        {
            return host;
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
            Trace.WriteLine($"ManagedLauncherPacker: failed to delete partial output ({ex.GetType().Name})");
        }
    }
}
