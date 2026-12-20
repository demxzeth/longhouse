# Создание мода с LLM / AI-диалогами для NPC в Medieval Dynasty

Это практическое руководство показывает, как создать полноценный мод с **динамическими диалогами NPC на базе LLM** для **Medieval Dynasty** (UE 4.27) с помощью **Longhouse** (`Longhouse.Core`, `Longhouse.Patching`, `Longhouse.Butter`, `Longhouse.UE5` и 14 доменных сервисов `Longhouse.Game`).

---

## 1. Ванильные классы и `UFunction` диалогов Medieval Dynasty

За диалоги и фоновые реплики NPC в игре отвечают следующие Blueprint-классы UE 4.27:

| Класс / Blueprint-путь | Назначение | Ключевые `UFunction` |
|---|---|---|
| `UI_Dialogue_C`<br>`/Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C` | Основной экран диалога с NPC | `InitDialogue`, `PlayerRepliesForNPC`, `NPCNodePlayerReplies`, `SetNPCText`, `SetText`, `MouseSelectReply`, `HighlightSelectedReply`, `UpdateNPCParameters`, `UpdateMood`, `SetAffectionText`, `PlaySoundAndAnimation`, `PlayDialogueSound` |
| `UI_Reply_C`<br>`/Game/Blueprints/UI/Dialogue/UI_Reply.UI_Reply_C` | Префаб кнопки ответа игрока | `SetText` и обработчики выбора ответа |
| `UI_ChatterText`<br>`/Game/Blueprints/UI/HUD/UI_ChatterText` | Фоновые реплики NPC в мире | Обновление текста и жизненный цикл виджета |

---

## 2. Архитектура взаимодействия

```text
[Игрок нажимает AI-вариант ответа в UI_Dialogue_C]
        │  (UE4 Game Thread)
        ▼
[UFunctionHook Prefix: MouseSelectReply] ──► ctx.SkipOriginal = true
        │  Показываем "..." через SetNPCText / SetWidgetText
        ▼
[Фоновая задача (Task.Run + HttpClient)]
        │  Загружаем память NPC (IModPersistenceService)
        │  POST /v1/chat/completions (Ollama / OpenAI-совместимый API)
        │  Сохраняем историю диалога
        ▼
[IGameThreadDispatcher.Enqueue(...)]
        │  (Безопасно выполняется в UE4 Game Thread внутри ProcessEvent)
        ▼
[dialogue.InvokeWithFText("SetNPCText", llmReply)]
```

> **КРИТИЧЕСКОЕ ПРАВИЛО:** Никогда не вызывайте `UObject.ProcessEvent`, `InvokeWithFText`, `SetWidgetText` или `TryGetProperty` из фонового потока (`Task` / `HttpClient`)! Всегда возвращайте управление в игровой поток через `IGameThreadDispatcher.Enqueue(...)`.

---

## 3. Полный пример реализации на C#

### Шаг 1: Конфигурация (`config.json` + `IModSettingsService`)
Храните URL API, модель и ключ в `IConfigService`, а переключатели и параметры генерации выведите в ванильное меню **«Моды»** через `IModSettingsService`:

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

