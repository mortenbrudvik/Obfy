using System.Buffers.Binary;
using System.Globalization;
using System.Resources;
using System.Text;
using System.Xml.Linq;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class Wave10XamlPipelineTests
{
    [Fact]
    public async Task SymbolRenaming_RewriteXamlFalse_PreservesBamlTypesAndMembers_WhileTrueRewritesBoth()
    {
        var preserveBytes = BuildSyntheticWpfModuleBytes("SynthWpfApp");
        var rewriteBytes = BuildSyntheticWpfModuleBytes("SynthWpfApp");

        // RewriteXaml = false, PreserveXaml = true -> original names preserved.
        using (var mod = ModuleDefMD.Load(preserveBytes))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                SymbolRenaming =
                {
                    Enabled = true,
                    PreserveXaml = true,
                    RewriteXaml = false,
                    PreservePublicApi = false,
                    Mode = NamingMode.Sequential
                }
            };
            var ctx = PipelineContext.ForAssembly(mod, settings);
            var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
            var res = await renamer.ObfuscateAsync(ctx);
            res.Success.ShouldBeTrue(res.ErrorMessage);

            mod.Types.ShouldContain(t => t.Name == "MainWindow" && t.Namespace == "SynthWpfApp");
            mod.Types.Single(t => t.Name == "MainWindow").Properties.ShouldContain(p => p.Name == "BannerText");
            mod.Types.Single(t => t.Name == "MainWindow").Methods.ShouldContain(m => m.Name == "OnClickHandler");
        }

        // RewriteXaml = true -> types, namespaces, properties, events, handlers, and BAML all rewritten.
        using (var mod = ModuleDefMD.Load(rewriteBytes))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                SymbolRenaming =
                {
                    Enabled = true,
                    PreserveXaml = true,
                    RewriteXaml = true,
                    PreservePublicApi = false,
                    Mode = NamingMode.Sequential
                }
            };
            var ctx = PipelineContext.ForAssembly(mod, settings);
            var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
            var res = await renamer.ObfuscateAsync(ctx);
            res.Success.ShouldBeTrue(res.ErrorMessage);

            mod.Types.ShouldNotContain(t => t.Name == "MainWindow");
            mod.Types.ShouldNotContain(t => t.Name == "MainViewModel");
            mod.Types.ShouldNotContain(t => t.Namespace == "SynthWpfApp");
            mod.GetTypes().SelectMany(t => t.Properties).Select(p => p.Name.String).ShouldNotContain("BannerText");
            mod.GetTypes().SelectMany(t => t.Properties).Select(p => p.Name.String).ShouldNotContain("Title");
            mod.GetTypes().SelectMany(t => t.Events).Select(e => e.Name.String).ShouldNotContain("ActionFired");
            mod.GetTypes().SelectMany(t => t.Methods).Select(m => m.Name.String).ShouldNotContain("OnClickHandler");

            var baml = ReadSingleBaml(mod);
            baml.Records.OfType<BamlTypeInfoRecord>().ShouldNotContain(t => t.TypeFullName.Contains("MainWindow", StringComparison.Ordinal));
            baml.Records.OfType<BamlTypeInfoRecord>().ShouldNotContain(t => t.TypeFullName.Contains("MainViewModel", StringComparison.Ordinal));
            baml.Records.OfType<BamlAttributeInfoRecord>().ShouldNotContain(a => a.Name == "BannerText");
            baml.Records.OfType<BamlAttributeInfoRecord>().ShouldNotContain(a => a.Name == "ActionFired");
            baml.Records.OfType<BamlRoutedEventRecord>().ShouldNotContain(r => r.Value == "OnClickHandler");
            baml.Records.OfType<BamlXmlnsPropertyRecord>().ShouldNotContain(x => x.XmlNamespace.Contains("SynthWpfApp", StringComparison.Ordinal));

            var windowType = mod.Types.Single(t => t.Interfaces.Any(i => i.Interface.FullName == "System.Windows.Markup.IComponentConnector"));
            var defClass = baml.Records.OfType<BamlDefAttributeRecord>().Single();
            defClass.Value.ShouldBe($"{windowType.Namespace}.{windowType.Name}");
        }
    }

    [Fact]
    public async Task EmbeddedXaml_MauiStyle_FullPipelineRewritesAllReferences()
    {
        var raw = BuildSyntheticEmbeddedXamlModuleBytes("MauiApp");
        using var mod = ModuleDefMD.Load(raw);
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
        var res = await renamer.ObfuscateAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var pageType = mod.Types.Single(t => t.Methods.Any(m => m.HasBody && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Newobj && i.Operand is IMethod ctor && ctor.DeclaringType.Name != "Object")));
        var vmType = mod.Types.Single(t => t.Interfaces.Any(i => i.Interface.FullName == "System.ComponentModel.INotifyPropertyChanged"));
        var helperType = mod.Types.Single(t => t.IsSealed && t.IsAbstract && !t.IsGlobalModuleType);

        var xamlRes = mod.Resources.OfType<EmbeddedResource>().Single(r => r.Name.String.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase));
        var xmlText = Encoding.UTF8.GetString(xamlRes.CreateReader().ToArray());
        var doc = XDocument.Parse(xmlText);

        var xClass = doc.Root!.Attribute(XNamespace.Get("http://schemas.microsoft.com/winfx/2009/xaml") + "Class")!.Value;
        xClass.ShouldBe($"{pageType.Namespace}.{pageType.Name}");
        xmlText.ShouldNotContain("MauiApp.MainPage");
        xmlText.ShouldNotContain("MauiApp.MainViewModel");
        xmlText.ShouldNotContain("MauiApp.Helpers");
        xmlText.ShouldNotContain("clr-namespace:MauiApp;");
        xmlText.ShouldNotContain("Greeting");
        xmlText.ShouldNotContain("StaticTag");
        xmlText.ShouldNotContain("AttachedTag");
        xmlText.ShouldContain(vmType.Name.String);
        xmlText.ShouldContain(helperType.Name.String);
    }

    [Fact]
    public async Task MalformedBaml_FailsClosed_PreservesTypesAndEmitsWarning()
    {
        var mod = new ModuleDefUser("BrokenWpf.dll");
        var asm = new AssemblyDefUser("BrokenWpf");
        asm.Modules.Add(mod);
        var winType = new TypeDefUser("BrokenWpf", "MainWindow", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        winType.Properties.Add(new PropertyDefUser("Title", PropertySig.CreateInstance(mod.CorLibTypes.String))
        {
            GetMethod = new MethodDefUser("get_Title", MethodSig.CreateInstance(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig)
        });
        winType.Methods.Add(winType.Properties[0].GetMethod);
        mod.Types.Add(winType);

        // Build a valid MSBAML header + valid TypeInfo for BrokenWpf.MainWindow + trailing garbage record (0xFF).
        var validDoc = new BamlDocument();
        validDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        validDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "BrokenWpf" });
        validDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "BrokenWpf.MainWindow" });
        validDoc.Records.Add(new BamlDocumentEndRecord());
        var validBytes = validDoc.Write();
        var corruptBaml = new byte[validBytes.Length + 4];
        Buffer.BlockCopy(validBytes, 0, corruptBaml, 0, validBytes.Length - 1);
        corruptBaml[validBytes.Length - 1] = 0xFF; // Invalid record type right after TypeInfo.

        var gRes = WrapGResources("mainwindow.baml", corruptBaml);
        mod.Resources.Add(new EmbeddedResource("BrokenWpf.g.resources", gRes));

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
        var res = await renamer.ObfuscateAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        ctx.Warnings.ShouldContain(w => w.Contains("Skipped BAML rewriting", StringComparison.OrdinalIgnoreCase));
        mod.Types.ShouldContain(t => t.Namespace == "BrokenWpf" && t.Name == "MainWindow");
        mod.Types.Single(t => t.Name == "MainWindow").Properties.ShouldContain(p => p.Name == "Title");

        var afterBytes = ExtractSingleGResourceEntry(mod, "mainwindow.baml");
        afterBytes.ShouldBe(corruptBaml);
    }

    [Fact]
    public async Task DynamicUnresolvedBinding_PreservesAmbiguousPropertyName_WhileRenamingStaticProperty()
    {
        var raw = BuildModuleWithAmbiguousAndStaticBindings();
        using var mod = ModuleDefMD.Load(raw);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreserveXaml = true,
                RewriteXaml = true,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };

        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var res = await renamer.ObfuscateAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var allProps = mod.GetTypes().SelectMany(t => t.Properties).Select(p => p.Name.String).ToList();
        allProps.ShouldContain("AmbiguousName");
        allProps.ShouldNotContain("StaticOnlyProp");
    }

    [Fact]
    public async Task FullPipeline_UnreadableWithStringEncryptionRefProxyCfgAndPrune_SyncsIlStringsAndNoFormatCharsInBaml()
    {
        var raw = BuildSyntheticWpfModuleBytes("FullPipeApp");
        var tempDir = Path.Combine(Path.GetTempPath(), $"obfy-w10-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var inputPath = Path.Combine(tempDir, "FullPipeApp.dll");
            var outputPath = Path.Combine(tempDir, "FullPipeApp.obf.dll");
            File.WriteAllBytes(inputPath, raw);

            var builder = new ContainerBuilder();
            builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
            builder.RegisterModule<ObfuscationModule>();
            await using var container = builder.Build();
            var service = container.Resolve<Obfy.Core.Services.IObfuscationService>();

            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = true },
                ControlFlow = { Enabled = true },
                Protection = { ReferenceProxy = true },
                Metadata = { PruneUnusedMetadata = true },
                SymbolRenaming =
                {
                    Enabled = true,
                    RewriteXaml = true,
                    PreservePublicApi = false,
                    Mode = NamingMode.Unreadable
                }
            };

            var res = await service.ObfuscateAsync(inputPath, outputPath, settings);
            res.Success.ShouldBeTrue(res.ErrorMessage);

            using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outputPath));
            var winType = outMod.Types.Single(t => t.Interfaces.Any(i => i.Interface.FullName == "System.Windows.Markup.IComponentConnector"));
            var vmType = outMod.Types.Single(t => t.Interfaces.Any(i => i.Interface.FullName == "System.ComponentModel.INotifyPropertyChanged"));

            var renamedDpProp = winType.Properties.Single().Name.String;
            var renamedEvent = winType.Events.Single().Name.String;
            var renamedVmTitle = vmType.Properties.Single(p => p.PropertySig.RetType.ElementType == ElementType.String).Name.String;
            var renamedVmCount = vmType.Properties.Single(p => p.PropertySig.RetType.ElementType == ElementType.I4).Name.String;

            renamedDpProp.ShouldNotBe("BannerText");
            renamedEvent.ShouldNotBe("ActionFired");
            renamedVmTitle.ShouldNotBe("Title");
            renamedVmCount.ShouldNotBe("Count");

            var winLdstrs = CollectAllLdstrs(winType);
            winLdstrs.ShouldContain(renamedDpProp);
            winLdstrs.ShouldContain(renamedEvent);
            winLdstrs.ShouldNotContain("BannerText");
            winLdstrs.ShouldNotContain("ActionFired");

            var vmLdstrs = CollectAllLdstrs(vmType);
            vmLdstrs.ShouldContain(renamedVmTitle);
            vmLdstrs.ShouldContain(renamedVmCount);
            vmLdstrs.ShouldNotContain("Title");
            vmLdstrs.ShouldNotContain("Count");

            var baml = ReadSingleBaml(outMod);
            foreach (var rec in baml.Records)
            {
                switch (rec)
                {
                    case BamlTypeInfoRecord ti: AssertNoFormatChars(ti.TypeFullName); break;
                    case BamlAttributeInfoRecord ai: AssertNoFormatChars(ai.Name); break;
                    case BamlXmlnsPropertyRecord xp: AssertNoFormatChars(xp.XmlNamespace); break;
                    case BamlDefAttributeRecord da: AssertNoFormatChars(da.Value); break;
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClosedSet_CrossAssemblyWpfLibAndApp_RewritesBamlAndXmlnsDefinition()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"obfy-w10-cs-{Guid.NewGuid():N}");
        var outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outDir);
        try
        {
            var libPath = Path.Combine(tempDir, "SynthLib.dll");
            var appPath = Path.Combine(tempDir, "SynthApp.dll");
            WriteCrossAssemblyPair(libPath, appPath);

            var builder = new ContainerBuilder();
            builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
            builder.RegisterModule<ObfuscationModule>();
            await using var container = builder.Build();
            var service = container.Resolve<Obfy.Core.Services.IObfuscationService>();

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

            var inputs = new List<ClosedSetInput>
            {
                new()
                {
                    AssemblyPath = libPath,
                    Hints = new ProjectSettingsHints { PreserveXaml = false }
                },
                new()
                {
                    AssemblyPath = appPath,
                    Hints = new ProjectSettingsHints
                    {
                        PreserveXaml = true,
                        XamlTypes = ["SynthApp.AppWindow"]
                    }
                }
            };

            var result = await service.ObfuscateClosedSetAsync(inputs, outDir, settings);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            using var obfLib = ModuleDefMD.Load(File.ReadAllBytes(Path.Combine(outDir, "SynthLib.dll")));
            var badgeType = obfLib.Types.Single(t => !t.IsGlobalModuleType);
            badgeType.Name.String.ShouldNotBe("LibBadge");
            badgeType.Namespace.String.ShouldNotBe("SynthLib.Controls");
            var badgeProp = badgeType.Properties.Single();
            badgeProp.Name.String.ShouldNotBe("BadgeLabel");

            var xmlnsDef = obfLib.Assembly.CustomAttributes.Single(a => a.TypeFullName == "System.Windows.Markup.XmlnsDefinitionAttribute");
            xmlnsDef.ConstructorArguments[1].Value.ToString().ShouldBe(badgeType.Namespace.String);

            using var obfApp = ModuleDefMD.Load(File.ReadAllBytes(Path.Combine(outDir, "SynthApp.dll")));
            var appWin = obfApp.Types.Single(t => t.Interfaces.Any(i => i.Interface.FullName == "System.Windows.Markup.IComponentConnector"));
            appWin.Name.String.ShouldNotBe("AppWindow");

            var baml = ReadSingleBaml(obfApp);
            baml.Records.OfType<BamlTypeInfoRecord>().ShouldContain(t => t.TypeFullName == $"{badgeType.Namespace}.{badgeType.Name}");
            baml.Records.OfType<BamlAttributeInfoRecord>().ShouldContain(a => a.Name == badgeProp.Name.String);
            baml.Records.OfType<BamlXmlnsPropertyRecord>().ShouldContain(x => x.XmlNamespace == $"clr-namespace:{badgeType.Namespace};assembly=SynthLib");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AttachedPropertyAndAttachedRoutedEvent_PreservesCohesiveMembers_WhileRenamingTypeAndNamespace()
    {
        var mod = new ModuleDefUser("AttApp.dll");
        new AssemblyDefUser("AttApp").Modules.Add(mod);

        var dpRef = new TypeRefUser(mod, "System.Windows", "DependencyProperty", new AssemblyRefUser("WindowsBase"));
        var evMgrRef = new TypeRefUser(mod, "System.Windows", "EventManager", new AssemblyRefUser("PresentationCore"));
        var routedEventRef = new TypeRefUser(mod, "System.Windows", "RoutedEvent", new AssemblyRefUser("PresentationCore"));
        var routedEventHandlerRef = new TypeRefUser(mod, "System.Windows", "RoutedEventHandler", new AssemblyRefUser("PresentationCore"));
        var routingStrategyRef = new TypeRefUser(mod, "System.Windows", "RoutingStrategy", new AssemblyRefUser("PresentationCore"));
        var sysTypeRef = new TypeRefUser(mod, "System", "Type", mod.CorLibTypes.AssemblyRef);

        var getTypeFromHandle = new MemberRefUser(mod, "GetTypeFromHandle",
            MethodSig.CreateStatic(sysTypeRef.ToTypeSig(), mod.CorLibTypes.Object), sysTypeRef);
        var dpRegAttached = new MemberRefUser(mod, "RegisterAttached",
            MethodSig.CreateStatic(dpRef.ToTypeSig(), mod.CorLibTypes.String, sysTypeRef.ToTypeSig(), sysTypeRef.ToTypeSig()), dpRef);
        var evRegister = new MemberRefUser(mod, "RegisterRoutedEvent",
            MethodSig.CreateStatic(routedEventRef.ToTypeSig(), mod.CorLibTypes.String, new ValueTypeSig(routingStrategyRef), sysTypeRef.ToTypeSig(), sysTypeRef.ToTypeSig()), evMgrRef);

        var helper = new TypeDefUser("AttApp.Helpers", "AttachedHelper", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
        };
        var dpField = new FieldDefUser("TagHintProperty", new FieldSig(dpRef.ToTypeSig()), FieldAttributes.Public | FieldAttributes.Static);
        var evField = new FieldDefUser("TagEvtEvent", new FieldSig(routedEventRef.ToTypeSig()), FieldAttributes.Public | FieldAttributes.Static);
        helper.Fields.Add(dpField);
        helper.Fields.Add(evField);

        var cctor = new MethodDefUser(".cctor", MethodSig.CreateStatic(mod.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        cctor.Body = new CilBody();
        cctor.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("TagHint"));
        cctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(mod.CorLibTypes.String.TypeDefOrRef));
        cctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        cctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(helper));
        cctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        cctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(dpRegAttached));
        cctor.Body.Instructions.Add(OpCodes.Stsfld.ToInstruction(dpField));
        cctor.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("TagEvt"));
        cctor.Body.Instructions.Add(OpCodes.Ldc_I4_1.ToInstruction());
        cctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(routedEventHandlerRef));
        cctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        cctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(helper));
        cctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        cctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(evRegister));
        cctor.Body.Instructions.Add(OpCodes.Stsfld.ToInstruction(evField));
        cctor.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        helper.Methods.Add(cctor);

        foreach (var (name, ret, p) in new[]
        {
            ("GetTagHint", mod.CorLibTypes.String, mod.CorLibTypes.Object),
            ("SetTagHint", mod.CorLibTypes.Void, mod.CorLibTypes.Object),
            ("AddTagEvtHandler", mod.CorLibTypes.Void, mod.CorLibTypes.Object),
            ("RemoveTagEvtHandler", mod.CorLibTypes.Void, mod.CorLibTypes.Object),
            ("OtherHelper", mod.CorLibTypes.Void, mod.CorLibTypes.Object)
        })
        {
            var m = new MethodDefUser(name, MethodSig.CreateStatic(ret, p), MethodAttributes.Public | MethodAttributes.Static);
            m.Body = new CilBody();
            if (ret.ElementType == ElementType.String)
                m.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("ok"));
            m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            helper.Methods.Add(m);
        }

        mod.Types.Add(helper);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming = { Enabled = true, RewriteXaml = true, PreservePublicApi = false, Mode = NamingMode.Sequential }
        };
        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        (await renamer.ObfuscateAsync(ctx)).Success.ShouldBeTrue();

        helper.Name.String.ShouldNotBe("AttachedHelper");
        helper.Namespace.String.ShouldNotBe("AttApp.Helpers");
        helper.Fields.Select(f => f.Name.String).ShouldContain("TagHintProperty");
        helper.Fields.Select(f => f.Name.String).ShouldContain("TagEvtEvent");
        var methodNames = helper.Methods.Select(m => m.Name.String).ToList();
        methodNames.ShouldContain("GetTagHint");
        methodNames.ShouldContain("SetTagHint");
        methodNames.ShouldContain("AddTagEvtHandler");
        methodNames.ShouldContain("RemoveTagEvtHandler");
        methodNames.ShouldNotContain("OtherHelper");
        CollectAllLdstrs(helper).ShouldContain("TagHint");
        CollectAllLdstrs(helper).ShouldContain("TagEvt");
    }

    [Fact]
    public async Task ResourceEncryption_SkipsEmbeddedXaml_WhenRewriteXamlIsTrue()
    {
        var raw = BuildSyntheticEmbeddedXamlModuleBytes("EncXamlApp");
        using var mod = ModuleDefMD.Load(raw);
        mod.Resources.Add(new EmbeddedResource("EncXamlApp.secret.bin", Encoding.UTF8.GetBytes("TOP-SECRET-DATA")));

        var tempDir = Path.Combine(Path.GetTempPath(), $"obfy-w10-re-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var inputPath = Path.Combine(tempDir, "EncXamlApp.dll");
            var outputPath = Path.Combine(tempDir, "EncXamlApp.obf.dll");
            File.WriteAllBytes(inputPath, WriteModuleBytes(mod));

            var builder = new ContainerBuilder();
            builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
            builder.RegisterModule<ObfuscationModule>();
            await using var container = builder.Build();
            var service = container.Resolve<Obfy.Core.Services.IObfuscationService>();

            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                ResourceEncryption = { Enabled = true, IncludePatterns = ["*"], ExcludePatterns = [] },
                SymbolRenaming = { Enabled = true, RewriteXaml = true, PreservePublicApi = false, Mode = NamingMode.Sequential }
            };

            var res = await service.ObfuscateAsync(inputPath, outputPath, settings);
            res.Success.ShouldBeTrue(res.ErrorMessage);

            using var outMod = ModuleDefMD.Load(File.ReadAllBytes(outputPath));
            var xamlRes = outMod.Resources.OfType<EmbeddedResource>().Single(r => r.Name.String.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase));
            var xamlText = Encoding.UTF8.GetString(xamlRes.CreateReader().ToArray());
            xamlText.ShouldContain("<ContentPage");
            xamlText.ShouldNotContain("EncXamlApp.MainPage");
            xamlText.ShouldNotContain("Greeting");

            var binRes = outMod.Resources.OfType<EmbeddedResource>().Single(r => r.Name.String.EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
            Encoding.UTF8.GetString(binRes.CreateReader().ToArray()).ShouldNotContain("TOP-SECRET-DATA");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NestedFallbackPreservedType_PreservesOuterNamespace_AndPartialExclusionPreventsNamespaceSplit()
    {
        // 1. Nested type in FallbackPreservedTypes preserves outer namespace.
        var mod = new ModuleDefUser("NestApp.dll");
        new AssemblyDefUser("NestApp").Modules.Add(mod);
        var outer = new TypeDefUser("NestApp.Views", "Outer", mod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        var inner = new TypeDefUser("", "BrokenInner", mod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.NestedPublic };
        outer.NestedTypes.Add(inner);
        mod.Types.Add(outer);
        mod.Types.Add(new TypeDefUser("NestApp.Views", "Sibling", mod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public });

        var goodDoc = new BamlDocument();
        goodDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        goodDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "NestApp" });
        goodDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "NestApp.Views.Outer+BrokenInner" });
        goodDoc.Records.Add(new BamlDocumentEndRecord());
        var valid = goodDoc.Write();
        var corrupt = new byte[valid.Length + 4];
        Buffer.BlockCopy(valid, 0, corrupt, 0, valid.Length - 1);
        corrupt[valid.Length - 1] = 0xFF;
        mod.Resources.Add(new EmbeddedResource("NestApp.g.resources", WrapGResources("bad.baml", corrupt)));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming = { Enabled = true, RewriteXaml = true, PreservePublicApi = false, Mode = NamingMode.Sequential }
        };
        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        (await renamer.ObfuscateAsync(ctx)).Success.ShouldBeTrue();
        outer.Namespace.String.ShouldBe("NestApp.Views");
        mod.Types.Where(t => !t.IsGlobalModuleType).ShouldAllBe(t => t.Namespace.String == "NestApp.Views");

        // 2. Partial exclusion in same CLR namespace preserves the namespace without splitting.
        var splitMod = new ModuleDefUser("SplitApp.dll");
        new AssemblyDefUser("SplitApp").Modules.Add(splitMod);
        var obfAttrRef = new TypeRefUser(splitMod, "System.Reflection", "ObfuscationAttribute", splitMod.CorLibTypes.AssemblyRef);
        var obfCtor = new MemberRefUser(splitMod, ".ctor", MethodSig.CreateInstance(splitMod.CorLibTypes.Void), obfAttrRef);
        var excludeAttr = new CustomAttribute(obfCtor);
        excludeAttr.NamedArguments.Add(new CANamedArgument(false, splitMod.CorLibTypes.Boolean, "Exclude", new CAArgument(splitMod.CorLibTypes.Boolean, true)));

        var ctrlA = new TypeDefUser("SplitApp.Controls", "ControlA", splitMod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        var ctrlB = new TypeDefUser("SplitApp.Controls", "ControlB", splitMod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        ctrlB.CustomAttributes.Add(excludeAttr);
        splitMod.Types.Add(ctrlA);
        splitMod.Types.Add(ctrlB);

        var splitDoc = new BamlDocument();
        splitDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        splitDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "SplitApp" });
        splitDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "SplitApp.Controls.ControlA" });
        splitDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 0, TypeFullName = "SplitApp.Controls.ControlB" });
        splitDoc.Records.Add(new BamlDocumentEndRecord());
        splitMod.Resources.Add(new EmbeddedResource("SplitApp.g.resources", WrapGResources("controls.baml", splitDoc.Write())));

        var splitCtx = PipelineContext.ForAssembly(splitMod, settings);
        (await renamer.ObfuscateAsync(splitCtx)).Success.ShouldBeTrue();

        ctrlA.Name.String.ShouldNotBe("ControlA");
        ctrlA.Namespace.String.ShouldBe("SplitApp.Controls");
        ctrlB.Name.String.ShouldBe("ControlB");
        ctrlB.Namespace.String.ShouldBe("SplitApp.Controls");
    }

    [Fact]
    public async Task ExcludedXamlType_WithRenamableNonXamlHelperInSameNamespace_PreservesNamespaceAndClrNamespaceUri()
    {
        var mod = new ModuleDefUser("NonXamlSplitApp.dll");
        new AssemblyDefUser("NonXamlSplitApp").Modules.Add(mod);
        var obfAttrRef = new TypeRefUser(mod, "System.Reflection", "ObfuscationAttribute", mod.CorLibTypes.AssemblyRef);
        var obfCtor = new MemberRefUser(mod, ".ctor", MethodSig.CreateInstance(mod.CorLibTypes.Void), obfAttrRef);
        var excludeAttr = new CustomAttribute(obfCtor);
        excludeAttr.NamedArguments.Add(new CANamedArgument(false, mod.CorLibTypes.Boolean, "Exclude", new CAArgument(mod.CorLibTypes.Boolean, true)));

        var ctrlB = new TypeDefUser("App.Controls", "ControlB", mod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        ctrlB.CustomAttributes.Add(excludeAttr);
        var internalHelper = new TypeDefUser("App.Controls", "InternalHelper", mod.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        mod.Types.Add(ctrlB);
        mod.Types.Add(internalHelper);

        var bamlDoc = new BamlDocument();
        bamlDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        bamlDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "NonXamlSplitApp" });
        bamlDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "App.Controls.ControlB" });
        bamlDoc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "c", XmlNamespace = "clr-namespace:App.Controls" });
        bamlDoc.Records.Add(new BamlDocumentEndRecord());
        mod.Resources.Add(new EmbeddedResource("NonXamlSplitApp.g.resources", WrapGResources("controls.baml", bamlDoc.Write())));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming = { Enabled = true, RewriteXaml = true, PreservePublicApi = false, Mode = NamingMode.Sequential }
        };
        var ctx = PipelineContext.ForAssembly(mod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        (await renamer.ObfuscateAsync(ctx)).Success.ShouldBeTrue();

        internalHelper.Name.String.ShouldNotBe("InternalHelper");
        internalHelper.Namespace.String.ShouldBe("App.Controls");
        ctrlB.Name.String.ShouldBe("ControlB");
        ctrlB.Namespace.String.ShouldBe("App.Controls");

        var rewrittenBaml = ReadSingleBaml(mod);
        rewrittenBaml.Records.OfType<BamlXmlnsPropertyRecord>().Single().XmlNamespace.ShouldBe("clr-namespace:App.Controls");
    }

    [Fact]
    public async Task ReferenceProxy_ProxyExternalCalls_SkipsTypeGetTypeFromHandle_WhenRewriteXamlTrue()
    {
        var raw = BuildSyntheticWpfModuleBytes("ProxyApp");
        using var mod = ModuleDefMD.Load(raw);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true },
            SymbolRenaming = { Enabled = true, RewriteXaml = true }
        };
        var ctx = PipelineContext.ForAssembly(mod, settings);
        var proxyPass = new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance);
        (await proxyPass.ObfuscateAsync(ctx)).Success.ShouldBeTrue();

        var win = mod.Types.Single(t => t.Name == "MainWindow");
        var cctor = win.Methods.Single(m => m.Name == ".cctor");
        cctor.Body.Instructions.ShouldContain(i =>
            i.OpCode == OpCodes.Call &&
            i.Operand != null &&
            i.Operand.ToString()!.Contains("System.Type::GetTypeFromHandle", StringComparison.Ordinal));
    }

    [Fact]
    public void SolutionHintApplier_WhenRewriteXamlTrue_DoesNotAddXamlTypesToExclusions()
    {
        var baseSettings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RewriteXaml = true, PreserveXaml = false }
        };
        var hints = new ProjectSettingsHints
        {
            PreserveXaml = true,
            XamlTypes = ["WpfApp.MainWindow", "WpfApp.App"]
        };

        var overlaid = SolutionHintApplier.Overlay(baseSettings, hints, forcePreservePublic: false);
        overlaid.Exclusions.Types.ShouldBeEmpty();
    }

    private static byte[] BuildSyntheticWpfModuleBytes(string asmName)
    {
        var mod = new ModuleDefUser($"{asmName}.dll");
        var asm = new AssemblyDefUser(asmName);
        asm.Modules.Add(mod);

        var dpRef = new TypeRefUser(mod, "System.Windows", "DependencyProperty", new AssemblyRefUser("WindowsBase"));
        var evMgrRef = new TypeRefUser(mod, "System.Windows", "EventManager", new AssemblyRefUser("PresentationCore"));
        var routedEventRef = new TypeRefUser(mod, "System.Windows", "RoutedEvent", new AssemblyRefUser("PresentationCore"));
        var routedEventHandlerRef = new TypeRefUser(mod, "System.Windows", "RoutedEventHandler", new AssemblyRefUser("PresentationCore"));
        var routingStrategyRef = new TypeRefUser(mod, "System.Windows", "RoutingStrategy", new AssemblyRefUser("PresentationCore"));
        var icomponentRef = new TypeRefUser(mod, "System.Windows.Markup", "IComponentConnector", new AssemblyRefUser("System.Xaml"));
        var inpcRef = new TypeRefUser(mod, "System.ComponentModel", "INotifyPropertyChanged", mod.CorLibTypes.AssemblyRef);
        var pceaRef = new TypeRefUser(mod, "System.ComponentModel", "PropertyChangedEventArgs", mod.CorLibTypes.AssemblyRef);
        var cmnAttrRef = new TypeRefUser(mod, "System.Runtime.CompilerServices", "CallerMemberNameAttribute", mod.CorLibTypes.AssemblyRef);
        var sysTypeRef = new TypeRefUser(mod, "System", "Type", mod.CorLibTypes.AssemblyRef);

        var getTypeFromHandle = new MemberRefUser(mod, "GetTypeFromHandle",
            MethodSig.CreateStatic(sysTypeRef.ToTypeSig(), mod.CorLibTypes.Object), sysTypeRef);
        var dpRegister = new MemberRefUser(mod, "Register",
            MethodSig.CreateStatic(dpRef.ToTypeSig(), mod.CorLibTypes.String, sysTypeRef.ToTypeSig(), sysTypeRef.ToTypeSig()), dpRef);
        var evRegister = new MemberRefUser(mod, "RegisterRoutedEvent",
            MethodSig.CreateStatic(routedEventRef.ToTypeSig(), mod.CorLibTypes.String, new ValueTypeSig(routingStrategyRef), sysTypeRef.ToTypeSig(), sysTypeRef.ToTypeSig()), evMgrRef);
        var pceaCtor = new MemberRefUser(mod, ".ctor",
            MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.String), pceaRef);
        var cmnCtor = new MemberRefUser(mod, ".ctor",
            MethodSig.CreateInstance(mod.CorLibTypes.Void), cmnAttrRef);

        var vmType = new TypeDefUser(asmName, "MainViewModel", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        vmType.Interfaces.Add(new InterfaceImplUser(inpcRef));
        mod.Types.Add(vmType);

        var onPropChanged = new MethodDefUser("OnPropertyChanged",
            MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.String),
            MethodAttributes.Private | MethodAttributes.HideBySig);
        var cmnParam = new ParamDefUser("propertyName", 1, 0);
        cmnParam.CustomAttributes.Add(new CustomAttribute(cmnCtor));
        onPropChanged.ParamDefs.Add(cmnParam);
        onPropChanged.Body = new CilBody();
        onPropChanged.Body.Instructions.Add(OpCodes.Ldarg_1.ToInstruction());
        onPropChanged.Body.Instructions.Add(OpCodes.Newobj.ToInstruction(pceaCtor));
        onPropChanged.Body.Instructions.Add(OpCodes.Pop.ToInstruction());
        onPropChanged.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        vmType.Methods.Add(onPropChanged);

        var vmCtor = CreateEmptyCtor(mod);
        vmType.Methods.Add(vmCtor);

        var titleBacking = new FieldDefUser("_title", new FieldSig(mod.CorLibTypes.String), FieldAttributes.Private);
        vmType.Fields.Add(titleBacking);
        var titleGet = new MethodDefUser("get_Title", MethodSig.CreateInstance(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        titleGet.Body = new CilBody();
        titleGet.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        titleGet.Body.Instructions.Add(OpCodes.Ldfld.ToInstruction(titleBacking));
        titleGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        var titleSet = new MethodDefUser("set_Title", MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        titleSet.Body = new CilBody();
        titleSet.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        titleSet.Body.Instructions.Add(OpCodes.Ldarg_1.ToInstruction());
        titleSet.Body.Instructions.Add(OpCodes.Stfld.ToInstruction(titleBacking));
        titleSet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("Title"));
        titleSet.Body.Instructions.Add(OpCodes.Newobj.ToInstruction(pceaCtor));
        titleSet.Body.Instructions.Add(OpCodes.Pop.ToInstruction());
        titleSet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        vmType.Methods.Add(titleGet);
        vmType.Methods.Add(titleSet);
        vmType.Properties.Add(new PropertyDefUser("Title", PropertySig.CreateInstance(mod.CorLibTypes.String)) { GetMethod = titleGet, SetMethod = titleSet });

        var countBacking = new FieldDefUser("_count", new FieldSig(mod.CorLibTypes.Int32), FieldAttributes.Private);
        vmType.Fields.Add(countBacking);
        var countGet = new MethodDefUser("get_Count", MethodSig.CreateInstance(mod.CorLibTypes.Int32), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        countGet.Body = new CilBody();
        countGet.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        countGet.Body.Instructions.Add(OpCodes.Ldfld.ToInstruction(countBacking));
        countGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        var countSet = new MethodDefUser("set_Count", MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.Int32), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        countSet.Body = new CilBody();
        countSet.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        countSet.Body.Instructions.Add(OpCodes.Ldarg_1.ToInstruction());
        countSet.Body.Instructions.Add(OpCodes.Stfld.ToInstruction(countBacking));
        countSet.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        countSet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("Count"));
        countSet.Body.Instructions.Add(OpCodes.Call.ToInstruction(onPropChanged));
        countSet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        vmType.Methods.Add(countGet);
        vmType.Methods.Add(countSet);
        vmType.Properties.Add(new PropertyDefUser("Count", PropertySig.CreateInstance(mod.CorLibTypes.Int32)) { GetMethod = countGet, SetMethod = countSet });

        var winType = new TypeDefUser(asmName, "MainWindow", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        winType.Interfaces.Add(new InterfaceImplUser(icomponentRef));
        mod.Types.Add(winType);

        var dpField = new FieldDefUser("BannerTextProperty", new FieldSig(dpRef.ToTypeSig()), FieldAttributes.Public | FieldAttributes.Static);
        var evField = new FieldDefUser("ActionFiredEvent", new FieldSig(routedEventRef.ToTypeSig()), FieldAttributes.Public | FieldAttributes.Static);
        var namedField = new FieldDefUser("NamedTextBlock", new FieldSig(mod.CorLibTypes.Object), FieldAttributes.Assembly);
        winType.Fields.Add(dpField);
        winType.Fields.Add(evField);
        winType.Fields.Add(namedField);

        var winCctor = new MethodDefUser(".cctor", MethodSig.CreateStatic(mod.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        winCctor.Body = new CilBody();
        winCctor.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("BannerText"));
        winCctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(mod.CorLibTypes.String.TypeDefOrRef));
        winCctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        winCctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(winType));
        winCctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        winCctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(dpRegister));
        winCctor.Body.Instructions.Add(OpCodes.Stsfld.ToInstruction(dpField));
        winCctor.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("ActionFired"));
        winCctor.Body.Instructions.Add(OpCodes.Ldc_I4_1.ToInstruction());
        winCctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(routedEventHandlerRef));
        winCctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        winCctor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(winType));
        winCctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        winCctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(evRegister));
        winCctor.Body.Instructions.Add(OpCodes.Stsfld.ToInstruction(evField));
        winCctor.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        winType.Methods.Add(winCctor);

        var winCtor = CreateEmptyCtor(mod);
        winCtor.Body.Instructions.Insert(winCtor.Body.Instructions.Count - 1, OpCodes.Newobj.ToInstruction(vmCtor));
        winCtor.Body.Instructions.Insert(winCtor.Body.Instructions.Count - 1, OpCodes.Pop.ToInstruction());
        winType.Methods.Add(winCtor);

        var bannerGet = new MethodDefUser("get_BannerText", MethodSig.CreateInstance(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        bannerGet.Body = new CilBody();
        bannerGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("hello"));
        bannerGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        winType.Methods.Add(bannerGet);
        winType.Properties.Add(new PropertyDefUser("BannerText", PropertySig.CreateInstance(mod.CorLibTypes.String)) { GetMethod = bannerGet });

        var evAdd = new MethodDefUser("add_ActionFired", MethodSig.CreateInstance(mod.CorLibTypes.Void, routedEventHandlerRef.ToTypeSig()), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        evAdd.Body = new CilBody();
        evAdd.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        var evRem = new MethodDefUser("remove_ActionFired", MethodSig.CreateInstance(mod.CorLibTypes.Void, routedEventHandlerRef.ToTypeSig()), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        evRem.Body = new CilBody();
        evRem.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        winType.Methods.Add(evAdd);
        winType.Methods.Add(evRem);
        winType.Events.Add(new EventDefUser("ActionFired", routedEventHandlerRef) { AddMethod = evAdd, RemoveMethod = evRem });

        var handler = new MethodDefUser("OnClickHandler",
            MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.Object, mod.CorLibTypes.Object),
            MethodAttributes.Private | MethodAttributes.HideBySig);
        handler.Body = new CilBody();
        handler.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        winType.Methods.Add(handler);

        // Make sure MainViewModel stays reachable in PruneUnusedMetadata tests via field/ctor reference.
        var vmField = new FieldDefUser("_vm", new FieldSig(vmType.ToTypeSig()), FieldAttributes.Private);
        winType.Fields.Add(vmField);

        var bamlDoc = new BamlDocument();
        bamlDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        bamlDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = asmName });
        bamlDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = $"{asmName}.MainWindow" });
        bamlDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 0, TypeFullName = $"{asmName}.MainViewModel" });
        bamlDoc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = 1, AttributeUsage = 0, Name = "BannerText" });
        bamlDoc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 2, OwnerTypeId = 1, AttributeUsage = 0, Name = "ActionFired" });
        bamlDoc.Records.Add(new BamlStringInfoRecord { StringId = 0, Value = "Class" });
        bamlDoc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "local", XmlNamespace = $"clr-namespace:{asmName}" });
        bamlDoc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        bamlDoc.Records.Add(new BamlDefAttributeRecord { NameId = 0, Value = $"{asmName}.MainWindow" });
        bamlDoc.Records.Add(new BamlRoutedEventRecord { AttributeId = 2, Value = "OnClickHandler" });
        bamlDoc.Records.Add(new BamlElementEndRecord());
        bamlDoc.Records.Add(new BamlDocumentEndRecord());

        mod.Resources.Add(new EmbeddedResource($"{asmName}.g.resources", WrapGResources("mainwindow.baml", bamlDoc.Write())));
        return WriteModuleBytes(mod);
    }

    private static byte[] BuildSyntheticEmbeddedXamlModuleBytes(string asmName)
    {
        var mod = new ModuleDefUser($"{asmName}.dll");
        var asm = new AssemblyDefUser(asmName);
        asm.Modules.Add(mod);

        var inpcRef = new TypeRefUser(mod, "System.ComponentModel", "INotifyPropertyChanged", mod.CorLibTypes.AssemblyRef);

        var vmType = new TypeDefUser(asmName, "MainViewModel", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        vmType.Interfaces.Add(new InterfaceImplUser(inpcRef));
        var vmCtor = CreateEmptyCtor(mod);
        vmType.Methods.Add(vmCtor);
        var greetGet = new MethodDefUser("get_Greeting", MethodSig.CreateInstance(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        greetGet.Body = new CilBody();
        greetGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("hi"));
        greetGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        vmType.Methods.Add(greetGet);
        vmType.Properties.Add(new PropertyDefUser("Greeting", PropertySig.CreateInstance(mod.CorLibTypes.String)) { GetMethod = greetGet });
        mod.Types.Add(vmType);

        var helperType = new TypeDefUser($"{asmName}.Helpers", "TagHelper", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
        };
        var tagGet = new MethodDefUser("get_StaticTag", MethodSig.CreateStatic(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        tagGet.Body = new CilBody();
        tagGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("TAG"));
        tagGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        helperType.Methods.Add(tagGet);
        helperType.Properties.Add(new PropertyDefUser("StaticTag", PropertySig.CreateStatic(mod.CorLibTypes.String)) { GetMethod = tagGet });
        var attachedGet = new MethodDefUser("get_AttachedTag", MethodSig.CreateStatic(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        attachedGet.Body = new CilBody();
        attachedGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("ATT"));
        attachedGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        helperType.Methods.Add(attachedGet);
        helperType.Properties.Add(new PropertyDefUser("AttachedTag", PropertySig.CreateStatic(mod.CorLibTypes.String)) { GetMethod = attachedGet });
        mod.Types.Add(helperType);

        var pageType = new TypeDefUser(asmName, "MainPage", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        var setDc = new MethodDefUser("set_DataContext", MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.Object), MethodAttributes.Public | MethodAttributes.HideBySig);
        setDc.Body = new CilBody();
        setDc.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        pageType.Methods.Add(setDc);

        var pageCtor = CreateEmptyCtor(mod);
        pageCtor.Body.Instructions.Insert(pageCtor.Body.Instructions.Count - 1, OpCodes.Ldarg_0.ToInstruction());
        pageCtor.Body.Instructions.Insert(pageCtor.Body.Instructions.Count - 1, OpCodes.Newobj.ToInstruction(vmCtor));
        pageCtor.Body.Instructions.Insert(pageCtor.Body.Instructions.Count - 1, OpCodes.Call.ToInstruction(setDc));
        pageType.Methods.Add(pageCtor);
        mod.Types.Add(pageType);

        var xaml = """
            <ContentPage xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
                         xmlns:local="clr-namespace:__ASM__"
                         xmlns:h="clr-namespace:__ASM__.Helpers"
                         x:Class="__ASM__.MainPage"
                         x:DataType="{x:Type local:MainViewModel}">
                <Label Text="{Binding Greeting}"
                       h:TagHelper.AttachedTag="{x:Static h:TagHelper.StaticTag}" />
            </ContentPage>
            """.Replace("__ASM__", asmName, StringComparison.Ordinal);
        mod.Resources.Add(new EmbeddedResource($"{asmName}.MainPage.xaml", Encoding.UTF8.GetBytes(xaml)));
        return WriteModuleBytes(mod);
    }

    private static byte[] BuildModuleWithAmbiguousAndStaticBindings()
    {
        var mod = new ModuleDefUser("AmbApp.dll");
        var asm = new AssemblyDefUser("AmbApp");
        asm.Modules.Add(mod);

        var vmType = new TypeDefUser("AmbApp", "ItemViewModel", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        var ambGet = new MethodDefUser("get_AmbiguousName", MethodSig.CreateInstance(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        ambGet.Body = new CilBody();
        ambGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("a"));
        ambGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        var statGet = new MethodDefUser("get_StaticOnlyProp", MethodSig.CreateInstance(mod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        statGet.Body = new CilBody();
        statGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("s"));
        statGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        vmType.Methods.Add(ambGet);
        vmType.Methods.Add(statGet);
        vmType.Properties.Add(new PropertyDefUser("AmbiguousName", PropertySig.CreateInstance(mod.CorLibTypes.String)) { GetMethod = ambGet });
        vmType.Properties.Add(new PropertyDefUser("StaticOnlyProp", PropertySig.CreateInstance(mod.CorLibTypes.String)) { GetMethod = statGet });
        mod.Types.Add(vmType);

        var xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="clr-namespace:AmbApp">
                <StackPanel>
                    <TextBlock Text="{Binding AmbiguousName}" />
                    <ContentControl>
                        <DataTemplate DataType="{x:Type local:ItemViewModel}">
                            <TextBlock Text="{Binding StaticOnlyProp}" />
                        </DataTemplate>
                    </ContentControl>
                </StackPanel>
            </Window>
            """;
        mod.Resources.Add(new EmbeddedResource("AmbApp.MainWindow.xaml", Encoding.UTF8.GetBytes(xaml)));
        return WriteModuleBytes(mod);
    }

    private static void WriteCrossAssemblyPair(string libPath, string appPath)
    {
        var libMod = new ModuleDefUser("SynthLib.dll");
        var libAsm = new AssemblyDefUser("SynthLib");
        libAsm.Modules.Add(libMod);

        var xmlnsAttrRef = new TypeRefUser(libMod, "System.Windows.Markup", "XmlnsDefinitionAttribute", new AssemblyRefUser("System.Xaml"));
        var xmlnsCtor = new MemberRefUser(libMod, ".ctor",
            MethodSig.CreateInstance(libMod.CorLibTypes.Void, libMod.CorLibTypes.String, libMod.CorLibTypes.String),
            xmlnsAttrRef);
        var xmlnsAttr = new CustomAttribute(xmlnsCtor);
        xmlnsAttr.ConstructorArguments.Add(new CAArgument(libMod.CorLibTypes.String, new UTF8String("http://schemas.synth.test/controls")));
        xmlnsAttr.ConstructorArguments.Add(new CAArgument(libMod.CorLibTypes.String, new UTF8String("SynthLib.Controls")));
        libAsm.CustomAttributes.Add(xmlnsAttr);

        var badgeType = new TypeDefUser("SynthLib.Controls", "LibBadge", libMod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        var badgeGet = new MethodDefUser("get_BadgeLabel", MethodSig.CreateInstance(libMod.CorLibTypes.String), MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        badgeGet.Body = new CilBody();
        badgeGet.Body.Instructions.Add(OpCodes.Ldstr.ToInstruction("ok"));
        badgeGet.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        badgeType.Methods.Add(badgeGet);
        badgeType.Properties.Add(new PropertyDefUser("BadgeLabel", PropertySig.CreateInstance(libMod.CorLibTypes.String)) { GetMethod = badgeGet });
        libMod.Types.Add(badgeType);
        libMod.Write(libPath);

        var appMod = new ModuleDefUser("SynthApp.dll");
        var appAsm = new AssemblyDefUser("SynthApp");
        appAsm.Modules.Add(appMod);
        var icomponentRef = new TypeRefUser(appMod, "System.Windows.Markup", "IComponentConnector", new AssemblyRefUser("System.Xaml"));
        var libRef = new AssemblyRefUser("SynthLib", new Version(0, 0, 0, 0));
        var libBadgeRef = new TypeRefUser(appMod, "SynthLib.Controls", "LibBadge", libRef);
        appMod.Types.Add(new TypeDefUser("SynthApp", "AppWindow", appMod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit,
            Interfaces = { new InterfaceImplUser(icomponentRef) }
        });

        var appWin = appMod.Types.Single(t => t.Name == "AppWindow");
        var ctor = CreateEmptyCtor(appMod);
        ctor.Body.Instructions.Insert(ctor.Body.Instructions.Count - 1, OpCodes.Newobj.ToInstruction(new MemberRefUser(appMod, ".ctor", MethodSig.CreateInstance(appMod.CorLibTypes.Void), libBadgeRef)));
        ctor.Body.Instructions.Insert(ctor.Body.Instructions.Count - 1, OpCodes.Pop.ToInstruction());
        appWin.Methods.Add(ctor);

        var bamlDoc = new BamlDocument();
        bamlDoc.Records.Add(new BamlDocumentStartRecord { MaxAsyncRecords = -1 });
        bamlDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 0, AssemblyFullName = "SynthApp" });
        bamlDoc.Records.Add(new BamlAssemblyInfoRecord { AssemblyId = 1, AssemblyFullName = "SynthLib" });
        bamlDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 1, AssemblyIdAndFlags = 0, TypeFullName = "SynthApp.AppWindow" });
        bamlDoc.Records.Add(new BamlTypeInfoRecord { TypeId = 2, AssemblyIdAndFlags = 1, TypeFullName = "SynthLib.Controls.LibBadge" });
        bamlDoc.Records.Add(new BamlAttributeInfoRecord { AttributeId = 1, OwnerTypeId = 2, AttributeUsage = 0, Name = "BadgeLabel" });
        bamlDoc.Records.Add(new BamlXmlnsPropertyRecord { Prefix = "lib", XmlNamespace = "clr-namespace:SynthLib.Controls;assembly=SynthLib" });
        bamlDoc.Records.Add(new BamlElementStartRecord { TypeId = 1 });
        bamlDoc.Records.Add(new BamlElementStartRecord { TypeId = 2 });
        bamlDoc.Records.Add(new BamlElementEndRecord());
        bamlDoc.Records.Add(new BamlElementEndRecord());
        bamlDoc.Records.Add(new BamlDocumentEndRecord());

        appMod.Resources.Add(new EmbeddedResource("SynthApp.g.resources", WrapGResources("appwindow.baml", bamlDoc.Write())));
        appMod.Write(appPath);
    }

    private static MethodDefUser CreateEmptyCtor(ModuleDef mod)
    {
        var ctor = new MethodDefUser(".ctor", MethodSig.CreateInstance(mod.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig);
        ctor.Body = new CilBody();
        ctor.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        ctor.Body.Instructions.Add(OpCodes.Call.ToInstruction(
            new MemberRefUser(mod, ".ctor", MethodSig.CreateInstance(mod.CorLibTypes.Void), mod.CorLibTypes.Object.TypeDefOrRef)));
        ctor.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        return ctor;
    }

    private static byte[] WriteModuleBytes(ModuleDef mod)
    {
        using var ms = new MemoryStream();
        mod.Write(ms);
        return ms.ToArray();
    }

    private static byte[] WrapGResources(string entryName, byte[] bamlBytes)
    {
        var wrapped = new byte[4 + bamlBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(wrapped, bamlBytes.Length);
        Buffer.BlockCopy(bamlBytes, 0, wrapped, 4, bamlBytes.Length);

        using var ms = new MemoryStream();
        using (var writer = new ResourceWriter(ms))
        {
            writer.AddResourceData(entryName, "ResourceTypeCode.Stream", wrapped);
            writer.Generate();
        }
        return ms.ToArray();
    }

    private static byte[] ExtractSingleGResourceEntry(ModuleDef mod, string entryName)
    {
        var gRes = mod.Resources.OfType<EmbeddedResource>().Single(r => r.Name.String.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase));
        using var ms = new MemoryStream(gRes.CreateReader().ToArray(), writable: false);
        using var reader = new ResourceReader(ms);
        reader.GetResourceData(entryName, out _, out var data);
        var len = BinaryPrimitives.ReadInt32LittleEndian(data);
        return data.AsSpan(4, len).ToArray();
    }

    private static BamlDocument ReadSingleBaml(ModuleDef mod)
    {
        var gRes = mod.Resources.OfType<EmbeddedResource>().Single(r => r.Name.String.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase));
        using var ms = new MemoryStream(gRes.CreateReader().ToArray(), writable: false);
        using var reader = new ResourceReader(ms);
        var e = reader.GetEnumerator();
        e.MoveNext().ShouldBeTrue();
        reader.GetResourceData((string)e.Key, out _, out var data);
        var len = BinaryPrimitives.ReadInt32LittleEndian(data);
        BamlDocument.TryRead(data.AsSpan(4, len), out var doc, out var err).ShouldBeTrue(err);
        return doc!;
    }

    private static List<string> CollectAllLdstrs(TypeDef type)
    {
        var list = new List<string>();
        foreach (var m in type.Methods)
        {
            if (!m.HasBody)
                continue;
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldstr && ins.Operand is string s)
                    list.Add(s);
            }
        }
        return list;
    }

    private static void AssertNoFormatChars(string value)
    {
        foreach (var ch in value)
            char.GetUnicodeCategory(ch).ShouldNotBe(UnicodeCategory.Format);
    }
}
