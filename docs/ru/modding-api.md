# Справочник Longhouse Modding API

Документация по управляемым API в `Longhouse.Core`, `Longhouse.Patching`, `Longhouse.Butter`, `Longhouse.UE5` и `Longhouse.Game` для **Medieval Dynasty** (UE 4.27 / UE5).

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
- `Services` (`IServiceProvider`) — доступ к `IEventBus`, `IGameLifecycleService`, `IModPersistenceService`, `ILocalizationService`, `IHotkeyService`, `ITextInputService`, `IModSettingsService`, `IGameThreadDispatcher`, `UFunctionHookRegistry` и всем 13 доменным сервисам `Longhouse.Game`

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

Встроенные события жизненного цикла в `Longhouse.Butter` **автоматически подключены** через `Longhouse.Runtime.GameLifecycleObserver` (опрос `BP_TimeManager_C.Time` и `PC_Player_C.PlayerCharacterReference` с интервалом 0.5 с и явным игнорированием `P_InitPawn_C`, плюс `ProcessEvent`-хуки на `GameplayStatics.LoadGameFromSlot` / `SaveGameToSlot`):
- `GameInitializedEvent(string GameVersion)`
- `GameTickEvent(float DeltaSeconds)` (~60 Гц тик игрового потока)
- `SaveLoadedEvent(string SaveSlotName)`
- `SaveSavingEvent(string SaveSlotName)` (`ICancellableEvent` — `IsCancelled = true` отменяет оригинальный `SaveGameToSlot`)
- `SeasonChangedEvent(Season PreviousSeason, Season NewSeason, int Year)`
- `DayChangedEvent(int NewDay, Season CurrentSeason, int Year)`
- `HourChangedEvent(int NewHour, int CurrentDay, Season CurrentSeason, int Year)`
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

### `IHotkeyService` (Нажатие и удержание / Push-to-Talk)
Регистрация горячих клавиш по нажатию и **удержанию** (`RegisterHold`) с модификаторами `KeyModifiers` (`None`, `Shift`, `Control`, `Alt`). При потере фокуса окна (`WM_KILLFOCUS`) автоматически вызывается `ReleaseAllHeld()`, чтобы зажатые клавиши не «залипали» при Alt-Tab:
```csharp
_hotkey = hotkeys.Register("my-mod.toggle", 0x77 /* VK_F8 */, KeyModifiers.Control, () => { /* ... */ });

_ptt = hotkeys.RegisterHold(
    "my-mod.ptt",
    0x56 /* 'V' */,
    KeyModifiers.None,
    onPressed: () => Logger.Info("Push-to-talk включён"),
    onReleased: () => Logger.Info("Push-to-talk выключен"));
```

### `ITextInputService` — Эксклюзивный захват текстового ввода
Захват Unicode-ввода (`WM_CHAR`, Backspace, Enter, Escape, вставка Ctrl+V в UTF-8, стрелки Вверх/Вниз и `WM_KILLFOCUS`) напрямую из `WndProc` без утечки нажатий в игру:
```csharp
if (Context.Services.GetService(typeof(ITextInputService)) is ITextInputService textInput)
{
    var options = new TextInputCaptureOptions(
        InitialText: "",
        MaxLength: 256,
        AllowPaste: true,
        EndOnEnter: true,
        EndOnEscape: true,
        EndOnFocusLost: true);

    _captureSession = textInput.BeginCapture(options, mySessionHandler); // реализует ITextInputSessionHandler
}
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

// Чтение TArray, поиск в DataTable, создание FName, запись строк и динамическое создание UMG-виджетов:
IReadOnlyList<UObject> children = child?.GetObjectArray("Slots") ?? Array.Empty<UObject>();
FName rowName = FName.FindOrAdd("Item_Apple", allowCreate: true);
obj?.WriteStringProperty("SpeakerName", "Расимир");

// Fluent-конструктор UFunctionCall (автоматически определяет ParmsSize через GetFunctionInfo и смещения параметров):
using (var call = UFunctionCall.Create(targetActor, "K2_GetActorLocation"))
{
    if (call.IsValid && call.TryInvoke() && call.TryGetResult(out FVector pos))
    {
        Logger.Info($"Актор в координатах ({pos.X}, {pos.Y}, {pos.Z})");
    }
}

// Запросы по живому миру (пропускают CDO и объекты PendingKill):
IReadOnlyList<UObject> npcs = UWorldQuery.FindLiveInstances("BP_NPC_C", persistentLevelOnly: true);
IReadOnlyList<ActorDistanceResult> nearby = UWorldQuery.FindActorsInRadius(playerObj, radiusCm: 3000f, className: "BP_NPC_C");

UClass? replyCls = UClass.Find("UI_Reply_C");
if (obj != null && child != null && replyCls != null)
{
    UObject? newWidget = UObject.CreateWidget(obj, replyCls);
    if (newWidget != null)
    {
        UObject? panelSlot = child.AddChild(newWidget);
    }
}
string? classJson = cls?.ExportMetadataJson(includeSuper: true);
// Декодирование 24-байтового FText-буфера из параметров ProcessEvent:
// string? decoded = UObject.FTextToString(ftextBytes);
```

