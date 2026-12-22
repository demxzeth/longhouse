# Longhouse

**English** | [Русский](README.ru.md)

**Documentation:** **English** ([Getting Started](docs/en/getting-started.md) · [Modding API](docs/en/modding-api.md) · [LLM NPC Mod Guide](docs/en/llm-npc-mod-guide.md) · [v0.2.0 Medieval Dynasty 2.7.0.5 Compatibility (RU)](docs/releases/v0.2.0-medieval-dynasty-2705-compatibility.md) · [v0.1.0 Live Fixes & API (RU)](docs/releases/v0.1.0-live-game-fixes-and-api.md)) | **Русский** ([Быстрый старт](docs/ru/getting-started.md) · [Modding API](docs/ru/modding-api.md) · [LLM-диалоги NPC](docs/ru/llm-npc-mod-guide.md) · [UMG-меню модов](docs/modding/umg-mod-menu.md) · [Релиз v0.2.0: совместимость с 2.7.0.5](docs/releases/v0.2.0-medieval-dynasty-2705-compatibility.md) · [Релиз v0.1.0](docs/releases/v0.1.0-platform-upgrade.md) · [Исправления и API v0.1.0](docs/releases/v0.1.0-live-game-fixes-and-api.md))

**Longhouse** is an open-source, hybrid C++20 + .NET 8 modding framework and SDK for **Medieval Dynasty** (verified on **Medieval Dynasty 2.1.1.2** and **2.7.0.5**, Unreal Engine 4.27 Win64 — Steam, GOG, and Epic; UE5 compatibility is experimental/planned). **v0.2.0 keeps both game versions working with a single build** — all 2.7.0.5 renames are handled by backward-compatible fallbacks, with an expanded native C ABI (`LH_ABI_VERSION = 0x00000100u`, `LhHostApi` = 528 bytes / 65 pointers).

