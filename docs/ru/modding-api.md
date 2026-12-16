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
- `Services` (`IServiceProvider`) — доступ к `IEventBus`, `IGameLifecycleService`, `ISaveSessionService`, `IModPersistenceService`, `ILocalizationService`, `IHotkeyService`, `ITextInputService`, `IModSettingsService`, `IGameThreadDispatcher`, `UFunctionHookRegistry` и всем **14** доменным сервисам `Longhouse.Game`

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

### `IEventBus`, `IGameLifecycleService` и `ISaveSessionService`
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

Встроенные события жизненного цикла в `Longhouse.Butter` **автоматически подключены** через `Longhouse.Runtime.GameLifecycleObserver`:
- опрос `BP_TimeManager_C.Time` (`StGameTime` — 24-байтовая структура `[Hour, Minute, Second, Season, Day, Year]`, где `Day is >= 0 and <= 31` и `NormalizedDay` преобразует `0 -> 1`) раз в `0.5` с с обновлением `IGameLifecycleService.CurrentMinute` и `CurrentHour` (по умолчанию `8`);
- опрос `PC_Player_C.PlayerCharacterReference` с интервалом `0.5` с (явное игнорирование `P_InitPawn_C`) + fallback для **Continue** из главного меню (`SaveLoadedEvent` при появлении живого павна вне 3-секундного окна после загрузки/новой кампании);
- `ProcessEvent`-хуки на реальные `UFunction` сохранения/загрузки/новой кампании (`GM_MedievalDynasty_C`: `BPI_QuickSave`, `BPI_AutoSave`, `BPI_SaveGameToSelectedSlot`, `BPI_CreateNewSaveGame`, `BPI_SaveData`, `BPI_LoadGameFromSelectedSlot`, `BPI_QuickLoad`, `BPI_OnSaveLoad`, `SaveLoadTasksEnd`, `LoadNewGameMaps`; `BP_SystemsManager_C:SaveSystems`; `BP_VillageManager_C:LoadSaveFileIntoSystem_OnFinish`; `GameplayStatics`) с 2-секундным дебаунсом;
- fallback-наблюдатель каталога `.sav` (`%LOCALAPPDATA%\Medieval_Dynasty\Saved\SaveGames`, опрос раз в `1.0` с с фиксацией базового снимка при `Start()`).

События жизненного цикла:
- `GameInitializedEvent(string GameVersion)`
- `GameTickEvent(float DeltaSeconds)` (~60 Гц тик игрового потока)
- `SaveLoadedEvent(string SaveSlotName, string? SaveFilePath = null, bool IsQuickOrAutoSave = false)`
- `SaveSavingEvent(string SaveSlotName, string? SaveFilePath = null, bool IsQuickOrAutoSave = false)` (`ICancellableEvent` — `IsCancelled = true` отменяет оригинальный вызов сохранения)
- `NewCampaignStartedEvent(string WorldKey)`
- `SeasonChangedEvent(Season PreviousSeason, Season NewSeason, int Year)`
- `DayChangedEvent(int NewDay, Season CurrentSeason, int Year)`
- `HourChangedEvent(int NewHour, int CurrentDay, Season CurrentSeason, int Year)`
- `PlayerSpawnedEvent(nint PlayerControllerPtr, nint PawnPtr)`

Сервис сессии сохранения **`ISaveSessionService`** отслеживает актуальный активный слот, путь последнего `.sav`-файла и признак новой кампании:
```csharp
if (Context.Services.GetService(typeof(ISaveSessionService)) is ISaveSessionService saveSession &&
    Context.Services.GetService(typeof(IGameLifecycleService)) is IGameLifecycleService lifecycle)
{
    Logger.Info($"Слот: {saveSession.ActiveSaveSlotName ?? "none"} | Файл: {saveSession.LastTouchedSaveFilePath} | Время: {lifecycle.CurrentHour:00}:{lifecycle.CurrentMinute:00}");
}
```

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
// Для чтения сырых структур (например, 56-байтной ST_ItemInventorys) из параметров ProcessEvent:
// call.TryGetRawBytes("OutItem", buffer, out int bytesCopied);
// call.TryReadRawBytesAt(offset, buffer);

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

`Longhouse.Game` предоставляет **14** типобезопасных, null-safe доменных сервисов, автоматически регистрируемых в `Bootstrap` через `LonghouseGameServices.RegisterAll(...)`. Все сервисы доступны через `Context.Services.GetService(typeof(IService))` и безопасно возвращают пустые/дефолтные значения при офлайн-выполнении (например, в юнит-тестах).

