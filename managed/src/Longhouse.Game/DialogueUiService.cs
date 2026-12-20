using System.Runtime.InteropServices;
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
/// A menu item displayed inside a custom vertical dialogue submenu via <see cref="IDialogueUiService.ShowCustomDialogueOptions"/>.
/// </summary>
public sealed record CustomDialogueMenuItem(
    string Id,
    string Label,
    Action<nint> OnSelected,
    bool IsInteractive = true);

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

    /// <summary>
    /// Creates or updates a top custom <c>UI_Reply_C</c> button in <c>CanvasPanel_0</c> directly above the first
    /// vanilla reply entry without shifting <c>PlayerResponseVerticalBox</c> indices <c>0..N-1</c>.
    /// </summary>
    bool InjectTopDialogueButton(nint dialogueWidgetPtr, string id, string label, Action<nint> onSelected);

    /// <summary>
    /// Collapses the vanilla <c>PlayerResponseBox</c> and displays a custom vertical menu of <c>UI_Reply_C</c> items.
    /// </summary>
    bool ShowCustomDialogueOptions(nint dialogueWidgetPtr, IReadOnlyList<CustomDialogueMenuItem> items);

    /// <summary>
    /// Removes any active custom dialogue submenu and restores visibility of the vanilla <c>PlayerResponseBox</c>
    /// and top dialogue button(s).
    /// </summary>
    bool RestoreVanillaDialogueOptions(nint dialogueWidgetPtr);

    /// <summary>
    /// Returns ordered, non-empty texts of vanilla replies from <c>PlayerResponseVerticalBox</c> (skipping injected widgets).
    /// </summary>
    IReadOnlyList<string> GetVanillaReplyTexts(nint dialogueWidgetPtr);

    /// <summary>
    /// Controls <c>UI_Dialogue_C.IsConfirmBlocked</c> so confirm/space keys do not close dialogue during custom input.
    /// </summary>
    bool SuppressVanillaConfirm(nint dialogueWidgetPtr, bool suppress);

    /// <summary>
    /// Returns <c>true</c> if the active dialogue is with a merchant (by vanilla reply keywords or NPC trade flags/components).
    /// </summary>
    bool IsMerchantDialogue(nint dialogueWidgetPtr);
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

    private const string ReplyButtonHoveredMethodName =
        "BndEvt__ButtonReply_K2Node_ComponentBoundEvent_0_OnButtonHoverEvent__DelegateSignature";

    private const string ReplyButtonHoveredFunctionName =
        "Function /Game/Blueprints/UI/Dialogue/UI_Reply.UI_Reply_C:BndEvt__ButtonReply_K2Node_ComponentBoundEvent_0_OnButtonHoverEvent__DelegateSignature";

    private const string DialogueDestructFunctionName =
        "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C:Destruct";

    private const byte SlateVisibilityVisible = 0;
    private const byte SlateVisibilityCollapsed = 1;
    private const byte SlateVisibilityHidden = 2;
    private const byte SlateVisibilityHitTestInvisible = 3;
    private const float ReplyPitchPx = 48f;
    private const float SubmenuPitchPx = 72f;
    private const float ReplyRowHeightPx = 44f;
    private const float MaxButtonWidthPx = 460f;
    private const int IsConfirmBlockedFallbackOffset = 1568;

    private static readonly string[] ReplyAuxiliaryTextFields =
    {
        "Number",
        "TextBlock_122",
        "T_Coins",
        "T_Coins_Start",
        "T_Coins_End"
    };

    private static readonly string[] ReplyDecorativeSubWidgets =
    {
        "SelectedReplyBackgroundSmall",
        "SelectedReplyBackground",
        "Img_SelectionIcon_1"
    };

    private static readonly string[] ReplyButtonSubWidgets =
    {
        "Button_52",
        "ButtonReply"
    };

    private static readonly string[] MerchantKeywords =
    {
        "товар",
        "торгов",
        "wares",
        "trade",
        "shop",
        "купить",
        "продать"
    };

    private static readonly string[] MerchantComponentProps =
    {
        "ShopComponent",
        "TradeComponent",
        "MerchantInventory",
        "VendorInventory"
    };

    private static readonly string[] MerchantFlagProps =
    {
        "bIsMerchant",
        "IsTrader"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct UeVector2D
    {
        public float X;
        public float Y;

        public UeVector2D(float x, float y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UeAnchors
    {
        public UeVector2D Minimum;
        public UeVector2D Maximum;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UeMargin
    {
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UeAnchorData
    {
        public UeMargin Offsets;
        public UeAnchors Anchors;
        public UeVector2D Alignment;
    }

    private sealed record CustomWidgetHandlerEntry(
        nint DialoguePtr,
        string Id,
        Action<nint> OnSelected,
        bool IsInteractive);

    private readonly object _gate = new();
    private readonly List<CustomDialogueOption> _options = new();
    private readonly Dictionary<nint, List<(CustomDialogueOption Option, nint WidgetPtr)>> _injectedWidgets = new();
    private readonly Dictionary<nint, (nint DialogueWidgetPtr, CustomDialogueOption Option)> _injectedByWidget = new();
    private readonly Dictionary<nint, List<(string Id, nint WidgetPtr)>> _topButtonsByDialogue = new();
    private readonly Dictionary<nint, List<nint>> _submenuWidgetsByDialogue = new();
    private readonly Dictionary<nint, CustomWidgetHandlerEntry> _customWidgetHandlers = new();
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

    /// <summary>
    /// Returns <c>true</c> if any vanilla reply text contains a known RU/EN merchant keyword.
    /// </summary>
    public static bool ContainsMerchantKeyword(IEnumerable<string> replyTexts)
    {
        if (replyTexts == null)
        {
            return false;
        }

        foreach (string text in replyTexts)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            foreach (string keyword in MerchantKeywords)
            {
                if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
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

        HashSet<nint>? skipSet = null;
        lock (_gate)
        {
            if (_injectedWidgets.TryGetValue(dialogueWidgetPtr, out var injected))
            {
                skipSet ??= new HashSet<nint>();
                foreach (var (_, wPtr) in injected)
                {
                    skipSet.Add(wPtr);
                }
            }

            if (_topButtonsByDialogue.TryGetValue(dialogueWidgetPtr, out var topButtons))
            {
                skipSet ??= new HashSet<nint>();
                foreach (var (_, wPtr) in topButtons)
                {
                    skipSet.Add(wPtr);
                }
            }

            if (_submenuWidgetsByDialogue.TryGetValue(dialogueWidgetPtr, out var submenuWidgets))
            {
                skipSet ??= new HashSet<nint>();
                foreach (nint wPtr in submenuWidgets)
                {
                    skipSet.Add(wPtr);
                }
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

            if (skipSet != null && skipSet.Contains(widget.Address))
            {
                continue;
            }

            string text = ExtractReplyWidgetText(widget);
            replies.Add(new VanillaDialogueReply(index++, text, widget.Address));
        }

        return replies;
    }

    public IReadOnlyList<string> GetVanillaReplyTexts(nint dialogueWidgetPtr)
    {
        var replies = GetCurrentVanillaReplies(dialogueWidgetPtr);
        if (replies.Count == 0)
        {
            return Array.Empty<string>();
        }

        var texts = new List<string>(replies.Count);
        foreach (var reply in replies)
        {
            if (!string.IsNullOrWhiteSpace(reply.Text))
            {
                texts.Add(reply.Text.Trim());
            }
        }

        return texts;
    }

    public bool InjectTopDialogueButton(nint dialogueWidgetPtr, string id, string label, Action<nint> onSelected)
    {
        if (!NativeHostBridge.IsInitialized
            || dialogueWidgetPtr == 0
            || string.IsNullOrWhiteSpace(id)
            || string.IsNullOrWhiteSpace(label)
            || onSelected == null)
        {
            return false;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return false;
        }

        string trimmedId = id.Trim();

        nint existingWidgetPtr = 0;
        int topCount = 0;
        bool isSubmenuOpen = false;
        lock (_gate)
        {
            isSubmenuOpen = _submenuWidgetsByDialogue.TryGetValue(dialogueWidgetPtr, out var activeSubmenu) && activeSubmenu.Count > 0;
            if (_topButtonsByDialogue.TryGetValue(dialogueWidgetPtr, out var existingList))
            {
                for (int i = 0; i < existingList.Count; i++)
                {
                    if (string.Equals(existingList[i].Id, trimmedId, StringComparison.OrdinalIgnoreCase))
                    {
                        existingWidgetPtr = existingList[i].WidgetPtr;
                        break;
                    }
                }

                topCount = existingList.Count;
            }
        }

        float estVanillaHeight = EstimateVanillaRepliesHeight(dialogueWidgetPtr);
        if (existingWidgetPtr != 0)
        {
            var existingWidget = new UObject(existingWidgetPtr);
            if (existingWidget.IsValid)
            {
                float existingYOffset = -ReplyPitchPx - estVanillaHeight;
                RefreshReplyCanvasLayout(dialogue, existingWidget, existingYOffset);
                ConfigureCustomReplyWidget(existingWidget, label, isInteractive: true);
                TrySetWidgetVisibility(existingWidget, isSubmenuOpen ? SlateVisibilityCollapsed : SlateVisibilityVisible);
                lock (_gate)
                {
                    _customWidgetHandlers[existingWidgetPtr] =
                        new CustomWidgetHandlerEntry(dialogueWidgetPtr, trimmedId, onSelected, IsInteractive: true);
                }

                return true;
            }

            // Clean up stale handle before recreating.
            lock (_gate)
            {
                if (_topButtonsByDialogue.TryGetValue(dialogueWidgetPtr, out var list))
                {
                    list.RemoveAll(x => x.WidgetPtr == existingWidgetPtr);
                    topCount = list.Count;
                }

                _customWidgetHandlers.Remove(existingWidgetPtr);
            }
        }

        var replyClass = UClass.Find("UI_Reply_C");
        if (replyClass == null || !replyClass.IsValid)
        {
            return false;
        }

        var widget = UObject.CreateWidget(dialogue, replyClass);
        if (widget == null || !widget.IsValid)
        {
            return false;
        }

        float yOffset = -ReplyPitchPx - estVanillaHeight - (topCount * ReplyPitchPx);
        if (!TryAttachReplyWidget(dialogue, widget, yOffset))
        {
            return false;
        }

        ConfigureCustomReplyWidget(widget, label, isInteractive: true);
        TrySetWidgetVisibility(widget, isSubmenuOpen ? SlateVisibilityCollapsed : SlateVisibilityVisible);

        lock (_gate)
        {
            if (!_topButtonsByDialogue.TryGetValue(dialogueWidgetPtr, out var list))
            {
                list = new List<(string, nint)>();
                _topButtonsByDialogue[dialogueWidgetPtr] = list;
            }

            list.Add((trimmedId, widget.Address));
            _customWidgetHandlers[widget.Address] =
                new CustomWidgetHandlerEntry(dialogueWidgetPtr, trimmedId, onSelected, IsInteractive: true);
        }

        return true;
    }

    public bool ShowCustomDialogueOptions(nint dialogueWidgetPtr, IReadOnlyList<CustomDialogueMenuItem> items)
    {
        if (!NativeHostBridge.IsInitialized
            || dialogueWidgetPtr == 0
            || items == null
            || items.Count == 0)
        {
            return false;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return false;
        }

        var replyClass = UClass.Find("UI_Reply_C");
        if (replyClass == null || !replyClass.IsValid)
        {
            return false;
        }

        // Collapse vanilla PlayerResponseBox (or replies container fallback) without clearing its items.
        var playerResponseBox = ResolvePlayerResponseBox(dialogue) ?? ResolveRepliesContainer(dialogue);
        if (playerResponseBox != null && playerResponseBox.IsValid)
        {
            TrySetWidgetVisibility(playerResponseBox, SlateVisibilityCollapsed);
        }

        // Collapse any active top custom buttons while the submenu is open.
        List<nint> topWidgetsToHide = new();
        List<nint> previousSubmenuWidgets = new();
        lock (_gate)
        {
            if (_topButtonsByDialogue.TryGetValue(dialogueWidgetPtr, out var topList))
            {
                foreach (var (_, wPtr) in topList)
                {
                    topWidgetsToHide.Add(wPtr);
                }
            }

            if (_submenuWidgetsByDialogue.TryGetValue(dialogueWidgetPtr, out var prevList))
            {
                previousSubmenuWidgets.AddRange(prevList);
                prevList.Clear();
                foreach (nint prevPtr in previousSubmenuWidgets)
                {
                    _customWidgetHandlers.Remove(prevPtr);
                }
            }
        }

        foreach (nint wPtr in topWidgetsToHide)
        {
            var topWidget = new UObject(wPtr);
            if (topWidget.IsValid)
            {
                TrySetWidgetVisibility(topWidget, SlateVisibilityCollapsed);
            }
        }

        foreach (nint prevPtr in previousSubmenuWidgets)
        {
            RemoveWidgetFromParent(prevPtr);
        }

        var createdWidgets = new List<(nint WidgetPtr, CustomWidgetHandlerEntry Entry)>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null)
            {
                continue;
            }

            var widget = UObject.CreateWidget(dialogue, replyClass);
            if (widget == null || !widget.IsValid)
            {
                continue;
            }

            float yOffset = -ReplyPitchPx - ((items.Count - 1 - i) * SubmenuPitchPx);
            if (!TryAttachReplyWidget(dialogue, widget, yOffset))
            {
                continue;
            }

            ConfigureCustomReplyWidget(widget, item.Label, item.IsInteractive);
            TrySetWidgetVisibility(widget, SlateVisibilityVisible);

            string safeId = string.IsNullOrWhiteSpace(item.Id) ? $"submenu_{i}" : item.Id.Trim();
            createdWidgets.Add((
                widget.Address,
                new CustomWidgetHandlerEntry(dialogueWidgetPtr, safeId, item.OnSelected, item.IsInteractive)));
        }

        if (createdWidgets.Count == 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!_submenuWidgetsByDialogue.TryGetValue(dialogueWidgetPtr, out var list))
            {
                list = new List<nint>(createdWidgets.Count);
                _submenuWidgetsByDialogue[dialogueWidgetPtr] = list;
            }

            foreach (var (widgetPtr, entry) in createdWidgets)
            {
                list.Add(widgetPtr);
                _customWidgetHandlers[widgetPtr] = entry;
            }
        }

        return true;
    }

    public bool RestoreVanillaDialogueOptions(nint dialogueWidgetPtr)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0)
        {
            return false;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return false;
        }

        List<nint> submenuToRemove = new();
        List<nint> topToRestore = new();
        lock (_gate)
        {
            if (_submenuWidgetsByDialogue.TryGetValue(dialogueWidgetPtr, out var subList))
            {
                submenuToRemove.AddRange(subList);
                subList.Clear();
                _submenuWidgetsByDialogue.Remove(dialogueWidgetPtr);
                foreach (nint ptr in submenuToRemove)
                {
                    _customWidgetHandlers.Remove(ptr);
                }
            }

            if (_topButtonsByDialogue.TryGetValue(dialogueWidgetPtr, out var topList))
            {
                foreach (var (_, ptr) in topList)
                {
                    topToRestore.Add(ptr);
                }
            }
        }

        foreach (nint ptr in submenuToRemove)
        {
            RemoveWidgetFromParent(ptr);
        }

        var playerResponseBox = ResolvePlayerResponseBox(dialogue) ?? ResolveRepliesContainer(dialogue);
        if (playerResponseBox != null && playerResponseBox.IsValid)
        {
            TrySetWidgetVisibility(playerResponseBox, SlateVisibilityVisible);
        }

        foreach (nint ptr in topToRestore)
        {
            var topWidget = new UObject(ptr);
            if (topWidget.IsValid)
            {
                TrySetWidgetVisibility(topWidget, SlateVisibilityVisible);
            }
        }

        return true;
    }

    public bool SuppressVanillaConfirm(nint dialogueWidgetPtr, bool suppress)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0)
        {
            return false;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return false;
        }

        byte flag = (byte)(suppress ? 1 : 0);
        if (dialogue.TrySetProperty("IsConfirmBlocked", flag))
        {
            return true;
        }

        var dialogueClass = dialogue.GetClass();
        if (dialogueClass != null
            && dialogueClass.IsValid
            && !dialogueClass.TryGetPropertyOffset("IsConfirmBlocked", out _, out _)
            && IsPlausibleUserPointer(dialogue.Address))
        {
            unsafe
            {
                *(byte*)(dialogue.Address + IsConfirmBlockedFallbackOffset) = flag;
            }

            return true;
        }

        return false;
    }

    public bool IsMerchantDialogue(nint dialogueWidgetPtr)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0)
        {
            return false;
        }

        if (ContainsMerchantKeyword(GetVanillaReplyTexts(dialogueWidgetPtr)))
        {
            return true;
        }

        var npc = FindDialogueNpcActor(dialogueWidgetPtr);
        if (npc == null || !npc.IsValid)
        {
            return false;
        }

        foreach (string compProp in MerchantComponentProps)
        {
            var comp = npc.GetObjectProperty(compProp);
            if (comp != null && comp.IsValid)
            {
                return true;
            }
        }

        foreach (string flagProp in MerchantFlagProps)
        {
            if (npc.TryGetProperty<byte>(flagProp, out byte flagVal) && flagVal != 0)
            {
                return true;
            }
        }

        return false;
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

        float safeDuration = Math.Max(0.5f, durationSeconds);
        string headline = title ?? string.Empty;
        string body = message ?? string.Empty;
        string combined = string.IsNullOrWhiteSpace(headline) ? body : $"{headline}: {body}";

        // Resolve the live widget instance (not the UClass/CDO) so ProcessEvent lands on a real HUD.
        var hud = GameObjectResolver.FindHudWidget();
        if (hud != null && hud.IsValid)
        {
            // 2.7.x: CreateMiddleNotification(Headline, Text, Icon, BigIcon, Timeout, Sound).
            using (var call = UFunctionCall.Create(hud, "CreateMiddleNotification"))
            {
                if (call.IsValid)
                {
                    call.SetString("NotificationHeadline", headline)
                        .SetString("NotificationText", body)
                        .Set<byte>("BigIcon", 0)
                        .Set("NotificationTimeout", safeDuration);
                    if (call.TryInvoke())
                    {
                        return true;
                    }
                }
            }

            // 2.1.x fallback.
            if (hud.InvokeWithFText("ShowNotification", combined) ||
                hud.InvokeWithFText("AddNotification", combined))
            {
                return true;
            }
        }

        _logger.Info($"[HUD Toast ({safeDuration:F1}s)] {combined}");
        return true;
    }

    private void UnregisterOption(string id)
    {
        lock (_gate)
        {
            _options.RemoveAll(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static UObject? ResolvePlayerResponseBox(UObject dialogue)
    {
        return dialogue.GetObjectProperty("PlayerResponseBox")
            ?? dialogue.GetObjectProperty("SizeBox_6");
    }

    private static UObject? ResolveRepliesContainer(UObject dialogue)
    {
        return dialogue.GetObjectProperty("PlayerResponseVerticalBox")
            ?? dialogue.GetObjectProperty("PlayerResponseBox")
            ?? dialogue.GetObjectProperty("RepliesBox")
            ?? dialogue.GetObjectProperty("RepliesContainer")
            ?? dialogue.GetObjectProperty("PlayerRepliesBox");
    }

    private static string ExtractReplyWidgetText(UObject widget)
    {
        var textBlock = widget.GetObjectProperty("TextBlock");
        string? tbText = textBlock != null && textBlock.IsValid ? textBlock.GetWidgetText() : null;
        if (!string.IsNullOrWhiteSpace(tbText))
        {
            return tbText;
        }

        string? directText = widget.GetWidgetText();
        if (!string.IsNullOrWhiteSpace(directText))
        {
            return directText;
        }

        if (widget.TryGetStringProperty("ReplyText", out var replyText) && !string.IsNullOrWhiteSpace(replyText))
        {
            return replyText;
        }

        return string.Empty;
    }

    private float EstimateVanillaRepliesHeight(nint dialogueWidgetPtr)
    {
        var texts = GetVanillaReplyTexts(dialogueWidgetPtr);
        if (texts.Count == 0)
        {
            return 40f;
        }

        float total = 0f;
        foreach (string text in texts)
        {
            int lines = 1;
            if (!string.IsNullOrWhiteSpace(text))
            {
                lines = Math.Max(1, (int)MathF.Ceiling(text.Trim().Length / 40f));
            }

            total += 40f + ((lines - 1) * 30f);
        }

        return Math.Max(40f, total);
    }

    private static (UObject? Canvas, UObject? CanvasChild) ResolveEnclosingCanvasAndChild(UObject dialogue)
    {
        UObject? responseBox = ResolvePlayerResponseBox(dialogue) ?? ResolveRepliesContainer(dialogue);
        UObject? cursor = responseBox;
        for (int depth = 0; depth < 8 && cursor != null && cursor.IsValid; depth++)
        {
            UObject? parent = null;
            using (var getParentCall = UFunctionCall.Create(cursor, "GetParent"))
            {
                if (getParentCall.IsValid && getParentCall.TryInvoke())
                {
                    parent = getParentCall.GetObjectResult();
                }
            }

            if (parent == null || !parent.IsValid)
            {
                break;
            }

            if (parent.GetClass()?.FindFunction("AddChildToCanvas") != null)
            {
                return (parent, cursor);
            }

            cursor = parent;
        }

        var directCanvas = dialogue.GetObjectProperty("CanvasPanel_0");
        if (directCanvas != null && directCanvas.IsValid &&
            directCanvas.GetClass()?.FindFunction("AddChildToCanvas") != null)
        {
            return (directCanvas, responseBox);
        }

        return (null, responseBox);
    }

    private static void RefreshReplyCanvasLayout(UObject dialogue, UObject widget, float yOffsetPx)
    {
        var slot = widget.GetObjectProperty("Slot");
        if (slot == null || !slot.IsValid)
        {
            return;
        }

        var (_, canvasChild) = ResolveEnclosingCanvasAndChild(dialogue);
        var refSlot = (canvasChild ?? ResolvePlayerResponseBox(dialogue))?.GetObjectProperty("Slot");
        ConfigureCanvasSlotLayout(slot, refSlot, yOffsetPx);
    }

    private static bool TryAttachReplyWidget(UObject dialogue, UObject widget, float yOffsetPx)
    {
        var (canvasPanel, canvasChild) = ResolveEnclosingCanvasAndChild(dialogue);
        if (canvasPanel != null && canvasPanel.IsValid)
        {
            UObject? slot = null;
            using (var addCall = UFunctionCall.Create(canvasPanel, "AddChildToCanvas"))
            {
                if (addCall.IsValid)
                {
                    addCall.SetObject("Content", widget);
                    if (addCall.TryInvoke())
                    {
                        slot = addCall.GetObjectResult();
                    }
                }
            }

            if (slot == null || !slot.IsValid)
            {
                slot = canvasPanel.AddChild(widget) ?? widget.GetObjectProperty("Slot");
            }

            if (slot != null && slot.IsValid)
            {
                var refSlot = (canvasChild ?? ResolvePlayerResponseBox(dialogue))?.GetObjectProperty("Slot");
                ConfigureCanvasSlotLayout(slot, refSlot, yOffsetPx);
            }

            return true;
        }

        var repliesBox = ResolveRepliesContainer(dialogue);
        if (repliesBox != null && repliesBox.IsValid)
        {
            repliesBox.AddChild(widget);
            return true;
        }

        return false;
    }

    private static void ConfigureCanvasSlotLayout(UObject targetSlot, UObject? refSlot, float yOffsetPx)
    {
        UeVector2D basePos = default;
        UeVector2D baseSize = default;
        bool hasAnchors = false;
        UeAnchors anchors = default;
        bool hasAlignment = false;
        UeVector2D alignment = default;
        bool hasLayoutData = false;
        UeAnchorData refLayoutData = default;

        if (refSlot != null && refSlot.IsValid)
        {
            hasLayoutData = refSlot.TryGetProperty("LayoutData", out refLayoutData);

            using (var call = UFunctionCall.Create(refSlot, "GetAnchors"))
            {
                if (call.IsValid && call.TryInvoke() && call.TryGetResult(out anchors))
                {
                    hasAnchors = true;
                }
            }

            if (!hasAnchors && hasLayoutData)
            {
                anchors = refLayoutData.Anchors;
                hasAnchors = true;
            }

            using (var call = UFunctionCall.Create(refSlot, "GetAlignment"))
            {
                if (call.IsValid && call.TryInvoke() && call.TryGetResult(out alignment))
                {
                    hasAlignment = true;
                }
            }

            if (!hasAlignment && hasLayoutData)
            {
                alignment = refLayoutData.Alignment;
                hasAlignment = true;
            }

            bool hasPos = false;
            using (var call = UFunctionCall.Create(refSlot, "GetPosition"))
            {
                if (call.IsValid && call.TryInvoke() && call.TryGetResult(out basePos))
                {
                    hasPos = true;
                }
            }

            if (!hasPos && hasLayoutData)
            {
                basePos = new UeVector2D(refLayoutData.Offsets.Left, refLayoutData.Offsets.Top);
            }

            bool hasSize = false;
            using (var call = UFunctionCall.Create(refSlot, "GetSize"))
            {
                if (call.IsValid && call.TryInvoke() && call.TryGetResult(out baseSize))
                {
                    hasSize = true;
                }
            }

            if (!hasSize && hasLayoutData)
            {
                baseSize = new UeVector2D(refLayoutData.Offsets.Right, refLayoutData.Offsets.Bottom);
            }
        }

        if (hasAnchors)
        {
            if (Math.Abs(anchors.Minimum.Y - anchors.Maximum.Y) > 0.001f)
            {
                anchors.Maximum.Y = anchors.Minimum.Y;
            }

            using var call = UFunctionCall.Create(targetSlot, "SetAnchors");
            if (call.IsValid)
            {
                call.Set("InAnchors", anchors).Set("Anchors", anchors).TryInvoke();
            }
        }

        if (hasAlignment)
        {
            using var call = UFunctionCall.Create(targetSlot, "SetAlignment");
            if (call.IsValid)
            {
                call.Set("InAlignment", alignment).Set("Alignment", alignment).TryInvoke();
            }
        }

        var targetPos = new UeVector2D(basePos.X, basePos.Y + yOffsetPx);
        bool setPosViaFunc = false;
        using (var call = UFunctionCall.Create(targetSlot, "SetPosition"))
        {
            if (call.IsValid)
            {
                setPosViaFunc = call.Set("InPosition", targetPos).Set("Position", targetPos).TryInvoke();
            }
        }

        bool setSizeViaFunc = false;
        float rowHeight = baseSize.Y is > 1f and <= 64f ? baseSize.Y : ReplyRowHeightPx;
        float width = baseSize.X > 80f ? Math.Min(baseSize.X, MaxButtonWidthPx) : MaxButtonWidthPx;
        var targetSize = new UeVector2D(width, rowHeight);
        using (var call = UFunctionCall.Create(targetSlot, "SetSize"))
        {
            if (call.IsValid)
            {
                setSizeViaFunc = call.Set("InSize", targetSize).Set("Size", targetSize).TryInvoke();
            }
        }

        using (var autoCall = UFunctionCall.Create(targetSlot, "SetAutoSize"))
        {
            if (autoCall.IsValid)
            {
                autoCall.Set<byte>("InbAutoSize", 0).TryInvoke();
            }
        }

        using (var zCall = UFunctionCall.Create(targetSlot, "SetZOrder"))
        {
            if (zCall.IsValid)
            {
                zCall.Set("InZOrder", 12).TryInvoke();
            }
        }

        if ((!setPosViaFunc || !setSizeViaFunc) && hasLayoutData)
        {
            var layoutCopy = refLayoutData;
            layoutCopy.Offsets.Left = targetPos.X;
            layoutCopy.Offsets.Top = targetPos.Y;
            if (targetSize.X > 1f)
            {
                layoutCopy.Offsets.Right = targetSize.X;
                layoutCopy.Offsets.Bottom = targetSize.Y;
            }

            targetSlot.TrySetProperty("LayoutData", layoutCopy);
        }
    }

    private static void SetCustomReplyHighlight(nint widgetPtr, bool highlighted)
    {
        if (widgetPtr == 0)
        {
            return;
        }

        var widget = new UObject(widgetPtr);
        if (!widget.IsValid)
        {
            return;
        }

        byte vis = highlighted ? SlateVisibilityHitTestInvisible : SlateVisibilityHidden;
        foreach (string decoProp in ReplyDecorativeSubWidgets)
        {
            var deco = widget.GetObjectProperty(decoProp);
            if (deco != null && deco.IsValid)
            {
                TrySetWidgetVisibility(deco, vis);
            }
        }
    }

    private static void ConfigureCustomReplyWidget(UObject widget, string label, bool isInteractive)
    {
        string safeLabel = label ?? string.Empty;
        var textBlock = widget.GetObjectProperty("TextBlock");
        bool textSet = textBlock != null && textBlock.IsValid && textBlock.SetWidgetText(safeLabel) == LhStatus.Ok;
        if (!textSet)
        {
            if (!widget.InvokeWithFText("SetText", safeLabel))
            {
                widget.SetWidgetText(safeLabel);
            }
        }

        foreach (string auxProp in ReplyAuxiliaryTextFields)
        {
            var aux = widget.GetObjectProperty(auxProp);
            if (aux != null && aux.IsValid)
            {
                aux.SetWidgetText(string.Empty);
            }
        }

        foreach (string decoProp in ReplyDecorativeSubWidgets)
        {
            var deco = widget.GetObjectProperty(decoProp);
            if (deco != null && deco.IsValid)
            {
                TrySetWidgetVisibility(deco, SlateVisibilityHidden);
            }
        }

        byte buttonVisibility = isInteractive ? SlateVisibilityVisible : SlateVisibilityHitTestInvisible;
        foreach (string btnProp in ReplyButtonSubWidgets)
        {
            var btn = widget.GetObjectProperty(btnProp);
            if (btn != null && btn.IsValid)
            {
                TrySetWidgetVisibility(btn, buttonVisibility);
            }
        }
    }

    internal static bool TrySetWidgetVisibility(UObject widget, byte visibility)
    {
        if (!widget.IsValid)
        {
            return false;
        }

        using (var call = UFunctionCall.Create(widget, "SetVisibility"))
        {
            if (call.IsValid)
            {
                call.Set("InVisibility", visibility).Set("Visibility", visibility);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return widget.TrySetProperty("Visibility", visibility);
    }

    private static void RemoveWidgetFromParent(nint widgetPtr)
    {
        if (widgetPtr == 0)
        {
            return;
        }

        var widget = new UObject(widgetPtr);
        if (widget.IsValid)
        {
            widget.InvokeNoParams("RemoveFromParent");
        }
    }

    private static UObject? FindDialogueNpcActor(nint dialogueWidgetPtr)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        var pc = GameObjectResolver.FindPlayerController();
        if (pc != null && pc.IsValid)
        {
            var playerRef = pc.GetObjectProperty("PlayerCharacterReference")
                ?? pc.GetObjectProperty("AcknowledgedPawn")
                ?? pc.GetObjectProperty("Pawn");
            nint playerAddr = playerRef != null && playerRef.IsValid ? playerRef.Address : 0;

            if (playerRef != null && playerRef.IsValid && !GameObjectResolver.IsInitPawn(playerRef))
            {
                var playerRel = GameObjectResolver.GetRelationsComponent(playerRef);
                var fromPlayerRel = TryResolveDialogueNpcFromSource(playerRel, playerAddr);
                if (fromPlayerRel != null)
                {
                    return fromPlayerRel;
                }
            }

            var pcRel = GameObjectResolver.GetRelationsComponent(pc);
            var fromPcRel = TryResolveDialogueNpcFromSource(pcRel, playerAddr);
            if (fromPcRel != null)
            {
                return fromPcRel;
            }

            var fromPcDirect = TryResolveDialogueNpcFromSource(pc, playerAddr);
            if (fromPcDirect != null)
            {
                return fromPcDirect;
            }
        }

        if (dialogueWidgetPtr == 0)
        {
            return null;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return null;
        }

        var npcActor = dialogue.GetObjectProperty("NPCReference")
            ?? dialogue.GetObjectProperty("TalkTarget")
            ?? dialogue.GetObjectProperty("NPCRef")
            ?? dialogue.GetObjectProperty("TargetNPC")
            ?? dialogue.GetObjectProperty("OtherCharacter");
        return npcActor != null && npcActor.IsValid ? npcActor : null;
    }

    private static UObject? TryResolveDialogueNpcFromSource(UObject? source, nint playerAddr)
    {
        if (source == null || !source.IsValid)
        {
            return null;
        }

        string[] singleProps = { "InDialogueCharacter", "BaseCharacterReference" };
        foreach (string prop in singleProps)
        {
            var candidate = source.GetObjectProperty(prop);
            if (IsValidDialogueNpcCandidate(candidate, playerAddr))
            {
                return candidate;
            }
        }

        foreach (var entry in source.GetObjectArray("PlayersInDialogue"))
        {
            if (IsValidDialogueNpcCandidate(entry, playerAddr))
            {
                return entry;
            }
        }

        return null;
    }

    private static bool IsValidDialogueNpcCandidate(UObject? candidate, nint playerAddr)
    {
        if (candidate == null || !candidate.IsValid)
        {
            return false;
        }

        if ((playerAddr != 0 && candidate.Address == playerAddr) || GameObjectResolver.IsInitPawn(candidate))
        {
            return false;
        }

        string? className = candidate.GetClass()?.GetName();
        return !string.Equals(className, GameObjectResolver.PlayerCharacterClassName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlausibleUserPointer(nint ptr)
    {
        ulong addr = unchecked((ulong)ptr);
        return addr > 0x10000UL && addr < 0x00007FFFFFFFFFFFUL;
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

        try
        {
            string replyHoverFuncName = UClass.Find("UI_Reply_C")
                ?.FindFunction(ReplyButtonHoveredMethodName)
                ?.GetFullName()
                ?? ReplyButtonHoveredFunctionName;

            _hooks.Add(hooks.Register(
                "Longhouse.Game.DialogueUiService",
                replyHoverFuncName,
                UFunctionHookPhase.Prefix,
                OnReplyButtonHovered));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Dialogue reply hover hook not attached: {ex.Message}");
        }

        try
        {
            string destructFuncName = UClass.Find("UI_Dialogue_C")
                ?.FindFunction("Destruct")
                ?.GetFullName()
                ?? DialogueDestructFunctionName;

            _hooks.Add(hooks.Register(
                "Longhouse.Game.DialogueUiService",
                destructFuncName,
                UFunctionHookPhase.Prefix,
                OnDialogueDestruct));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Dialogue Destruct hook not attached: {ex.Message}");
        }
    }

    private void OnReplyButtonClicked(UFunctionHookContext ctx)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        CustomWidgetHandlerEntry? customEntry = null;
        (nint DialogueWidgetPtr, CustomDialogueOption Option) legacyMatch = default;
        bool hasLegacy = false;

        lock (_gate)
        {
            if (!_customWidgetHandlers.TryGetValue(ctx.UObject, out customEntry))
            {
                hasLegacy = _injectedByWidget.TryGetValue(ctx.UObject, out legacyMatch);
            }
        }

        if (customEntry != null)
        {
            // Intercept custom button/submenu clicks before vanilla reply selection runs.
            ctx.SkipOriginal = true;
            if (!customEntry.IsInteractive)
            {
                return;
            }

            try
            {
                customEntry.OnSelected?.Invoke(customEntry.DialoguePtr);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Custom dialogue menu item '{customEntry.Id}' callback failed: {ex.Message}");
            }

            return;
        }

        if (!hasLegacy || legacyMatch.Option == null)
        {
            return;
        }

        // Intercept custom top-option clicks before vanilla reply selection runs
        // so vanilla reply indices 0..N-1 are never shifted or erroneously triggered.
        ctx.SkipOriginal = true;

        try
        {
            legacyMatch.Option.OnSelected(legacyMatch.DialogueWidgetPtr);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Custom dialogue option '{legacyMatch.Option.Id}' callback failed: {ex.Message}");
        }
    }

    private nint _hoveredCustomWidgetPtr;

    private void OnReplyButtonHovered(UFunctionHookContext ctx)
    {
        try
        {
            if (ctx.UObject == 0)
            {
                return;
            }

            bool isCustomWidget;
            nint previousHover;
            lock (_gate)
            {
                isCustomWidget = _customWidgetHandlers.ContainsKey(ctx.UObject)
                    || _injectedByWidget.ContainsKey(ctx.UObject);
                previousHover = _hoveredCustomWidgetPtr;
                _hoveredCustomWidgetPtr = isCustomWidget ? ctx.UObject : 0;
            }

            if (previousHover != 0 && previousHover != ctx.UObject)
            {
                SetCustomReplyHighlight(previousHover, false);
            }

            if (isCustomWidget)
            {
                ctx.SkipOriginal = true;
                SetCustomReplyHighlight(ctx.UObject, true);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"Dialogue reply hover hook error: {ex.Message}");
        }
    }

    private void OnDialogueDestruct(UFunctionHookContext ctx)
    {
        try
        {
            if (ctx.UObject == 0)
            {
                return;
            }

            var widgetsToRemove = new List<nint>();
            lock (_gate)
            {
                _hoveredCustomWidgetPtr = 0;
                if (_injectedWidgets.Remove(ctx.UObject, out var legacyList))
                {
                    foreach (var (_, widgetPtr) in legacyList)
                    {
                        _injectedByWidget.Remove(widgetPtr);
                        widgetsToRemove.Add(widgetPtr);
                    }
                }

                if (_topButtonsByDialogue.Remove(ctx.UObject, out var topList))
                {
                    foreach (var (_, widgetPtr) in topList)
                    {
                        _customWidgetHandlers.Remove(widgetPtr);
                        widgetsToRemove.Add(widgetPtr);
                    }
                }

                if (_submenuWidgetsByDialogue.Remove(ctx.UObject, out var submenuList))
                {
                    foreach (nint widgetPtr in submenuList)
                    {
                        _customWidgetHandlers.Remove(widgetPtr);
                        widgetsToRemove.Add(widgetPtr);
                    }
                }
            }

            foreach (nint widgetPtr in widgetsToRemove)
            {
                RemoveWidgetFromParent(widgetPtr);
            }

            SuppressVanillaConfirm(ctx.UObject, false);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Dialogue Destruct cleanup error: {ex.Message}");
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

        lock (_gate)
        {
            _injectedWidgets.Clear();
            _injectedByWidget.Clear();
            _topButtonsByDialogue.Clear();
            _submenuWidgetsByDialogue.Clear();
            _customWidgetHandlers.Clear();
        }
    }
}

/// <summary>
/// Default implementation of <see cref="IWorldSpeechBubbleService"/> backed by <c>UI_ChatterText</c>.
/// </summary>
public sealed class WorldSpeechBubbleService : IWorldSpeechBubbleService
{
    private static readonly string[] DirectChatterWidgetProps =
    {
        "ChatterWidget",
        "UI_ChatterText",
        "SpeechBubbleWidget"
    };

    private static readonly string[] ChatterWidgetComponentProps =
    {
        "UI_ChatterWidget",
        "ChatterWidgetComponent",
        "ChatterComponent"
    };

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

        // 2.7.x: the HUD owns the chatter widgets and exposes AddNPCsConversation(NPC, Text, IsQuest).
        var hud = GameObjectResolver.FindHudWidget();
        if (hud != null && hud.IsValid)
        {
            using (var call = UFunctionCall.Create(hud, "AddNPCsConversation"))
            {
                if (call.IsValid)
                {
                    call.SetObject("NPCReference", npcActorPtr)
                        .SetString("Text", text)
                        .Set<byte>("IsQuest", 0);
                    if (call.TryInvoke())
                    {
                        return true;
                    }
                }
            }
        }

        // 2.1.x fallback: per-NPC UI_ChatterText widget.
        var chatter = ResolveChatterWidget(npc);
        if (chatter == null || !chatter.IsValid)
        {
            return false;
        }

        float safeDuration = Math.Max(0.5f, durationSeconds);
        bool hasDisplayDuration = chatter.GetClass()?.TryGetPropertyOffset("DisplayDuration", out _, out _) == true;

        var txtChatter = chatter.GetObjectProperty("txt_Chatter");
        if (txtChatter != null && txtChatter.IsValid && txtChatter.SetWidgetText(text) == LhStatus.Ok)
        {
            if (hasDisplayDuration)
            {
                chatter.TrySetProperty("DisplayDuration", safeDuration);
            }

            DialogueUiService.TrySetWidgetVisibility(chatter, 0);
            return true;
        }

        if (chatter.SetWidgetText(text) == LhStatus.Ok)
        {
            if (hasDisplayDuration)
            {
                chatter.TrySetProperty("DisplayDuration", safeDuration);
            }

            DialogueUiService.TrySetWidgetVisibility(chatter, 0);
            return true;
        }

        return false;
    }

    private static UObject? ResolveChatterWidget(UObject npc)
    {
        foreach (string propName in DirectChatterWidgetProps)
        {
            var direct = npc.GetObjectProperty(propName);
            if (direct != null && direct.IsValid)
            {
                return direct;
            }
        }

        foreach (string compPropName in ChatterWidgetComponentProps)
        {
            var comp = npc.GetObjectProperty(compPropName);
            if (comp == null || !comp.IsValid)
            {
                continue;
            }

            using var call = UFunctionCall.Create(comp, "GetUserWidgetObject");
            if (call.IsValid && call.TryInvoke())
            {
                var userWidget = call.GetObjectResult();
                if (userWidget != null && userWidget.IsValid)
                {
                    return userWidget;
                }
            }
        }

        return null;
    }
}
