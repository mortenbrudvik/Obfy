using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace Obfy.Runtime;

/// <summary>
/// In-memory payload loader invoked from the native host via <c>UnmanagedCallersOnly</c>.
/// Uses <see cref="AssemblyLoadContext.Default"/> (hostfxr component hosting; matches the
/// anti-tamper <c>LoadFromStream</c> skip). Windows command-line args come from
/// <see cref="Environment.GetCommandLineArgs"/>; POSIX hosts forward <c>argc</c>/<c>argv</c> via
/// <see cref="ObfyPackedSetArgs"/> before invoking <see cref="ObfyPackedRun"/>.
/// </summary>
public static class PackedBootstrap
{
    private const string HostDigestAppContextKey = "Obfy.PackedHostDigest";
    private const string NativeVmExecAppContextKey = "Obfy.NativeVmExec";
    private const int HostDigestLength = 32;
    private const int MethodCryptEnvelopeSize = 60;
    private static int _resolvingHooked;
    private static string[]? s_posixArgs;

    [UnmanagedCallersOnly(EntryPoint = "ObfyPackedWarmup")]
    public static int ObfyPackedWarmup() => 0;

    [UnmanagedCallersOnly(EntryPoint = "ObfyPackedSetNativeVm")]
    public static void ObfyPackedSetNativeVm(IntPtr execFnPtr)
    {
        AppContext.SetData(NativeVmExecAppContextKey, execFnPtr);
    }

    [UnmanagedCallersOnly(EntryPoint = "ObfyPackedSetArgs")]
    public static void ObfyPackedSetArgs(int argc, IntPtr argv)
    {
        if (argc <= 1 || argv == IntPtr.Zero)
        {
            s_posixArgs = Array.Empty<string>();
            return;
        }

        var args = new string[argc - 1];
        for (var i = 1; i < argc; i++)
        {
            var ptr = Marshal.ReadIntPtr(argv, i * IntPtr.Size);
            args[i - 1] = ptr == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
        }

        s_posixArgs = args;
    }

    [UnmanagedCallersOnly(EntryPoint = "ObfyPackedRun")]
    public static int ObfyPackedRun(IntPtr payload, int length, IntPtr hostDigest, int hostDigestLen)
    {
        var posixArgs = Interlocked.Exchange(ref s_posixArgs, null);
        try
        {
            if (payload == IntPtr.Zero || length <= 0)
            {
                if (hostDigest != IntPtr.Zero && hostDigestLen == HostDigestLength)
                    ZeroUnmanagedMemory(hostDigest, HostDigestLength);
                Console.Error.WriteLine("Packed host: invalid payload.");
                return 1;
            }

            if (hostDigest == IntPtr.Zero || hostDigestLen != HostDigestLength)
            {
                ZeroUnmanagedMemory(payload, length);
                Console.Error.WriteLine("Packed host: invalid host digest.");
                return 1;
            }

            var digest = new byte[HostDigestLength];
            string digestHex;
            try
            {
                Marshal.Copy(hostDigest, digest, 0, HostDigestLength);
                digestHex = Convert.ToHexString(digest).ToLowerInvariant();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(digest);
                ZeroUnmanagedMemory(hostDigest, HostDigestLength);
            }

            AppContext.SetData(HostDigestAppContextKey, digestHex);

            var bytes = GC.AllocateArray<byte>(length, pinned: true);
            byte[]? peBytes = null;
            byte[]? mcMagic = null;
            byte[]? mcKeyMask = null;
            Assembly assembly;
            try
            {
                try
                {
                    Marshal.Copy(payload, bytes, 0, length);
                }
                finally
                {
                    // Scrub the native plaintext PE buffer immediately so it does not linger in heap
                    // while the app runs; host.c's SecureZeroMemory remains a backstop.
                    ZeroUnmanagedMemory(payload, length);
                }

                // Overlay decryption yields either an optional 60-byte OM3\x01 descriptor + PE,
                // or a legacy plain PE starting with MZ. Method IL is still stream-cipher encrypted,
                // and LoadFromStream does not map a module the in-assembly decryptor can patch.
                byte[] imageBytes;
                if (bytes.Length > MethodCryptEnvelopeSize &&
                    bytes[0] == 0x4F && bytes[1] == 0x4D && bytes[2] == 0x33 && bytes[3] == 0x01)
                {
                    mcMagic = GC.AllocateArray<byte>(MethodImageDecryptor.MagicLength, pinned: true);
                    mcKeyMask = GC.AllocateArray<byte>(MethodImageDecryptor.MasterKeySize, pinned: true);
                    Buffer.BlockCopy(bytes, 4, mcMagic, 0, MethodImageDecryptor.MagicLength);
                    var nonceLo = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20, 4));
                    var nonceHi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4));
                    Buffer.BlockCopy(bytes, 28, mcKeyMask, 0, MethodImageDecryptor.MasterKeySize);

