# Longhouse

[English](README.md) | **Русский**

**Документация:** **Русский** ([Быстрый старт](docs/ru/getting-started.md) · [Modding API](docs/ru/modding-api.md) · [LLM-диалоги NPC](docs/ru/llm-npc-mod-guide.md) · [UMG-меню модов](docs/modding/umg-mod-menu.md) · [Релиз v0.2.0: совместимость с Medieval Dynasty 2.7.0.5](docs/releases/v0.2.0-medieval-dynasty-2705-compatibility.md) · [Релиз v0.1.0](docs/releases/v0.1.0-platform-upgrade.md) · [Исправления и API v0.1.0](docs/releases/v0.1.0-live-game-fixes-and-api.md)) | **English** ([Getting Started](docs/en/getting-started.md) · [Modding API](docs/en/modding-api.md) · [LLM NPC Mod Guide](docs/en/llm-npc-mod-guide.md) · [v0.2.0 Compatibility (RU)](docs/releases/v0.2.0-medieval-dynasty-2705-compatibility.md))

**Longhouse** — открытый гибридный C++20 + .NET 8 фреймворк и SDK для моддинга **Medieval Dynasty** (проверено на **Medieval Dynasty 2.1.1.2** и **2.7.0.5**, Unreal Engine 4.27 Win64 — Steam, GOG и Epic; совместимость с UE5 является экспериментальной/планируемой). **v0.2.0 поддерживает обе версии игры одной сборкой**: все переименования 2.7.0.5 обрабатываются обратно-совместимыми fallback-ами, а нативный C ABI расширен (`LH_ABI_VERSION = 0x00000100u`, `LhHostApi` = 528 байт / 65 указателей).

