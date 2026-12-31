using System.Diagnostics;
using System.Security.Cryptography;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Contract and script execution tests for the automated multi-artifact GitHub Release &amp; Authenticode
/// signing pipeline (<c>.github/workflows/release.yml</c>, <c>build/New-ReleaseChecksums.ps1</c>,
/// <c>build/Sign-Authenticode.ps1</c>).
/// </summary>
public sealed class ReleaseWorkflowContractTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-release-tests-{Guid.NewGuid():N}");

    public ReleaseWorkflowContractTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void ReleaseWorkflow_StagesAllDistributablesWithLockedRestoreAndChecksums()
    {
        var workflowPath = Path.Combine(RepoRoot, ".github", "workflows", "release.yml");
        File.Exists(workflowPath).ShouldBeTrue();
        var yaml = File.ReadAllText(workflowPath);

        yaml.ShouldContain("Resolve-PackageVersion.ps1");
        yaml.ShouldContain("dotnet restore Obfy.sln --locked-mode");
        yaml.ShouldContain("Sign-Authenticode.ps1");
        yaml.ShouldContain("New-ReleaseChecksums.ps1");
        yaml.ShouldContain("Obfy.Console.csproj");
        yaml.ShouldContain("Obfy.Core.csproj");
        yaml.ShouldContain("Obfy.MSBuild.csproj");
        yaml.ShouldContain("Obfy.Attributes.csproj");
        yaml.ShouldContain("Obfy.Licensing.csproj");
        yaml.ShouldContain("Obfy.Diagnostics.csproj");
        yaml.ShouldContain("Obfy.VisualStudio.vsix");
        yaml.ShouldContain("com.obfy.unity-");
        yaml.ShouldContain("Obfy.Rider-*.zip");
        yaml.ShouldContain("Src/Obfy.VSCode");
        yaml.ShouldContain("build-msix.ps1");
        yaml.ShouldContain("build-installer.ps1");
        yaml.ShouldContain("actions/attest-build-provenance@");
        yaml.ShouldContain("id-token: write");
        yaml.ShouldContain("attestations: write");
        yaml.ShouldContain("gh release upload");
        yaml.ShouldContain("OBFY_SIGN_CERT_BASE64");
        yaml.ShouldContain("OBFY_ARTIFACT_SIGNING_ENDPOINT");
        yaml.ShouldContain("OBFY_ARTIFACT_SIGNING_ACCOUNT");
        yaml.ShouldContain("OBFY_ARTIFACT_SIGNING_PROFILE");
    }

    [Fact]
    public void MarketplacePublishWorkflow_CoversAllChannelsAndGatesOnSecrets()
    {
        var workflowPath = Path.Combine(RepoRoot, ".github", "workflows", "publish-marketplaces.yml");
        File.Exists(workflowPath).ShouldBeTrue();
        var yaml = File.ReadAllText(workflowPath);

        yaml.ShouldContain("VSCE_PAT");
        yaml.ShouldContain("OVSX_PAT");
        yaml.ShouldContain("VS_MARKETPLACE_PAT");
        yaml.ShouldContain("JETBRAINS_MARKETPLACE_TOKEN");
        yaml.ShouldContain("ENABLE_OPENUPM_PUBLISH");
        yaml.ShouldContain("vs-marketplace-manifest.json");
        yaml.ShouldContain("VsixPublisher.exe");
        yaml.ShouldContain("publishPlugin");
        yaml.ShouldContain("upm/v${RELEASE_VERSION}");

        var manifestPath = Path.Combine(RepoRoot, "Src", "Obfy.VisualStudio", "vs-marketplace-manifest.json");
        File.Exists(manifestPath).ShouldBeTrue();
    }

    [Fact]
    public void NewReleaseChecksumsScript_GeneratesSortedLowercaseSha256Sums()
    {
        var shell = ResolvePowerShell();
        if (shell is null)
            return;

        var fileB = Path.Combine(_tempDir, "b-installer.exe");
        var fileA = Path.Combine(_tempDir, "a-package.nupkg");
        File.WriteAllText(fileB, "installer-bytes");
        File.WriteAllText(fileA, "package-bytes");

        var script = Path.Combine(RepoRoot, "build", "New-ReleaseChecksums.ps1");
        var (exitCode, stdout, stderr) = RunScript(shell, script, ["-Directory", _tempDir]);
        exitCode.ShouldBe(0, stderr + stdout);

        var sumsPath = Path.Combine(_tempDir, "SHA256SUMS.txt");
        File.Exists(sumsPath).ShouldBeTrue();
        var lines = File.ReadAllLines(sumsPath);
        lines.Length.ShouldBe(2);

        var expectedA = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fileA))).ToLowerInvariant();
        var expectedB = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fileB))).ToLowerInvariant();
        lines[0].ShouldBe($"{expectedA}  a-package.nupkg");
        lines[1].ShouldBe($"{expectedB}  b-installer.exe");
    }

    [Fact]
    public void SignAuthenticodeScript_SkipsCleanlyWhenAllowUnsignedAndFailsClosedWhenRequired()
    {
        var shell = ResolvePowerShell();
        if (shell is null)
            return;

        var dummyExe = Path.Combine(_tempDir, "dummy.exe");
        File.WriteAllBytes(dummyExe, [0x4D, 0x5A]);

        var script = Path.Combine(RepoRoot, "build", "Sign-Authenticode.ps1");

        var (allowExit, _, allowErr) = RunScript(shell, script, ["-Path", dummyExe, "-AllowUnsigned"], clearSignEnv: true);
        allowExit.ShouldBe(0, allowErr);

        var (reqExit, _, _) = RunScript(shell, script, ["-Path", dummyExe, "-RequireSigning"], clearSignEnv: true);
        reqExit.ShouldNotBe(0);
    }

    [Fact]
    public void SignAuthenticodeScript_FailsClosedOnPartialArtifactSigningConfig()
    {
        var shell = ResolvePowerShell();
        if (shell is null)
            return;

        var dummyExe = Path.Combine(_tempDir, "dummy.exe");
        File.WriteAllBytes(dummyExe, [0x4D, 0x5A]);

        var script = Path.Combine(RepoRoot, "build", "Sign-Authenticode.ps1");
        var extraEnv = new Dictionary<string, string>
        {
            ["OBFY_ARTIFACT_SIGNING_ENDPOINT"] = "https://weu.codesigning.azure.net"
        };

        var (exitCode, stdout, stderr) = RunScript(
            shell,
            script,
            ["-Path", dummyExe, "-AllowUnsigned"],
            clearSignEnv: true,
            extraEnv: extraEnv);

        exitCode.ShouldNotBe(0);
        (stdout + stderr).ShouldContain("Partial Microsoft Artifact Signing configuration");
    }

    private static string? ResolvePowerShell()
    {
        foreach (var candidate in new[] { "pwsh", "powershell" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = candidate,
                    ArgumentList = { "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (p is not null)
                {
                    p.WaitForExit(5000);
                    if (p.ExitCode == 0)
                        return candidate;
                }
            }
            catch
            {
                // Try next shell.
            }
        }

        return null;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunScript(
        string shell,
        string scriptPath,
        string[] extraArgs,
        bool clearSignEnv = false,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = shell,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in extraArgs)
            psi.ArgumentList.Add(arg);

        if (clearSignEnv)
        {
            psi.Environment["OBFY_SIGN_CERT_BASE64"] = string.Empty;
            psi.Environment["OBFY_SIGN_CERT_PASSWORD"] = string.Empty;
            psi.Environment["OBFY_ARTIFACT_SIGNING_ENDPOINT"] = string.Empty;
            psi.Environment["OBFY_ARTIFACT_SIGNING_ACCOUNT"] = string.Empty;
            psi.Environment["OBFY_ARTIFACT_SIGNING_PROFILE"] = string.Empty;
            psi.Environment["OBFY_ARTIFACT_SIGNING_DLIB_PATH"] = string.Empty;
        }

        if (extraEnv is not null)
        {
            foreach (var (key, value) in extraEnv)
                psi.Environment[key] = value;
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(30_000);
        return (process.ExitCode, stdout, stderr);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
