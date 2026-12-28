using Microsoft.Extensions.Logging.Abstractions;
using Obfy.App.Sessions;
using Obfy.App.Tests.Common;
using Shouldly;

namespace Obfy.App.Tests.Sessions;

/// <summary>The text the page sends for the output folder and the symbol map's path: what is accepted, and what resets.</summary>
public sealed class InputSessionOutputSettingsTests
{
    private readonly FakeSettings _settings = new();

    private InputSession Create() =>
        new(_settings, null, new FakeShell(), null, NullLogger<InputSession>.Instance, TimeSpan.Zero);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void SetSymbolMapPath_Empty_GoesBackToTheDefault_NotAnError(string cleared)
    {
        // The page sends {path:""} when the user empties the box.
        var session = Create();
        session.SetWriteSymbolMap(true);
        session.SetSymbolMapPath(@"maps\m.json");
        session.GetSnapshot().SymbolMapPath.ShouldBe(@"maps\m.json");

        Should.NotThrow(() => session.SetSymbolMapPath(cleared));

        var snapshot = session.GetSnapshot();
        snapshot.SymbolMapPath.ShouldBeEmpty();
        snapshot.ResolvedSymbolMapPath.ShouldNotBeNull().ShouldEndWith("symbolmap.json");
    }

    [Fact]
    public void SetSymbolMapPath_EmptyWhileAlreadyDefault_IsANoOp()
    {
        var session = Create();
        session.SetWriteSymbolMap(true);
        var before = session.GetSnapshot().Revision;

        Should.NotThrow(() => session.SetSymbolMapPath(""));

        session.GetSnapshot().Revision.ShouldBe(before);
    }

    [Theory]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\C:\out")]
    [InlineData(@"\\?\UNC\server\share\out")]
    [InlineData("//./pipe/obfy")]
    [InlineData("//?/C:/out")]
    public void SetOutputFolder_DevicePath_IsRefused(string text)
    {
        var session = Create();

        var ex = Should.Throw<ObfyApiException>(() => session.SetOutputFolder(text));

        ex.Code.ShouldBe("output.invalidPath");
        session.GetSnapshot().OutputFolder.ShouldBeEmpty();
        _settings.OutputAssignments.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\C:\out\map.json")]
    public void SetSymbolMapPath_DevicePath_IsRefused(string text)
    {
        // The run writes the map there, so a device path would be written to as a file.
        var session = Create();
        session.SetWriteSymbolMap(true);

        Should.Throw<ObfyApiException>(() => session.SetSymbolMapPath(text)).Code.ShouldBe("output.invalidPath");
        session.GetSnapshot().SymbolMapPath.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public void SetOutputFolder_OrdinaryUncShare_StillWorks()
    {
        // A probe that finds nothing, so the test does not wait on a network lookup.
        var session = new InputSession(_settings, null, new FakeShell(), null, NullLogger<InputSession>.Instance, TimeSpan.Zero, new NothingThere());

        session.SetOutputFolder(@"\\server\share\out");

        session.GetSnapshot().OutputFolder.ShouldBe(@"\\server\share\out");
    }

    [Fact]
    public void SetOutputFolder_APathThatIsAFile_IsStillRefused()
    {
        var session = new InputSession(_settings, null, new FakeShell(), null, NullLogger<InputSession>.Instance, TimeSpan.Zero, new EverythingIsAFile());
        var filePath = OperatingSystem.IsWindows() ? @"C:\some\file.dll" : "/some/file.dll";

        Should.Throw<ObfyApiException>(() => session.SetOutputFolder(filePath)).Code.ShouldBe("output.isFile");
    }

    [Fact]
    public void SymbolMapPath_PersistsAcrossSessions_AndClearsBackToNull()
    {
        var session = Create();
        session.SetWriteSymbolMap(true);
        session.SetSymbolMapPath(@"maps\custom.json");

        _settings.SymbolMapPath.ShouldBe(@"maps\custom.json");
        _settings.Saves.ShouldBe(2);

        // A fresh session restores both toggle and custom symbol map path from preferences.
        var restored = Create();
        restored.GetSnapshot().WriteSymbolMap.ShouldBeTrue();
        restored.GetSnapshot().SymbolMapPath.ShouldBe(@"maps\custom.json");

        // Clearing the path persists null so future sessions return to the default name.
        restored.SetSymbolMapPath("");
        _settings.SymbolMapPath.ShouldBeNull();
    }

    [Theory]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\C:\out\map.json")]
    public void StoredInvalidSymbolMapPath_IsIgnoredOnStartup(string invalid)
    {
        _settings.GenerateSymbolMap = true;
        _settings.SymbolMapPath = invalid;

        var session = Create();

        session.GetSnapshot().WriteSymbolMap.ShouldBeTrue();
        session.GetSnapshot().SymbolMapPath.ShouldBeEmpty();
    }

    [Fact]
    public async Task PickSymbolMap_PassesResolvedPathToDialog_AndPersistsChosenPath()
    {
        var dialogs = new FakeDialogs();
        var session = Create();
        var outDir = Path.Combine(Path.GetTempPath(), $"obfy-ui045-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outDir);
        try
        {
            session.SetOutputFolder(outDir);
            session.SetWriteSymbolMap(true);
            var chosen = Path.Combine(outDir, "release-map.json");
            dialogs.SavePath = chosen;

            var handler = new Obfy.App.Features.Output.PickSymbolMapRequestHandler(
                session, dialogs, IdleRun.For(session, new ProtectionSession()));
            var snapshot = await handler.Handle(new Obfy.App.Features.Output.PickSymbolMapRequest(), default);

            dialogs.LastSaveDefaultName.ShouldBe(Path.Combine(outDir, "symbolmap.json"));
            snapshot.SymbolMapPath.ShouldBe(chosen);
            _settings.SymbolMapPath.ShouldBe(chosen);
        }
        finally
        {
            Directory.Delete(outDir, recursive: true);
        }
    }

    private sealed class NothingThere : Obfy.App.Services.IPathProbe
    {
        public bool FileExists(string path) => false;

        public bool DirectoryExists(string path) => false;
    }

    private sealed class EverythingIsAFile : Obfy.App.Services.IPathProbe
    {
        public bool FileExists(string path) => true;

        public bool DirectoryExists(string path) => false;
    }
}
