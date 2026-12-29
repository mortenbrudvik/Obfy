# Changelog (`com.obfy.unity`)

## [2.1.0] - 2026-12-29
- Initial Unity Package Manager (`com.obfy.unity`) release.
- Added `ObfyBuildProcessor` (`IPreprocessBuildWithReport` + `IPostBuildPlayerScriptDLLs`) for automatic Mono & IL2CPP player assembly obfuscation.
- Added `ObfyUnitySettings` + **Project Settings → Obfy** UI and **Tools → Obfy** menu.
- Added zero-dependency `Obfy.Attributes` runtime assembly (`Obfy.Unity.Runtime`) automatically stripped at build time.
- Added idempotent UnityLinker `link.xml` merging and symbol map export for `obfy decode-trace`.
