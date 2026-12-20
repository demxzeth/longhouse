# Быстрый старт: Longhouse для Medieval Dynasty

Это руководство описывает установку **Longhouse** в **Medieval Dynasty** (Unreal Engine 4.27, Windows x64) и создание первого мода на C# (.NET 8). Longhouse **v0.2.0** поддерживает **Medieval Dynasty 2.1.1.2** и **2.7.0.5** одной сборкой.

---

## 1. Требования

- **Medieval Dynasty** (Steam, GOG или Epic — Win64), версия **2.1.1.2** или **2.7.0.5** (обе проверены вживую с Longhouse v0.2.0).
- Установленный **.NET 8.0 Runtime / SDK** для Windows (необходим `hostfxr` для запуска `Longhouse.Runtime.dll`).
- Для разработки модов: **Visual Studio 2022** / **JetBrains Rider** / **VS Code** + **.NET 8.0 SDK**.

---

## 2. Установка Longhouse в Medieval Dynasty

Файлы Longhouse размещаются рядом с `Medieval_Dynasty-Win64-Shipping.exe` (обычно `<GameDir>\Medieval_Dynasty\Binaries\Win64\`):

```text
<GameDir>\Medieval_Dynasty\Binaries\Win64\
├── Medieval_Dynasty-Win64-Shipping.exe
├── dwmapi.dll                                  # Нативный прокси и ядро UE4.27/D3D11On12 (со встроенным MinHook)
├── Mods\                                       # Создаётся автоматически при запуске (в релизе — dist\Mods\)
│   └── Longhouse.SampleMod\
│       ├── mod.json
│       └── Longhouse.SampleMod.dll
└── Longhouse\
    ├── Runtime\                                # Без сторонних управляемых DLL (только Longhouse.*.dll)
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
        └── longhouse_native.log                # Создаётся при запуске игры
```

При сборке Longhouse из исходников всё можно развернуть одной командой:
```powershell
powershell -ExecutionPolicy Bypass -File managed/tools/deploy.ps1 -Configuration Release -GameBinDir "<ПапкаИгры>\Medieval_Dynasty\Binaries\Win64"
```

### Проверка установки
1. Запустите **Medieval Dynasty**.
2. В главном меню над иконками соцсетей (`UI_SocialPanel`) появится кнопка **«Моды»**.
3. Нажмите **«Моды»**, чтобы открыть нативное меню модов (`UI_OptionsVerticalMenu_C`) со списком установленных модов и их настройками.
4. Клавиша **`F10`** в любой момент открывает диагностический D3D11On12-оверлей.
5. Подробный журнал загрузки находится в `Longhouse\Logs\longhouse_native.log`.

---

## 3. Создание первого мода на C#

### Шаг 1: Создайте проект `.csproj` (.NET 8)
Создайте папку для мода (например, `MyFirstMod/`) и файл `MyFirstMod.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <RootNamespace>MyFirstMod</RootNamespace>
  </PropertyGroup>

  <ItemGroup>
    <!-- Укажите путь к Longhouse\Runtime\ или используйте ProjectReference внутри репозитория Longhouse -->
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

> **Совет:** Указывайте `<Private>false</Private>` для сборок `Longhouse.*`, чтобы не дублировать их в папке мода — загрузчик `Longhouse.Core` разрешает их из общего `AssemblyLoadContext` хоста.

### Шаг 2: Добавьте манифест `mod.json`
Каждый мод должен содержать `mod.json` в папке `<GameDir>\Medieval_Dynasty\Binaries\Win64\Mods\<ModId>\mod.json`:

```json
{
  "id": "com.yourname.my-first-mod",
  "name": "Мой первый мод",
  "version": "1.0.0",
  "author": "YourName",
  "description": "Пример мода для Medieval Dynasty на Longhouse.",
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

#### Поля `mod.json` (`ModManifest`)
| Поле | Обязательно | Тип | Описание |
|---|---|---|---|
| `id` | Да | `string` | Уникальный идентификатор мода (например, `com.author.mod-name`) |
| `name` | Да | `string` | Отображаемое название в меню **«Моды»** |
| `version` | Да | `string` | Версия мода (например, `1.0.0`) |
| `author` | Нет | `string?` | Автор мода |
| `description` | Нет | `string?` | Краткое описание |
| `dependencies` | Нет | `ModDependency[]` | Список `{ "id", "versionRange", "optional" }` |
| `entryAssembly` | Да | `string` | Имя DLL-файла в папке мода |
| `entryType` | Да | `string` | Полное имя класса, реализующего `IMod` (или наследующего `ModBase`) |
| `loadPriority` | Нет | `int` | Приоритет при топологической сортировке (по умолчанию `0`) |

### Шаг 3: Реализуйте `ModBase`
Создайте `MyModEntry.cs`:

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
        Logger.Info($"{Context.Manifest.Name} v{Context.Manifest.Version} загружен!");
    }

    public override void OnInitialize()
    {
        if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
        {
            settings.RegisterBool(
                Context.Manifest.Id,
                "Enabled",
                "Включить мод",
                _config.Enabled,
                newValue =>
                {
                    _config.Enabled = newValue;
                    Config.Save(_config);
                    Logger.Info($"Enabled изменён на {newValue}");
                });
        }
    }
}
```

### Шаг 4: Сборка и установка
```powershell
dotnet build -c Release
```
Скопируйте `MyFirstMod.dll` и `mod.json` в папку:
```text
<GameDir>\Medieval_Dynasty\Binaries\Win64\Mods\MyFirstMod\
```
Запустите игру и откройте **«Моды»** в главном меню — ваш мод и его настройка появятся в списке.

---

## Что дальше?
- [Справочник Modding API](modding-api.md) — `IMod`, `EventBus`, `ISaveSessionService`, `IGameLifecycleService` (`CurrentMinute`, `NewCampaignStartedEvent`, обогащённые `SaveLoadedEvent` / `SaveSavingEvent`), `[UFunctionHook]`, `IModSettingsService`, рефлексия UE 4.27 и **14** доменных сервисов `Longhouse.Game` (включая `INpcInventoryService`).
- [Создание мода с LLM / AI-диалогами NPC](llm-npc-mod-guide.md) — пошаговый гайд для `UI_Dialogue_C` и `Longhouse.Game`.
- [Архитектура UMG-меню модов](../modding/umg-mod-menu.md) — подробности интеграции с ванильным UI Medieval Dynasty.
- [Совместимость с Medieval Dynasty 2.7.0.5 (v0.2.0)](../releases/v0.2.0-medieval-dynasty-2705-compatibility.md) — релизные заметки v0.2.0 для обеих версий игры (2.1.1.2 + 2.7.0.5).
- [Исправления для живой игры и новые API (v0.1.0)](../releases/v0.1.0-live-game-fixes-and-api.md) — сводка фиксов и новых API для `v0.1.0`.
