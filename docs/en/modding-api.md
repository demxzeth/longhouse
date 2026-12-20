# Longhouse Modding API Reference

This reference covers the managed APIs exposed by `Longhouse.Core`, `Longhouse.Patching`, `Longhouse.Butter`, `Longhouse.UE5`, and `Longhouse.Game` for **Medieval Dynasty** (UE 4.27 / UE5).

---

## 1. `Longhouse.Core` — Lifecycle, Logging, Config & Dependencies

### `IMod` & `ModBase`
Mods implement `IMod` or inherit from `ModBase`, which provides `Context`, `Logger`, and `Config`:

```csharp
public interface IMod
{
    void OnLoad(IModContext context);     // Called after assembly load; load config here
    void OnInitialize();                  // Called after all mods load; subscribe to services/hooks
    void OnTick(float deltaSeconds);      // Called per frame tick
    void OnUnload();                      // Called on shutdown; dispose hooks/subscriptions
}
```

`IModContext` exposes:
- `Manifest` (`ModManifest`) — parsed `mod.json`
- `Logger` (`ILogger`) — `Trace`, `Debug`, `Info`, `Warn`, `Error`, `Fatal` (writes to `longhouse_native.log`)
- `Config` (`IConfigService`) — `Load<T>(fileName = "config.json")` and `Save<T>(config, fileName = "config.json")` inside `ModDirectory`
- `ModDirectory` / `LonghouseDirectory` (`string`)
- `Services` (`IServiceProvider`) — resolves `IEventBus`, `IGameLifecycleService`, `ISaveSessionService`, `IModPersistenceService`, `ILocalizationService`, `IHotkeyService`, `ITextInputService`, `IModSettingsService`, `IGameThreadDispatcher`, `UFunctionHookRegistry`, and all **14** `Longhouse.Game` domain services

### Dependency Resolution & Fault-Tolerant Diagnostics
`ModDependencyResolver` performs a topological sort over `mod.json` `dependencies` (detecting missing required dependencies and cycles) and uses `loadPriority` as a deterministic tie-breaker.

`ModLoader` is **fault-tolerant**: if one mod has a missing dependency, dependency cycle, or load exception, `ModLoader` records a `ModLoadDiagnostic` (`ModLoadStatus`: `Loaded`, `MissingDependency`, `CycleDetected`, `Failed`) and continues loading remaining healthy mods. Diagnostics are forwarded to the UMG Mods menu (`[!]` prefix + error details).

---

## 2. `Longhouse.Patching` — Two-Level Hooking

### UE4.27 / UE5 `UFunction` Hooks (`ProcessEvent`)
Use `[UFunctionHook]` or `UFunctionHookRegistry` to intercept Blueprint/UE `UFunction` calls. `HookManager` normalizes `:` and `.` separators automatically, so both `...UI_Dialogue_C:InitDialogue` and `...UI_Dialogue_C.InitDialogue` match identically.
> **Note:** `Prefix` and `Postfix` phases are wired natively through `ProcessEvent`; `Finalizer` is supported only in managed/test dispatch (`NotSupportedException` is thrown if registered natively).

```csharp
using Longhouse.Patching;

// Declarative attribute style:
[UFunctionHook(
    "Function /Game/Blueprints/Player/BP_PlayerCharacter.BP_PlayerCharacter_C:ReceiveBeginPlay",
    UFunctionHookPhase.Postfix,
    priority: 0)]
public static void OnPlayerBeginPlay(UFunctionHookContext ctx)
{
    // In Prefix hooks, set ctx.SkipOriginal = true to prevent the original ProcessEvent call.
}
```

Or register dynamically in `OnInitialize()` (returns `IDisposable` for clean unload):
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

### Native Address Hooks (`NativeHookHandle`)
For detours at raw native addresses (found via `NativeHostBridge.FindPattern`):
```csharp
var status = NativeHookHandle.Create(targetAddress, detourFnPtr, out var hook);
hook?.Enable();
```

### Managed-to-Managed Patching (`[ManagedPatch]` + `IManagedPatchBackend`)
`ManagedPatchRegistry` ships with a clean, zero-dependency in-process patch registry (no third-party managed DLLs) and an extensible `IManagedPatchBackend` interface:
- Declarative `[ManagedPatch(typeof(TargetType), "MethodName")]` with `[ManagedPrefix]`, `[ManagedPostfix]`, and `[ManagedFinalizer]`.
- Programmatic `RegisterPrefix(...)`, `RegisterPostfix(...)`, `RegisterFinalizer(...)`, `UnpatchOwner(ownerId)` (which invokes `IManagedPatchBackend.RemovePatches`), and `Invoke(...)` / custom `IManagedPatchBackend` integration.