**Автор:** [demxzeth](https://github.com/demxzeth) · **GitHub:** [demxzeth/longhouse](https://github.com/demxzeth/longhouse) · **Nexus Mods:** [Medieval Dynasty #173](https://www.nexusmods.com/medievaldynasty/mods/173)

> **Статус компонентов v0.2.0:** Нативный прокси (`dwmapi.dll` со статически слинкованным `MinHook`), перехват `ProcessEvent`, ванильное UMG-меню модов (MCM с аккордеонами и кнопками), keyed-тосты оверлея и Multi-Page Modal Wizard, `ManagedPatchRegistry` (`IManagedPatchBackend`), `IModSettingsService`, `IGameThreadDispatcher`, `ITextInputService`, `ISaveSessionService`, `IOverlayNotificationService`, `UFunctionCall`, `UWorldQuery`, доменный SDK `Longhouse.Game` (**15 сервисов**, включая `IGameChatService`) и офлайн-генератор `SdkDumper` (`umg_dump.txt` → C#) проверены вживую на **обеих версиях — 2.1.1.2 и 2.7.0.5**. Поставляется с **нулём сторонних управляемых DLL** (только `Longhouse.*.dll`). `DumpLiveClasses` находится в статусе **alpha** (`TODO - Coop`: сетевой кооператив запланирован на будущие релизы). Подробнее см. [Заметки о совместимости v0.2.0](docs/releases/v0.2.0-medieval-dynasty-2705-compatibility.md), [Описание релиза v0.1.0](docs/releases/v0.1.0-platform-upgrade.md) и [Исправления для живой игры и новые API (v0.1.0)](docs/releases/v0.1.0-live-game-fixes-and-api.md).

### Что нового в v0.2.0
- **Поддержка Medieval Dynasty 2.7.0.5** (единая сборка для 2.1.1.2 и 2.7.0.5).
- **Производительность:** быстрый поиск `find_live_instances` и кэширование синглтонов в `GameObjectResolver` (с автоматической инвалидацией).
- **UI и MCM:** сворачиваемые аккордеоны категорий в MCM, кнопки (`RegisterButton`), обновляемые keyed-тосты оверлея (`UpsertOverlayToast` / `DismissOverlayToast`) и Multi-Page Modal Wizard (`ShowOverlayModal` / `CloseOverlayModal`).
- **Новые API и сервисы:** `IGameChatService`, `BuildingNameResolver` (RU ↔ EN алиасы зданий) и `IOverlayNotificationService`.
- **Точность данных 2.7.0.5:** исправлены время/сезон/погода (порядок полей `StGameTime`, `TimeManagerReference`, `WeatherSystemReference`), направление цен в `TradeService`, эмоции в `NpcAnimationService` (`PlayNpcEmote`, `DumpEmoteCapabilities`), реальные агрегаты/лимиты `BP_VillageManager_C` в `VillageService`, масштабирование громкости и панорамирование PCM16 в `AudioService`.

Вдохновлённый экосистемой **BUTR / ButterLib / Harmony** для Bannerlord, Longhouse сочетает лёгкий нативный прокси `dwmapi.dll` и ядро перехвата UE4.27+/UE5 с современным загрузчиком модов на C# (.NET 8), общими сервисами, двухуровневым патчингом, динамической/типизированной рефлексией и высокоуровневыми доменными сервисами для Medieval Dynasty.

---

## Установка (`v0.2.0`)

1. **Установите необходимые компоненты (Windows x64):**
   - [.NET 8.0 Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) (требуется `hostfxr` для загрузки `Longhouse.Runtime.dll`).
   - [Visual C++ Redistributable (x64)](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist).
2. **Скопируйте Longhouse в папку `Binaries\Win64` игры Medieval Dynasty:**
   Распакуйте релиз Longhouse `v0.2.0` (или папку `dist/` после локальной сборки) в `<ПапкаИгры>\Medieval_Dynasty\Binaries\Win64\` рядом с `Medieval_Dynasty-Win64-Shipping.exe` (поддерживаются версии игры **2.1.1.2** и **2.7.0.5**):
   ```text
   <ПапкаИгры>\Medieval_Dynasty\Binaries\Win64\
   ├── Medieval_Dynasty-Win64-Shipping.exe
   ├── dwmapi.dll
   ├── Longhouse\
   │   └── Runtime\
   └── Mods\
       └── Longhouse.SampleMod\
   ```
3. **Проверьте установку:**
   - Запустите **Medieval Dynasty**.
   - В главном меню (и в меню паузы во время игры) появится кнопка **«Моды» / Mods**. Нажмите её, чтобы открыть меню настройки модов (`UI_OptionsVerticalMenu_C`).
   - Нажмите **`F10`** в любой момент, чтобы открыть/скрыть диагностический оверлей, или проверьте файл `Longhouse\Logs\longhouse_native.log`.
4. **Установка модов:**
   - Поместите каждый мод в `<ПапкаИгры>\Medieval_Dynasty\Binaries\Win64\Mods\<ModId>\` (в папке мода должны находиться `mod.json` и его `.dll`).

---

## Обзор архитектуры

1. **Нативный прокси и загрузчик (`native/`):**
   - Устанавливается как `dwmapi.dll` рядом с исполняемым файлом игры и проксирует стандартные экспорты DWM в `%SystemRoot%\System32\dwmapi.dll`.
   - Безопасно инициализируется вне блокировки загрузчика `DllMain`, находит `GObjects` (`FUObjectArray`), `FNamePool` (`GNames`) и `UObject::ProcessEvent` с помощью AOB-сканирования в стиле IDA, а затем запускает среду .NET 8 через `hostfxr`.
2. **Граница C ABI (`native/include/longhouse/abi.h` ↔ `Longhouse.Interop`):**
   - Версионированный blittable C ABI (`LH_ABI_VERSION = 0x00000100u`, `LhHostApi` = `528` байт / `65` указателей на функции), связывающий нативное ядро и точку входа `Longhouse.Runtime.Bootstrap`.
3. **Двухуровневый патчинг (`Longhouse.Patching`):**
   - **Нативный уровень UE4.27+ / UE5:** `[UFunctionHook]` (`Prefix` / `Postfix` через `UObject::ProcessEvent`; `Finalizer` доступен только для управляемой/тестовой диспетчеризации), а также нативные хуки по произвольным адресам.
   - **Управляемый уровень:** патчинг управляемого кода в стиле Harmony для совместимости модов между собой.
4. **Динамическая рефлексия и генератор SDK (`Longhouse.UE5`):**
   - Обёртки времени выполнения для `UObject`, `UClass`, `UFunction`, `FName`, `FProperty`, `UFunctionCall` и `UWorldQuery` (совместимы с моделью `FNamePool` / `FUObjectArray` / `FProperty` в UE 4.27 и UE5), а также `SdkDumper` для генерации типизированных C#-обёрток (`Longhouse.SDK.MedievalDynasty`).
5. **Загрузчик модов и общие сервисы (`Longhouse.Core`, `Longhouse.Butter`):**
   - Автоматически обнаруживает `Mods/<ModId>/mod.json` в `Binaries/Win64/` (каталог создаётся при первом запуске), строит топологический граф зависимостей и предоставляет `EventBus`, `ModPersistence`, `Localization`, `IHotkeyService` (включая `RegisterHold`), `ITextInputService`, `ISaveSessionService`, автоподключаемый `IGameLifecycleService` (`CurrentMinute`, `NewCampaignStartedEvent`, обогащённые `SaveLoadedEvent` / `SaveSavingEvent` и fallback-наблюдатель `.sav`), `IModSettingsService` и `IGameThreadDispatcher`.
6. **Доменный SDK Medieval Dynasty (`Longhouse.Game` — 15 сервисов):**
   - Высокоуровневые типобезопасные сервисы поверх рефлексии UE: `IPlayerService`, `IInventoryService`, `INpcInventoryService`, `IItemCatalogService`, `ITradeService`, `INpcService`, `INpcNavigationService`, `INpcCombatSupportService`, `INpcAnimationService`, `IVillageService`, `IDialogueUiService`, `IWorldSpeechBubbleService`, `IWorldEnvironmentService`, `ICrimeService` и `IGameChatService` (а также `BuildingNameResolver`).

Подробнее см. [ADR-001: Гибридная архитектура](docs/architecture/ADR-001-hybrid-runtime.md), [Спецификация C ABI](docs/architecture/native-managed-abi.md) и [Руководство по UMG-меню модов](docs/modding/umg-mod-menu.md), либо перейдите к [Документации для моддеров на русском](docs/ru/getting-started.md) / [English Modder Docs](docs/en/getting-started.md).

---

## Структура репозитория

```text
Longhouse/
├── .github/workflows/
│   └── ci.yml                          # Windows x64 CMake + .NET 8 CI
├── docs/
│   ├── en/
│   │   ├── getting-started.md          # Installation & first C# mod (English)
│   │   ├── modding-api.md              # Core, Patching, Butter, UE4.27/UE5 & Game SDK API (English)
│   │   └── llm-npc-mod-guide.md        # LLM / AI NPC dialogue mod guide (English)
│   ├── ru/
│   │   ├── getting-started.md          # Установка и первый мод на C# (Русский)
│   │   ├── modding-api.md              # Справочник Core, Patching, Butter, UE4.27/UE5 и Game SDK (Русский)
│   │   └── llm-npc-mod-guide.md        # Гайд по LLM / AI-диалогам NPC (Русский)
│   ├── architecture/
│   │   ├── ADR-001-hybrid-runtime.md   # Архитектурное решение по гибридному рантайму
│   │   └── native-managed-abi.md       # Точный контракт C ABI (ABI v0.1.0, сохранён в v0.2.0)
│   ├── modding/
│   │   └── umg-mod-menu.md             # Ванильное UMG-меню модов и IModSettingsService
│   └── releases/
│       ├── v0.2.0-medieval-dynasty-2705-compatibility.md   # Совместимость с Medieval Dynasty 2.7.0.5, поддержка обеих версий
│       ├── v0.1.0-platform-upgrade.md          # Подробный чейнджлог обновления Wave 1 + Wave 2 (v0.1.0)
│       └── v0.1.0-live-game-fixes-and-api.md   # Исправления для живой игры и новые API (v0.1.0)
├── native/                             # Нативное ядро C++20 и прокси dwmapi.dll
│   ├── CMakeLists.txt
│   ├── include/longhouse/abi.h         # Заголовок C ABI
│   ├── src/                            # Прокси, AOB-сканер, типы UE, хуки, hostfxr
│   └── tests/                          # Юнит-тесты C++
└── managed/                            # Решение .NET 8 и SDK
    ├── Longhouse.sln
    ├── Directory.Build.props
    ├── src/
    │   ├── Longhouse.Interop/          # P/Invoke и структуры C ABI
    │   ├── Longhouse.UE5/              # Динамическая рефлексия UE, UFunctionCall, UWorldQuery, SdkDumper
    │   ├── Longhouse.Core/             # Загрузчик mod.json, граф зависимостей, IMod
    │   ├── Longhouse.Patching/         # Хуки UFunction и управляемый патчинг
    │   ├── Longhouse.Butter/           # EventBus, SaveData, Localization, Input, TextInput, MCM, Dispatcher
    │   ├── Longhouse.Game/             # Доменные сервисы Medieval Dynasty (Player, NPC, Village, Trade и др.)
    │   └── Longhouse.Runtime/          # Точка входа Bootstrap для hostfxr и GameLifecycleObserver
    ├── samples/Longhouse.SampleMod/    # Пример мода
    ├── tools/
    │   ├── Longhouse.SdkGen/           # CLI-генератор C# SDK из umg_dump.txt
    │   └── deploy.ps1                  # Скрипт упаковки и развёртывания в игру
    └── tests/Longhouse.Tests/          # Набор юнит-тестов xUnit
```

---

## Сборка из исходников

### Требования
- **Windows 10/11 (x64)**
- **Visual Studio 2022** (или MSVC Build Tools с поддержкой C++20) и **CMake 3.22+** (MinHook загружается автоматически через CMake при наличии сети)
- **.NET 8.0 SDK / Runtime**
- **Visual C++ Redistributable (x64)** (для запуска у конечного пользователя)

### Нативное ядро C++20 (`dwmapi.dll` + тесты C++)
```powershell
cmake -S native -B native/build -A x64 -DLONGHOUSE_BUILD_TESTS=ON
cmake --build native/build --config Release
ctest --test-dir native/build -C Release --output-on-failure
```
> Параметр `LONGHOUSE_FETCH_MINHOOK` включён (`ON`) по умолчанию в `native/CMakeLists.txt` (при отсутствии сети используется встроенный x64-перехватчик). Передайте `-DLONGHOUSE_FETCH_MINHOOK=OFF`, чтобы отключить FetchContent.

### Управляемое решение .NET 8 (`Longhouse.sln` + тесты xUnit)
```powershell
dotnet restore managed/Longhouse.sln
dotnet build managed/Longhouse.sln --configuration Release --no-restore
dotnet test managed/Longhouse.sln --configuration Release --no-build
```

### Упаковка и развёртывание (`deploy.ps1`)
После сборки `native/` и `managed/` используйте `managed/tools/deploy.ps1`, чтобы собрать каталог `dist/` (или развернуть напрямую в папку `Binaries\Win64` игры Medieval Dynasty):

```powershell
# Собрать в ./dist/ (передайте -SkipBuild, если managed/ уже собран; -IncludeSymbols для копирования .pdb)
powershell -ExecutionPolicy Bypass -File managed/tools/deploy.ps1 -Configuration Release

# Собрать в ./dist/ И сразу развернуть в папку игры
powershell -ExecutionPolicy Bypass -File managed/tools/deploy.ps1 -Configuration Release -GameBinDir "<ПапкаИгры>\Medieval_Dynasty\Binaries\Win64"
```

Скрипт создаёт структуру файлов, необходимую рядом с `Medieval_Dynasty-Win64-Shipping.exe`:
- `dwmapi.dll` (нативный прокси со статически слинкованным `MinHook`)
- `Longhouse/Runtime/` (`Longhouse.Runtime.dll`, `Longhouse.*.dll` включая `Longhouse.Game.dll` — без сторонних управляемых DLL, `Longhouse.Runtime.runtimeconfig.json`, `Longhouse.Runtime.deps.json`)
- `Mods/Longhouse.SampleMod/` (`mod.json` + `Longhouse.SampleMod.dll`)

---

## Быстрый старт мода (`mod.json`)

Моды размещаются в `<ПапкаИгры>/Medieval_Dynasty/Binaries/Win64/Mods/<ModId>/` вместе с манифестом `mod.json`:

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

Реализуйте интерфейс `IMod` или унаследуйтесь от `ModBase` в `Longhouse.Core`, чтобы подключиться к `OnLoad`, `OnUnload`, событиям `Longhouse.Butter`, доменным сервисам `Longhouse.Game` и хукам `[UFunctionHook]`.

---

## Лицензия

MIT — см. [LICENSE](LICENSE).
