using System.Buffers.Binary;
using System.Resources;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class Wave16XbfRewriterTests
{
    public enum XbfSyntheticLayout
    {
        V21Header132Relative,
        V20Header68Relative,
        GenXbfV21PostPrefix
    }

    [Theory]
    [InlineData(XbfSyntheticLayout.V21Header132Relative)]
    [InlineData(XbfSyntheticLayout.V20Header68Relative)]
    [InlineData(XbfSyntheticLayout.GenXbfV21PostPrefix)]
    public void XbfDocument_RoundTrip_NoRenames_IsBitForBitIdentical(XbfSyntheticLayout layout)
    {
        var original = BuildSampleXbf(layout, out var expectedNodes);

        XbfDocument.IsXbfV2(original).ShouldBeTrue();
        XbfDocument.TryParse(original, out var doc).ShouldBeTrue();
        doc.ShouldNotBeNull();

        doc!.MajorFileVersion.ShouldBe(2u);
        doc.MinorFileVersion.ShouldBe(layout == XbfSyntheticLayout.V20Header68Relative ? 0u : 1u);
        doc.HasHash.ShouldBe(layout != XbfSyntheticLayout.V20Header68Relative);
        doc.StringsNullTerminated.ShouldBe(layout != XbfSyntheticLayout.V20Header68Relative);
        doc.NodeSection.ShouldBe(expectedNodes);

        var roundTripped = doc.Serialize();
        roundTripped.ShouldBe(original);

        // TryRewrite with empty map must also leave the payload completely untouched.
        XbfDocument.TryRewrite(original, "MyWinUiApp", new XamlRenameMap(), out var rewritten, out var count).ShouldBeTrue();
        count.ShouldBe(0);
        rewritten.ShouldBe(original);
    }

    [Theory]
    [InlineData(XbfSyntheticLayout.V21Header132Relative)]
    [InlineData(XbfSyntheticLayout.V20Header68Relative)]
    [InlineData(XbfSyntheticLayout.GenXbfV21PostPrefix)]
    public void XbfDocument_Rewrite_UpdatesAllFourTablesOffsetsMetadataSizeAndPreservesNodeSection(XbfSyntheticLayout layout)
    {
        var original = BuildSampleXbf(layout, out var expectedNodes);
        var originalMetadataSize = BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(4, 4));
        var originalNodeSize = BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(8, 4));
        var originalHash = layout != XbfSyntheticLayout.V20Header68Relative
            ? original.AsSpan(XbfDocument.HeaderSizeWithoutHash, XbfDocument.HashByteLength).ToArray()
            : [];

        var map = new XamlRenameMap();
        map.NamespaceRenames[("MyWinUiApp", "MyWinUiApp.Controls")] = "ObfNs.Sub";
        map.TypeRenames[("MyWinUiApp", "MyWinUiApp.Controls.FancyButton")] = "ObfNs.Sub.RenamedBtn";
        map.PropertyRenames[("MyWinUiApp", "MyWinUiApp.Controls.FancyButton", "AccentLabel")] = "RenamedProp";

        XbfDocument.TryRewrite(original, "MyWinUiApp", map, out var rewritten, out var rewriteCount).ShouldBeTrue();
        rewriteCount.ShouldBeGreaterThanOrEqualTo(5); // type + namespace + property + 2 xml namespaces

        // Verify header MetadataSize / NodeSize and table offsets were recomputed cleanly.
        var newMetadataSize = BinaryPrimitives.ReadUInt32LittleEndian(rewritten.AsSpan(4, 4));
        var newNodeSize = BinaryPrimitives.ReadUInt32LittleEndian(rewritten.AsSpan(8, 4));
        newNodeSize.ShouldBe(originalNodeSize);
        newMetadataSize.ShouldBeGreaterThan(originalMetadataSize);

        var expectedHeaderSize = layout == XbfSyntheticLayout.V20Header68Relative
            ? XbfDocument.HeaderSizeWithoutHash
            : XbfDocument.HeaderSizeWithHash;
        var expectedPrefixOrHeader = layout == XbfSyntheticLayout.GenXbfV21PostPrefix
            ? XbfDocument.PrefixSize
            : expectedHeaderSize;
        rewritten.Length.ShouldBe(expectedPrefixOrHeader + (int)newMetadataSize + (int)newNodeSize);

        // Trailing NodeSize bytes must be preserved byte-for-byte untouched.
        rewritten.AsSpan(rewritten.Length - expectedNodes.Length).ToArray().ShouldBe(expectedNodes);

        // If a 64-byte hash header was present, it should have been recomputed cleanly.
        if (layout != XbfSyntheticLayout.V20Header68Relative)
        {
            var newHash = rewritten.AsSpan(XbfDocument.HeaderSizeWithoutHash, XbfDocument.HashByteLength).ToArray();
            newHash.ShouldNotBe(originalHash);
            var decodedHashText = Encoding.Unicode.GetString(newHash);
            decodedHashText.Length.ShouldBe(32);
            decodedHashText.All(static c => Uri.IsHexDigit(c)).ShouldBeTrue();
        }

        // Re-parse the rewritten binary and verify all 4 tables!
        XbfDocument.TryParse(rewritten, out var parsed).ShouldBeTrue();
        parsed.ShouldNotBeNull();
        parsed!.NodeSection.ShouldBe(expectedNodes);

        parsed.GetTypeNamespaceName(0).ShouldBe("ObfNs.Sub");
        parsed.GetTypeShortName(0).ShouldBe("RenamedBtn");
        parsed.GetTypeFullName(0).ShouldBe("ObfNs.Sub.RenamedBtn");
        parsed.GetPropertyName(0).ShouldBe("RenamedProp");
        parsed.GetXmlNamespace(0).ShouldBe("using:ObfNs.Sub");
        parsed.GetXmlNamespace(1).ShouldBe("clr-namespace:ObfNs.Sub;assembly=MyWinUiApp");

        // Unrelated framework type/property/xmlns remain intact.
        parsed.GetTypeFullName(1).ShouldBe("Microsoft.UI.Xaml.Controls.Button");
        parsed.GetPropertyName(1).ShouldBe("Content");
        parsed.GetXmlNamespace(2).ShouldBe("http://schemas.microsoft.com/winfx/2006/xaml/presentation");
    }

    [Fact]
    public void XbfDocument_StringTableAliasing_AllocatesNewSlotInsteadOfCorruptingSharedPropertyOrNodeString()
    {
        // Build an XBF v2.1 binary where TypeTable[0] ("SharedToken"), PropertyTable[0] on a framework
        // type ("SharedToken"), and a simulated node-stream reference to StringId 3 all alias StringId 3!
        var builder = new SyntheticXbfBuilder(XbfSyntheticLayout.V21Header132Relative);
        var asmApp = builder.AddAssembly("MyApp", providerKind: 2);
        var asmSys = builder.AddAssembly("Microsoft.UI.Xaml", providerKind: 1);
        var nsApp = builder.AddTypeNamespace(asmApp, "MyApp.Views");
        var nsSys = builder.AddTypeNamespace(asmSys, "Microsoft.UI.Xaml.Controls");

        var sharedStringId = builder.AddString("SharedToken");
        var appTypeId = builder.AddTypeWithStringId(nsApp, sharedStringId, flags: 0);
        var frameworkTypeId = builder.AddType(nsSys, "Panel", flags: 0);
        // Unrelated framework property shares the exact same StringId as appTypeId!
        var frameworkPropId = builder.AddPropertyWithStringId(frameworkTypeId, sharedStringId, flags: 0);

        // Node section embeds a raw reference to sharedStringId to simulate an opaque node string constant.
        var nodeBytes = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(nodeBytes.AsSpan(0, 4), 0xCAFEBABEu);
        BinaryPrimitives.WriteUInt32LittleEndian(nodeBytes.AsSpan(4, 4), sharedStringId);
        BinaryPrimitives.WriteUInt32LittleEndian(nodeBytes.AsSpan(8, 4), 0x12345678u);
        builder.SetNodeSection(nodeBytes);

        var original = builder.Build();
        XbfDocument.TryParse(original, out var origDoc).ShouldBeTrue();
        var originalStringCount = origDoc!.Strings.Count;

        var map = new XamlRenameMap();
        map.TypeRenames[("MyApp", "MyApp.Views.SharedToken")] = "MyApp.Views.RenamedView";

        XbfDocument.TryRewrite(original, "MyApp", map, out var rewritten, out var rewriteCount).ShouldBeTrue();
        rewriteCount.ShouldBe(1);

        XbfDocument.TryParse(rewritten, out var parsed).ShouldBeTrue();
        parsed.ShouldNotBeNull();

        // A new StringTable slot must have been allocated for the renamed type.
        parsed!.Strings.Count.ShouldBe(originalStringCount + 1);
        parsed.Types[(int)appTypeId].StringId.ShouldNotBe(sharedStringId);
        parsed.Types[(int)appTypeId].StringId.ShouldBe((uint)originalStringCount);
        parsed.GetTypeShortName(appTypeId).ShouldBe("RenamedView");

        // The original shared StringId (used by frameworkPropId and the opaque node stream) MUST remain intact!
        parsed.Strings[(int)sharedStringId].ShouldBe("SharedToken");
        parsed.Properties[(int)frameworkPropId].StringId.ShouldBe(sharedStringId);
        parsed.GetPropertyName(frameworkPropId).ShouldBe("SharedToken");
        parsed.NodeSection.ShouldBe(nodeBytes);
    }

    [Fact]
    public async Task SymbolRenaming_RewriteXamlTrue_RewritesIlAndEmbeddedXbfV21Consistently()
    {
        var rawModule = BuildWinUiModuleWithEmbeddedXbf("WinUiDemo", embedInGResources: false);
        using var mod = ModuleDefMD.Load(rawModule);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreserveXaml = true,
                RewriteXaml = true,
                RenameTypes = true,
                RenameNamespaces = true,
                RenameProperties = true,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };

        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(ctx);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Verify IL types, namespaces, and properties were renamed.
        mod.Types.ShouldNotContain(t => t.Name == "DashboardPage");
        mod.Types.ShouldNotContain(t => t.Namespace == "WinUiDemo.Views");

        var renamedPage = mod.Types.Single(t =>
            t.Interfaces.Any(i => i.Interface.FullName == "Microsoft.UI.Xaml.Markup.IComponentConnector"));
        var renamedProp = renamedPage.Properties.Single();
        renamedProp.Name.String.ShouldNotBe("HeaderTitle");

        // Verify the embedded .xbf v2.1 resource was rewritten consistently with IL!
        var xbfRes = mod.Resources.OfType<EmbeddedResource>()
            .Single(r => r.Name.String.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase));
        var rewrittenXbf = xbfRes.CreateReader().ToArray();

        XbfDocument.TryParse(rewrittenXbf, out var parsedXbf).ShouldBeTrue();
        parsedXbf.ShouldNotBeNull();

        parsedXbf!.GetTypeNamespaceName(0).ShouldBe(renamedPage.Namespace.String);
        parsedXbf.GetTypeShortName(0).ShouldBe(renamedPage.Name.String);
        parsedXbf.GetTypeFullName(0).ShouldBe($"{renamedPage.Namespace.String}.{renamedPage.Name.String}");
        parsedXbf.GetPropertyName(0).ShouldBe(renamedProp.Name.String);
        parsedXbf.GetXmlNamespace(0).ShouldBe($"using:{renamedPage.Namespace.String}");
        parsedXbf.GetXmlNamespace(1).ShouldBe($"clr-namespace:{renamedPage.Namespace.String};assembly=WinUiDemo");
        parsedXbf.NodeSection.ShouldBe([0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04]);
    }

    [Fact]
    public async Task SymbolRenaming_RewriteXamlTrue_RewritesXbfInsideGResourcesContainer()
    {
        var rawModule = BuildWinUiModuleWithEmbeddedXbf("WinUiGRes", embedInGResources: true);
        using var mod = ModuleDefMD.Load(rawModule);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreserveXaml = true,
                RewriteXaml = true,
                RenameTypes = true,
                RenameNamespaces = true,
                RenameProperties = true,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };

        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(ctx);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var renamedPage = mod.Types.Single(t =>
            t.Interfaces.Any(i => i.Interface.FullName == "Microsoft.UI.Xaml.Markup.IComponentConnector"));
        var renamedProp = renamedPage.Properties.Single();
        renamedPage.Name.String.ShouldNotBe("DashboardPage");
        renamedProp.Name.String.ShouldNotBe("HeaderTitle");

        var xbfBytes = ExtractSingleGResourceEntry(mod, "views/dashboardpage.xbf");
        XbfDocument.TryParse(xbfBytes, out var parsedXbf).ShouldBeTrue();
        parsedXbf.ShouldNotBeNull();
        parsedXbf!.GetTypeFullName(0).ShouldBe($"{renamedPage.Namespace.String}.{renamedPage.Name.String}");
        parsedXbf.GetPropertyName(0).ShouldBe(renamedProp.Name.String);
        parsedXbf.GetXmlNamespace(0).ShouldBe($"using:{renamedPage.Namespace.String}");
    }

    [Fact]
    public async Task SymbolRenaming_PreserveXamlTrue_RewriteXamlFalse_PreservesXbfReferencedTypeAndNamespace()
    {
        // Note: DashboardPage does NOT implement IComponentConnector here so preservation MUST come
        // exclusively from XamlAssemblyInspector inspecting the embedded .xbf v2.1 resource!
        var rawModule = BuildWinUiModuleWithEmbeddedXbf("WinUiPreserve", embedInGResources: false, includeConnectorInterface: false);
        using var mod = ModuleDefMD.Load(rawModule);

        // Verify XamlAssemblyInspector extracts the type from the embedded .xbf resource.
        var inspected = XamlAssemblyInspector.CollectReferencedTypes(mod);
        inspected.ShouldContain("WinUiPreserve.Views.DashboardPage");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreserveXaml = true,
                RewriteXaml = false,
                RenameTypes = true,
                RenameNamespaces = true,
                RenameProperties = true,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };

        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(ctx);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // .xbf-referenced type, its namespace, and its public property are automatically preserved!
        var page = mod.Types.SingleOrDefault(t => t.Name == "DashboardPage" && t.Namespace == "WinUiPreserve.Views");
        page.ShouldNotBeNull();
        page!.Properties.ShouldContain(p => p.Name == "HeaderTitle");

        // Unrelated non-XAML type in another namespace IS renamed.
        mod.Types.ShouldNotContain(t => t.Name == "UnrelatedService");
        mod.Types.ShouldNotContain(t => t.Namespace == "WinUiPreserve.Internal");
    }

    [Fact]
    public async Task MalformedTruncatedAndNonV2Xbf_FailClosedGracefully_AndLeaveResourceIntact()
    {
        byte[][] invalidCases =
        [
            [],
            [0x58, 0x42, 0x46, 0x00], // truncated header
            BuildInvalidVersionXbf(majorVersion: 1, minorVersion: 0), // XBF v1 (unsupported)
            BuildInvalidVersionXbf(majorVersion: 3, minorVersion: 0), // future major version
            BuildCorruptMetadataSizeXbf(), // MetadataSize + NodeSize exceeds length
            BuildCorruptOutOfRangeStringIdXbf(), // TypeTable references out-of-range StringId
            Encoding.UTF8.GetBytes("NOT_AN_XBF_FILE_AT_ALL_PADDING_TO_EXCEED_68_BYTES_0123456789ABCDEF0123456789")
        ];

        var emptyMap = new XamlRenameMap();
        foreach (var bad in invalidCases)
        {
            XbfDocument.TryParse(bad, out var doc).ShouldBeFalse();
            doc.ShouldBeNull();
            XbfDocument.ExtractReferencedTypes(bad).ShouldBeEmpty();
            XbfDocument.TryRewrite(bad, "BrokenApp", emptyMap, out var outBytes, out var count).ShouldBeFalse();
            count.ShouldBe(0);
            outBytes.ShouldBe(bad);
        }

        // End-to-end SymbolRenamingObfuscator check: corrupt embedded .xbf fails closed, emits warning,
        // does not throw, and leaves the resource bytes completely untouched.
        var corruptXbf = BuildCorruptOutOfRangeStringIdXbf();
        var mod = new ModuleDefUser("BrokenXbf.dll");
        var asm = new AssemblyDefUser("BrokenXbf");
        asm.Modules.Add(mod);
        var type = new TypeDefUser("BrokenXbf", "AppView", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        mod.Types.Add(type);
        mod.Resources.Add(new EmbeddedResource("BrokenXbf.AppView.xbf", corruptXbf, ManifestResourceAttributes.Public));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                RewriteXaml = true,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };

        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(ctx);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        ctx.Warnings.ShouldContain(w => w.Contains("XBF", StringComparison.OrdinalIgnoreCase));

        var afterBytes = mod.Resources.OfType<EmbeddedResource>().Single().CreateReader().ToArray();
        afterBytes.ShouldBe(corruptXbf);
    }

    [Fact]
    public void RewriteLooseXbfDirectory_RewritesValidFilesAndSkipsCorruptFilesSafely()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"obfy-xbf-{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempDir, "Controls");
        Directory.CreateDirectory(subDir);

        try
        {
            var validPath = Path.Combine(subDir, "FancyButton.xbf");
            var corruptPath = Path.Combine(tempDir, "Broken.xbf");
            var validBytes = BuildSampleXbf(XbfSyntheticLayout.V21Header132Relative, out var expectedNodes);
            var corruptBytes = BuildInvalidVersionXbf(majorVersion: 1, minorVersion: 0);

            File.WriteAllBytes(validPath, validBytes);
            File.WriteAllBytes(corruptPath, corruptBytes);

            var map = new XamlRenameMap();
            map.NamespaceRenames[("MyWinUiApp", "MyWinUiApp.Controls")] = "A.B";
            map.TypeRenames[("MyWinUiApp", "MyWinUiApp.Controls.FancyButton")] = "A.B.C";
            map.PropertyRenames[("MyWinUiApp", "MyWinUiApp.Controls.FancyButton", "AccentLabel")] = "D";

            var warnings = new List<string>();
            var rewrittenCount = XamlResourceRewriter.RewriteLooseXbfDirectory(tempDir, "MyWinUiApp", map, warnings);

            rewrittenCount.ShouldBe(1);
            warnings.Count.ShouldBe(1);
            File.ReadAllBytes(corruptPath).ShouldBe(corruptBytes);

            XbfDocument.TryParse(File.ReadAllBytes(validPath), out var parsed).ShouldBeTrue();
            parsed!.GetTypeFullName(0).ShouldBe("A.B.C");
            parsed.GetPropertyName(0).ShouldBe("D");
            parsed.GetXmlNamespace(0).ShouldBe("using:A.B");
            parsed.NodeSection.ShouldBe(expectedNodes);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] BuildSampleXbf(XbfSyntheticLayout layout, out byte[] nodeBytes)
    {
        nodeBytes = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA];

        var builder = new SyntheticXbfBuilder(layout);
        var asmApp = builder.AddAssembly("MyWinUiApp", providerKind: 2);
        var asmFramework = builder.AddAssembly("Microsoft.UI.Xaml", providerKind: 1);

        var nsApp = builder.AddTypeNamespace(asmApp, "MyWinUiApp.Controls");
        var nsFramework = builder.AddTypeNamespace(asmFramework, "Microsoft.UI.Xaml.Controls");

        var btnType = builder.AddType(nsApp, "FancyButton", flags: 0);
        var frameworkBtn = builder.AddType(nsFramework, "Button", flags: 0);

        builder.AddProperty(btnType, "AccentLabel", flags: 0);
        builder.AddProperty(frameworkBtn, "Content", flags: 0);

        builder.AddXmlNamespace("using:MyWinUiApp.Controls");
        builder.AddXmlNamespace("clr-namespace:MyWinUiApp.Controls;assembly=MyWinUiApp");
        builder.AddXmlNamespace("http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        builder.SetNodeSection(nodeBytes);

        return builder.Build();
    }

    private static byte[] BuildWinUiModuleWithEmbeddedXbf(
        string assemblyName,
        bool embedInGResources,
        bool includeConnectorInterface = true)
    {
        var mod = new ModuleDefUser($"{assemblyName}.dll");
        var asm = new AssemblyDefUser(assemblyName);
        asm.Modules.Add(mod);

        var objRef = mod.CorLibTypes.Object.TypeDefOrRef;

        var pageType = new TypeDefUser($"{assemblyName}.Views", "DashboardPage", objRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        if (includeConnectorInterface)
        {
            pageType.Interfaces.Add(new InterfaceImplUser(
                new TypeRefUser(mod, "Microsoft.UI.Xaml.Markup", "IComponentConnector")));
        }

        var getter = new MethodDefUser(
            "get_HeaderTitle",
            MethodSig.CreateInstance(mod.CorLibTypes.String),
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
        {
            Body = new CilBody()
        };
        getter.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("Hello"));
        getter.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        pageType.Methods.Add(getter);

        var prop = new PropertyDefUser("HeaderTitle", PropertySig.CreateInstance(mod.CorLibTypes.String))
        {
            GetMethod = getter
        };
        pageType.Properties.Add(prop);
        mod.Types.Add(pageType);

        var unrelated = new TypeDefUser($"{assemblyName}.Internal", "UnrelatedService", objRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.BeforeFieldInit
        };
        mod.Types.Add(unrelated);

        var builder = new SyntheticXbfBuilder(XbfSyntheticLayout.V21Header132Relative);
        var xbfAsm = builder.AddAssembly(assemblyName, providerKind: 2);
        var xbfNs = builder.AddTypeNamespace(xbfAsm, $"{assemblyName}.Views");
        var xbfType = builder.AddType(xbfNs, "DashboardPage", flags: 0);
        builder.AddProperty(xbfType, "HeaderTitle", flags: 0);
        builder.AddXmlNamespace($"using:{assemblyName}.Views");
        builder.AddXmlNamespace($"clr-namespace:{assemblyName}.Views;assembly={assemblyName}");
        builder.SetNodeSection([0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04]);
        var xbfBytes = builder.Build();

        if (embedInGResources)
        {
            using var ms = new MemoryStream();
            using (var writer = new ResourceWriter(ms))
            {
                writer.AddResource("views/dashboardpage.xbf", new MemoryStream(xbfBytes));
                writer.Generate();
            }
            mod.Resources.Add(new EmbeddedResource($"{assemblyName}.g.resources", ms.ToArray(), ManifestResourceAttributes.Public));
        }
        else
        {
            mod.Resources.Add(new EmbeddedResource($"{assemblyName}.Views.DashboardPage.xbf", xbfBytes, ManifestResourceAttributes.Public));
        }

        using var outMs = new MemoryStream();
        mod.Write(outMs);
        return outMs.ToArray();
    }

    private static byte[] ExtractSingleGResourceEntry(ModuleDef module, string targetEntryName)
    {
        var gRes = module.Resources.OfType<EmbeddedResource>()
            .Single(r => r.Name.String.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase));
        using var ms = new MemoryStream(gRes.CreateReader().ToArray(), writable: false);
        using var reader = new ResourceReader(ms);
        reader.GetResourceData(targetEntryName, out _, out var data);
        var len = BinaryPrimitives.ReadInt32LittleEndian(data);
        return data.AsSpan(4, len).ToArray();
    }

    private static byte[] BuildInvalidVersionXbf(uint majorVersion, uint minorVersion)
    {
        var valid = BuildSampleXbf(XbfSyntheticLayout.V21Header132Relative, out _);
        BinaryPrimitives.WriteUInt32LittleEndian(valid.AsSpan(12, 4), majorVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(valid.AsSpan(16, 4), minorVersion);
        return valid;
    }

    private static byte[] BuildCorruptMetadataSizeXbf()
    {
        var valid = BuildSampleXbf(XbfSyntheticLayout.V21Header132Relative, out _);
        BinaryPrimitives.WriteUInt32LittleEndian(valid.AsSpan(4, 4), 0x7FFFFFFFu);
        return valid;
    }

    private static byte[] BuildCorruptOutOfRangeStringIdXbf()
    {
        var valid = BuildSampleXbf(XbfSyntheticLayout.V21Header132Relative, out _);
        // Locate TypeTableOffset (offset 44 in header), add HeaderSize (132), skip 4-byte count + 4-byte Flags + 4-byte TypeNamespaceId
        var typeRel = (int)BinaryPrimitives.ReadUInt64LittleEndian(valid.AsSpan(44, 8));
        var firstTypeStringIdPos = XbfDocument.HeaderSizeWithHash + typeRel + 4 + 8;
        BinaryPrimitives.WriteUInt32LittleEndian(valid.AsSpan(firstTypeStringIdPos, 4), 9999u);
        return valid;
    }

    private sealed class SyntheticXbfBuilder
    {
        private readonly XbfSyntheticLayout _layout;
        private readonly List<string> _strings = [];
        private readonly List<(uint ProviderKind, uint StringId)> _assemblies = [];
        private readonly List<(uint AssemblyId, uint StringId)> _typeNamespaces = [];
        private readonly List<(uint Flags, uint TypeNamespaceId, uint StringId)> _types = [];
        private readonly List<(uint Flags, uint TypeId, uint StringId)> _properties = [];
        private readonly List<uint> _xmlNamespaces = [];
        private byte[] _nodes = [];

        public SyntheticXbfBuilder(XbfSyntheticLayout layout) => _layout = layout;

        public uint AddString(string value)
        {
            var id = (uint)_strings.Count;
            _strings.Add(value);
            return id;
        }

        public uint AddAssembly(string name, uint providerKind)
        {
            var strId = AddString(name);
            var id = (uint)_assemblies.Count;
            _assemblies.Add((providerKind, strId));
            return id;
        }

        public uint AddTypeNamespace(uint assemblyId, string ns)
        {
            var strId = AddString(ns);
            var id = (uint)_typeNamespaces.Count;
            _typeNamespaces.Add((assemblyId, strId));
            return id;
        }

        public uint AddType(uint typeNamespaceId, string shortName, uint flags) =>
            AddTypeWithStringId(typeNamespaceId, AddString(shortName), flags);

        public uint AddTypeWithStringId(uint typeNamespaceId, uint stringId, uint flags)
        {
            var id = (uint)_types.Count;
            _types.Add((flags, typeNamespaceId, stringId));
            return id;
        }

        public uint AddProperty(uint typeId, string propertyName, uint flags) =>
            AddPropertyWithStringId(typeId, AddString(propertyName), flags);

        public uint AddPropertyWithStringId(uint typeId, uint stringId, uint flags)
        {
            var id = (uint)_properties.Count;
            _properties.Add((flags, typeId, stringId));
            return id;
        }

        public uint AddXmlNamespace(string xmlNs)
        {
            var strId = AddString(xmlNs);
            var id = (uint)_xmlNamespaces.Count;
            _xmlNamespaces.Add(strId);
            return id;
        }

        public void SetNodeSection(byte[] nodes) => _nodes = nodes;

        public byte[] Build()
        {
            var hasHash = _layout != XbfSyntheticLayout.V20Header68Relative;
            var nullTerminated = _layout != XbfSyntheticLayout.V20Header68Relative;
            var minorVersion = _layout == XbfSyntheticLayout.V20Header68Relative ? 0u : 1u;
            var headerSize = hasHash ? XbfDocument.HeaderSizeWithHash : XbfDocument.HeaderSizeWithoutHash;
            var offsetBias = _layout == XbfSyntheticLayout.GenXbfV21PostPrefix
                ? (ulong)(headerSize - XbfDocument.PrefixSize)
                : 0UL;

            using var metaMs = new MemoryStream();
            var strOff = (ulong)metaMs.Position + offsetBias;
            WriteU32(metaMs, (uint)_strings.Count);
            foreach (var s in _strings)
            {
                WriteU32(metaMs, (uint)s.Length);
                var bytes = Encoding.Unicode.GetBytes(s);
                metaMs.Write(bytes, 0, bytes.Length);
                if (nullTerminated)
                {
                    metaMs.WriteByte(0);
                    metaMs.WriteByte(0);
                }
            }

            var asmOff = (ulong)metaMs.Position + offsetBias;
            WriteU32(metaMs, (uint)_assemblies.Count);
            foreach (var (kind, sid) in _assemblies)
            {
                WriteU32(metaMs, kind);
                WriteU32(metaMs, sid);
            }

            var nsOff = (ulong)metaMs.Position + offsetBias;
            WriteU32(metaMs, (uint)_typeNamespaces.Count);
            foreach (var (aid, sid) in _typeNamespaces)
            {
                WriteU32(metaMs, aid);
                WriteU32(metaMs, sid);
            }

            var typeOff = (ulong)metaMs.Position + offsetBias;
            WriteU32(metaMs, (uint)_types.Count);
            foreach (var (flags, nid, sid) in _types)
            {
                WriteU32(metaMs, flags);
                WriteU32(metaMs, nid);
                WriteU32(metaMs, sid);
            }

            var propOff = (ulong)metaMs.Position + offsetBias;
            WriteU32(metaMs, (uint)_properties.Count);
            foreach (var (flags, tid, sid) in _properties)
            {
                WriteU32(metaMs, flags);
                WriteU32(metaMs, tid);
                WriteU32(metaMs, sid);
            }

            var xmlOff = (ulong)metaMs.Position + offsetBias;
            WriteU32(metaMs, (uint)_xmlNamespaces.Count);
            foreach (var sid in _xmlNamespaces)
                WriteU32(metaMs, sid);

            var metaBytes = metaMs.ToArray();
            var metadataSize = _layout == XbfSyntheticLayout.GenXbfV21PostPrefix
                ? (uint)((headerSize - XbfDocument.PrefixSize) + metaBytes.Length)
                : (uint)metaBytes.Length;

            var output = new byte[headerSize + metaBytes.Length + _nodes.Length];
            var span = output.AsSpan();
            span[0] = (byte)'X';
            span[1] = (byte)'B';
            span[2] = (byte)'F';
            span[3] = 0x00;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), metadataSize);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)_nodes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), minorVersion);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(20, 8), strOff);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(28, 8), asmOff);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(36, 8), nsOff);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(44, 8), typeOff);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(52, 8), propOff);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(60, 8), xmlOff);

            if (hasHash)
            {
                var hashBytes = Encoding.Unicode.GetBytes("0123456789ABCDEF0123456789ABCDEF");
                hashBytes.CopyTo(span.Slice(XbfDocument.HeaderSizeWithoutHash, XbfDocument.HashByteLength));
            }

            metaBytes.CopyTo(span.Slice(headerSize));
            _nodes.CopyTo(span.Slice(headerSize + metaBytes.Length));
            return output;
        }

        private static void WriteU32(MemoryStream ms, uint v)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
            ms.Write(buf);
        }
    }
}