---

## 3. `Longhouse.Butter` — Shared Services

### `IEventBus`, `IGameLifecycleService` & `ISaveSessionService`
Publish and subscribe to typed events with optional priority and cancellation (`ICancellableEvent`):

```csharp
if (Context.Services.GetService(typeof(IEventBus)) is IEventBus eventBus)
{
    _seasonSub = eventBus.Subscribe<SeasonChangedEvent>(evt =>
    {
        Logger.Info($"Season changed: {evt.PreviousSeason} -> {evt.NewSeason} (Year {evt.Year})");
    }, priority: 0);
}
```

Built-in lifecycle events in `Longhouse.Butter` are **auto-wired** by `Longhouse.Runtime.GameLifecycleObserver`:
- 0.5 s throttled polling of `BP_TimeManager_C.Time` (`StGameTime` — 24-byte `[Hour, Minute, Second, Season, Day, Year]` struct, allowing 0-based `Day is >= 0 and <= 31` with `NormalizedDay` mapping `0 -> 1`), updating `IGameLifecycleService.CurrentMinute` and `CurrentHour` (defaults to `8`);
- 0.5 s throttled polling of `PC_Player_C.PlayerCharacterReference` (explicitly ignoring `P_InitPawn_C`), with a **Continue from Main Menu** fallback (`SaveLoadedEvent` emitted on non-`P_InitPawn_C` spawn when no load or new campaign fired in the previous 3 s);
- `ProcessEvent` hooks on live Medieval Dynasty save, load, and new-campaign `UFunction`s (`GM_MedievalDynasty_C`: `BPI_QuickSave`, `BPI_AutoSave`, `BPI_SaveGameToSelectedSlot`, `BPI_CreateNewSaveGame`, `BPI_SaveData`, `BPI_LoadGameFromSelectedSlot`, `BPI_QuickLoad`, `BPI_OnSaveLoad`, `SaveLoadTasksEnd`, `LoadNewGameMaps`; `BP_SystemsManager_C:SaveSystems`; `BP_VillageManager_C:LoadSaveFileIntoSystem_OnFinish`; `GameplayStatics`) with a 2-second debounce window;
- ~1 s fallback `*.sav` directory watcher on `%LOCALAPPDATA%\Medieval_Dynasty\Saved\SaveGames` (captures initial baseline on `Start()` without spurious events).

Lifecycle event types:
- `GameInitializedEvent(string GameVersion)`
- `GameTickEvent(float DeltaSeconds)` (~60 Hz native Game Thread tick)
- `SaveLoadedEvent(string SaveSlotName, string? SaveFilePath = null, bool IsQuickOrAutoSave = false)`
- `SaveSavingEvent(string SaveSlotName, string? SaveFilePath = null, bool IsQuickOrAutoSave = false)` (`ICancellableEvent` — set `IsCancelled = true` to cancel the hooked save call)
- `NewCampaignStartedEvent(string WorldKey)`
- `SeasonChangedEvent(Season PreviousSeason, Season NewSeason, int Year)`
- `DayChangedEvent(int NewDay, Season CurrentSeason, int Year)`
- `HourChangedEvent(int NewHour, int CurrentDay, Season CurrentSeason, int Year)`
- `PlayerSpawnedEvent(nint PlayerControllerPtr, nint PawnPtr)`

**`ISaveSessionService`** tracks the active save slot, last touched `.sav` file path, and whether the current session started as a new campaign:
```csharp
if (Context.Services.GetService(typeof(ISaveSessionService)) is ISaveSessionService saveSession &&
    Context.Services.GetService(typeof(IGameLifecycleService)) is IGameLifecycleService lifecycle)
{
    Logger.Info($"Slot: {saveSession.ActiveSaveSlotName ?? "none"} | File: {saveSession.LastTouchedSaveFilePath} | Time: {lifecycle.CurrentHour:00}:{lifecycle.CurrentMinute:00}");
}
```

### `IModPersistenceService`
Store per-mod, per-save-slot JSON data under `Longhouse/SaveData/`:
```csharp
persistence.Save(Context.Manifest.Id, "slot1", mySaveData);
var loaded = persistence.Load<MySaveData>(Context.Manifest.Id, "slot1");
```

