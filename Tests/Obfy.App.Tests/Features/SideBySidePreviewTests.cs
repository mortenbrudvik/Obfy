using Obfy.App.Services;
using Obfy.App.Sessions;
using Obfy.Core.Models;
using Shouldly;

namespace Obfy.App.Tests.Features;

public sealed class SideBySidePreviewTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-sbs-preview-{Guid.NewGuid():N}");

    public SideBySidePreviewTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    private sealed class FakeDecompiler : IAssemblyDecompiler
    {
        public string Decompile(string assemblyPath) =>
            $"// decompiled: {Path.GetFileName(assemblyPath)}\npublic class Sample {{}}";
    }

    [Fact]
    public async Task LoadKnownPreviewAsync_ReturnsBothOriginalAndObfuscatedText_WhenReportMapsInputAndOutput()
    {
        var inputPath = Path.Combine(_tempDir, "App.input.dll");
        var outputPath = Path.Combine(_tempDir, "App.obf.dll");
        await File.WriteAllBytesAsync(inputPath, [1, 2, 3]);
        await File.WriteAllBytesAsync(outputPath, [4, 5, 6]);

        var report = new ObfuscationReport
        {
            FileInfo = new FileInfoSection
            {
                InputPath = inputPath,
                OutputPath = outputPath
            }
        };

        var store = new ResultsStore(decompiler: new FakeDecompiler());
        await store.LoadResultsAsync(
            new Dictionary<string, string>(),
            new ObfuscationStatistics(),
            TimeSpan.FromMilliseconds(50),
            report: report,
            previewPaths: [outputPath]);

        var preview = await store.LoadKnownPreviewAsync(outputPath);

        preview.Error.ShouldBeNull();
        preview.Path.ShouldBe(outputPath);
        preview.Text.ShouldContain("App.obf.dll");
        preview.OriginalPath.ShouldBe(inputPath);
        preview.OriginalText.ShouldNotBeNull();
        preview.OriginalText.ShouldContain("App.input.dll");
        preview.OriginalError.ShouldBeNull();
    }
}