                    peBytes = GC.AllocateArray<byte>(bytes.Length - MethodCryptEnvelopeSize, pinned: true);
                    Buffer.BlockCopy(bytes, MethodCryptEnvelopeSize, peBytes, 0, peBytes.Length);
                    CryptographicOperations.ZeroMemory(bytes);

                    MethodImageDecryptor.Decrypt(peBytes, mcMagic, nonceLo, nonceHi, mcKeyMask);
                    CryptographicOperations.ZeroMemory(mcMagic);
                    CryptographicOperations.ZeroMemory(mcKeyMask);
                    imageBytes = peBytes;
                }
                else
                {
                    MethodImageDecryptor.Decrypt(bytes);
                    imageBytes = bytes;
                }

                var alc = AssemblyLoadContext.Default;
                RegisterDefaultResolvers(alc);

                using var ms = new MemoryStream(imageBytes, writable: false);
                assembly = alc.LoadFromStream(ms);
            }
            finally
            {
                if (mcMagic is not null)
                    CryptographicOperations.ZeroMemory(mcMagic);
                if (mcKeyMask is not null)
                    CryptographicOperations.ZeroMemory(mcKeyMask);
                if (peBytes is not null)
                    CryptographicOperations.ZeroMemory(peBytes);
                CryptographicOperations.ZeroMemory(bytes);
            }

            var entry = assembly.EntryPoint;
            if (entry == null)
            {
                Console.Error.WriteLine("Packed host: payload assembly has no entry point.");
                return 1;
            }

            // Do NOT set the entry assembly here. Assembly.GetEntryAssembly() stays null for a packed payload on
            // purpose: the anti-tamper check uses that together with AppContext["Obfy.PackedHostDigest"] to verify
            // the native host forwarded its authenticated binding hash without hashing the native stub as a PE.
            var args = posixArgs ?? GetCommandLineArgsFallback();
            return InvokeEntryPoint(entry, args);
        }
        // Keep catching Main exceptions here and returning 1 rather than letting them escape
        // [UnmanagedCallersOnly] or crashing a dedicated thread via CoreCLR (0xE0434352 / WER).
        // That preserves the ExitCode == 1 + stderr trace contract shared with ManagedLauncherPacker;
        // uncaught exceptions on secondary threads still reach AppDomain.CurrentDomain.UnhandledException.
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

    private static string[] GetCommandLineArgsFallback()
    {
        var all = Environment.GetCommandLineArgs();
        return all.Length <= 1 ? Array.Empty<string>() : all[1..];
    }

    internal static bool RegisterDefaultResolvers(AssemblyLoadContext alc)
    {
        if (Interlocked.Exchange(ref _resolvingHooked, 1) != 0)
            return false;

        alc.Resolving += ResolveSibling;
        alc.ResolvingUnmanagedDll += ResolveUnmanagedSibling;
        return true;
    }

    /// <summary>
    /// Runs the payload's entry point and maps its result to the process exit code the way the
    /// runtime's own app host does: an <c>int</c> / <c>Task&lt;int&gt;</c> is the code, and a
    /// <c>void</c> / <c>Task</c> Main exits with <see cref="Environment.ExitCode"/> (0 unless the
    /// payload set it). On Windows, entry points marked with <see cref="STAThreadAttribute"/> are
    /// dispatched to an STA thread when the current thread is not already STA.
    /// </summary>
    internal static int InvokeEntryPoint(MethodBase entry, string[] args)
    {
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
                    exitCode = InvokeEntryPointCore(entry, args);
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

        return InvokeEntryPointCore(entry, args);
    }

    private static int InvokeEntryPointCore(MethodBase entry, string[] args)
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

        return result is int code ? code : Environment.ExitCode;
    }

    private static Assembly? ResolveSibling(AssemblyLoadContext context, AssemblyName name)
    {
        if (string.IsNullOrEmpty(name.Name))
            return null;
        var fileName = name.Name + ".dll";
        var probe = Path.Combine(AppContext.BaseDirectory, fileName);
        if (!File.Exists(probe) && !string.IsNullOrEmpty(name.CultureName))
            probe = Path.Combine(AppContext.BaseDirectory, name.CultureName, fileName);
        return File.Exists(probe) ? context.LoadFromAssemblyPath(probe) : null;
    }

    private static IntPtr ResolveUnmanagedSibling(Assembly requestingAssembly, string unmanagedDllName) =>
        ResolveUnmanagedFromBaseDirectory(AppContext.BaseDirectory, unmanagedDllName);

    internal static string CurrentNativeRid()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()
        };
        if (OperatingSystem.IsWindows())
            return "win-" + arch;
        if (OperatingSystem.IsMacOS())
            return "osx-" + arch;
        if (OperatingSystem.IsLinux())
            return "linux-" + arch;
        return arch;
    }

    internal static IReadOnlyList<string> GetUnmanagedCandidateNames(string unmanagedDllName) =>
        GetUnmanagedCandidateNamesForPlatform(
            unmanagedDllName,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS());

    internal static IReadOnlyList<string> GetUnmanagedCandidateNamesForPlatform(
        string unmanagedDllName,
        bool isWindows,
        bool isLinux,
        bool isMacOs)
    {
        var candidates = new List<string> { unmanagedDllName };

        void AddUnique(string candidate)
        {
            var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!candidates.Any(existing => string.Equals(existing, candidate, comparison)))
                candidates.Add(candidate);
        }

        if (isWindows)
        {
            if (!unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                AddUnique(unmanagedDllName + ".dll");
            return candidates;
        }

        if (isLinux)
        {
            var hasSo = unmanagedDllName.EndsWith(".so", StringComparison.Ordinal)
                || unmanagedDllName.Contains(".so.", StringComparison.Ordinal);
            if (!hasSo)
                AddUnique(unmanagedDllName + ".so");

            var fileName = Path.GetFileName(unmanagedDllName);
            if (!string.IsNullOrEmpty(fileName) && !fileName.StartsWith("lib", StringComparison.Ordinal))
            {
                var dir = Path.GetDirectoryName(unmanagedDllName);
                var prefixed = string.IsNullOrEmpty(dir) ? "lib" + fileName : Path.Combine(dir, "lib" + fileName);
                AddUnique(prefixed);
                if (!hasSo)
                    AddUnique(prefixed + ".so");
            }

            return candidates;
        }

        if (isMacOs)
        {
            var hasDylib = unmanagedDllName.EndsWith(".dylib", StringComparison.Ordinal);
            if (!hasDylib)
                AddUnique(unmanagedDllName + ".dylib");

            var fileName = Path.GetFileName(unmanagedDllName);
            if (!string.IsNullOrEmpty(fileName) && !fileName.StartsWith("lib", StringComparison.Ordinal))
            {
                var dir = Path.GetDirectoryName(unmanagedDllName);
                var prefixed = string.IsNullOrEmpty(dir) ? "lib" + fileName : Path.Combine(dir, "lib" + fileName);
                AddUnique(prefixed);
                if (!hasDylib)
                    AddUnique(prefixed + ".dylib");
            }
        }

        return candidates;
    }

    internal static IntPtr ResolveUnmanagedFromBaseDirectory(string baseDirectory, string unmanagedDllName)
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

        return TryLoadUnmanagedFromDirectory(
            Path.Combine(baseDirectory, "runtimes", CurrentNativeRid(), "native"),
            unmanagedDllName);
    }

    private static IntPtr TryLoadUnmanagedFromDirectory(string directory, string unmanagedDllName)
    {
        string fullDir;
        try
        {
            fullDir = Path.GetFullPath(directory);
            if (!fullDir.EndsWith(Path.DirectorySeparatorChar))
                fullDir += Path.DirectorySeparatorChar;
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

        foreach (var candidateName in GetUnmanagedCandidateNames(unmanagedDllName))
        {
            string fullCandidate;
            try
            {
                fullCandidate = Path.GetFullPath(Path.Combine(fullDir, candidateName));
            }
            catch (Exception ex) when (ex is ArgumentException
                or NotSupportedException
                or PathTooLongException
                or System.Security.SecurityException)
            {
                continue;
            }

            if (!fullCandidate.StartsWith(fullDir, comparison) || Path.EndsInDirectorySeparator(fullCandidate))
                continue;

            if (NativeLibrary.TryLoad(fullCandidate, out var handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    internal static void ZeroUnmanagedMemory(IntPtr destination, int length)
    {
        if (destination == IntPtr.Zero || length <= 0)
            return;

        var offset = 0;
        var qwordEnd = length & ~7;
        while (offset < qwordEnd)
        {
            Marshal.WriteInt64(destination, offset, 0L);
            offset += 8;
        }

        while (offset < length)
        {
            Marshal.WriteByte(destination, offset, 0);
            offset++;
        }
    }
}
