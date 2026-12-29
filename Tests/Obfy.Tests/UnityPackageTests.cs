using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Xml.Linq;
using Autofac;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Contract, Roslyn compilation, and end-to-end pipeline tests for the first-class Unity Package Manager
/// package (<c>Src/Obfy.Unity</c>, <c>com.obfy.unity</c>). Runs cross-platform on Windows, Linux, and macOS.
/// </summary>
public sealed class UnityPackageTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string UnityPackageRoot = Path.Combine(RepoRoot, "Src", "Obfy.Unity");
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-unity-pkg-{Guid.NewGuid():N}");

    public UnityPackageTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void UpmManifestAndAsmdefs_AreValidAndSyncedWithVersionJson()
    {
        var packageJsonPath = Path.Combine(UnityPackageRoot, "package.json");
        File.Exists(packageJsonPath).ShouldBeTrue();

        using var pkgDoc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
        var pkg = pkgDoc.RootElement;
        pkg.GetProperty("name").GetString().ShouldBe("com.obfy.unity");
        pkg.GetProperty("version").GetString().ShouldBe(ReadProductVersion());
        pkg.GetProperty("displayName").GetString().ShouldNotBeNullOrWhiteSpace();
        pkg.GetProperty("unity").GetString().ShouldNotBeNullOrWhiteSpace();
        pkg.GetProperty("license").GetString().ShouldBe("MIT");

        var runtimeAsmdef = Path.Combine(UnityPackageRoot, "Runtime", "Obfy.Unity.Runtime.asmdef");
        var editorAsmdef = Path.Combine(UnityPackageRoot, "Editor", "Obfy.Unity.Editor.asmdef");
        File.Exists(runtimeAsmdef).ShouldBeTrue();
        File.Exists(editorAsmdef).ShouldBeTrue();

        using var rtDoc = JsonDocument.Parse(File.ReadAllText(runtimeAsmdef));
        rtDoc.RootElement.GetProperty("name").GetString().ShouldBe("Obfy.Unity.Runtime");
        rtDoc.RootElement.GetProperty("noEngineReferences").GetBoolean().ShouldBeTrue();

        using var edDoc = JsonDocument.Parse(File.ReadAllText(editorAsmdef));
        edDoc.RootElement.GetProperty("name").GetString().ShouldBe("Obfy.Unity.Editor");
        edDoc.RootElement.GetProperty("includePlatforms").EnumerateArray()
            .Select(e => e.GetString()).ShouldContain("Editor");
        edDoc.RootElement.GetProperty("references").EnumerateArray()
            .Select(e => e.GetString()).ShouldContain("Obfy.Unity.Runtime");
    }

    [Fact]
    public void UnityRuntimeAndEditorSources_CompileCleanlyAndImplementBuildHooks()
    {
        var (runtimeDll, stubsDll, editorDll) = CompileUnityPackageAssemblies();

        var alc = new AssemblyLoadContext($"unity-pkg-check-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            alc.LoadFromAssemblyPath(runtimeDll);
            alc.LoadFromAssemblyPath(stubsDll);
            var editorAsm = alc.LoadFromAssemblyPath(editorDll);
            var processorType = editorAsm.GetType("Obfy.Unity.Editor.ObfyBuildProcessor");
            processorType.ShouldNotBeNull();

            var ifaceNames = processorType!.GetInterfaces().Select(i => i.FullName).ToArray();
            ifaceNames.ShouldContain("UnityEditor.Build.IPreprocessBuildWithReport");
            ifaceNames.ShouldContain("UnityEditor.Build.IPostBuildPlayerScriptDLLs");

            var settingsType = editorAsm.GetType("Obfy.Unity.Editor.ObfyUnitySettings");
            settingsType.ShouldNotBeNull();
            settingsType!.BaseType!.FullName.ShouldBe("UnityEngine.ScriptableObject");

            var providerType = editorAsm.GetType("Obfy.Unity.Editor.ObfySettingsProvider");
            providerType.ShouldNotBeNull();
            providerType!.GetMethod("CreateProvider", BindingFlags.Public | BindingFlags.Static).ShouldNotBeNull();
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task UnityPlanner_FiltersTargets_GeneratesValidConfig_MergesLinkXml_AndObfuscatesPlayerDll()
    {
        var (runtimeDll, stubsDll, editorDll) = CompileUnityPackageAssemblies();

        var alc = new AssemblyLoadContext($"unity-pkg-run-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            alc.LoadFromAssemblyPath(runtimeDll);
            alc.LoadFromAssemblyPath(stubsDll);
            var editorAsm = alc.LoadFromAssemblyPath(editorDll);
            var plannerType = editorAsm.GetType("Obfy.Unity.Editor.ObfyUnityCliPlanner")!;
            var buildConfigType = plannerType.GetNestedType("BuildConfig")!;

            // 1. Verify target assembly filtering skips engine/BCL/excluded DLLs.
            var stagingDir = Path.Combine(_tempDir, "StagingManaged");
            Directory.CreateDirectory(stagingDir);
            File.WriteAllBytes(Path.Combine(stagingDir, "UnityEngine.CoreModule.dll"), [1]);
            File.WriteAllBytes(Path.Combine(stagingDir, "Unity.TextMeshPro.dll"), [1]);
            File.WriteAllBytes(Path.Combine(stagingDir, "System.Core.dll"), [1]);
            File.WriteAllBytes(Path.Combine(stagingDir, "mscorlib.dll"), [1]);
            File.WriteAllBytes(Path.Combine(stagingDir, "Assembly-CSharp.dll"), [1]);
            File.WriteAllBytes(Path.Combine(stagingDir, "Assembly-CSharp-firstpass.dll"), [1]);
            File.WriteAllBytes(Path.Combine(stagingDir, "IgnoredPlugin.dll"), [1]);

            var cfg = Activator.CreateInstance(buildConfigType)!;
            buildConfigType.GetProperty("IsIl2Cpp")!.SetValue(cfg, true);
            buildConfigType.GetProperty("EnableVirtualization")!.SetValue(cfg, true);
            buildConfigType.GetProperty("Reproducible")!.SetValue(cfg, true);
            buildConfigType.GetProperty("Seed")!.SetValue(cfg, "unity-ci-seed");
            buildConfigType.GetProperty("ExcludedAssemblies")!.SetValue(cfg, new List<string> { "Assembly-CSharp-firstpass.dll" });

            var selected = (List<string>)plannerType.GetMethod("SelectTargetAssemblies")!
                .Invoke(null, [stagingDir, cfg])!;
            selected.Select(Path.GetFileName).ShouldBe(["Assembly-CSharp.dll"]);

            // 2. Verify CLI arguments (multi-DLL adds --closed-set, --reproducible, --seed, --map).
            var args = (List<string>)plannerType.GetMethod("BuildCliArguments")!.Invoke(null, [
                new List<string> { "Assembly-CSharp.dll", "Game.Domain.dll" },
                "outDir",
                "obfy.unity.json",
                "map.json",
                cfg
            ])!;
            args.ShouldContain("--closed-set");
            args.ShouldContain("--reproducible");
            args.ShouldContain("--seed");
            args.ShouldContain("unity-ci-seed");
            args.ShouldContain("--map");
            args.ShouldContain("map.json");

            // 3. Verify GenerateConfigJson produces valid ObfySettings via ObfyConfigLoader.
            var configJson = (string)plannerType.GetMethod("GenerateConfigJson")!.Invoke(null, [cfg])!;
            var configFile = Path.Combine(_tempDir, "obfy.unity.json");
            await File.WriteAllTextAsync(configFile, configJson);

            var loaded = await ObfyConfigLoader.LoadFromFileAsync(configFile);
            loaded.UnknownKeys.ShouldBeEmpty();
            var loadedSettings = loaded.Settings;
            loadedSettings.RuntimeProfile.ShouldBe(RuntimeProfile.UnityIl2Cpp);
            loadedSettings.Reproducible.ShouldBeTrue();
            loadedSettings.Seed.ShouldBe("unity-ci-seed");
            loadedSettings.Virtualization.Enabled.ShouldBeTrue();
            loadedSettings.StringEncryption.InlineStrings.ShouldBeTrue();
            loadedSettings.Exclusions.Namespaces.ShouldContain("UnityEngine.*");

            // 4. End-to-end: compile a realistic Unity Assembly-CSharp.dll using Obfy.Unity.Runtime attributes
            //    and obfuscate it with the generated Unity config.
            var gameSource = """
                using System;
                using Obfy.Attributes;

                namespace UnityEngine
                {
                    public class Object { }
                    public class Component : Object { }
                    public class Behaviour : Component { }
                    public class MonoBehaviour : Behaviour { }
                    [AttributeUsage(AttributeTargets.Field)]
                    public sealed class SerializeField : Attribute { }
                }

                namespace MyGame
                {
                    public class PlayerController : UnityEngine.MonoBehaviour
                    {
                        [UnityEngine.SerializeField]
                        private int moveSpeed = 7;

                        private string SecretBanner() => "unity-upm-secret-42";

                        public void Awake() { }

                        [ObfyKeep]
                        public string RunCheck() => SecretBanner() + ":" + ComputeBonus(moveSpeed);

                        [ObfyVirtualize]
                        private int ComputeBonus(int speed) => (speed * 6) + 3;
                    }
                }
                """;

            var playerDll = CompileUnityGameAssembly(gameSource, runtimeDll, "Assembly-CSharp");
            var obfOutDir = Path.Combine(_tempDir, "ObfOut");
            Directory.CreateDirectory(obfOutDir);
            var obfPlayerDll = Path.Combine(obfOutDir, "Assembly-CSharp.dll");

            using var container = CreateCoreContainer();
            var service = container.Resolve<IObfuscationService>();
            var result = await service.ObfuscateAsync(playerDll, obfPlayerDll, loadedSettings);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            // Inspect obfuscated DLL: UnityEngine + [ObfyKeep] preserved, Obfy.Attributes stripped, string hidden.
            using (var mod = ModuleDefMD.Load(File.ReadAllBytes(obfPlayerDll)))
            {
                mod.Types.ShouldContain(t => t.FullName == "UnityEngine.MonoBehaviour");
                var player = mod.Types.FirstOrDefault(t => t.Methods.Any(m => m.Name == "RunCheck"));
                player.ShouldNotBeNull("ObfyKeep method RunCheck must stay preserved");
                player!.Fields.ShouldContain(f => f.Name == "moveSpeed");
                player.Methods.ShouldContain(m => m.Name == "Awake");
                player.Methods.ShouldNotContain(m => m.Name == "SecretBanner");

                // Declarative Obfy.Attributes custom attributes must be stripped automatically.
                var remainingObfyAttrs = mod.Types
                    .SelectMany(t => t.Methods.SelectMany(m => m.CustomAttributes))
                    .Where(a => a.AttributeType.Namespace == "Obfy.Attributes")
                    .ToList();
                remainingObfyAttrs.ShouldBeEmpty();
            }

            // Verify link.xml was generated by UnityLinkXmlGenerator and merges idempotently via ObfyUnityCliPlanner.MergeLinkXml.
            var generatedLinkXml = Path.Combine(obfOutDir, "link.xml");
            File.Exists(generatedLinkXml).ShouldBeTrue("UnityIl2Cpp run with helpers must emit link.xml");

            var existingLinkXml = Path.Combine(_tempDir, "Assets", "Obfy", "link.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(existingLinkXml)!);
            await File.WriteAllTextAsync(existingLinkXml, "<linker><assembly fullname=\"ExistingCustom\"><type fullname=\"KeepMe\" preserve=\"all\" /></assembly></linker>");

            var mergeMethod = plannerType.GetMethod("MergeLinkXml")!;
            mergeMethod.Invoke(null, [generatedLinkXml, existingLinkXml]);
            var firstCount = XDocument.Load(existingLinkXml).Descendants("type").Count();
            // Merging a second time must be idempotent (no duplicate <type> nodes).
            mergeMethod.Invoke(null, [generatedLinkXml, existingLinkXml]);
            var mergedDoc = XDocument.Load(existingLinkXml);
            mergedDoc.Descendants("type").Count().ShouldBe(firstCount);
            mergedDoc.Descendants("assembly").ShouldContain(e => (string?)e.Attribute("fullname") == "ExistingCustom");
            mergedDoc.Descendants("assembly").ShouldContain(e => (string?)e.Attribute("fullname") == "Assembly-CSharp");

            // Execute obfuscated game assembly to verify runtime correctness!
            var runAlc = new AssemblyLoadContext($"unity-game-run-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = runAlc.LoadFromAssemblyPath(obfPlayerDll);
                var playerType = asm.GetTypes().Single(t => t.GetMethod("RunCheck") is not null);
                var instance = Activator.CreateInstance(playerType)!;
                ((string)playerType.GetMethod("RunCheck")!.Invoke(instance, null)!).ShouldBe("unity-upm-secret-42:45");
            }
            finally
            {
                runAlc.Unload();
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    private (string RuntimeDll, string StubsDll, string EditorDll) CompileUnityPackageAssemblies()
    {
        var baseRefs = GetBaseMetadataReferences();

        // 1. Compile Obfy.Unity.Runtime.dll (zero Unity engine references).
        var runtimeFiles = Directory.GetFiles(Path.Combine(UnityPackageRoot, "Runtime"), "*.cs", SearchOption.AllDirectories);
        var runtimeTrees = runtimeFiles.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f)).ToArray();
        var runtimeDll = Path.Combine(_tempDir, "Obfy.Unity.Runtime.dll");
        EmitCompilation("Obfy.Unity.Runtime", runtimeTrees, baseRefs, runtimeDll);

        // 2. Compile minimal UnityEngine/UnityEditor API stubs so Obfy.Unity.Editor compiles cleanly under Roslyn.
        const string unityApiStubs = """
            using System;
            using System.Collections.Generic;
            namespace UnityEngine
            {
                public class Object { }
                public class ScriptableObject : Object
                {
                    public static T CreateInstance<T>() where T : ScriptableObject, new() => new T();
                }
                [AttributeUsage(AttributeTargets.Field)]
                public sealed class HeaderAttribute : Attribute { public HeaderAttribute(string header) { } }
                public static class Application { public static string dataPath => ""; }
                public static class Debug
                {
                    public static void Log(object message) { }
                    public static void LogWarning(object message) { }
                    public static void LogError(object message) { }
                }
                public static class GUILayout { public static bool Button(string text) => false; }
            }
            namespace UnityEditor
            {
                public enum BuildTarget { StandaloneWindows64 = 19 }
                public enum BuildTargetGroup { Standalone = 1 }
                [Flags] public enum BuildOptions { None = 0, Development = 1 }
                public enum ScriptingImplementation { Mono2x = 0, IL2CPP = 1 }
                public enum MessageType { None, Info, Warning, Error }
                public enum SettingsScope { User, Project }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class SettingsProviderAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class MenuItemAttribute : Attribute { public MenuItemAttribute(string itemName) { } }
                public static class BuildPipeline { public static BuildTargetGroup GetBuildTargetGroup(BuildTarget target) => BuildTargetGroup.Standalone; }
                public static class PlayerSettings { public static ScriptingImplementation GetScriptingBackend(BuildTargetGroup group) => ScriptingImplementation.IL2CPP; }
                public static class AssetDatabase
                {
                    public static T LoadAssetAtPath<T>(string assetPath) where T : UnityEngine.Object => null!;
                    public static void CreateAsset(UnityEngine.Object asset, string path) { }
                    public static void SaveAssets() { }
                }
                public static class EditorUtility { public static void SetDirty(UnityEngine.Object target) { } }
                public static class SettingsService { public static void OpenProjectSettings(string settingsPath) { } }
                public sealed class SerializedProperty { public bool NextVisible(bool enterChildren) => false; }
                public sealed class SerializedObject
                {
                    public SerializedObject(UnityEngine.Object obj) { }
                    public void Update() { }
                    public SerializedProperty GetIterator() => new SerializedProperty();
                    public bool ApplyModifiedProperties() => false;
                }
                public sealed class SettingsProvider
                {
                    public SettingsProvider(string path, SettingsScope scopes) { }
                    public string label = "";
                    public HashSet<string> keywords = new HashSet<string>();
                    public Action<string> guiHandler = _ => { };
                }
                public static class EditorGUILayout
                {
                    public static void HelpBox(string message, MessageType type) { }
                    public static void PropertyField(SerializedProperty property, bool includeChildren) { }
                    public static void Space() { }
                    public sealed class HorizontalScope : IDisposable { public void Dispose() { } }
                }
            }
            namespace UnityEditor.Build
            {
                public interface IOrderedCallback { int callbackOrder { get; } }
                public interface IPreprocessBuildWithReport : IOrderedCallback { void OnPreprocessBuild(UnityEditor.Build.Reporting.BuildReport report); }
                public interface IPostBuildPlayerScriptDLLs : IOrderedCallback { void OnPostBuildPlayerScriptDLLs(UnityEditor.Build.Reporting.BuildReport report); }
                public sealed class BuildFailedException : Exception { public BuildFailedException(string message) : base(message) { } }
            }
            namespace UnityEditor.Build.Reporting
            {
                public struct BuildFile { public string path; }
                public struct BuildSummary { public UnityEditor.BuildTarget platform; public UnityEditor.BuildOptions options; }
                public sealed class BuildReport
                {
                    public BuildSummary summary;
                    public BuildFile[] GetFiles() => Array.Empty<BuildFile>();
                }
            }
            """;

        var stubsDll = Path.Combine(_tempDir, "UnityStubs.dll");
        EmitCompilation("UnityStubs", [CSharpSyntaxTree.ParseText(unityApiStubs)], baseRefs, stubsDll);

        // 3. Compile Obfy.Unity.Editor.dll against Obfy.Unity.Runtime + UnityStubs.
        var editorFiles = Directory.GetFiles(Path.Combine(UnityPackageRoot, "Editor"), "*.cs", SearchOption.AllDirectories);
        var editorTrees = editorFiles.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f)).ToArray();
        var editorRefs = baseRefs.Concat(
        [
            MetadataReference.CreateFromFile(runtimeDll),
            MetadataReference.CreateFromFile(stubsDll)
        ]).ToArray();

        var editorDll = Path.Combine(_tempDir, "Obfy.Unity.Editor.dll");
        EmitCompilation("Obfy.Unity.Editor", editorTrees, editorRefs, editorDll);

        return (runtimeDll, stubsDll, editorDll);
    }

    private string CompileUnityGameAssembly(string source, string runtimeAttributesDll, string assemblyName)
    {
        var refs = GetBaseMetadataReferences()
            .Append(MetadataReference.CreateFromFile(runtimeAttributesDll))
            .ToArray();
        var outPath = Path.Combine(_tempDir, assemblyName + ".dll");
        EmitCompilation(assemblyName, [CSharpSyntaxTree.ParseText(source)], refs, outPath);
        return outPath;
    }

    private static void EmitCompilation(string assemblyName, SyntaxTree[] trees, MetadataReference[] refs, string outputPath)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var emit = compilation.Emit(outputPath);
        var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToList();
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, errors));
    }

    private static MetadataReference[] GetBaseMetadataReferences()
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Private.CoreLib.dll",
            "System.Runtime.dll",
            "System.Console.dll",
            "System.Linq.dll",
            "System.Collections.dll",
            "System.Diagnostics.Process.dll",
            "System.ComponentModel.Primitives.dll",
            "System.Xml.XDocument.dll",
            "System.Private.Xml.Linq.dll",
            "System.Private.Xml.dll",
            "netstandard.dll"
        };

        return tpa
            .Where(p => wanted.Contains(Path.GetFileName(p)))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();
    }

    private static IContainer CreateCoreContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(NullLoggerFactory.Instance).As<ILoggerFactory>().SingleInstance();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    private static string ReadProductVersion()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "version.json")));
        var root = doc.RootElement;
        return $"{root.GetProperty("major").GetInt32()}.{root.GetProperty("minor").GetInt32()}.{root.GetProperty("patch").GetInt32()}";
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find repository root.");
    }
}
