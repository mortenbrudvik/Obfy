using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Obfy.Unity.Editor
{
    /// <summary>
    /// Pure, engine-independent planner for Unity player build obfuscation: resolves staged managed DLLs,
    /// constructs <c>UnityIl2Cpp</c>-safe <c>obfy.json</c> configs and CLI invocations, and merges UnityLinker
    /// <c>link.xml</c> files idempotently. Tested directly in CI without requiring a Unity Editor process.
    /// </summary>
    public static class ObfyUnityCliPlanner
    {
        private static readonly string[] DefaultFrameworkPrefixes =
        {
            "UnityEngine",
            "UnityEditor",
            "Unity.",
            "System.",
            "Mono.",
            "Microsoft.",
            "mscorlib",
            "netstandard",
            "Newtonsoft."
        };

        /// <summary>Plain data transfer record for build-time obfuscation configuration.</summary>
        public sealed class BuildConfig
        {
            public bool Enabled { get; set; } = true;
            public bool ObfuscateDevelopmentBuilds { get; set; }
            public bool IsIl2Cpp { get; set; } = true;
            public string CustomConfigPath { get; set; } = string.Empty;
            public string Level { get; set; } = "Standard";
            public bool EnableVirtualization { get; set; }
            public bool EnableControlFlow { get; set; } = true;
            public bool EnableStringEncryption { get; set; } = true;
            public bool EnableConstantEncryption { get; set; } = true;
            public bool EnableMbaExpressions { get; set; }
            public bool Reproducible { get; set; }
            public string Seed { get; set; } = string.Empty;
            public bool EmitSymbolMap { get; set; } = true;
            public string SymbolMapPath { get; set; } = "Library/Obfy/obfy-symbol-map.json";
            public bool GenerateLinkXml { get; set; } = true;
            public string LinkXmlPath { get; set; } = "Assets/Obfy/link.xml";
            public List<string> TargetAssemblies { get; set; } = new List<string>
            {
                "Assembly-CSharp.dll",
                "Assembly-CSharp-firstpass.dll"
            };
            public List<string> ExcludedAssemblies { get; set; } = new List<string>();
        }

        /// <summary>
        /// Filters staged Unity player managed DLLs to the assemblies that should be passed to Obfy.
        /// Never returns Unity engine, .NET BCL, or explicitly excluded assemblies.
        /// </summary>
        public static List<string> SelectTargetAssemblies(string stagingManagedDir, BuildConfig config)
        {
            if (string.IsNullOrWhiteSpace(stagingManagedDir) || !Directory.Exists(stagingManagedDir))
                return new List<string>();

            var targetSet = new HashSet<string>(
                (config.TargetAssemblies ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(NormalizeDllName),
                StringComparer.OrdinalIgnoreCase);

            var excludeSet = new HashSet<string>(
                (config.ExcludedAssemblies ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(NormalizeDllName),
                StringComparer.OrdinalIgnoreCase);

            var allDlls = Directory.GetFiles(stagingManagedDir, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

            var selected = new List<string>();
            foreach (var dllPath in allDlls)
            {
                var fileName = Path.GetFileName(dllPath);
                if (string.IsNullOrEmpty(fileName))
                    continue;

                if (excludeSet.Contains(fileName))
                    continue;

                if (IsSystemOrEngineAssembly(fileName))
                    continue;

                if (targetSet.Count > 0 && !targetSet.Contains(fileName))
                    continue;

                selected.Add(dllPath);
            }

            return selected;
        }

        public static bool IsSystemOrEngineAssembly(string fileName)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName) ?? fileName;
            for (var i = 0; i < DefaultFrameworkPrefixes.Length; i++)
            {
                var prefix = DefaultFrameworkPrefixes[i];
                if (stem.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Generates a Unity-safe <c>obfy.json</c> payload tailored for IL2CPP or Mono player builds.
        /// </summary>
        public static string GenerateConfigJson(BuildConfig config)
        {
            var profile = config.IsIl2Cpp ? "UnityIl2Cpp" : "Default";
            var level = string.IsNullOrWhiteSpace(config.Level) ? "Standard" : config.Level.Trim();
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"level\": \"" + EscapeJson(level) + "\",");
            sb.AppendLine("  \"runtimeProfile\": \"" + profile + "\",");
            if (config.Reproducible)
                sb.AppendLine("  \"reproducible\": true,");
            if (!string.IsNullOrWhiteSpace(config.Seed))
                sb.AppendLine("  \"seed\": \"" + EscapeJson(config.Seed.Trim()) + "\",");
            sb.AppendLine("  \"symbolRenaming\": {");
            sb.AppendLine("    \"enabled\": true,");
            sb.AppendLine("    \"preservePublicApi\": false,");
            sb.AppendLine("    \"autoDetectFrameworks\": true,");
            sb.AppendLine("    \"preserveInternalsVisibleTo\": true");
            sb.AppendLine("  },");
            sb.AppendLine("  \"stringEncryption\": {");
            sb.AppendLine("    \"enabled\": " + BoolJson(config.EnableStringEncryption) + ",");
            sb.AppendLine("    \"algorithm\": \"Xor\",");
            sb.AppendLine("    \"inlineStrings\": " + BoolJson(config.IsIl2Cpp));
            sb.AppendLine("  },");
            sb.AppendLine("  \"constantEncryption\": {");
            sb.AppendLine("    \"enabled\": " + BoolJson(config.EnableConstantEncryption) + ",");
            sb.AppendLine("    \"enableMbaExpressions\": " + BoolJson(config.EnableMbaExpressions));
            sb.AppendLine("  },");
            sb.AppendLine("  \"controlFlow\": {");
            sb.AppendLine("    \"enabled\": " + BoolJson(config.EnableControlFlow));
            sb.AppendLine("  },");
            sb.AppendLine("  \"virtualization\": {");
            sb.AppendLine("    \"enabled\": " + BoolJson(config.EnableVirtualization));
            sb.AppendLine("  },");
            sb.AppendLine("  \"exclusions\": {");
            sb.AppendLine("    \"namespaces\": [\"UnityEngine\", \"UnityEngine.*\", \"Unity\", \"Unity.*\", \"TMPro\", \"TMPro.*\"],");
            sb.AppendLine("    \"attributes\": [\"UnityEngine.SerializeField\", \"UnityEngine.RuntimeInitializeOnLoadMethodAttribute\"]");
            sb.AppendLine("  }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        /// <summary>
        /// Builds the argument list passed to the <c>obfy</c> CLI for one or more staged player assemblies.
        /// Uses <c>--closed-set</c> automatically when obfuscating multiple player assemblies so cross-assembly
        /// references remain cohesive.
        /// </summary>
        public static List<string> BuildCliArguments(
            IReadOnlyList<string> targetDlls,
            string outputDirectory,
            string configJsonPath,
            string symbolMapPath,
            BuildConfig config)
        {
            if (targetDlls == null || targetDlls.Count == 0)
                throw new ArgumentException("At least one target assembly is required.", nameof(targetDlls));

            var args = new List<string>();
            for (var i = 0; i < targetDlls.Count; i++)
                args.Add(targetDlls[i]);

            args.Add("-c");
            args.Add(configJsonPath);
            args.Add("-o");
            args.Add(outputDirectory);

            if (targetDlls.Count > 1)
                args.Add("--closed-set");

            if (config.Reproducible)
                args.Add("--reproducible");

            if (!string.IsNullOrWhiteSpace(config.Seed))
            {
                args.Add("--seed");
                args.Add(config.Seed.Trim());
            }

            if (config.EmitSymbolMap && !string.IsNullOrWhiteSpace(symbolMapPath))
            {
                args.Add("--map");
                args.Add(symbolMapPath);
            }

            return args;
        }

        /// <summary>
        /// Resolves the <c>obfy</c> CLI executable from explicit setting, <c>OBFY_CLI_PATH</c>,
        /// <c>~/.dotnet/tools</c>, or <c>PATH</c>.
        /// </summary>
        public static string ResolveCliExecutable(string configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                return configuredPath.Trim();

            var envPath = Environment.GetEnvironmentVariable("OBFY_CLI_PATH");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
                return envPath.Trim();

            var isWindows = Path.DirectorySeparatorChar == '\\';
            var exeName = isWindows ? "obfy.exe" : "obfy";

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                var dotnetTool = Path.Combine(userProfile, ".dotnet", "tools", exeName);
                if (File.Exists(dotnetTool))
                    return dotnetTool;
            }

            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var parts = pathVar.Split(Path.PathSeparator);
            for (var i = 0; i < parts.Length; i++)
            {
                var dir = parts[i].Trim();
                if (string.IsNullOrEmpty(dir))
                    continue;
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }

            return exeName;
        }

        /// <summary>
        /// Idempotently merges an Obfy-generated <c>link.xml</c> file into a destination Unity <c>link.xml</c>
        /// without clobbering existing assembly/type preservation rules.
        /// </summary>
        public static void MergeLinkXml(string generatedLinkXmlPath, string destinationLinkXmlPath)
        {
            if (string.IsNullOrWhiteSpace(generatedLinkXmlPath) || !File.Exists(generatedLinkXmlPath))
                return;

            var sourceDoc = XDocument.Load(generatedLinkXmlPath);
            var sourceRoot = sourceDoc.Root;
            if (sourceRoot == null || !string.Equals(sourceRoot.Name.LocalName, "linker", StringComparison.OrdinalIgnoreCase))
                return;

            XDocument destDoc;
            if (File.Exists(destinationLinkXmlPath))
            {
                destDoc = XDocument.Load(destinationLinkXmlPath);
                if (destDoc.Root == null || !string.Equals(destDoc.Root.Name.LocalName, "linker", StringComparison.OrdinalIgnoreCase))
                    destDoc = new XDocument(new XElement("linker"));
            }
            else
            {
                destDoc = new XDocument(new XElement("linker"));
            }

            var destRoot = destDoc.Root;
            foreach (var srcAssembly in sourceRoot.Elements("assembly"))
            {
                var asmName = (string)srcAssembly.Attribute("fullname");
                if (string.IsNullOrWhiteSpace(asmName))
                    continue;

                var destAssembly = destRoot.Elements("assembly")
                    .FirstOrDefault(e => string.Equals((string)e.Attribute("fullname"), asmName, StringComparison.OrdinalIgnoreCase));

                if (destAssembly == null)
                {
                    destRoot.Add(new XElement(srcAssembly));
                    continue;
                }

                foreach (var srcType in srcAssembly.Elements("type"))
                {
                    var typeName = (string)srcType.Attribute("fullname");
                    if (string.IsNullOrWhiteSpace(typeName))
                        continue;

                    var exists = destAssembly.Elements("type")
                        .Any(e => string.Equals((string)e.Attribute("fullname"), typeName, StringComparison.Ordinal));
                    if (!exists)
                        destAssembly.Add(new XElement(srcType));
                }
            }

            var dir = Path.GetDirectoryName(destinationLinkXmlPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            destDoc.Save(destinationLinkXmlPath);
        }

        private static string NormalizeDllName(string name)
        {
            var trimmed = name.Trim();
            return trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".dll";
        }

        private static string BoolJson(bool value) => value ? "true" : "false";

        private static string EscapeJson(string value) =>
            value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