| Интерфейс сервиса | Основные возможности |
|---|---|
| `IPlayerService` | `GetPlayerCharacter()` (находит `BP_PlayerCharacter_C`, игнорируя `P_InitPawn_C`), `GetSnapshot()`, `AddSkillProgress(PlayerSkillType, float)` (через `SetSkillActualProgress(SkillToUpdate: byte, NewProgress: float)`), `AdjustStat(PlayerStatKind, float)` (на `BP_CharacterStatsComponent` в шкале `0.0..1.0`), событие `PlayerDamaged` |
| `IItemCatalogService` | Каталог `DT_Items` (кэш живого `UDataTable` + негативный кэш промахов + O(1) поиск, `InvalidateLiveCache()`): `GetAllItems()`, `FindByRowName()`, `FindByNameOrAlias()`, `RegisterAlias()`, `RegisterItem()`, `RefreshFromDataTable()` |
| `IInventoryService` | Работает с `BP_PlayerCharacter_C.InventoryComponent` через `UFunctionCall` (`AddItemToInventory_BPI`, `RemoveItemFromInventory_ForTransfer`; монеты масштабируются `1:10` через `CoinUnitsPerWholeCoin = 10`, `FName("Coin")` с fallback `"Coins"`; 1.5s TTL-кэш + `InvalidateCache()`): `GetPlayerCoins()`, `TryAddPlayerCoins()`, `TryRemovePlayerCoins()`, `GetPlayerItems()` (читает `Inventory_New` `TMap<FName, ST_InventoryItemsArray>` и `GetInventoryItems_BPI` со структурами `ST_ItemInventorys`), `GetPlayerItemCount()`, `TryGiveItemToPlayer()`, `TryTakeItemFromPlayer()`, `GetPlayerCurrentWeightKg()`, `GetPlayerMaxWeightKg()`, `GetPlayerWeightSummary()` (`PlayerWeightSummary`), `GetPlayerCarryWeightAndCoins()` (`PlayerWeightAndCoins` — лёгкое скалярное чтение без скана слотов), `GetPlayerEquippedItems()` (`FindArmor(0..9)` + 56B `ST_ItemInventorys` без полного скана рюкзака), `TryTransferItemBetweenPlayerAndNpc()`, `TryDepositToPlayerVillageStorage()` |
| `INpcInventoryService` | Инвентарь и монеты живых NPC (`Coin` `1:10`, `Inventory_New` `TMap` + `GetInventoryItems_BPI` / `ST_ItemInventorys`, 30s/3s TTL-кэш с `InvalidateNpcCache()` и автоинвалидацией при мутациях/смене сейва): `HasInventoryComponent()`, `GetNpcCoins()`, `GetNpcItems()`, `TryAddNpcItem()`, `TryRemoveNpcItem()` |
| `ITradeService` | `OpenTradeWindow(merchantActorPtr)`, одноразовый `IDisposable` модификатор `SetTemporaryPriceModifier(buyMult, sellMult, merchantActorPtr)` (живые хуки `InventoryComponent_C:CalculateItemTradePricePerUnit`, `UI_Trading_C:FinalizeTrade` / `UI_TradeItem`, `UI_Trading_Trader_C:Init` / `UpdateMagazineTab` / `UpdateMoneyAndWeight`), `GetEffectivePriceModifier()`, событие `TransactionCompleted` |
| `INpcService` | Стабильный `ComputePersistentNpcId(DisplayName + Gender + BirthYear)`, `GetFromDialogue()` (`PC_Player_C` → `BP_RelationsComponent.InDialogueCharacter` + fallback по `SpeakerName` в радиусе 6 м и `IDialogueUiService.IsMerchantDialogue`), `GetFromActor()` (`float` `Age` через `MathF.Floor`, `PartnerName` / `ChildrenNames`, `SettlementReference`, `IsMerchant`, `IsMerchantProfessionName()`), `GetActorLocation(nint)` (без `GObjects`-сканов), `FindByPersistentId()`, `FindNearbyNpcs()` (отфильтровывает неинициализированных `BP_NPC_C_*`), `SetAffection()` и `SetMood()` (с автообновлением `UI_Dialogue_C`), `RefreshDialogueStats()`, `SetNpcSkillProgress()`, `RecruitToPlayerVillage()`, событие `GiftGivenToNpc` |
| `INpcNavigationService` | `PauseRoutineAi()` (`BrainComponent.StopLogic` + `ClearFocus` + `StopMovement`), `ResumeRoutineAi()` (`BrainComponent.RestartLogic`), `FollowActor()`, `MoveToLocation()`, `StopMovement()`, `LookAt()`, `ResolveLandmarkOrBuilding()` (здания игрока `BP_MasterBuild_C`, поселения Valley/Oxbow EN/RU, ориентиры и живые NPC) |
| `INpcCombatSupportService` | `FindHostilesInRadius()`, `TryCommandNativeAttack()`, `ApplyCompanionStrike()` (вызывает `UGameplayStatics::ApplyDamage` через `UFunctionCall`), событие `HostileKilledNearby` |
| `INpcAnimationService` | `IsUsingFurnitureOrWorkstation()`, `PlayEmote(npcActorPtr, NpcEmoteKind)`, `PlayAnimMontageByName()` (сессионно-кэшируемый поиск `UAnimMontage` в `GObjects`, фильтр `IsExcludedNpcMontage`, `Mesh.GetAnimInstance().Montage_Play` со строгой проверкой `duration > 0.0f`), `StopActiveEmote()` (`Montage_Stop`) |
| `IVillageService` | `GetPlayerVillageOverview()`, `AddDynastyReputation()` (`DynastyReputation` — строго `int32` / `int`, смещение `784`, никогда не `float`), `AssignVillagerToWorkplace()`, `AssignVillagerToHouse()`, `SetBuildingProductionFocus()` |
| `IDialogueUiService` | `RegisterCustomTopOption()` (возвращает `IDisposable`), `GetRegisteredCustomOptions()`, `InjectTopDialogueButton()` (`CanvasPanel_0` без сдвига индексов `PlayerResponseVerticalBox`), `ShowCustomDialogueOptions()` (`CustomDialogueMenuItem`, `ESlateVisibility.HitTestInvisible` для неинтерактивных), `RestoreVanillaDialogueOptions()`, `GetVanillaReplyTexts()`, `SuppressVanillaConfirm()` (`IsConfirmBlocked`), `IsMerchantDialogue()`, `SetNpcReplyText()`, `GetCurrentVanillaReplies()`, `TriggerVanillaReply()`, `ShowHudToast()`, автоочистка и сброс `IsConfirmBlocked` на `UI_Dialogue_C.Destruct` |
| `IWorldSpeechBubbleService` | `ShowBubbleAboveNpc(npcActorPtr, text, durationSeconds)` — безопасный вывод через `UI_ChatterText_C.txt_Chatter` (без небезопасных вызовов `ShowChatterText` / `PlayChatter` на акторе) |
| `IWorldEnvironmentService` | `GetDateTime()` (читает `BP_TimeManager_C.Time` как `StGameTime` с 0-based `Day` / `NormalizedDay`), `GetWeather()` (`WeatherSnapshot`), `GetCurrentMapRegion()` (`"Valley"` \| `"Oxbow"`), `ResolveNearestSettlement(worldLocation, maxRadiusMeters = 350f)` (20-секундный TTL-кэш + `InvalidateSettlementCache()`, строгая изоляция таблиц Valley/Oxbow и приоритет живых маркеров), `GetCurrentPlayerSettlement()` |
| `ICrimeService` | Событие `CrimeCommitted`, `ReportCrime(CrimeEvent)` |

