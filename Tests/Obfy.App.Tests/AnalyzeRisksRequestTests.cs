using Microsoft.Extensions.Logging.Abstractions;
using Obfy.App.Features.Results;
using Obfy.App.Services;
using Obfy.App.Sessions;
using Obfy.Core.Services;
using Shouldly;

namespace Obfy.App.Tests;

public sealed class AnalyzeRisksRequestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-app-risks-" + Guid.NewGuid().ToString("N"));

    public AnalyzeRisksRequestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task AnalyzeRisks_ReturnsEmptyWhenNoAssemblies_AndAnalyzesIncludedAssemblies()
    {
        var settingsSvc = new SettingsService(NullLogger<SettingsService>.Instance, Path.Combine(_dir, "prefs.json"));
        using var inputSession = new InputSession(settingsSvc);
        var protectionSession = new ProtectionSession();
        var analyzer = new ReflectionRiskAnalyzer();
        var handler = new AnalyzeRisksRequestHandler(inputSession, protectionSession, analyzer);

        var empty = await handler.Handle(new AnalyzeRisksRequest(), CancellationToken.None);
        empty.Assemblies.ShouldBeEmpty();
        empty.HighCount.ShouldBe(0);

        // Add a real assembly (Obfy.Attributes.dll or current test assembly) and verify analysis succeeds.
        var sampleAssembly = typeof(Obfy.Core.Models.ObfySettings).Assembly.Location;
        inputSession.AddPaths([sampleAssembly]);

        var res = await handler.Handle(new AnalyzeRisksRequest(), CancellationToken.None);
        res.Assemblies.Count.ShouldBe(1);
        res.Assemblies[0].Error.ShouldBeNull();
        res.Assemblies[0].TotalTypes.ShouldBeGreaterThan(0);
        res.Assemblies[0].TotalMethods.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task AnalyzeRisks_ReportsUnreadableAssemblyInRowError_InsteadOfThrowing()
    {
        var badDll = Path.Combine(_dir, "corrupt.dll");
        await File.WriteAllBytesAsync(badDll, [0x01, 0x02, 0x03, 0x04]);

        var settingsSvc = new SettingsService(NullLogger<SettingsService>.Instance, Path.Combine(_dir, "prefs.json"));
        using var inputSession = new InputSession(settingsSvc);
        inputSession.AddPaths([badDll]);

        var handler = new AnalyzeRisksRequestHandler(inputSession, new ProtectionSession(), new ReflectionRiskAnalyzer());
        var res = await handler.Handle(new AnalyzeRisksRequest(), CancellationToken.None);

        res.Assemblies.Count.ShouldBe(1);
        res.Assemblies[0].Name.ShouldBe("corrupt.dll");
        res.Assemblies[0].Error.ShouldNotBeNullOrWhiteSpace();
    }
}