**Author:** [demxzeth](https://github.com/demxzeth) · **GitHub:** [demxzeth/longhouse](https://github.com/demxzeth/longhouse) · **Nexus Mods:** [Medieval Dynasty #173](https://www.nexusmods.com/medievaldynasty/mods/173)

> **v0.2.0 Component Status:** Core native proxy (`dwmapi.dll` with statically linked `MinHook`), `ProcessEvent` hooking, vanilla UMG Mod Menu / MCM (with accordions & buttons), keyed overlay toasts & Multi-Page Modal Wizard, `ManagedPatchRegistry` (`IManagedPatchBackend`), `IModSettingsService`, `IGameThreadDispatcher`, `ITextInputService`, `ISaveSessionService`, `IOverlayNotificationService`, `UFunctionCall`, `UWorldQuery`, `Longhouse.Game` domain SDK (**15 services**, including `IGameChatService`), and offline `SdkDumper` (`umg_dump.txt` → C#) are verified live on **both 2.1.1.2 and 2.7.0.5**. Ships with **zero third-party managed DLLs** (pure `Longhouse.*.dll`). `DumpLiveClasses` is **alpha** (`TODO - Coop`: Co-Op multiplayer networking is planned for a future release). See [v0.2.0 Compatibility Notes (RU)](docs/releases/v0.2.0-medieval-dynasty-2705-compatibility.md), [v0.1.0 Platform Upgrade Notes (RU)](docs/releases/v0.1.0-platform-upgrade.md) and [v0.1.0 Live-Game Fixes & New APIs (RU)](docs/releases/v0.1.0-live-game-fixes-and-api.md).

### What's New in v0.2.0
- **Medieval Dynasty 2.7.0.5 support** (single build compatible with both 2.1.1.2 and 2.7.0.5).
- **Performance:** fast `find_live_instances` scanning and singleton caching in `GameObjectResolver` (with automatic cache invalidation).
- **UI & MCM:** collapsible MCM category accordions, button settings (`RegisterButton`), keyed/updatable overlay toasts (`UpsertOverlayToast` / `DismissOverlayToast`), and Multi-Page Modal Wizard (`ShowOverlayModal` / `CloseOverlayModal`).
- **New APIs & Services:** `IGameChatService`, `BuildingNameResolver` (RU ↔ EN building aliases), and `IOverlayNotificationService`.
- **2.7.0.5 Domain Accuracy:** fixed time/season/weather (`StGameTime` field order, `TimeManagerReference`, `WeatherSystemReference`), `TradeService` price direction, `NpcAnimationService` emotes (`PlayNpcEmote`, `DumpEmoteCapabilities`), `VillageService` real `BP_VillageManager_C` aggregates/limits, and `AudioService` PCM16 volume scaling & panning.

Inspired by Bannerlord's **BUTR / ButterLib / Harmony** ecosystem, Longhouse pairs a lightweight native `dwmapi.dll` proxy and UE4.27+/UE5 hooking core with a modern C# (.NET 8) mod loader, shared services, two-level patching, and dynamic/typed reflection.

---

## Installation (`v0.2.0`)

1. **Install Prerequisites (Windows x64):**
   - [.NET 8.0 Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) (required by `hostfxr` to load `Longhouse.Runtime.dll`).
   - [Visual C++ Redistributable (x64)](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist).
2. **Copy Longhouse into your Medieval Dynasty `Binaries\Win64` folder:**
   Extract the Longhouse `v0.2.0` release (or `dist/` from a local build) into `<GameDir>\Medieval_Dynasty\Binaries\Win64\` alongside `Medieval_Dynasty-Win64-Shipping.exe`:
   ```text
   <GameDir>\Medieval_Dynasty\Binaries\Win64\
   ├── Medieval_Dynasty-Win64-Shipping.exe
   ├── dwmapi.dll
   ├── Longhouse\
   │   └── Runtime\
   └── Mods\
       └── Longhouse.SampleMod\
   ```
3. **Verify Installation:**
   - Launch **Medieval Dynasty**.
   - In the Main Menu (and in-game Pause Menu), you will see the **«Моды» / Mods** button. Click it to open the Mod Configuration Menu (`UI_OptionsVerticalMenu_C`).
   - Press **`F10`** at any time to toggle the diagnostic overlay, or inspect `Longhouse\Logs\longhouse_native.log`.
4. **Installing Mods:**
   - Place each mod in `<GameDir>\Medieval_Dynasty\Binaries\Win64\Mods\<ModId>\` (each mod folder must contain its `mod.json` and `.dll`).

---

## Architecture Overview

1. **Native Proxy & Bootstrap (`native/`):**
   - Deploys as `dwmapi.dll` alongside the game executable, forwarding standard DWM exports to `%SystemRoot%\System32\dwmapi.dll`.
   - Safely initializes outside the `DllMain` loader lock, resolves `GObjects` (`FUObjectArray`), `FNamePool` (`GNames`), and `UObject::ProcessEvent` via IDA-style AOB pattern scanning, and hosts the .NET 8 runtime via `hostfxr`.
2. **C ABI Boundary (`native/include/longhouse/abi.h` ↔ `Longhouse.Interop`):**
   - Versioned, blittable C ABI (`LH_ABI_VERSION = 0x00000100u`, `LhHostApi` = `528` bytes / `65` function pointers) exchanging `LhHostApi` and `Longhouse.Runtime.Bootstrap` entry points.
3. **Two-Level Patching (`Longhouse.Patching`):**
   - **UE4.27+ / UE5 Native Level:** `[UFunctionHook]` (`Prefix` / `Postfix` via `UObject::ProcessEvent`; `Finalizer` is managed/test-only), plus native address detours.
   - **Managed Level:** Harmony-style managed-to-managed patching for mod interoperability.
4. **Dynamic Reflection & SDK Generator (`Longhouse.UE5`):**
   - Runtime wrappers for `UObject`, `UClass`, `UFunction`, `FName`, `FProperty`, `UFunctionCall`, and `UWorldQuery` (compatible with UE 4.27's `FNamePool` / `FUObjectArray` / `FProperty` model as well as UE5), plus an SDK Dumper for generating typed C# bindings (`Longhouse.SDK.MedievalDynasty`).
5. **Mod Loader & Shared Services (`Longhouse.Core`, `Longhouse.Butter`):**
   - Discovers `Mods/<ModId>/mod.json` in the game's `Binaries/Win64/` directory (auto-created on first launch), resolves topological dependencies, and provides `EventBus`, `ModPersistence`, `Localization`, `IHotkeyService` (including `RegisterHold`), `ITextInputService`, `ISaveSessionService`, auto-wired `IGameLifecycleService` (`CurrentMinute`, `NewCampaignStartedEvent`, enriched `SaveLoadedEvent` / `SaveSavingEvent`, and `.sav` directory fallback watcher), `IModSettingsService`, and `IGameThreadDispatcher`.
6. **Medieval Dynasty Domain SDK (`Longhouse.Game` — 15 Services):**
   - High-level, null-safe domain services built on UE reflection: `IPlayerService`, `IInventoryService`, `INpcInventoryService`, `IItemCatalogService`, `ITradeService`, `INpcService`, `INpcNavigationService`, `INpcCombatSupportService`, `INpcAnimationService`, `IVillageService`, `IDialogueUiService`, `IWorldSpeechBubbleService`, `IWorldEnvironmentService`, `ICrimeService`, and `IGameChatService` (plus `BuildingNameResolver`).

See [ADR-001: Hybrid Runtime](docs/architecture/ADR-001-hybrid-runtime.md), [Native-Managed C ABI](docs/architecture/native-managed-abi.md), and the [UMG Mod Menu & Settings Guide](docs/modding/umg-mod-menu.md) for architecture details, or jump to the [English Modder Docs](docs/en/getting-started.md) / [Документация на русском](docs/ru/getting-started.md).

---

## Repository Layout

```text
Longhouse/
├── .github/workflows/
│   └── ci.yml                          # Windows x64 CMake + .NET 8 CI
├── docs/
│   ├── en/
│   │   ├── getting-started.md          # Installation & first C# mod (English)
│   │   ├── modding-api.md              # Core, Patching, Butter & UE4.27/UE5 API (English)
│   │   └── llm-npc-mod-guide.md        # LLM / AI NPC dialogue mod guide (English)
│   ├── ru/
│   │   ├── getting-started.md          # Установка и первый мод на C# (Русский)
│   │   ├── modding-api.md              # Справочник Core, Patching, Butter и UE4.27/UE5 (Русский)
│   │   └── llm-npc-mod-guide.md        # Гайд по LLM / AI-диалогам NPC (Русский)
│   ├── architecture/
│   │   ├── ADR-001-hybrid-runtime.md   # Hybrid architecture decision record
│   │   └── native-managed-abi.md       # Exact C ABI contract (ABI v0.1.0, retained in v0.2.0)
│   ├── modding/
│   │   └── umg-mod-menu.md             # Vanilla UMG Mod Menu & IModSettingsService guide
│   └── releases/
│       ├── v0.2.0-medieval-dynasty-2705-compatibility.md   # Medieval Dynasty 2.7.0.5 compatibility, dual-version support (RU)
│       ├── v0.1.0-platform-upgrade.md          # Wave 1 + Wave 2 platform upgrade changelog (RU)
│       └── v0.1.0-live-game-fixes-and-api.md   # Live-game fixes & new SDK APIs (RU)
├── native/                             # C++20 native core & dwmapi.dll proxy
│   ├── CMakeLists.txt
│   ├── include/longhouse/abi.h         # C ABI header
│   ├── src/                            # Proxy, AOB scanner, UE5 types, hooks, hostfxr
│   └── tests/                          # C++ unit tests
└── managed/                            # .NET 8 solution & SDK
    ├── Longhouse.sln
    ├── Directory.Build.props
    ├── src/
    │   ├── Longhouse.Interop/          # P/Invoke & C ABI structs
    │   ├── Longhouse.UE5/              # Dynamic UE5 reflection, UFunctionCall, UWorldQuery, SdkDumper
    │   ├── Longhouse.Core/             # mod.json loader, dependency graph, IMod
    │   ├── Longhouse.Patching/         # UFunction & managed patching
    │   ├── Longhouse.Butter/           # EventBus, SaveData, Localization, Input, TextInput, MCM, Dispatcher
    │   ├── Longhouse.Game/             # Medieval Dynasty domain services (Player, NPC, Village, Trade, etc.)
    │   └── Longhouse.Runtime/          # hostfxr Bootstrap entry point & GameLifecycleObserver
    ├── samples/Longhouse.SampleMod/    # Example mod project
    ├── tools/
    │   ├── Longhouse.SdkGen/           # CLI C# SDK generator from umg_dump.txt
    │   └── deploy.ps1                  # Staging & game deployment script
    └── tests/Longhouse.Tests/          # xUnit test suite
```

---

## Building

### Prerequisites
- **Windows 10/11 (x64)**
- **Visual Studio 2022** (or MSVC Build Tools with C++20) & **CMake 3.22+** (MinHook is fetched automatically by CMake when online)
- **.NET 8.0 SDK / Runtime**
- **Visual C++ Redistributable (x64)** (for end-user runtime deployment)

### Native C++20 Core (`dwmapi.dll` + C++ Tests)
```powershell
cmake -S native -B native/build -A x64 -DLONGHOUSE_BUILD_TESTS=ON
cmake --build native/build --config Release
ctest --test-dir native/build -C Release --output-on-failure
```
> `LONGHOUSE_FETCH_MINHOOK` is `ON` by default in `native/CMakeLists.txt` (falling back to the standalone x64 detour if offline). Pass `-DLONGHOUSE_FETCH_MINHOOK=OFF` to disable FetchContent.

### Managed .NET 8 Solution (`Longhouse.sln` + xUnit Tests)
```powershell
dotnet restore managed/Longhouse.sln
dotnet build managed/Longhouse.sln --configuration Release --no-restore
dotnet test managed/Longhouse.sln --configuration Release --no-build
```

### Staging & Deployment (`deploy.ps1`)
After building both `native/` and `managed/`, use `managed/tools/deploy.ps1` to stage `dist/` (or deploy directly into Medieval Dynasty's `Binaries\Win64` directory):

```powershell
# Stage into ./dist/ (pass -SkipBuild if managed/ was already built; pass -IncludeSymbols to copy .pdb files)
powershell -ExecutionPolicy Bypass -File managed/tools/deploy.ps1 -Configuration Release

# Stage into ./dist/ AND deploy directly to the game folder
powershell -ExecutionPolicy Bypass -File managed/tools/deploy.ps1 -Configuration Release -GameBinDir "<GameDir>\Medieval_Dynasty\Binaries\Win64"
```

This produces the runtime layout required alongside `Medieval_Dynasty-Win64-Shipping.exe`:
- `dwmapi.dll` (native proxy with statically linked `MinHook`)
- `Longhouse/Runtime/` (`Longhouse.Runtime.dll`, `Longhouse.*.dll` including `Longhouse.Game.dll` — zero third-party managed DLLs, `Longhouse.Runtime.runtimeconfig.json`, `Longhouse.Runtime.deps.json`)
- `Mods/Longhouse.SampleMod/` (`mod.json` + `Longhouse.SampleMod.dll`)

---

## Mod Quickstart (`mod.json`)

Mods are placed in `<GameBinDir>/Mods/<ModId>/` alongside a `mod.json` manifest:

```json
{
  "id": "com.example.samplemod",
  "name": "Sample Mod",
  "version": "1.0.0",
  "dependencies": [],
  "entryAssembly": "Longhouse.SampleMod.dll",
  "entryType": "Longhouse.SampleMod.SampleModEntry"
}
```

Implement `IMod` or inherit from `ModBase` in `Longhouse.Core` to hook into `OnLoad`, `OnUnload`, `Longhouse.Butter` events, and `[UFunctionHook]` patches.

---

## License

MIT — see [LICENSE](LICENSE).
