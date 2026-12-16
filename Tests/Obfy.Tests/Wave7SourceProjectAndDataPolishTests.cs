using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Batch 7A verification tests for OBF-045 (.csproj-aware SourceProcessor),
/// OBF-018 (StringEncryption CacheStrings opt-out and caller-derived per-site salt),
/// OBF-020 (DependencyEmbedding Deflate compression and caller AssemblyLoadContext isolation),
/// and settings/config/schema contract parity.
/// </summary>
public class Wave7SourceProjectAndDataPolishTests
{
    #region OBF-045: .csproj-Aware SourceProcessor

    [Fact]
    public async Task SourceProcessor_LoadAsync_HonorsCsprojDefineConstantsLangVersionAndExternalReferences()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf045-proj");
        try
        {
            var extLibDir = Path.Combine(root, "libs");
            var extLibDll = CoreServicesTestSupport.CompileLibrary(
                extLibDir,
                "ExternalRefLib",
                """
                namespace ExternalRefLib;

                public static class Greeter
                {
                    public static string Welcome(string value) => $"Hi, {value}!";
                }
                """);

            var projRefDir = Path.Combine(root, "ProjectRefLib");
            var projRefOutDir = Path.Combine(projRefDir, "bin", "Release", "net10.0");
            Directory.CreateDirectory(projRefDir);
            await File.WriteAllTextAsync(
                Path.Combine(projRefDir, "ProjectRefLib.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>ProjectRefLib</AssemblyName>
                  </PropertyGroup>
                </Project>
                """);
            var projRefDll = CoreServicesTestSupport.CompileLibrary(
                projRefOutDir,
                "ProjectRefLib",
                """
                namespace ProjectRefLib;

                public static class Formatter
                {
                    public static string Format(string input) => input.ToUpperInvariant();
                }
                """);

            var appDir = Path.Combine(root, "MyApp");
            var objDir = Path.Combine(appDir, "obj");
            Directory.CreateDirectory(objDir);

            // Junk generated C# under obj/ that must be ignored when .csproj context is discovered.
            await File.WriteAllTextAsync(
                Path.Combine(objDir, "BrokenGenerated.cs"),
                "this is invalid c# inside obj and must be skipped;");

            await File.WriteAllTextAsync(
                Path.Combine(appDir, "MyApp.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Library</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <LangVersion>12</LangVersion>
                    <Nullable>enable</Nullable>
                    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                    <DefineConstants>MY_FEATURE</DefineConstants>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\ProjectRefLib\ProjectRefLib.csproj" />
                    <Reference Include="ExternalRefLib">
                      <HintPath>..\libs\ExternalRefLib.dll</HintPath>
                    </Reference>
                  </ItemGroup>
                </Project>
                """);

            const string appSource = """
                #nullable enable
                namespace MyApp;

                public static class AppRunner
                {
                    public static string Run()
                    {
                #if MY_FEATURE
                        return InternalFeature.ActiveFeatureHelper();
                #else
                        return MissingBranchType.ShouldNeverCompile();
                #endif
                    }
                }

                #if MY_FEATURE
                internal sealed class Widget(string label)
                {
                    public string Label => label;
                }

                internal static class InternalFeature
                {
                    internal static string ActiveFeatureHelper()
                    {
                        int[] nums = [1, 2, 3];
                        string? formatted = ProjectRefLib.Formatter.Format("ada");
                        var widget = new Widget("active-feature-secret-token");
                        var total = nums.Length + SumUnsafe(2);
                        return ExternalRefLib.Greeter.Welcome($"{formatted}-{widget.Label}-{total}");
                    }

                    private static unsafe int SumUnsafe(int value)
                    {
                        int* ptr = &value;
                        return *ptr + 1;
                    }
                }
                #endif
                """;
            await File.WriteAllTextAsync(Path.Combine(appDir, "Program.cs"), appSource);

            var projectContext = SourceProcessor.TryLoadProjectContext(appDir);
            projectContext.ShouldNotBeNull();
            projectContext.ParseOptions.LanguageVersion.ShouldBe(LanguageVersion.CSharp12);
            projectContext.ParseOptions.PreprocessorSymbolNames.ShouldContain("MY_FEATURE");
            projectContext.ParseOptions.PreprocessorSymbolNames.ShouldContain("NET10_0");
            projectContext.ParseOptions.PreprocessorSymbolNames.ShouldContain("NET10_0_OR_GREATER");
            projectContext.ParseOptions.PreprocessorSymbolNames.ShouldContain("NETCOREAPP");
            projectContext.NullableContextOptions.ShouldBe(NullableContextOptions.Enable);
            projectContext.AllowUnsafeBlocks.ShouldBeTrue();

            var settings = CoreServicesTestSupport.AllOff();
            var processor = new SourceProcessor(NullLogger<SourceProcessor>.Instance);
            var pipelineContext = await processor.LoadAsync(appDir, settings);

            pipelineContext.Compilation.ShouldNotBeNull();
            pipelineContext.Compilation.SyntaxTrees.Count().ShouldBe(1);

            var errors = pipelineContext.Compilation.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();
            errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

            var extType = pipelineContext.Compilation.GetTypeByMetadataName("ExternalRefLib.Greeter");
            extType.ShouldNotBeNull();
            extType.TypeKind.ShouldBe(TypeKind.Class);

            var projType = pipelineContext.Compilation.GetTypeByMetadataName("ProjectRefLib.Formatter");
            projType.ShouldNotBeNull();
            projType.TypeKind.ShouldBe(TypeKind.Class);

            // End-to-end source obfuscation: symbols and strings inside #if MY_FEATURE are transformed cleanly.
            var obfDir = Path.Combine(root, "ObfOut");
            var obfSettings = CoreServicesTestSupport.AllOff();
            obfSettings.SymbolRenaming.Enabled = true;
            obfSettings.SymbolRenaming.Mode = NamingMode.Sequential;
            obfSettings.SymbolRenaming.PreservePublicApi = true;
            obfSettings.StringEncryption.Enabled = true;
            obfSettings.StringEncryption.CacheStrings = false;

            using var container = CoreServicesTestSupport.BuildContainer();
            var result = await container.Resolve<IObfuscationService>()
                .ObfuscateAsync(appDir, obfDir, obfSettings);

            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.SymbolMap.Keys.ShouldContain(k => k.Contains("ActiveFeatureHelper", StringComparison.Ordinal));

            var obfuscatedCs = await File.ReadAllTextAsync(Path.Combine(obfDir, "Program.cs"));
            obfuscatedCs.ShouldNotContain("ActiveFeatureHelper", Case.Sensitive);
            obfuscatedCs.ShouldNotContain("active-feature-secret-token", Case.Sensitive);

            // Recompile obfuscated source with the same .csproj parse/compile settings and verify identical runtime result.
            var obfCompilation = CSharpCompilation.Create(
                "MyAppObfuscated",
                Directory.GetFiles(obfDir, "*.cs", SearchOption.AllDirectories)
                    .Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), projectContext.ParseOptions, p)),
                projectContext.MetadataReferences,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: projectContext.NullableContextOptions,
                    allowUnsafe: projectContext.AllowUnsafeBlocks));

            var compileOutDir = Path.Combine(root, "CompileCheck");
            Directory.CreateDirectory(compileOutDir);
            File.Copy(extLibDll, Path.Combine(compileOutDir, Path.GetFileName(extLibDll)), overwrite: true);
            File.Copy(projRefDll, Path.Combine(compileOutDir, Path.GetFileName(projRefDll)), overwrite: true);
            var emittedAppDll = Path.Combine(compileOutDir, "MyAppObfuscated.dll");
            var emit = obfCompilation.Emit(emittedAppDll);
            emit.Success.ShouldBeTrue(string.Join(
                Environment.NewLine,
                emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

            var runtimeValue = ExecuteStaticStringMethodInCollectibleAlc(
                emittedAppDll, "MyApp.AppRunner", "Run");
            runtimeValue.ShouldBe("Hi, ADA-active-feature-secret-token-6!");
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task SourceProcessor_LoadAsync_SingleFileWithAssetsJson_ResolvesNuGetCompileReferenceAndTfmDefines()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf045-assets");
        try
        {
            var pkgRoot = Path.Combine(root, "packages");
            var pkgLibDir = Path.Combine(pkgRoot, "mynugetpkg", "1.2.3", "lib", "net8.0");
            CoreServicesTestSupport.CompileLibrary(
                pkgLibDir,
                "MyNuGetPkg",
                """
                namespace MyNuGetPkg;

                public static class TokenMaker
                {
                    public static string Make() => "from-assets-json";
                }
                """);

            var projDir = Path.Combine(root, "SingleFileProject");
            var objDir = Path.Combine(projDir, "obj");
            Directory.CreateDirectory(objDir);

            await File.WriteAllTextAsync(
                Path.Combine(projDir, "SingleFileProject.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <LangVersion>latest</LangVersion>
                  </PropertyGroup>
                </Project>
                """);

            var escapedPkgRoot = pkgRoot.Replace("\\", "\\\\");
            var assetsJson = $$"""
                {
                  "version": 3,
                  "targets": {
                    "net8.0": {
                      "MyNuGetPkg/1.2.3": {
                        "type": "package",
                        "compile": {
                          "lib/net8.0/MyNuGetPkg.dll": {}
                        }
                      }
                    }
                  },
                  "libraries": {
                    "MyNuGetPkg/1.2.3": {
                      "type": "package",
                      "path": "mynugetpkg/1.2.3"
                    }
                  },
                  "packageFolders": {
                    "{{escapedPkgRoot}}": {}
                  }
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(objDir, "project.assets.json"), assetsJson);

            var subDir = Path.Combine(projDir, "Features");
            Directory.CreateDirectory(subDir);
            var singleFile = Path.Combine(subDir, "Feature.cs");
            await File.WriteAllTextAsync(
                singleFile,
                """
                namespace SingleFileProject.Features;

                public static class Feature
                {
                    public static string GetToken()
                    {
                #if NET8_0 && NET8_0_OR_GREATER && !NET10_0_OR_GREATER
                        return MyNuGetPkg.TokenMaker.Make();
                #else
                        return UnknownSymbolOutsideNet8.Fail();
                #endif
                    }
                }
                """);

            var processor = new SourceProcessor(NullLogger<SourceProcessor>.Instance);
            var context = await processor.LoadAsync(singleFile, CoreServicesTestSupport.AllOff());

            context.Compilation.ShouldNotBeNull();
            var errors = context.Compilation.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();
            errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

            var pkgType = context.Compilation.GetTypeByMetadataName("MyNuGetPkg.TokenMaker");
            pkgType.ShouldNotBeNull();
            pkgType.TypeKind.ShouldBe(TypeKind.Class);
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task SourceProcessor_LoadAsync_StandaloneFileWithoutCsproj_PreservesDefaultBehavior()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf045-standalone");
        try
        {
            var standaloneFile = Path.Combine(root, "Standalone.cs");
            await File.WriteAllTextAsync(
                standaloneFile,
                """
                namespace Standalone;

                public static class Helper
                {
                    public static string Greet() => "hello standalone";
                }
                """);

            SourceProcessor.TryLoadProjectContext(standaloneFile).ShouldBeNull();

            var context = await new SourceProcessor(NullLogger<SourceProcessor>.Instance)
                .LoadAsync(standaloneFile, CoreServicesTestSupport.AllOff());

            context.Compilation.ShouldNotBeNull();
            context.Compilation.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ShouldBeEmpty();
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task SourceProcessor_LoadAsync_ExcludesHostTpaAssemblyWithSameSimpleName()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf045-selfname");
        try
        {
            var projDir = Path.Combine(root, "SelfNamed");
            Directory.CreateDirectory(projDir);
            await File.WriteAllTextAsync(
                Path.Combine(projDir, "Obfy.Core.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>Obfy.Core</AssemblyName>
                  </PropertyGroup>
                </Project>
                """);

            await File.WriteAllTextAsync(
                Path.Combine(projDir, "PipelineContext.cs"),
                """
                namespace Obfy.Core.Pipeline;

                public sealed class PipelineContext
                {
                    public string Tag => "self-defined";
                }
                """);

            var projectContext = SourceProcessor.TryLoadProjectContext(projDir);
            projectContext.ShouldNotBeNull();
            projectContext.AssemblyName.ShouldBe("Obfy.Core");
            projectContext.MetadataReferences.ShouldNotContain(r =>
                string.Equals(
                    Path.GetFileNameWithoutExtension(r.Display ?? string.Empty),
                    "Obfy.Core",
                    StringComparison.OrdinalIgnoreCase));

            var loaded = await new SourceProcessor(NullLogger<SourceProcessor>.Instance)
                .LoadAsync(projDir, CoreServicesTestSupport.AllOff());
            loaded.Compilation.ShouldNotBeNull();
            var errors = loaded.Compilation.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();
            errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Theory]
    [InlineData("netstandard2.0;net8.0", ".NETStandard,Version=v2.0", "StdPkg", "Net8Pkg")]
    [InlineData("net48;net8.0", ".NETFramework,Version=v4.8", "Fx48Pkg", "Net8Pkg")]
    [InlineData("net461;net8.0", ".NETFramework,Version=v4.6.1", "Fx461Pkg", "Net8Pkg")]
    [InlineData("netcoreapp3.1;net8.0", ".NETCoreApp,Version=v3.1", "Core31Pkg", "Net8Pkg")]
    public async Task SourceProcessor_MultiTfmAssetsJson_MatchesFullFormNuGetTargetKey(
        string targetFrameworks,
        string fullNuGetTargetKey,
        string expectedPkgType,
        string otherPkgType)
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf045-multitfm");
        try
        {
            var pkgRoot = Path.Combine(root, "packages");
            var primaryPkgDir = Path.Combine(pkgRoot, "primarypkg", "1.0.0", "lib", "any");
            var otherPkgDir = Path.Combine(pkgRoot, "otherpkg", "1.0.0", "lib", "net8.0");

            CoreServicesTestSupport.CompileLibrary(
                primaryPkgDir,
                expectedPkgType,
                $$"""
                namespace {{expectedPkgType}};
                public static class Marker { public static string Name => "{{expectedPkgType}}"; }
                """);

            CoreServicesTestSupport.CompileLibrary(
                otherPkgDir,
                otherPkgType,
                $$"""
                namespace {{otherPkgType}};
                public static class Marker { public static string Name => "{{otherPkgType}}"; }
                """);

            var projDir = Path.Combine(root, "MultiTfmApp");
            var objDir = Path.Combine(projDir, "obj");
            Directory.CreateDirectory(objDir);

            await File.WriteAllTextAsync(
                Path.Combine(projDir, "MultiTfmApp.csproj"),
                $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>{{targetFrameworks}}</TargetFrameworks>
                  </PropertyGroup>
                </Project>
                """);

            var escapedPkgRoot = pkgRoot.Replace("\\", "\\\\");
            var assetsJson = $$"""
                {
                  "version": 3,
                  "targets": {
                    "net8.0": {
                      "{{otherPkgType}}/1.0.0": {
                        "type": "package",
                        "compile": {
                          "lib/net8.0/{{otherPkgType}}.dll": {}
                        }
                      }
                    },
                    "{{fullNuGetTargetKey}}": {
                      "{{expectedPkgType}}/1.0.0": {
                        "type": "package",
                        "compile": {
                          "lib/any/{{expectedPkgType}}.dll": {}
                        }
                      }
                    }
                  },
                  "libraries": {
                    "{{expectedPkgType}}/1.0.0": {
                      "type": "package",
                      "path": "primarypkg/1.0.0"
                    },
                    "{{otherPkgType}}/1.0.0": {
                      "type": "package",
                      "path": "otherpkg/1.0.0"
                    }
                  },
                  "packageFolders": {
                    "{{escapedPkgRoot}}": {}
                  }
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(objDir, "project.assets.json"), assetsJson);
            await File.WriteAllTextAsync(Path.Combine(projDir, "Class1.cs"), "public class Class1 {}");

            var projectContext = SourceProcessor.TryLoadProjectContext(projDir);
            projectContext.ShouldNotBeNull();
            projectContext.MetadataReferences.ShouldContain(r =>
                string.Equals(Path.GetFileNameWithoutExtension(r.Display ?? string.Empty), expectedPkgType, StringComparison.OrdinalIgnoreCase));
            projectContext.MetadataReferences.ShouldNotContain(r =>
                string.Equals(Path.GetFileNameWithoutExtension(r.Display ?? string.Empty), otherPkgType, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task SourceProjectContext_SkipsDebugAndMismatchedTfmPropertyGroups_AndIgnoresMacroOverrides()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf045-cond");
        try
        {
            var projDir = Path.Combine(root, "CondProj");
            Directory.CreateDirectory(projDir);

            await File.WriteAllTextAsync(
                Path.Combine(projDir, "CondProj.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFrameworks>netstandard2.0;net48</TargetFrameworks>
                    <LangVersion>12</LangVersion>
                    <DefineConstants>PRIMARY_DEF</DefineConstants>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
                    <DefineConstants>$(DefineConstants);DEBUG;MY_DEBUG</DefineConstants>
                    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(Configuration)|$(Platform)' == 'Debug|AnyCPU'">
                    <DefineConstants>WIPED_BY_DEBUG</DefineConstants>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(TargetFramework)' == 'net48'">
                    <DefineConstants>ONLY_NET48</DefineConstants>
                    <LangVersion>7.3</LangVersion>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(TargetFramework)' == 'netstandard2.0'">
                    <DefineConstants>$(DefineConstants);ONLY_NETSTD20</DefineConstants>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(SomeVar)' == 'true'">
                    <TargetFramework>$(DefaultTfm)</TargetFramework>
                    <TargetFrameworks></TargetFrameworks>
                    <OutputType>$(CustomOutputType)</OutputType>
                  </PropertyGroup>
                </Project>
                """);

            await File.WriteAllTextAsync(Path.Combine(projDir, "Entry.cs"), "public static class Entry { public static void Main() {} }");

            var projectContext = SourceProcessor.TryLoadProjectContext(projDir);
            projectContext.ShouldNotBeNull();

            projectContext.OutputKind.ShouldBe(OutputKind.ConsoleApplication);
            projectContext.AllowUnsafeBlocks.ShouldBeFalse();
            projectContext.ParseOptions.LanguageVersion.ShouldBe(LanguageVersion.CSharp12);

            var defines = projectContext.ParseOptions.PreprocessorSymbolNames.ToHashSet(StringComparer.Ordinal);
            defines.ShouldContain("PRIMARY_DEF");
            defines.ShouldContain("ONLY_NETSTD20");
            defines.ShouldContain("NETSTANDARD2_0");
            defines.ShouldNotContain("DEBUG");
            defines.ShouldNotContain("MY_DEBUG");
            defines.ShouldNotContain("WIPED_BY_DEBUG");
            defines.ShouldNotContain("ONLY_NET48");
            defines.ShouldNotContain("NET48");
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    #endregion

    #region OBF-018: StringEncryption CacheStrings Opt-Out & Caller-Derived Salt

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task StringEncryption_CacheStringsFalse_OmitsCacheFieldAndExecutesIdentically(EncryptionAlgorithm algorithm)
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf018-nocache");
        try
        {
            var inputDll = CoreServicesTestSupport.CompileLibrary(
                root,
                "StringSubject",
                """
                namespace StringSubject;

                public static class Messages
                {
                    public static string First() => "classified-token-alpha";
                    public static string Second() => "classified-token-beta";
                    public static string Empty() => "";
                    public static string Format(string name) => "prefix-" + name + "-π";
                }
                """);

            var outputDll = Path.Combine(root, "StringSubject.obf.dll");
            var settings = CoreServicesTestSupport.AllOff();
            settings.StringEncryption.Enabled = true;
            settings.StringEncryption.Algorithm = algorithm;
            settings.StringEncryption.CacheStrings = false;
            settings.StringEncryption.InlineStrings = false;
            settings.StringEncryption.MinStringLength = 1;

            using var container = CoreServicesTestSupport.BuildContainer();
            var result = await container.Resolve<IObfuscationService>()
                .ObfuscateAsync(inputDll, outputDll, settings);

            result.Success.ShouldBeTrue(result.ErrorMessage);

            using (var module = ModuleDefMD.Load(outputDll))
            {
                var decryptor = module.Types.FirstOrDefault(
                    t => t.Namespace == "Obfy.Runtime" && t.Name == "<StringDecryptor>");
                decryptor.ShouldNotBeNull();

                decryptor.FindField("_c").ShouldBeNull();
                decryptor.Fields.ShouldNotContain(f => f.FieldType.FullName == "System.String[]");

                var cctor = decryptor.FindStaticConstructor();
                cctor.ShouldNotBeNull();
                cctor.Body.Instructions.ShouldNotContain(i =>
                    i.OpCode == OpCodes.Newarr &&
                    i.Operand as ITypeDefOrRef != null &&
                    ((ITypeDefOrRef)i.Operand).FullName == "System.String");

                var decryptMethods = decryptor.Methods
                    .Where(m => m.Name.String.StartsWith("Decrypt", StringComparison.Ordinal))
                    .ToList();
                decryptMethods.ShouldNotBeEmpty();
                foreach (var decryptMethod in decryptMethods)
                {
                    decryptMethod.MethodSig.Params.Count.ShouldBe(2);
                    decryptMethod.Body.Instructions.ShouldNotContain(
                        i => (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Stsfld) &&
                             i.Operand as IField != null &&
                             ((IField)i.Operand).FieldSig != null &&
                             ((IField)i.Operand).FieldSig.Type.FullName == "System.String[]");
                }
            }

            var first = ExecuteStaticStringMethodInCollectibleAlc(outputDll, "StringSubject.Messages", "First");
            var second = ExecuteStaticStringMethodInCollectibleAlc(outputDll, "StringSubject.Messages", "Second");
            var empty = ExecuteStaticStringMethodInCollectibleAlc(outputDll, "StringSubject.Messages", "Empty");
            var formatted = ExecuteStaticStringMethodInCollectibleAlc(outputDll, "StringSubject.Messages", "Format", "ada");

            first.ShouldBe("classified-token-alpha");
            second.ShouldBe("classified-token-beta");
            empty.ShouldBe(string.Empty);
            formatted.ShouldBe("prefix-ada-π");
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task StringEncryption_CallerDerivedSiteSalt_EmitsDistinctSaltsAndSurvivesConstantEncryptionAndInputGuard()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf018-salt");
        try
        {
            var inputDll = CoreServicesTestSupport.CompileLibrary(
                root,
                "SaltSubject",
                """
                namespace SaltSubject;

                public static class DuplicateSites
                {
                    public static string Alpha() => "shared-secret-value-for-salt-test";
                    public static string Beta() => "shared-secret-value-for-salt-test";
                    public static string Gamma() => "another-distinct-string-value";
                }
                """);

            // 1. Inspect raw StringEncryption IL before ConstantEncryption splits integers.
            using (var module = ModuleDefMD.Load(inputDll))
            {
                var strSettings = CoreServicesTestSupport.AllOff();
                strSettings.StringEncryption.Enabled = true;
                strSettings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
                strSettings.StringEncryption.CacheStrings = false;
                strSettings.StringEncryption.InlineStrings = false;

                var ctx = PipelineContext.ForAssembly(module, strSettings);
                var strResult = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                    .ObfuscateAsync(ctx);
                strResult.Success.ShouldBeTrue(strResult.ErrorMessage);

                var duplicateSites = module.Types.First(t => t.Name == "DuplicateSites");
                var alphaCall = ExtractDecryptCallSiteArgs(duplicateSites.FindMethod("Alpha")!);
                var betaCall = ExtractDecryptCallSiteArgs(duplicateSites.FindMethod("Beta")!);

                alphaCall.SiteSalt.ShouldNotBe(0);
                betaCall.SiteSalt.ShouldNotBe(0);
                alphaCall.SiteSalt.ShouldNotBe(betaCall.SiteSalt);
                alphaCall.EncodedIndex.ShouldNotBe(betaCall.EncodedIndex);
            }

            // 2. Run StringEncryption (no cache) + ConstantEncryption + SymbolRenaming end-to-end.
            var fullOutDll = Path.Combine(root, "SaltSubject.obf.dll");
            var fullSettings = CoreServicesTestSupport.AllOff();
            fullSettings.StringEncryption.Enabled = true;
            fullSettings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256;
            fullSettings.StringEncryption.CacheStrings = false;
            fullSettings.StringEncryption.InlineStrings = false;
            fullSettings.ConstantEncryption.Enabled = true;
            fullSettings.SymbolRenaming.Enabled = true;
            fullSettings.SymbolRenaming.PreservePublicApi = true;

            using var container = CoreServicesTestSupport.BuildContainer();
            var fullResult = await container.Resolve<IObfuscationService>()
                .ObfuscateAsync(inputDll, fullOutDll, fullSettings);

            fullResult.Success.ShouldBeTrue(fullResult.ErrorMessage);

            // Runtime execution succeeds (ConstantEncryption must skip both (encodedIndex, siteSalt) args safely).
            ExecuteStaticStringMethodInCollectibleAlc(fullOutDll, "SaltSubject.DuplicateSites", "Alpha")
                .ShouldBe("shared-secret-value-for-salt-test");
            ExecuteStaticStringMethodInCollectibleAlc(fullOutDll, "SaltSubject.DuplicateSites", "Beta")
                .ShouldBe("shared-secret-value-for-salt-test");
            ExecuteStaticStringMethodInCollectibleAlc(fullOutDll, "SaltSubject.DuplicateSites", "Gamma")
                .ShouldBe("another-distinct-string-value");

            // ProtectedInputGuard must still recognize the renamed 2-arg cacheless decryptor module.
            var guarded = await ProtectedInputGuard.FindProtectedInputAsync(
                [fullOutDll], [], CancellationToken.None);
            guarded.ShouldBe(fullOutDll);
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    #endregion

    #region OBF-020: DependencyEmbedding Deflate Compression & Caller ALC Isolation

    [Fact]
    public async Task DependencyEmbedding_CompressesPayloadWithDeflate_AndIsolatesResolutionToCallerAssemblyLoadContext()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf020-embed");
        try
        {
            var depSimpleName = $"EmbeddedDep_{Guid.NewGuid():N}";
            var depCode = GenerateHighlyCompressibleDependencySource(depSimpleName);

            var buildDir = Path.Combine(root, "build");
            var depDll = CoreServicesTestSupport.CompileLibrary(buildDir, depSimpleName, depCode);
            var rawDepBytes = await File.ReadAllBytesAsync(depDll);

            var hostDll = CoreServicesTestSupport.CompileLibrary(
                buildDir,
                "PluginHost",
                $$"""
                namespace PluginHost;

                public static class Worker
                {
                    public static string Run(string caller) => {{depSimpleName}}.Payload.Compute(caller);
                }
                """,
                depDll);

            var runnerDll = CompileConsoleDll(
                buildDir,
                "PluginRunner",
                $$"""
                using System;

                namespace PluginRunner;

                public static class Program
                {
                    public static void Main()
                    {
                        Console.WriteLine({{depSimpleName}}.Payload.Compute("child-proc"));
                    }
                }
                """,
                depDll);

            // Output to isolated directories where the raw dependency DLL is NOT present.
            var hostOutDir = Path.Combine(root, "host-out");
            var hostObfDll = Path.Combine(hostOutDir, "PluginHost.obf.dll");
            Directory.CreateDirectory(hostOutDir);

            var embedSettings = CoreServicesTestSupport.AllOff();
            embedSettings.DependencyEmbedding.Enabled = true;
            embedSettings.DependencyEmbedding.IncludePatterns = [$"{depSimpleName}.dll"];

            using var container = CoreServicesTestSupport.BuildContainer();
            var service = container.Resolve<IObfuscationService>();

            var hostResult = await service.ObfuscateAsync(hostDll, hostObfDll, embedSettings);
            hostResult.Success.ShouldBeTrue(hostResult.ErrorMessage);
            File.Exists(Path.Combine(hostOutDir, $"{depSimpleName}.dll")).ShouldBeFalse();

            // Assert compressed+encrypted embedded resource is noticeably smaller than the raw dependency DLL.
            using (var obfMod = ModuleDefMD.Load(hostObfDll))
            {
                var resource = obfMod.Resources
                    .OfType<EmbeddedResource>()
                    .FirstOrDefault(r => r.Name.String == $"Obfy.Embedded.{depSimpleName}.dll");
                resource.ShouldNotBeNull();

                var resourceBytes = resource.CreateReader().ToArray();
                resourceBytes.Length.ShouldBeLessThan((int)(rawDepBytes.Length * 0.85),
                    $"Expected Deflate-compressed+encrypted resource ({resourceBytes.Length} B) to be significantly smaller than raw DLL ({rawDepBytes.Length} B).");

                var embedType = obfMod.Types.FirstOrDefault(
                    t => t.Namespace == "Obfy.Runtime" && t.Name == "<Embed>");
                embedType.ShouldNotBeNull();
                embedType.FindMethod("Resolve").ShouldNotBeNull();
                embedType.FindMethod("OnResolving").ShouldNotBeNull();
                embedType.FindMethod("Inflate").ShouldNotBeNull();
                embedType.FindMethod("LoadAssembly").ShouldNotBeNull();
            }

            // 1. Caller-ALC isolation: dependency loads ONLY inside the custom collectible ALC, never Default.
            AssemblyLoadContext.Default.Assemblies
                .Any(a => string.Equals(a.GetName().Name, depSimpleName, StringComparison.OrdinalIgnoreCase))
                .ShouldBeFalse();

            var (alcResult, weakAlc, defaultHadDepAfter, customHadDep) =
                ExecutePluginHostInCollectibleAlc(hostObfDll, depSimpleName);

            alcResult.ShouldBe("payload:alc:990");
            customHadDep.ShouldBeTrue();
            defaultHadDepAfter.ShouldBeFalse("Embedded dependency must resolve into caller's AssemblyLoadContext, not Default.");

            for (var i = 0; i < 15 && weakAlc.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            weakAlc.IsAlive.ShouldBeFalse("Collectible AssemblyLoadContext must unload cleanly without root leaks.");

            // 2. Child-process runtime execution with NO dependency DLL on disk anywhere near the runner output.
            var runnerOutDir = Path.Combine(root, "runner-out");
            var runnerObfDll = Path.Combine(runnerOutDir, "PluginRunner.obf.dll");
            Directory.CreateDirectory(runnerOutDir);

            var runnerResult = await service.ObfuscateAsync(runnerDll, runnerObfDll, embedSettings);
            runnerResult.Success.ShouldBeTrue(runnerResult.ErrorMessage);
            File.Exists(Path.Combine(runnerOutDir, $"{depSimpleName}.dll")).ShouldBeFalse();

            var hostRcSrc = Path.ChangeExtension(typeof(Wave7SourceProjectAndDataPolishTests).Assembly.Location, ".runtimeconfig.json");
            File.Copy(hostRcSrc, Path.ChangeExtension(runnerObfDll, ".runtimeconfig.json"), overwrite: true);

            var (exitCode, stdout, stderr) = RunDotnet(runnerObfDll, runnerOutDir);
            exitCode.ShouldBe(0, $"stderr: {stderr}");
            stdout.Trim().ShouldBe("payload:child-proc:990");
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    [Theory]
    [InlineData("net10.0", "System.IO.Compression", "b77a5c561934e089", "System.Runtime.Loader", "b03f5f7f11d50a3a")]
    [InlineData("netcoreapp3.1", "System.IO.Compression", "b77a5c561934e089", "System.Runtime.Loader", "b03f5f7f11d50a3a")]
    [InlineData("netstandard2.0@net10.0", "netstandard", "cc7b13ffcd2ddd51", null, null)]
    [InlineData("net48", "System", "b77a5c561934e089", null, null)]
    [InlineData("net461", "System", "b77a5c561934e089", null, null)]
    public void FrameworkReferences_RoutesCompressionAndAssemblyLoadContextWithExactTokens(
        string targetName,
        string expectedCompressionScope,
        string expectedCompressionToken,
        string? expectedAlcScope,
        string? expectedAlcToken)
    {
        var tf = TargetFramework.Find(targetName);
        if (tf is null)
        {
            if (targetName == "net10.0")
                tf.ShouldNotBeNull("net10.0 target framework pack must exist on test host.");
            return;
        }

        ModuleDefUser module = targetName switch
        {
            "net10.0" => CreateModule("System.Runtime", new Version(10, 0, 0, 0), "b03f5f7f11d50a3a"),
            "netcoreapp3.1" => CreateModule("System.Runtime", new Version(4, 2, 2, 0), "b03f5f7f11d50a3a"),
            "netstandard2.0@net10.0" => CreateModule("netstandard", new Version(2, 0, 0, 0), "cc7b13ffcd2ddd51"),
            _ => CreateModule("mscorlib", new Version(4, 0, 0, 0), "b77a5c561934e089")
        };

        using var facades = new FacadeSet(tf.RuntimeDirectories);

        foreach (var (ns, typeName) in new[]
                 {
                     ("System.IO.Compression", "DeflateStream"),
                     ("System.IO.Compression", "CompressionMode")
                 })
        {
            var typeRef = FrameworkReferences.Type(module, ns, typeName);
            var scope = typeRef.ResolutionScope.ShouldBeAssignableTo<AssemblyRef>()!;
            scope.Name.String.ShouldBe(expectedCompressionScope);
            scope.PublicKeyOrToken.Token.ToString().ShouldBe(expectedCompressionToken);
            facades.ResolveType(scope.Name.String, $"{ns}.{typeName}").ShouldNotBeNull(
                $"{ns}.{typeName} missing from {scope.Name} on {targetName}");
            if (facades.AssemblyVersion(scope.Name.String) is { } available)
                (available >= scope.Version).ShouldBeTrue($"{scope.Name} version {available} < {scope.Version}");
        }

        if (expectedAlcScope is not null && expectedAlcToken is not null)
        {
            var alcRef = FrameworkReferences.Type(module, "System.Runtime.Loader", "AssemblyLoadContext");
            var alcScope = alcRef.ResolutionScope.ShouldBeAssignableTo<AssemblyRef>()!;
            alcScope.Name.String.ShouldBe(expectedAlcScope);
            alcScope.PublicKeyOrToken.Token.ToString().ShouldBe(expectedAlcToken);
            facades.ResolveType(alcScope.Name.String, "System.Runtime.Loader.AssemblyLoadContext").ShouldNotBeNull(
                $"AssemblyLoadContext missing from {alcScope.Name} on {targetName}");
            if (facades.AssemblyVersion(alcScope.Name.String) is { } availableAlc)
                (availableAlc >= alcScope.Version).ShouldBeTrue($"{alcScope.Name} version {availableAlc} < {alcScope.Version}");
        }
    }

    [Fact]
    public async Task DependencyEmbedding_Inflate_RejectsPayloadsExceeding512MiB()
    {
        var root = CoreServicesTestSupport.NewTempDirectory("obf020-inflate-limit");
        try
        {
            var depSimpleName = $"OversizeDep_{Guid.NewGuid():N}";
            var depDll = CoreServicesTestSupport.CompileLibrary(
                root,
                depSimpleName,
                $$"""
                namespace {{depSimpleName}};
                public static class Probe { public static int Ping() => 1; }
                """);
            var hostDll = CoreServicesTestSupport.CompileLibrary(
                root,
                "HostApp",
                $$"""
                namespace HostApp;
                public static class Runner { public static int Run() => {{depSimpleName}}.Probe.Ping(); }
                """,
                depDll);
            var outDll = Path.Combine(root, "out", "HostApp.obf.dll");

            var settings = CoreServicesTestSupport.AllOff();
            settings.DependencyEmbedding.Enabled = true;

            using var container = CoreServicesTestSupport.BuildContainer();
            var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(hostDll, outDll, settings);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var alc = new AssemblyLoadContext($"inflate-guard-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outDll);
                var embedType = asm.GetType("Obfy.Runtime.<Embed>", throwOnError: true)!;
                var inflate = embedType.GetMethod("Inflate", BindingFlags.NonPublic | BindingFlags.Static)!;

                // Header encoding uncompressedLen = 512 MiB + 1 (0x20000001 little-endian)
                var crafted = new byte[] { 0x01, 0x00, 0x00, 0x20, 0x03, 0x00 };
                var tie = Should.Throw<TargetInvocationException>(() => inflate.Invoke(null, [crafted]));
                tie.InnerException.ShouldBeOfType<ArgumentException>();
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(root);
        }
    }

    #endregion

    #region Settings, Clone, ApplyLevel & ConfigLoader Sync

    [Fact]
    public void Settings_CacheStringsAndAntiDebugStealth_DefaultsCloneApplyLevelAndConfigLoaderRoundTrip()
    {
        var defaults = new ObfySettings();
        defaults.StringEncryption.CacheStrings.ShouldBeTrue();
        defaults.Protection.AntiDebugStealth.ShouldBeFalse();

        // Preset defaults + ApplyLevel reset on non-Custom levels.
        foreach (var preset in new[]
                 {
                     ObfuscationLevel.Minimal,
                     ObfuscationLevel.Standard,
                     ObfuscationLevel.Aggressive
                 })
        {
            var presetSettings = ObfySettings.ForLevel(preset);
            presetSettings.StringEncryption.CacheStrings.ShouldBeTrue();
            presetSettings.Protection.AntiDebugStealth.ShouldBeFalse();
            ObfyConfigLoader.DiffersFromPreset(presetSettings).ShouldBeFalse();

            var cacheModified = presetSettings.Clone();
            cacheModified.StringEncryption.CacheStrings = false;
            ObfyConfigLoader.DiffersFromPreset(cacheModified).ShouldBeTrue();

            var stealthModified = presetSettings.Clone();
            stealthModified.Protection.AntiDebugStealth = true;
            ObfyConfigLoader.DiffersFromPreset(stealthModified).ShouldBeTrue();

            // Re-applying a non-Custom level restores both shared flags.
            cacheModified.Protection.AntiDebugStealth = true;
            cacheModified.ApplyLevel();
            cacheModified.StringEncryption.CacheStrings.ShouldBeTrue();
            cacheModified.Protection.AntiDebugStealth.ShouldBeFalse();
        }

        // Custom level preserves both flags across Clone() and ApplyLevel().
        var custom = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { CacheStrings = false },
            Protection = { AntiDebugStealth = true }
        };
        custom.ApplyLevel();
        custom.StringEncryption.CacheStrings.ShouldBeFalse();
        custom.Protection.AntiDebugStealth.ShouldBeTrue();

        var cloned = custom.Clone();
        cloned.StringEncryption.CacheStrings.ShouldBeFalse();
        cloned.Protection.AntiDebugStealth.ShouldBeTrue();
        cloned.StringEncryption.CacheStrings = true;
        cloned.Protection.AntiDebugStealth = false;
        custom.StringEncryption.CacheStrings.ShouldBeFalse();
        custom.Protection.AntiDebugStealth.ShouldBeTrue();

        // ObfyConfigLoader JSON deserialization accepts camelCase cacheStrings & antiDebugStealth.
        const string json = """
            {
              "level": "Standard",
              "stringEncryption": {
                "cacheStrings": false
              },
              "protection": {
                "antiDebugStealth": true
              }
            }
            """;
        var loadResult = ObfyConfigLoader.LoadFromJson(json, requireKnownKey: true);
        loadResult.UnknownKeys.ShouldBeEmpty();
        loadResult.Settings.StringEncryption.CacheStrings.ShouldBeFalse();
        loadResult.Settings.Protection.AntiDebugStealth.ShouldBeTrue();
    }

    #endregion

    #region Helpers

    private static ModuleDefUser CreateModule(string corlibName, Version version, string token)
    {
        var corlib = new AssemblyRefUser(corlibName, version, new PublicKeyToken(token), UTF8String.Empty);
        return new ModuleDefUser("Subject", Guid.NewGuid(), corlib);
    }

    private static (int EncodedIndex, int SiteSalt) ExtractDecryptCallSiteArgs(MethodDef method)
    {
        var ins = method.Body.Instructions;
        for (var i = 2; i < ins.Count; i++)
        {
            if ((ins[i].OpCode == OpCodes.Call || ins[i].OpCode == OpCodes.Callvirt) &&
                ins[i].Operand is IMethod callee &&
                callee.Name.String.StartsWith("Decrypt", StringComparison.Ordinal) &&
                callee.DeclaringType?.Name == "<StringDecryptor>")
            {
                ins[i - 2].IsLdcI4().ShouldBeTrue();
                ins[i - 1].IsLdcI4().ShouldBeTrue();
                return (ins[i - 2].GetLdcI4Value(), ins[i - 1].GetLdcI4Value());
            }
        }

        throw new InvalidOperationException($"Expected <StringDecryptor>.Decrypt*(int, int) call in {method.FullName}.");
    }

    private static string GenerateHighlyCompressibleDependencySource(string nsName)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"namespace {nsName};");
        sb.AppendLine();
        sb.AppendLine("public static class Payload");
        sb.AppendLine("{");
        sb.AppendLine("    public static string Compute(string caller)");
        sb.AppendLine("    {");
        sb.AppendLine("        var sum = 0;");
        for (var i = 0; i < 45; i++)
            sb.AppendLine($"        sum += Helper_{i:D2}();");
        sb.AppendLine("        return $\"payload:{caller}:{sum}\";");
        sb.AppendLine("    }");
        sb.AppendLine();
        for (var i = 0; i < 45; i++)
        {
            sb.AppendLine($"    private static int Helper_{i:D2}() => \"{nsName}-compressible-metadata-block-{i:D2}\".Length > 0 ? {i} : 0;");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string CompileConsoleDll(
        string directory,
        string assemblyName,
        string source,
        params string[] referencePaths)
    {
        Directory.CreateDirectory(directory);
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .Concat(referencePaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));
        var path = Path.Combine(directory, assemblyName + ".dll");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join(
            Environment.NewLine,
            emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ExecuteStaticStringMethodInCollectibleAlc(
        string assemblyPath,
        string typeFullName,
        string methodName,
        params object?[] args)
    {
        var baseDir = Path.GetDirectoryName(assemblyPath)!;
        var alc = new AssemblyLoadContext($"Exec-{Guid.NewGuid():N}", isCollectible: true);
        alc.Resolving += (context, name) =>
        {
            if (!string.IsNullOrEmpty(name.Name))
            {
                var candidate = Path.Combine(baseDir, name.Name + ".dll");
                if (File.Exists(candidate))
                    return context.LoadFromAssemblyPath(candidate);
            }

            return null;
        };

        try
        {
            var asm = alc.LoadFromAssemblyPath(assemblyPath);
            var type = asm.GetType(typeFullName, throwOnError: true)!;
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
            return (string)method.Invoke(null, args)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Output, WeakReference AlcRef, bool DefaultHadDepAfter, bool CustomHadDep)
        ExecutePluginHostInCollectibleAlc(string hostObfPath, string depSimpleName)
    {
        var alc = new AssemblyLoadContext($"PluginIso-{Guid.NewGuid():N}", isCollectible: true);
        var weakAlc = new WeakReference(alc, trackResurrection: false);
        try
        {
            var hostAsm = alc.LoadFromAssemblyPath(hostObfPath);
            var workerType = hostAsm.GetType("PluginHost.Worker", throwOnError: true)!;
            var runMethod = workerType.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
            var result = (string)runMethod.Invoke(null, ["alc"])!;

            var customHasDep = alc.Assemblies
                .Any(a => string.Equals(a.GetName().Name, depSimpleName, StringComparison.OrdinalIgnoreCase));
            var defaultHasDep = AssemblyLoadContext.Default.Assemblies
                .Any(a => string.Equals(a.GetName().Name, depSimpleName, StringComparison.OrdinalIgnoreCase));

            return (result, weakAlc, defaultHasDep, customHasDep);
        }
        finally
        {
            alc.Unload();
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunDotnet(string dllPath, string workingDirectory)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        using var process = Process.Start(psi);
        process.ShouldNotBeNull();
        var stdoutTask = process!.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit(15000).ShouldBeTrue("Child dotnet process timed out.");
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    #endregion
}
