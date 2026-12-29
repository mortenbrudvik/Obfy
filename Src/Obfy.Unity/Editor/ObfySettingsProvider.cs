using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Obfy.Unity.Editor
{
    /// <summary>
    /// Integrates Obfy into Unity's <b>Project Settings &rarr; Obfy</b> window and <b>Tools &rarr; Obfy</b> menu.
    /// </summary>
    public static class ObfySettingsProvider
    {
        [SettingsProvider]
        public static SettingsProvider CreateProvider()
        {
            return new SettingsProvider("Project/Obfy", SettingsScope.Project)
            {
                label = "Obfy",
                keywords = new HashSet<string>(new[] { "Obfy", "Obfuscator", "IL2CPP", "Security", "Virtualization" }),
                guiHandler = _ =>
                {
                    var settings = ObfyUnitySettings.LoadOrCreate();
                    var serialized = new SerializedObject(settings);
                    serialized.Update();

                    EditorGUILayout.HelpBox(
                        "Obfy automatically protects managed player assemblies during Build via IPostBuildPlayerScriptDLLs before Mono/IL2CPP compilation.",
                        MessageType.Info);

                    var prop = serialized.GetIterator();
                    prop.NextVisible(true);
                    while (prop.NextVisible(false))
                    {
                        EditorGUILayout.PropertyField(prop, true);
                    }

                    if (serialized.ApplyModifiedProperties())
                        EditorUtility.SetDirty(settings);

                    EditorGUILayout.Space();
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button("Export obfy.json"))
                            ExportDefaultConfig(settings);

                        if (GUILayout.Button("Verify CLI"))
                            VerifyCli(settings);
                    }
                }
            };
        }

        [MenuItem("Tools/Obfy/Open Project Settings")]
        public static void OpenSettings()
        {
            ObfyUnitySettings.LoadOrCreate();
            SettingsService.OpenProjectSettings("Project/Obfy");
        }

        [MenuItem("Tools/Obfy/Export Unity obfy.json")]
        public static void ExportDefaultConfigMenu()
        {
            ExportDefaultConfig(ObfyUnitySettings.LoadOrCreate());
        }

        private static void ExportDefaultConfig(ObfyUnitySettings settings)
        {
            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var path = Path.Combine(projectRoot, "obfy.unity.json");
            var json = ObfyUnityCliPlanner.GenerateConfigJson(settings.ToBuildConfig(isIl2Cpp: true));
            File.WriteAllText(path, json, Encoding.UTF8);
            Debug.Log("[Obfy] Exported Unity-safe config to " + path);
        }

        private static void VerifyCli(ObfyUnitySettings settings)
        {
            var cli = ObfyUnityCliPlanner.ResolveCliExecutable(settings.obfyCliPath);
            Debug.Log("[Obfy] Resolved Obfy CLI path: " + cli);
        }
    }
}
