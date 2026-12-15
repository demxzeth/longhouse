using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// A mod-registered custom dialogue option injected at the top of Medieval Dynasty's <c>UI_Dialogue_C</c> reply list.
/// </summary>
public sealed record CustomDialogueOption(
    string Id,
    string Label,
    int Priority,
    Action<nint> OnSelected,
    Func<nint, bool>? IsVisible = null);

/// <summary>
/// Snapshot of a vanilla reply entry currently displayed in <c>UI_Dialogue_C</c>.
/// </summary>
public sealed record VanillaDialogueReply(
    int Index,
    string Text,
    nint WidgetPtr);

/// <summary>
/// Service for interacting with Medieval Dynasty's <c>UI_Dialogue_C</c> screen and HUD toast notifications.
/// </summary>
public interface IDialogueUiService
{
    /// <summary>
    /// Registers a custom dialogue option to appear at the top of the player's reply list.
    /// Disposing the returned handle unregisters the option.
    /// </summary>
    IDisposable RegisterCustomTopOption(
        string id,
        string label,
        Action<nint> onSelected,
        int priority = 0,
        Func<nint, bool>? isVisible = null);

    /// <summary>
    /// Returns all currently registered custom top-level dialogue options ordered by descending priority.
    /// </summary>
    IReadOnlyList<CustomDialogueOption> GetRegisteredCustomOptions();

    /// <summary>
    /// Replaces the currently displayed NPC reply text in <c>UI_Dialogue_C</c>.
    /// </summary>
    bool SetNpcReplyText(nint dialogueWidgetPtr, string text);

    /// <summary>
    /// Reads the vanilla reply buttons currently present in <c>UI_Dialogue_C.RepliesBox</c>.
    /// </summary>
    IReadOnlyList<VanillaDialogueReply> GetCurrentVanillaReplies(nint dialogueWidgetPtr);

    /// <summary>
    /// Programmatically triggers a vanilla reply option by its zero-based index.
    /// </summary>
    bool TriggerVanillaReply(nint dialogueWidgetPtr, int replyIndex);

    /// <summary>
    /// Displays an in-game HUD toast notification when running in-game.
    /// </summary>
    bool ShowHudToast(string title, string message, float durationSeconds = 4.0f);
}

/// <summary>
/// Service for showing ambient world-space speech bubbles (<c>UI_ChatterText</c>) above NPCs.
/// </summary>
public interface IWorldSpeechBubbleService
{
    /// <summary>
    /// Displays a temporary world-space speech bubble above the specified NPC actor.
    /// </summary>
    bool ShowBubbleAboveNpc(nint npcActorPtr, string text, float durationSeconds = 4.0f);
}

/// <summary>
/// Default implementation of <see cref="IDialogueUiService"/>.
/// </summary>
public sealed class DialogueUiService : IDialogueUiService, IDisposable
{
    private sealed class OptionRegistration : IDisposable
    {
        private readonly DialogueUiService _owner;
        private readonly string _id;
        private int _disposed;

