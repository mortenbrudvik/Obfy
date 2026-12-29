# Obfy for Unity (`com.obfy.unity`)

First-class Unity Package Manager (UPM) integration for [Obfy](https://github.com/mortenbrudvik/Obfy).

## Install via Unity Package Manager

1. Install the Obfy CLI once on your developer machine / CI runner:
   ```bash
   dotnet tool install --global Obfy
   ```
2. In Unity, open **Window → Package Manager → + → Add package from git URL…** and enter:
   ```text
   https://github.com/mortenbrudvik/Obfy.git?path=Src/Obfy.Unity
   ```

## What It Does Automatically

- **Hooks into Unity's Player Build Pipeline** (`IPreprocessBuildWithReport` + `IPostBuildPlayerScriptDLLs`) after script compilation and strictly *before* IL2CPP C++ conversion or Mono packaging.
- **Auto-Selects `UnityIl2Cpp` Profile** for IL2CPP backends (skipping Windows PE/VirtualProtect tricks while keeping static-dispatch virtualization, MBA, inline strings, control flow, and symbol renaming).
- **Preserves Unity Serialized & Lifecycle Symbols** (`MonoBehaviour`, `ScriptableObject`, `[SerializeField]`, `Awake`/`Start`/`Update`).
- **Declarative Attributes Included** (`Obfy.Attributes`: `[ObfyKeep]`, `[ObfyExclude]`, `[ObfyVirtualize]`, `[ObfyEncryptStrings]`, `[ObfyControlFlow]`, `[ObfyRename]`) — stripped automatically at build time.
- **Automatic `link.xml` Merging** into `Assets/Obfy/link.xml` so UnityLinker never strips injected Obfy runtime helpers.
- **Symbol Map Export** to `Library/Obfy/obfy-symbol-map.json` for `obfy decode-trace`.

Configure via **Project Settings → Obfy** or **Tools → Obfy**.
