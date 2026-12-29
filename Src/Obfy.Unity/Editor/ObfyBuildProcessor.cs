using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Obfy.Unity.Editor
{
    /// <summary>
    /// Unity player build hook that obfuscates staged managed player assemblies right after script
    /// compilation and strictly before Mono packaging or IL2CPP C++ code generation.
    /// </summary>
    public sealed class ObfyBuildProcessor : IPreprocessBuildWithReport, IPostBuildPlayerScriptDLLs
    {
        public int callbackOrder => 100;

        private static bool s_isDevelopmentBuild;
        private static bool s_isIl2Cpp;
        private static BuildTarget s_activeTarget;

        public void OnPreprocessBuild(BuildReport report)
        {
            s_activeTarget = report.summary.platform;
            s_isDevelopmentBuild = (report.summary.options & BuildOptions.Development) != 0;
            var group = BuildPipeline.GetBuildTargetGroup(report.summary.platform);
            var backend = PlayerSettings.GetScriptingBackend(group);
            s_isIl2Cpp = backend == ScriptingImplementation.IL2CPP;
        }

        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            var settings = AssetDatabase.LoadAssetAtPath<ObfyUnitySettings>(ObfyUnitySettings.DefaultAssetPath);
            if (settings == null || !settings.enabled)
                return;

            if (s_isDevelopmentBuild && !settings.obfuscateDevelopmentBuilds)
            {
                Debug.Log("[Obfy] Skipping obfuscation on Development build (enable 'Obfuscate Development Builds' in Project Settings -> Obfy to override).");
                return;
            }

            var stagingDir = LocateStagingManagedDirectory(report);
            if (string.IsNullOrEmpty(stagingDir))
            {
                Debug.LogWarning("[Obfy] Could not locate staged player managed DLL directory; skipping obfuscation.");
                return;
            }

            var config = settings.ToBuildConfig(s_isIl2Cpp);
            var targets = ObfyUnityCliPlanner.SelectTargetAssemblies(stagingDir, config);
            if (targets.Count == 0)
            {
                Debug.Log("[Obfy] No matching player assemblies found in " + stagingDir);
                return;
            }

            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var workDir = Path.Combine(projectRoot, "Library", "Obfy", "StagingOutput");
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            Directory.CreateDirectory(workDir);

            string configPath;
            if (!string.IsNullOrWhiteSpace(config.CustomConfigPath))
            {
                configPath = Path.IsPathRooted(config.CustomConfigPath)
                    ? config.CustomConfigPath
                    : Path.Combine(projectRoot, config.CustomConfigPath);
            }
            else
            {
                configPath = Path.Combine(projectRoot, "Library", "Obfy", "obfy.unity.generated.json");
                Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                File.WriteAllText(configPath, ObfyUnityCliPlanner.GenerateConfigJson(config), Encoding.UTF8);
            }

            var mapPath = string.IsNullOrWhiteSpace(config.SymbolMapPath)
                ? string.Empty
                : (Path.IsPathRooted(config.SymbolMapPath)
                    ? config.SymbolMapPath
                    : Path.Combine(projectRoot, config.SymbolMapPath));

            var args = ObfyUnityCliPlanner.BuildCliArguments(targets, workDir, configPath, mapPath, config);
            var cliPath = ObfyUnityCliPlanner.ResolveCliExecutable(settings.obfyCliPath);

            Debug.Log($"[Obfy] Protecting {targets.Count} player assembly(ies) for {s_activeTarget} ({(s_isIl2Cpp ? "IL2CPP" : "Mono")}) using {cliPath}...");

            var exitCode = RunCliProcess(cliPath, args, projectRoot, out var stdout, out var stderr);
            if (!string.IsNullOrWhiteSpace(stdout))
                Debug.Log("[Obfy] " + stdout.Trim());

            if (exitCode != 0)
            {
                var msg = $"[Obfy] Obfuscation failed with exit code {exitCode}: {stderr}";
                if (settings.failBuildOnError)
                    throw new BuildFailedException(msg);

                Debug.LogError(msg);
                return;
            }

            // Copy obfuscated player DLLs back into Unity's staging directory before Mono/IL2CPP consumes them.
            foreach (var originalDll in targets)
            {
                var fileName = Path.GetFileName(originalDll);
                var obfuscatedDll = Path.Combine(workDir, fileName);
                if (File.Exists(obfuscatedDll))
                {
                    File.Copy(obfuscatedDll, originalDll, overwrite: true);
                }
            }

            // Merge generated link.xml so UnityLinker keeps injected Obfy runtime helpers under IL2CPP stripping.
            var generatedLinkXml = Path.Combine(workDir, "link.xml");
            if (config.GenerateLinkXml && File.Exists(generatedLinkXml))
            {
                var destLinkXml = Path.IsPathRooted(config.LinkXmlPath)
                    ? config.LinkXmlPath
                    : Path.Combine(projectRoot, config.LinkXmlPath);
                ObfyUnityCliPlanner.MergeLinkXml(generatedLinkXml, destLinkXml);
                Debug.Log("[Obfy] Updated UnityLinker preservation rules at " + destLinkXml);
            }

            Debug.Log("[Obfy] Player assembly obfuscation completed cleanly.");
        }

        private static string LocateStagingManagedDirectory(BuildReport report)
        {
            if (report != null)
            {
                foreach (var file in report.GetFiles())
                {
                    if (file.path != null &&
                        file.path.EndsWith("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(file.path))
                    {
                        return Path.GetDirectoryName(file.path);
                    }
                }
            }

            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var candidates = new[]
            {
                Path.Combine(projectRoot, "Temp", "StagingArea", "Data", "Managed"),
                Path.Combine(projectRoot, "Temp", "StagingArea", "Managed"),
                Path.Combine(projectRoot, "Library", "Bee", "PlayerScriptAssemblies")
            };

            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate))
                    return candidate;
            }

            return string.Empty;
        }

        private static int RunCliProcess(
            string executable,
            IReadOnlyList<string> args,
            string workingDirectory,
            out string stdout,
            out string stderr)
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = JoinArguments(args),
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (var process = Process.Start(psi))
            {
                if (process == null)
                    throw new InvalidOperationException("Failed to start Obfy CLI process: " + executable);

                stdout = process.StandardOutput.ReadToEnd();
                stderr = process.StandardError.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode;
            }
        }

        private static string JoinArguments(IReadOnlyList<string> args)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                var arg = args[i] ?? string.Empty;
                if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0)
                {
                    sb.Append('"');
                    sb.Append(arg.Replace("\"", "\\\""));
                    sb.Append('"');
                }
                else
                {
                    sb.Append(arg);
                }
            }

            return sb.ToString();
        }
    }
}
