# Building an LLM / AI NPC Dialogue Mod for Medieval Dynasty

This guide shows how to build a complete **LLM-powered dynamic NPC dialogue mod** for **Medieval Dynasty** (UE 4.27) using **Longhouse** (`Longhouse.Core`, `Longhouse.Patching`, `Longhouse.Butter`, `Longhouse.UE5`, and the 14 `Longhouse.Game` domain services).

---

## 1. Vanilla Medieval Dynasty Dialogue Classes & `UFunction`s

The following UE 4.27 Blueprint classes and functions handle NPC conversations and ambient chatter:

| Class / Blueprint Path | Role | Key `UFunction`s |
|---|---|---|
| `UI_Dialogue_C`<br>`/Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C` | Main NPC dialogue screen | `InitDialogue`, `PlayerRepliesForNPC`, `NPCNodePlayerReplies`, `SetNPCText`, `SetText`, `MouseSelectReply`, `HighlightSelectedReply`, `UpdateNPCParameters`, `UpdateMood`, `SetAffectionText`, `PlaySoundAndAnimation`, `PlayDialogueSound` |
| `UI_Reply_C`<br>`/Game/Blueprints/UI/Dialogue/UI_Reply.UI_Reply_C` | Player reply button prefab | `SetText` / reply selection events |
| `UI_ChatterText`<br>`/Game/Blueprints/UI/HUD/UI_ChatterText` | Ambient world NPC chatter widget | Text update / fade lifecycle |

---

## 2. Architecture Overview

```text
[Player clicks AI reply in UI_Dialogue_C]
        │  (UE4 Game Thread)
        ▼
[UFunctionHook Prefix: MouseSelectReply] ──► ctx.SkipOriginal = true
        │  Show "Thinking..." via SetNPCText / SetWidgetText
        ▼
[Background Task (Task.Run + HttpClient)]
        │  Load NPC memory (IModPersistenceService)
        │  POST /v1/chat/completions (Ollama / OpenAI-compatible)
        │  Save updated memory
        ▼
[IGameThreadDispatcher.Enqueue(...)]
        │  (Drained safely on UE4 Game Thread inside ProcessEvent)
        ▼
[dialogue.InvokeWithFText("SetNPCText", llmReply)]
```

> **CRITICAL RULE:** Never call `UObject.ProcessEvent`, `InvokeWithFText`, `SetWidgetText`, or `TryGetProperty` from a background `Task` / `HttpClient` continuation! Always marshal UI and UE4 calls back to the Game Thread via `IGameThreadDispatcher.Enqueue(...)`.

---

## 3. Complete C# Implementation Example

### Step 1: Configuration (`config.json` + `IModSettingsService`)
Store API endpoint, model name, and API key in `IConfigService`, and expose runtime toggles/sliders in the in-game **«Моды»** menu via `IModSettingsService`:

```csharp
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Patching;
using Longhouse.UE5;

namespace LlmNpcDialogue;

public sealed class LlmModConfig
{
    public bool EnableAiDialogue { get; set; } = true;
    public string ApiBaseUrl { get; set; } = "http://localhost:11434/v1/chat/completions";
    public string Model { get; set; } = "llama3.1:8b";
    public string ApiKey { get; set; } = "";
    public float Temperature { get; set; } = 0.7f;
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed record ChatTurn(string Role, string Content);
```

### Step 2: Mod Entry, Hooks, Persistence & Game-Thread Dispatch

