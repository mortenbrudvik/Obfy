using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Obfy.Core.Utilities;

/// <summary>
/// Portable packing path only (<c>packing.rid: portable</c>). Compiles a framework-dependent
/// managed host matching the payload's PE subsystem (GUI or console) that embeds the obfuscated
/// assembly as a manifest resource and invokes its entry point via
/// <see cref="System.Runtime.Loader.AssemblyLoadContext"/>. Run with
/// <c>dotnet {name}.launcher.exe</c> next to the generated <c>{name}.launcher.runtimeconfig.json</c>.
/// The original obfuscated assembly is left in place. Default packing is the native win-x64 host.
/// </summary>
public static class ManagedLauncherPacker
{
    private const string ResourceName = "packed.dll";
    private const string LauncherSuffix = ".launcher.exe";

    private static readonly string HostSource = $$"""
        using System;
        using System.IO;
        using System.Reflection;
        using System.Runtime.ExceptionServices;
        using System.Runtime.InteropServices;
        using System.Runtime.Loader;
        using System.Threading;
        using System.Threading.Tasks;

        internal static class PackedHost
        {
            private static int _defaultUnmanagedHooked;

            private static int Main(string[] args)
            {
                try
                {
                    using var stream = typeof(PackedHost).Assembly.GetManifestResourceStream("{{ResourceName}}");
                    if (stream == null)
                    {
                        Console.Error.WriteLine("Packed host: embedded resource '{{ResourceName}}' was not found.");
                        return 1;
                    }

                    using var payload = new MemoryStream();
                    stream.CopyTo(payload);
                    var bytes = payload.ToArray();
                    // LoadFromStream has no mapped image, so the in-assembly decryptor leaves
                    // method IL ciphertext. Undo that XOR before the load.
                    Obfy.Runtime.MethodImageDecryptor.Decrypt(bytes);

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

                    var assembly = alc.LoadFromStream(new MemoryStream(bytes));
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
    /// Emits <c>{name}.launcher.exe</c> and <c>{name}.launcher.runtimeconfig.json</c> beside
    /// <paramref name="assemblyPath"/>. The launcher is compiled against the Obfy process's runtime, so
    /// the runtimeconfig targets the newer of that runtime and the packed assembly's own target
    /// (<c>TargetFrameworkAttribute</c> / the sibling JSON of <paramref name="runtimeConfigSourcePath"/>),
    /// and keeps that JSON's other frameworks and <c>configProperties</c>.
    /// Throws <see cref="InvalidOperationException"/> when the module has no entry point or emit fails.
    /// Partial output files are deleted on failure.
    /// </summary>
    public static string Pack(string assemblyPath, string? runtimeConfigSourcePath = null) =>
        Pack(assemblyPath, runtimeConfigSourcePath, signingKey: null);

    internal static string Pack(string assemblyPath, string? runtimeConfigSourcePath, StrongNameKey? signingKey)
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

        var compilation = CSharpCompilation.Create(
            "ObfyLauncher",
            new[]
            {
                CSharpSyntaxTree.ParseText(HostSource),
                CSharpSyntaxTree.ParseText(ReadMethodImageDecryptorSource())
            },
            references,
            new CSharpCompilationOptions(outputKind, optimizationLevel: OptimizationLevel.Release));

        var resource = new ResourceDescription(ResourceName, () => File.OpenRead(assemblyPath), isPublic: true);
        try
        {
            if (signingKey is null)
            {
                using var output = File.Create(launcherPath);
                EmitLauncher(compilation, resource, output);
            }
            else
            {
                using var ms = new MemoryStream();
                EmitLauncher(compilation, resource, ms);
                using var launcherModule = ModuleDefMD.Load(ms.ToArray());
                launcherModule.Write(launcherPath, new ModuleWriterOptions(launcherModule) { StrongNameKey = signingKey });
            }

            var configSource = runtimeConfigSourcePath ?? assemblyPath;
            File.WriteAllText(
                runtimeConfigPath,
                NativePacker.BuildRuntimeConfig(ResolveLauncherMajor(payloadBytes, configSource), configSource));
            return launcherPath;
        }
        catch
        {
            TryDelete(launcherPath);
            TryDelete(runtimeConfigPath);
            throw;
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

    // The launcher needs at least the runtime it was compiled against (Obfy's own), and a newer
    // payload needs its own runtime; an unresolvable or non-.NET Core payload keeps the host's.
    private static uint ResolveLauncherMajor(byte[] payloadBytes, string configSource)
    {
        var host = (uint)Environment.Version.Major;
        try
        {
            var target = NativePacker.ResolvePayloadTarget(payloadBytes, configSource);
            return target.IsNetCoreApp ? Math.Max(host, target.Major) : host;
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