### Верифицированные детали UE 4.27 (Medieval Dynasty)

При работе с `Longhouse.Game` и прямом использовании `UObject` / `UFunctionCall` учитывайте следующие проверенные на живой игре детали UE 4.27 (подробнее см. [Исправления для живой игры и новые API (v0.1.0)](../releases/v0.1.0-live-game-fixes-and-api.md)):

1. **`VillageService` (`DynastyReputation`):** свойство имеет тип строго **`int32`** (`int`, смещение `784`), никогда не `float`.
2. **`InventoryService` и `INpcInventoryService` (`InventoryComponent`):** операции выполняются через `UFunctionCall`:
   - `AddItemToInventory_BPI` вызывается с `PassCondition=1`, `UpdateInventory=1`, `CountAsPickUp=1`;
   - `RemoveItemFromInventory_ForTransfer` вызывается с `ItemName`, `UpdateInventory=1`;
   - монеты хранятся в десятых долях (**`1:10`**, `CoinUnitsPerWholeCoin = 10`) под `FName("Coin")` (fallback `"Coins"`): `TryAddPlayerCoins(25)` передаёт `250` внутренних единиц, а `GetPlayerCoins()` / `GetNpcCoins()` делят на `10`;
   - `GetPlayerCarryWeightAndCoins()` читает вес, пороги перегруза и монеты напрямую из скалярных свойств без сканирования слотов;
   - `GetPlayerEquippedItems()` перебирает `FindArmor(slot = 0..9)` с чтением 56-байтной `ST_ItemInventorys` через `UFunctionCall.TryGetRawBytes`, а также проверяет `IsEquipped`, `GetCurrentlyEquippedItem`, `ArmorCharacter` и `QuickSlots` (без полного скана рюкзака);
   - `GetPlayerItems()` и `GetNpcItems()` читают `Inventory_New` (`TMap<FName, ST_InventoryItemsArray>`) и `GetInventoryItems_BPI` со структурами `ST_ItemInventorys`; `InventoryService` кэширует снимки с TTL `1.5` с (`InvalidateCache()`), а `NpcInventoryService` использует `30` с кэш компонентов и `3` с кэш предметов (`InvalidateNpcCache()`, автоинвалидация при мутациях и `SaveLoadedEvent` / `NewCampaignStartedEvent`).