```csharp
public sealed class LlmNpcModEntry : ModBase
{
    private static readonly HttpClient Http = new();

    private LlmModConfig _config = new();
    private IGameThreadDispatcher? _dispatcher;
    private IModPersistenceService? _persistence;

    private IDisposable? _initHook;
    private IDisposable? _repliesHook;
    private IDisposable? _selectReplyHook;

    private nint _activeDialoguePtr;
    private string _activeNpcId = "npc_unknown";
    private int _activeNpcAffection;
    private int _isGenerating; // Re-entrancy guard (0 = idle, 1 = busy)

    public override void OnLoad(IModContext context)
    {
        base.OnLoad(context);
        _config = Config.Load<LlmModConfig>();
        Logger.Info("LlmNpcDialogue loaded.");
    }

    public override void OnInitialize()
    {
        _dispatcher = Context.Services.GetService(typeof(IGameThreadDispatcher)) as IGameThreadDispatcher;
        _persistence = Context.Services.GetService(typeof(IModPersistenceService)) as IModPersistenceService;

        // 1. Register MCM Settings in the vanilla "Моды" menu (Dropdown + String + Bool + Float)
        if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
        {
            settings.RegisterBool(
                Context.Manifest.Id,
                "EnableAiDialogue",
                "Enable AI NPC Dialogue",
                _config.EnableAiDialogue,
                v => { _config.EnableAiDialogue = v; Config.Save(_config); });

            settings.RegisterDropdown(
                Context.Manifest.Id,
                "Provider",
                "LLM Provider",
                new[] { "Ollama", "OpenAI", "DeepSeek" },
                defaultIndex: 0,
                (_, option) =>
                {
                    _config.ApiBaseUrl = option switch
                    {
                        "OpenAI" => "https://api.openai.com/v1/chat/completions",
                        "DeepSeek" => "https://api.deepseek.com/v1/chat/completions",
                        _ => "http://localhost:11434/v1/chat/completions"
                    };
                    Config.Save(_config);
                });

            settings.RegisterString(
                Context.Manifest.Id,
                "ApiBaseUrl",
                "API Base URL",
                _config.ApiBaseUrl,
                v => { _config.ApiBaseUrl = v; Config.Save(_config); });

            settings.RegisterString(
                Context.Manifest.Id,
                "Model",
                "Model Name",
                _config.Model,
                v => { _config.Model = v; Config.Save(_config); });

            settings.RegisterString(
                Context.Manifest.Id,
                "ApiKey",
                "API Key",
                _config.ApiKey,
                v => { _config.ApiKey = v; Config.Save(_config); },
                isPassword: true);

            settings.RegisterFloat(
                Context.Manifest.Id,
                "Temperature",
                "LLM Temperature",
                _config.Temperature,
                0.0f, 1.5f, 0.1f,
                v => { _config.Temperature = v; Config.Save(_config); });
        }

        // 2. Hook UI_Dialogue_C functions (Longhouse normalizes ':' and '.' separators automatically)
        if (Context.Services.GetService(typeof(UFunctionHookRegistry)) is UFunctionHookRegistry hooks)
        {
            _initHook = hooks.Register(
                Context.Manifest.Id,
                "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C.InitDialogue",
                UFunctionHookPhase.Postfix,
                OnInitDialogue);

            _repliesHook = hooks.Register(
                Context.Manifest.Id,
                "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C.PlayerRepliesForNPC",
                UFunctionHookPhase.Postfix,
                OnPlayerRepliesForNpc);

            _selectReplyHook = hooks.Register(
                Context.Manifest.Id,
                "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C.MouseSelectReply",
                UFunctionHookPhase.Prefix,
                OnMouseSelectReply);
        }
    }

    private void OnInitDialogue(UFunctionHookContext ctx)
    {
        _activeDialoguePtr = ctx.UObject;
        var dialogue = new UObject(ctx.UObject);

        // Read NPC name / SpeakerName / NPCText via string & widget helpers
        var npcObj = dialogue.GetObjectProperty("NPCReference");
        _activeNpcId = dialogue.TryGetStringProperty("SpeakerName", out string speaker) && !string.IsNullOrEmpty(speaker)
            ? speaker
            : (npcObj != null ? npcObj.GetName() : "villager");

        string? currentNpcLine = dialogue.GetObjectProperty("NPCText")?.GetWidgetText();
        if (!string.IsNullOrEmpty(currentNpcLine))
        {
            Logger.Debug($"Initial NPC line: {currentNpcLine}");
        }

        if (dialogue.TryGetProperty<int>("Affection", out int affection))
        {
            _activeNpcAffection = affection;
        }
    }

    private void OnPlayerRepliesForNpc(UFunctionHookContext ctx)
    {
        if (!_config.EnableAiDialogue) return;

        // Dynamically create and inject a vanilla UI_Reply_C button from C#
        var dialogue = new UObject(ctx.UObject);
        var repliesBox = dialogue.GetObjectProperty("RepliesBox");
        var replyClass = UClass.Find("UI_Reply_C");
        if (repliesBox != null && replyClass != null)
        {
            var customReply = UObject.CreateWidget(dialogue, replyClass);
            if (customReply != null)
            {
                repliesBox.AddChild(customReply);
                customReply.InvokeWithFText("SetText", "[AI] Ask about the village");
            }
        }
    }

    private void OnMouseSelectReply(UFunctionHookContext ctx)
    {
        if (!_config.EnableAiDialogue || _dispatcher == null) return;

        // Avoid re-entrancy while an LLM request is already in flight
        if (Interlocked.CompareExchange(ref _isGenerating, 1, 0) != 0)
        {
            ctx.SkipOriginal = true;
            return;
        }

        // Intercept the selected reply and handle it with the LLM
        ctx.SkipOriginal = true;
        nint dialoguePtr = ctx.UObject;
        string npcId = _activeNpcId;
        int affection = _activeNpcAffection;

        // Read custom player input from a UEditableTextBox if present, or use a fallback prompt
        var dialogue = new UObject(dialoguePtr);
        string playerPrompt = dialogue.GetObjectProperty("CustomInputBox")?.GetWidgetText()
            ?? "Greetings, how fares the village?";

        dialogue.InvokeWithFText("SetNPCText", "...");

        _ = GenerateAndApplyReplyAsync(dialoguePtr, npcId, affection, playerPrompt);
    }

    private async Task GenerateAndApplyReplyAsync(
        nint dialoguePtr,
        string npcId,
        int affection,
        string playerPrompt)
    {
        string replyText = "The wind is cold today, traveler.";
        try
        {
            var history = _persistence?.Load<List<ChatTurn>>(Context.Manifest.Id, npcId) ?? new List<ChatTurn>();
            if (history.Count == 0)
            {
                history.Add(new ChatTurn("system",
                    $"You are a medieval villager ({npcId}) in Medieval Dynasty. " +
                    $"Your affection toward the player is {affection}. Reply concisely in 1-2 sentences."));
            }
            history.Add(new ChatTurn("user", playerPrompt));

            replyText = await CallLlmApiAsync(history);
            history.Add(new ChatTurn("assistant", replyText));

            // Keep last 12 turns to bound context size
            if (history.Count > 13)
            {
                history.RemoveRange(1, history.Count - 13);
            }
            _persistence?.Save(Context.Manifest.Id, npcId, history);
        }
        catch (Exception ex)
        {
            Logger.Warn($"LLM request failed: {ex.Message}");
        }
        finally
        {
            // ALWAYS marshal back to the UE4 Game Thread!
            _dispatcher?.Enqueue(() =>
            {
                try
                {
                    if (dialoguePtr == _activeDialoguePtr && dialoguePtr != 0)
                    {
                        var dialogue = new UObject(dialoguePtr);
                        dialogue.InvokeWithFText("SetNPCText", replyText);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _isGenerating, 0);
                }
            });
        }
    }

    private async Task<string> CallLlmApiAsync(List<ChatTurn> messages)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_config.TimeoutSeconds));
        using var req = new HttpRequestMessage(HttpMethod.Post, _config.ApiBaseUrl);

        if (!string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
        }

        var payload = new
        {
            model = _config.Model,
            temperature = _config.Temperature,
            messages = messages.Select(m => new { role = m.Role, content = m.Content })
        };
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, cts.Token);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "...";
    }

    public override void OnUnload()
    {
        _initHook?.Dispose();
        _repliesHook?.Dispose();
        _selectReplyHook?.Dispose();
    }
}
```

