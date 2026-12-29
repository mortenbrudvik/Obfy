using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests.Solution;

public class ClosedSetProcessorTests
{
    private const string LibSource = """
        namespace Lib.Api;
        public class Greeter
        {
            public static string Hello() => "hi";
        }
        """;

    // ConsoleApplication requires an entry point; Main is otherwise unused.
    private const string AppSource = """
        using Lib.Api;
        public static class Program
        {
            public static void Main() { }
            public static string Run() => Greeter.Hello();
        }
        """;

    private const string ExtraSource = """
        namespace Extra.Api;
        public class Unused
        {
            public static string Ping() => "pong";
        }
        """;

    private const string GenericLibSource = """
        namespace Lib.Api;
        public class Box<T>
        {
            public static string Id(T value) => "ok";
        }
        """;

    private const string GenericAppSource = """
        using Lib.Api;
        public static class Program
        {
            public static void Main() { }
            public static string Run() => Box<int>.Id(42);
        }
        """;

    private const string GenericMethodLibSource = """
        namespace Lib.Api;
        public static class Util
        {
            public static string Id<T>(T value) => "ok";
        }
        """;

    private const string GenericMethodAppSource = """
        using Lib.Api;
        public static class Program
        {
            public static void Main() { }
            public static string Run() => Util.Id<int>(42);
        }
        """;

    private const string GenericFieldLibSource = """
        namespace Lib.Api;
        public class Box<T>
        {
            public static readonly string Tag = "ok";
        }
        """;

    private const string GenericFieldAppSource = """
        using Lib.Api;
        public static class Program
        {
            public static void Main() { }
            public static string Run() => Box<int>.Tag;
        }
        """;

    [Fact]
    public void ClosedSetInput_FromIncluded_CopiesPathAndHints()
    {
        var hints = new ProjectSettingsHints { PreservePublicApi = true };
        var entry = ProjectProtectionEntry.Included(@"C:\src\App.csproj", "App", @"C:\out\App.dll", hints);

        var input = ClosedSetInput.FromIncluded(entry);

        input.AssemblyPath.ShouldBe(@"C:\out\App.dll");
        input.Hints.PreservePublicApi.ShouldBeTrue();
    }

    [Fact]
    public void ClosedSetInput_FromIncluded_RejectedWhenSkipped()
    {
        var entry = ProjectProtectionEntry.Skipped(@"C:\src\Tests.csproj", "Tests", ProjectSkipReason.Test);

        Should.Throw<ArgumentException>(() => ClosedSetInput.FromIncluded(entry));
    }

    [Fact]
    public void RenameClosedSet_RewritesLibTypeRefsInApp_AndProgramRunStillReturnsHi()
    {
        using var fixture = new ClosedSetEmit();
        var (libModule, appModule) = fixture.LoadClosedSet();
        var greeter = libModule.GetTypes().Single(t => t.Name == "Greeter");
        var greeterRef = appModule.GetTypeRefs().Single(r => r.Name == "Greeter");

        var libSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var appSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var shared = PipelineContext.ForAssembly(libModule, libSettings);
        var renamer = CreateRenamer();

        renamer.RenameClosedSet([(libModule, libSettings), (appModule, appSettings)], shared);

        greeter.Name.String.ShouldNotBe("Greeter");
        greeterRef.Name.ShouldBe(greeter.Name);
        greeterRef.Namespace.ShouldBe(greeter.Namespace);

        var (libPath, appPath) = fixture.Write(libModule, appModule);
        InvokeProgramRun(appPath, libPath).ShouldBe("hi");
    }

    [Fact]
    public void RenameClosedSet_SameNamedNestedTypes_KeepDistinctTargets()
    {
        const string nestedLib = """
            namespace N;
            public class OuterA
            {
                public class Builder
                {
                    public static int V() => 11;
                }
            }
            public class OuterB
            {
                public class Builder
                {
                    public static int V() => 22;
                }
            }
            """;
        const string nestedApp = """
            public static class Program
            {
                public static void Main() { }
                public static string Run() => (N.OuterA.Builder.V() * 100 + N.OuterB.Builder.V()).ToString();
            }
            """;

        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileSource(nestedLib, "Lib", OutputKind.DynamicallyLinkedLibrary);
        var appPath = fixture.CompileSource(nestedApp, "App", OutputKind.ConsoleApplication, libPath);
        var ctx = ModuleDef.CreateModuleContext();
        using var lib = ModuleDefMD.Load(File.ReadAllBytes(libPath), ctx);
        using var app = ModuleDefMD.Load(File.ReadAllBytes(appPath), ctx);
        ((dnlib.DotNet.AssemblyResolver)ctx.AssemblyResolver).AddToCache(lib);
        ((dnlib.DotNet.AssemblyResolver)ctx.AssemblyResolver).AddToCache(app);

        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        var shared = PipelineContext.ForAssembly(lib, settings);
        CreateRenamer().RenameClosedSet([(lib, settings), (app, settings)], shared);

        var builders = lib.GetTypes().Where(t => t.DeclaringType != null && t.Methods.Any(m => m.IsStatic && m.Parameters.Count == 0 && m.MethodSig.RetType.ElementType == ElementType.I4)).ToList();
        builders.Count.ShouldBe(2);
        builders[0].Name.String.ShouldNotBe(builders[1].Name.String);

        var (outLib, outApp) = fixture.Write(lib, app);
        InvokeProgramRun(outApp, outLib).ShouldBe("1122");
    }

    [Fact]
    public void RenameClosedSet_PreservePublicApi_KeepsGreeterName()
    {
        using var fixture = new ClosedSetEmit();
        var (libModule, appModule) = fixture.LoadClosedSet();
        var greeter = libModule.GetTypes().Single(t => t.Name == "Greeter");
        var greeterRef = appModule.GetTypeRefs().Single(r => r.Name == "Greeter");

        var libSettings = ClosedSetRenameSettings(preservePublicApi: true);
        var appSettings = ClosedSetRenameSettings(preservePublicApi: true);
        var shared = PipelineContext.ForAssembly(libModule, libSettings);
        var renamer = CreateRenamer();

        renamer.RenameClosedSet([(libModule, libSettings), (appModule, appSettings)], shared);

        greeter.Name.String.ShouldBe("Greeter");
        greeterRef.Name.String.ShouldBe("Greeter");
        greeter.Namespace.String.ShouldBe("Lib.Api");

        var (libPath, appPath) = fixture.Write(libModule, appModule);
        InvokeProgramRun(appPath, libPath).ShouldBe("hi");
    }

