using System.Diagnostics;
using Autofac;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Attributes;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Licensing;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 19: Offline asymmetric RSA-3072 software licensing (<c>Obfy.Licensing</c>) and
/// <c>LicenseEnforcementObfuscator</c> end-to-end runtime enforcement tests.
/// </summary>
public sealed class Wave19LicensingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-wave19-lic-{Guid.NewGuid():N}");

    public Wave19LicensingTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void SignerAndValidator_EnforceSignatureExpiryVersionFeaturesAndHwid()
    {
        var (priv1, pub1) = ObfyLicenseSigner.GenerateKeyPair(2048);
        var (_, pub2) = ObfyLicenseSigner.GenerateKeyPair(2048);

        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var hwid = ObfyHardwareId.Compute("AcmeApp");
        hwid.ShouldStartWith("hwid:");
        hwid.Length.ShouldBe(37);
        ObfyHardwareId.Compute("AcmeApp").ShouldBe(hwid);
        ObfyHardwareId.Compute("OtherApp").ShouldNotBe(hwid);

        var payload = new ObfyLicensePayload
        {
            Product = "AcmeApp",
            Customer = "Acme Corp",
            Email = "ops@acme.example",
            IssuedUtc = now.AddDays(-1),
            ExpiresUtc = now.AddDays(30),
            MaxMajorVersion = 2,
            Features = ["Pro", "Export"],
            HardwareId = hwid,
            Metadata = new Dictionary<string, string> { ["seats"] = "10" }
        };

        var token = ObfyLicenseSigner.Sign(payload, priv1);
        token.ShouldStartWith("OBFYLIC1.");

        // 1. Valid license passes all checks.
        var ok = ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions
        {
            ExpectedProduct = "AcmeApp",
            CurrentMajorVersion = 2,
            RequireHardwareMatch = true,
            HardwareSalt = "AcmeApp",
            RequiredFeature = "pro",
            UtcNowOverride = now
        });
        ok.IsValid.ShouldBeTrue(ok.Message);
        ok.FailureReason.ShouldBe(ObfyLicenseFailureReason.None);
        ok.HasFeature("Export").ShouldBeTrue();
        ok.HasFeature("Enterprise").ShouldBeFalse();
        ok.DaysRemaining.ShouldBe(30);
        ok.Payload!.Metadata["seats"].ShouldBe("10");

        // 2. Wrong public key fails signature verification.
        ObfyLicenseValidator.Validate(token, pub2, new ObfyLicenseValidationOptions { UtcNowOverride = now })
            .FailureReason.ShouldBe(ObfyLicenseFailureReason.InvalidSignature);

        // 3. Tampering a single character in payload fails signature verification.
        var parts = token.Split('.');
        var flipped = parts[1][0] == 'A' ? 'B' + parts[1][1..] : 'A' + parts[1][1..];
        ObfyLicenseValidator.Validate($"{parts[0]}.{flipped}.{parts[2]}", pub1, new ObfyLicenseValidationOptions { UtcNowOverride = now })
            .FailureReason.ShouldBe(ObfyLicenseFailureReason.InvalidSignature);

        // 4. Product mismatch.
        ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions { ExpectedProduct = "OtherApp", UtcNowOverride = now })
            .FailureReason.ShouldBe(ObfyLicenseFailureReason.ProductMismatch);

        // 5. Expired license.
        ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions { UtcNowOverride = now.AddDays(40) })
            .FailureReason.ShouldBe(ObfyLicenseFailureReason.Expired);

        // 6. Not yet valid license.
        ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions { UtcNowOverride = now.AddDays(-10) })
            .FailureReason.ShouldBe(ObfyLicenseFailureReason.NotYetValid);

        // 7. Major version not covered.
        ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions { CurrentMajorVersion = 3, UtcNowOverride = now })
            .FailureReason.ShouldBe(ObfyLicenseFailureReason.VersionNotCovered);

        // 8. Hardware mismatch.
        ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions
        {
            CurrentHardwareIdOverride = "hwid:00000000000000000000000000000000",
            UtcNowOverride = now
        }).FailureReason.ShouldBe(ObfyLicenseFailureReason.HardwareMismatch);

        // 9. Missing feature.
        ObfyLicenseValidator.Validate(token, pub1, new ObfyLicenseValidationOptions
        {
            HardwareSalt = "AcmeApp",
            RequiredFeature = "Enterprise",
            UtcNowOverride = now
        }).FailureReason.ShouldBe(ObfyLicenseFailureReason.MissingFeature);
    }

    [Fact]
    public async Task LicenseEnforcementObfuscator_EnforcesOfflineRsaGatesAndRaspCallback_WithZeroRuntimeDeps()
    {
        var (privPem, pubPem) = ObfyLicenseSigner.GenerateKeyPair(2048);

        const string source = """
            using System;
            using Obfy.Attributes;

            namespace LicensedApp
            {
                public static class Program
                {
                    [ObfyRaspCallback(ObfyRaspEvent.LicenseInvalid)]
                    public static bool OnInvalidLicense(string reason)
                    {
                        Console.WriteLine("RASP:" + reason);
                        return false;
                    }

                    [ObfyRequireLicense(Feature = "Pro")]
                    private static string RunProFeature() => "PRO-OK";

                    public static int Main(string[] args)
                    {
                        Console.WriteLine("BASE-OK");
                        if (args.Length > 0 && args[0] == "pro")
                        {
                            Console.WriteLine(RunProFeature());
                        }
                        return 0;
                    }
                }
            }
            """;

        var inputDll = CompileConsoleApp(source, "LicensedApp");
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(outDir);
        var outputDll = Path.Combine(outDir, "LicensedApp.dll");
        File.Copy(Path.ChangeExtension(inputDll, ".runtimeconfig.json"), Path.ChangeExtension(outputDll, ".runtimeconfig.json"));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "license-repro-seed",
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor },
            ControlFlow = { Enabled = true, Intensity = 40 },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Metadata = { RemoveDebugInfo = true, StripObfyAttributes = true },
            Licensing =
            {
                Enabled = true,
                PublicKeyPem = pubPem,
                ProductName = "LicensedApp",
                CurrentMajorVersion = 2,
                CheckAtEntryPoint = true
            }
        };

        using var container = BuildCoreContainer();
        var service = container.Resolve<IObfuscationService>();

        var res1 = await service.ObfuscateAsync(inputDll, outputDll, settings);
        res1.Success.ShouldBeTrue(res1.ErrorMessage);

        // Verify reproducible output with Licensing enabled!
        var outputDll2 = Path.Combine(_tempDir, "out2", "LicensedApp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputDll2)!);
        var res2 = await service.ObfuscateAsync(inputDll, outputDll2, settings);
        res2.Success.ShouldBeTrue(res2.ErrorMessage);
        File.ReadAllBytes(outputDll).SequenceEqual(File.ReadAllBytes(outputDll2)).ShouldBeTrue(
            "Reproducible mode with Licensing enabled must emit byte-for-byte identical assemblies.");

        // Verify ZERO runtime dependency on Obfy.Licensing.dll or Obfy.Attributes.dll!
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(outputDll)))
        {
            mod.GetAssemblyRefs().ShouldNotContain(a => a.Name == "Obfy.Licensing");
            mod.GetAssemblyRefs().ShouldNotContain(a => a.Name == "Obfy.Attributes");
        }

        // Prepare license files for live execution tests.
        var proLic = Path.Combine(_tempDir, "pro.obfylic");
        var basicLic = Path.Combine(_tempDir, "basic.obfylic");
        var expiredLic = Path.Combine(_tempDir, "expired.obfylic");
        var tamperedLic = Path.Combine(_tempDir, "tampered.obfylic");

        var proToken = ObfyLicenseSigner.Sign(new ObfyLicensePayload
        {
            Product = "LicensedApp",
            Customer = "Pro Customer",
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(30),
            MaxMajorVersion = 2,
            Features = ["Pro"]
        }, privPem);
        await File.WriteAllTextAsync(proLic, proToken);

        var basicToken = ObfyLicenseSigner.Sign(new ObfyLicensePayload
        {
            Product = "LicensedApp",
            Customer = "Basic Customer",
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(30),
            MaxMajorVersion = 2,
            Features = ["Basic"]
        }, privPem);
        await File.WriteAllTextAsync(basicLic, basicToken);

        var expiredToken = ObfyLicenseSigner.Sign(new ObfyLicensePayload
        {
            Product = "LicensedApp",
            Customer = "Expired Customer",
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(-2),
            MaxMajorVersion = 2,
            Features = ["Pro"]
        }, privPem);
        await File.WriteAllTextAsync(expiredLic, expiredToken);

        var parts = proToken.Split('.');
        var badPayload = (parts[1][0] == 'A' ? 'B' : 'A') + parts[1][1..];
        await File.WriteAllTextAsync(tamperedLic, $"{parts[0]}.{badPayload}.{parts[2]}");

        // 1. Valid Pro license runs both base and [ObfyRequireLicense(Feature = "Pro")] method!
        var rPro = RunDotnet(outputDll, ["pro"], proLic);
        rPro.ExitCode.ShouldBe(0, rPro.Stderr + rPro.Stdout);
        rPro.Stdout.ShouldContain("BASE-OK");
        rPro.Stdout.ShouldContain("PRO-OK");

        // 2. Basic license runs base, blocks Pro feature & fires RASP callback!
        var rBasicBase = RunDotnet(outputDll, [], basicLic);
        rBasicBase.ExitCode.ShouldBe(0, rBasicBase.Stderr + rBasicBase.Stdout);
        rBasicBase.Stdout.ShouldContain("BASE-OK");

        var rBasicPro = RunDotnet(outputDll, ["pro"], basicLic);
        rBasicPro.ExitCode.ShouldNotBe(0);
        rBasicPro.Stdout.ShouldContain("RASP:license-missing-feature:Pro");
        rBasicPro.Stdout.ShouldNotContain("PRO-OK");

        // 3. Tampered license rejected at entry point!
        var rTampered = RunDotnet(outputDll, [], tamperedLic);
        rTampered.ExitCode.ShouldNotBe(0);
        rTampered.Stdout.ShouldContain("RASP:license-invalid-signature");
        rTampered.Stdout.ShouldNotContain("BASE-OK");

        // 4. Expired license rejected at entry point!
        var rExpired = RunDotnet(outputDll, [], expiredLic);
        rExpired.ExitCode.ShouldNotBe(0);
        rExpired.Stdout.ShouldContain("RASP:license-expired");
        rExpired.Stdout.ShouldNotContain("BASE-OK");

        // 5. Missing license rejected at entry point!
        var rMissing = RunDotnet(outputDll, [], Path.Combine(_tempDir, "does-not-exist.obfylic"));
        rMissing.ExitCode.ShouldNotBe(0);
        rMissing.Stdout.ShouldContain("RASP:license-missing");
        rMissing.Stdout.ShouldNotContain("BASE-OK");
    }

    private string CompileConsoleApp(string source, string assemblyName)
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(ObfyRequireLicenseAttribute).Assembly.Location)
        };
        foreach (var path in tpa)
        {
            var file = Path.GetFileName(path);
            if (file is "System.Private.CoreLib.dll" or "System.Runtime.dll" or "System.Console.dll" or "netstandard.dll")
                refs.Add(MetadataReference.CreateFromFile(path));
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));

        var dllPath = Path.Combine(_tempDir, assemblyName + ".dll");
        var emit = compilation.Emit(dllPath);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics));

        var runtimeConfig = """
            {
              "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "10.0.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(dllPath, ".runtimeconfig.json"), runtimeConfig);
        return dllPath;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunDotnet(string dllPath, string[] appArgs, string licensePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Path.GetDirectoryName(dllPath)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(dllPath);
        foreach (var a in appArgs)
            psi.ArgumentList.Add(a);
        psi.Environment["OBFY_LICENSE_PATH"] = licensePath;
        psi.Environment["OBFY_LICENSE_DATA"] = string.Empty;

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);
        return (proc.ExitCode, stdout, stderr);
    }

    private static IContainer BuildCoreContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(NullLoggerFactory.Instance).As<ILoggerFactory>().SingleInstance();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }
}