---

## 4. Engineering Best Practices

1. **Game Thread Safety:** `IGameThreadDispatcher.Enqueue(...)` drains queued callbacks inside `HookManager::dispatch_process_event` on the UE4 Game Thread. Never touch `UObject` pointers from thread-pool threads.
2. **Stale Widget Guard:** Always verify `dialoguePtr == _activeDialoguePtr` (and clear `_activeDialoguePtr` on dialogue close) before calling `InvokeWithFText("SetNPCText", ...)` in case the player closed the dialogue while the LLM was responding.
3. **Timeouts & Fallback:** Use `CancellationTokenSource` (`10–15s`) and provide a lore-friendly fallback string so the UI never hangs if Ollama/OpenAI is offline.
4. **Re-entrancy:** Guard `MouseSelectReply` with `Interlocked.CompareExchange` so rapid clicks don't stack concurrent requests.
5. **TTS & Facial Animation Extension Points:** After `SetNPCText`, you can hook or trigger `UpdateMood`, `SetAffectionText`, `PlaySoundAndAnimation`, or `PlayDialogueSound` on `UI_Dialogue_C` to synchronize voice synthesis or NPC reactions.

---

## 5. Using the `Longhouse.Game` Domain SDK in LLM Mods

Instead of manually wiring raw UE 4.27 property lookups, mods can rely on the null-safe **`Longhouse.Game`** SDK (**14** services) and **`ISaveSessionService`** (`Longhouse.Butter`):