    [Fact]
    public void RenameClosedSet_RewritesGenericMemberRefs_AndProgramRunStillReturnsOk()
    {
        using var fixture = new ClosedSetEmit();
        var (libModule, appModule) = fixture.LoadGenericClosedSet();
        var box = libModule.GetTypes().Single(t => t.Name == "Box`1");

        var libSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var appSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var shared = PipelineContext.ForAssembly(libModule, libSettings);
        var renamer = CreateRenamer();

        renamer.RenameClosedSet([(libModule, libSettings), (appModule, appSettings)], shared);

        box.Name.String.ShouldNotBe("Box`1");
        var id = box.Methods.Single(static m => m.IsStatic && m.Parameters.Count == 1);
        id.Name.String.ShouldNotBe("Id");
        var idRef = appModule.GetTypes()
            .SelectMany(static t => t.Methods)
            .SelectMany(static m => m.Body?.Instructions ?? [])
            .Select(static i => i.Operand)
            .OfType<MemberRef>()
            .Single(static r => r.MethodSig?.Params.Count == 1);
        idRef.Name.ShouldBe(id.Name);

        var (libPath, appPath) = fixture.Write(libModule, appModule);
        InvokeProgramRun(appPath, libPath).ShouldBe("ok");
    }

    [Fact]
    public void RenameClosedSet_RewritesGenericMethodSpecs_AndProgramRunStillReturnsOk()
    {
        using var fixture = new ClosedSetEmit();
        var (libModule, appModule) = fixture.LoadGenericMethodClosedSet();
        var util = libModule.GetTypes().Single(t => t.Name == "Util");
        var id = util.Methods.Single(static m => m.HasGenericParameters);

        var libSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var appSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var shared = PipelineContext.ForAssembly(libModule, libSettings);
        var renamer = CreateRenamer();

        renamer.RenameClosedSet([(libModule, libSettings), (appModule, appSettings)], shared);

        id.Name.String.ShouldNotBe("Id");

        var (libPath, appPath) = fixture.Write(libModule, appModule);
        InvokeProgramRun(appPath, libPath).ShouldBe("ok");
    }

    [Fact]
    public void RenameClosedSet_RewritesGenericFieldMemberRefs_AndProgramRunStillReturnsOk()
    {
        using var fixture = new ClosedSetEmit();
        var (libModule, appModule) = fixture.LoadGenericFieldClosedSet();
        var box = libModule.GetTypes().Single(t => t.Name == "Box`1");
        var tag = box.Fields.Single(static f => f.IsStatic);

        var libSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var appSettings = ClosedSetRenameSettings(preservePublicApi: false);
        var shared = PipelineContext.ForAssembly(libModule, libSettings);
        var renamer = CreateRenamer();

        renamer.RenameClosedSet([(libModule, libSettings), (appModule, appSettings)], shared);

        tag.Name.String.ShouldNotBe("Tag");

        var (libPath, appPath) = fixture.Write(libModule, appModule);
        InvokeProgramRun(appPath, libPath).ShouldBe("ok");
    }

