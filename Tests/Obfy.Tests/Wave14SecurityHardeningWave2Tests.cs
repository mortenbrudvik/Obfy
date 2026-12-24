using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Autofac;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Runtime;
using Obfy.Tests.CoreServices;
using Shouldly;
using Xunit;

namespace Obfy.Tests;

public sealed class Wave14SecurityHardeningWave2Tests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave14-w2");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    #region Helpers

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
            dir = dir.Parent;
        dir.ShouldNotBeNull("Could not locate Obfy.sln above test output directory.");
        return dir!.FullName;
    }

    private static byte[] LoadResourceBytes(string resourceName)
    {
        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(resourceName);
        stream.ShouldNotBeNull($"Missing embedded resource {resourceName}");
        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        return ms.ToArray();
    }

    private static int FindOverlayOffset(byte[] packed)
    {
        var magic = NativePacker.Magic;
        for (var i = 0; i <= packed.Length - NativePacker.OverlayHeader.Size; i++)
        {
            if (packed.AsSpan(i, magic.Length).SequenceEqual(magic) &&
                BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(i + NativePacker.OverlayHeader.VersionOffset)) == NativePacker.OverlayHeader.Version &&
                BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(i + NativePacker.OverlayHeader.HeaderSizeOffset)) == NativePacker.OverlayHeader.Size)
            {
                return i;
            }
        }
        return -1;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments = "")
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var exited = proc.WaitForExit(30_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
        exited.ShouldBeTrue($"Timed out running {fileName} {arguments}");
        proc.WaitForExit();
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static IContainer BuildContainer() => CoreServicesTestSupport.BuildContainer();

    private static async Task<(ObfuscationResult Result, PipelineContext Context)> RunAssemblyPipelineAsync(
        string inputPath,
        string outputPath,
        ObfySettings settings)
    {
        using var container = BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        if (result.Success)
            await processor.SaveAsync(context, outputPath);
        return (result, context);
    }

    private static byte[] BuildSyntheticPe32Plus(
        out int textOff,
        out int rdataOff,
        out int pdataOff,
        out int rsrcOff,
        out int sentinelOff)
    {
        // Minimal PE32+ image with sections in order: .text, .rdata, .pdata, .data (sentinel), .rsrc.
        const int peOff = 0x80;
        const int optSize = 240; // PE32+ optional header (112 + 16*8)
        const int numSections = 5;
        const int secSize = 40;
        const int secTableOff = peOff + 24 + optSize;
        const int headerEnd = secTableOff + numSections * secSize; // 0x250 -> align raw sections to 0x400

        textOff = 0x400;
        rdataOff = 0x440;
        pdataOff = 0x480;
        sentinelOff = 0x4C0;
        rsrcOff = 0x500;
        const int secLen = 0x40;
        var image = new byte[0x540];
        _ = headerEnd;

        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x3C), peOff);
        image[peOff] = (byte)'P';
        image[peOff + 1] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peOff + 4), 0x8664); // AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peOff + 6), numSections);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peOff + 20), optSize);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peOff + 24), 0x020B); // PE32+
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(peOff + 24 + 108), 16u);

        void WriteSec(int index, ReadOnlySpan<byte> name8, int rawPtr, int rawSize, uint va)
        {
            var s = secTableOff + index * secSize;
            name8.CopyTo(image.AsSpan(s, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 8), (uint)rawSize);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 12), va);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 16), (uint)rawSize);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 20), (uint)rawPtr);
        }

        WriteSec(0, ".text\0\0\0"u8, textOff, secLen, 0x1000);
        WriteSec(1, ".rdata\0\0"u8, rdataOff, secLen, 0x2000);
        WriteSec(2, ".pdata\0\0"u8, pdataOff, secLen, 0x3000);
        WriteSec(3, ".data\0\0\0"u8, sentinelOff, secLen, 0x4000);
        WriteSec(4, ".rsrc\0\0\0"u8, rsrcOff, secLen, 0x5000);

        for (var i = 0; i < secLen; i++)
        {
            image[textOff + i] = (byte)(0x10 + i);
            image[rdataOff + i] = (byte)(0x50 + i);
            image[pdataOff + i] = (byte)(0x90 + i);
            image[rsrcOff + i] = (byte)(0xC0 + i);
        }
        NativePacker.Sentinel.CopyTo(image.AsSpan(sentinelOff));
        return image;
    }

    private static byte[] BuildSyntheticElf64Extended(
        out int textOff,
        out int rodataOff,
        out int dataRelRoOff,
        out int initArrayOff,
        out int sentinelOff)
    {
        // Sections: 0=NULL, 1=.text, 2=.rodata, 3=.data.rel.ro, 4=.init_array, 5=.data, 6=.shstrtab
        var strTab = "\0.text\0.rodata\0.data.rel.ro\0.init_array\0.data\0.shstrtab\0"u8.ToArray();
        const int ehdrSize = 64;
        const int shEntSize = 64;
        const int shNum = 7;
        const int secLen = 32;

        textOff = ehdrSize;
        rodataOff = textOff + secLen;
        dataRelRoOff = rodataOff + secLen;
        initArrayOff = dataRelRoOff + secLen;
        sentinelOff = initArrayOff + secLen;
        var shStrTabOff = sentinelOff + 16;
        var shOff = shStrTabOff + strTab.Length;
        var image = new byte[shOff + shNum * shEntSize];

        image[0] = 0x7F;
        image[1] = (byte)'E';
        image[2] = (byte)'L';
        image[3] = (byte)'F';
        image[4] = 2; // ELFCLASS64
        image[5] = 1; // ELFDATA2LSB
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(40), (ulong)shOff);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(58), shEntSize);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(60), shNum);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(62), 6); // e_shstrndx

        strTab.CopyTo(image.AsSpan(shStrTabOff));

        int NameOffset(string name) => Encoding.ASCII.GetString(strTab).IndexOf("\0" + name + "\0", StringComparison.Ordinal) + 1;

        void WriteShdr(int index, string name, uint type, int off, int size)
        {
            var s = shOff + index * shEntSize;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s), (uint)NameOffset(name));
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 4), type);
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 24), (ulong)off);
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 32), (ulong)size);
        }

        WriteShdr(1, ".text", 1u, textOff, secLen);
        WriteShdr(2, ".rodata", 1u, rodataOff, secLen);
        WriteShdr(3, ".data.rel.ro", 1u, dataRelRoOff, secLen);
        WriteShdr(4, ".init_array", 14u, initArrayOff, secLen);
        WriteShdr(5, ".data", 1u, sentinelOff, 16);
        WriteShdr(6, ".shstrtab", 3u, shStrTabOff, strTab.Length);

        for (var i = 0; i < secLen; i++)
        {
            image[textOff + i] = (byte)(0x11 + i);
            image[rodataOff + i] = (byte)(0x33 + i);
            image[dataRelRoOff + i] = (byte)(0x55 + i);
            image[initArrayOff + i] = (byte)(0x77 + i);
        }
        NativePacker.Sentinel.CopyTo(image.AsSpan(sentinelOff));
        return image;
    }

    private static byte[] BuildSyntheticMachO64Extended(
        out int textOff,
        out int textConstOff,
        out int dataConstOff,
        out int modInitOff,
        out int sentinelOff)
    {
        // Load commands:
        //   __TEXT (__text, __const)
        //   __DATA_CONST (__const, __mod_init_func)
        //   __DATA (__data holding OBPYOVL1 sentinel)
        const int textCmdSize = 72 + 2 * 80;
        const int dataConstCmdSize = 72 + 2 * 80;
        const int dataCmdSize = 72 + 80;
        const int cmdsSize = textCmdSize + dataConstCmdSize + dataCmdSize;
        const int secLen = 32;

        textOff = 32 + cmdsSize;
        textConstOff = textOff + secLen;
        dataConstOff = textConstOff + secLen;
        modInitOff = dataConstOff + secLen;
        sentinelOff = modInitOff + secLen;
        var image = new byte[sentinelOff + 16];

        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0), 0xFEEDFACFu); // MH_MAGIC_64
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(4), 0x0100000Cu); // CPU_TYPE_ARM64
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(16), 3);          // ncmds
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(20), cmdsSize);

        void WriteSection(int secHeaderOff, ReadOnlySpan<byte> sectName, ReadOnlySpan<byte> segName, int fileOff, int size)
        {
            sectName.CopyTo(image.AsSpan(secHeaderOff, sectName.Length));
            segName.CopyTo(image.AsSpan(secHeaderOff + 16, segName.Length));
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(secHeaderOff + 40), (ulong)size);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(secHeaderOff + 48), (uint)fileOff);
        }

        // __TEXT
        var c = 32;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), textCmdSize);
        "__TEXT"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 2);
        WriteSection(c + 72, "__text"u8, "__TEXT"u8, textOff, secLen);
        WriteSection(c + 72 + 80, "__const"u8, "__TEXT"u8, textConstOff, secLen);

        // __DATA_CONST
        c += textCmdSize;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), dataConstCmdSize);
        "__DATA_CONST"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 2);
        WriteSection(c + 72, "__const"u8, "__DATA_CONST"u8, dataConstOff, secLen);
        WriteSection(c + 72 + 80, "__mod_init_func"u8, "__DATA_CONST"u8, modInitOff, secLen);

        // __DATA
        c += dataConstCmdSize;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), dataCmdSize);
        "__DATA"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 1);
        WriteSection(c + 72, "__data"u8, "__DATA"u8, sentinelOff, 16);

        for (var i = 0; i < secLen; i++)
        {
            image[textOff + i] = (byte)(0x21 + i);
            image[textConstOff + i] = (byte)(0x41 + i);
            image[dataConstOff + i] = (byte)(0x61 + i);
            image[modInitOff + i] = (byte)(0x81 + i);
        }
        NativePacker.Sentinel.CopyTo(image.AsSpan(sentinelOff));
        return image;
    }

    #endregion

    #region AUD-007 & AUD-008

    [Theory]
    [InlineData("Obfy.NativeHost.exe", NativePacker.EmbeddedName, Machine.Amd64)]
    [InlineData("Obfy.NativeHost.win-arm64.exe", NativePacker.EmbeddedWinArm64Name, Machine.Arm64)]
    public void NativeHostDist_StrippedPeHeaders_NoExportsNoDebugNoDosStubNoRich_AndNoSensitiveStrings(
        string fileName,
        string embeddedResourceName,
        Machine expectedMachine)
    {
        var distPath = Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost", "dist", fileName);
        var distBytes = File.ReadAllBytes(distPath);
        var embeddedBytes = LoadResourceBytes(embeddedResourceName);
        distBytes.ShouldBe(embeddedBytes, $"{embeddedResourceName} must match dist/{fileName}");

        var peOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(distBytes.AsSpan(0x3C));
        peOff.ShouldBeGreaterThanOrEqualTo(0x40);
        BinaryPrimitives.ReadUInt32LittleEndian(distBytes.AsSpan(peOff + 8)).ShouldBe(0u, "COFF TimeDateStamp must be 0.");
        for (var i = 0x40; i < peOff; i++)
            distBytes[i].ShouldBe((byte)0, $"DOS stub/Rich header byte at 0x{i:X} must be zeroed.");

        using (var pe = new PEReader(new MemoryStream(distBytes, writable: false)))
        {
            pe.PEHeaders.CoffHeader.Machine.ShouldBe(expectedMachine);
            var hdr = pe.PEHeaders.PEHeader.ShouldNotBeNull();
            hdr.Magic.ShouldBe(PEMagic.PE32Plus);
            hdr.CorHeaderTableDirectory.Size.ShouldBe(0);
            hdr.ExportTableDirectory.Size.ShouldBe(0, "Export directory must be stripped.");
            hdr.ExportTableDirectory.RelativeVirtualAddress.ShouldBe(0);
            hdr.DebugTableDirectory.Size.ShouldBe(0, "Debug directory must be stripped.");
            hdr.DebugTableDirectory.RelativeVirtualAddress.ShouldBe(0);
        }

        string[] forbiddenBoth =
        [
            "Obfy",
            "get_hostfxr_path",
            "OJT1",
            "Packed host",
            "CORECLR_ENABLE_PROFILING",
            "NtQueryInformationProcess",
            "NtSetInformationThread"
        ];
        foreach (var text in forbiddenBoth)
        {
            distBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text))
                .ShouldBe(-1, $"UTF-8 '{text}' must not appear in {fileName}");
            distBytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text))
                .ShouldBe(-1, $"UTF-16LE '{text}' must not appear in {fileName}");
        }

        distBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("DOS mode"))
            .ShouldBe(-1, $"DOS stub text must not appear in {fileName}");
        distBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Rich"))
            .ShouldBe(-1, $"Rich header marker must not appear in {fileName}");

        // host.c stack-decodes UTF-16LE L"ntdll.dll" so zero UTF-16LE occurrences may exist.
        // Microsoft's pinned static libnethost.lib 8.0.6 contains a single ASCII "ntdll.dll"
        // adjacent to "RtlGetVersion" for Windows version detection.
        distBytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("ntdll.dll"))
            .ShouldBe(-1, $"UTF-16LE 'ntdll.dll' must not appear in {fileName}");
        var ntdllAscii = Encoding.ASCII.GetBytes("ntdll.dll");
        var firstIdx = distBytes.AsSpan().IndexOf(ntdllAscii);
        if (firstIdx >= 0)
        {
            var nextIdx = distBytes.AsSpan(firstIdx + ntdllAscii.Length).IndexOf(ntdllAscii);
            nextIdx.ShouldBe(-1, $"Expected at most one ASCII 'ntdll.dll' (from static libnethost.lib) in {fileName}.");
            var nearby = Encoding.ASCII.GetString(distBytes, firstIdx, Math.Min(48, distBytes.Length - firstIdx));
            nearby.ShouldContain("RtlGetVersion", customMessage: $"Unexpected ASCII 'ntdll.dll' outside libnethost.lib in {fileName}.");
        }
    }

    #endregion

    #region AUD-009

    [Fact]
    public void NativeHostSources_EnforceEnvSanitization_ExtraAntiDebugChecks_AndBuildShHardening()
    {
        var nativeDir = Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost");
        var hostC = File.ReadAllText(Path.Combine(nativeDir, "host.c"));
        var hostPosixC = File.ReadAllText(Path.Combine(nativeDir, "host_posix.c"));
        var buildSh = File.ReadAllText(Path.Combine(nativeDir, "build.sh"));

        var hostCCode = Regex.Replace(hostC, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

        // host.c AUD-008 & AUD-009 checks
        hostCCode.ShouldNotContain("OBFY_JIT_TABLE_MAGIC");
        hostCCode.ShouldNotContain("\"OJT1\"");
        hostC.ShouldContain("jit_table_magic_valid");
        hostC.ShouldContain("(flags & (OBFY_FLAG_ANTI_DEBUG | OBFY_FLAG_JIT_HOOK)) != 0u");
        hostC.ShouldContain("enc_env_coreclr_prof_path_32");
        hostC.ShouldContain("enc_env_coreclr_prof_path_64");
        hostC.ShouldContain("enc_env_cor_prof_path_32");
        hostC.ShouldContain("enc_env_cor_prof_path_64");
        hostC.ShouldContain("enc_env_complus_enable_prof");
        hostC.ShouldContain("/* ProcessDebugObjectHandle = 30 */");
        hostC.ShouldContain("nt_query(GetCurrentProcess(), 30u,");
        hostC.ShouldContain("/* ProcessDebugFlags = 31 */");
        hostC.ShouldContain("nt_query(GetCurrentProcess(), 31u,");
        hostC.ShouldNotContain("\"Packed host");
        hostC.ShouldNotContain("L\"Packed host");
        hostC.ShouldNotContain("L\"ntdll.dll\"");
        hostC.ShouldNotContain("\"NtQueryInformationProcess\"");
        hostC.ShouldNotContain("\"NtSetInformationThread\"");
        hostC.ShouldNotContain("L\"CORECLR_ENABLE_PROFILING\"");
        hostC.ShouldNotContain("L\"COMPlus_EnableProfiler\"");

        // host_posix.c AUD-009 checks
        hostPosixC.ShouldContain("(flags & (OBFY_FLAG_ANTI_DEBUG | OBFY_FLAG_JIT_HOOK)) != 0u");
        hostPosixC.ShouldContain("enc_env_ld_preload");
        hostPosixC.ShouldContain("enc_env_dyld_insert");
        hostPosixC.ShouldContain("enc_env_dyld_flat");
        hostPosixC.ShouldNotContain("\"LD_PRELOAD\"");
        hostPosixC.ShouldNotContain("\"DYLD_INSERT_LIBRARIES\"");
        hostPosixC.ShouldNotContain("\"DYLD_FORCE_FLAT_NAMESPACE\"");
        hostPosixC.ShouldNotContain("LD_LIBRARY_PATH");
        hostPosixC.ShouldNotContain("DYLD_LIBRARY_PATH");

        // build.sh AUD-008 checks
        buildSh.ShouldContain("-fvisibility=hidden");
        buildSh.ShouldContain("strip --strip-all");
        buildSh.ShouldContain("strip -x");
    }

    #endregion

    #region AUD-010

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task MethodEncryption_TwoBuilds_EmitDistinctRandomMagicAndNonces_AndRunNativeAndManagedPacked()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            public static class Program
            {
                private static int SecretFormula(int x) => unchecked((x * 11) + 7);
                public static int Main()
                {
                    Console.WriteLine("RES=" + SecretFormula(5));
                    return 0;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave14CryptApp", source);

        var pre1 = Path.Combine(_dir, "build1.pre.exe");
        var pre2 = Path.Combine(_dir, "build2.pre.exe");
        var settings1 = CoreServicesTestSupport.AllOff();
        settings1.Protection.MethodEncryption = true;
        settings1.Packing.Enabled = true;
        settings1.Packing.Rid = "win-x64";

        var (res1, ctx1) = await RunAssemblyPipelineAsync(input, pre1, settings1);
        res1.Success.ShouldBeTrue(res1.ErrorMessage);
        var (res2, ctx2) = await RunAssemblyPipelineAsync(input, pre2, settings1.Clone());
        res2.Success.ShouldBeTrue(res2.ErrorMessage);

        var p1 = ctx1.MethodEncryptionParams.ShouldNotBeNull();
        var p2 = ctx2.MethodEncryptionParams.ShouldNotBeNull();
        var magic1 = p1.GetMagicCopy();
        var magic2 = p2.GetMagicCopy();
        magic1.Length.ShouldBe(MethodEncryptionMetadata.MagicLength);
        magic2.Length.ShouldBe(MethodEncryptionMetadata.MagicLength);
        magic1.ShouldNotBe(magic2);
        magic1.ShouldNotBe(MethodEncryptionMetadata.Magic.ToArray());
        magic2.ShouldNotBe(MethodEncryptionMetadata.Magic.ToArray());
        (p1.TableNonceLo != p2.TableNonceLo || p1.TableNonceHi != p2.TableNonceHi).ShouldBeTrue();

        var pre1Bytes = await File.ReadAllBytesAsync(pre1);
        var pre2Bytes = await File.ReadAllBytesAsync(pre2);
        pre1Bytes.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);
        pre2Bytes.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);

        // Live native-packed execution.
        var nativeOut = Path.Combine(_dir, "Wave14Crypt.native.exe");
        File.Copy(pre1, nativeOut);
        PackingApplicator.Pack(
            nativeOut,
            settings1,
            input,
            new List<string>(),
            out _,
            reportedAssemblyPath: null,
            methodEncryption: ctx1.MethodEncryptionMetadata,
            deferRuntimeStaging: false,
            out _,
            methodEncryptionParams: p1);
        var (natExit, natOut, natErr) = RunProcess(nativeOut);
        natExit.ShouldBe(0, natErr);
        natOut.ShouldContain("RES=62");

        // Live managed-packed (portable) execution.
        var portableSettings = CoreServicesTestSupport.AllOff();
        portableSettings.Protection.MethodEncryption = true;
        portableSettings.Packing.Enabled = true;
        portableSettings.Packing.Rid = "portable";
        var prePortable = Path.Combine(_dir, "portable.pre.exe");
        var (resP, ctxP) = await RunAssemblyPipelineAsync(input, prePortable, portableSettings);
        resP.Success.ShouldBeTrue(resP.ErrorMessage);
        var launcher = PackingApplicator.Pack(
            prePortable,
            portableSettings,
            input,
            new List<string>(),
            out _,
            reportedAssemblyPath: null,
            methodEncryption: ctxP.MethodEncryptionMetadata,
            deferRuntimeStaging: false,
            out _,
            methodEncryptionParams: ctxP.MethodEncryptionParams);
        var (portExit, portOut, portErr) = RunProcess("dotnet", $"\"{launcher}\"");
        portExit.ShouldBe(0, portErr);
        portOut.ShouldContain("RES=62");
    }

    #endregion

    #region AUD-012

    [Fact]
    public void ComputeHostBindingHash_Pe32Plus_DetectsTamperingInRdataAndPdata_IgnoresSentinel()
    {
        var image = BuildSyntheticPe32Plus(out var textOff, out var rdataOff, out var pdataOff, out var rsrcOff, out var sentinelOff);
        var expected = SHA256.HashData(
        [
            .. image.AsSpan(textOff, 0x40),
            .. image.AsSpan(rdataOff, 0x40),
            .. image.AsSpan(pdataOff, 0x40),
            .. image.AsSpan(rsrcOff, 0x40)
        ]);

        var orig = NativePacker.ComputeHostBindingHash(image);
        orig.ShouldBe(expected);

        var patchedSentinel = (byte[])image.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(patchedSentinel.AsSpan(sentinelOff), (ulong)image.Length);
        NativePacker.ComputeHostBindingHash(patchedSentinel).ShouldBe(orig);

        foreach (var off in new[] { textOff, rdataOff, pdataOff, rsrcOff })
        {
            var tampered = (byte[])image.Clone();
            tampered[off] ^= 0x01;
            NativePacker.ComputeHostBindingHash(tampered).ShouldNotBe(orig);
        }
    }

    [Fact]
    public void ComputeHostBindingHash_Elf64_DetectsTamperingInDataRelRoAndInitArray_IgnoresSentinel()
    {
        var image = BuildSyntheticElf64Extended(out var textOff, out var rodataOff, out var dataRelRoOff, out var initArrayOff, out var sentinelOff);
        var expected = SHA256.HashData(
        [
            .. image.AsSpan(textOff, 32),
            .. image.AsSpan(rodataOff, 32),
            .. image.AsSpan(dataRelRoOff, 32),
            .. image.AsSpan(initArrayOff, 32)
        ]);

        var orig = NativePacker.ComputeHostBindingHash(image);
        orig.ShouldBe(expected);

        var patchedSentinel = (byte[])image.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(patchedSentinel.AsSpan(sentinelOff), (ulong)image.Length);
        NativePacker.ComputeHostBindingHash(patchedSentinel).ShouldBe(orig);

        foreach (var off in new[] { textOff, rodataOff, dataRelRoOff, initArrayOff })
        {
            var tampered = (byte[])image.Clone();
            tampered[off] ^= 0x01;
            NativePacker.ComputeHostBindingHash(tampered).ShouldNotBe(orig);
        }
    }

    [Fact]
    public void ComputeHostBindingHash_MachO64_DetectsTamperingInDataConstAndModInitFunc_IgnoresSentinel()
    {
        var image = BuildSyntheticMachO64Extended(out var textOff, out var textConstOff, out var dataConstOff, out var modInitOff, out var sentinelOff);
        var expected = SHA256.HashData(
        [
            .. image.AsSpan(textOff, 32),
            .. image.AsSpan(textConstOff, 32),
            .. image.AsSpan(dataConstOff, 32),
            .. image.AsSpan(modInitOff, 32)
        ]);

        var orig = NativePacker.ComputeHostBindingHash(image);
        orig.ShouldBe(expected);

        var patchedSentinel = (byte[])image.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(patchedSentinel.AsSpan(sentinelOff), (ulong)image.Length);
        NativePacker.ComputeHostBindingHash(patchedSentinel).ShouldBe(orig);

        foreach (var off in new[] { textOff, textConstOff, dataConstOff, modInitOff })
        {
            var tampered = (byte[])image.Clone();
            tampered[off] ^= 0x01;
            NativePacker.ComputeHostBindingHash(tampered).ShouldNotBe(orig);
        }
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task NativePacked_AntiTamper_RejectsSpoofedPackedHostDigest()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("HOST_DIGEST_OK");
                    return 0;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave14DigestApp", source);
        var prePack = Path.Combine(_dir, "Wave14DigestApp.pre.exe");
        var packed = Path.Combine(_dir, "Wave14DigestApp.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.MethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        var (res, ctx) = await RunAssemblyPipelineAsync(input, prePack, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        File.Copy(prePack, packed);
        NativePacker.Pack(
            packed,
            settings,
            input,
            ctx.MethodEncryptionMetadata,
            selfContainedOutputDirectory: null,
            deferRuntimeStaging: false,
            out _,
            ctx.MethodEncryptionParams,
            ctx.AntiTamperHostDigestMarker);

        var (okExit, okOut, okErr) = RunProcess(packed);
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain("HOST_DIGEST_OK");

        var packedBytes = await File.ReadAllBytesAsync(packed);
        var overlayOffset = FindOverlayOffset(packedBytes);
        overlayOffset.ShouldBeGreaterThan(0);
        var header = packedBytes.AsSpan(overlayOffset, NativePacker.OverlayHeader.Size);
        var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var bindingHash = NativePacker.ComputeHostBindingHash(packedBytes.AsSpan(0, overlayOffset));
        var overlayKey = NativePacker.ReconstructKey(header, bindingHash);
        var plainEnvelope = new byte[payloadLen];
        using (var aes = new AesGcm(overlayKey, NativePacker.OverlayHeader.TagSize))
        {
            aes.Decrypt(
                header.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize),
                packedBytes.AsSpan(overlayOffset + NativePacker.OverlayHeader.Size, payloadLen),
                header.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize),
                plainEnvelope,
                header[..NativePacker.OverlayHeader.AadSize]);
        }

        var peOnly = plainEnvelope.AsSpan(60).ToArray();
        MethodImageDecryptor.Decrypt(
            peOnly,
            ctx.MethodEncryptionParams!.GetMagicCopy(),
            ctx.MethodEncryptionParams.TableNonceLo,
            ctx.MethodEncryptionParams.TableNonceHi,
            ctx.MethodEncryptionParams.GetKeyMaskCopy());

        var prevDigest = AppContext.GetData("Obfy.PackedHostDigest");
        var alc = new AssemblyLoadContext($"w14-digest-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var loaded = alc.LoadFromStream(new MemoryStream(peOnly, writable: false));
            var verifyHost = loaded.GetType("Obfy.Runtime.<AntiTamper>")!
                .GetMethod("VerifyPackedHostDigest", BindingFlags.NonPublic | BindingFlags.Static)!;

            AppContext.SetData("Obfy.PackedHostDigest", Convert.ToHexString(bindingHash).ToLowerInvariant());
            ((bool)verifyHost.Invoke(null, null)!).ShouldBeTrue();

            var spoofed = (byte[])bindingHash.Clone();
            spoofed[0] ^= 0x5A;
            AppContext.SetData("Obfy.PackedHostDigest", Convert.ToHexString(spoofed).ToLowerInvariant());
            ((bool)verifyHost.Invoke(null, null)!).ShouldBeFalse();
        }
        finally
        {
            AppContext.SetData("Obfy.PackedHostDigest", prevDigest);
            alc.Unload();
        }
    }

    #endregion

    #region AUD-013

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task JitHookWithAntiDebug_LiveEndToEnd_ExercisesBoundsPrologueReadOnlyAndPeriodicChecks()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // 20 distinct non-inlined methods guarantee obfy_hook_compile_method hits both hit==1 and hit==16 ((hit & 15) == 0).
        const string source = """
            using System;
            using System.Runtime.CompilerServices;

            public static class Kernels
            {
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M01(int x) => unchecked(x + 1);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M02(int x) => unchecked(x + 2);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M03(int x) => unchecked(x + 3);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M04(int x) => unchecked(x + 4);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M05(int x) => unchecked(x + 5);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M06(int x) => unchecked(x + 6);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M07(int x) => unchecked(x + 7);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M08(int x) => unchecked(x + 8);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M09(int x) => unchecked(x + 9);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M10(int x) => unchecked(x + 10);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M11(int x) => unchecked(x + 11);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M12(int x) => unchecked(x + 12);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M13(int x) => unchecked(x + 13);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M14(int x) => unchecked(x + 14);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M15(int x) => unchecked(x + 15);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M16(int x) => unchecked(x + 16);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M17(int x) => unchecked(x + 17);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M18(int x) => unchecked(x + 18);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M19(int x) => unchecked(x + 19);
                [MethodImpl(MethodImplOptions.NoInlining)] public static int M20(int x) => unchecked(x + 20);
            }

            public static class Program
            {
                public static int Main()
                {
                    int s = 0;
                    s = Kernels.M01(s); s = Kernels.M02(s); s = Kernels.M03(s); s = Kernels.M04(s); s = Kernels.M05(s);
                    s = Kernels.M06(s); s = Kernels.M07(s); s = Kernels.M08(s); s = Kernels.M09(s); s = Kernels.M10(s);
                    s = Kernels.M11(s); s = Kernels.M12(s); s = Kernels.M13(s); s = Kernels.M14(s); s = Kernels.M15(s);
                    s = Kernels.M16(s); s = Kernels.M17(s); s = Kernels.M18(s); s = Kernels.M19(s); s = Kernels.M20(s);
                    Console.WriteLine("JIT_SUM=" + s);
                    return 0;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave14JitAntiDebugApp", source);
        var prePack = Path.Combine(_dir, "Wave14JitAntiDebugApp.pre.exe");
        var packed = Path.Combine(_dir, "Wave14JitAntiDebugApp.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDebug = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        var (res, ctx) = await RunAssemblyPipelineAsync(input, prePack, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);
        ctx.MethodEncryptionMetadata.ShouldNotBeNull();
        ctx.MethodEncryptionMetadata!.JitEntries.Count.ShouldBeGreaterThanOrEqualTo(20);

        File.Copy(prePack, packed);
        NativePacker.Pack(
            packed,
            settings,
            input,
            ctx.MethodEncryptionMetadata,
            selfContainedOutputDirectory: null,
            deferRuntimeStaging: false,
            out _,
            ctx.MethodEncryptionParams,
            ctx.AntiTamperHostDigestMarker);

        var (exit, stdout, stderr) = RunProcess(packed);
        exit.ShouldBe(0, stderr);
        stdout.ShouldContain("JIT_SUM=210");
    }

    #endregion

    #region Metadata Hash Resolution Regression

    [Fact]
    public async Task FindHashOffsetByMetadata_RenamedAntiTamperWithVerifyInMemoryIlAndNativePacking_ResolvesBlobNotHostOrIlBlob()
    {
        const string source = """
            using System;
            public static class Program
            {
                private static int Compute(int x) => unchecked((x * 7) + 3);
                public static int Main()
                {
                    Console.WriteLine("META_OK=" + Compute(6));
                    return 0;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave14RenamedMetaApp", source);
        var prePack = Path.Combine(_dir, "Wave14RenamedMetaApp.pre.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        var (res, ctx) = await RunAssemblyPipelineAsync(input, prePack, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);
        ctx.AntiTamperMetadata.ShouldNotBeNull();
        ctx.AntiTamperMetadata!.Marker.ShouldNotBeNull();
        ctx.AntiTamperMetadata.IlHashMagic.Length.ShouldBe(AssemblyHashComputer.MagicSize);
        ctx.AntiTamperHostDigestMarker.ShouldNotBeNull();

        var peBytes = await File.ReadAllBytesAsync(prePack);
        using (var loaded = ModuleDefMD.Load(peBytes))
        {
            loaded.GetTypes().Any(t => string.Equals(t.Name?.String, "<AntiTamper>", StringComparison.Ordinal))
                .ShouldBeFalse("Expected <AntiTamper> type to be renamed.");

            var verifierType = loaded.GetTypes().Single(AssemblyHashComputer.IsAntiTamperVerifierType);
            var rvaFields = verifierType.Fields
                .Where(f => f.IsStatic && f.HasFieldRVA && f.RVA != 0)
                .ToList();
            rvaFields.Count.ShouldBeGreaterThanOrEqualTo(3, "Expected renamed _blob, _ilBlob, and _hostBlob RVA fields.");
            rvaFields.Any(f => string.Equals(f.Name?.String, "_blob", StringComparison.Ordinal)).ShouldBeFalse();
            rvaFields.Any(f => string.Equals(f.Name?.String, "_ilBlob", StringComparison.Ordinal)).ShouldBeFalse();
            rvaFields.Any(f => string.Equals(f.Name?.String, "_hostBlob", StringComparison.Ordinal)).ShouldBeFalse();
        }

        var hashOffset = AssemblyHashComputer.FindHashOffsetByMetadata(peBytes);
        hashOffset.ShouldBeGreaterThanOrEqualTo(0);

        var markerOffset = hashOffset - AssemblyHashComputer.MagicSize;
        markerOffset.ShouldBeGreaterThanOrEqualTo(0);
        peBytes.AsSpan(markerOffset, AssemblyHashComputer.MagicSize)
            .SequenceEqual(ctx.AntiTamperMetadata.Marker)
            .ShouldBeTrue("FindHashOffsetByMetadata must resolve _blob, not _ilBlob or _hostBlob.");
        peBytes.AsSpan(markerOffset, AssemblyHashComputer.MagicSize)
            .SequenceEqual(ctx.AntiTamperHostDigestMarker)
            .ShouldBeFalse();
        peBytes.AsSpan(markerOffset, AssemblyHashComputer.MagicSize)
            .SequenceEqual(ctx.AntiTamperMetadata.IlHashMagic)
            .ShouldBeFalse();
    }

    #endregion
}