- **Speaker Resolution, Merchant Auto-Detect & Persistent IDs (`INpcService`):** `GetFromDialogue(dialoguePtr)` resolves the speaker via `PC_Player_C` → `BP_RelationsComponent.InDialogueCharacter` (with a 6 m `SpeakerName` fallback), reads `Name`/`Sex`/`Age`/`CurrentMood`/`TargetMood` from `BP_CharacterStatsComponent_C` and `Affection` from `BP_CharacterRelationsComponent_C`, checks `SettlementReference` for village resolution, detects merchants via `NpcSnapshot.IsMerchant`, `NpcService.IsMerchantProfessionName()`, and `IDialogueUiService.IsMerchantDialogue()`, and provides a save-stable `PersistentNpcId`. `SetAffection()` and `SetMood()` automatically call `RefreshDialogueStats()` so `UI_Dialogue_C.txt_Affection` and `txt_Mood` update live.
- **Native Dialogue Buttons, Submenus & Speech Bubbles (`IDialogueUiService`, `IWorldSpeechBubbleService`):** `RegisterCustomTopOption(...)` and `InjectTopDialogueButton(...)` place top buttons in `CanvasPanel_0` without shifting vanilla `PlayerResponseVerticalBox` indices `0..N-1`; `ShowCustomDialogueOptions(...)` (`CustomDialogueMenuItem`, `ESlateVisibility.HitTestInvisible` for non-interactive items) and `RestoreVanillaDialogueOptions(...)` manage custom submenus; `GetVanillaReplyTexts()` reads ordered vanilla replies; `SuppressVanillaConfirm()` toggles `UI_Dialogue_C.IsConfirmBlocked` (auto-cleaned and reset on `UI_Dialogue_C.Destruct`); `SetNpcReplyText()` updates the NPC response line; and `WorldSpeechBubbleService.ShowBubbleAboveNpc()` safely renders ambient chatter via `UI_ChatterText_C.txt_Chatter`.
- **World, Region, Settlement & Save Context (`IWorldEnvironmentService`, `IGameLifecycleService`, `ISaveSessionService`):** `GetCurrentMapRegion()` returns `"Valley"` or `"Oxbow"`, `GetDateTime()` (reads 24-byte `BP_TimeManager_C.Time` `StGameTime`) + `IGameLifecycleService.CurrentMinute`, `GetCurrentPlayerSettlement()` / `ResolveNearestSettlement()` (player village, live markers, and strictly isolated Valley/Oxbow tables), plus `ISaveSessionService` (`ActiveSaveSlotName`, `LastTouchedSaveFilePath`, `IsNewCampaignSession`) and `SaveLoadedEvent` / `SaveSavingEvent` (`SaveFilePath`, `IsQuickOrAutoSave`) / `NewCampaignStartedEvent` to scope NPC memory cleanly per campaign/save.
- **Emotes, Navigation & Fast Cached Inventory (`INpcAnimationService`, `INpcNavigationService`, `IInventoryService`, `INpcInventoryService`, `IItemCatalogService`):** `PlayEmote()` / `PlayAnimMontageByName()` (session-cached `UAnimMontage` lookup + `Mesh.GetAnimInstance().Montage_Play` / `Montage_Stop`), `ResolveLandmarkOrBuilding()` (player buildings `BP_MasterBuilding_C` on 2.7.x / `BP_MasterBuild_C` on 2.1.x, Valley/Oxbow EN/RU settlements, landmarks, and live NPCs), lightweight `GetPlayerCarryWeightAndCoins()`, fast `GetPlayerEquippedItems()` without a full backpack scan, `TryTransferItemBetweenPlayerAndNpc()` (source/target counts verified), 1.5s TTL cache in `InventoryService`, 30s/3s TTL cache in `INpcInventoryService` (`HasInventoryComponent`, `GetNpcCoins`, `GetNpcItems`, `TryAddNpcItem`, `TryRemoveNpcItem` with 1:10 `Coin` scaling), and O(1) lookup with the live item table (`DT_Items` on 2.1.x, `DT_ListOfItems` on 2.7.x — full row enumeration, canonical casing `APPLE`, `Stone` → `Rock` remap) plus negative miss caching in `ItemCatalogService` (`InvalidateLiveCache()`).

See the [Modding API Reference](modding-api.md), [v0.2.0 Medieval Dynasty 2.7.0.5 Compatibility Notes (RU)](../releases/v0.2.0-medieval-dynasty-2705-compatibility.md) and [v0.1.0 Live-Game Fixes & New APIs (RU)](../releases/v0.1.0-live-game-fixes-and-api.md) for full details.
