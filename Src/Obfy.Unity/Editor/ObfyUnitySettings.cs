using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Obfy.Unity.Editor
{
    /// <summary>
    /// Project-level Obfy settings stored at <c>Assets/Obfy/ObfyUnitySettings.asset</c>.
    /// Editable via <b>Project Settings &rarr; Obfy</b> or the Inspector.
    /// </summary>
    public sealed class ObfyUnitySettings : ScriptableObject
    {
        public const string DefaultAssetPath = "Assets/Obfy/ObfyUnitySettings.asset";

        [Header("Build Pipeline")]
        public bool enabled = true;
        public bool obfuscateDevelopmentBuilds = false;
        public bool failBuildOnError = true;
        public string obfyCliPath = string.Empty;
        public string customConfigPath = string.Empty;

        [Header("Protection")]
        public string level = "Standard";
        public bool enableStringEncryption = true;
        public bool enableConstantEncryption = true;
        public bool enableMbaExpressions = false;
        public bool enableControlFlow = true;
        public bool enableVirtualization = false;
        public bool reproducible = false;
        public string seed = string.Empty;

        [Header("Assemblies & Outputs")]
        public List<string> targetAssemblies = new List<string>
        {
            "Assembly-CSharp.dll",
            "Assembly-CSharp-firstpass.dll"
        };
        public List<string> excludedAssemblies = new List<string>();
        public bool emitSymbolMap = true;
        public string symbolMapPath = "Library/Obfy/obfy-symbol-map.json";
        public bool generateLinkXml = true;
        public string linkXmlPath = "Assets/Obfy/link.xml";

        public static ObfyUnitySettings LoadOrCreate()
        {
            var existing = AssetDatabase.LoadAssetAtPath<ObfyUnitySettings>(DefaultAssetPath);
            if (existing != null)
                return existing;

            var dir = Path.GetDirectoryName(DefaultAssetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var asset = CreateInstance<ObfyUnitySettings>();
            AssetDatabase.CreateAsset(asset, DefaultAssetPath);
            AssetDatabase.SaveAssets();
            return asset;
        }

        public ObfyUnityCliPlanner.BuildConfig ToBuildConfig(bool isIl2Cpp)
        {
            return new ObfyUnityCliPlanner.BuildConfig
            {
                Enabled = enabled,
                ObfuscateDevelopmentBuilds = obfuscateDevelopmentBuilds,
                IsIl2Cpp = isIl2Cpp,
                CustomConfigPath = customConfigPath ?? string.Empty,
                Level = level ?? "Standard",
                EnableStringEncryption = enableStringEncryption,
                EnableConstantEncryption = enableConstantEncryption,
                EnableMbaExpressions = enableMbaExpressions,
                EnableControlFlow = enableControlFlow,
                EnableVirtualization = enableVirtualization,
                Reproducible = reproducible,
                Seed = seed ?? string.Empty,
                EmitSymbolMap = emitSymbolMap,
                SymbolMapPath = symbolMapPath ?? "Library/Obfy/obfy-symbol-map.json",
                GenerateLinkXml = generateLinkXml,
                LinkXmlPath = linkXmlPath ?? "Assets/Obfy/link.xml",
                TargetAssemblies = targetAssemblies != null ? new List<string>(targetAssemblies) : new List<string>(),
                ExcludedAssemblies = excludedAssemblies != null ? new List<string>(excludedAssemblies) : new List<string>()
            };
        }
    }
}