    [Fact]
    public async Task ExecuteAsync_AppAndLib_WritesBoth_RenamesLibPublicType_AndRunStillReturnsHi()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "closed-out");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = true } },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.LoadFailures.ShouldBeEmpty();

        var outLib = Path.Combine(outputDir, "Lib.dll");
        var outApp = Path.Combine(outputDir, "App.exe");
        File.Exists(outLib).ShouldBeTrue();
        File.Exists(outApp).ShouldBeTrue();

        using (var libModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(outLib)))
            libModule.GetTypes().ShouldNotContain(t => t.Name == "Greeter");

        InvokeProgramRun(outApp, outLib).ShouldBe("hi");
    }

    [Fact]
    public async Task ExecuteAsync_CorruptSecondInput_FailsTheRun_AndWritesNothing()
    {
        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileLib();
        var badPath = Path.Combine(fixture.Root, "Bad.dll");
        await File.WriteAllTextAsync(badPath, "not a valid assembly");
        var outputDir = Path.Combine(fixture.Root, "load-fail-out");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = false } },
                new ClosedSetInput { AssemblyPath = badPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("failed to load");
        result.LoadFailures.ShouldContain(f => f.Path == badPath);
        result.LoadFailures.ShouldContain(f => f.Path == badPath && !string.IsNullOrWhiteSpace(f.Message));
        result.ModuleResults.ShouldBeEmpty();

        File.Exists(Path.Combine(outputDir, "Lib.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(outputDir, "Bad.dll")).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_PipelineFailure_WritesNothingToOutputDirectory()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "all-or-nothing");
        Directory.CreateDirectory(outputDir);
        var existingLib = Path.Combine(outputDir, "Lib.dll");
        await File.WriteAllTextAsync(existingLib, "keep-me");

        var failingPipeline = new Mock<IObfuscationPipeline>();
        failingPipeline.SetupSequence(p => p.ExecutePhaseRangeAsync(
                It.IsAny<PipelineContext>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ObfuscationResult.Successful(new ObfuscationStatistics()))
            .ReturnsAsync(ObfuscationResult.Failed("boom"));

        var processor = CreateProcessor(failingPipeline.Object);
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("boom");
        (await File.ReadAllTextAsync(existingLib)).ShouldBe("keep-me");
        File.Exists(Path.Combine(outputDir, "App.exe")).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_CommitFailure_RestoresPreExistingOutputFiles()
    {
        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileLib();
        var net8 = Path.Combine(fixture.Root, "net8.0");
        var net9 = Path.Combine(fixture.Root, "net9.0");
        Directory.CreateDirectory(net8);
        Directory.CreateDirectory(net9);
        var lib8 = Path.Combine(net8, "Lib.dll");
        var lib9 = Path.Combine(net9, "Lib.dll");
        File.Copy(libPath, lib8);
        File.Copy(libPath, lib9);

        var outputDir = Path.Combine(fixture.Root, "commit-fail");
        var net8Out = Path.Combine(outputDir, "net8.0");
        Directory.CreateDirectory(net8Out);
        var existing = Path.Combine(net8Out, "Lib.dll");
        await File.WriteAllTextAsync(existing, "original-lib");
        await File.WriteAllTextAsync(Path.Combine(outputDir, "net9.0"), "not-a-directory");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = lib8, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = lib9, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: true));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        (await File.ReadAllTextAsync(existing)).ShouldBe("original-lib");
    }

    [Fact]
    public async Task ExecuteAsync_UnreferencedExtraWithExe_KeepsExtraPublicType()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var extraPath = fixture.CompileExtra();
        var outputDir = Path.Combine(fixture.Root, "extra-out");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = false } },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = extraPath, Hints = new ProjectSettingsHints { PreservePublicApi = false } }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.LoadFailures.ShouldBeEmpty();

        using (var libModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(Path.Combine(outputDir, "Lib.dll"))))
            libModule.GetTypes().ShouldNotContain(t => t.Name == "Greeter");

        using var extraModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(Path.Combine(outputDir, "Extra.dll")));
        extraModule.GetTypes().ShouldContain(t => t.Name == "Unused");
    }

    [Fact]
    public async Task ExecuteAsync_SymbolRenamingDisabled_KeepsGreeter()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "rename-off");
        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        settings.SymbolRenaming.Enabled = false;

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = true } },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        using var libModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(Path.Combine(outputDir, "Lib.dll")));
        libModule.GetTypes().ShouldContain(t => t.Name == "Greeter");
    }

    [Fact]
    public async Task ExecuteAsync_GatingWarnings_ArePerModule_AndCopiedToModuleResults()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "gating-warn");
        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        settings.Protection.ProxyExternalCalls = true;
        settings.Protection.ReferenceProxy = false;

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ModuleResults.Count.ShouldBe(2);
        foreach (var module in result.ModuleResults)
        {
            module.Warnings.Count(w => w.Contains("proxyExternalCalls", StringComparison.Ordinal)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task ExecuteAsync_PreserveXaml_ViewModelBesidePlainAssembly_KeepsBindingNamesAndDoesNotWarn()
    {
        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileSource(ViewModelLibSource, "ClassLib", OutputKind.DynamicallyLinkedLibrary);
        var appPath = fixture.CompileSource(ShellHostSource, "ShellHost", OutputKind.ConsoleApplication, libPath);
        var outputDir = Path.Combine(fixture.Root, "xaml-names");
        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        settings.SymbolRenaming.PreserveXaml = true;

        var result = await CreateProcessor().ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ModuleResults.ShouldAllBe(module =>
            !module.Warnings.Any(w => w.Contains("preserveXaml", StringComparison.Ordinal)));

        using var lib = ModuleDefMD.Load(File.ReadAllBytes(Path.Combine(outputDir, "ClassLib.dll")));
        lib.GetTypes().ShouldNotContain(t => t.Name == "MainViewModel");
        lib.GetTypes().ShouldNotContain(t => t.Name == "DashboardModel");
        var bindable = lib.GetTypes().Single(t => t.Properties.Any(p => p.Name == "RestartCommand"));
        foreach (var name in new[]
                 {
                     "RestartCommand", "OpenLogFolderCommand", "QuitCommand",
                     "WebViewFailed", "FailureAdvice", "LogsNote", "WebView"
                 })
        {
            bindable.Properties.ShouldContain(p => p.Name == name);
        }

        bindable.Fields.ShouldNotContain(f => f.Name == "_scratch");
        lib.GetTypes().SelectMany(t => t.Properties).ShouldNotContain(p => p.Name == "Title");

        using var app = ModuleDefMD.Load(File.ReadAllBytes(Path.Combine(outputDir, "ShellHost.exe")));
        app.GetTypes().ShouldNotContain(t => t.Name == "PlainWindow");
        app.GetTypes().SelectMany(t => t.Properties).ShouldNotContain(p => p.Name == "Caption");
    }

    [Fact]
    public async Task ExecuteAsync_PreserveXaml_NoBindableType_WarnsOnceForTheClosedSet()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "xaml-none");
        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        settings.SymbolRenaming.PreserveXaml = true;

        var result = await CreateProcessor().ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ModuleResults.Count.ShouldBe(2);
        SymbolRenamingObfuscator.ClosedSetNoXamlBindableTypes.ShouldBe(
            "preserveXaml is enabled but no ViewModel/View/DependencyObject types were detected in this closed set. " +
            "Public properties on XAML types may have been renamed. Name view-models *ViewModel / *View, " +
            "or ensure WPF/WinUI assemblies are resolvable.");
        result.ModuleResults[0].Warnings.ShouldContain(SymbolRenamingObfuscator.ClosedSetNoXamlBindableTypes);
        result.ModuleResults[0].Warnings.ShouldNotContain(SymbolRenamingObfuscator.NoXamlBindableTypes);
        result.ModuleResults[1].Warnings.ShouldNotContain(w => w.Contains("preserveXaml", StringComparison.Ordinal));
        result.ModuleResults.Sum(module => module.Warnings.Count(w => w == SymbolRenamingObfuscator.ClosedSetNoXamlBindableTypes))
            .ShouldBe(1);
    }

    [Fact]
    public async Task ExecuteAsync_MauiAppXamlTypes_PreservesReferencedLibraryTypeInClosedSet()
    {
        const string mauiLibSource = """
            namespace MauiLib.Controls
            {
                public sealed class FancyCard
                {
                    public string BadgeText() => "card";
                }
            }
            namespace MauiLib.Internal
            {
                public sealed class SecretHelper
                {
                    public string Hidden() => "secret";
                }
            }
            """;
        const string mauiAppSource = """
            using MauiLib.Controls;
            namespace MauiApp
            {
                public sealed class MainPage
                {
                    public string Render() => new FancyCard().BadgeText();
                }
            }
            namespace MauiApp.Internal
            {
                public sealed class InternalLogic
                {
                    public string Compute() => "internal";
                }
            }
            public static class Program
            {
                public static void Main() { }
                public static string Run() => new MauiApp.MainPage().Render() + ":" + new MauiApp.Internal.InternalLogic().Compute();
            }
            """;

        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileSource(mauiLibSource, "MauiLib", OutputKind.DynamicallyLinkedLibrary);
        var appPath = fixture.CompileSource(mauiAppSource, "MauiApp", OutputKind.ConsoleApplication, libPath);
        var outputDir = Path.Combine(fixture.Root, "maui-xaml-types");

        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreserveXaml = false;

        var result = await CreateProcessor().ExecuteAsync(
            [
                new ClosedSetInput
                {
                    AssemblyPath = libPath,
                    Hints = new ProjectSettingsHints { PreserveXaml = false, XamlTypes = [] }
                },
                new ClosedSetInput
                {
                    AssemblyPath = appPath,
                    Hints = new ProjectSettingsHints
                    {
                        PreserveXaml = true,
                        XamlTypes = ["MauiApp.MainPage", "MauiLib.Controls.FancyCard"]
                    }
                }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);

        var outLib = Path.Combine(outputDir, "MauiLib.dll");
        var outApp = Path.Combine(outputDir, "MauiApp.exe");

        using var lib = ModuleDefMD.Load(await File.ReadAllBytesAsync(outLib));
        var fancyCard = lib.GetTypes().SingleOrDefault(t => t.Name == "FancyCard");
        fancyCard.ShouldNotBeNull();
        fancyCard.Namespace.String.ShouldBe("MauiLib.Controls");
        fancyCard.Methods.ShouldContain(m => m.Name == "BadgeText");
        lib.GetTypes().ShouldNotContain(t => t.Name == "SecretHelper");
        lib.GetTypes().ShouldNotContain(t => t.Namespace == "MauiLib.Internal");

        using var app = ModuleDefMD.Load(await File.ReadAllBytesAsync(outApp));
        var mainPage = app.GetTypes().SingleOrDefault(t => t.Name == "MainPage");
        mainPage.ShouldNotBeNull();
        mainPage.Namespace.String.ShouldBe("MauiApp");
        app.GetTypes().ShouldNotContain(t => t.Name == "InternalLogic");
        app.GetTypes().ShouldNotContain(t => t.Namespace == "MauiApp.Internal");

        InvokeProgramRun(outApp, outLib).ShouldBe("card:internal");
    }

    /// <summary>
    /// The names a XAML binding reads off the data context. The type itself may be renamed;
    /// <c>preserveXaml</c> keeps the public instance properties.
    /// </summary>
    private const string ViewModelLibSource = """
        namespace Lib.Api;
        public sealed class MainViewModel
        {
            public string RestartCommand { get; set; } = "";
            public string OpenLogFolderCommand { get; set; } = "";
            public string QuitCommand { get; set; } = "";
            public bool WebViewFailed { get; set; }
            public string FailureAdvice { get; set; } = "advice";
            public string LogsNote { get; set; } = "logs";
            public string WebView { get; set; } = "";
            private int _scratch;
            public int Scratch => _scratch;
        }
        public sealed class DashboardModel
        {
            public string Title { get; set; } = "t";
        }
        """;

    private const string ShellHostSource = """
        using Lib.Api;
        public static class Program
        {
            public static void Main() { }
            public static string Run() => new MainViewModel().FailureAdvice;
        }
        public sealed class PlainWindow
        {
            public string Caption { get; set; } = "x";
        }
        """;

    [Fact]
    public async Task ExecuteAsync_DuplicateRelativeOutputs_FailsWithoutWriting()
    {
        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileLib();
        var first = Path.Combine(fixture.Root, "projA", "bin", "Release", "net8.0");
        var second = Path.Combine(fixture.Root, "projB", "bin", "Release", "net8.0");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var libA = Path.Combine(first, "Lib.dll");
        var libB = Path.Combine(second, "Lib.dll");
        File.Copy(libPath, libA);
        File.Copy(libPath, libB);
        var outputDir = Path.Combine(fixture.Root, "collision-out");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libA, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = libB, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: true));

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("Output path collision");
        Directory.Exists(outputDir).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_AllInputsFailToLoad_FailsWithNoOutput()
    {
        using var fixture = new ClosedSetEmit();
        var badA = Path.Combine(fixture.Root, "A.dll");
        var badB = Path.Combine(fixture.Root, "B.dll");
        await File.WriteAllTextAsync(badA, "not an assembly");
        await File.WriteAllTextAsync(badB, "also not");
        var outputDir = Path.Combine(fixture.Root, "all-fail");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = badA, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = badB, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("No assemblies could be loaded.");
        result.LoadFailures.Count.ShouldBe(2);
        Directory.Exists(outputDir).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_ForcePreservePublic_KeepsReferencedLibPublicNames()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "force-preserve");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = false } },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false),
            forcePreservePublic: true);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        using var libModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(Path.Combine(outputDir, "Lib.dll")));
        libModule.GetTypes().ShouldContain(t => t.Name == "Greeter");
        InvokeProgramRun(Path.Combine(outputDir, "App.exe"), Path.Combine(outputDir, "Lib.dll")).ShouldBe("hi");
    }

    [Fact]
    public async Task ExecuteAsync_BaseSettingsPreservePublicApiTrue_WithoutForcePreservePublic_KeepsReferencedLibPublicNames()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "base-preserve");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = false } },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: true),
            forcePreservePublic: false);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        using var libModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(Path.Combine(outputDir, "Lib.dll")));
        libModule.GetTypes().ShouldContain(t => t.Name == "Greeter");
        InvokeProgramRun(Path.Combine(outputDir, "App.exe"), Path.Combine(outputDir, "Lib.dll")).ShouldBe("hi");
    }

    [Fact]
    public async Task ExecuteAsync_CorruptExe_FailsTheRun_AndWritesNothing()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        await File.WriteAllTextAsync(appPath, "not an exe");
        var outputDir = Path.Combine(fixture.Root, "exe-load-fail");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints { PreservePublicApi = false } },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("failed to load");
        result.LoadFailures.ShouldContain(f => f.Path == appPath);
        result.ModuleResults.ShouldBeEmpty();
        File.Exists(Path.Combine(outputDir, "Lib.dll")).ShouldBeFalse();
        File.Exists(Path.Combine(outputDir, "App.exe")).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_MultiTfmAppAndLib_BothPairsStillRun()
    {
        using var fixture = new ClosedSetEmit();
        var net8 = Path.Combine(fixture.Root, "bin", "Release", "net8.0");
        var windows = Path.Combine(fixture.Root, "bin", "Release", "net8.0-windows");
        var (lib8, app8) = fixture.CompileClosedSetTo(net8);
        var (libWin, appWin) = fixture.CompileClosedSetTo(windows);
        var outputDir = Path.Combine(fixture.Root, "multi-tfm-out");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = lib8, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = app8, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = libWin, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appWin, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var outLib8 = Path.Combine(outputDir, "net8.0", "Lib.dll");
        var outApp8 = Path.Combine(outputDir, "net8.0", "App.exe");
        var outLibWin = Path.Combine(outputDir, "net8.0-windows", "Lib.dll");
        var outAppWin = Path.Combine(outputDir, "net8.0-windows", "App.exe");
        File.Exists(outLib8).ShouldBeTrue();
        File.Exists(outApp8).ShouldBeTrue();
        File.Exists(outLibWin).ShouldBeTrue();
        File.Exists(outAppWin).ShouldBeTrue();
        InvokeProgramRun(outApp8, outLib8).ShouldBe("hi");
        InvokeProgramRun(outAppWin, outLibWin).ShouldBe("hi");
    }

    [Fact]
    public async Task ExecuteAsync_AppAndLib_RealPipeline_RenamesLibOnce_AndProgramRunStillReturnsHi()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "real-pipeline");

        var processor = CreateRealProcessor();
        var settings = ClosedSetRenameSettings(preservePublicApi: false);
        settings.StringEncryption.Enabled = true;

        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var outLib = Path.Combine(outputDir, "Lib.dll");
        var outApp = Path.Combine(outputDir, "App.exe");
        using (var libModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(outLib)))
            libModule.GetTypes().ShouldNotContain(t => t.Name == "Greeter");

        InvokeProgramRun(outApp, outLib).ShouldBe("hi");
    }

    [Fact]
    public async Task ExecuteAsync_ReferencedExtra_IsRenamed()
    {
        using var fixture = new ClosedSetEmit();
        var extraPath = fixture.CompileExtra();
        var appSource = """
            using Extra.Api;
            public static class Program
            {
                public static void Main() { }
                public static string Run() => Unused.Ping();
            }
            """;
        var appPath = fixture.CompileSource(appSource, "App", OutputKind.ConsoleApplication, extraPath);
        var outputDir = Path.Combine(fixture.Root, "referenced-extra");

        var processor = CreateProcessor();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = extraPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            ClosedSetRenameSettings(preservePublicApi: false));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        using var extraModule = ModuleDefMD.Load(await File.ReadAllBytesAsync(Path.Combine(outputDir, "Extra.dll")));
        extraModule.GetTypes().ShouldNotContain(t => t.Name == "Unused");
        InvokeProgramRun(Path.Combine(outputDir, "App.exe"), Path.Combine(outputDir, "Extra.dll")).ShouldBe("pong");
    }

    [Fact]
    public async Task ExecuteAsync_PackingEnabled_PacksEntryPointAndLeavesLibraryManaged()
    {
        using var fixture = new ClosedSetEmit();
        var (libPath, appPath) = fixture.CompileClosedSet();
        var outputDir = Path.Combine(fixture.Root, "packed-out");
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            SymbolRenaming = { Enabled = false, PreservePublicApi = true },
            Packing = { Enabled = true }
        };

        var result = await CreateRealProcessor().ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var outApp = Path.Combine(outputDir, "App.exe");
        var outLib = Path.Combine(outputDir, "Lib.dll");
        File.Exists(NativePacker.RuntimeConfigPathFor(outApp)).ShouldBeTrue();
        File.Exists(ManagedLauncherPacker.LauncherPathFor(outApp)).ShouldBeFalse();
        using (var pe = new PEReader(new MemoryStream(File.ReadAllBytes(outApp))))
            pe.PEHeaders.CorHeader.ShouldBeNull();
        using var lib = ModuleDefMD.Load(outLib);
        lib.Types.ShouldContain(t => t.Name == "Greeter");
        result.ModuleResults.ShouldContain(r => r.PackedLauncherPath == outApp);
        result.ModuleResults.ShouldContain(r =>
            r.OutputPath == outLib && r.Warnings.Any(w => w.Contains("Packing skipped")));
    }

    [Fact]
    public async Task ExecuteAsync_PhasedPipeline_RenamesInjectedRuntimeHelpers_PreservesPinnedAttributes_AndRecordsOriginalSkippedNames()
    {
        const string siblingSource = """
            namespace Sibling.Api;
            public static class SiblingHelper
            {
                public static int Offset() => 7;
            }
            """;
        const string libSource = """
            using System;
            namespace Lib.Api;
            public class Greeter
            {
                public static string Hello() => "secret-lib-greeting";
                public static int Compute(int x)
                {
                    var total = 0;
                    for (var i = 0; i < x; i++)
                        total += i + 10000;
                    return total;
                }
                public static int UnicornTryCatchLib(int x)
                {
                    if (x < 0) throw new InvalidOperationException("lib-boom");
                    Span<int> buf = stackalloc int[1];
                    buf[0] = x;
                    return buf[0] + 1;
                }
                public static int UnicornGenericLib<T>(System.Collections.Generic.List<T> items) => items.Count;
            }
            """;
        const string appSource = """
            using System;
            using Lib.Api;
            using Sibling.Api;
            internal static class AppHelper
            {
                internal static string Format(string msg) => msg + "!";
            }
            public static class Program
            {
                public static void Main() { }
                public static string Run() =>
                    AppHelper.Format(Greeter.Hello()) + ":" + Greeter.Compute(3) + ":" + SiblingHelper.Offset();
                public static int UnicornTryCatchApp(int x)
                {
                    if (x < 0) throw new InvalidOperationException("app-boom");
                    Span<int> buf = stackalloc int[1];
                    buf[0] = x + 42;
                    return buf[0];
                }
                public static int UnicornGenericApp<T>(System.Collections.Generic.List<T> items) => items.Count;
            }
            """;

        using var fixture = new ClosedSetEmit();
        var siblingPath = fixture.CompileSource(siblingSource, "SiblingDep", OutputKind.DynamicallyLinkedLibrary);
        var libPath = fixture.CompileSource(
            libSource,
            "Lib",
            OutputKind.DynamicallyLinkedLibrary,
            embeddedResource: ("LibData.txt", "resource-payload-bytes"u8.ToArray()));
        var appPath = fixture.CompileSource(
            appSource,
            "App",
            OutputKind.ConsoleApplication,
            referencePaths: [libPath, siblingPath],
            embeddedResource: ("AppData.txt", "app-resource-payload"u8.ToArray()));
        var outputDir = Path.Combine(fixture.Root, "phased-closed-out");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            DependencyEmbedding =
            {
                Enabled = true,
                ExcludePatterns = ["Lib.dll"]
            },
            StringEncryption = { Enabled = true, MinStringLength = 4 },
            ConstantEncryption = { Enabled = true },
            ResourceEncryption = { Enabled = true },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 },
            Virtualization = { Enabled = true, MaxMethods = 16 },
            Watermark = { Enabled = true, Id = "closed-set-wm-42" },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                RenameTypes = true,
                RenameMethods = true,
                RenameFields = true,
                RenameProperties = true,
                RenameEvents = true,
                RenameNamespaces = true,
                RenameParameters = true
            },
            Protection =
            {
                AntiDebug = true,
                AntiDump = true,
                AntiTamper = { Enabled = true, CheckEntryPoint = true, CheckModuleInitializer = true },
                AntiDecompiler = { Enabled = true, AddDecoyAttributes = true, InjectJunkTypes = false },
                MethodEncryption = true,
                ReferenceProxy = true
            }
        };

        var result = await CreateRealProcessor().ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ModuleResults.Count.ShouldBe(2);

        var outLib = Path.Combine(outputDir, "Lib.dll");
        var outApp = Path.Combine(outputDir, "App.exe");

        // 1. All non-pinned runtime helper types & Obfy.Runtime namespace are renamed; pinned attributes stay intact.
        string[] nonPinnedHelperNames =
        [
            "<StringDecryptor>",
            "<ConstantDecryptor>",
            "<ResourceDecryptor>",
            "<AntiTamper>",
            "<AntiDebug>",
            "<AntiDump>",
            "<MethodCrypt>",
            "<DependencyResolver>",
            "<Embed>",
            "<RefProxy>",
            "Vm"
        ];
        string[] pinnedAttributeNames =
        [
            ObfuscatorHelpers.PinnedAttributeNames.Watermark,
            ObfuscatorHelpers.PinnedAttributeNames.ConfusedBy,
            ObfuscatorHelpers.PinnedAttributeNames.Dotfuscator
        ];

        using (var libMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outLib)))
        {
            var typeNames = libMod.GetTypes().Select(t => t.Name.String).ToList();
            foreach (var helper in nonPinnedHelperNames)
                typeNames.ShouldNotContain(helper, $"Lib.dll left {helper} unrenamed");
            libMod.GetTypes()
                .Where(t => t.Namespace.String == "Obfy.Runtime")
                .Select(t => t.Name.String)
                .ShouldBe([ObfuscatorHelpers.PinnedAttributeNames.Watermark]);
            foreach (var pinned in pinnedAttributeNames)
                typeNames.ShouldContain(pinned, $"Lib.dll lost pinned attribute {pinned}");
        }

        using (var appMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outApp)))
        {
            var typeNames = appMod.GetTypes().Select(t => t.Name.String).ToList();
            foreach (var helper in nonPinnedHelperNames)
                typeNames.ShouldNotContain(helper, $"App.exe left {helper} unrenamed");
            appMod.GetTypes()
                .Where(t => t.Namespace.String == "Obfy.Runtime")
                .Select(t => t.Name.String)
                .ShouldBe([ObfuscatorHelpers.PinnedAttributeNames.Watermark]);
            foreach (var pinned in pinnedAttributeNames)
                typeNames.ShouldContain(pinned, $"App.exe lost pinned attribute {pinned}");
        }

        // 2. SkippedItems from pre-rename passes record original (pre-rename) symbol names.
        var libResult = result.ModuleResults[0];
        var appResult = result.ModuleResults[1];
        libResult.SkippedItems.ShouldContain(s => s.ItemName.Contains("UnicornTryCatchLib", StringComparison.Ordinal));
        libResult.SkippedItems.ShouldContain(s => s.ItemName.Contains("UnicornGenericLib", StringComparison.Ordinal));
        appResult.SkippedItems.ShouldContain(s => s.ItemName.Contains("UnicornTryCatchApp", StringComparison.Ordinal));
        appResult.SkippedItems.ShouldContain(s => s.ItemName.Contains("UnicornGenericApp", StringComparison.Ordinal));

        // 3. Every module 0..N-1 receives its own renaming statistics, SymbolRenaming ProcessingTime, and SymbolMap.
        for (var i = 0; i < result.ModuleResults.Count; i++)
        {
            var moduleResult = result.ModuleResults[i];
            moduleResult.Statistics.TypesRenamed.ShouldBeGreaterThan(0, $"Module {i} TypesRenamed");
            moduleResult.Statistics.MethodsRenamed.ShouldBeGreaterThan(0, $"Module {i} MethodsRenamed");
            moduleResult.ProcessingTimes.ShouldContain(
                p => p.ObfuscatorName == "SymbolRenaming" && p.TransformationsApplied > 0,
                $"Module {i} missing SymbolRenaming processing time");
            moduleResult.SymbolMap.ShouldNotBeEmpty($"Module {i} SymbolMap");
        }

        libResult.SymbolMap.Keys.ShouldContain("Type:Lib.Api.Greeter");
        libResult.SymbolMap.Keys.ShouldNotContain("Type:AppHelper");
        appResult.SymbolMap.Keys.ShouldContain("Type:AppHelper");
        appResult.SymbolMap.Keys.ShouldContain("Method:Program.Run(System.String ())");
        appResult.SymbolMap.Keys.ShouldNotContain("Type:Lib.Api.Greeter");

        // 4. Combined ClosedSetResult.SymbolMap preserves unique keys and disambiguates colliding keys with different targets.
        result.SymbolMap.Keys.ShouldContain("Type:Lib.Api.Greeter");
        result.SymbolMap.Keys.ShouldContain("Type:AppHelper");
        result.SymbolMap.Keys.ShouldContain("Type:[Lib.dll] Obfy.Runtime.<StringDecryptor>");
        result.SymbolMap.Keys.ShouldContain("Type:[App.exe] Obfy.Runtime.<StringDecryptor>");
        result.SymbolMap["Type:[Lib.dll] Obfy.Runtime.<StringDecryptor>"]
            .ShouldNotBe(result.SymbolMap["Type:[App.exe] Obfy.Runtime.<StringDecryptor>"]);
    }

    [Fact]
    public async Task ExecuteAsync_PhasedPipeline_WithRenamedRuntimeHelpers_StillExecutesCleanly()
    {
        const string libSource = """
            namespace Lib.Api;
            public class Greeter
            {
                public static string Hello() => "secret-hi";
                public static int AddOffset(int x)
                {
                    var sum = 10000;
                    for (var i = 0; i < 3; i++)
                        sum += x + i;
                    return sum;
                }
            }
            """;
        const string appSource = """
            using Lib.Api;
            public static class Program
            {
                public static void Main() { }
                public static string Run() => Greeter.Hello() + ":" + Greeter.AddOffset(5);
            }
            """;

        using var fixture = new ClosedSetEmit();
        var libPath = fixture.CompileSource(libSource, "Lib", OutputKind.DynamicallyLinkedLibrary);
        var appPath = fixture.CompileSource(appSource, "App", OutputKind.ConsoleApplication, libPath);
        var outputDir = Path.Combine(fixture.Root, "phased-exec-out");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 4 },
            ConstantEncryption = { Enabled = true },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Combined, Intensity = 100 },
            Virtualization = { Enabled = true, MaxMethods = 16 },
            Watermark = { Enabled = true, Id = "exec-wm" },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                RenameTypes = true,
                RenameMethods = true,
                RenameFields = true,
                RenameProperties = true,
                RenameEvents = true,
                RenameNamespaces = true,
                RenameParameters = true
            },
            Protection =
            {
                AntiTamper = { Enabled = true, CheckEntryPoint = true, CheckModuleInitializer = true },
                AntiDecompiler = { Enabled = true, AddDecoyAttributes = true, InjectJunkTypes = false },
                ReferenceProxy = true
            },
            Metadata = { RemoveDebugInfo = true, RemoveAttributes = true, StripDocumentation = true }
        };

        var result = await CreateRealProcessor().ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var outLib = Path.Combine(outputDir, "Lib.dll");
        var outApp = Path.Combine(outputDir, "App.exe");

        using (var appMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outApp)))
        {
            appMod.GetTypes().ShouldNotContain(t => t.Name == "<StringDecryptor>");
            appMod.GetTypes().ShouldNotContain(t => t.Name == "<AntiTamper>");
            appMod.GetTypes().ShouldNotContain(t => t.Name == "Vm");
            appMod.GetTypes().ShouldContain(t => t.Name == ObfuscatorHelpers.PinnedAttributeNames.Watermark);
        }

        // Verify post-rename phase (MetadataRemoval) also ran across both modules.
        result.ModuleResults.ShouldAllBe(m =>
            m.ProcessingTimes.Any(p => p.ObfuscatorName == "SymbolRenaming") &&
            m.ProcessingTimes.Any(p => p.ObfuscatorName == "MetadataRemoval"));

        InvokeProgramRun(outApp, outLib).ShouldBe("secret-hi:10018");
    }

    private static ClosedSetProcessor CreateProcessor(IObfuscationPipeline? pipeline = null)
    {
        if (pipeline is null)
        {
            var pipelineMock = new Mock<IObfuscationPipeline>();
            pipelineMock.Setup(p => p.ExecutePhaseRangeAsync(
                    It.IsAny<PipelineContext>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ObfuscationResult.Successful(new ObfuscationStatistics()));
            pipeline = pipelineMock.Object;
        }

        return new ClosedSetProcessor(
            new Mock<ILogger<ClosedSetProcessor>>().Object,
            pipeline,
            new AssemblyProcessor(new Mock<ILogger<AssemblyProcessor>>().Object),
            CreateRenamer());
    }

    private static ClosedSetProcessor CreateRealProcessor()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        var container = builder.Build();
        return (ClosedSetProcessor)container.Resolve<IClosedSetProcessor>();
    }

    private static SymbolRenamingObfuscator CreateRenamer() =>
        new(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);

    private static ObfySettings ClosedSetRenameSettings(bool preservePublicApi) => new()
    {
        // Explicit flags, like the CLI and UI hand over: the closed-set run applies a non-Custom level.
        Level = ObfuscationLevel.Custom,
        SymbolRenaming =
        {
            Enabled = true,
            PreservePublicApi = preservePublicApi,
            Mode = NamingMode.Sequential,
            RenameTypes = true,
            RenameMethods = true
        }
    };

    private static string InvokeProgramRun(string appPath, string libPath)
    {
        var alc = new AssemblyLoadContext($"closed-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            alc.LoadFromAssemblyPath(libPath);
            var asm = alc.LoadFromAssemblyPath(appPath);
            var program = asm.GetType("Program")
                ?? asm.GetTypes().Single(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Any(IsRunLike));
            var run = program.GetMethod("Run", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?? program.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Single(IsRunLike);
            return (string)run.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static bool IsRunLike(MethodInfo method) =>
        method.IsStatic
        && method.ReturnType == typeof(string)
        && method.GetParameters().Length == 0
        && method.Name != "Main";

    private sealed class ClosedSetEmit : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"obfy-closed-{Guid.NewGuid():N}");
        private ModuleDefMD? _lib;
        private ModuleDefMD? _app;

        public string Root => _root;

        public ClosedSetEmit() => Directory.CreateDirectory(_root);

        public (string LibPath, string AppPath) CompileClosedSet()
        {
            var libPath = Compile(LibSource, "Lib", OutputKind.DynamicallyLinkedLibrary);
            var appPath = Compile(AppSource, "App", OutputKind.ConsoleApplication, libPath);
            return (libPath, appPath);
        }

        public (string LibPath, string AppPath) CompileClosedSetTo(string directory)
        {
            Directory.CreateDirectory(directory);
            var libPath = Compile(LibSource, "Lib", OutputKind.DynamicallyLinkedLibrary, destPath: Path.Combine(directory, "Lib.dll"));
            var appPath = Compile(AppSource, "App", OutputKind.ConsoleApplication, libPath, Path.Combine(directory, "App.exe"));
            return (libPath, appPath);
        }

        public string CompileLib() => Compile(LibSource, "Lib", OutputKind.DynamicallyLinkedLibrary);

        public string CompileExtra() => Compile(ExtraSource, "Extra", OutputKind.DynamicallyLinkedLibrary);

        public string CompileSource(
            string source,
            string assemblyName,
            OutputKind kind,
            string? referencePath = null,
            (string Name, byte[] Content)? embeddedResource = null)
            => Compile(source, assemblyName, kind, referencePath is null ? null : [referencePath], destPath: null, embeddedResource);

        public string CompileSource(
            string source,
            string assemblyName,
            OutputKind kind,
            IReadOnlyList<string> referencePaths,
            (string Name, byte[] Content)? embeddedResource = null)
            => Compile(source, assemblyName, kind, referencePaths, destPath: null, embeddedResource);

        public (ModuleDefMD Lib, ModuleDefMD App) LoadClosedSet()
            => LoadPair(CompileClosedSet());

        public (ModuleDefMD Lib, ModuleDefMD App) LoadGenericClosedSet()
        {
            var libPath = Compile(GenericLibSource, "Lib", OutputKind.DynamicallyLinkedLibrary);
            var appPath = Compile(GenericAppSource, "App", OutputKind.ConsoleApplication, libPath);
            return LoadPair((libPath, appPath));
        }

        public (ModuleDefMD Lib, ModuleDefMD App) LoadGenericMethodClosedSet()
        {
            var libPath = Compile(GenericMethodLibSource, "Lib", OutputKind.DynamicallyLinkedLibrary);
            var appPath = Compile(GenericMethodAppSource, "App", OutputKind.ConsoleApplication, libPath);
            return LoadPair((libPath, appPath));
        }

        public (ModuleDefMD Lib, ModuleDefMD App) LoadGenericFieldClosedSet()
        {
            var libPath = Compile(GenericFieldLibSource, "Lib", OutputKind.DynamicallyLinkedLibrary);
            var appPath = Compile(GenericFieldAppSource, "App", OutputKind.ConsoleApplication, libPath);
            return LoadPair((libPath, appPath));
        }

        private (ModuleDefMD Lib, ModuleDefMD App) LoadPair((string LibPath, string AppPath) paths)
        {
            var ctx = ModuleDef.CreateModuleContext();
            _lib = ModuleDefMD.Load(File.ReadAllBytes(paths.LibPath), ctx);
            _app = ModuleDefMD.Load(File.ReadAllBytes(paths.AppPath), ctx);
            var resolver = (AssemblyResolver)ctx.AssemblyResolver;
            resolver.AddToCache(_lib);
            resolver.AddToCache(_app);
            return (_lib, _app);
        }

        public (string LibPath, string AppPath) Write(ModuleDef libModule, ModuleDef appModule)
        {
            var outDir = Path.Combine(_root, "out");
            Directory.CreateDirectory(outDir);
            var libPath = Path.Combine(outDir, "Lib.dll");
            var appPath = Path.Combine(outDir, "App.exe");
            libModule.Write(libPath);
            appModule.Write(appPath);
            return (libPath, appPath);
        }

        private string Compile(
            string source,
            string assemblyName,
            OutputKind kind,
            string? referencePath = null,
            string? destPath = null)
            => Compile(source, assemblyName, kind, referencePath is null ? null : [referencePath], destPath, embeddedResource: null);

        private string Compile(
            string source,
            string assemblyName,
            OutputKind kind,
            IReadOnlyList<string>? referencePaths,
            string? destPath,
            (string Name, byte[] Content)? embeddedResource)
        {
            var tree = CSharpSyntaxTree.ParseText(source);
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
            if (referencePaths != null)
            {
                foreach (var referencePath in referencePaths)
                    references = references.Append(MetadataReference.CreateFromFile(referencePath));
            }

            var compilation = CSharpCompilation.Create(
                assemblyName,
                [tree],
                references,
                new CSharpCompilationOptions(kind));

            var extension = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
            var path = destPath ?? Path.Combine(_root, assemblyName + extension);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var resources = embeddedResource is { } res
                ? new[] { new ResourceDescription(res.Name, () => new MemoryStream(res.Content), isPublic: true) }
                : null;
            var emit = compilation.Emit(path, manifestResources: resources);
            emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
            return path;
        }

        public void Dispose()
        {
            _lib?.Dispose();
            _app?.Dispose();
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