### `ILocalizationService`
Load JSON localization tables and format localized strings:
```csharp
localization.RegisterString("en", "greeting", "Welcome, {0}!");
string text = localization.Get("greeting", playerName);
```

### `IHotkeyService` (Press & Hold / Push-to-Talk)
Register virtual-key press hotkeys or **press-and-hold** bindings (`RegisterHold`) with `KeyModifiers` (`None`, `Shift`, `Control`, `Alt`). `ReleaseAllHeld()` is automatically triggered on `WM_KILLFOCUS` so held keys never get stuck when Alt-Tabbing:
```csharp
_hotkey = hotkeys.Register("my-mod.toggle", 0x77 /* VK_F8 */, KeyModifiers.Control, () => { /* ... */ });

_ptt = hotkeys.RegisterHold(
    "my-mod.ptt",
    0x56 /* 'V' */,
    KeyModifiers.None,
    onPressed: () => Logger.Info("Push-to-talk started"),
    onReleased: () => Logger.Info("Push-to-talk stopped"));
```

### `ITextInputService` — Exclusive Text Input Capture
Capture Unicode keyboard input (`WM_CHAR`, Backspace, Enter, Escape, Ctrl+V UTF-8 paste, Up/Down arrows, and `WM_KILLFOCUS`) directly from `WndProc` without leaking keystrokes to the game:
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

    _captureSession = textInput.BeginCapture(options, mySessionHandler); // implements ITextInputSessionHandler
}
```

### `IGameThreadDispatcher` — Game Thread Marshaling
Safely marshal work from background threads (`Task`, `HttpClient`, timers) onto the UE4 Game Thread:
```csharp
if (Context.Services.GetService(typeof(IGameThreadDispatcher)) is IGameThreadDispatcher dispatcher)
{
    dispatcher.Enqueue(() => dialogue.InvokeWithFText("SetNPCText", replyText));
    // Or await async:
    // await dispatcher.InvokeAsync(() => UObject.TotalObjectCount);
}
```

### `IModSettingsService` — Vanilla UMG Mod Configuration Menu (MCM)
Register **Checkbox (`bool`)**, **Slider (`float`)**, **String (`string`, with optional `isPassword` masking)**, and **Dropdown (`IReadOnlyList<string>`)** settings that automatically appear in Medieval Dynasty's in-game **«Моды»** menu (`UI_OptionsVerticalMenu_C`):

```csharp
if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
{
    settings.RegisterBool(
        Context.Manifest.Id,
        "EnableSeasonGreeting",
        "Season change greeting",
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
        "Stamina multiplier",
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
        "LLM Provider",
        new[] { "Ollama", "OpenAI", "DeepSeek" },
        defaultIndex: 0,
        (idx, option) => Logger.Info($"Selected provider [{idx}]: {option}"));

    settings.RegisterString(
        Context.Manifest.Id,
        "ApiKey",
        "API Key",
        "",
        newValue => Logger.Info("API key updated."),
        isPassword: true);

    // Reset all settings for this mod to their registered defaults (also triggered by "По умолчанию" in UMG):
    // settings.ResetToDefaults(Context.Manifest.Id);
}
```

---

## 4. `Longhouse.UE5` — UE 4.27 / UE5 Reflection & Vanilla UMG

`Longhouse.UE5` wraps the native `GObjects` (`FUObjectArray`) and `FNamePool` globals:

```csharp
int count = UObject.TotalObjectCount;
UObject? obj = UObject.Find("/Game/Blueprints/UI/MainMenu/UI_MainMenu.Default__UI_MainMenu_C");
UClass? cls = UClass.Find("UI_MainMenu_C");
UFunction? fn = cls?.FindFunction("Construct");

// Read/write FProperty values, strings, TArray elements, & invoke UMG/Blueprint FText functions:
if (obj != null && obj.TryGetProperty<int>("Affection", out int affection))
{
    obj.TrySetProperty("Affection", affection + 1);
}
if (obj != null && obj.TryGetStringProperty("SpeakerName", out string speaker))
{
    Logger.Info($"Speaker: {speaker}");
}
UObject? child = obj?.GetObjectProperty("Main");
string? currentText = child?.GetWidgetText();
obj?.InvokeNoParams("MakeActive");
obj?.InvokeWithFText("SetNPCText", "Hello, traveler!");
child?.SetWidgetText("Updated label");