3. **`PlayerService` (`BP_CharacterStatsComponent`):** витальные параметры (`health`, `water`, `Food`, `Stamina`, `Dirtiness`, `Poison`, `Cold`, `Overheating`, `IsInjured`, `IsSick`) читаются и записываются на дочернем компоненте `BP_CharacterStatsComponent` с сохранением нормализованной шкалы **`0.0..1.0`**. Навыки обновляются вызовом `SetSkillActualProgress(SkillToUpdate: byte, NewProgress: float)`.
4. **`NpcService` (`BP_CharacterStatsComponent_C` / `BP_CharacterRelationsComponent_C` / `UI_Dialogue_C`):**
   - `GetFromDialogue()` разрешает собеседника через `PC_Player_C` → `PlayerCharacterReference` → `BP_RelationsComponent.InDialogueCharacter` (с fallback на `SpeakerName` в радиусе `6` м) и учитывает `IDialogueUiService.IsMerchantDialogue()` для автодетекта торговцев;
   - `Name`/`Sex`/`Age` (`float`, `MathF.Floor` через `DecodeRawAge`)/`CurrentMood`/`TargetMood` читаются с `BP_CharacterStatsComponent_C`, `Affection` (`IncreaseAffection` / `Decrease Affection`) и семейные поля `PartnerName` (`Partner`) / `ChildrenNames` (`Children`) — с `BP_CharacterRelationsComponent_C`; `SettlementReference` приоритетно задаёт поселение, а `IsMerchant` / `IsMerchantProfessionName()` определяют торговцев;
   - `GetActorLocation(nint)` возвращает координаты NPC без `GObjects`-сканов;
   - `SetAffection()` и `SetMood()` автоматически вызывают `RefreshDialogueStats()` для живого обновления `UI_Dialogue_C.txt_Affection` и `txt_Mood`.
5. **`DialogueUiService` и `WorldSpeechBubbleService` (`UI_Dialogue_C` / `UI_Reply_C` / `UI_ChatterText_C`):** контейнер реплик разрешается в порядке `PlayerResponseVerticalBox` → `PlayerResponseBox` → `RepliesBox`. `InjectTopDialogueButton` добавляет верхнюю кнопку в `CanvasPanel_0` без сдвига индексов `0..N-1`; `ShowCustomDialogueOptions` и `RestoreVanillaDialogueOptions` управляют подменю (`ESlateVisibility.HitTestInvisible` для неинтерактивных пунктов); `SuppressVanillaConfirm` переключает `UI_Dialogue_C.IsConfirmBlocked`; `UI_Dialogue_C.Destruct` выполняет автоочистку. `WorldSpeechBubbleService.ShowBubbleAboveNpc` выводит текст напрямую в `UI_ChatterText_C.txt_Chatter` без небезопасных вызовов на акторе NPC.
6. **`WorldEnvironmentService` (`BP_TimeManager_C.Time`):** `Time` / `ST_Time` — 24-байтовая структура `StGameTime` `[Hour, Minute, Second, Season, Day, Year]` (допускает 0-based `Day is >= 0 and <= 31` с `NormalizedDay`: `0 -> 1`); `GetCurrentMapRegion()` возвращает `"Valley"` или `"Oxbow"`; `ResolveNearestSettlement()` использует 20-секундный TTL-кэш (`InvalidateSettlementCache()`, автоинвалидация на `SaveLoadedEvent`/`NewCampaignStartedEvent`), строгую изоляцию таблиц **Valley** / **Oxbow** и приоритет построек игрока (`BP_MasterBuild_C` + `BP_VillageManager_C`) и живых маркеров поселений.
7. **`TradeService` и `NpcAnimationService`:**
   - `TradeService` перехватывает `InventoryComponent_C:CalculateItemTradePricePerUnit`, `UI_Trading_C:FinalizeTrade` / `UI_TradeItem` и `UI_Trading_Trader_C:Init` / `UpdateMagazineTab` / `UpdateMoneyAndWeight` для живого применения `SetTemporaryPriceModifier` и событий `TransactionCompleted`;
   - `NpcAnimationService` фильтрует монтажи животных/игрока (`IsExcludedNpcMontage`) и требует `duration > 0.0f` от `Montage_Play` / `PlayAnimMontage`.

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
