# Справочник Longhouse Modding API

Документация по управляемым API в `Longhouse.Core`, `Longhouse.Patching`, `Longhouse.Butter` и `Longhouse.UE5` для **Medieval Dynasty** (UE 4.27 / UE5).

---

## 1. `Longhouse.Core` — Жизненный цикл, логирование, конфиг и зависимости

### `IMod` и `ModBase`
Точка входа мода реализует `IMod` или наследуется от `ModBase` (который предоставляет `Context`, `Logger` и `Config`):

```csharp
public interface IMod
{
    void OnLoad(IModContext context);     // Вызывается после загрузки сборки; загрузка config.json
    void OnInitialize();                  // Вызывается после загрузки всех модов; подписка на сервисы и хуки
    void OnTick(float deltaSeconds);      // Вызывается на каждом тике
    void OnUnload();                      // Вызывается при выгрузке; освобождение подписок и хуков
}
```

Свойства `IModContext`:
- `Manifest` (`ModManifest`) — данные из `mod.json`
- `Logger` (`ILogger`) — `Trace`, `Debug`, `Info`, `Warn`, `Error`, `Fatal` (пишет в `longhouse_native.log`)
- `Config` (`IConfigService`) — `Load<T>(fileName = "config.json")` и `Save<T>(config, fileName = "config.json")` в `ModDirectory`
- `ModDirectory` / `LonghouseDirectory` (`string`)
- `Services` (`IServiceProvider`) — доступ к `IEventBus`, `IGameLifecycleService`, `IModPersistenceService`, `ILocalizationService`, `IHotkeyService`, `IModSettingsService`, `UFunctionHookRegistry`

### Разрешение зависимостей и отказоустойчивая диагностика
`ModDependencyResolver` выполняет топологическую сортировку по `dependencies` из `mod.json` (с проверкой отсутствующих зависимостей и циклов), используя `loadPriority` для детерминированного порядка.

`ModLoader` **отказоустойчив**: при ошибке загрузки одного мода, отсутствии зависимости или цикле он записывает `ModLoadDiagnostic` (`ModLoadStatus`: `Loaded`, `MissingDependency`, `CycleDetected`, `Failed`) и продолжает загрузку остальных модов. Диагностика отображается в меню **«Моды»** (префикс `[!]` + текст ошибки).

---

## 2. `Longhouse.Patching` — Двухуровневый патчинг

### Хуки на `UFunction` (`ProcessEvent`)
Используйте `[UFunctionHook]` или `UFunctionHookRegistry` для перехвата вызовов Blueprint/UE `UFunction`. `HookManager` автоматически нормализует разделители `:` и `.`, поэтому оба варианта (`...UI_Dialogue_C:InitDialogue` и `...UI_Dialogue_C.InitDialogue`) работают одинаково.
> **Примечание:** Фазы `Prefix` и `Postfix` работают нативно через `ProcessEvent`; `Finalizer` поддерживается только в управляемом/тестовом диспетчере (при попытке нативной регистрации выбрасывается `NotSupportedException`).

```csharp
using Longhouse.Patching;

// Декларативный вариант через атрибут:
[UFunctionHook(
    "Function /Game/Blueprints/Player/BP_PlayerCharacter.BP_PlayerCharacter_C:ReceiveBeginPlay",
    UFunctionHookPhase.Postfix,
    priority: 0)]
public static void OnPlayerBeginPlay(UFunctionHookContext ctx)
{
    // В Prefix-хуках установка ctx.SkipOriginal = true отменяет вызов оригинального ProcessEvent.
}
```

Либо динамическая регистрация в `OnInitialize()` (возвращает `IDisposable` для снятия хука в `OnUnload()`):
```csharp
if (Context.Services.GetService(typeof(UFunctionHookRegistry)) is UFunctionHookRegistry hooks)
{
    _ufuncHook = hooks.Register(
        Context.Manifest.Id,
        "Function /Game/Blueprints/Player/BP_PlayerCharacter.BP_PlayerCharacter_C:ReceiveBeginPlay",
        UFunctionHookPhase.Postfix,
        ctx => Logger.Debug($"Player BeginPlay observed on UObject 0x{ctx.UObject:X}"));
}
```

### Нативные хуки (`NativeHookHandle`)
Для перехвата произвольных нативных адресов (найденных через `NativeHostBridge.FindPattern`):
```csharp
var status = NativeHookHandle.Create(targetAddress, detourFnPtr, out var hook);
hook?.Enable();
```

