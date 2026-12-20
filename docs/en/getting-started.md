# Getting Started with Longhouse (Medieval Dynasty)

This guide covers installing **Longhouse** into **Medieval Dynasty** (Unreal Engine 4.27, Windows x64) and creating your first C# (.NET 8) mod. Longhouse **v0.2.0** supports both **Medieval Dynasty 2.1.1.2** and **2.7.0.5** with a single build.

---

## 1. Prerequisites

- **Medieval Dynasty** (Steam, GOG, or Epic — Win64), version **2.1.1.2** or **2.7.0.5** (both verified live with Longhouse v0.2.0).
- **.NET 8.0 Runtime / SDK** installed on Windows (required by `hostfxr` to host `Longhouse.Runtime.dll`).
- For building mods from source: **Visual Studio 2022** / **JetBrains Rider** / **VS Code** + **.NET 8.0 SDK**.

---

## 2. Installing Longhouse into Medieval Dynasty

Longhouse deploys alongside `Medieval_Dynasty-Win64-Shipping.exe` (typically `<GameDir>\Medieval_Dynasty\Binaries\Win64\`):

```text
<GameDir>\Medieval_Dynasty\Binaries\Win64\
├── Medieval_Dynasty-Win64-Shipping.exe
├── dwmapi.dll                                  # Longhouse native proxy & UE4.27/D3D11On12 core (with MinHook)
├── Mods\                                       # Auto-created on first launch (staged in dist\Mods\)
│   └── Longhouse.SampleMod\
│       ├── mod.json
│       └── Longhouse.SampleMod.dll
└── Longhouse\
    ├── Runtime\                                # Zero third-party managed DLLs (pure Longhouse.*.dll)
    │   ├── Longhouse.Runtime.dll
    │   ├── Longhouse.Runtime.runtimeconfig.json
    │   ├── Longhouse.Runtime.deps.json
    │   ├── Longhouse.Core.dll
    │   ├── Longhouse.Interop.dll
    │   ├── Longhouse.Patching.dll
    │   ├── Longhouse.Butter.dll
    │   ├── Longhouse.Game.dll
    │   └── Longhouse.UE5.dll
    └── Logs\
        └── longhouse_native.log                # Created at runtime
```

If you built Longhouse from source, you can stage and deploy everything in one command:
```powershell
powershell -ExecutionPolicy Bypass -File managed/tools/deploy.ps1 -Configuration Release -GameBinDir "<GameDir>\Medieval_Dynasty\Binaries\Win64"
```

### Verifying Installation
1. Launch **Medieval Dynasty**.
2. In the Main Menu, look for the **«Моды»** button anchored directly above the social media icons (`UI_SocialPanel`).
3. Click **«Моды»** to open the vanilla Mod Configuration Menu (`UI_OptionsVerticalMenu_C`) and view loaded mods and their settings.
4. Press **`F10`** at any time to toggle the diagnostic D3D11On12 overlay.
5. Check `Longhouse\Logs\longhouse_native.log` for `[UMG]`, `[HostFxr]`, and mod initialization logs.

---

## 3. Creating Your First C# Mod

### Step 1: Create a .NET 8 Class Library (`.csproj`)
Create a new folder for your mod (e.g. `MyFirstMod/`) and configure `MyFirstMod.csproj` targeting `net8.0`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <RootNamespace>MyFirstMod</RootNamespace>
  </PropertyGroup>

  <ItemGroup>
    <!-- Point HintPath to Longhouse\Runtime\ or use ProjectReference inside the Longhouse repo -->
    <Reference Include="Longhouse.Core">
      <HintPath>path\to\Longhouse\Runtime\Longhouse.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Longhouse.Butter">
      <HintPath>path\to\Longhouse\Runtime\Longhouse.Butter.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Longhouse.Patching">
      <HintPath>path\to\Longhouse\Runtime\Longhouse.Patching.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Longhouse.UE5">
      <HintPath>path\to\Longhouse\Runtime\Longhouse.UE5.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Longhouse.Game">
      <HintPath>path\to\Longhouse\Runtime\Longhouse.Game.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>

  <ItemGroup>
    <None Update="mod.json">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    </None>
  </ItemGroup>
</Project>
```

> **Tip:** Set `<Private>false</Private>` on Longhouse references so your mod folder only contains your own DLL and `mod.json`—Longhouse resolves `Longhouse.*` assemblies from its shared host `AssemblyLoadContext`.

### Step 2: Add `mod.json`
Every mod requires a `mod.json` manifest in `<GameDir>\Medieval_Dynasty\Binaries\Win64\Mods\<ModId>\mod.json`:

```json
{
  "id": "com.yourname.my-first-mod",
  "name": "My First Mod",
  "version": "1.0.0",
  "author": "YourName",
  "description": "An example Medieval Dynasty mod built with Longhouse.",
  "dependencies": [
    {
      "id": "longhouse.sample-mod",
      "versionRange": ">=0.2.0",
      "optional": true
    }
  ],
  "entryAssembly": "MyFirstMod.dll",
  "entryType": "MyFirstMod.MyModEntry",
  "loadPriority": 0
}
```

#### `mod.json` Schema (`ModManifest`)
| Field | Required | Type | Description |
|---|---|---|---|
| `id` | Yes | `string` | Unique mod identifier (e.g. `com.author.mod-name`) |
| `name` | Yes | `string` | Human-readable display name shown in the Mods menu |
| `version` | Yes | `string` | Semantic version (e.g. `1.0.0`) |
| `author` | No | `string?` | Author name |
| `description` | No | `string?` | Short description |
| `dependencies` | No | `ModDependency[]` | Array of `{ "id", "versionRange", "optional" }` |
| `entryAssembly` | Yes | `string` | Main DLL filename in the mod folder |
| `entryType` | Yes | `string` | Full type name implementing `IMod` (or inheriting `ModBase`) |
| `loadPriority` | No | `int` | Tie-breaker priority during topological sort (default `0`) |

### Step 3: Implement `ModBase`
Create `MyModEntry.cs`:

```csharp
using Longhouse.Butter;
using Longhouse.Core;

namespace MyFirstMod;

public sealed class MyModConfig
{
    public bool Enabled { get; set; } = true;
}

public sealed class MyModEntry : ModBase
{
    private MyModConfig _config = new();

    public override void OnLoad(IModContext context)
    {
        base.OnLoad(context);
        _config = Config.Load<MyModConfig>();
        Logger.Info($"{Context.Manifest.Name} v{Context.Manifest.Version} loaded!");
    }

    public override void OnInitialize()
    {
        if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
        {
            settings.RegisterBool(
                Context.Manifest.Id,
                "Enabled",
                "Enable My First Mod",
                _config.Enabled,
                newValue =>
                {
                    _config.Enabled = newValue;
                    Config.Save(_config);
                    Logger.Info($"Enabled set to {newValue}");
                });
        }
    }
}
```

### Step 4: Build & Deploy
```powershell
dotnet build -c Release
```
Copy `MyFirstMod.dll` and `mod.json` into:
```text
<GameDir>\Medieval_Dynasty\Binaries\Win64\Mods\MyFirstMod\
```
Launch the game and open **«Моды»** in the Main Menu to see your mod and its checkbox setting!

---

## Next Steps
- [Modding API Reference](modding-api.md) — `IMod`, `EventBus`, `ISaveSessionService`, `IGameLifecycleService` (`CurrentMinute`, `NewCampaignStartedEvent`, enriched `SaveLoadedEvent` / `SaveSavingEvent`), `[UFunctionHook]`, `IModSettingsService`, UE 4.27 reflection, and all **14** `Longhouse.Game` domain services (including `INpcInventoryService`).
- [Building an LLM / AI NPC Dialogue Mod](llm-npc-mod-guide.md) — end-to-end walkthrough for `UI_Dialogue_C` and `Longhouse.Game`.
- [UMG Mod Menu Architecture (RU)](../modding/umg-mod-menu.md) — Deep dive into Medieval Dynasty's vanilla UMG prefabs.
- [v0.2.0 Medieval Dynasty 2.7.0.5 Compatibility (RU)](../releases/v0.2.0-medieval-dynasty-2705-compatibility.md) — Dual-version (2.1.1.2 + 2.7.0.5) release notes.
- [v0.1.0 Live-Game Fixes & New APIs (RU)](../releases/v0.1.0-live-game-fixes-and-api.md) — Release notes for `v0.1.0` fixes and API additions.