### Шаг 2: Точка входа, хуки, память NPC и диспетчеризация в Game Thread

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
    private int _isGenerating; // Защита от повторного входа (0 = свободно, 1 = занято)

    public override void OnLoad(IModContext context)
    {
        base.OnLoad(context);
        _config = Config.Load<LlmModConfig>();
        Logger.Info("LlmNpcDialogue загружен.");
    }

    public override void OnInitialize()
    {
        _dispatcher = Context.Services.GetService(typeof(IGameThreadDispatcher)) as IGameThreadDispatcher;
        _persistence = Context.Services.GetService(typeof(IModPersistenceService)) as IModPersistenceService;

        // 1. Регистрация настроек в ванильном меню «Моды» (Dropdown + String + Bool + Float)
        if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
        {
            settings.RegisterBool(
                Context.Manifest.Id,
                "EnableAiDialogue",
                "Включить AI-диалоги NPC",
                _config.EnableAiDialogue,
                v => { _config.EnableAiDialogue = v; Config.Save(_config); });

            settings.RegisterDropdown(
                Context.Manifest.Id,
                "Provider",
                "Провайдер LLM",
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
                "URL API",
                _config.ApiBaseUrl,
                v => { _config.ApiBaseUrl = v; Config.Save(_config); });

            settings.RegisterString(
                Context.Manifest.Id,
                "Model",
                "Модель",
                _config.Model,
                v => { _config.Model = v; Config.Save(_config); });

            settings.RegisterString(
                Context.Manifest.Id,
                "ApiKey",
                "API-ключ",
                _config.ApiKey,
                v => { _config.ApiKey = v; Config.Save(_config); },
                isPassword: true);

            settings.RegisterFloat(
                Context.Manifest.Id,
                "Temperature",
                "Креативность LLM (Temperature)",
                _config.Temperature,
                0.0f, 1.5f, 0.1f,
                v => { _config.Temperature = v; Config.Save(_config); });
        }

        // 2. Хуки на UFunction класса UI_Dialogue_C (Longhouse автоматически нормализует ':' и '.')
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

        // Читаем имя собеседника / SpeakerName / NPCText через строковые и виджет-хелперы
        var npcObj = dialogue.GetObjectProperty("NPCReference");
        _activeNpcId = dialogue.TryGetStringProperty("SpeakerName", out string speaker) && !string.IsNullOrEmpty(speaker)
            ? speaker
            : (npcObj != null ? npcObj.GetName() : "villager");

        string? currentNpcLine = dialogue.GetObjectProperty("NPCText")?.GetWidgetText();
        if (!string.IsNullOrEmpty(currentNpcLine))
        {
            Logger.Debug($"Начальная реплика NPC: {currentNpcLine}");
        }

        if (dialogue.TryGetProperty<int>("Affection", out int affection))
        {
            _activeNpcAffection = affection;
        }
    }

    private void OnPlayerRepliesForNpc(UFunctionHookContext ctx)
    {
        if (!_config.EnableAiDialogue) return;

        // Динамическое создание и добавление ванильной кнопки UI_Reply_C из C#
        var dialogue = new UObject(ctx.UObject);
        var repliesBox = dialogue.GetObjectProperty("RepliesBox");
        var replyClass = UClass.Find("UI_Reply_C");
        if (repliesBox != null && replyClass != null)
        {
            var customReply = UObject.CreateWidget(dialogue, replyClass);
            if (customReply != null)
            {
                repliesBox.AddChild(customReply);
                customReply.InvokeWithFText("SetText", "[AI] Спросить о деревне");
            }
        }
    }

    private void OnMouseSelectReply(UFunctionHookContext ctx)
    {
        if (!_config.EnableAiDialogue || _dispatcher == null) return;

        // Предотвращаем наложение запросов, пока LLM ещё отвечает
        if (Interlocked.CompareExchange(ref _isGenerating, 1, 0) != 0)
        {
            ctx.SkipOriginal = true;
            return;
        }

        // Перехватываем выбор ответа и передаём генерацию в LLM
        ctx.SkipOriginal = true;
        nint dialoguePtr = ctx.UObject;
        string npcId = _activeNpcId;
        int affection = _activeNpcAffection;

        // Читаем ввод игрока из UEditableTextBox (если добавлен) или используем реплику по умолчанию
        var dialogue = new UObject(dialoguePtr);
        string playerPrompt = dialogue.GetObjectProperty("CustomInputBox")?.GetWidgetText()
            ?? "Приветствую! Как идут дела в деревне?";

        dialogue.InvokeWithFText("SetNPCText", "...");

        _ = GenerateAndApplyReplyAsync(dialoguePtr, npcId, affection, playerPrompt);
    }

    private async Task GenerateAndApplyReplyAsync(
        nint dialoguePtr,
        string npcId,
        int affection,
        string playerPrompt)
    {
        string replyText = "Ветер сегодня холодный, путник.";
        try
        {
            var history = _persistence?.Load<List<ChatTurn>>(Context.Manifest.Id, npcId) ?? new List<ChatTurn>();
            if (history.Count == 0)
            {
                history.Add(new ChatTurn("system",
                    $"Ты — житель средневековой деревни ({npcId}) в Medieval Dynasty. " +
                    $"Твоё отношение к игроку: {affection}. Отвечай кратко, 1-2 предложения."));
            }
            history.Add(new ChatTurn("user", playerPrompt));

            replyText = await CallLlmApiAsync(history);
            history.Add(new ChatTurn("assistant", replyText));

            // Ограничиваем длину истории последними 12 репликами
            if (history.Count > 13)
            {
                history.RemoveRange(1, history.Count - 13);
            }
            _persistence?.Save(Context.Manifest.Id, npcId, history);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Ошибка запроса к LLM: {ex.Message}");
        }
        finally
        {
            // ОБЯЗАТЕЛЬНО возвращаемся в UE4 Game Thread!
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

## 4. Лучшие практики

1. **Потокобезопасность (Game Thread):** `IGameThreadDispatcher.Enqueue(...)` выполняет задачи в главном потоке UE4 внутри `HookManager::dispatch_process_event`. Никогда не обращайтесь к `UObject` из фоновых потоков.
2. **Проверка актуальности виджета:** Перед вызовом `InvokeWithFText("SetNPCText", ...)` проверяйте `dialoguePtr == _activeDialoguePtr` на случай, если игрок закрыл диалог до ответа LLM.
3. **Таймауты и запасной ответ:** Всегда используйте `CancellationTokenSource` (`10–15` секунд) и атмосферный fallback-текст, чтобы интерфейс не зависал при недоступности Ollama/API.
4. **Защита от реентерабельности:** Используйте `Interlocked.CompareExchange`, чтобы быстрые повторные клики не порождали параллельные запросы.
5. **Точки расширения для TTS и анимаций:** После `SetNPCText` можно вызывать или перехватывать `UpdateMood`, `SetAffectionText`, `PlaySoundAndAnimation` и `PlayDialogueSound` на `UI_Dialogue_C` для синтеза речи и лицевой анимации NPC.

---

## 5. Использование доменного SDK `Longhouse.Game` в LLM-модах

Вместо ручного чтения сырых свойств UE 4.27 мод может использовать готовые null-safe сервисы **`Longhouse.Game`** (14 сервисов) и **`ISaveSessionService`** (`Longhouse.Butter`):

- **Определение собеседника, торговцев и стабильный ID (`INpcService`):** `GetFromDialogue(dialoguePtr)` разрешает NPC через `PC_Player_C` → `BP_RelationsComponent.InDialogueCharacter` (с fallback по `SpeakerName` в радиусе 6 м), читает `Name`/`Sex`/`Age`/`CurrentMood`/`TargetMood` из `BP_CharacterStatsComponent_C` и `Affection` из `BP_CharacterRelationsComponent_C`, проверяет `SettlementReference` для поселения, определяет торговца через `NpcSnapshot.IsMerchant`, `NpcService.IsMerchantProfessionName()` и `IDialogueUiService.IsMerchantDialogue()`, а также возвращает стабильный `PersistentNpcId`. Методы `SetAffection()` и `SetMood()` автоматически вызывают `RefreshDialogueStats()` для обновления `txt_Affection` и `txt_Mood` в открытом `UI_Dialogue_C`.
- **Нативные кнопки, подменю и пузыри речи (`IDialogueUiService`, `IWorldSpeechBubbleService`):** `RegisterCustomTopOption(...)` и `InjectTopDialogueButton(...)` добавляют верхние кнопки в `CanvasPanel_0` без сдвига ванильных индексов `0..N-1` в `PlayerResponseVerticalBox`; `ShowCustomDialogueOptions(...)` (`CustomDialogueMenuItem`, `ESlateVisibility.HitTestInvisible` для неинтерактивных пунктов) и `RestoreVanillaDialogueOptions(...)` управляют кастомными подменю; `GetVanillaReplyTexts()` читает ванильные реплики; `SuppressVanillaConfirm()` управляет `UI_Dialogue_C.IsConfirmBlocked` (с автоочисткой и сбросом на `UI_Dialogue_C.Destruct`); `SetNpcReplyText()` обновляет текст ответа NPC; `WorldSpeechBubbleService.ShowBubbleAboveNpc()` безопасно выводит фоновые реплики через `UI_ChatterText_C.txt_Chatter`.
- **Контекст мира, региона и поселений (`IWorldEnvironmentService`, `IGameLifecycleService`, `ISaveSessionService`):** `GetCurrentMapRegion()` возвращает `"Valley"` или `"Oxbow"`, `GetDateTime()` (24-байтовая структура `StGameTime` на `BP_TimeManager_C.Time`) + `IGameLifecycleService.CurrentMinute`, `GetCurrentPlayerSettlement()` / `ResolveNearestSettlement()` (деревня игрока, живые маркеры и строго изолированные таблицы Valley/Oxbow), а также `ISaveSessionService` (`ActiveSaveSlotName`, `LastTouchedSaveFilePath`, `IsNewCampaignSession`) и события `SaveLoadedEvent` / `SaveSavingEvent` (`SaveFilePath`, `IsQuickOrAutoSave`) / `NewCampaignStartedEvent` для привязки памяти NPC к конкретному сохранению.
- **Эмоции, навигация и быстрый инвентарь (`INpcAnimationService`, `INpcNavigationService`, `IInventoryService`, `INpcInventoryService`, `IItemCatalogService`):** `PlayEmote()` / `PlayAnimMontageByName()` (сессионно-кэшируемый каталог `UAnimMontage` + `Mesh.GetAnimInstance().Montage_Play` / `Montage_Stop`), `ResolveLandmarkOrBuilding()` (здания игрока `BP_MasterBuilding_C` в 2.7.x / `BP_MasterBuild_C` в 2.1.x, поселения Valley/Oxbow EN/RU, ориентиры, живые NPC), лёгкий `GetPlayerCarryWeightAndCoins()`, быстрый `GetPlayerEquippedItems()` без полного скана рюкзака, `TryTransferItemBetweenPlayerAndNpc()` (с проверкой количества у источника и цели), 1.5s TTL-кэш в `InventoryService`, 30s/3s TTL-кэш в `INpcInventoryService` (`HasInventoryComponent`, `GetNpcCoins`, `GetNpcItems`, `TryAddNpcItem`, `TryRemoveNpcItem` с масштабом монет `1:10`) и O(1)-поиск по живой таблице предметов (`DT_Items` в 2.1.x, `DT_ListOfItems` в 2.7.x — полное перечисление строк, канонический регистр `APPLE`, ремап `Stone` → `Rock`) с негативным кэшем в `ItemCatalogService` (`InvalidateLiveCache()`).

Подробнее см. [Справочник Modding API](modding-api.md), [Заметки о совместимости с Medieval Dynasty 2.7.0.5 (v0.2.0)](../releases/v0.2.0-medieval-dynasty-2705-compatibility.md) и [Исправления для живой игры и новые API (v0.1.0)](../releases/v0.1.0-live-game-fixes-and-api.md).