- **`SdkDumper` и CLI `Longhouse.SdkGen`**: анализирует `umg_dump.txt` или живые метаданные `UClass.ExportMetadataJson()` для генерации типизированных C#-обёрток (`Longhouse.SDK.MedievalDynasty`):
  ```powershell
  dotnet run --project managed/tools/Longhouse.SdkGen -- --input Longhouse/Logs/umg_dump.txt --output generated_sdk --filter UI_
  ```
- **Интеграция с ванильным UMG**: подробное описание работы с `UI_MainMenu_C`, `UI_SocialPanel` и `UI_OptionsVerticalMenu_C` приведено в [Архитектуре UMG-меню модов](../modding/umg-mod-menu.md).
- **LLM / AI-диалоги для NPC**: подробный пошаговый гайд с `IGameThreadDispatcher` и `UI_Dialogue_C` см. в [Создании мода с LLM / AI-диалогами](llm-npc-mod-guide.md).

---

## 5. `Longhouse.Game` — Доменные сервисы Medieval Dynasty

`Longhouse.Game` предоставляет 13 типобезопасных, null-safe доменных сервисов, автоматически регистрируемых в `Bootstrap` через `LonghouseGameServices.RegisterAll(...)`. Все сервисы доступны через `Context.Services.GetService(typeof(IService))` и безопасно возвращают пустые/дефолтные значения при офлайн-выполнении (например, в юнит-тестах).

| Интерфейс сервиса | Основные возможности |
|---|---|
| `IPlayerService` | `GetPlayerCharacter()` (находит `BP_PlayerCharacter_C`, игнорируя `P_InitPawn_C`), `GetSnapshot()`, `AddSkillProgress(PlayerSkillType, float)` (через `SetSkillActualProgress(SkillToUpdate: byte, NewProgress: float)`), `AdjustStat(PlayerStatKind, float)` (на `BP_CharacterStatsComponent` в шкале `0.0..1.0`), событие `PlayerDamaged` |
| `IItemCatalogService` | Каталог `DT_Items`: `GetAllItems()`, `FindByRowName()`, `FindByNameOrAlias()`, `RegisterAlias()`, `RegisterItem()`, `RefreshFromDataTable()` |
| `IInventoryService` | Работает с `BP_PlayerCharacter_C.InventoryComponent` через `UFunctionCall` (`AddItemToInventory_BPI`, `RemoveItemFromInventory_ForTransfer`; монеты — `FName("Coin")` с fallback `"Coins"`): `GetPlayerCoins()`, `TryAddPlayerCoins()`, `TryRemovePlayerCoins()`, `GetPlayerItems()`, `GetPlayerItemCount()`, `TryGiveItemToPlayer()`, `TryTakeItemFromPlayer()`, `GetPlayerCurrentWeightKg()`, `GetPlayerMaxWeightKg()`, `TryDepositToPlayerVillageStorage()` |
| `ITradeService` | `OpenTradeWindow(merchantActorPtr)`, одноразовый `IDisposable` модификатор `SetTemporaryPriceModifier(buyMult, sellMult, merchantActorPtr)`, `GetEffectivePriceModifier()`, событие `TransactionCompleted` |
| `INpcService` | Стабильный `ComputePersistentNpcId(DisplayName + Gender + BirthYear)`, `GetFromDialogue()`, `GetFromActor()`, `FindByPersistentId()`, `FindNearbyNpcs()`, `SetAffection()`, `SetMood()`, `SetNpcSkillProgress()`, `RecruitToPlayerVillage()`, событие `GiftGivenToNpc` |
| `INpcNavigationService` | `PauseRoutineAi()`, `ResumeRoutineAi()`, `FollowActor()`, `MoveToLocation()`, `StopMovement()`, `LookAt()`, `ResolveLandmarkOrBuilding()` |
| `INpcCombatSupportService` | `FindHostilesInRadius()`, `TryCommandNativeAttack()`, `ApplyCompanionStrike()` (вызывает `UGameplayStatics::ApplyDamage` через `UFunctionCall`), событие `HostileKilledNearby` |
| `INpcAnimationService` | `IsUsingFurnitureOrWorkstation()`, `PlayEmote(npcActorPtr, NpcEmoteKind)`, `PlayAnimMontageByName()`, `StopActiveEmote()` |
| `IVillageService` | `GetPlayerVillageOverview()`, `AddDynastyReputation()` (`DynastyReputation` — строго `int32` / `int`, смещение `784`, никогда не `float`), `AssignVillagerToWorkplace()`, `AssignVillagerToHouse()`, `SetBuildingProductionFocus()` |
| `IDialogueUiService` | `RegisterCustomTopOption()` (возвращает `IDisposable`, Prefix-хук на `BndEvt__Button_52_K2Node_ComponentBoundEvent_39_OnButtonClickedEvent__DelegateSignature` с `SkipOriginal = true` без смещения ванильных индексов `0..N-1`), `GetRegisteredCustomOptions()`, `SetNpcReplyText()`, `GetCurrentVanillaReplies()` (разрешает `PlayerResponseVerticalBox` → `PlayerResponseBox` → `RepliesBox`), `TriggerVanillaReply()`, `ShowHudToast()` |
| `IWorldSpeechBubbleService` | `ShowBubbleAboveNpc(npcActorPtr, text, durationSeconds)` |
| `IWorldEnvironmentService` | `GetDateTime()` (`GameDateTime` с `TimeOfDayLabel`), `GetWeather()` (`WeatherSnapshot`) |
| `ICrimeService` | Событие `CrimeCommitted`, `ReportCrime(CrimeEvent)` |