### Управляемый патчинг (`[ManagedPatch]` + `IManagedPatchBackend`)
`ManagedPatchRegistry` работает без сторонних управляемых DLL (чистый встроенный реестр патчей) и предоставляет расширяемый интерфейс `IManagedPatchBackend`:
- Декларативные атрибуты `[ManagedPatch(typeof(TargetType), "MethodName")]` с `[ManagedPrefix]`, `[ManagedPostfix]` и `[ManagedFinalizer]`.
- Программная регистрация через `RegisterPrefix(...)`, `RegisterPostfix(...)`, `RegisterFinalizer(...)`, `UnpatchOwner(ownerId)` (вызывает `IManagedPatchBackend.RemovePatches`) и `Invoke(...)` / подключение собственного `IManagedPatchBackend`.

---

## 3. `Longhouse.Butter` — Общие сервисы

### `IEventBus` и `IGameLifecycleService`
Публикация и подписка на типизированные события с приоритетом и поддержкой отмены (`ICancellableEvent`):

```csharp
if (Context.Services.GetService(typeof(IEventBus)) is IEventBus eventBus)
{
    _seasonSub = eventBus.Subscribe<SeasonChangedEvent>(evt =>
    {
        Logger.Info($"Смена сезона: {evt.PreviousSeason} -> {evt.NewSeason} (год {evt.Year})");
    }, priority: 0);
}
```

Встроенные события жизненного цикла в `Longhouse.Butter` (`GameInitializedEvent` и `GameTickEvent` подключены нативно через `Bootstrap` / тик ~60 Гц; `SeasonChangedEvent`, `DayChangedEvent`, `SaveLoadedEvent`, `SaveSavingEvent` и `PlayerSpawnedEvent` — контракты событий для привязки к игровым `UFunction`-хукам):
- `GameInitializedEvent(string GameVersion)`
- `GameTickEvent(float DeltaSeconds)`
- `SaveLoadedEvent(string SaveSlotName)`
- `SaveSavingEvent(string SaveSlotName)` (`ICancellableEvent`)
- `SeasonChangedEvent(Season PreviousSeason, Season NewSeason, int Year)`
- `DayChangedEvent(int NewDay, Season CurrentSeason, int Year)`
- `PlayerSpawnedEvent(nint PlayerControllerPtr, nint PawnPtr)`

### `IModPersistenceService`
Хранение данных мода для каждого слота сохранения в `Longhouse/SaveData/`:
```csharp
persistence.Save(Context.Manifest.Id, "slot1", mySaveData);
var loaded = persistence.Load<MySaveData>(Context.Manifest.Id, "slot1");
```

### `ILocalizationService`
Загрузка JSON-словарей и форматирование локализованных строк:
```csharp
localization.RegisterString("ru", "greeting", "Добро пожаловать, {0}!");
string text = localization.Get("greeting", playerName);
```

### `IHotkeyService`
Регистрация горячих клавиш с модификаторами `KeyModifiers` (`None`, `Shift`, `Control`, `Alt`):
```csharp
_hotkey = hotkeys.Register("my-mod.toggle", 0x77 /* VK_F8 */, KeyModifiers.Control, () => { /* ... */ });
```

### `IGameThreadDispatcher` — Диспетчеризация в игровой поток (Game Thread)
Безопасное выполнение кода из фоновых потоков (`Task`, `HttpClient`, таймеры) в основном потоке UE4:
```csharp
if (Context.Services.GetService(typeof(IGameThreadDispatcher)) is IGameThreadDispatcher dispatcher)
{
    dispatcher.Enqueue(() => dialogue.InvokeWithFText("SetNPCText", replyText));
    // Или асинхронно:
    // int count = await dispatcher.InvokeAsync(() => UObject.TotalObjectCount);
}
```

### `IModSettingsService` — Ванильное UMG-меню настроек (MCM)
Регистрация настроек типа **Checkbox (`bool`)**, **Slider (`float`)**, **String (`string`, с опциональной маской `isPassword`)** и **Dropdown (`IReadOnlyList<string>`)**, которые автоматически отображаются в меню **«Моды»** (`UI_OptionsVerticalMenu_C`) внутри игры:

