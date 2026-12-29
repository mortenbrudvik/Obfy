using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Tests for PF-19 user-mode external dumper resistance (<c>advapi32!SetSecurityInfo</c> process
/// DACL hardening + <c>kernel32!SetErrorMode</c> crash-dump UI suppression in <see cref="AntiDumpObfuscator"/>).
/// </summary>
public sealed class Wave16ExternalAntiDumpTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-w16-antidump-" + Guid.NewGuid().ToString("N"));

    public Wave16ExternalAntiDumpTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task AntiDump_InjectsHardenExternalAccess_WithAdvapi32DaclAndZeroLdstr()
    {
        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "ExtAntiDumpIl", """
            namespace ExtAntiDumpIl;
            public static class Probe { public static int Ping() => 42; }
            """);

        using var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath));
        var settings = new ObfySettings { Level = ObfuscationLevel.Custom };
        settings.Protection.AntiDump = true;

        var context = PipelineContext.ForAssembly(module, settings);
        var result = await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance).ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var dump = module.Types.Single(t => t.Name == "<AntiDump>");
        var harden = dump.FindMethod("HardenExternalAccess").ShouldNotBeNull();
        var wipe = dump.FindMethod("Wipe").ShouldNotBeNull();

        // Wipe calls HardenExternalAccess inside a dedicated catch handler.
        wipe.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "HardenExternalAccess").ShouldBeTrue();
        wipe.Body.ExceptionHandlers.Count.ShouldBeGreaterThanOrEqualTo(3);

        // All required Windows DACL / WER P/Invokes exist on <AntiDump>.
        dump.Methods.Any(m => m.IsPinvokeImpl && m.ImplMap?.Name == "SetSecurityInfo").ShouldBeTrue();
        dump.Methods.Any(m => m.IsPinvokeImpl && m.ImplMap?.Name == "ConvertStringSecurityDescriptorToSecurityDescriptorW").ShouldBeTrue();
        dump.Methods.Any(m => m.IsPinvokeImpl && m.ImplMap?.Name == "GetSecurityDescriptorDacl").ShouldBeTrue();
        dump.Methods.Any(m => m.IsPinvokeImpl && m.ImplMap?.Name == "LocalFree").ShouldBeTrue();
        dump.Methods.Any(m => m.IsPinvokeImpl && m.ImplMap?.Name == "SetErrorMode").ShouldBeTrue();

        // Zero plaintext ldstr instructions anywhere on <AntiDump> (SDDL emitted via InlineStringEmitter).
        foreach (var method in dump.Methods.Where(m => m.HasBody))
        {
            method.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr)
                .ShouldBeFalse($"<AntiDump>.{method.Name} must not contain plaintext ldstr");
        }

        // LocalFree runs inside a finally block so the allocated SECURITY_DESCRIPTOR never leaks.
        harden.Body.ExceptionHandlers.Any(eh => eh.HandlerType == ExceptionHandlerType.Finally).ShouldBeTrue();
        harden.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "LocalFree").ShouldBeTrue();
    }

    [Fact]
    public async Task AntiDump_ExternalOpenProcessVmRead_IsDeniedForProtectedChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Build a protected library whose module initializer runs <AntiDump>.Wipe(), plus a child
        // console runner that loads it, prints READY, and waits on stdin until released.
        const string libSource = """
            namespace ExtAntiDumpChild;
            public static class ProtectedLib
            {
                public static int Value() => 77;
            }
            """;

        const string runnerSource = """
            using System;
            using System.Runtime.Loader;
            internal static class Program
            {
                private static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("ext-antidump");
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    var val = (int)asm.GetType("ExtAntiDumpChild.ProtectedLib")!.GetMethod("Value")!.Invoke(null, null)!;
                    Console.WriteLine("READY:" + val);
                    Console.Out.Flush();
                    Console.ReadLine();
                    return 0;
                }
            }
            """;

        var libPath = CoreServicesTestSupport.CompileLibrary(_dir, "ExtAntiDumpChild", libSource);
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "ExtAntiDumpRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);
        var obfLibPath = Path.Combine(_dir, "ExtAntiDumpChild.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(libPath)))
        {
            var settings = new ObfySettings { Level = ObfuscationLevel.Custom };
            settings.Protection.AntiDump = true;
            var context = PipelineContext.ForAssembly(module, settings);
            var result = await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance).ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            module.Write(obfLibPath);
        }

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"\"{runnerPath}\" \"{obfLibPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        proc.Start().ShouldBeTrue();

        try
        {
            var readyLine = await proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (readyLine != "READY:77")
            {
                var stderr = await proc.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
                readyLine.ShouldBe("READY:77", $"Child exited early. stderr={stderr}");
            }

            const uint processVmRead = 0x0010;
            const uint processQueryLimitedInformation = 0x1000;
            const uint synchronize = 0x00100000;
            const int errorAccessDenied = 5;

            // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION must remain allowed so wait/exit-code checks work.
            var limitedHandle = OpenProcess(synchronize | processQueryLimitedInformation, false, proc.Id);
            limitedHandle.ShouldNotBe(IntPtr.Zero, "SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION must stay permitted");
            CloseHandle(limitedHandle);

            // External OpenProcess(PROCESS_VM_READ) must be denied for non-elevated callers (ERROR_ACCESS_DENIED).
            // Elevated processes with SeDebugPrivilege can bypass a user-mode DACL by OS design.
            if (!IsRunningElevatedOnWindows())
            {
                var vmReadHandle = OpenProcess(processVmRead, false, proc.Id);
                var err = Marshal.GetLastWin32Error();
                if (vmReadHandle != IntPtr.Zero)
                    CloseHandle(vmReadHandle);

                vmReadHandle.ShouldBe(IntPtr.Zero, "Non-elevated external OpenProcess(PROCESS_VM_READ) must be denied by the hardened DACL");
                err.ShouldBe(errorAccessDenied);
            }

            await proc.StandardInput.WriteLineAsync("exit");
            await proc.StandardInput.FlushAsync();
            proc.WaitForExit(15_000).ShouldBeTrue("Protected child process must exit cleanly");
            proc.ExitCode.ShouldBe(0);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            }
        }
    }

    private static void WriteRuntimeConfig(string assemblyPath)
    {
        var major = Environment.Version.Major;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.0",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.0.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"), json);
    }

    private static bool IsRunningElevatedOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
