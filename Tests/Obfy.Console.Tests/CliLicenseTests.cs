using System.CommandLine;
using System.Text.Json;
using Obfy.Console;
using Shouldly;

namespace Obfy.Console.Tests;

/// <summary>
/// End-to-end CLI tests for <c>obfy license keygen</c>, <c>sign</c>, <c>verify</c>, and <c>hwid</c>.
/// </summary>
public sealed class CliLicenseTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-cli-lic-{Guid.NewGuid():N}");

    public CliLicenseTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task LicenseCli_KeygenSignVerifyAndHwid_RoundTripsCleanly()
    {
        var keysDir = Path.Combine(_tempDir, "keys");
        var licPath = Path.Combine(_tempDir, "customer.obfylic");

        // 1. Keygen
        var (kgCode, kgOut, kgErr) = await InvokeAsync(["license", "keygen", "--out", keysDir, "--bits", "2048"]);
        kgCode.ShouldBe(0, kgErr);
        kgOut.ShouldContain("Generated RSA-2048 keypair");
        var privPath = Path.Combine(keysDir, "private.pem");
        var pubPath = Path.Combine(keysDir, "public.pem");
        File.Exists(privPath).ShouldBeTrue();
        File.Exists(pubPath).ShouldBeTrue();

        // Refuses overwrite without --force.
        var (kgDupCode, _, _) = await InvokeAsync(["license", "keygen", "--out", keysDir, "--bits", "2048"]);
        kgDupCode.ShouldNotBe(0);

        // 2. HWID
        var (hwidCode, hwidOut, hwidErr) = await InvokeAsync(["license", "hwid", "--salt", "DemoProduct"]);
        hwidCode.ShouldBe(0, hwidErr);
        var hwid = hwidOut.Trim();
        hwid.ShouldStartWith("hwid:");

        // 3. Sign
        var (signCode, signOut, signErr) = await InvokeAsync([
            "license", "sign",
            "--key", privPath,
            "--product", "DemoProduct",
            "--customer", "Contoso",
            "--features", "Pro,Export",
            "--expires", "2099-12-31",
            "--max-major", "3",
            "--hwid", hwid,
            "--meta", "seats=25",
            "-o", licPath
        ]);
        signCode.ShouldBe(0, signErr);
        signOut.ShouldContain("Signed license");
        File.Exists(licPath).ShouldBeTrue();

        // 4. Verify (text + json)
        var (verCode, verOut, verErr) = await InvokeAsync([
            "license", "verify", licPath,
            "--public-key", pubPath,
            "--product", "DemoProduct",
            "--feature", "Pro",
            "--major", "3",
            "--check-hwid",
            "--salt", "DemoProduct"
        ]);
        verCode.ShouldBe(0, verErr);
        verOut.ShouldContain("Status: VALID");
        verOut.ShouldContain("Contoso");

        var (jsonCode, jsonOut, jsonErr) = await InvokeAsync([
            "license", "verify", licPath,
            "--public-key", pubPath,
            "--format", "json"
        ]);
        jsonCode.ShouldBe(0, jsonErr);
        using var doc = JsonDocument.Parse(jsonOut);
        doc.RootElement.GetProperty("isValid").GetBoolean().ShouldBeTrue();

        // 5. Verify fails with missing feature
        var (failCode, failOut, _) = await InvokeAsync([
            "license", "verify", licPath,
            "--public-key", pubPath,
            "--feature", "Enterprise"
        ]);
        failCode.ShouldNotBe(0);
        failOut.ShouldContain("MissingFeature");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(string[] args)
    {
        var root = CliCommandBuilder.CreateRootCommand();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var config = new InvocationConfiguration
        {
            Output = stdout,
            Error = stderr
        };
        var exitCode = await root.Parse(args).InvokeAsync(config);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
