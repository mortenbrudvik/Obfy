using System.Buffers.Binary;
using System.Globalization;
using System.Resources;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.ScenarioTests;

public class WpfRewriteTests
{
    [Fact]
    public Task WpfRewrite_Sequential_RenamesTypesMembersAndBaml_AndSmokePasses() =>
        RunScenarioAsync(unreadableHeavy: false);

    [Fact]
    public Task WpfRewrite_UnreadableWithControlFlowRefProxyAndPrune_RenamesAndSmokePasses() =>
        RunScenarioAsync(unreadableHeavy: true);

    private static async Task RunScenarioAsync(bool unreadableHeavy)
    {
        var fixture = Path.Combine(ScenarioHarness.FindRepoRoot(), "Tests", "Obfy.ScenarioTests", "Fixtures", "WpfRewriteSolution");
        var copy = ScenarioHarness.CopyToTemp(fixture);
        try
        {
            var sln = Path.Combine(copy, "WpfRewriteSolution.sln");
            ScenarioHarness.DotnetBuild(sln);

            var session = new SolutionAnalyzer().Analyze(sln);
            var appEntry = session.Included.Single(e => e.ProjectName == "WpfRewriteApp");
            var libEntry = session.Included.Single(e => e.ProjectName == "WpfRewriteLib");

            var appOutDir = Path.GetDirectoryName(appEntry.OutputPath!)!;
            var obfDir = Path.Combine(copy, unreadableHeavy ? "obf-heavy" : "obf-seq");
            CopySidecars(appOutDir, obfDir, "WpfRewriteApp.dll", "WpfRewriteLib.dll");

            // First verify the baseline unobfuscated executable passes --smoke (and Baml2006Reader).
            var baselineRun = ScenarioHarness.RunDotnet(appEntry.OutputPath!, "--smoke");
            baselineRun.ExitCode.ShouldBe(0, baselineRun.StdOut + baselineRun.StdErr);
            baselineRun.StdOut.ShouldContain("WPF_REWRITE_SMOKE_OK");

            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                SymbolRenaming =
                {
                    Enabled = true,
                    RewriteXaml = true,
                    PreservePublicApi = false,
                    Mode = unreadableHeavy ? NamingMode.Unreadable : NamingMode.Sequential,
                    RenameTypes = true,
                    RenameMethods = true,
                    RenameProperties = true,
                    RenameFields = true,
                    RenameEvents = true,
                    RenameNamespaces = true,
                    RenameParameters = true,
                    RenameEntryPoint = unreadableHeavy
                },
                StringEncryption =
                {
                    Enabled = true
                },
                ControlFlow =
                {
                    Enabled = unreadableHeavy
                },
                Protection =
                {
                    ReferenceProxy = unreadableHeavy
                },
                Metadata =
                {
                    PruneUnusedMetadata = unreadableHeavy
                }
            };

            var inputs = session.Included.Select(ClosedSetInput.FromIncluded).ToList();
            var result = await ScenarioHarness.ObfuscateClosedSetAsync(inputs, obfDir, settings);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var obfAppPath = Path.Combine(obfDir, "WpfRewriteApp.dll");
            var obfLibPath = Path.Combine(obfDir, "WpfRewriteLib.dll");

            using (var lib = ModuleDefMD.Load(File.ReadAllBytes(obfLibPath)))
            {
                lib.Types.ShouldNotContain(t => t.Name == "StatusBadge");
                lib.Types.ShouldNotContain(t => t.Name == "TitleFormatterConverter");
                lib.Types.ShouldNotContain(t => t.Name == "HintHelper");
                lib.Types.ShouldNotContain(t => t.Namespace == "WpfRewriteLib.Controls");
                lib.Types.ShouldNotContain(t => t.Namespace == "WpfRewriteLib.Converters");
                lib.GetTypes().SelectMany(t => t.Properties).ShouldNotContain(p => p.Name == "BadgeText");
                lib.GetTypes().SelectMany(t => t.Events).ShouldNotContain(e => e.Name == "BadgeClicked");
                lib.GetTypes().SelectMany(t => t.Methods).ShouldContain(m => m.Name == "GetTagHint");
                lib.GetTypes().SelectMany(t => t.Methods).ShouldContain(m => m.Name == "SetTagHint");
                lib.GetTypes().SelectMany(t => t.Fields).ShouldContain(f => f.Name == "TagHintProperty");
                lib.GetTypes().SelectMany(t => t.Methods).ShouldNotContain(m => m.Name == "FormatTag");

                var xmlnsAttr = lib.Assembly.CustomAttributes.FirstOrDefault(
                    a => a.TypeFullName == "System.Windows.Markup.XmlnsDefinitionAttribute");
                xmlnsAttr.ShouldNotBeNull();
                var mappedNs = xmlnsAttr.ConstructorArguments[1].Value?.ToString();
                mappedNs.ShouldNotBeNullOrWhiteSpace();
                mappedNs.ShouldNotBe("WpfRewriteLib.Controls");
            }

            using (var app = ModuleDefMD.Load(File.ReadAllBytes(obfAppPath)))
            {
                app.Types.ShouldNotContain(t => t.Name == "MainWindow");
                app.Types.ShouldNotContain(t => t.Name == "MainViewModel");
                app.Types.ShouldNotContain(t => t.Name == "AppConstants");
                if (unreadableHeavy)
                {
                    app.Types.ShouldNotContain(t => t.Name == "App");
                    app.Types.ShouldNotContain(t => t.Namespace == "WpfRewriteApp");
                }
                else
                {
                    app.Types.Where(t => t.Name != "App").ShouldAllBe(t => t.Namespace != "WpfRewriteApp");
                }

                var allPropNames = app.GetTypes().SelectMany(t => t.Properties).Select(p => p.Name.String).ToList();
                allPropNames.ShouldNotContain("Title");
                allPropNames.ShouldNotContain("Count");
                allPropNames.ShouldNotContain("Summary");
                allPropNames.ShouldNotContain("IncrementCommand");
                allPropNames.ShouldNotContain("BannerText");
                allPropNames.ShouldContain("ItemTitle");
                var allFieldNames = app.GetTypes().SelectMany(t => t.Fields).Select(f => f.Name.String).ToList();
                allFieldNames.ShouldNotContain("StaticFieldBanner");

                AssertBamlHasNoOriginalNames(app, unreadableHeavy);
            }

            var run = ScenarioHarness.RunDotnet(obfAppPath, "--smoke");
            run.ExitCode.ShouldBe(0, run.StdOut + run.StdErr);
            run.StdOut.ShouldContain("WPF_REWRITE_SMOKE_OK");
        }
        finally
        {
            TryDelete(copy);
        }
    }

    private static void AssertBamlHasNoOriginalNames(ModuleDef app, bool checkNoCf)
    {
        var forbiddenTypes = new[] { "MainWindow", "MainViewModel", "StatusBadge", "TitleFormatterConverter", "AppConstants", "HintHelper", "OrderItem" };
        var forbiddenMembers = new[] { "BadgeText", "Title", "Count", "Summary", "IncrementCommand", "BannerText", "StaticFieldBanner", "BadgeClicked" };
        var forbiddenNamespaces = new[] { "WpfRewriteLib.Controls", "WpfRewriteLib.Converters" };
        var bamlCount = 0;

        foreach (var resource in app.Resources)
        {
            if (resource is not EmbeddedResource embedded ||
                !embedded.Name.String.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var ms = new MemoryStream(embedded.CreateReader().ToArray(), writable: false);
            using var reader = new ResourceReader(ms);
            var enumerator = reader.GetEnumerator();
            while (enumerator.MoveNext())
            {
                if (enumerator.Key is not string entryName ||
                    !entryName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                reader.GetResourceData(entryName, out var resType, out var data);
                resType.ShouldBe("ResourceTypeCode.Stream");
                var len = BinaryPrimitives.ReadInt32LittleEndian(data);
                BamlDocument.TryRead(data.AsSpan(4, len), out var doc, out var err).ShouldBeTrue(err);
                doc.ShouldNotBeNull();
                bamlCount++;

                var assemblies = new Dictionary<short, string>();
                foreach (var rec in doc.Records)
                {
                    if (rec is BamlAssemblyInfoRecord asmRec)
                        assemblies[asmRec.AssemblyId] = XamlRenameMap.GetAssemblySimpleName(asmRec.AssemblyFullName);
                }

                var types = new Dictionary<short, (string Asm, string FullName)>();
                foreach (var rec in doc.Records)
                {
                    if (rec is BamlTypeInfoRecord tRec)
                    {
                        var asmName = assemblies.TryGetValue(tRec.AssemblyId, out var a) && !string.IsNullOrEmpty(a)
                            ? a
                            : app.Assembly.Name.String;
                        types[tRec.TypeId] = (asmName, tRec.TypeFullName);
                    }
                    else if (rec is BamlTypeSerializerInfoRecord tsRec)
                    {
                        var asmName = assemblies.TryGetValue(tsRec.AssemblyId, out var a) && !string.IsNullOrEmpty(a)
                            ? a
                            : app.Assembly.Name.String;
                        types[tsRec.TypeId] = (asmName, tsRec.TypeFullName);
                    }
                }

                foreach (var rec in doc.Records)
                {
                    switch (rec)
                    {
                        case BamlTypeInfoRecord ti:
                            foreach (var forbidden in forbiddenTypes)
                                ti.TypeFullName.ShouldNotContain(forbidden);
                            if (checkNoCf)
                                AssertNoFormatChars(ti.TypeFullName);
                            break;

                        case BamlAttributeInfoRecord ai:
                            var owner = types.TryGetValue(ai.OwnerTypeId, out var o) ? o : default;
                            if (owner.Asm is not null &&
                                (string.Equals(owner.Asm, "WpfRewriteApp", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(owner.Asm, "WpfRewriteLib", StringComparison.OrdinalIgnoreCase)))
                            {
                                foreach (var forbidden in forbiddenMembers)
                                    ai.Name.ShouldNotBe(forbidden);
                            }
                            if (checkNoCf)
                                AssertNoFormatChars(ai.Name);
                            break;

                        case BamlXmlnsPropertyRecord xp:
                            foreach (var forbidden in forbiddenNamespaces)
                                xp.XmlNamespace.ShouldNotContain(forbidden);
                            if (checkNoCf)
                            {
                                xp.XmlNamespace.ShouldNotContain("WpfRewriteApp");
                                AssertNoFormatChars(xp.XmlNamespace);
                            }
                            break;

                        case BamlDefAttributeRecord da when checkNoCf:
                            AssertNoFormatChars(da.Value);
                            break;
                    }
                }
            }
        }

        bamlCount.ShouldBeGreaterThan(0);
    }

    private static void AssertNoFormatChars(string value)
    {
        foreach (var ch in value)
            char.GetUnicodeCategory(ch).ShouldNotBe(UnicodeCategory.Format);
    }

    private static void CopySidecars(string fromDir, string toDir, params string[] skipAssemblies)
    {
        Directory.CreateDirectory(toDir);
        foreach (var file in Directory.GetFiles(fromDir))
        {
            var fileName = Path.GetFileName(file);
            if (skipAssemblies.Any(s => string.Equals(fileName, s, StringComparison.OrdinalIgnoreCase)))
                continue;
            File.Copy(file, Path.Combine(toDir, fileName), overwrite: true);
        }
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }
}
