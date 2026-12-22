using System.Buffers.Binary;
using System.Globalization;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Xml;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class Wave10BamlAndXamlRewriterTests
{
    #region Part 1: Settings, Schema, Config & RuntimeProfileGating

    [Fact]
    public void RewriteXaml_DefaultsToFalse_Clones_ResetsOnPreset_AndDiffersFromPreset()
    {
        var defaults = new ObfySettings();
        defaults.SymbolRenaming.RewriteXaml.ShouldBeFalse();

        foreach (var level in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var preset = ObfySettings.ForLevel(level);
            preset.SymbolRenaming.RewriteXaml.ShouldBeFalse();
            ObfyConfigLoader.DiffersFromPreset(preset).ShouldBeFalse();

            var modified = preset.Clone();
            modified.SymbolRenaming.RewriteXaml = true;
            modified.SymbolRenaming.RewriteXaml.ShouldBeTrue();
            preset.SymbolRenaming.RewriteXaml.ShouldBeFalse();
            ObfyConfigLoader.DiffersFromPreset(modified).ShouldBeTrue();

            modified.ApplyLevel();
            modified.SymbolRenaming.RewriteXaml.ShouldBeFalse();
        }

        var loaded = ObfyConfigLoader.LoadFromJson("""{ "level": "Standard", "symbolRenaming": { "rewriteXaml": true } }""");
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.SymbolRenaming.RewriteXaml.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue();
    }

    [Fact]
    public void JsonSchema_ContainsRewriteXamlBooleanDefaultFalse()
    {
        var schemaPath = FindRepoFile("schemas/obfy.schema.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var prop = doc.RootElement
            .GetProperty("properties")
            .GetProperty("symbolRenaming")
            .GetProperty("properties")
            .GetProperty("rewriteXaml");

        prop.GetProperty("type").GetString().ShouldBe("boolean");
        prop.GetProperty("default").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public void RuntimeProfileGating_DisablesRewriteXaml_OnUnityAndBlazor(RuntimeProfile profile)
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            SymbolRenaming = { Enabled = true, RewriteXaml = true }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.SymbolRenaming.RewriteXaml.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("XAML/BAML rewriting disabled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RuntimeProfileGating_WarnsAboutXbf_OnNativeAot_WithoutDisabling()
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = RuntimeProfile.NativeAot,
            SymbolRenaming = { Enabled = true, RewriteXaml = true }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.SymbolRenaming.RewriteXaml.ShouldBeTrue();
        warnings.ShouldContain(w => w.Contains(".xbf", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region NameGenerator

    [Fact]
    public void NameGenerator_GenerateForXaml_Unreadable_ProducesValidUniqueNCNamesWithoutFormatCharsOrDelimiters()
    {
        var gen = new NameGenerator();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        char[] forbiddenDelimiters = ['.', '[', ']', '(', ')', ',', '/', ':', '+'];

        for (var i = 0; i < 300; i++)
        {
            var id = gen.GenerateForXaml($"Symbol{i}", NamingMode.Unreadable);
            id.Length.ShouldBeGreaterThanOrEqualTo(6);
            seen.Add(id).ShouldBeTrue();
            XmlConvert.VerifyNCName(id).ShouldBe(id);

            foreach (var ch in id)
            {
                char.GetUnicodeCategory(ch).ShouldNotBe(UnicodeCategory.Format);
                char.IsWhiteSpace(ch).ShouldBeFalse();
                forbiddenDelimiters.ShouldNotContain(ch);
            }
        }

        var ns = gen.GenerateNamespaceForXaml(NamingMode.Unreadable);
        XmlConvert.VerifyNCName(ns).ShouldBe(ns);
        seen.Add(ns).ShouldBeTrue();
    }

    #endregion

    #region BamlDocument Roundtrip, Varint Boundaries, Deferred Offsets & Shared StringInfo

    [Fact]
    public void BamlDocument_ByteExactRoundtrip_AllImplementedRecordsIncludingNamedElementStart()
    {
        var doc = new BamlDocument
        {
            ReaderMajor = 0, ReaderMinor = 96,
            UpdaterMajor = 0, UpdaterMinor = 96,
            WriterMajor = 0, WriterMinor = 96
        };

        doc.Records.Add(new BamlDocumentStartRecord { LoadAsync = false, MaxAsyncRecords = -1, DebugBaml = true });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "WpfApp, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = unchecked((short)0x8000), TypeFullName = "WpfApp.Views.MainWindow" });
        doc.Records.Add(new BamlTypeSerializerInfoRecord { TypeId = 2, AssemblyIdAndFlags = unchecked((short)0x4000), TypeFullName = "WpfApp.Custom.MyBrush", SerializerTypeId = 137 });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 3, OwnerTypeId = 1, AttributeUsage = 0, Name = "Title" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "Class" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 1, Value = "SharedText" });
        doc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "local", XmlNamespace = "clr-namespace:WpfApp.Views;assembly=WpfApp", AssemblyIds = [0] });
        doc.Records.Add(new BamlPIMappingRecord { XmlNamespace = "http://example.com/wpf", ClrNamespace = "WpfApp.Views", AssemblyId = 0 });
        doc.Records.Add(new BamlDefAttributeRecord { Value = "WpfApp.Views.MainWindow", NameId = 0 });
        doc.Records.Add(new BamlPresentationOptionsAttributeRecord { Value = "True", NameId = 1 });
        doc.Records.Add(new BamlLineNumberAndPositionRecord { LineNumber = 12, LinePosition = 4 });
        doc.Records.Add(new BamlLinePositionRecord { LinePosition = 8 });
        doc.Records.Add(new BamlNamedElementStartRecord { TypeId = 1, RuntimeName = "RootWindow" });
        doc.Records.Add(new BamlConnectionIdRecord { ConnectionId = 7 });
        doc.Records.Add(new BamlContentPropertyRecord { AttributeId = 3 });
        doc.Records.Add(new BamlPropertyRecord { AttributeId = 3, Value = "Hello" });
        doc.Records.Add(new BamlPropertyCustomRecord
        {
            AttributeId = 3,
            SerializerTypeId = unchecked((short)(BamlDocument.DependencyPropertyConverterId | BamlDocument.ValueTypeIdMask)),
            RawData = BamlPropertyCustomRecord.EncodeDependencyPropertyPayload(1, "CustomProp")
        });
        doc.Records.Add(new BamlPropertyStringReferenceRecord { AttributeId = 3, StringId = 1 });
        doc.Records.Add(new BamlPropertyTypeReferenceRecord { AttributeId = 3, TypeId = 1 });
        doc.Records.Add(new BamlPropertyWithExtensionRecord
        {
            AttributeId = 3,
            ExtensionTypeIdAndFlags = 602 | BamlPropertyWithExtensionRecord.StaticExtensionValueMask,
            ValueId = 3
        });
        doc.Records.Add(new BamlPropertyWithConverterRecord { AttributeId = 3, Value = "12", ConverterTypeId = 10 });
        doc.Records.Add(new BamlPropertyWithStaticResourceIdRecord { AttributeId = 3, StaticResourceId = 5 });
        doc.Records.Add(new BamlPropertyComplexStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1, Flags = 0x02 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlConstructorParameterTypeRecord { TypeId = 1 });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlLiteralContentRecord { Value = "raw", Reserved0 = 1, Reserved1 = 2 });
        doc.Records.Add(new BamlTextRecord { Value = "text" });
        doc.Records.Add(new BamlTextWithConverterRecord { Value = "123", ConverterTypeId = 4 });
        doc.Records.Add(new BamlTextWithIdRecord { ValueId = 1 });
        doc.Records.Add(new BamlRoutedEventRecord { AttributeId = 3, Value = "OnClicked" });
        doc.Records.Add(new BamlStaticResourceStartRecord { TypeId = 1, Flags = 0x01 });
        doc.Records.Add(new BamlOptimizedStaticResourceRecord { Flags = 0x03, ValueId = 1 });
        doc.Records.Add(new BamlStaticResourceIdRecord { StaticResourceId = 2 });
        doc.Records.Add(new BamlStaticResourceEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlPropertyComplexEndRecord());
        doc.Records.Add(new BamlPropertyArrayStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlPropertyArrayEndRecord());
        doc.Records.Add(new BamlPropertyIListStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlPropertyIListEndRecord());
        doc.Records.Add(new BamlPropertyIDictionaryStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlPropertyIDictionaryEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());

        var bytes = doc.Write();
        BamlDocument.TryRead(bytes, out var parsed, out var err).ShouldBeTrue(err);
        parsed.ShouldNotBeNull();
        parsed!.Records.Count.ShouldBe(doc.Records.Count);

        var roundtripped = parsed.Write();
        roundtripped.ShouldBe(bytes);

        // Verify AssemblyId masks off upper 0xF000 flag bits.
        var ti = parsed.Records.OfType<BamlTypeInfoRecord>().Single();
        ti.AssemblyId.ShouldBe((short)0);
        ti.Flags.ShouldBe(unchecked((short)0x8000));
    }

    [Theory]
    [InlineData(124)]   // payload = 126 -> total = 127 (1-byte varint)
    [InlineData(125)]   // payload = 127 -> total = 129 (2-byte varint)
    [InlineData(126)]   // payload = 128 -> total = 130 (2-byte varint)
    [InlineData(16379)] // payload = 16381 -> total = 16383 (2-byte varint)
    [InlineData(16380)] // payload = 16382 -> total = 16385 (3-byte varint)
    [InlineData(16382)] // payload = 16384 -> total = 16387 (3-byte varint)
    public void BamlDocument_VarintFramingBoundaries_RoundtripExact(int textLen)
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlTextRecord { Value = new string('A', textLen) });
        doc.Records.Add(new BamlDocumentEndRecord());

        var bytes = doc.Write();
        BamlDocument.TryRead(bytes, out var parsed, out var err).ShouldBeTrue(err);
        parsed.ShouldNotBeNull();
        parsed!.Records.OfType<BamlTextRecord>().Single().Value.Length.ShouldBe(textLen);
        parsed.Write().ShouldBe(bytes);
    }

    [Fact]
    public void BamlDocument_DeferableContentAndNestedBlocks_RecalculateOffsetsOnGrowAndShrink()
    {
        // Build outer deferred dictionary with 3 keys (DefAttributeKeyString, DefAttributeKeyType, KeyElementStart..End)
        // and a nested inner DeferableContentStart inside value 1.
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "key0" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 1, Value = "innerKey" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "App.LongTypeName" });

        var outerDefer = new BamlDeferableContentStartRecord();
        var outerKey0 = new BamlDefAttributeKeyStringRecord { ValueId = 0, Shared = true, SharedSet = true };
        var outerKey1 = new BamlDefAttributeKeyTypeRecord { TypeId = 1, Flags = 0, Shared = false, SharedSet = true };
        var outerKey2 = new BamlKeyElementStartRecord { TypeId = 1, Flags = 0, Shared = false, SharedSet = false };
        var outerKey2End = new BamlKeyElementEndRecord();

        var val0 = new BamlTextRecord { Value = "medium" };
        var val1Start = new BamlElementStartRecord { TypeId = 1 };
        var innerDefer = new BamlDeferableContentStartRecord();
        var innerKey0 = new BamlDefAttributeKeyStringRecord { ValueId = 1, Shared = false, SharedSet = false };
        var innerVal0 = new BamlTextRecord { Value = "inner-value" };
        var innerEnd = new BamlElementEndRecord();
        var val2 = new BamlTextRecord { Value = "tail-value" };
        var outerEnd = new BamlDocumentEndRecord();

        outerDefer.Keys.AddRange([outerKey0, outerKey1, outerKey2]);
        outerDefer.ValuesStartRecord = val0;
        outerKey0.TargetValueRecord = val0;
        outerKey1.TargetValueRecord = val1Start;
        outerKey2.TargetValueRecord = val2;
        outerDefer.EndBoundaryRecord = outerEnd;

        innerDefer.Keys.Add(innerKey0);
        innerDefer.ValuesStartRecord = innerVal0;
        innerKey0.TargetValueRecord = innerVal0;
        innerDefer.EndBoundaryRecord = innerEnd;

        doc.Records.AddRange(
        [
            outerDefer,
            outerKey0, outerKey1, outerKey2, outerKey2End,
            val0,
            val1Start, innerDefer, innerKey0, innerVal0, innerEnd,
            val2,
            outerEnd
        ]);

        var initialBytes = doc.Write();
        BamlDocument.TryRead(initialBytes, out var parsed, out var err).ShouldBeTrue(err);
        parsed.ShouldNotBeNull();

        // Grow both outer val0 and inner val0 across 128-byte varint boundary.
        parsed!.Records.OfType<BamlTextRecord>().First(r => r.Value == "medium").Value = new string('X', 200);
        parsed.Records.OfType<BamlTextRecord>().First(r => r.Value == "inner-value").Value = new string('Y', 160);
        var grownBytes = parsed.Write();
        BamlDocument.TryRead(grownBytes, out var reparsedGrown, out var grownErr).ShouldBeTrue(grownErr);
        reparsedGrown.ShouldNotBeNull();

        // Shrink both dramatically.
        reparsedGrown!.Records.OfType<BamlTextRecord>().First(r => r.Value.StartsWith("X", StringComparison.Ordinal)).Value = "a";
        reparsedGrown.Records.OfType<BamlTextRecord>().First(r => r.Value.StartsWith("Y", StringComparison.Ordinal)).Value = "b";
        var shrunkBytes = reparsedGrown.Write();
        BamlDocument.TryRead(shrunkBytes, out var reparsedShrunk, out var shrunkErr).ShouldBeTrue(shrunkErr);
        reparsedShrunk.ShouldNotBeNull();
        reparsedShrunk!.Write().ShouldBe(shrunkBytes);

        // Verify both outer & inner ValuePositions resolved to exact records.
        var defers = reparsedShrunk.Records.OfType<BamlDeferableContentStartRecord>().ToList();
        defers.Count.ShouldBe(2);
        ((BamlTextRecord)defers[0].Keys[0].TargetValueRecord!).Value.ShouldBe("a");
        defers[0].Keys[1].TargetValueRecord.ShouldBeOfType<BamlElementStartRecord>();
        ((BamlTextRecord)defers[0].Keys[2].TargetValueRecord!).Value.ShouldBe("tail-value");
        ((BamlTextRecord)defers[1].Keys[0].TargetValueRecord!).Value.ShouldBe("b");
    }

    [Fact]
    public void BamlDocument_TryRead_FailsClosed_OnMisalignedDeferredOffsetsOrUnknownRecord()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        var defer = new BamlDeferableContentStartRecord();
        var key = new BamlDefAttributeKeyStringRecord { ValueId = 0 };
        var val = new BamlTextRecord { Value = "hello world" };
        var end = new BamlDocumentEndRecord();
        defer.Keys.Add(key);
        defer.ValuesStartRecord = val;
        defer.EndBoundaryRecord = end;
        key.TargetValueRecord = val;
        doc.Records.AddRange([new BamlStringInfoRecord { StringId = 0, Value = "k" }, defer, key, val, end]);

        var valid = doc.Write();

        // Corrupt DeferableContentStart.ContentSize (right after DocumentStart (7B) + StringInfo (5B) + opcode (1B) = 13).
        var corruptDefer = (byte[])valid.Clone();
        var deferOpcodeIndex = Array.IndexOf(corruptDefer, (byte)BamlRecordType.DeferableContentStart, 20);
        BinaryPrimitives.WriteInt32LittleEndian(corruptDefer.AsSpan(deferOpcodeIndex + 1, 4), 2);
        BamlDocument.TryRead(corruptDefer, out _, out _).ShouldBeFalse();

        // Unknown record opcode 0x1A.
        var unknownBytes = new byte[] { 12, 0, 0, 0 }
            .Concat(Encoding.Unicode.GetBytes("MSBAML"))
            .Concat(new byte[12])
            .Concat(new byte[] { 0x1A, 0x02 })
            .ToArray();
        BamlDocument.TryRead(unknownBytes, out _, out _).ShouldBeFalse();
        var warnings = new List<string>();
        var untouched = XamlResourceRewriter.RewriteBaml(unknownBytes, "App", new XamlRenameMap(), null, warnings, out var modified);
        modified.ShouldBeFalse();
        untouched.ShouldBeSameAs(unknownBytes);
        warnings.Count.ShouldBe(1);
    }

    [Fact]
    public void RewriteBaml_ClonesSharedStringInfo_PreservesMasksAndFlags_AndDisambiguatesAssemblies()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "App, Version=1.0.0.0" });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 1, AssemblyFullName = "ExternalLib, Version=1.0.0.0" });
        doc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "local", XmlNamespace = "clr-namespace:App.Models;assembly=App", AssemblyIds = [0] });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = unchecked((short)0x4000), TypeFullName = "App.Views.MainWindow" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 1, TypeFullName = "App.Views.MainWindow" }); // Same name in ExternalLib!
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 3, AssemblyIdAndFlags = 0, TypeFullName = "App.Models.ItemViewModel" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = 1, AttributeUsage = 0, Name = "Title" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 2, OwnerTypeId = -1, AttributeUsage = 0, Name = "Text" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 3, OwnerTypeId = -2, AttributeUsage = 0, Name = "DataType" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 4, OwnerTypeId = -3, AttributeUsage = 0, Name = "TargetType" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 5, OwnerTypeId = 1, AttributeUsage = 3, Name = "Name" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "Class" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 1, Value = "{Binding Title}" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 2, Value = "local:ItemViewModel" });
        doc.Records.Add(new BamlDefAttributeRecord { Value = "App.Views.MainWindow", NameId = 0 });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlPropertyRecord { AttributeId = 5, Value = "MyWindow" }); // RuntimeName must stay untouched!
        doc.Records.Add(new BamlPropertyWithExtensionRecord
        {
            AttributeId = 3,
            ExtensionTypeIdAndFlags = 691 | BamlPropertyWithExtensionRecord.TypeExtensionValueMask,
            ValueId = 3
        });
        doc.Records.Add(new BamlPropertyWithExtensionRecord
        {
            AttributeId = 4,
            ExtensionTypeIdAndFlags = 691 | BamlPropertyWithExtensionRecord.StaticExtensionValueMask,
            ValueId = 1
        });
        // Shared StringId 1 used both as a Binding property string reference and a literal UI TextWithId (wait: literal uses another attr? Here binding vs literal via PropertyStringReference on DataContext-bearing element).
        doc.Records.Add(new BamlPropertyStringReferenceRecord { AttributeId = 2, StringId = 1 });
        doc.Records.Add(new BamlTextWithIdRecord { ValueId = 1 });
        doc.Records.Add(new BamlPropertyCustomRecord
        {
            AttributeId = 1,
            SerializerTypeId = unchecked((short)(BamlDocument.DependencyPropertyConverterId | BamlDocument.ValueTypeIdMask)),
            RawData = BamlPropertyCustomRecord.EncodeDependencyPropertyPayload(1, "Title")
        });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());

        var map = new XamlRenameMap();
        map.TypeRenames[("App", "App.Views.MainWindow")] = "N0.A";
        map.TypeRenames[("App", "App.Models.ItemViewModel")] = "N1.B";
        map.NamespaceRenames[("App", "App.Models")] = "N1";
        map.PropertyRenames[("App", "App.Views.MainWindow", "Title")] = "P0";
        map.PropertyRenames[("App", "App.Models.ItemViewModel", "Title")] = "Q0";

        var warnings = new List<string>();
        var rewritten = XamlResourceRewriter.RewriteBaml(doc.Write(), "App", map, plan: null, warnings, out var modified);

        modified.ShouldBeTrue();
        warnings.ShouldBeEmpty();
        BamlDocument.TryRead(rewritten, out var outDoc, out var err).ShouldBeTrue(err);
        outDoc.ShouldNotBeNull();

        var typeInfos = outDoc!.Records.OfType<BamlTypeInfoRecord>().ToList();
        typeInfos[0].TypeFullName.ShouldBe("N0.A");
        typeInfos[0].Flags.ShouldBe(unchecked((short)0x4000)); // Upper flag preserved!
        typeInfos[1].TypeFullName.ShouldBe("App.Views.MainWindow"); // ExternalLib untouched!
        typeInfos[2].TypeFullName.ShouldBe("N1.B");

        outDoc.Records.OfType<BamlXmlnsPropertyRecord>().Single().XmlNamespace.ShouldBe("clr-namespace:N1;assembly=App");
        outDoc.Records.OfType<BamlDefAttributeRecord>().Single().Value.ShouldBe("N0.A");
        outDoc.Records.OfType<BamlPropertyRecord>().Single().Value.ShouldBe("MyWindow");

        // PropertyWithExtension masks preserved.
        var exts = outDoc.Records.OfType<BamlPropertyWithExtensionRecord>().ToList();
        exts[0].ExtensionTypeIdAndFlags.ShouldBe((short)(691 | BamlPropertyWithExtensionRecord.TypeExtensionValueMask));
        exts[1].ExtensionTypeIdAndFlags.ShouldBe((short)(691 | BamlPropertyWithExtensionRecord.StaticExtensionValueMask));

        // Shared StringInfo was cloned: PropertyStringReference got "{Binding Q0}", while TextWithId still sees "{Binding Title}"!
        var outStrings = outDoc.Records.OfType<BamlStringInfoRecord>().ToDictionary(s => s.StringId, s => s.Value);
        var bindingRef = outDoc.Records.OfType<BamlPropertyStringReferenceRecord>().Single();
        var literalRef = outDoc.Records.OfType<BamlTextWithIdRecord>().Single();
        bindingRef.StringId.ShouldNotBe(literalRef.ValueId);
        outStrings[bindingRef.StringId].ShouldBe("{Binding Q0}");
        outStrings[literalRef.ValueId].ShouldBe("{Binding Title}");

        // Custom DependencyProperty payload updated.
        var custom = outDoc.Records.OfType<BamlPropertyCustomRecord>().Single();
        custom.TryDecodeDependencyPropertyPayload(out var ownerId, out var dpName).ShouldBeTrue();
        ownerId.ShouldBe((short)1);
        dpName.ShouldBe("P0");
    }

    #endregion

    #region GResources, Embedded XAML & XmlnsDefinitionAttribute

    [Fact]
    public void RewriteGResources_PreservesNonBamlAndCustomBinaryEntries_WithoutBinaryFormatter()
    {
        var module = new ModuleDefUser("WpfApp.dll");
        new AssemblyDefUser("WpfApp").Modules.Add(module);

        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "WpfApp, Version=1.0.0.0" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "WpfApp.MainWindow" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());
        var bamlBytes = doc.Write();

        byte[] customRaw = [0xDE, 0xAD, 0xBE, 0xEF];
        byte[] gBytes;
        using (var ms = new MemoryStream())
        {
            using (var writer = new ResourceWriter(ms))
            {
                writer.AddResource("mainwindow.baml", new MemoryStream(bamlBytes));
                writer.AddResource("logo.png", new MemoryStream([1, 2, 3]));
                writer.AddResourceData("custom/unresolvable.bin", "NonExistent.Type, MissingAssembly", customRaw);
                writer.Generate();
            }

            gBytes = ms.ToArray();
        }

        module.Resources.Add(new EmbeddedResource("WpfApp.g.resources", gBytes, ManifestResourceAttributes.Public));

        var map = new XamlRenameMap();
        map.TypeRenames[("WpfApp", "WpfApp.MainWindow")] = "N0.A";
        var warnings = new List<string>();

        var count = XamlResourceRewriter.RewriteGResources(module, map, warnings);
        count.ShouldBe(1);
        warnings.ShouldBeEmpty();

        var updated = ((EmbeddedResource)module.Resources[0]).CreateReader().ToArray();
        using var readMs = new MemoryStream(updated, writable: false);
        using var reader = new ResourceReader(readMs);

        reader.GetResourceData("custom/unresolvable.bin", out var customType, out var customOut);
        customType.ShouldBe("NonExistent.Type, MissingAssembly");
        customOut.ShouldBe(customRaw);

        reader.GetResourceData("logo.png", out _, out var logoOut);
        logoOut.AsSpan(4).ToArray().ShouldBe(new byte[] { 1, 2, 3 });

        reader.GetResourceData("mainwindow.baml", out _, out var bamlOut);
        var bamlLen = BinaryPrimitives.ReadInt32LittleEndian(bamlOut);
        BamlDocument.TryRead(bamlOut.AsSpan(4, bamlLen), out var parsed, out var err).ShouldBeTrue(err);
        parsed!.Records.OfType<BamlTypeInfoRecord>().Single().TypeFullName.ShouldBe("N0.A");
    }

    [Fact]
    public void RewriteEmbeddedXamlResources_RewritesConstructs_PreservesEscapedBraces_AndRejectsDtd()
    {
        var module = new ModuleDefUser("WpfApp.dll");
        new AssemblyDefUser("WpfApp").Modules.Add(module);

        const string xaml = """
            <local:MainWindow
                xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                xmlns:local="clr-namespace:WpfApp.Views;assembly=WpfApp"
                xmlns:vm="clr-namespace:WpfApp.Vm;assembly=WpfApp"
                x:Class="WpfApp.Views.MainWindow"
                x:Name="WinRoot"
                Title="{}{NotAMarkupExtension}"
                local:MainWindow.AccentBrush="{x:Static local:Palette.Primary}"
                Click="OnSubmit">
                <local:MainWindow.Resources>
                    <Style TargetType="{x:Type local:MainWindow}" />
                    <DataTemplate DataType="{x:Type vm:OrderVm}">
                        <TextBlock Text="{Binding Total}" />
                    </DataTemplate>
                </local:MainWindow.Resources>
            </local:MainWindow>
            """;

        const string dtdXaml = """
            <!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">&xxe;</Window>
            """;

        module.Resources.Add(new EmbeddedResource("WpfApp.MainWindow.xaml", Encoding.UTF8.GetBytes(xaml), ManifestResourceAttributes.Public));
        module.Resources.Add(new EmbeddedResource("WpfApp.Bad.xaml", Encoding.UTF8.GetBytes(dtdXaml), ManifestResourceAttributes.Public));

        var map = new XamlRenameMap();
        map.NamespaceRenames[("WpfApp", "WpfApp.Views")] = "N0";
        map.NamespaceRenames[("WpfApp", "WpfApp.Vm")] = "N1";
        map.TypeRenames[("WpfApp", "WpfApp.Views.MainWindow")] = "N0.A";
        map.TypeRenames[("WpfApp", "WpfApp.Views.Palette")] = "N0.P";
        map.TypeRenames[("WpfApp", "WpfApp.Vm.OrderVm")] = "N1.V";
        map.PropertyRenames[("WpfApp", "WpfApp.Views.MainWindow", "AccentBrush")] = "PropA";
        map.FieldRenames[("WpfApp", "WpfApp.Views.Palette", "Primary")] = "FldP";
        map.MethodRenames[("WpfApp", "WpfApp.Views.MainWindow", "OnSubmit")] = "M0";
        map.PropertyRenames[("WpfApp", "WpfApp.Vm.OrderVm", "Total")] = "Tot0";

        var warnings = new List<string>();
        var count = XamlResourceRewriter.RewriteEmbeddedXamlResources(module, map, warnings);

        count.ShouldBe(1);
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldContain("Bad.xaml");

        var outXaml = Encoding.UTF8.GetString(((EmbeddedResource)module.Resources[0]).CreateReader().ToArray());
        outXaml.ShouldContain("clr-namespace:N0;assembly=WpfApp");
        outXaml.ShouldContain("clr-namespace:N1;assembly=WpfApp");
        outXaml.ShouldContain("x:Class=\"N0.A\"");
        outXaml.ShouldContain("x:Name=\"WinRoot\"");
        outXaml.ShouldContain("Title=\"{}{NotAMarkupExtension}\"");
        outXaml.ShouldContain("local:A.PropA=\"{x:Static local:P.FldP}\"");
        outXaml.ShouldContain("Click=\"M0\"");
        outXaml.ShouldContain("<local:A.Resources>");
        outXaml.ShouldContain("TargetType=\"{x:Type local:A}\"");
        outXaml.ShouldContain("DataType=\"{x:Type vm:V}\"");
        outXaml.ShouldContain("{Binding Tot0}");

        // DTD resource left untouched.
        Encoding.UTF8.GetString(((EmbeddedResource)module.Resources[1]).CreateReader().ToArray()).ShouldBe(dtdXaml);
    }

    [Fact]
    public void RewriteXmlnsDefinitionAttributes_UpdatesRenamedClrNamespace()
    {
        var module = new ModuleDefUser("WpfLib.dll");
        var asm = new AssemblyDefUser("WpfLib");
        asm.Modules.Add(module);

        var attrType = new TypeRefUser(module, "System.Windows.Markup", "XmlnsDefinitionAttribute", module.CorLibTypes.AssemblyRef);
        var ctor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String, module.CorLibTypes.String),
            attrType);
        var ca = new CustomAttribute(ctor);
        ca.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.String, new UTF8String("http://schemas.example.com/wpf")));
        ca.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.String, new UTF8String("WpfLib.Controls")));
        asm.CustomAttributes.Add(ca);

        var map = new XamlRenameMap();
        map.NamespaceRenames[("WpfLib", "WpfLib.Controls")] = "N0";

        var updated = XamlResourceRewriter.RewriteXmlnsDefinitionAttributes(module, map);
        updated.ShouldBe(1);
        ((UTF8String)ca.ConstructorArguments[1].Value).String.ShouldBe("N0");
    }

    #endregion

    #region XamlIlStringSync

    [Fact]
    public void XamlIlStringSync_ProtectsRewritesAndCollectsDataContexts()
    {
        var module = new ModuleDefUser("WpfApp.dll");
        new AssemblyDefUser("WpfApp").Modules.Add(module);

        var vmType = new TypeDefUser("WpfApp.Vm", "MainViewModel", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(vmType);
        var vmCtor = new MethodDefUser(".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        vmCtor.Body = new CilBody();
        vmCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        vmType.Methods.Add(vmCtor);

        var ctrlType = new TypeDefUser("WpfApp.Views", "MainWindow", module.CorLibTypes.Object.TypeDefOrRef);
        ctrlType.Interfaces.Add(new InterfaceImplUser(new TypeRefUser(module, "System.Windows.Markup", "IComponentConnector")));
        module.Types.Add(ctrlType);

        // .ctor assigns DataContext = vm (via local variable).
        var ctor = new MethodDefUser(".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var vmLocal = new Local(vmType.ToTypeSig());
        ctor.Body = new CilBody();
        ctor.Body.Variables.Add(vmLocal);
        var setDcRef = new MemberRefUser(module, "set_DataContext", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Object), ctrlType);
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, vmCtor));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vmLocal));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vmLocal));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, setDcRef));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        ctrlType.Methods.Add(ctor);

        // DependencyProperty.Register + EventManager.RegisterRoutedEvent + PropertyChangedEventArgs + [CallerMemberName]
        var dpType = new TypeRefUser(module, "System.Windows", "DependencyProperty");
        var dpReg = new MemberRefUser(
            module, "Register",
            MethodSig.CreateStatic(module.CorLibTypes.Object, module.CorLibTypes.String, module.CorLibTypes.Object, module.CorLibTypes.Object),
            dpType);

        var emType = new TypeRefUser(module, "System.Windows", "EventManager");
        var emReg = new MemberRefUser(
            module, "RegisterRoutedEvent",
            MethodSig.CreateStatic(module.CorLibTypes.Object, module.CorLibTypes.String, module.CorLibTypes.Int32, module.CorLibTypes.Object, module.CorLibTypes.Object),
            emType);

        var pceaType = new TypeRefUser(module, "System.ComponentModel", "PropertyChangedEventArgs");
        var pceaCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), pceaType);

        var callerAttrRef = new TypeRefUser(module, "System.Runtime.CompilerServices", "CallerMemberNameAttribute");
        var callerAttrCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), callerAttrRef);
        var notifyHelper = new MethodDefUser("OnPropertyChanged", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), MethodImplAttributes.IL, MethodAttributes.Private);
        var helperParam = new ParamDefUser("name", 1);
        helperParam.CustomAttributes.Add(new CustomAttribute(callerAttrCtor));
        notifyHelper.ParamDefs.Add(helperParam);
        notifyHelper.Body = new CilBody();
        notifyHelper.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        ctrlType.Methods.Add(notifyHelper);

        var setter = new MethodDefUser("set_Caption", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.SpecialName);
        setter.Body = new CilBody();
        var typeGetFromHandle = new MemberRefUser(module, "GetTypeFromHandle", MethodSig.CreateStatic(module.CorLibTypes.Object, module.CorLibTypes.Object), new TypeRefUser(module, "System", "Type"));
        var dpLdstr = Instruction.Create(OpCodes.Ldstr, "Caption");
        var evLdstr = Instruction.Create(OpCodes.Ldstr, "CaptionChanged");
        var pceaLdstr = Instruction.Create(OpCodes.Ldstr, "Caption");
        var callerLdstr = Instruction.Create(OpCodes.Ldstr, "Caption");

        setter.Body.Instructions.Add(dpLdstr);
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, module.CorLibTypes.String.TypeDefOrRef));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, typeGetFromHandle));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, ctrlType));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, typeGetFromHandle));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, dpReg));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        setter.Body.Instructions.Add(evLdstr);
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, module.CorLibTypes.Object.TypeDefOrRef));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, typeGetFromHandle));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, ctrlType));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, typeGetFromHandle));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, emReg));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        setter.Body.Instructions.Add(pceaLdstr);
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, pceaCtor));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        setter.Body.Instructions.Add(callerLdstr);
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Call, notifyHelper));
        setter.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        ctrlType.Methods.Add(setter);

        var captionProp = new PropertyDefUser("Caption", new PropertySig(true, module.CorLibTypes.String)) { SetMethod = setter };
        ctrlType.Properties.Add(captionProp);

        // Verify DataContext collection.
        var dcs = XamlIlStringSync.CollectCodeBehindDataContexts(module);
        dcs.ShouldContainKey("WpfApp.Views.MainWindow");
        dcs["WpfApp.Views.MainWindow"].ShouldContain("WpfApp.Vm.MainViewModel");

        // Verify protected instructions.
        var protectedSites = XamlIlStringSync.CollectProtectedStringInstructions(module);
        protectedSites.ShouldContain((setter, dpLdstr));
        protectedSites.ShouldContain((setter, evLdstr));
        protectedSites.ShouldContain((setter, pceaLdstr));
        protectedSites.ShouldContain((setter, callerLdstr));

        // Verify rewriting.
        var map = new XamlRenameMap();
        map.PropertyRenames[("WpfApp", "WpfApp.Views.MainWindow", "Caption")] = "P0";
        map.EventRenames[("WpfApp", "WpfApp.Views.MainWindow", "CaptionChanged")] = "E0";

        var rewritten = XamlIlStringSync.RewriteIlPropertyAndEventStrings(module, map);
        rewritten.ShouldBe(4);
        dpLdstr.Operand.ShouldBe("P0");
        evLdstr.Operand.ShouldBe("E0");
        pceaLdstr.Operand.ShouldBe("P0");
        callerLdstr.Operand.ShouldBe("P0");
    }

    [Fact]
    public void XamlRewritePlan_SeparatesRewritableAndFallbackTypes_AndStaticVsUnresolvedBindings()
    {
        var module = new ModuleDefUser("PlanApp.dll");
        new AssemblyDefUser("PlanApp").Modules.Add(module);

        var vmType = new TypeDefUser("PlanApp.Vm", "OrderVm", module.CorLibTypes.Object.TypeDefOrRef);
        vmType.Properties.Add(new PropertyDefUser("Total", new PropertySig(true, module.CorLibTypes.String)));
        module.Types.Add(vmType);

        var windowType = new TypeDefUser("PlanApp.Views", "MainWindow", module.CorLibTypes.Object.TypeDefOrRef);
        windowType.Interfaces.Add(new InterfaceImplUser(new TypeRefUser(module, "System.Windows.Markup", "IComponentConnector")));
        module.Types.Add(windowType);

        var goodDoc = new BamlDocument();
        goodDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        goodDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "PlanApp, Version=1.0.0.0" });
        goodDoc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "vm", XmlNamespace = "clr-namespace:PlanApp.Vm;assembly=PlanApp", AssemblyIds = [0] });
        goodDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "PlanApp.Views.MainWindow" });
        goodDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 0, TypeFullName = "PlanApp.Vm.OrderVm" });
        goodDoc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = -1, AttributeUsage = 0, Name = "DataType" });
        goodDoc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 2, OwnerTypeId = -2, AttributeUsage = 0, Name = "Text" });
        goodDoc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "Class" });
        goodDoc.Records.Add(new BamlDefAttributeRecord { Value = "PlanApp.Views.MainWindow", NameId = 0 });
        goodDoc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        goodDoc.Records.Add(new BamlPropertyTypeReferenceRecord { AttributeId = 1, TypeId = 2 });
        goodDoc.Records.Add(new BamlPropertyRecord { AttributeId = 2, Value = "{Binding Total}" });
        goodDoc.Records.Add(new BamlElementEndRecord());
        goodDoc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        goodDoc.Records.Add(new BamlPropertyRecord { AttributeId = 2, Value = "{Binding DynamicName}" });
        goodDoc.Records.Add(new BamlElementEndRecord());
        goodDoc.Records.Add(new BamlDocumentEndRecord());

        // Broken BAML with valid TypeInfo before unknown 0x1A record.
        byte[] badBaml;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            var sig = Encoding.Unicode.GetBytes("MSBAML");
            bw.Write(sig.Length);
            bw.Write(sig);
            bw.Write(new byte[12]);
            bw.Write((byte)0x01);
            bw.Write(false);
            bw.Write(-1);
            bw.Write(false);
            var payload = new byte[] { 1, 0, 0, 0 };
            var nameBytes = Encoding.UTF8.GetBytes("PlanApp.Legacy.BrokenView");
            var fullPayload = payload.Concat([(byte)nameBytes.Length]).Concat(nameBytes).ToArray();
            bw.Write((byte)0x1D);
            bw.Write((byte)(fullPayload.Length + 1));
            bw.Write(fullPayload);
            bw.Write((byte)0x1A);
            bw.Flush();
            badBaml = ms.ToArray();
        }

        byte[] gBytes;
        using (var ms = new MemoryStream())
        {
            using (var writer = new ResourceWriter(ms))
            {
                writer.AddResource("good.baml", new MemoryStream(goodDoc.Write()));
                writer.AddResource("bad.baml", new MemoryStream(badBaml));
                writer.Generate();
            }

            gBytes = ms.ToArray();
        }

        module.Resources.Add(new EmbeddedResource("PlanApp.g.resources", gBytes, ManifestResourceAttributes.Public));

        var warnings = new List<string>();
        var plan = XamlRewritePlan.AnalyzeModule(module, warnings);

        plan.RewritableTypes.ShouldContain("PlanApp.Views.MainWindow");
        plan.RewritableTypes.ShouldContain("PlanApp.Vm.OrderVm");
        plan.FallbackPreservedTypes.ShouldContain("PlanApp.Legacy.BrokenView");
        plan.RenamableBindingProperties.ShouldContain(("PlanApp.Vm.OrderVm", "Total"));
        plan.PreservedUnresolvedBindingPaths.ShouldContain("DynamicName");
        warnings.Count.ShouldBe(1);
    }

    #endregion

    #region Review-Fix Regressions (Issues #1-#5, #7, #9, #10)

    [Fact]
    public void BamlDocument_DeferredDictionaryWithStaticResourceRecordsInKeyTable_RoundtripsOnGrowAndShrink()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "key0" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 1, Value = "key1" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 2, Value = "key2" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "App.Dummy" });

        var defer = new BamlDeferableContentStartRecord();
        var k0 = new BamlDefAttributeKeyStringRecord { ValueId = 0 };
        var k1 = new BamlDefAttributeKeyStringRecord { ValueId = 1 };
        var optSr = new BamlOptimizedStaticResourceRecord { Flags = 0, ValueId = 0 };
        var srStart = new BamlStaticResourceStartRecord { TypeId = 1, Flags = 0 };
        var srInner = new BamlOptimizedStaticResourceRecord { Flags = 0, ValueId = 1 };
        var srEnd = new BamlStaticResourceEndRecord();
        var k2 = new BamlDefAttributeKeyStringRecord { ValueId = 2 };

        var v0 = new BamlTextRecord { Value = "initial-val0" };
        var v1 = new BamlTextRecord { Value = "initial-val1" };
        var v2 = new BamlTextRecord { Value = "tail-val2" };
        var end = new BamlDocumentEndRecord();

        defer.Keys.AddRange([k0, k1, k2]);
        defer.ValuesStartRecord = v0;
        k0.TargetValueRecord = v0;
        k1.TargetValueRecord = v1;
        k2.TargetValueRecord = v2;
        defer.EndBoundaryRecord = end;

        doc.Records.AddRange([defer, k0, k1, optSr, srStart, srInner, srEnd, k2, v0, v1, v2, end]);

        var bytes = doc.Write();
        BamlDocument.TryRead(bytes, out var parsed, out var err).ShouldBeTrue(err);
        parsed.ShouldNotBeNull();

        // Grow v0 and v1 across 128B varint boundary, then shrink.
        parsed!.Records.OfType<BamlTextRecord>().First(r => r.Value == "initial-val0").Value = new string('G', 180);
        parsed.Records.OfType<BamlTextRecord>().First(r => r.Value == "initial-val1").Value = new string('H', 160);
        var grown = parsed.Write();
        BamlDocument.TryRead(grown, out var reparsedGrown, out var grownErr).ShouldBeTrue(grownErr);
        var grownDefer = reparsedGrown!.Records.OfType<BamlDeferableContentStartRecord>().Single();
        ((BamlTextRecord)grownDefer.Keys[2].TargetValueRecord!).Value.ShouldBe("tail-val2");

        reparsedGrown.Records.OfType<BamlTextRecord>().First(r => r.Value.StartsWith("G", StringComparison.Ordinal)).Value = "x";
        reparsedGrown.Records.OfType<BamlTextRecord>().First(r => r.Value.StartsWith("H", StringComparison.Ordinal)).Value = "y";
        var shrunk = reparsedGrown.Write();
        BamlDocument.TryRead(shrunk, out var reparsedShrunk, out var shrunkErr).ShouldBeTrue(shrunkErr);
        var shrunkDefer = reparsedShrunk!.Records.OfType<BamlDeferableContentStartRecord>().Single();
        ((BamlTextRecord)shrunkDefer.Keys[0].TargetValueRecord!).Value.ShouldBe("x");
        ((BamlTextRecord)shrunkDefer.Keys[1].TargetValueRecord!).Value.ShouldBe("y");
        ((BamlTextRecord)shrunkDefer.Keys[2].TargetValueRecord!).Value.ShouldBe("tail-val2");
    }

    [Fact]
    public void BamlDocument_ResolveDeferredBlocks_FailsClosedOnUnbalancedStaticResourceInKeyTable()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "k" });
        var defer = new BamlDeferableContentStartRecord();
        var k = new BamlDefAttributeKeyStringRecord { ValueId = 0 };
        var srStart = new BamlStaticResourceStartRecord { TypeId = 1 };
        var v = new BamlTextRecord { Value = "val" };
        var end = new BamlDocumentEndRecord();
        defer.Keys.Add(k);
        defer.ValuesStartRecord = v;
        defer.EndBoundaryRecord = end;
        k.TargetValueRecord = v;
        doc.Records.AddRange([defer, k, srStart, v, end]);

        var bytes = doc.Write();
        BamlDocument.TryRead(bytes, out _, out var err).ShouldBeFalse();
        err.ShouldNotBeNull();
        err.ShouldContain("StaticResourceStart/StaticResourceEnd");

        // Stray StaticResourceEnd inside KeyElementStart block.
        var doc2 = new BamlDocument();
        doc2.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        var defer2 = new BamlDeferableContentStartRecord();
        var ke = new BamlKeyElementStartRecord { TypeId = 1 };
        var strayEnd = new BamlStaticResourceEndRecord();
        var keEnd = new BamlKeyElementEndRecord();
        var v2 = new BamlTextRecord { Value = "val2" };
        var end2 = new BamlDocumentEndRecord();
        defer2.Keys.Add(ke);
        defer2.ValuesStartRecord = v2;
        defer2.EndBoundaryRecord = end2;
        ke.TargetValueRecord = v2;
        doc2.Records.AddRange([defer2, ke, strayEnd, keEnd, v2, end2]);

        var bytes2 = doc2.Write();
        BamlDocument.TryRead(bytes2, out _, out var err2).ShouldBeFalse();
        err2.ShouldNotBeNull();
        err2.ShouldContain("StaticResourceEnd");
    }

    [Fact]
    public void BamlDocument_CloneOrUpdateStringInfo_InsideDeferredBlock_InsertsAfterDocumentStartWithoutCorruptingOffsets()
    {
        var doc = new BamlDocument();
        var docStart = new BamlDocumentStartRecord { MaxAsyncRecords = -1 };
        var sharedStr = new BamlStringInfoRecord { StringId = 0, Value = "{Binding Title}" };
        var defer = new BamlDeferableContentStartRecord();
        var key0 = new BamlDefAttributeKeyStringRecord { ValueId = 0 };
        var val0 = new BamlPropertyStringReferenceRecord { AttributeId = -110, StringId = 0 };
        var val1 = new BamlTextRecord { Value = "after-val0" };
        var end = new BamlDocumentEndRecord();
        defer.Keys.Add(key0);
        defer.ValuesStartRecord = val0;
        defer.EndBoundaryRecord = end;
        key0.TargetValueRecord = val0;
        doc.Records.AddRange([docStart, sharedStr, defer, key0, val0, val1, end]);

        var initialBytes = doc.Write();
        BamlDocument.TryRead(initialBytes, out var parsed, out var err).ShouldBeTrue(err);
        var targetRef = parsed!.Records.OfType<BamlPropertyStringReferenceRecord>().Single();
        parsed.CloneOrUpdateStringInfo(0, "{Binding RenamedVeryLongPropertyName}", targetRef, out var newId).ShouldBeTrue();
        newId.ShouldNotBe((short)0);
        targetRef.StringId = newId;

        var startIdx = parsed.Records.FindIndex(r => r is BamlDocumentStartRecord);
        var cloned = parsed.Records[startIdx + 1].ShouldBeOfType<BamlStringInfoRecord>();
        cloned.StringId.ShouldBe(newId);
        cloned.Value.ShouldBe("{Binding RenamedVeryLongPropertyName}");

        var rewritten = parsed.Write();
        BamlDocument.TryRead(rewritten, out var reparsed, out var err2).ShouldBeTrue(err2);
        var reparsedDefer = reparsed!.Records.OfType<BamlDeferableContentStartRecord>().Single();
        reparsedDefer.ValuesStartRecord.ShouldBeOfType<BamlPropertyStringReferenceRecord>();
        reparsedDefer.Keys[0].TargetValueRecord.ShouldBeOfType<BamlPropertyStringReferenceRecord>();
    }

    [Fact]
    public void UntypedDataTemplate_DoesNotInheritWindowDataContext_InBamlAndEmbeddedXaml()
    {
        var module = new ModuleDefUser("TplApp.dll");
        new AssemblyDefUser("TplApp").Modules.Add(module);
        var vmType = new TypeDefUser("TplApp", "MainViewModel", module.CorLibTypes.Object.TypeDefOrRef);
        vmType.Properties.Add(new PropertyDefUser("Title", new PropertySig(true, module.CorLibTypes.String)));
        module.Types.Add(vmType);
        var winType = new TypeDefUser("TplApp", "MainWindow", module.CorLibTypes.Object.TypeDefOrRef);
        winType.Interfaces.Add(new InterfaceImplUser(new TypeRefUser(module, "System.Windows.Markup", "IComponentConnector")));
        module.Types.Add(winType);

        // BAML with Window DataContext=MainViewModel containing an untyped DataTemplate (TypeId -120) binding {Binding Title}.
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "TplApp" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "TplApp.MainWindow" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 0, TypeFullName = "TplApp.MainViewModel" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = -1, AttributeUsage = 0, Name = "DataType" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "Class" });
        doc.Records.Add(new BamlDefAttributeRecord { NameId = 0, Value = "TplApp.MainWindow" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlPropertyTypeReferenceRecord { AttributeId = 1, TypeId = 2 }); // DataContext = MainViewModel
        doc.Records.Add(new BamlElementStartRecord { TypeId = -120 }); // Untyped DataTemplate!
        doc.Records.Add(new BamlElementStartRecord { TypeId = -638 }); // TextBlock
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -110, Value = "{Binding Title}" });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlElementStartRecord { TypeId = -108 }); // Untyped ControlTemplate!
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -110, Value = "{Binding ControlTitle}" });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlElementStartRecord { TypeId = -271 }); // Untyped HierarchicalDataTemplate!
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -110, Value = "{Binding HierarchicalTitle}" });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());

        var gMs = new MemoryStream();
        using (var w = new ResourceWriter(gMs))
        {
            var raw = doc.Write();
            var wrapped = new byte[4 + raw.Length];
            BinaryPrimitives.WriteInt32LittleEndian(wrapped, raw.Length);
            Buffer.BlockCopy(raw, 0, wrapped, 4, raw.Length);
            w.AddResourceData("main.baml", "ResourceTypeCode.Stream", wrapped);
            w.Generate();
        }
        module.Resources.Add(new EmbeddedResource("TplApp.g.resources", gMs.ToArray()));

        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="clr-namespace:TplApp"
                    DataType="{x:Type local:MainViewModel}">
                <DataTemplate>
                    <TextBlock Text="{Binding Title}" />
                </DataTemplate>
            </Window>
            """;
        module.Resources.Add(new EmbeddedResource("TplApp.Main.xaml", Encoding.UTF8.GetBytes(xaml)));

        var plan = XamlRewritePlan.AnalyzeModule(module, []);
        plan.PreservedUnresolvedBindingPaths.ShouldContain("Title");
        plan.PreservedUnresolvedBindingPaths.ShouldContain("ControlTitle");
        plan.PreservedUnresolvedBindingPaths.ShouldContain("HierarchicalTitle");

        var map = new XamlRenameMap();
        map.PropertyRenames[("TplApp", "TplApp.MainViewModel", "Title")] = "P0";
        var warnings = new List<string>();
        var origBytes = doc.Write();
        var outBaml = XamlResourceRewriter.RewriteBaml(origBytes, "TplApp", map, plan, warnings, out var modified);
        modified.ShouldBeFalse();
        outBaml.ShouldBeSameAs(origBytes);

        var rewrittenXmlCount = XamlResourceRewriter.RewriteEmbeddedXamlResources(module, map, warnings, plan);
        rewrittenXmlCount.ShouldBe(0);
    }

    [Fact]
    public void ComboBox_KnownTypeId92_DoesNotResetWindowDataContext()
    {
        var module = new ModuleDefUser("ComboApp.dll");
        new AssemblyDefUser("ComboApp").Modules.Add(module);
        var vmType = new TypeDefUser("ComboApp", "MainViewModel", module.CorLibTypes.Object.TypeDefOrRef);
        vmType.Properties.Add(new PropertyDefUser("ComboTitle", new PropertySig(true, module.CorLibTypes.String)));
        module.Types.Add(vmType);
        var winType = new TypeDefUser("ComboApp", "MainWindow", module.CorLibTypes.Object.TypeDefOrRef);
        winType.Interfaces.Add(new InterfaceImplUser(new TypeRefUser(module, "System.Windows.Markup", "IComponentConnector")));
        module.Types.Add(winType);

        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "ComboApp" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "ComboApp.MainWindow" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 0, TypeFullName = "ComboApp.MainViewModel" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = -1, AttributeUsage = 0, Name = "DataType" });
        doc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "Class" });
        doc.Records.Add(new BamlDefAttributeRecord { NameId = 0, Value = "ComboApp.MainWindow" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlPropertyTypeReferenceRecord { AttributeId = 1, TypeId = 2 }); // DataContext = MainViewModel
        doc.Records.Add(new BamlElementStartRecord { TypeId = -92 }); // ComboBox (NOT ControlTemplate!)
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -110, Value = "{Binding ComboTitle}" });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());

        var gMs = new MemoryStream();
        using (var w = new ResourceWriter(gMs))
        {
            var raw = doc.Write();
            var wrapped = new byte[4 + raw.Length];
            BinaryPrimitives.WriteInt32LittleEndian(wrapped, raw.Length);
            Buffer.BlockCopy(raw, 0, wrapped, 4, raw.Length);
            w.AddResourceData("main.baml", "ResourceTypeCode.Stream", wrapped);
            w.Generate();
        }
        module.Resources.Add(new EmbeddedResource("ComboApp.g.resources", gMs.ToArray()));

        var plan = XamlRewritePlan.AnalyzeModule(module, []);
        plan.PreservedUnresolvedBindingPaths.ShouldNotContain("ComboTitle");
        plan.RenamableBindingProperties.ShouldContain(("ComboApp.MainViewModel", "ComboTitle"));

        var map = new XamlRenameMap();
        map.PropertyRenames[("ComboApp", "ComboApp.MainViewModel", "ComboTitle")] = "P1";
        var warnings = new List<string>();
        var outBaml = XamlResourceRewriter.RewriteBaml(doc.Write(), "ComboApp", map, plan, warnings, out var modified);
        modified.ShouldBeTrue();
        BamlDocument.TryRead(outBaml, out var reparsed, out var err).ShouldBeTrue(err);
        reparsed!.Records.OfType<BamlPropertyRecord>().Single().Value.ShouldBe("{Binding P1}");
    }

    [Fact]
    public void Binding_RelativeSourceAndExplicitSource_DoNotFallbackToDataContext_InBamlAndEmbeddedXaml()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "RsApp" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "RsApp.MainWindow" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 0, TypeFullName = "RsApp.MainViewModel" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 3, AssemblyIdAndFlags = 0, TypeFullName = "RsApp.CustomHost" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = -1, AttributeUsage = 0, Name = "DataType" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 2, OwnerTypeId = -20, AttributeUsage = 0, Name = "Source" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 3, OwnerTypeId = -20, AttributeUsage = 0, Name = "RelativeSource" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 4, OwnerTypeId = -516, AttributeUsage = 0, Name = "AncestorType" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 5, OwnerTypeId = -516, AttributeUsage = 0, Name = "Mode" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlPropertyTypeReferenceRecord { AttributeId = 1, TypeId = 2 }); // DC = MainViewModel
        doc.Records.Add(new BamlElementStartRecord { TypeId = 3 }); // CustomHost

        // 1. Source={StaticResource ...} -> must NOT rewrite Title to MainViewModel.Title.
        doc.Records.Add(new BamlElementStartRecord { TypeId = -20 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlTextRecord { Value = "Title" });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlPropertyWithStaticResourceIdRecord { AttributeId = 2, StaticResourceId = 1 });
        doc.Records.Add(new BamlElementEndRecord());

        // 2. RelativeSource Self -> must rewrite Title to CustomHost.Title ("HostP"), NOT MainViewModel.Title ("VmP").
        doc.Records.Add(new BamlElementStartRecord { TypeId = -20 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlTextRecord { Value = "Title" });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlPropertyComplexStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlElementStartRecord { TypeId = -516 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlTextRecord { Value = "Self" });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlPropertyComplexEndRecord());
        doc.Records.Add(new BamlElementEndRecord());

        // 3. RelativeSource FindAncestor AncestorType={x:Type Window} (-739) -> must stay "Title".
        doc.Records.Add(new BamlElementStartRecord { TypeId = -20 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlTextRecord { Value = "Title" });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlPropertyComplexStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlElementStartRecord { TypeId = -516 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlTextRecord { Value = "FindAncestor" });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlPropertyTypeReferenceRecord { AttributeId = 4, TypeId = -739 });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlPropertyComplexEndRecord());
        doc.Records.Add(new BamlElementEndRecord());

        // 4. RelativeSource TemplatedParent -> must stay "Title".
        doc.Records.Add(new BamlElementStartRecord { TypeId = -20 });
        doc.Records.Add(new BamlConstructorParametersStartRecord());
        doc.Records.Add(new BamlTextRecord { Value = "Title" });
        doc.Records.Add(new BamlConstructorParametersEndRecord());
        doc.Records.Add(new BamlPropertyComplexStartRecord { AttributeId = 3 });
        doc.Records.Add(new BamlElementStartRecord { TypeId = -516 });
        doc.Records.Add(new BamlPropertyRecord { AttributeId = 5, Value = "TemplatedParent" });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlPropertyComplexEndRecord());
        doc.Records.Add(new BamlElementEndRecord());

        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());

        var map = new XamlRenameMap();
        map.PropertyRenames[("RsApp", "RsApp.MainViewModel", "Title")] = "VmP";
        map.PropertyRenames[("RsApp", "RsApp.CustomHost", "Title")] = "HostP";

        var warnings = new List<string>();
        var outBytes = XamlResourceRewriter.RewriteBaml(doc.Write(), "RsApp", map, plan: null, warnings, out var modified);
        modified.ShouldBeTrue();
        BamlDocument.TryRead(outBytes, out var outDoc, out var err).ShouldBeTrue(err);
        var texts = outDoc!.Records.OfType<BamlTextRecord>()
            .Select(t => t.Value)
            .Where(v => v is "Title" or "VmP" or "HostP")
            .ToList();
        texts.ShouldBe(["Title", "HostP", "Title", "Title"]);

        // Embedded XAML: Source & TemplatedParent stay "Title"; Self rewrites to "HostP".
        var mod = new ModuleDefUser("RsApp.dll");
        new AssemblyDefUser("RsApp").Modules.Add(mod);
        const string xaml = """
            <local:CustomHost xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                              xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                              xmlns:local="clr-namespace:RsApp"
                              DataType="{x:Type local:MainViewModel}"
                              Tag="{Binding Title, Source={StaticResource Ext}}"
                              ToolTip="{Binding Title, RelativeSource={RelativeSource TemplatedParent}}"
                              Uid="{Binding Title, RelativeSource={RelativeSource Self}}" />
            """;
        mod.Resources.Add(new EmbeddedResource("RsApp.View.xaml", Encoding.UTF8.GetBytes(xaml)));
        XamlResourceRewriter.RewriteEmbeddedXamlResources(mod, map, warnings).ShouldBe(1);
        var outXml = Encoding.UTF8.GetString(((EmbeddedResource)mod.Resources[0]).CreateReader().ToArray());
        outXml.ShouldContain("Tag=\"{Binding Title, Source={StaticResource Ext}}\"");
        outXml.ShouldContain("ToolTip=\"{Binding Title, RelativeSource={RelativeSource TemplatedParent}}\"");
        outXml.ShouldContain("Uid=\"{Binding HostP, RelativeSource={RelativeSource Self}}\"");
    }

    [Fact]
    public void SplitBindingPathSegments_IgnoresDotsInsideIndexerBrackets()
    {
        var segs = XamlResourceRewriter.SplitBindingPathSegments("Dict[a.b].Name");
        segs.Count.ShouldBe(2);
        segs[0].PropertyName.ShouldBe("Dict");
        segs[0].IndexerSuffix.ShouldBe("[a.b]");
        segs[1].PropertyName.ShouldBe("Name");

        var attached = XamlResourceRewriter.SplitBindingPathSegments("(local:Helper.Map)[x.y].Value");
        attached.Count.ShouldBe(2);
        attached[0].IsAttached.ShouldBeTrue();
        attached[0].AttachedOwnerToken.ShouldBe("local:Helper");
        attached[0].PropertyName.ShouldBe("Map");
        attached[0].IndexerSuffix.ShouldBe("[x.y]");
        attached[1].PropertyName.ShouldBe("Value");
    }

    [Fact]
    public void RewriteBaml_AttributeInfo_RewritesStaticFieldForXStatic()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "FldApp" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "FldApp.AppConsts" });
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = 1, AttributeUsage = 0, Name = "BannerField" });
        doc.Records.Add(new BamlPropertyWithExtensionRecord
        {
            AttributeId = -110,
            ExtensionTypeIdAndFlags = 602 | BamlPropertyWithExtensionRecord.StaticExtensionValueMask,
            ValueId = 1
        });
        doc.Records.Add(new BamlDocumentEndRecord());

        var map = new XamlRenameMap();
        map.TypeRenames[("FldApp", "FldApp.AppConsts")] = "N0.C0";
        map.FieldRenames[("FldApp", "FldApp.AppConsts", "BannerField")] = "F0";

        var warnings = new List<string>();
        var outBytes = XamlResourceRewriter.RewriteBaml(doc.Write(), "FldApp", map, plan: null, warnings, out var modified);
        modified.ShouldBeTrue();
        BamlDocument.TryRead(outBytes, out var outDoc, out var err).ShouldBeTrue(err);
        outDoc!.Records.OfType<BamlAttributeInfoRecord>().Single().Name.ShouldBe("F0");
    }

    [Fact]
    public void BamlNegativeKnownAttributeAndStringIds_CollectNamedElements_AndRewriteMarkupExtensionsWithoutTouchingName()
    {
        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "NegApp" });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "NegApp.CustomControl" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        doc.Records.Add(new BamlDefAttributeRecord { NameId = -1, Value = "MyNamedCtrl" }); // Known string -1 = "Name"
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -54, Value = "MyOtherName" }); // Known attr -54 = FrameworkElement.Name
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -110, Value = "{Binding ElementName=MyNamedCtrl, Path=Label}" });
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlDocumentEndRecord());

        var strings = XamlResourceRewriter.CollectStringTable(doc);
        strings[-1].ShouldBe("Name");
        strings[-2].ShouldBe("Uid");

        var assemblies = XamlResourceRewriter.CollectAssemblyTable(doc);
        var types = XamlResourceRewriter.CollectTypeTable(doc, assemblies, "NegApp");
        var attrs = XamlResourceRewriter.CollectAttributeTable(doc);
        var named = XamlResourceRewriter.CollectNamedElementsFromBaml(doc, types, attrs, strings);
        named.ShouldContainKey("MyNamedCtrl");
        named.ShouldContainKey("MyOtherName");

        var map = new XamlRenameMap();
        map.PropertyRenames[("NegApp", "NegApp.CustomControl", "Label")] = "L0";
        var warnings = new List<string>();
        var outBytes = XamlResourceRewriter.RewriteBaml(doc.Write(), "NegApp", map, plan: null, warnings, out var modified);
        modified.ShouldBeTrue();
        BamlDocument.TryRead(outBytes, out var outDoc, out var err).ShouldBeTrue(err);

        outDoc!.Records.OfType<BamlDefAttributeRecord>().Single().Value.ShouldBe("MyNamedCtrl");
        var props = outDoc.Records.OfType<BamlPropertyRecord>().ToList();
        props[0].Value.ShouldBe("MyOtherName");
        props[1].Value.ShouldBe("{Binding ElementName=MyNamedCtrl, Path=L0}");
    }

    [Fact]
    public void MultiNamespaceXmlnsDefinition_ResolvesSecondNamespaceCandidate_InAnalysisAndRewrite()
    {
        var module = new ModuleDefUser("MultiLib.dll");
        new AssemblyDefUser("MultiLib").Modules.Add(module);
        var ctrl = new TypeDefUser("MultiLib.Controls", "Widget", module.CorLibTypes.Object.TypeDefOrRef);
        var vm = new TypeDefUser("MultiLib.ViewModels", "OrderVm", module.CorLibTypes.Object.TypeDefOrRef);
        vm.Properties.Add(new PropertyDefUser("Amount", new PropertySig(true, module.CorLibTypes.Int32)));
        module.Types.Add(ctrl);
        module.Types.Add(vm);

        var doc = new BamlDocument();
        doc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        doc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "MultiLib" });
        doc.Records.Add(new BamlPIMappingRecord { XmlNamespace = "http://schemas.multi/ui", ClrNamespace = "MultiLib.Controls", AssemblyId = 0 });
        doc.Records.Add(new BamlPIMappingRecord { XmlNamespace = "http://schemas.multi/ui", ClrNamespace = "MultiLib.ViewModels", AssemblyId = 0 });
        doc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "ui", XmlNamespace = "http://schemas.multi/ui", AssemblyIds = [0] });
        doc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "MultiLib.Controls.Widget" });
        doc.Records.Add(new BamlElementStartRecord { TypeId = -120 }); // DataTemplate
        doc.Records.Add(new BamlPropertyRecord { AttributeId = -110, Value = "{Binding Amount}" });
        doc.Records.Add(new BamlPropertyComplexStartRecord { AttributeId = 1 });
        doc.Records.Add(new BamlTextRecord { Value = "ui:OrderVm" });
        doc.Records.Add(new BamlPropertyComplexEndRecord());
        doc.Records.Add(new BamlElementEndRecord());
        doc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = -120, AttributeUsage = 0, Name = "DataType" });
        doc.Records.Add(new BamlDocumentEndRecord());

        // Test embedded XAML using ui prefix via Baml PIMapping resolution + TryResolveTypeReference directly.
        var assemblies = XamlResourceRewriter.CollectAssemblyTable(doc);
        var prefixMap = XamlResourceRewriter.CollectBamlPrefixMap(doc, assemblies, "MultiLib");
        XamlResourceRewriter.TryResolveTypeReference(
            "ui:OrderVm", "MultiLib", prefixMap, out var asm, out var fullName,
            (a, f) => a == "MultiLib" && f == "MultiLib.ViewModels.OrderVm").ShouldBeTrue();
        asm.ShouldBe("MultiLib");
        fullName.ShouldBe("MultiLib.ViewModels.OrderVm");

        var map = new XamlRenameMap();
        map.TypeRenames[("MultiLib", "MultiLib.ViewModels.OrderVm")] = "N1.O0";
        map.PropertyRenames[("MultiLib", "MultiLib.ViewModels.OrderVm", "Amount")] = "P0";

        // Verify TryExtractTypeArg with map.ContainsKnownType finds the 2nd namespace target.
        XamlResourceRewriter.TryExtractTypeArg(
            "{x:Type ui:OrderVm}", "MultiLib", prefixMap, out var rAsm, out var rFull, map.ContainsKnownType).ShouldBeTrue();
        rAsm.ShouldBe("MultiLib");
        rFull.ShouldBe("MultiLib.ViewModels.OrderVm");
    }

    [Fact]
    public void XamlIlStringSync_DependentPropertyAndMethodCallerMemberName_AndShuffledLocalTracking()
    {
        var module = new ModuleDefUser("SyncApp.dll");
        new AssemblyDefUser("SyncApp").Modules.Add(module);

        var inpcRef = new TypeRefUser(module, "System.ComponentModel", "INotifyPropertyChanged");
        var cmnAttrRef = new TypeRefUser(module, "System.Runtime.CompilerServices", "CallerMemberNameAttribute");
        var cmnCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), cmnAttrRef);

        var vmType = new TypeDefUser("SyncApp", "ItemVm", module.CorLibTypes.Object.TypeDefOrRef);
        vmType.Interfaces.Add(new InterfaceImplUser(inpcRef));
        module.Types.Add(vmType);
        var vmCtor = new MethodDefUser(".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        vmCtor.Body = new CilBody();
        vmCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        vmType.Methods.Add(vmCtor);

        var notify = new MethodDefUser("OnPropertyChanged", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), MethodAttributes.Family);
        var p = new ParamDefUser("name", 1);
        p.CustomAttributes.Add(new CustomAttribute(cmnCtor));
        notify.ParamDefs.Add(p);
        notify.Body = new CilBody();
        notify.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        vmType.Methods.Add(notify);

        vmType.Properties.Add(new PropertyDefUser("FirstName", new PropertySig(true, module.CorLibTypes.String)));
        vmType.Properties.Add(new PropertyDefUser("FullName", new PropertySig(true, module.CorLibTypes.String)));
        vmType.Properties.Add(new PropertyDefUser("Count", new PropertySig(true, module.CorLibTypes.Int32)));

        // Dependent property notification inside set_FirstName (OnPropertyChanged("FullName")) + empty string untouched.
        var setFirst = new MethodDefUser("set_FirstName", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName);
        setFirst.Body = new CilBody();
        var depLdstr = Instruction.Create(OpCodes.Ldstr, "FullName");
        var emptyLdstr = Instruction.Create(OpCodes.Ldstr, "");
        setFirst.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        setFirst.Body.Instructions.Add(depLdstr);
        setFirst.Body.Instructions.Add(Instruction.Create(OpCodes.Call, notify));
        setFirst.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        setFirst.Body.Instructions.Add(emptyLdstr);
        setFirst.Body.Instructions.Add(Instruction.Create(OpCodes.Call, notify));
        setFirst.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        vmType.Properties[0].SetMethod = setFirst;
        vmType.Methods.Add(setFirst);

        // Method Reset() with shuffled local: ldloc; call notify appears BEFORE ldstr "Count"; stloc!
        var reset = new MethodDefUser("Reset", MethodSig.CreateInstance(module.CorLibTypes.Void), MethodAttributes.Public);
        reset.Body = new CilBody();
        var strLocal = new Local(module.CorLibTypes.String);
        reset.Body.Variables.Add(strLocal);
        var lblUse = Instruction.Create(OpCodes.Ldarg_0);
        var lblDef = Instruction.Create(OpCodes.Ldstr, "Count");
        var lblEnd = Instruction.Create(OpCodes.Ret);
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Br, lblDef));
        reset.Body.Instructions.Add(lblUse);
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, strLocal));
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Call, notify));
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Br, lblEnd));
        reset.Body.Instructions.Add(lblDef);
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Stloc, strLocal));
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Br, lblUse));
        reset.Body.Instructions.Add(lblEnd);
        vmType.Methods.Add(reset);

        // View with shuffled DataContext local: ldloc vm; callvirt set_DataContext appears BEFORE newobj ItemVm; stloc vm!
        var winType = new TypeDefUser("SyncApp", "View", module.CorLibTypes.Object.TypeDefOrRef);
        winType.Interfaces.Add(new InterfaceImplUser(new TypeRefUser(module, "System.Windows.Markup", "IComponentConnector")));
        module.Types.Add(winType);
        var winCtor = new MethodDefUser(".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        winCtor.Body = new CilBody();
        var vmLocal = new Local(vmType.ToTypeSig());
        winCtor.Body.Variables.Add(vmLocal);
        var setDc = new MemberRefUser(module, "set_DataContext", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Object), winType);
        var dcUse = Instruction.Create(OpCodes.Ldarg_0);
        var dcDef = Instruction.Create(OpCodes.Newobj, vmCtor);
        var dcEnd = Instruction.Create(OpCodes.Ret);
        winCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Br, dcDef));
        winCtor.Body.Instructions.Add(dcUse);
        winCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vmLocal));
        winCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, setDc));
        winCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Br, dcEnd));
        winCtor.Body.Instructions.Add(dcDef);
        winCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vmLocal));
        winCtor.Body.Instructions.Add(Instruction.Create(OpCodes.Br, dcUse));
        winCtor.Body.Instructions.Add(dcEnd);
        winType.Methods.Add(winCtor);

        var dcs = XamlIlStringSync.CollectCodeBehindDataContexts(module);
        dcs["SyncApp.View"].ShouldContain("SyncApp.ItemVm");

        var protectedSites = XamlIlStringSync.CollectProtectedStringInstructions(module);
        protectedSites.ShouldContain((setFirst, depLdstr));
        protectedSites.ShouldContain((reset, lblDef));
        protectedSites.ShouldNotContain((setFirst, emptyLdstr));

        var map = new XamlRenameMap();
        map.PropertyRenames[("SyncApp", "SyncApp.ItemVm", "FullName")] = "PFull";
        map.PropertyRenames[("SyncApp", "SyncApp.ItemVm", "Count")] = "PCnt";
        XamlIlStringSync.RewriteIlPropertyAndEventStrings(module, map).ShouldBe(2);
        depLdstr.Operand.ShouldBe("PFull");
        lblDef.Operand.ShouldBe("PCnt");
        emptyLdstr.Operand.ShouldBe("");
    }

    #endregion

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate '{relativePath}' above '{AppContext.BaseDirectory}'.");
    }
}
