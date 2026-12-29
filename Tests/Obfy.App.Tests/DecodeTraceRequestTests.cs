using System.Text.Json;
using Obfy.App;
using Obfy.App.Features.Results;
using Obfy.App.Services;
using Obfy.App.Sessions;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Shouldly;

namespace Obfy.App.Tests;

public sealed class DecodeTraceRequestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-app-decode-" + Guid.NewGuid().ToString("N"));

    public DecodeTraceRequestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task DecodeTrace_UsesCurrentRunMapOrExternalMapFile_AndValidatesInputs()
    {
        var store = new ResultsStore();
        var decoder = new StackTraceDecoder();
        var handler = new DecodeTraceRequestHandler(store, decoder);

        // Blank trace fails cleanly.
        await Should.ThrowAsync<ObfyApiException>(async () =>
            await handler.Handle(new DecodeTraceRequest("   "), CancellationToken.None));

        // Empty symbol map fails cleanly.
        await Should.ThrowAsync<ObfyApiException>(async () =>
            await handler.Handle(new DecodeTraceRequest("   at a.A.m()"), CancellationToken.None));

        // Current run symbol map works.
        await store.LoadResultsAsync(
            new Dictionary<string, string>
            {
                ["Namespace:App.Orders"] = "a",
                ["Type:App.Orders.OrderService"] = "A",
                ["Method:App.Orders.OrderService.Submit(System.Void ())"] = "m"
            },
            new ObfuscationStatistics(),
            TimeSpan.FromMilliseconds(50));

        var currentRes = await handler.Handle(new DecodeTraceRequest("   at a.A.m()"), CancellationToken.None);
        currentRes.ResolvedFrames.ShouldBe(1);
        currentRes.MapSource.ShouldBe("Current run");
        currentRes.DecodedText.ShouldContain("at App.Orders.OrderService.Submit()");

        // External saved map file works even when overriding the current run.
        var extMapPath = Path.Combine(_dir, "saved.map.json");
        await File.WriteAllTextAsync(extMapPath, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["Type:Legacy.Calc"] = "Z",
            ["Method:Legacy.Calc.Add(System.Int32 (System.Int32,System.Int32))"] = "x"
        }));

        var extRes = await handler.Handle(new DecodeTraceRequest("   at Legacy.Z.x(Int32 a, Int32 b)", extMapPath), CancellationToken.None);
        extRes.ResolvedFrames.ShouldBe(1);
        extRes.MapSource.ShouldBe("saved.map.json");
        extRes.DecodedText.ShouldContain("at Legacy.Calc.Add(Int32 a, Int32 b)");
    }

    [Fact]
    public async Task PickDecodeMap_ReturnsPickedPathOrCancelled()
    {
        var dialogs = new FakeFileDialogs(["C:\\maps\\obfy-map.json"]);

        var handler = new PickDecodeMapRequestHandler(dialogs);
        var res = await handler.Handle(new PickDecodeMapRequest(), CancellationToken.None);
        res.Picked.ShouldBeTrue();
        res.Path.ShouldBe("C:\\maps\\obfy-map.json");

        dialogs.Files = Array.Empty<string>();
        var cancelled = await handler.Handle(new PickDecodeMapRequest(), CancellationToken.None);
        cancelled.Picked.ShouldBeFalse();
        cancelled.Path.ShouldBeNull();
    }

    private sealed class FakeFileDialogs(string[] files) : IFileDialogs
    {
        public string[] Files { get; set; } = files;
        public Task<string[]> PickFilesAsync(string title, string filter, bool multi) => Task.FromResult(Files);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveAsync(string title, string filter, string? defaultName) => Task.FromResult<string?>(null);
        public Task<string?> PickKeyAsync() => Task.FromResult<string?>(null);
    }
}
