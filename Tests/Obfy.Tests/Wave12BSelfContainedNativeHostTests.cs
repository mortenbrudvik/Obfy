using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autofac;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave12BSelfContainedUnitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-wave12b-unit-{Guid.NewGuid():N}");

    public Wave12BSelfContainedUnitTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
    }

    [Fact]
    public void SettingsSchemaConfigGatingAndCache_SupportSelfContainedAndRuntimeRoot()
    {
        var defaults = new ObfySettings();
        defaults.Packing.SelfContained.ShouldBeFalse();
        defaults.Packing.RuntimeRoot.ShouldBeNull();

        var custom = new ObfySettings
        {
            Level = ObfuscationLevel.Standard,
            Packing =
            {
                Enabled = false,
                Rid = "win-x64",
                SelfContained = true,
                RuntimeRoot = "   "
            }
        };
        ObfyConfigLoader.Normalize(custom);
        custom.Packing.RuntimeRoot.ShouldBeNull();
        ObfyConfigLoader.DiffersFromPreset(custom).ShouldBeTrue();

        custom.Packing.RuntimeRoot = @"C:\sc-runtime";
        var clone = custom.Clone();
        clone.Packing.SelfContained.ShouldBeTrue();
        clone.Packing.RuntimeRoot.ShouldBe(@"C:\sc-runtime");

        clone.ApplyLevel();
        clone.Packing.SelfContained.ShouldBeFalse();
        clone.Packing.RuntimeRoot.ShouldBeNull();

        var schemaText = File.ReadAllText(Path.Combine(RepoRoot(), "schemas", "obfy.schema.json"));
        using var schema = JsonDocument.Parse(schemaText);
        var packingProps = schema.RootElement.GetProperty("properties").GetProperty("packing").GetProperty("properties");
        packingProps.TryGetProperty("selfContained", out var scProp).ShouldBeTrue();
        scProp.GetProperty("type").GetString().ShouldBe("boolean");
        scProp.GetProperty("default").GetBoolean().ShouldBeFalse();
        packingProps.TryGetProperty("runtimeRoot", out var rrProp).ShouldBeTrue();
        rrProp.GetProperty("default").ValueKind.ShouldBe(JsonValueKind.Null);

        var portableSettings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "portable", SelfContained = true }
        };
        var warnings = new List<string>();
        RuntimeProfileGating.Apply(portableSettings, warnings);
        portableSettings.Packing.SelfContained.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("portable", StringComparison.OrdinalIgnoreCase) &&
                                    w.Contains("selfContained", StringComparison.OrdinalIgnoreCase));

        var input = CoreServicesTestSupport.CompileExe(
            _dir,
            "CacheKeyApp",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);

        var baseSettings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "win-x64", SelfContained = false, RuntimeRoot = null }
        };
        var scSettingsA = baseSettings.Clone();
        scSettingsA.Packing.SelfContained = true;
        scSettingsA.Packing.RuntimeRoot = Path.Combine(_dir, "rt-a");
        var scSettingsATrailing = baseSettings.Clone();
        scSettingsATrailing.Packing.SelfContained = true;
        scSettingsATrailing.Packing.RuntimeRoot = Path.Combine(_dir, "rt-a") + Path.DirectorySeparatorChar;
        var scSettingsB = baseSettings.Clone();
        scSettingsB.Packing.SelfContained = true;
        scSettingsB.Packing.RuntimeRoot = Path.Combine(_dir, "rt-b");

        IncrementalCache.ComputeKey(input, baseSettings).ShouldNotBe(IncrementalCache.ComputeKey(input, scSettingsA));
        IncrementalCache.ComputeKey(input, scSettingsA).ShouldBe(IncrementalCache.ComputeKey(input, scSettingsATrailing));
        IncrementalCache.ComputeKey(input, scSettingsA).ShouldNotBe(IncrementalCache.ComputeKey(input, scSettingsB));

        IncrementalCache.ComputeMergeKey([input], baseSettings).ShouldNotBe(IncrementalCache.ComputeMergeKey([input], scSettingsA));
        IncrementalCache.ComputeMergeKey([input], scSettingsA).ShouldBe(IncrementalCache.ComputeMergeKey([input], scSettingsATrailing));
        IncrementalCache.ComputeMergeKey([input], scSettingsA).ShouldNotBe(IncrementalCache.ComputeMergeKey([input], scSettingsB));
    }

    [Fact]
    public void IncrementalCache_ChecksLocalRuntimeOnHit_AndInvalidatesWhenHostFxrChanges()
    {
        var inputDir = Path.Combine(_dir, "cache-in");
        var outDir = Path.Combine(_dir, "cache-out");
        var rtRoot = Path.Combine(_dir, "cache-rt");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(rtRoot);

        var input = CoreServicesTestSupport.CompileExe(
            inputDir,
            "CacheRuntimeApp",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);

        var fxrPath = Path.Combine(rtRoot, "hostfxr.dll");
        File.WriteAllBytes(fxrPath, [1, 2, 3, 4]);
        var rcSrc = Path.Combine(rtRoot, "CacheRuntimeApp.runtimeconfig.json");
        File.WriteAllText(
            rcSrc,
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "includedFrameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.34" }
                ]
              }
            }
            """);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Incremental = { Enabled = true },
            Packing = { Enabled = true, Rid = "win-x64", SelfContained = true, RuntimeRoot = rtRoot }
        };

        var keyV1 = IncrementalCache.ComputeKey(input, settings);
        var mergeKeyV1 = IncrementalCache.ComputeMergeKey([input], settings);

        // Changing hostfxr.dll inside the same RuntimeRoot must invalidate the cache key.
        File.WriteAllBytes(fxrPath, [1, 2, 3, 99]);
        var keyV2 = IncrementalCache.ComputeKey(input, settings);
        var mergeKeyV2 = IncrementalCache.ComputeMergeKey([input], settings);
        keyV2.ShouldNotBe(keyV1);
        mergeKeyV2.ShouldNotBe(mergeKeyV1);

        // Changing bundled version inside the same RuntimeRoot must also invalidate the cache key.
        File.WriteAllText(
            rcSrc,
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "includedFrameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.35" }
                ]
              }
            }
            """);
        IncrementalCache.ComputeKey(input, settings).ShouldNotBe(keyV2);

        // Auto-probed inputDir (RuntimeRoot = null) must also fingerprint hostfxr.dll.
        var autoSettings = settings.Clone();
        autoSettings.Packing.RuntimeRoot = null;
        var inputFxr = Path.Combine(inputDir, "hostfxr.dll");
        File.WriteAllBytes(inputFxr, [10, 20, 30]);
        var autoKey1 = IncrementalCache.ComputeKey(input, autoSettings);
        File.WriteAllBytes(inputFxr, [10, 20, 31]);
        IncrementalCache.ComputeKey(input, autoSettings).ShouldNotBe(autoKey1);

        // TryHit must fail when <outDir>/runtime/ is missing or deleted.
        var packedOut = Path.Combine(outDir, "CacheRuntimeApp.exe");
        File.Copy(input, packedOut);
        NativePacker.Pack(packedOut, settings, input);
        NativePacker.HasLocalSelfContainedRuntime(packedOut, "win-x64").ShouldBeTrue();
        IncrementalCache.TryWrite(input, packedOut, settings).ShouldBeTrue();
        IncrementalCache.TryHit(input, packedOut, settings).ShouldBeTrue();

        var stagedRuntime = Path.Combine(outDir, "runtime");
        Directory.Delete(stagedRuntime, recursive: true);
        NativePacker.HasLocalSelfContainedRuntime(packedOut, "win-x64").ShouldBeFalse();
        IncrementalCache.TryHit(input, packedOut, settings).ShouldBeFalse();
    }

    [Fact]
    public void BuildRuntimeConfig_SelfContained_ConvertsIncludedFrameworksAndPinsBundledVersion()
    {
        var preservePath = Path.Combine(_dir, "Preserve.dll");
        File.WriteAllText(
            Path.ChangeExtension(preservePath, ".runtimeconfig.json"),
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "includedFrameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.5" },
                  { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.5" }
                ],
                "configProperties": { "System.GC.Server": true }
              }
            }
            """);
        using (var doc = JsonDocument.Parse(NativePacker.BuildRuntimeConfig(8, preservePath, selfContained: true, bundledRuntimeVersion: "8.0.34")))
        {
            var opts = doc.RootElement.GetProperty("runtimeOptions");
            opts.TryGetProperty("includedFrameworks", out _).ShouldBeFalse();
            opts.TryGetProperty("framework", out _).ShouldBeFalse();
            opts.GetProperty("rollForward").GetString().ShouldBe("Disable");
            var frameworks = opts.GetProperty("frameworks").EnumerateArray().ToList();
            frameworks.Count.ShouldBe(2);
            frameworks[0].GetProperty("name").GetString().ShouldBe("Microsoft.NETCore.App");
            frameworks[0].GetProperty("version").GetString().ShouldBe("8.0.34");
            frameworks[1].GetProperty("name").GetString().ShouldBe("Microsoft.WindowsDesktop.App");
            opts.GetProperty("configProperties").GetProperty("System.GC.Server").GetBoolean().ShouldBeTrue();
        }

        var convertPath = Path.Combine(_dir, "Convert.dll");
        File.WriteAllText(
            Path.ChangeExtension(convertPath, ".runtimeconfig.json"),
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "rollForward": "LatestMinor",
                "framework": { "name": "Microsoft.NETCore.App", "version": "8.0.0" }
              }
            }
            """);
        using (var doc = JsonDocument.Parse(NativePacker.BuildRuntimeConfig(8, convertPath, selfContained: true, bundledRuntimeVersion: "8.0.34")))
        {
            var opts = doc.RootElement.GetProperty("runtimeOptions");
            opts.TryGetProperty("includedFrameworks", out _).ShouldBeFalse();
            opts.GetProperty("rollForward").GetString().ShouldBe("Disable");
            var framework = opts.GetProperty("framework");
            framework.GetProperty("name").GetString().ShouldBe("Microsoft.NETCore.App");
            framework.GetProperty("version").GetString().ShouldBe("8.0.34");
        }

        var missingPath = Path.Combine(_dir, "Missing.dll");
        using (var doc = JsonDocument.Parse(NativePacker.BuildRuntimeConfig(8, missingPath, selfContained: true, bundledRuntimeVersion: "8.0.34")))
        {
            var opts = doc.RootElement.GetProperty("runtimeOptions");
            opts.TryGetProperty("includedFrameworks", out _).ShouldBeFalse();
            opts.GetProperty("rollForward").GetString().ShouldBe("Disable");
            var framework = opts.GetProperty("framework");
            framework.GetProperty("name").GetString().ShouldBe("Microsoft.NETCore.App");
            framework.GetProperty("version").GetString().ShouldBe("8.0.34");
        }
    }

    [Fact]
    public void StageSelfContainedRuntime_FlatPublish_ConvertsToDotnetRoot_ExcludesTargetFiles_AndMissingRootThrows()
    {
        var fakePublish = Path.Combine(_dir, "fake-pub");
        var outDir = Path.Combine(_dir, "staged-out");
        Directory.CreateDirectory(fakePublish);
        Directory.CreateDirectory(Path.Combine(fakePublish, "en"));

        File.WriteAllBytes(Path.Combine(fakePublish, "hostfxr.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(fakePublish, "coreclr.dll"), [4, 5, 6]);
        File.WriteAllBytes(Path.Combine(fakePublish, "en", "res.dll"), [7, 8, 9]);
        File.WriteAllBytes(Path.Combine(fakePublish, "ThirdParty.dll"), [99]);
        File.WriteAllBytes(Path.Combine(fakePublish, "TargetApp.dll"), [10]);
        File.WriteAllBytes(Path.Combine(fakePublish, "TargetApp.exe"), [11]);
        File.WriteAllBytes(Path.Combine(fakePublish, "TargetApp"), [12]);
        File.WriteAllBytes(Path.Combine(fakePublish, "TargetApp.pdb"), [13]);
        File.WriteAllText(
            Path.Combine(fakePublish, "TargetApp.runtimeconfig.json"),
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "includedFrameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.34" }
                ]
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(fakePublish, "TargetApp.deps.json"),
            """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v8.0/win-x64", "signature": "" },
              "targets": {
                ".NETCoreApp,Version=v8.0/win-x64": {
                  "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/8.0.34": {
                    "runtime": { "en/res.dll": {} },
                    "native": { "coreclr.dll": { "fileVersion": "8.0.34" } }
                  }
                }
              }
            }
            """);

        var info = NativePacker.ResolveSelfContainedRuntimeRoot(fakePublish, Path.Combine(fakePublish, "TargetApp.dll"), "win-x64");
        info.IsFlat.ShouldBeTrue();
        info.BundledVersion.ShouldBe("8.0.34");
        info.CollapseToNetCoreAppOnly.ShouldBeFalse();
        using (var tx = NativePacker.StageSelfContainedRuntime(info, outDir, "TargetApp"))
        {
            tx.StagedNew.ShouldBeTrue();
            tx.Complete();
        }

        var runtimeDir = Path.Combine(outDir, "runtime");
        var fxrFile = Path.Combine(runtimeDir, "host", "fxr", "8.0.34", "hostfxr.dll");
        var sharedDir = Path.Combine(runtimeDir, "shared", "Microsoft.NETCore.App", "8.0.34");
        File.Exists(fxrFile).ShouldBeTrue();
        File.Exists(Path.Combine(sharedDir, "coreclr.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(sharedDir, "hostfxr.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(sharedDir, "en", "res.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(sharedDir, "ThirdParty.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(sharedDir, "Microsoft.NETCore.App.runtimeconfig.json")).ShouldBeTrue();
        File.Exists(Path.Combine(sharedDir, "Microsoft.NETCore.App.deps.json")).ShouldBeTrue();
        foreach (var leaked in new[]
        {
            "TargetApp.dll", "TargetApp.exe", "TargetApp", "TargetApp.pdb",
            "TargetApp.runtimeconfig.json", "TargetApp.deps.json"
        })
        {
            File.Exists(Path.Combine(sharedDir, leaked)).ShouldBeFalse($"Unobfuscated file leaked into runtime/: {leaked}");
            File.Exists(Path.Combine(runtimeDir, leaked)).ShouldBeFalse($"Unobfuscated file leaked into runtime/: {leaked}");
        }

        // Re-resolving the already-staged standard dotnet_root at <outDir>/runtime must be a no-op (no redundant copy).
        var stagedInfo = NativePacker.ResolveSelfContainedRuntimeRoot(runtimeDir, Path.Combine(outDir, "TargetApp.dll"), "win-x64");
        stagedInfo.IsFlat.ShouldBeFalse();
        using (var noOpTx = NativePacker.StageSelfContainedRuntime(stagedInfo, outDir, "TargetApp"))
        {
            noOpTx.StagedNew.ShouldBeFalse();
        }

        var emptyDir = Path.Combine(_dir, "no-runtime");
        Directory.CreateDirectory(emptyDir);
        var missingEx = Should.Throw<InvalidOperationException>(() =>
            NativePacker.ResolveSelfContainedRuntimeRoot(null, Path.Combine(emptyDir, "TargetApp.dll"), "win-x64"));
        missingEx.Message.ShouldContain("self-contained", Case.Insensitive);
        missingEx.Message.ShouldContain("packing.runtimeRoot", Case.Insensitive);

        var explicitMissingEx = Should.Throw<InvalidOperationException>(() =>
            NativePacker.ResolveSelfContainedRuntimeRoot(Path.Combine(_dir, "does-not-exist"), Path.Combine(emptyDir, "TargetApp.dll"), "win-x64"));
        explicitMissingEx.Message.ShouldContain("packing.runtimeRoot", Case.Insensitive);

        var explicitInvalidEx = Should.Throw<InvalidOperationException>(() =>
            NativePacker.ResolveSelfContainedRuntimeRoot(emptyDir, Path.Combine(emptyDir, "TargetApp.dll"), "win-x64"));
        explicitInvalidEx.Message.ShouldContain("hostfxr.dll", Case.Insensitive);
    }

    [Fact]
    public void StageSelfContainedRuntime_MultiFrameworkFlatPublish_StagesEachPack_PinsVersions_AndExcludesThirdParty()
    {
        var fakePublish = Path.Combine(_dir, "multi-fw-pub");
        var outDir = Path.Combine(_dir, "multi-fw-out");
        Directory.CreateDirectory(fakePublish);

        File.WriteAllBytes(Path.Combine(fakePublish, "hostfxr.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(fakePublish, "hostpolicy.dll"), [4, 5]);
        File.WriteAllBytes(Path.Combine(fakePublish, "icudt72l.dat"), [6, 7]);
        File.WriteAllBytes(Path.Combine(fakePublish, "createdump.exe"), [8, 9]);
        File.WriteAllBytes(Path.Combine(fakePublish, "createdump.pdb"), [10, 11]);
        File.WriteAllBytes(Path.Combine(fakePublish, "coreclr.dll"), [12, 13]);
        File.WriteAllBytes(Path.Combine(fakePublish, "System.Private.CoreLib.dll"), [14, 15]);
        File.WriteAllBytes(Path.Combine(fakePublish, "PresentationFramework.dll"), [16, 17]);
        File.WriteAllBytes(Path.Combine(fakePublish, "ThirdParty.dll"), [99, 100]);
        File.WriteAllBytes(Path.Combine(fakePublish, "DesktopApp.dll"), [20]);
        File.WriteAllBytes(Path.Combine(fakePublish, "DesktopApp.pdb"), [21]);

        var rcPath = Path.Combine(fakePublish, "DesktopApp.runtimeconfig.json");
        File.WriteAllText(
            rcPath,
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "includedFrameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.5" },
                  { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.5" }
                ]
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(fakePublish, "DesktopApp.deps.json"),
            """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v8.0/win-x64", "signature": "" },
              "targets": {
                ".NETCoreApp,Version=v8.0/win-x64": {
                  "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/8.0.34": {
                    "runtime": { "System.Private.CoreLib.dll": {} },
                    "native": { "coreclr.dll": {}, "hostfxr.dll": {} }
                  },
                  "runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64/8.0.35": {
                    "runtime": { "PresentationFramework.dll": {} }
                  },
                  "ThirdParty/1.0.0": {
                    "runtime": { "ThirdParty.dll": {} }
                  }
                }
              }
            }
            """);

        var appDll = Path.Combine(fakePublish, "DesktopApp.dll");
        var info = NativePacker.ResolveSelfContainedRuntimeRoot(fakePublish, appDll, "win-x64");
        info.BundledVersion.ShouldBe("8.0.34");
        info.CollapseToNetCoreAppOnly.ShouldBeFalse();
        info.BundledFrameworkVersions.ShouldNotBeNull();
        info.BundledFrameworkVersions["Microsoft.NETCore.App"].ShouldBe("8.0.34");
        info.BundledFrameworkVersions["Microsoft.WindowsDesktop.App"].ShouldBe("8.0.35");

        var generatedRc = NativePacker.BuildRuntimeConfig(
            8,
            appDll,
            selfContained: true,
            info.BundledVersion,
            info.BundledFrameworkVersions,
            info.CollapseToNetCoreAppOnly);
        using (var rcDoc = JsonDocument.Parse(generatedRc))
        {
            var opts = rcDoc.RootElement.GetProperty("runtimeOptions");
            opts.GetProperty("rollForward").GetString().ShouldBe("Disable");
            var fws = opts.GetProperty("frameworks").EnumerateArray().ToList();
            fws.Count.ShouldBe(2);
            fws[0].GetProperty("name").GetString().ShouldBe("Microsoft.NETCore.App");
            fws[0].GetProperty("version").GetString().ShouldBe("8.0.34");
            fws[1].GetProperty("name").GetString().ShouldBe("Microsoft.WindowsDesktop.App");
            fws[1].GetProperty("version").GetString().ShouldBe("8.0.35");
        }

        using (var tx = NativePacker.StageSelfContainedRuntime(info, outDir, "DesktopApp"))
        {
            tx.StagedNew.ShouldBeTrue();
            tx.Complete();
        }

        var coreDir = Path.Combine(outDir, "runtime", "shared", "Microsoft.NETCore.App", "8.0.34");
        var desktopDir = Path.Combine(outDir, "runtime", "shared", "Microsoft.WindowsDesktop.App", "8.0.35");

        File.Exists(Path.Combine(outDir, "runtime", "host", "fxr", "8.0.34", "hostfxr.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "System.Private.CoreLib.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "coreclr.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "hostpolicy.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "icudt72l.dat")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "createdump.exe")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "createdump.pdb")).ShouldBeFalse();
        File.Exists(Path.Combine(coreDir, "hostfxr.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(coreDir, "PresentationFramework.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(coreDir, "ThirdParty.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(coreDir, "DesktopApp.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(coreDir, "DesktopApp.pdb")).ShouldBeFalse();
        File.Exists(Path.Combine(coreDir, "Microsoft.NETCore.App.runtimeconfig.json")).ShouldBeTrue();
        File.Exists(Path.Combine(coreDir, "Microsoft.NETCore.App.deps.json")).ShouldBeTrue();

        File.Exists(Path.Combine(desktopDir, "PresentationFramework.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(desktopDir, "coreclr.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(desktopDir, "ThirdParty.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(desktopDir, "DesktopApp.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(desktopDir, "Microsoft.WindowsDesktop.App.deps.json")).ShouldBeTrue();

        using var desktopRc = JsonDocument.Parse(File.ReadAllText(Path.Combine(desktopDir, "Microsoft.WindowsDesktop.App.runtimeconfig.json")));
        var desktopFwRef = desktopRc.RootElement.GetProperty("runtimeOptions").GetProperty("framework");
        desktopFwRef.GetProperty("name").GetString().ShouldBe("Microsoft.NETCore.App");
        desktopFwRef.GetProperty("version").GetString().ShouldBe("8.0.34");
    }

    [Fact]
    public async Task FlatFallbackAndMerge_CollapseConfig_AndExcludeMergedEmbeddedOutputAndTempFiles()
    {
        var workDir = Path.Combine(_dir, "merge-fallback");
        var outDir = Path.Combine(_dir, "merge-out");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(outDir);

        // Compile a real exe + secondary library + embedded dependency so MergeAndObfuscateAsync runs end-to-end.
        var libPath = CoreServicesTestSupport.CompileLibrary(
            workDir,
            "SecondaryLib",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Helper { public static string Greet() => "MERGED-OK"; }
            """);
        var embDepPath = CoreServicesTestSupport.CompileLibrary(
            workDir,
            "EmbeddedDep",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class DepHelper { public static string Value() => "DEP-OK"; }
            """);
        var appPath = CoreServicesTestSupport.CompileExe(
            workDir,
            "PrimaryApp",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program
            {
                public static int Main()
                {
                    System.Console.WriteLine(Helper.Greet() + ":" + DepHelper.Value());
                    return 0;
                }
            }
            """,
            libPath,
            embDepPath);

        // Place flat runtime marker (no .deps.json!) + runtimeconfig mentioning a secondary framework + temp/cache clutter.
        File.WriteAllBytes(Path.Combine(workDir, "hostfxr.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(workDir, "coreclr.dll"), [4, 5, 6]);
        File.WriteAllBytes(Path.Combine(workDir, "MergedBundle.dll"), [7]);
        File.WriteAllBytes(Path.Combine(workDir, "PrimaryApp.pdb"), [8]);
        File.WriteAllBytes(Path.Combine(workDir, "PrimaryApp.dll.obfycache"), [9]);
        File.WriteAllBytes(Path.Combine(workDir, "stale.obfytmp"), [10]);
        File.WriteAllBytes(Path.Combine(workDir, "stale.obfybak"), [11]);
        File.WriteAllBytes(Path.Combine(workDir, "stale.obfypack"), [12]);
        File.WriteAllText(
            Path.Combine(workDir, "PrimaryApp.runtimeconfig.json"),
            """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "includedFrameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.34" },
                  { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.34" }
                ]
              }
            }
            """);

        var info = NativePacker.ResolveSelfContainedRuntimeRoot(workDir, appPath, "win-x64");
        info.CollapseToNetCoreAppOnly.ShouldBeTrue();
        var collapsedRc = NativePacker.BuildRuntimeConfig(
            8,
            appPath,
            selfContained: true,
            info.BundledVersion,
            info.BundledFrameworkVersions,
            info.CollapseToNetCoreAppOnly);
        using (var doc = JsonDocument.Parse(collapsedRc))
        {
            var opts = doc.RootElement.GetProperty("runtimeOptions");
            opts.TryGetProperty("frameworks", out _).ShouldBeFalse();
            opts.GetProperty("framework").GetProperty("name").GetString().ShouldBe("Microsoft.NETCore.App");
            opts.GetProperty("framework").GetProperty("version").GetString().ShouldBe("8.0.34");
            opts.GetProperty("rollForward").GetString().ShouldBe("Disable");
        }

        var mergedOutExe = Path.Combine(outDir, "MergedBundle.exe");
        var settings = CoreServicesTestSupport.AllOff();
        settings.DependencyEmbedding.Enabled = true;
        settings.DependencyEmbedding.IncludePatterns = ["EmbeddedDep.dll"];
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.RuntimeRoot = workDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.MergeAndObfuscateAsync([appPath, libPath], mergedOutExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var sharedDir = Path.Combine(outDir, "runtime", "shared", "Microsoft.NETCore.App", "8.0.34");
        File.Exists(Path.Combine(sharedDir, "coreclr.dll")).ShouldBeTrue();
        foreach (var forbidden in new[]
        {
            "PrimaryApp.dll",
            "PrimaryApp.exe",
            "PrimaryApp.pdb",
            "SecondaryLib.dll",
            "EmbeddedDep.dll",
            "MergedBundle.dll",
            "PrimaryApp.dll.obfycache",
            "stale.obfytmp",
            "stale.obfybak",
            "stale.obfypack",
            "hostfxr.dll"
        })
        {
            File.Exists(Path.Combine(sharedDir, forbidden)).ShouldBeFalse($"Forbidden file leaked into runtime/: {forbidden}");
        }
    }

    [Fact]
    public void SelfContainedRuntimeTransaction_RollsBackOnDispose_AndCleansBackupOnComplete()
    {
        var sourceDir = Path.Combine(_dir, "tx-src");
        var destDir = Path.Combine(_dir, "tx-dest");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(Path.Combine(destDir, "runtime"));

        File.WriteAllBytes(Path.Combine(sourceDir, "hostfxr.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(sourceDir, "coreclr.dll"), [4, 5, 6]);
        File.WriteAllText(
            Path.Combine(sourceDir, "App.deps.json"),
            """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v8.0/win-x64", "signature": "" },
              "targets": {
                ".NETCoreApp,Version=v8.0/win-x64": {
                  "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/8.0.34": {
                    "native": { "coreclr.dll": {} }
                  }
                }
              }
            }
            """);

        var markerPath = Path.Combine(destDir, "runtime", "marker.txt");
        File.WriteAllText(markerPath, "ORIGINAL-RUNTIME");

        var info = NativePacker.ResolveSelfContainedRuntimeRoot(sourceDir, Path.Combine(sourceDir, "App.dll"), "win-x64");

        // Phase 1 without Complete() must keep .obfy-rt-old-* until Complete/Dispose, and restore marker.txt on Dispose().
        using (var tx = NativePacker.StageSelfContainedRuntime(info, destDir, "App"))
        {
            tx.StagedNew.ShouldBeTrue();
            File.Exists(markerPath).ShouldBeFalse();
            File.Exists(Path.Combine(destDir, "runtime", "shared", "Microsoft.NETCore.App", "8.0.34", "coreclr.dll")).ShouldBeTrue();
            Directory.GetDirectories(destDir, ".obfy-rt-old-*").Length.ShouldBe(1);
        }

        File.Exists(markerPath).ShouldBeTrue();
        File.ReadAllText(markerPath).ShouldBe("ORIGINAL-RUNTIME");
        Directory.GetDirectories(destDir, ".obfy-rt-*").ShouldBeEmpty();

        // Calling Complete() must keep the new runtime and delete .obfy-rt-old-*.
        using (var tx = NativePacker.StageSelfContainedRuntime(info, destDir, "App"))
        {
            tx.StagedNew.ShouldBeTrue();
            Directory.GetDirectories(destDir, ".obfy-rt-old-*").Length.ShouldBe(1);
            tx.Complete();
        }

        File.Exists(markerPath).ShouldBeFalse();
        File.Exists(Path.Combine(destDir, "runtime", "shared", "Microsoft.NETCore.App", "8.0.34", "coreclr.dll")).ShouldBeTrue();
        Directory.GetDirectories(destDir, ".obfy-rt-*").ShouldBeEmpty();

        // When a handle locks a file inside .obfy-rt-old-*, Complete(warnings) must warn instead of throwing.
        if (OperatingSystem.IsWindows())
        {
            var lockMarker = Path.Combine(destDir, "runtime", "locked.txt");
            File.WriteAllText(lockMarker, "lock");
            using (var tx = NativePacker.StageSelfContainedRuntime(info, destDir, "App"))
            {
                var backupDirs = Directory.GetDirectories(destDir, ".obfy-rt-old-*");
                backupDirs.Length.ShouldBe(1);
                var warnings = new List<string>();
                using (var fs = new FileStream(
                           Path.Combine(backupDirs[0], "locked.txt"),
                           FileMode.Open,
                           FileAccess.Read,
                           FileShare.None))
                {
                    tx.Complete(warnings);
                }

                warnings.ShouldContain(w => w.Contains("backup", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void NativeHosts_ContainNoPlaintextSelfContainedEnvOrFilenameStrings()
    {
        // DOTNET_ROOT, DOTNET_ROOT(x86), and hostfxr.dll appear in UTF-16LE solely inside Microsoft's
        // static libnethost.lib (pinned by SHA-256 in build.ps1). Verify our stack-decoded strings
        // never appear in the linked binaries or in any C source file.
        string[] forbiddenInLinkedBinary =
        [
            "DOTNET_ROOT_X64",
            "DOTNET_ROOT_ARM64",
            "DOTNET_MULTILEVEL_LOOKUP"
        ];
        string[] forbiddenInSources =
        [
            "DOTNET_ROOT",
            "DOTNET_ROOT_X64",
            "DOTNET_ROOT_ARM64",
            "DOTNET_ROOT(x86)",
            "DOTNET_MULTILEVEL_LOOKUP",
            "hostfxr.dll",
            "libhostfxr.so",
            "libhostfxr.dylib"
        ];

        foreach (var resourceName in new[] { NativePacker.EmbeddedName, NativePacker.EmbeddedWinArm64Name })
        {
            using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(resourceName);
            stream.ShouldNotBeNull($"Missing embedded host resource {resourceName}");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var exe = ms.ToArray();

            foreach (var text in forbiddenInLinkedBinary)
            {
                exe.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text))
                    .ShouldBe(-1, $"UTF-8 '{text}' must not appear in {resourceName}");
                exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text))
                    .ShouldBe(-1, $"UTF-16LE '{text}' must not appear in {resourceName}");
            }
        }

        var nativeHostDir = Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost");
        foreach (var cFile in new[] { "host.c", "host_core.h", "host_core.c", "host_posix.c" })
        {
            var src = Regex.Replace(File.ReadAllText(Path.Combine(nativeHostDir, cFile)), @"/\*[\s\S]*?\*/", string.Empty);
            src.ShouldNotContain("FILE_SHARE_WRITE", customMessage: $"{cFile} must never use FILE_SHARE_WRITE");
            foreach (var text in forbiddenInSources)
                src.ShouldNotContain(text, Case.Sensitive, customMessage: $"{cFile} must stack-decode '{text}'");
        }

        foreach (var leftover in new[]
        {
            "host.obj", "host_core.obj", "host.res", "host.lib", "host.exp",
            "host.bootstrap.bin", "host.generated.h", "host.generated.rc"
        })
        {
            File.Exists(Path.Combine(nativeHostDir, leftover))
                .ShouldBeFalse($"Leftover temp file found: {leftover}");
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find Obfy.sln.");
    }
}

public sealed class SelfContainedPublishFixture : IDisposable
{
    public const string AppName = "ObfyScFixtureApp";
    public string RootDir { get; } = Path.Combine(Path.GetTempPath(), $"obfy-wave12b-pub-{Guid.NewGuid():N}");
    public string PublishDir { get; }
    public string AppDllPath { get; }
    public string ExpectedRuntimeVersion { get; }

    public SelfContainedPublishFixture()
    {
        var projDir = Path.Combine(RootDir, "src");
        PublishDir = Path.Combine(RootDir, "publish");
        Directory.CreateDirectory(projDir);
        Directory.CreateDirectory(PublishDir);

        File.WriteAllText(
            Path.Combine(projDir, $"{AppName}.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net8.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(projDir, "Program.cs"),
            """
            using System;
            using System.IO;
            using System.Reflection;

            public static class Program
            {
                public static int Main(string[] args)
                {
                    var message = ComputeMessage(args.Length);
                    var coreDir = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? string.Empty;
                    Console.WriteLine($"MSG={message}");
                    Console.WriteLine($"ARGS={string.Join("|", args)}");
                    Console.WriteLine($"COREDIR={coreDir}");
                    return 0;
                }

                private static string ComputeMessage(int count)
                {
                    var prefix = "SELF-CONTAINED-OK";
                    var total = 0;
                    for (var i = 0; i <= count + 2; i++)
                        total += i * 3;
                    return $"{prefix}:{total}";
                }
            }
            """);

        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = projDir
        };
        psi.ArgumentList.Add("publish");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add("win-x64");
        psi.ArgumentList.Add("--self-contained");
        psi.ArgumentList.Add("true");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(PublishDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet publish.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(180_000).ShouldBeTrue("dotnet publish timed out.");
        proc.ExitCode.ShouldBe(0, $"dotnet publish failed.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");

        AppDllPath = Path.Combine(PublishDir, $"{AppName}.dll");
        File.Exists(AppDllPath).ShouldBeTrue($"Expected {AppDllPath}");
        File.Exists(Path.Combine(PublishDir, "hostfxr.dll")).ShouldBeTrue("Expected self-contained hostfxr.dll");

        var rcPath = Path.Combine(PublishDir, $"{AppName}.runtimeconfig.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(rcPath));
        ExpectedRuntimeVersion = doc.RootElement
            .GetProperty("runtimeOptions")
            .GetProperty("includedFrameworks")
            .EnumerateArray()
            .First(e => string.Equals(e.GetProperty("name").GetString(), "Microsoft.NETCore.App", StringComparison.Ordinal))
            .GetProperty("version")
            .GetString()!;
    }

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(RootDir);
    }
}

[Trait("Category", "WindowsOnly")]
public sealed class Wave12BSelfContainedNativeHostTests : IClassFixture<SelfContainedPublishFixture>, IDisposable
{
    private readonly SelfContainedPublishFixture _fixture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-wave12b-{Guid.NewGuid():N}");

    public Wave12BSelfContainedNativeHostTests(SelfContainedPublishFixture fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
    }

    [Fact]
    public async Task LiveE2E_SeparateOutputDir_StagesRuntime_BlocksHostileDotnetRoot_AndRuns()
    {
        var outDir = Path.Combine(_dir, "separate-out");
        Directory.CreateDirectory(outDir);
        var packedExe = Path.Combine(outDir, $"{SelfContainedPublishFixture.AppName}.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.ControlFlow.Enabled = true;
        settings.Incremental.Enabled = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.RuntimeRoot = _fixture.PublishDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.FromCache.ShouldBeFalse();

        var flags = ReadOverlayFlags(packedExe, out var version, out var headerSize);
        version.ShouldBe(3u);
        headerSize.ShouldBe(148u);
        (flags & NativePacker.OverlayHeader.FlagSelfContained).ShouldBe(NativePacker.OverlayHeader.FlagSelfContained);

        var runtimeDir = Path.Combine(outDir, "runtime");
        var expectedFxr = Path.Combine(runtimeDir, "host", "fxr", _fixture.ExpectedRuntimeVersion, "hostfxr.dll");
        var expectedShared = Path.Combine(runtimeDir, "shared", "Microsoft.NETCore.App", _fixture.ExpectedRuntimeVersion);
        File.Exists(expectedFxr).ShouldBeTrue($"Expected {expectedFxr}");
        File.Exists(Path.Combine(expectedShared, "coreclr.dll")).ShouldBeTrue();
        File.Exists(Path.Combine(expectedShared, $"{SelfContainedPublishFixture.AppName}.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(expectedShared, $"{SelfContainedPublishFixture.AppName}.exe")).ShouldBeFalse();
        File.Exists(Path.Combine(expectedShared, $"{SelfContainedPublishFixture.AppName}.pdb")).ShouldBeFalse();
        File.Exists(Path.Combine(expectedShared, $"{SelfContainedPublishFixture.AppName}.deps.json")).ShouldBeFalse();
        File.Exists(Path.Combine(expectedShared, $"{SelfContainedPublishFixture.AppName}.runtimeconfig.json")).ShouldBeFalse();

        // Incremental run with runtime present hits cache; deleting runtime/ forces a rebuild & re-stage.
        var hit = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        hit.Success.ShouldBeTrue(hit.ErrorMessage);
        hit.FromCache.ShouldBeTrue();

        Directory.Delete(runtimeDir, recursive: true);
        var restaged = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        restaged.Success.ShouldBeTrue(restaged.ErrorMessage);
        restaged.FromCache.ShouldBeFalse();
        File.Exists(expectedFxr).ShouldBeTrue($"Expected re-staged {expectedFxr}");

        var (exitCode, stdout, stderr) = RunWithHostileDotnetRoot(packedExe, outDir, "arg1", "arg2");
        exitCode.ShouldBe(0, $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        stdout.ShouldContain("MSG=SELF-CONTAINED-OK:30");
        stdout.ShouldContain("ARGS=arg1|arg2");
        stdout.ShouldContain(expectedShared, Case.Insensitive);
    }

    [Fact]
    public async Task LiveE2E_FlatInPlaceLayout_ComposesWithJitHookAndAntiTamper_AndRuns()
    {
        var workDir = Path.Combine(_dir, "flat-inplace");
        CopyDirectory(_fixture.PublishDir, workDir);
        var inputDll = Path.Combine(workDir, $"{SelfContainedPublishFixture.AppName}.dll");
        var packedExe = Path.Combine(workDir, $"{SelfContainedPublishFixture.AppName}.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.RuntimeRoot = null;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputDll, packedExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsEncrypted.ShouldBeGreaterThan(0);

        var flags = ReadOverlayFlags(packedExe, out var version, out var headerSize);
        version.ShouldBe(3u);
        headerSize.ShouldBe(148u);
        (flags & NativePacker.OverlayHeader.FlagSelfContained).ShouldBe(NativePacker.OverlayHeader.FlagSelfContained);
        (flags & NativePacker.OverlayHeader.FlagJitHook).ShouldBe(NativePacker.OverlayHeader.FlagJitHook);

        // Remove the unobfuscated input DLL so execution proves the packed overlay carries the payload.
        File.Delete(inputDll);
        var expectedShared = Path.Combine(workDir, "runtime", "shared", "Microsoft.NETCore.App", _fixture.ExpectedRuntimeVersion);
        Directory.Exists(expectedShared).ShouldBeTrue($"Expected {expectedShared}");

        var (exitCode, stdout, stderr) = RunWithHostileDotnetRoot(packedExe, workDir, "alpha", "beta");
        exitCode.ShouldBe(0, $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        stdout.ShouldContain("MSG=SELF-CONTAINED-OK:30");
        stdout.ShouldContain("ARGS=alpha|beta");
        stdout.ShouldContain(expectedShared, Case.Insensitive);
    }

    [Fact]
    public async Task LiveE2E_MissingLocalRuntime_FailsClosed_WithoutFallingBackToGlobalDotnet()
    {
        var outDir = Path.Combine(_dir, "pack-for-missing");
        var isolatedDir = Path.Combine(_dir, "isolated-no-runtime");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(isolatedDir);
        var packedExe = Path.Combine(outDir, $"{SelfContainedPublishFixture.AppName}.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.RuntimeRoot = _fixture.PublishDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var isolatedExe = Path.Combine(isolatedDir, Path.GetFileName(packedExe));
        var rcName = Path.GetFileName(NativePacker.RuntimeConfigPathFor(packedExe));
        File.Copy(packedExe, isolatedExe);
        File.Copy(NativePacker.RuntimeConfigPathFor(packedExe), Path.Combine(isolatedDir, rcName));

        var (exitCode, stdout, stderr) = RunWithHostileDotnetRoot(isolatedExe, isolatedDir);
        exitCode.ShouldNotBe(0, $"Expected fail-closed exit code, got 0.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        stderr.ShouldContain("bundled runtime not found", Case.Insensitive);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunWithHostileDotnetRoot(
        string exePath,
        string workingDirectory,
        params string[] args)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        psi.Environment["DOTNET_ROOT"] = @"C:\nonexistent-obfy-test";
        psi.Environment["DOTNET_ROOT_X64"] = @"C:\nonexistent-obfy-test";
        psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "1";
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {exePath}");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue($"Timed out running {exePath}");
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static uint ReadOverlayFlags(string packedPath, out uint version, out uint headerSize)
    {
        var bytes = File.ReadAllBytes(packedPath);
        var magic = NativePacker.Magic;
        for (var i = 0; i <= bytes.Length - NativePacker.OverlayHeader.Size; i++)
        {
            if (bytes.AsSpan(i, magic.Length).SequenceEqual(magic) &&
                NativePacker.IsValidHeader(bytes.AsSpan(i, NativePacker.OverlayHeader.Size), i, bytes.Length))
            {
                var hdr = bytes.AsSpan(i, NativePacker.OverlayHeader.Size);
                version = BinaryPrimitives.ReadUInt32LittleEndian(hdr[NativePacker.OverlayHeader.VersionOffset..]);
                headerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[NativePacker.OverlayHeader.HeaderSizeOffset..]);
                return BinaryPrimitives.ReadUInt32LittleEndian(hdr[NativePacker.OverlayHeader.FlagsOffset..]);
            }
        }

        throw new InvalidOperationException($"Could not locate OBP1 overlay header in {packedPath}");
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }
}