```csharp
if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
{
    settings.RegisterBool(
        Context.Manifest.Id,
        "EnableSeasonGreeting",
        "Приветствие при смене сезона",
        _config.EnableSeasonGreeting,
        newValue =>
        {
            _config.EnableSeasonGreeting = newValue;
            Config.Save(_config);
            Logger.Info($"EnableSeasonGreeting updated to {newValue}");
        });

    settings.RegisterFloat(
        Context.Manifest.Id,
        "StaminaMultiplier",
        "Множитель выносливости",
        _config.StaminaMultiplier,
        min: 0.5f,
        max: 3.0f,
        step: 0.1f,
        newValue =>
        {
            _config.StaminaMultiplier = newValue;
            Config.Save(_config);
            Logger.Info($"StaminaMultiplier updated to {newValue:F1}");
        });

    settings.RegisterDropdown(
        Context.Manifest.Id,
        "Provider",
        "Провайдер LLM",
        new[] { "Ollama", "OpenAI", "DeepSeek" },
        defaultIndex: 0,
        (idx, option) => Logger.Info($"Выбран провайдер [{idx}]: {option}"));

    settings.RegisterString(
        Context.Manifest.Id,
        "ApiKey",
        "API-ключ",
        "",
        newValue => Logger.Info("API-ключ обновлён."),
        isPassword: true);

    // Сброс всех настроек мода к значениям по умолчанию (также вызывается кнопкой «По умолчанию» в UMG):
    // settings.ResetToDefaults(Context.Manifest.Id);
}
```

---

## 4. `Longhouse.UE5` — Рефлексия UE 4.27 / UE5 и ванильный UMG

`Longhouse.UE5` предоставляет управляемые обёртки над глобальными таблицами `GObjects` (`FUObjectArray`) и `FNamePool`:

```csharp
int count = UObject.TotalObjectCount;
UObject? obj = UObject.Find("/Game/Blueprints/UI/MainMenu/UI_MainMenu.Default__UI_MainMenu_C");
UClass? cls = UClass.Find("UI_MainMenu_C");
UFunction? fn = cls?.FindFunction("Construct");

// Чтение/запись FProperty, строк, TArray и вызов UMG/Blueprint-функций с FText:
if (obj != null && obj.TryGetProperty<int>("Affection", out int affection))
{
    obj.TrySetProperty("Affection", affection + 1);
}
if (obj != null && obj.TryGetStringProperty("SpeakerName", out string speaker))
{
    Logger.Info($"Собеседник: {speaker}");
}
UObject? child = obj?.GetObjectProperty("Main");
string? currentText = child?.GetWidgetText();
obj?.InvokeNoParams("MakeActive");
obj?.InvokeWithFText("SetNPCText", "Здравствуй, путник!");
child?.SetWidgetText("Обновлённый текст");

// Чтение TArray<UObject*> и динамическое создание UMG-виджетов:
IReadOnlyList<UObject> children = child?.GetObjectArray("Slots") ?? Array.Empty<UObject>();
UClass? replyCls = UClass.Find("UI_Reply_C");
if (obj != null && child != null && replyCls != null)
{
    UObject? newWidget = UObject.CreateWidget(obj, replyCls);
    if (newWidget != null)
    {
        UObject? panelSlot = child.AddChild(newWidget);
    }
}
string? classJson = cls?.ExportMetadataJson();
// Декодирование 24-байтового FText-буфера из параметров ProcessEvent:
// string? decoded = UObject.FTextToString(ftextBytes);
```

- **`SdkDumper` и CLI `Longhouse.SdkGen`**: анализирует `umg_dump.txt` или живые метаданные `UClass.ExportMetadataJson()` для генерации типизированных C#-обёрток (`Longhouse.SDK.MedievalDynasty`):
  ```powershell
  dotnet run --project managed/tools/Longhouse.SdkGen -- --input Longhouse/Logs/umg_dump.txt --output generated_sdk --filter UI_
  ```
- **Интеграция с ванильным UMG**: подробное описание работы с `UI_MainMenu_C`, `UI_SocialPanel` и `UI_OptionsVerticalMenu_C` приведено в [Архитектуре UMG-меню модов](../modding/umg-mod-menu.md).
- **LLM / AI-диалоги для NPC**: подробный пошаговый гайд с `IGameThreadDispatcher` и `UI_Dialogue_C` см. в [Создании мода с LLM / AI-диалогами](llm-npc-mod-guide.md).

<!-- TODO - Coop: Кооперативный мультиплеер запланирован в следующих версиях. -->