        public OptionRegistration(DialogueUiService owner, string id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.UnregisterOption(_id);
            }
        }
    }

    private const string ReplyButtonClickedMethodName =
        "BndEvt__Button_52_K2Node_ComponentBoundEvent_39_OnButtonClickedEvent__DelegateSignature";

    private const string ReplyButtonClickedFunctionName =
        "Function /Game/Blueprints/UI/Dialogue/UI_Reply.UI_Reply_C:BndEvt__Button_52_K2Node_ComponentBoundEvent_39_OnButtonClickedEvent__DelegateSignature";

    private readonly object _gate = new();
    private readonly List<CustomDialogueOption> _options = new();
    private readonly Dictionary<nint, List<(CustomDialogueOption Option, nint WidgetPtr)>> _injectedWidgets = new();
    private readonly Dictionary<nint, (nint DialogueWidgetPtr, CustomDialogueOption Option)> _injectedByWidget = new();
    private readonly List<IDisposable> _hooks = new();
    private readonly ILogger _logger;
    private bool _disposed;

    public DialogueUiService(UFunctionHookRegistry? hooks = null, ILogger? logger = null)
    {
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.DialogueUi");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterDialogueHooks(hooks);
        }
    }

    public IDisposable RegisterCustomTopOption(
        string id,
        string label,
        Action<nint> onSelected,
        int priority = 0,
        Func<nint, bool>? isVisible = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Option id cannot be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Option label cannot be empty.", nameof(label));
        }

        ArgumentNullException.ThrowIfNull(onSelected);

        var option = new CustomDialogueOption(id.Trim(), label, priority, onSelected, isVisible);
        lock (_gate)
        {
            _options.RemoveAll(o => string.Equals(o.Id, option.Id, StringComparison.OrdinalIgnoreCase));
            _options.Add(option);
            _options.Sort((a, b) =>
            {
                int cmp = b.Priority.CompareTo(a.Priority);
                return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
            });
        }

        return new OptionRegistration(this, option.Id);
    }

    public IReadOnlyList<CustomDialogueOption> GetRegisteredCustomOptions()
    {
        lock (_gate)
        {
            return _options.ToArray();
        }
    }

    public bool SetNpcReplyText(nint dialogueWidgetPtr, string text)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0)
        {
            return false;
        }

        string safeText = text ?? string.Empty;
        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return false;
        }

        if (dialogue.InvokeWithFText("SetNPCText", safeText))
        {
            return true;
        }

        var textWidget = dialogue.GetObjectProperty("NPCText") ?? dialogue.GetObjectProperty("DialogueText");
        if (textWidget != null && textWidget.IsValid)
        {
            return textWidget.SetWidgetText(safeText) == LhStatus.Ok;
        }

        return false;
    }

    public IReadOnlyList<VanillaDialogueReply> GetCurrentVanillaReplies(nint dialogueWidgetPtr)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0)
        {
            return Array.Empty<VanillaDialogueReply>();
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        var repliesBox = ResolveRepliesContainer(dialogue);
        if (repliesBox == null || !repliesBox.IsValid)
        {
            return Array.Empty<VanillaDialogueReply>();
        }

        var slots = repliesBox.GetObjectArray("Slots");
        if (slots.Count == 0)
        {
            return Array.Empty<VanillaDialogueReply>();
        }

        HashSet<nint>? injectedSet = null;
        lock (_gate)
        {
            if (_injectedWidgets.TryGetValue(dialogueWidgetPtr, out var injected))
            {
                injectedSet = injected.Select(x => x.WidgetPtr).ToHashSet();
            }
        }

        var replies = new List<VanillaDialogueReply>(slots.Count);
        int index = 0;
        foreach (var slot in slots)
        {
            var widget = slot.GetObjectProperty("Content") ?? slot;
            if (widget == null || !widget.IsValid)
            {
                continue;
            }

            if (injectedSet != null && injectedSet.Contains(widget.Address))
            {
                continue;
            }

            string text = widget.GetWidgetText()
                ?? (widget.TryGetStringProperty("ReplyText", out var rt) ? rt : string.Empty)
                ?? string.Empty;
            replies.Add(new VanillaDialogueReply(index++, text, widget.Address));
        }

        return replies;
    }

    public bool TriggerVanillaReply(nint dialogueWidgetPtr, int replyIndex)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0 || replyIndex < 0)
        {
            return false;
        }

        var replies = GetCurrentVanillaReplies(dialogueWidgetPtr);
        if (replyIndex >= replies.Count)
        {
            return false;
        }

        var targetWidget = new UObject(replies[replyIndex].WidgetPtr);
        if (!targetWidget.IsValid)
        {
            return false;
        }

        if (targetWidget.InvokeNoParams(ReplyButtonClickedMethodName)
            || targetWidget.InvokeNoParams("OnClicked")
            || targetWidget.InvokeNoParams("SelectReply"))
        {
            return true;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        dialogue.TrySetProperty("SelectedReplyIndex", replyIndex);
        return dialogue.InvokeNoParams("MouseSelectReply");
    }

    public bool ShowHudToast(string title, string message, float durationSeconds = 4.0f)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return false;
        }

        string combined = string.IsNullOrWhiteSpace(title)
            ? (message ?? string.Empty)
            : $"{title}: {message}";

        var hud = UObject.Find("HUD_Player_C") ?? UObject.Find("UI_HUD_C");
        if (hud != null && hud.IsValid)
        {
            if (hud.InvokeWithFText("ShowNotification", combined) ||
                hud.InvokeWithFText("AddNotification", combined))
            {
                return true;
            }
        }

        _logger.Info($"[HUD Toast ({durationSeconds:F1}s)] {combined}");
        return true;
    }

    private void UnregisterOption(string id)
    {
        lock (_gate)
        {
            _options.RemoveAll(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static UObject? ResolveRepliesContainer(UObject dialogue)
    {
        return dialogue.GetObjectProperty("PlayerResponseVerticalBox")
            ?? dialogue.GetObjectProperty("PlayerResponseBox")
            ?? dialogue.GetObjectProperty("RepliesBox")
            ?? dialogue.GetObjectProperty("RepliesContainer")
            ?? dialogue.GetObjectProperty("PlayerRepliesBox");
    }

    private void TryRegisterDialogueHooks(UFunctionHookRegistry hooks)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.DialogueUiService",
                "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C:PlayerRepliesForNPC",
                UFunctionHookPhase.Postfix,
                OnPlayerRepliesForNpc));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Dialogue PlayerRepliesForNPC hook not attached: {ex.Message}");
        }

        try
        {
            string replyClickFuncName = UClass.Find("UI_Reply_C")
                ?.FindFunction(ReplyButtonClickedMethodName)
                ?.GetFullName()
                ?? ReplyButtonClickedFunctionName;

            _hooks.Add(hooks.Register(
                "Longhouse.Game.DialogueUiService",
                replyClickFuncName,
                UFunctionHookPhase.Prefix,
                OnReplyButtonClicked));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Dialogue reply click hook not attached: {ex.Message}");
        }
    }

    private void OnReplyButtonClicked(UFunctionHookContext ctx)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        (nint DialogueWidgetPtr, CustomDialogueOption Option) match;
        lock (_gate)
        {
            if (!_injectedByWidget.TryGetValue(ctx.UObject, out match))
            {
                return;
            }
        }

        // Intercept custom top-option clicks before vanilla reply selection runs
        // so vanilla reply indices 0..N-1 are never shifted or erroneously triggered.
        ctx.SkipOriginal = true;

        try
        {
            match.Option.OnSelected(match.DialogueWidgetPtr);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Custom dialogue option '{match.Option.Id}' callback failed: {ex.Message}");
        }
    }

    private void OnPlayerRepliesForNpc(UFunctionHookContext ctx)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        CustomDialogueOption[] snapshot;
        lock (_gate)
        {
            if (_options.Count == 0)
            {
                return;
            }

            snapshot = _options.ToArray();
        }

        var dialogue = new UObject(ctx.UObject);
        var repliesBox = ResolveRepliesContainer(dialogue);
        var replyClass = UClass.Find("UI_Reply_C");
        if (repliesBox == null || !repliesBox.IsValid || replyClass == null || !replyClass.IsValid)
        {
            return;
        }

        var created = new List<(CustomDialogueOption, nint)>();
        foreach (var opt in snapshot)
        {
            bool visible = true;
            if (opt.IsVisible != null)
            {
                try
                {
                    visible = opt.IsVisible(ctx.UObject);
                }
                catch
                {
                    visible = false;
                }
            }

            if (!visible)
            {
                continue;
            }

            var widget = UObject.CreateWidget(dialogue, replyClass);
            if (widget != null && widget.IsValid)
            {
                repliesBox.AddChild(widget);
                widget.InvokeWithFText("SetText", opt.Label);
                created.Add((opt, widget.Address));
            }
        }

        lock (_gate)
        {
            if (_injectedWidgets.TryGetValue(ctx.UObject, out var previous))
            {
                foreach (var (_, prevWidgetPtr) in previous)
                {
                    _injectedByWidget.Remove(prevWidgetPtr);
                }
            }

            _injectedWidgets[ctx.UObject] = created;
            foreach (var (opt, widgetPtr) in created)
            {
                _injectedByWidget[widgetPtr] = (ctx.UObject, opt);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var h in _hooks)
        {
            h.Dispose();
        }

        _hooks.Clear();
    }
}

/// <summary>
/// Default implementation of <see cref="IWorldSpeechBubbleService"/> backed by <c>UI_ChatterText</c>.
/// </summary>
public sealed class WorldSpeechBubbleService : IWorldSpeechBubbleService
{
    public bool ShowBubbleAboveNpc(nint npcActorPtr, string text, float durationSeconds = 4.0f)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        var chatter = npc.GetObjectProperty("ChatterWidget")
            ?? npc.GetObjectProperty("UI_ChatterText")
            ?? npc.GetObjectProperty("SpeechBubbleWidget");
        if (chatter != null && chatter.IsValid)
        {
            chatter.TrySetProperty("DisplayDuration", Math.Max(0.5f, durationSeconds));
            if (chatter.InvokeWithFText("SetChatterText", text) ||
                chatter.InvokeWithFText("SetText", text) ||
                chatter.SetWidgetText(text) == LhStatus.Ok)
            {
                return true;
            }
        }

        return npc.InvokeWithFText("ShowChatterText", text)
            || npc.InvokeWithFText("PlayChatter", text);
    }
}
