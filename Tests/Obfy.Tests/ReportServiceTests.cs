using Autofac;
using Microsoft.Extensions.Logging;
using Moq;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Tests for report generation services.
/// </summary>
public class ReportServiceTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly ReportService _reportService;
    private readonly HtmlReportGenerator _htmlGenerator;
    private readonly JsonReportGenerator _jsonGenerator;

    public ReportServiceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"ObfyReportTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);

        var reportLogger = new Mock<ILogger<ReportService>>();
        var htmlLogger = new Mock<ILogger<HtmlReportGenerator>>();
        var jsonLogger = new Mock<ILogger<JsonReportGenerator>>();

        _htmlGenerator = new HtmlReportGenerator(htmlLogger.Object);
        _jsonGenerator = new JsonReportGenerator(jsonLogger.Object);
        _reportService = new ReportService(reportLogger.Object, _htmlGenerator, _jsonGenerator);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    #region BuildReport Tests

    [Fact]
    public void BuildReport_CreatesValidReport()
    {
        // Arrange
        var result = CreateSuccessfulResult();
        var settings = new ObfySettings { Level = ObfuscationLevel.Standard };

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.ShouldNotBeNull();
        report.Metadata.ShouldNotBeNull();
        report.FileInfo.ShouldNotBeNull();
        report.Statistics.ShouldNotBeNull();
        report.SymbolSummary.ShouldNotBeNull();
        report.SettingsUsed.ShouldNotBeNull();
        report.Warnings.ShouldNotBeNull();
        report.ProcessingTimes.ShouldNotBeNull();
    }

    [Fact]
    public async Task BuildCombinedReport_IncludesEveryInputAndSumsStatistics()
    {
        var first = ObfuscationResult.Successful(
            new ObfuscationStatistics { StringsEncrypted = 2 },
            inputPath: "A.dll",
            outputPath: "out/A.dll",
            elapsedTime: TimeSpan.FromSeconds(1));
        var second = ObfuscationResult.Successful(
            new ObfuscationStatistics { StringsEncrypted = 5 },
            inputPath: "B.dll",
            outputPath: "out/B.dll",
            elapsedTime: TimeSpan.FromSeconds(2));

        var report = _reportService.BuildCombinedReport([first, second], new ObfySettings());

        report.Files.Count.ShouldBe(2);
        report.Files.Select(file => file.InputPath).ShouldBe(["A.dll", "B.dll"]);
        report.Statistics.StringsEncrypted.ShouldBe(7);
        report.Metadata.TotalElapsedTime.ShouldBe(TimeSpan.FromSeconds(3));

        var htmlPath = Path.Combine(_tempDirectory, "combined.html");
        await _reportService.GenerateReportAsync(report, htmlPath, ReportFormat.Html);
        var html = await File.ReadAllTextAsync(htmlPath);
        html.ShouldContain("A.dll");
        html.ShouldContain("B.dll");
        html.ShouldContain("2 files");
    }

    [Fact]
    public void BuildReport_IncludesCorrectMetadata()
    {
        // Arrange
        var result = CreateSuccessfulResult();
        var settings = new ObfySettings { Level = ObfuscationLevel.Aggressive };

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.Metadata.Level.ShouldBe(ObfuscationLevel.Aggressive);
        report.Metadata.GeneratedAt.ShouldBeInRange(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        report.Metadata.ObfyVersion.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public void BuildReport_IncludesStatistics()
    {
        // Arrange
        var result = CreateSuccessfulResult();
        result = ObfuscationResult.Successful(
            new ObfuscationStatistics
            {
                StringsEncrypted = 10,
                TypesRenamed = 5,
                MethodsRenamed = 20,
                FieldsRenamed = 8
            });
        var settings = new ObfySettings();

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.Statistics.StringsEncrypted.ShouldBe(10);
        report.Statistics.TypesRenamed.ShouldBe(5);
        report.Statistics.MethodsRenamed.ShouldBe(20);
        report.Statistics.FieldsRenamed.ShouldBe(8);
    }

    [Fact]
    public void BuildReport_IncludesWarningsForUnusedSettings()
    {
        // Arrange
        var result = CreateSuccessfulResult();
        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true },
            ControlFlow = { Enabled = true }
        };
        // Statistics show zero for both

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.Warnings.ShouldNotBeEmpty();
        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting &&
                                          w.RelatedItem == "StringEncryption");
        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting &&
                                          w.RelatedItem == "ControlFlow");
    }

    [Fact]
    public void BuildReport_IncludesUnusedSettingForMethodEncryption()
    {
        var result = CreateSuccessfulResult();
        var settings = new ObfySettings { Protection = { MethodEncryption = true } };

        var report = _reportService.BuildReport(result, settings);

        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting &&
                                          w.RelatedItem == "MethodEncryption");
    }

    [Fact]
    public void BuildReport_IncludesUnusedSettingForDependencyEmbedding()
    {
        var result = CreateSuccessfulResult();
        var settings = new ObfySettings { DependencyEmbedding = { Enabled = true } };

        var report = _reportService.BuildReport(result, settings);

        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting &&
                                          w.RelatedItem == "DependencyEmbedding");
    }

    [Fact]
    public void BuildReport_IncludesRuntimeWarningsFromResult()
    {
        var result = ObfuscationResult.Successful(
            new ObfuscationStatistics { StringsEncrypted = 1 },
            warnings: new List<string>
            {
                "Anti-tamper: the integrity check verifies the assembly file on disk and is skipped for single-file / self-contained deployments (Assembly.Location is empty). Ship a file-based deployment for tamper protection to take effect."
            });
        var settings = new ObfySettings();

        var report = _reportService.BuildReport(result, settings);

        report.Warnings.ShouldContain(w =>
            w.Category == WarningCategory.ProtectionIneffective &&
            w.Message.Contains("Anti-tamper"));
    }

    [Fact]
    public void BuildReport_IncludesPublicApiWarning()
    {
        // Arrange
        var result = ObfuscationResult.Successful(
            new ObfuscationStatistics { TypesRenamed = 5 });
        var settings = new ObfySettings
        {
            SymbolRenaming =
            {
                Enabled = true,
                PreservePublicApi = false
            }
        };

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.Warnings.ShouldContain(w => w.Category == WarningCategory.PublicApiChange);
    }

    [Fact]
    public void BuildReport_CalculatesSymbolSummary()
    {
        // Arrange
        var symbolMap = new Dictionary<string, string>
        {
            { "Type:MyClass", "a" },
            { "Type:OtherClass", "b" },
            { "Method:MyClass::Foo", "c" },
            { "Field:MyClass::_value", "d" },
            { "Property:MyClass::Name", "e" }
        };
        var result = ObfuscationResult.Successful(
            new ObfuscationStatistics(),
            symbolMap: symbolMap);
        var settings = new ObfySettings();

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.SymbolSummary.TotalSymbolsRenamed.ShouldBe(5);
        report.SymbolSummary.TypesRenamed.ShouldBe(2);
        report.SymbolSummary.MethodsRenamed.ShouldBe(1);
        report.SymbolSummary.FieldsRenamed.ShouldBe(1);
        report.SymbolSummary.PropertiesRenamed.ShouldBe(1);
    }

    [Fact]
    public void BuildReport_IncludesProcessingTimes()
    {
        // Arrange
        var processingTimes = new List<ProcessingTimeEntry>
        {
            new() { ObfuscatorName = "StringEncryption", Duration = TimeSpan.FromMilliseconds(100), TransformationsApplied = 5 },
            new() { ObfuscatorName = "SymbolRenaming", Duration = TimeSpan.FromMilliseconds(200), TransformationsApplied = 10 }
        };
        var result = ObfuscationResult.Successful(
            new ObfuscationStatistics(),
            processingTimes: processingTimes);
        var settings = new ObfySettings();

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.ProcessingTimes.Count.ShouldBe(2);
        report.ProcessingTimes[0].ObfuscatorName.ShouldBe("StringEncryption");
        report.ProcessingTimes[1].ObfuscatorName.ShouldBe("SymbolRenaming");
    }

    [Fact]
    public void BuildReport_IncludesSkippedItemWarnings()
    {
        // Arrange
        var skippedItems = new List<SkippedItem>
        {
            new() { Reason = SkipReason.StringTooShort, ItemType = SkippedItemType.String, ItemName = "\"ab\"" },
            new() { Reason = SkipReason.StringTooShort, ItemType = SkippedItemType.String, ItemName = "\"cd\"" },
            new() { Reason = SkipReason.PreservedPublicApi, ItemType = SkippedItemType.Method, ItemName = "Main" }
        };
        var result = ObfuscationResult.Successful(
            new ObfuscationStatistics(),
            skippedItems: skippedItems);
        var settings = new ObfySettings();

        // Act
        var report = _reportService.BuildReport(result, settings);

        // Assert
        report.Warnings.ShouldContain(w => w.Category == WarningCategory.SkippedItem);
    }

    #endregion

    #region JsonReportGenerator Tests

    [Fact]
    public async Task JsonGenerator_ProducesValidJson()
    {
        // Arrange
        var report = CreateSampleReport();
        var outputPath = Path.Combine(_tempDirectory, "report.json");

        // Act
        await _jsonGenerator.GenerateAsync(report, outputPath);

        // Assert
        File.Exists(outputPath).ShouldBeTrue();
        var content = await File.ReadAllTextAsync(outputPath);
        content.ShouldNotBeNullOrEmpty();
        content.ShouldContain("\"metadata\"");
        content.ShouldContain("\"statistics\"");
    }

    [Fact]
    public async Task JsonGenerator_GeneratesToString()
    {
        // Arrange
        var report = CreateSampleReport();

        // Act
        var json = await _jsonGenerator.GenerateToStringAsync(report);

        // Assert
        json.ShouldNotBeNullOrEmpty();
        json.ShouldContain("\"metadata\"");
        json.ShouldContain("\"fileInfo\"");
    }

    [Fact]
    public void JsonGenerator_HasCorrectExtension()
    {
        _jsonGenerator.FileExtension.ShouldBe(".json");
    }

    #endregion

    #region HtmlReportGenerator Tests

    [Fact]
    public async Task HtmlGenerator_ProducesValidHtml()
    {
        // Arrange
        var report = CreateSampleReport();
        var outputPath = Path.Combine(_tempDirectory, "report.html");

        // Act
        await _htmlGenerator.GenerateAsync(report, outputPath);

        // Assert
        File.Exists(outputPath).ShouldBeTrue();
        var content = await File.ReadAllTextAsync(outputPath);
        content.ShouldContain("<!DOCTYPE html>");
        content.ShouldContain("<html");
        content.ShouldContain("</html>");
    }

    [Fact]
    public async Task HtmlGenerator_ContainsRequiredSections()
    {
        // Arrange
        var report = CreateSampleReport();

        // Act
        var html = await _htmlGenerator.GenerateToStringAsync(report);

        // Assert
        html.ShouldContain("Summary");
        html.ShouldContain("File Information");
        html.ShouldContain("Transformation Statistics");
        html.ShouldContain("Symbol Renaming Summary");
        html.ShouldContain("Settings Used");
        html.ShouldContain("Processing Times");
        html.ShouldContain("Warnings");
    }

    [Fact]
    public async Task HtmlGenerator_IncludesStyles()
    {
        // Arrange
        var report = CreateSampleReport();

        // Act
        var html = await _htmlGenerator.GenerateToStringAsync(report);

        // Assert
        html.ShouldContain("<style>");
        html.ShouldContain("</style>");
    }

    [Fact]
    public void HtmlGenerator_HasCorrectExtension()
    {
        _htmlGenerator.FileExtension.ShouldBe(".html");
    }

    [Fact]
    public async Task HtmlGenerator_CreatesOutputDirectory()
    {
        // Arrange
        var report = CreateSampleReport();
        var outputPath = Path.Combine(_tempDirectory, "subdir", "nested", "report.html");

        // Act
        await _htmlGenerator.GenerateAsync(report, outputPath);

        // Assert
        File.Exists(outputPath).ShouldBeTrue();
    }

    #endregion

    #region ReportService GenerateReportAsync Tests

    [Fact]
    public async Task GenerateReportAsync_GeneratesHtml()
    {
        // Arrange
        var report = CreateSampleReport();
        var outputPath = Path.Combine(_tempDirectory, "output.html");

        // Act
        await _reportService.GenerateReportAsync(report, outputPath, ReportFormat.Html);

        // Assert
        File.Exists(outputPath).ShouldBeTrue();
        var content = await File.ReadAllTextAsync(outputPath);
        content.ShouldContain("<!DOCTYPE html>");
    }

    [Fact]
    public async Task GenerateReportAsync_GeneratesJson()
    {
        // Arrange
        var report = CreateSampleReport();
        var outputPath = Path.Combine(_tempDirectory, "output.json");

        // Act
        await _reportService.GenerateReportAsync(report, outputPath, ReportFormat.Json);

        // Assert
        File.Exists(outputPath).ShouldBeTrue();
        var content = await File.ReadAllTextAsync(outputPath);
        content.ShouldContain("\"metadata\"");
    }

    [Fact]
    public void GetFileExtension_ReturnsCorrectExtensions()
    {
        _reportService.GetFileExtension(ReportFormat.Html).ShouldBe(".html");
        _reportService.GetFileExtension(ReportFormat.Json).ShouldBe(".json");
    }

    #endregion

    #region M5 Accuracy Tests

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false)]
    public void BuildReport_MetadataRemovalEnabled_ReflectsAnyMetadataOption(
        bool removeDebug, bool removeAttributes, bool stripDocs, bool expectedEnabled)
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Metadata =
            {
                RemoveDebugInfo = removeDebug,
                RemoveAttributes = removeAttributes,
                StripDocumentation = stripDocs
            }
        };

        var report = _reportService.BuildReport(CreateSuccessfulResult(), settings);

        report.SettingsUsed.MetadataRemovalEnabled.ShouldBe(expectedEnabled);
    }

    [Fact]
    public void BuildReport_SymbolSummary_PopulatesEventsAndNamespaces_AndReconcilesTotal()
    {
        var symbolMap = new Dictionary<string, string>
        {
            ["Type:App.First"] = "a",
            ["NamedType:App.Second"] = "b",
            ["Method:App.First.Run"] = "c",
            ["Field:App.First._f"] = "d",
            ["Property:App.First.P"] = "e",
            ["Parameter:App.First.Run.x"] = "f",
            ["Event:App.First.Changed"] = "g",
            ["Namespace:App"] = "h"
        };

        var result = ObfuscationResult.Successful(new ObfuscationStatistics(), symbolMap: symbolMap);
        var report = _reportService.BuildReport(result, new ObfySettings());

        report.SymbolSummary.TypesRenamed.ShouldBe(2);
        report.SymbolSummary.MethodsRenamed.ShouldBe(1);
        report.SymbolSummary.FieldsRenamed.ShouldBe(1);
        report.SymbolSummary.PropertiesRenamed.ShouldBe(1);
        report.SymbolSummary.ParametersRenamed.ShouldBe(1);
        report.SymbolSummary.EventsRenamed.ShouldBe(1);
        report.SymbolSummary.NamespacesRenamed.ShouldBe(1);
        report.SymbolSummary.TotalSymbolsRenamed.ShouldBe(8);

        var sum = report.SymbolSummary.TypesRenamed
                  + report.SymbolSummary.MethodsRenamed
                  + report.SymbolSummary.FieldsRenamed
                  + report.SymbolSummary.PropertiesRenamed
                  + report.SymbolSummary.ParametersRenamed
                  + report.SymbolSummary.EventsRenamed
                  + report.SymbolSummary.NamespacesRenamed;
        sum.ShouldBe(report.SymbolSummary.TotalSymbolsRenamed);
    }

    [Fact]
    public async Task HtmlGenerator_IncludesEventsNamespacesMethodsEncryptedAndAssembliesEmbedded()
    {
        var report = new ObfuscationReport
        {
            Statistics = new ObfuscationStatistics
            {
                EventsRenamed = 3,
                NamespacesRenamed = 4,
                MethodsEncrypted = 5,
                AssembliesEmbedded = 2
            },
            SymbolSummary = new SymbolMapSummary
            {
                TotalSymbolsRenamed = 7,
                EventsRenamed = 3,
                NamespacesRenamed = 4
            }
        };

        var html = await _htmlGenerator.GenerateToStringAsync(report);

        html.ShouldContain("Events Renamed");
        html.ShouldContain("Namespaces Renamed");
        html.ShouldContain("Methods Encrypted");
        html.ShouldContain("Assemblies Embedded");
        html.ShouldContain("<td>Events</td><td>3</td>");
        html.ShouldContain("<td>Namespaces</td><td>4</td>");
    }

    [Fact]
    public void BuildReport_SourceRun_SkipsAssemblyOnlyUnusedSettingWarnings()
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true },
            ControlFlow = { Enabled = true },
            SymbolRenaming = { Enabled = true },
            ConstantEncryption = { Enabled = true },
            ResourceEncryption = { Enabled = true },
            Protection = { MethodEncryption = true, ReferenceProxy = true },
            DependencyEmbedding = { Enabled = true },
            Virtualization = { Enabled = true }
        };

        var csResult = ObfuscationResult.Successful(
            new ObfuscationStatistics(),
            inputPath: Path.Combine(_tempDirectory, "Program.cs"),
            outputPath: Path.Combine(_tempDirectory, "Program.obfuscated.cs"));

        var report = _reportService.BuildReport(csResult, settings);

        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ConstantEncryption");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ResourceEncryption");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "MethodEncryption");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "DependencyEmbedding");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "Virtualization");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ReferenceProxy");

        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "StringEncryption");
        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ControlFlow");
        report.Warnings.ShouldContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "SymbolRenaming");
    }

    [Fact]
    public void BuildReport_DirectoryAndMultiFileSourceRuns_SumCsFileSizes()
    {
        var srcDir = Path.Combine(_tempDirectory, "src");
        var subDir = Path.Combine(srcDir, "Nested");
        var outDir = Path.Combine(_tempDirectory, "out");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(outDir);

        var file1 = Path.Combine(srcDir, "A.cs");
        var file2 = Path.Combine(subDir, "B.cs");
        var out1 = Path.Combine(outDir, "A.cs");
        var out2 = Path.Combine(outDir, "B.cs");
        File.WriteAllText(file1, new string('a', 120));
        File.WriteAllText(file2, new string('b', 80));
        File.WriteAllText(Path.Combine(srcDir, "ignored.txt"), new string('x', 500));
        File.WriteAllText(out1, new string('c', 150));
        File.WriteAllText(out2, new string('d', 100));

        // Directory input & directory output
        var dirResult = ObfuscationResult.Successful(
            new ObfuscationStatistics { StringsEncrypted = 1 },
            inputPath: srcDir,
            outputPath: outDir);
        var dirReport = _reportService.BuildReport(dirResult, new ObfySettings());

        dirReport.FileInfo.InputSizeBytes.ShouldBe(200);
        dirReport.FileInfo.OutputSizeBytes.ShouldBe(250);
        dirReport.FileInfo.SizeChangePercent.ShouldBe(25.0);

        // Multi-file ObfuscateSourcesAsync-style result carrying InputPaths + output directory
        var multiResult = ObfuscationResult.Successful(
            new ObfuscationStatistics { StringsEncrypted = 1 },
            inputPath: file1,
            outputPath: outDir,
            inputPaths: [file1, file2]);
        var multiReport = _reportService.BuildReport(multiResult, new ObfySettings());

        multiReport.FileInfo.InputSizeBytes.ShouldBe(200);
        multiReport.FileInfo.OutputSizeBytes.ShouldBe(250);
        multiReport.FileInfo.SizeChangePercent.ShouldBe(25.0);
    }

    [Fact]
    public async Task BuildReport_EndToEndObfuscateSourcesAsync_ReportsAccurateInputOutputSizesAndNoAssemblyOnlyWarnings()
    {
        var srcDir = Path.Combine(_tempDirectory, "e2e-src");
        var outDir = Path.Combine(_tempDirectory, "e2e-out");
        Directory.CreateDirectory(srcDir);

        var fileA = Path.Combine(srcDir, "A.cs");
        var fileB = Path.Combine(srcDir, "B.cs");
        await File.WriteAllTextAsync(fileA, "public class A { public string Greeting() => \"hello world\"; }");
        await File.WriteAllTextAsync(fileB, "public class B { public int Add(int x, int y) { var z = x + y; z += 1; z += 2; return z; } }");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false, Mode = NamingMode.Sequential },
            ConstantEncryption = { Enabled = true },
            ResourceEncryption = { Enabled = true },
            Protection = { MethodEncryption = true, ReferenceProxy = true },
            DependencyEmbedding = { Enabled = true },
            Virtualization = { Enabled = true }
        };

        using var container = Obfy.Tests.CoreServices.CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var reports = container.Resolve<IReportService>();

        var result = await service.ObfuscateSourcesAsync([fileA, fileB], outDir, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var report = reports.BuildReport(result, settings);

        var expectedInputBytes = new FileInfo(fileA).Length + new FileInfo(fileB).Length;
        var expectedOutputBytes = Directory.EnumerateFiles(outDir, "*.cs", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length);

        report.FileInfo.InputSizeBytes.ShouldBe(expectedInputBytes);
        report.FileInfo.OutputSizeBytes.ShouldBe(expectedOutputBytes);
        report.FileInfo.OutputSizeBytes.ShouldBeGreaterThan(0);
        report.FileInfo.SizeChangePercent.ShouldNotBe(-100);

        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ConstantEncryption");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ResourceEncryption");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "MethodEncryption");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "DependencyEmbedding");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "Virtualization");
        report.Warnings.ShouldNotContain(w => w.Category == WarningCategory.UnusedSetting && w.RelatedItem == "ReferenceProxy");
    }

    #endregion

    #region Helper Methods

    private static ObfuscationResult CreateSuccessfulResult()
    {
        return ObfuscationResult.Successful(
            new ObfuscationStatistics(),
            inputPath: "/input/test.dll",
            outputPath: "/output/test.dll",
            elapsedTime: TimeSpan.FromSeconds(1));
    }

    private static ObfuscationReport CreateSampleReport()
    {
        return new ObfuscationReport
        {
            Metadata = new ReportMetadata
            {
                ObfyVersion = "1.0.0",
                GeneratedAt = DateTime.UtcNow,
                Level = ObfuscationLevel.Standard,
                TotalElapsedTime = TimeSpan.FromSeconds(1.5)
            },
            FileInfo = new FileInfoSection
            {
                InputPath = "/input/test.dll",
                OutputPath = "/output/test.dll",
                InputSizeBytes = 10240,
                OutputSizeBytes = 12288
            },
            Statistics = new ObfuscationStatistics
            {
                StringsEncrypted = 10,
                TypesRenamed = 5,
                MethodsRenamed = 20,
                FieldsRenamed = 8
            },
            SymbolSummary = new SymbolMapSummary
            {
                TotalSymbolsRenamed = 33,
                TypesRenamed = 5,
                MethodsRenamed = 20,
                FieldsRenamed = 8
            },
            SettingsUsed = new SettingsSummary
            {
                StringEncryptionEnabled = true,
                SymbolRenamingEnabled = true,
                ControlFlowEnabled = false
            },
            Warnings = new List<ReportWarning>
            {
                new()
                {
                    Severity = WarningSeverity.Info,
                    Category = WarningCategory.SkippedItem,
                    Message = "5 strings were too short to encrypt"
                }
            },
            ProcessingTimes = new List<ProcessingTimeEntry>
            {
                new() { ObfuscatorName = "StringEncryption", Duration = TimeSpan.FromMilliseconds(500) },
                new() { ObfuscatorName = "SymbolRenaming", Duration = TimeSpan.FromMilliseconds(800) }
            }
        };
    }

    #endregion
}