### Верифицированные детали UE 4.27 (Medieval Dynasty)

При работе с `Longhouse.Game` и прямом использовании `UObject` / `UFunctionCall` учитывайте следующие проверенные на живой игре детали UE 4.27:

1. **`VillageService` (`DynastyReputation`):** свойство имеет тип строго **`int32`** (`int`, смещение `784`), никогда не `float`.
2. **`InventoryService` (`BP_PlayerCharacter_C.InventoryComponent`):** операции выполняются через `UFunctionCall`:
   - `AddItemToInventory_BPI` вызывается с `PassCondition=1`, `UpdateInventory=1`, `CountAsPickUp=1`;
   - `RemoveItemFromInventory_ForTransfer` вызывается с `ItemName`, `UpdateInventory=1`;
   - монеты адресуются через `FName("Coin")` с fallback `"Coins"`.
3. **`PlayerService` (`BP_CharacterStatsComponent`):** витальные параметры (`health`, `water`, `Food`, `Stamina`, `Dirtiness`, `Poison`, `Cold`, `Overheating`, `IsInjured`, `IsSick`) читаются и записываются на дочернем компоненте `BP_CharacterStatsComponent` с сохранением нормализованной шкалы **`0.0..1.0`**. Навыки обновляются вызовом `SetSkillActualProgress(SkillToUpdate: byte, NewProgress: float)`.
4. **`DialogueUiService` (`UI_Dialogue_C` / `UI_Reply_C`):** контейнер реплик разрешается в порядке `PlayerResponseVerticalBox` → `PlayerResponseBox` → `RepliesBox`. Клики по пользовательским верхним опциям перехватываются Prefix-хуком на `BndEvt__Button_52_K2Node_ComponentBoundEvent_39_OnButtonClickedEvent__DelegateSignature` (`SkipOriginal = true`), не сдвигая ванильные индексы ответов `0..N-1`.

```csharp
using Longhouse.Game;

if (Context.Services.GetService(typeof(IPlayerService)) is IPlayerService player &&
    Context.Services.GetService(typeof(IInventoryService)) is IInventoryService inventory &&
    Context.Services.GetService(typeof(IWorldEnvironmentService)) is IWorldEnvironmentService env)
{
    var state = player.GetSnapshot();
    var dt = env.GetDateTime();
    Logger.Info($"День {dt.Day} ({dt.TimeOfDayLabel}) | Монеты: {inventory.GetPlayerCoins()} | Здоровье: {state?.Health:F0}");
}
```

<!-- TODO - Coop: Кооперативный мультиплеер запланирован в следующих версиях. -->