// TArray<UObject*> & raw struct array inspection, DataTable lookup, FName creation, & dynamic UMG widget creation:
IReadOnlyList<UObject> children = child?.GetObjectArray("Slots") ?? Array.Empty<UObject>();
FName rowName = FName.FindOrAdd("Item_Apple", allowCreate: true);
obj?.WriteStringProperty("SpeakerName", "Racimir");

// Fluent UFunctionCall (auto-sizes ParmsSize via GetFunctionInfo & resolves parameter offsets):
using (var call = UFunctionCall.Create(targetActor, "K2_GetActorLocation"))
{
    if (call.IsValid && call.TryInvoke() && call.TryGetResult(out FVector pos))
    {
        Logger.Info($"Actor at ({pos.X}, {pos.Y}, {pos.Z})");
    }
}
// Read raw struct bytes (e.g., 56-byte ST_ItemInventorys) from ProcessEvent parameters:
// call.TryGetRawBytes("OutItem", buffer, out int bytesCopied);
// call.TryReadRawBytesAt(offset, buffer);

// Live world queries (skips CDOs and pending-kill objects):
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
// Convert a raw 24-byte FText buffer from ProcessEvent params:
// string? decoded = UObject.FTextToString(ftextBytes);
```

- **`SdkDumper` & `Longhouse.SdkGen` CLI**: Inspects `umg_dump.txt` or live `UClass.ExportMetadataJson()` to generate strongly-typed C# wrapper classes (`Longhouse.SDK.MedievalDynasty`):
  ```powershell
  dotnet run --project managed/tools/Longhouse.SdkGen -- --input Longhouse/Logs/umg_dump.txt --output generated_sdk --filter UI_
  ```
- **Vanilla UMG Integration**: Longhouse anchors the **«Моды»** button (`UI_MenuButton_C`) above `UI_SocialPanel` (`SocialMediaButtonsBox` `UCanvasPanelSlot`) in `UI_MainMenu_C`, and opens `UI_OptionsVerticalMenu_C` (left `Main` `VerticalBox` = mods list, right `GameSettingsPanel` `ScrollBox` = `UI_HorizontalOptionButton_Checkbox_C` & `UI_HorizontalOptionButton_Slider_C`).
- **LLM / AI NPC Dialogue Guide**: See [Building an LLM / AI NPC Dialogue Mod](llm-npc-mod-guide.md) for a complete walkthrough using `IGameThreadDispatcher`, `UObject` helpers, and `UI_Dialogue_C`.

---

## 5. `Longhouse.Game` — Medieval Dynasty Domain Services

`Longhouse.Game` provides **14** null-safe, high-level domain services registered automatically by `Bootstrap` via `LonghouseGameServices.RegisterAll(...)`. All services resolve through `Context.Services.GetService(typeof(IService))` and degrade safely when the native runtime is offline (e.g. in unit tests).

| Service Interface | Key Capabilities |
|---|---|
| `IPlayerService` | `GetPlayerCharacter()` (resolves `BP_PlayerCharacter_C`, explicitly ignores `P_InitPawn_C`), `GetSnapshot()`, `AddSkillProgress(PlayerSkillType, float)` (via `SetSkillActualProgress(SkillToUpdate: byte, NewProgress: float)`), `AdjustStat(PlayerStatKind, float)` (on `BP_CharacterStatsComponent`, preserving normalized `0.0..1.0` scale), `PlayerDamaged` event |
| `IItemCatalogService` | Item catalog over the live `UDataTable` (`DT_Items` on 2.1.x, `DT_ListOfItems` on 2.7.x — auto-detected): lazy full row enumeration via `DataTableFunctionLibrary.GetDataTableRowNames` (619 rows on 2.7.0.5, 468 on 2.1.1.2), canonical-casing adoption (`Apple` → `APPLE`), legacy remap `Stone` → `Rock` when the live table confirms it, plus the live `UDataTable` pointer cache, negative miss cache and O(1) lookup (`InvalidateLiveCache()`): `GetAllItems()`, `FindByRowName()`, `FindByNameOrAlias()`, `RegisterAlias()`, `RegisterItem()`, `RefreshFromDataTable()` (returns the live row count; `RefreshFromDataTable("DT_Items")` falls back to `DT_ListOfItems` on 2.7.x) |
| `IInventoryService` | Operates on `BP_PlayerCharacter_C.InventoryComponent` via `UFunctionCall` (`AddItemToInventory_BPI`, `RemoveItemFromInventory_ForTransfer`; coins scale `1:10` via `CoinUnitsPerWholeCoin = 10`, `FName("Coin")` with fallback `"Coins"`; 1.5s TTL cache + `InvalidateCache()`): `GetPlayerCoins()`, `TryAddPlayerCoins()`, `TryRemovePlayerCoins()`, `GetPlayerItems()` (reads `Inventory_New` `TMap<FName, ST_InventoryItemsArray>` & `GetInventoryItems_BPI` with `ST_ItemInventorys` structs), `TryGiveItemToPlayer` / `TryTakeItemFromPlayer` verify the stack count actually changed (2.7.x add/remove silently no-op for rows missing from `DT_ListOfItems`), `GetPlayerItemCount()`, `GetPlayerCurrentWeightKg()`, `GetPlayerMaxWeightKg()`, `GetPlayerWeightSummary()` (`PlayerWeightSummary`), `GetPlayerCarryWeightAndCoins()` (`PlayerWeightAndCoins` — lightweight scalar read without slot scanning), `GetPlayerEquippedItems()` (`FindArmor(0..9)` + 56B `ST_ItemInventorys` without a full backpack scan), `TryTransferItemBetweenPlayerAndNpc()`, `TryDepositToPlayerVillageStorage()` |
| `INpcInventoryService` | Live NPC inventories and coin balances (`1:10` coin scaling, `Inventory_New` `TMap` + `GetInventoryItems_BPI` / `ST_ItemInventorys`, 30s/3s TTL cache with `InvalidateNpcCache()` & auto-invalidation on mutations/save load): `HasInventoryComponent()`, `GetNpcCoins()`, `GetNpcItems()`, `TryAddNpcItem()`, `TryRemoveNpcItem()` |
| `ITradeService` | `OpenTradeWindow(merchantActorPtr)`, disposable `SetTemporaryPriceModifier(buyMult, sellMult, merchantActorPtr)` (live hooks on `InventoryComponent_C:CalculateItemTradePricePerUnit`, `UI_Trading_C:FinalizeTrade` / `UI_TradeItem`, `UI_Trading_Trader_C:Init` / `UpdateMagazineTab` / `UpdateMoneyAndWeight`), `GetEffectivePriceModifier()`, `TransactionCompleted` event |
| `INpcService` | Deterministic `ComputePersistentNpcId(DisplayName + Gender + BirthYear)`, `GetFromDialogue()` (`PC_Player_C` → `BP_RelationsComponent.InDialogueCharacter` + 6 m `SpeakerName` fallback & `IDialogueUiService.IsMerchantDialogue`), `GetFromActor()` (`float` `Age` via `MathF.Floor`, `PartnerName` / `ChildrenNames`, `SettlementReference`, `IsMerchant`, `IsMerchantProfessionName()`), `GetActorLocation(nint)` (no `GObjects` scans), `FindByPersistentId()`, `FindNearbyNpcs()` (filters uninitialized `BP_NPC_C_*` actors), `SetAffection()` and `SetMood()` (auto-refreshing `UI_Dialogue_C`), `RefreshDialogueStats()`, `SetNpcSkillProgress()`, `RecruitToPlayerVillage()`, `GiftGivenToNpc` event |
| `INpcNavigationService` | `PauseRoutineAi()` (`BrainComponent.StopLogic` + `ClearFocus` + `StopMovement`), `ResumeRoutineAi()` (`BrainComponent.RestartLogic`), `FollowActor()`, `MoveToLocation()`, `StopMovement()`, `LookAt()`, `ResolveLandmarkOrBuilding()` (player buildings `BP_MasterBuilding_C` on 2.7.x / `BP_MasterBuild_C` on 2.1.x, Valley/Oxbow EN/RU settlements, live landmarks, live NPCs) |
| `INpcCombatSupportService` | `FindHostilesInRadius()`, `TryCommandNativeAttack()`, `ApplyCompanionStrike()` (invokes `UGameplayStatics::ApplyDamage` via `UFunctionCall`), `HostileKilledNearby` event |
| `INpcAnimationService` | `IsUsingFurnitureOrWorkstation()`, `PlayEmote(npcActorPtr, NpcEmoteKind)`, `PlayAnimMontageByName()` (session-cached `UAnimMontage` `GObjects` lookup, `IsExcludedNpcMontage` filter, `Mesh.GetAnimInstance().Montage_Play` with strict `duration > 0.0f` check), `StopActiveEmote()` (`Montage_Stop`) |
| `IVillageService` | `GetPlayerVillageOverview()` (2.7.x fallbacks: `Population`/`NumberOfBuildings`, `CurrentTax`+`DebtTax`, `VillageNameData` struct name, building workers/max from `WorkSlots[].IsOccupied`, condition fraction → percent), `AddDynastyReputation()` (`DynastyReputation` is strictly `int32` / `int`, offset `784`, never `float`), `AssignVillagerToWorkplace()`, `AssignVillagerToHouse()`, `SetBuildingProductionFocus()` |
| `IDialogueUiService` | `RegisterCustomTopOption()` (returns `IDisposable`), `GetRegisteredCustomOptions()`, `InjectTopDialogueButton()` (`CanvasPanel_0` without shifting `PlayerResponseVerticalBox` indices `0..N-1`), `ShowCustomDialogueOptions()` (`CustomDialogueMenuItem`, `ESlateVisibility.HitTestInvisible` for non-interactive items), `RestoreVanillaDialogueOptions()`, `GetVanillaReplyTexts()`, `SuppressVanillaConfirm()` (`IsConfirmBlocked`), `IsMerchantDialogue()`, `SetNpcReplyText()`, `GetCurrentVanillaReplies()`, `TriggerVanillaReply()`, `ShowHudToast()`, auto-cleanup & `IsConfirmBlocked` reset on `UI_Dialogue_C.Destruct` |
| `IWorldSpeechBubbleService` | `ShowBubbleAboveNpc(npcActorPtr, text, durationSeconds)` — 2.7.x renders via the live HUD (`UI_HUD_C.AddNPCsConversation`), 2.1.x via `UI_ChatterText_C.txt_Chatter` (never unsafe `ShowChatterText` / `PlayChatter` calls on NPC actors) |
| `IWorldEnvironmentService` | `GetDateTime()` (reads `BP_TimeManager_C.Time` as `StGameTime` with 0-based `Day` / `NormalizedDay`), `GetWeather()` (`WeatherSnapshot`), `GetCurrentMapRegion()` (`"Valley"` \| `"Oxbow"`), `ResolveNearestSettlement(worldLocation, maxRadiusMeters = 350f)` (20s TTL cache + `InvalidateSettlementCache()`, strict Valley/Oxbow isolation & live marker priority), `GetCurrentPlayerSettlement()` |
| `ICrimeService` | `CrimeCommitted` event, `ReportCrime(CrimeEvent)` |

### Verified UE 4.27 Live Details (Medieval Dynasty)

When using `Longhouse.Game` or calling UE 4.27 reflection APIs directly, note these live-verified game behaviors (see [v0.2.0 Compatibility Notes (RU)](../releases/v0.2.0-medieval-dynasty-2705-compatibility.md) and [v0.1.0 Live-Game Fixes & New APIs (RU)](../releases/v0.1.0-live-game-fixes-and-api.md)):

1. **`VillageService` (`DynastyReputation`):** strictly **`int32`** (`int`, offset `784`), never `float`.
2. **`InventoryService` & `INpcInventoryService` (`InventoryComponent`):** invokes inventory functions via `UFunctionCall`:
   - `AddItemToInventory_BPI` with `PassCondition=1`, `UpdateInventory=1`, `CountAsPickUp=1`;
   - `RemoveItemFromInventory_ForTransfer` with `ItemName`, `UpdateInventory=1`;
   - coins are stored in tenths (**`1:10`**, `CoinUnitsPerWholeCoin = 10`) under `FName("Coin")` (fallback `"Coins"`): `TryAddPlayerCoins(25)` grants 25 whole coins (`250` internal units), symmetric with `GetPlayerCoins()` / `TryRemovePlayerCoins()` / `GetNpcCoins()`;
   - `GetPlayerCarryWeightAndCoins()` reads weight, overload thresholds, and coins via scalar property lookups without scanning inventory slots;
   - `GetPlayerEquippedItems()` iterates `FindArmor(slot = 0..9)` reading 56-byte `ST_ItemInventorys` structs via `UFunctionCall.TryGetRawBytes`, alongside `IsEquipped`, `GetCurrentlyEquippedItem`, `ArmorCharacter`, and `QuickSlots` (without a full backpack scan);
   - `GetPlayerItems()` and `GetNpcItems()` read `Inventory_New` (`TMap<FName, ST_InventoryItemsArray>`) and `GetInventoryItems_BPI` with `ST_ItemInventorys` structs; `InventoryService` caches player snapshots with a `1.5s` TTL (`InvalidateCache()`), while `NpcInventoryService` uses a `30s` component cache and `3s` items cache (`InvalidateNpcCache()`, auto-invalidated on mutations and `SaveLoadedEvent` / `NewCampaignStartedEvent`).
3. **`PlayerService` (`BP_CharacterStatsComponent`):** reads and writes vitals/status properties on child component `BP_CharacterStatsComponent` (`health`, `water`, `Food`, `Stamina`, `Dirtiness`, `Poison`, `Cold`, `Overheating`, `IsInjured`, `IsSick`) while preserving the normalized **`0.0..1.0`** scale, and updates skills via `SetSkillActualProgress(SkillToUpdate: byte, NewProgress: float)`.
4. **`NpcService` (`BP_CharacterStatsComponent_C` / `BP_CharacterRelationsComponent_C` / `UI_Dialogue_C`):**
   - `GetFromDialogue()` resolves the speaker via `PC_Player_C` → `PlayerCharacterReference` → `BP_RelationsComponent.InDialogueCharacter` (with 6 m `SpeakerName` fallback) and uses `IDialogueUiService.IsMerchantDialogue()` for merchant auto-detection;
   - reads `Name`/`Sex`/`Age` (`float`, `MathF.Floor` via `DecodeRawAge`)/`CurrentMood`/`TargetMood` from `BP_CharacterStatsComponent_C`, and `Affection` (`IncreaseAffection` / `Decrease Affection`) plus family fields `PartnerName` (`Partner`) / `ChildrenNames` (`Children`) from `BP_CharacterRelationsComponent_C`; checks `SettlementReference` first for village resolution and `IsMerchant` / `IsMerchantProfessionName()` for merchant detection;
   - `GetActorLocation(nint)` reads the NPC's coordinates directly without `GObjects` scans;
   - `SetAffection()` and `SetMood()` automatically invoke `RefreshDialogueStats()` to update `UI_Dialogue_C.txt_Affection` and `txt_Mood` live.
5. **`DialogueUiService` & `WorldSpeechBubbleService` (`UI_Dialogue_C` / `UI_Reply_C` / `UI_ChatterText_C`):** resolves the reply container as `PlayerResponseVerticalBox` → `PlayerResponseBox` → `RepliesBox`. `InjectTopDialogueButton` places custom top buttons in `CanvasPanel_0` without shifting vanilla reply indices `0..N-1`; `ShowCustomDialogueOptions` and `RestoreVanillaDialogueOptions` manage custom submenus (`ESlateVisibility.HitTestInvisible` for non-interactive items); `SuppressVanillaConfirm` toggles `UI_Dialogue_C.IsConfirmBlocked`; `UI_Dialogue_C.Destruct` auto-cleans state. `WorldSpeechBubbleService.ShowBubbleAboveNpc` writes directly to `UI_ChatterText_C.txt_Chatter` without unsafe actor `InvokeWithFText` calls.
6. **`WorldEnvironmentService` (`BP_TimeManager_C.Time`):** `Time` / `ST_Time` is a 24-byte `StGameTime` struct `[Hour, Minute, Second, Season, Day, Year]` (allowing 0-based `Day is >= 0 and <= 31` with `NormalizedDay` mapping `0 -> 1`); `GetCurrentMapRegion()` returns `"Valley"` or `"Oxbow"`; `ResolveNearestSettlement()` uses a 20s TTL cache (`InvalidateSettlementCache()`, auto-invalidated on `SaveLoadedEvent`/`NewCampaignStartedEvent`), strict **Valley** / **Oxbow** coordinate isolation, and priority for player buildings (`BP_MasterBuilding_C` on 2.7.x / `BP_MasterBuild_C` on 2.1.x + `BP_VillageManager_C`) and live settlement markers (`BP_Marker_Village_C` first on 2.7.x, then `BP_Village_C` / `BP_Settlement_C` / `BP_VillageMarker_C`).
7. **`TradeService` & `NpcAnimationService`:**
   - `TradeService` hooks `InventoryComponent_C:CalculateItemTradePricePerUnit`, `UI_Trading_C:FinalizeTrade` / `UI_TradeItem`, and `UI_Trading_Trader_C:Init` / `UpdateMagazineTab` / `UpdateMoneyAndWeight` for live `SetTemporaryPriceModifier` scaling and `TransactionCompleted` events;
   - `NpcAnimationService` filters out animal/player montages (`IsExcludedNpcMontage`) and requires `duration > 0.0f` from `Montage_Play` / `PlayAnimMontage`.
8. **Medieval Dynasty 2.7.0.5 compatibility (v0.2.0, single build for 2.1.1.2 + 2.7.0.5):**
   - **Native bootstrap:** the 2.7.0.5 `GNames` AOB uses `0F 28` (`movaps`) instead of `0F 10` (`movups`) after the static-local initializer; both patterns are tried (old first). Resolved addresses are logged (`GObjects = …, GNames = …, ProcessEvent = …`). `UObject.Find` also accepts the path-only form without the class prefix (the engine's full name is `"<Class> /Game/…"`).
   - **Overlay resize:** UE 4.27 + XeSS Frame Generation resizes via `IDXGISwapChain3::ResizeBuffers1` (vtable slot 39), bypassing the classic `ResizeBuffers` detour; Longhouse hooks slot 39 as well and releases its render-target views before the resize.
   - **FText safety:** `api_ftext_to_string` (`Conv_TextToString`) is wrapped in an SEH guard — converting a malformed `FText` returns `LH_ERR_INTERNAL` instead of crashing the game.
   - **Items:** `DT_Items` was renamed to `DT_ListOfItems` (619 rows on 2.7.0.5; 468 rows on 2.1.1.2); row `Stone` became `Rock`, and `Apple` became uppercase `APPLE`. `ItemCatalogService` enumerates all rows through `DataTableFunctionLibrary.GetDataTableRowNames`, adopts the table's canonical casing, and maps `Stone`/`stones` → `Rock` only when the live table confirms the rename. `UObject.TryFindDataTableRow(string)` retries with a case-insensitive `FName` (`allowCreate: true`).
   - **Inventory signatures (2.7.x):** `FindAllItemsOfID_InInventory` uses `ItemName` + lowercase `found`; `AddItemToInventory_BPI` gained a leading `Server` flag; `RemoveItemFromInventory_ForTransfer` is `void` and has no `ItemId` parameter. Unknown `UFunctionCall` parameters are silently ignored, so one call site works on both versions. Because the 2.7.x add/remove functions silently no-op for rows missing from `DT_ListOfItems` (e.g. legacy `Stone` stacks from 2.1.x saves), `InventoryService` verifies the stack count actually changed before returning success, and counts legacy stacks via the direct `Inventory_New` map scan.
   - **Buildings & village:** the base class is `BP_MasterBuilding_C` (2.7.x) instead of `BP_MasterBuild_C` (2.1.x) — both are resolved. Legacy `AssignedWorkersCount`/`MaxWorkers`/`ProductionFocus` are gone on 2.7.x: workers are counted from `WorkSlots` (`ST_SlotSettings.IsOccupied` at element offset 16, element size 224), max workers = `WorkSlots` length, and condition is the lowercase `condition` fraction (`1.0` → 100%; the 2.1.x `Condition` property is normalized the same way). Village tax is `CurrentTax` + `DebtTax`; population is `Population`; the village name comes from the `VillageNameData` struct (`ST_VillageNameSettings.Name`, an `FString` at offset 0, read via `ReadProcessMemory`).
   - **HUD:** the live HUD widget is `UI_HUD_C` (2.7.x; `HUD_Player_C` on 2.1.x) and must be resolved as a live instance, not via `UObject.Find` (which returns the class/CDO). Toasts use `CreateMiddleNotification(NotificationHeadline, NotificationText, …)` on 2.7.x; speech bubbles use `UI_HUD_C.AddNPCsConversation(NPCReference, Text, IsQuest)`.

```csharp
using Longhouse.Game;

if (Context.Services.GetService(typeof(IPlayerService)) is IPlayerService player &&
    Context.Services.GetService(typeof(IInventoryService)) is IInventoryService inventory &&
    Context.Services.GetService(typeof(IWorldEnvironmentService)) is IWorldEnvironmentService env)
{
    var state = player.GetSnapshot();
    var dt = env.GetDateTime();
    Logger.Info($"Day {dt.Day} ({dt.TimeOfDayLabel}) | Coins: {inventory.GetPlayerCoins()} | Health: {state?.Health:F0}");
}
```

<!-- TODO - Coop: Co-Op multiplayer networking is planned for a future release. -->
