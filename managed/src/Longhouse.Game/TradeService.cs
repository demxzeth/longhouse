using System.Collections.Concurrent;
using System.Text.Json;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Direction of a merchant trade transaction.
/// </summary>
public enum TradeTransactionType
{
    Buy = 0,
    Sell = 1
}

/// <summary>
/// Event payload emitted when a player completes a trade transaction with a merchant.
/// </summary>
public sealed record TradeTransactionEvent(
    nint MerchantActorPtr,
    string MerchantName,
    string ItemRowName,
    int Quantity,
    int TotalCoins,
    TradeTransactionType TransactionType);

/// <summary>
/// High-level service for interacting with Medieval Dynasty merchant trading and dynamic price modifiers.
/// </summary>
public interface ITradeService
{
    /// <summary>Raised when a buy or sell trade transaction completes.</summary>
    event Action<TradeTransactionEvent>? TransactionCompleted;

    /// <summary>Opens the trade window for the specified merchant actor.</summary>
    bool OpenTradeWindow(nint merchantActorPtr);

    /// <summary>
    /// Applies a temporary buy/sell price multiplier (optionally scoped to a specific merchant when
    /// <paramref name="merchantActorPtr"/> is non-zero). Disposing the returned handle reverts the modifier.
    /// </summary>
    IDisposable SetTemporaryPriceModifier(float buyMultiplier, float sellMultiplier, nint merchantActorPtr = 0);

    /// <summary>
    /// Computes the combined effective buy and sell multipliers for the specified merchant (or globally if 0).
    /// </summary>
    (float BuyMultiplier, float SellMultiplier) GetEffectivePriceModifier(nint merchantActorPtr = 0);
}

/// <summary>
/// Default implementation of <see cref="ITradeService"/>.
/// </summary>
public sealed class TradeService : ITradeService, IDisposable
{
    private const string CalcItemTradePriceFallback =
        "Function /Game/Blueprints/Components/InventoryComponent.InventoryComponent_C:CalculateItemTradePricePerUnit";
    private const string TradingBuyPriceDecreaseFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading.UI_Trading_C:GetItemBuyPriceDecrease";
    private const string TradingSellPriceIncreaseFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading.UI_Trading_C:GetItemSellPriceIncrease";
    private const string TradingFinalizeTradeFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading.UI_Trading_C:FinalizeTrade";
    private const string TradingTradeItemFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading.UI_Trading_C:UI_TradeItem";
    private const string TraderInitFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading_Trader.UI_Trading_Trader_C:Init";
    private const string TraderUpdateMagazineFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading_Trader.UI_Trading_Trader_C:UpdateMagazineTab";
    private const string TraderUpdateMoneyWeightFallback =
        "Function /Game/Blueprints/UI/Trading/UI_Trading_Trader.UI_Trading_Trader_C:UpdateMoneyAndWeight";

    private static readonly string[] MerchantPropertyCandidates =
    {
        "TraderReference",
        "NPCReference",
        "MerchantReference",
        "TargetNPC",
        "TradingActor",
        "OtherCharacter",
        "CharacterReference",
        "OwnerActor",
        "Trader",
        "NPC"
    };

    private static readonly string[] BuyMultiplierUiProps =
    {
        "BuyPriceMultiplier",
        "BuyMultiplier",
        "PriceBuyMultiplier",
        "BarterBuyMultiplier",
        "TraderBuyMultiplier"
    };

    private static readonly string[] SellMultiplierUiProps =
    {
        "SellPriceMultiplier",
        "SellMultiplier",
        "PriceSellMultiplier",
        "BarterSellMultiplier",
        "TraderSellMultiplier"
    };

    private enum PriceParamKind
    {
        Auto = 0,
        Float = 1,
        Int = 2
    }

    private sealed record PriceCalcFuncLayout(
        int PriceOffset,
        PriceParamKind PriceKind,
        int DirectionOffset,
        bool DirectionTrueMeansSell);

    internal sealed record MetadataParamEntry(string Name, int Offset, int Size, string? Type);

    private sealed class PriceModifierEntry
    {
        public required long Id { get; init; }
        public required nint MerchantActorPtr { get; init; }
        public required float BuyMultiplier { get; init; }
        public required float SellMultiplier { get; init; }
    }

    private sealed class ModifierScope : IDisposable
    {
        private readonly TradeService _owner;
        private readonly long _id;
        private int _disposed;

        public ModifierScope(TradeService owner, long id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.RemovePriceModifier(_id);
            }
        }
    }

    private static readonly ConcurrentDictionary<nint, PriceCalcFuncLayout> PriceCalcLayoutCache = new();

    private readonly object _gate = new();
    private readonly List<PriceModifierEntry> _modifiers = new();
    private readonly Dictionary<(nint WidgetPtr, string PropName), float> _uiMultiplierBaselines = new();
    private readonly IEventBus? _eventBus;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private long _nextModifierId;
    private nint _activeTradingTraderWidget;
    private nint _activeTradingWidget;
    private nint _activeMerchantPtr;
    private nint _lastModifiedMerchantPtr;
    private int _priceAdjustLogged;
    private int _refreshingUi;
    private bool _disposed;

    public event Action<TradeTransactionEvent>? TransactionCompleted;

    public TradeService(
        IEventBus? eventBus = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null)
    {
        _eventBus = eventBus;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Trade");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterTradeHooks(hooks);
        }
    }

    /// <summary>
    /// Applies a positive price multiplier to a floating-point unit price.
    /// Returns <c>0f</c> if <paramref name="basePrice"/> is non-positive, NaN, or infinite;
    /// otherwise clamps the scaled result to at least <c>0.1f</c>.
    /// </summary>
    public static float ApplyPriceMultiplier(float basePrice, float multiplier)
    {
        if (basePrice <= 0f || float.IsNaN(basePrice) || float.IsInfinity(basePrice))
        {
            return 0f;
        }

        if (float.IsNaN(multiplier) || float.IsInfinity(multiplier))
        {
            return 0f;
        }

        return MathF.Max(0.1f, basePrice * multiplier);
    }

    /// <summary>
    /// Applies a positive price multiplier to an integer price.
    /// Returns <c>0</c> if <paramref name="basePrice"/> is non-positive;
    /// otherwise rounds and clamps the scaled result to at least <c>1</c>.
    /// </summary>
    public static int ApplyPriceMultiplierInt(int basePrice, float multiplier)
    {
        if (basePrice <= 0 || float.IsNaN(multiplier) || float.IsInfinity(multiplier))
        {
            return 0;
        }

        return Math.Max(1, (int)MathF.Round(basePrice * multiplier));
    }

    public bool OpenTradeWindow(nint merchantActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || merchantActorPtr == 0)
        {
            return false;
        }

        var merchant = new UObject(merchantActorPtr);
        if (!merchant.IsValid)
        {
            return false;
        }

        return merchant.InvokeNoParams("OpenTrade")
            || merchant.InvokeNoParams("StartTrade")
            || merchant.InvokeNoParams("OpenShop");
    }

    public IDisposable SetTemporaryPriceModifier(float buyMultiplier, float sellMultiplier, nint merchantActorPtr = 0)
    {
        if (buyMultiplier <= 0f || float.IsNaN(buyMultiplier) || float.IsInfinity(buyMultiplier))
        {
            throw new ArgumentOutOfRangeException(nameof(buyMultiplier), "Buy multiplier must be a positive finite number.");
        }

        if (sellMultiplier <= 0f || float.IsNaN(sellMultiplier) || float.IsInfinity(sellMultiplier))
        {
            throw new ArgumentOutOfRangeException(nameof(sellMultiplier), "Sell multiplier must be a positive finite number.");
        }

        long id = Interlocked.Increment(ref _nextModifierId);
        var entry = new PriceModifierEntry
        {
            Id = id,
            MerchantActorPtr = merchantActorPtr,
            BuyMultiplier = buyMultiplier,
            SellMultiplier = sellMultiplier
        };

        lock (_gate)
        {
            _modifiers.Add(entry);
            if (merchantActorPtr != 0)
            {
                Volatile.Write(ref _lastModifiedMerchantPtr, merchantActorPtr);
            }
        }

        TryRefreshActiveTradeUi();
        return new ModifierScope(this, id);
    }

    public (float BuyMultiplier, float SellMultiplier) GetEffectivePriceModifier(nint merchantActorPtr = 0)
    {
        float buy = 1.0f;
        float sell = 1.0f;

        lock (_gate)
        {
            foreach (var mod in _modifiers)
            {
                if (mod.MerchantActorPtr == 0 || (merchantActorPtr != 0 && mod.MerchantActorPtr == merchantActorPtr))
                {
                    buy *= mod.BuyMultiplier;
                    sell *= mod.SellMultiplier;
                }
            }
        }

        return (buy, sell);
    }

    /// <summary>
    /// Notifies subscribers and the shared <see cref="IEventBus"/> that a trade transaction completed.
    /// </summary>
    public void NotifyTransactionCompleted(TradeTransactionEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        TransactionCompleted?.Invoke(evt);
        _eventBus?.Publish(evt);
    }

    private void RemovePriceModifier(long id)
    {
        bool removed = false;
        lock (_gate)
        {
            for (int i = _modifiers.Count - 1; i >= 0; i--)
            {
                if (_modifiers[i].Id == id)
                {
                    _modifiers.RemoveAt(i);
                    removed = true;
                    break;
                }
            }
        }

        if (removed)
        {
            TryRefreshActiveTradeUi();
        }
    }

    private void TryRegisterTradeHooks(UFunctionHookRegistry hooks)
    {
        // 1. Live unit price calculation hook on InventoryComponent_C (Postfix) — canonical 2.7.0.5 path.
        TryAttachHook(
            hooks,
            ResolveFunctionHookName("InventoryComponent_C", "CalculateItemTradePricePerUnit", CalcItemTradePriceFallback),
            UFunctionHookPhase.Postfix,
            OnCalculateItemTradePricePerUnit);

        // 2. UI_Trading_C buy/sell modifier hooks (logging / fallback only — avoids double-application).
        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_C", "GetItemBuyPriceDecrease", TradingBuyPriceDecreaseFallback),
            UFunctionHookPhase.Postfix,
            OnTradingBuySellDeltaHook);

        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_C", "GetItemSellPriceIncrease", TradingSellPriceIncreaseFallback),
            UFunctionHookPhase.Postfix,
            OnTradingBuySellDeltaHook);

        // 2. Live UI_Trading_C transaction completion hooks (Postfix).
        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_C", "FinalizeTrade", TradingFinalizeTradeFallback),
            UFunctionHookPhase.Postfix,
            OnTradingTransactionHook);

        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_C", "UI_TradeItem", TradingTradeItemFallback),
            UFunctionHookPhase.Postfix,
            OnTradingTransactionHook);

        // 3. Live UI_Trading_Trader_C tracking & multiplier sync hooks (Postfix).
        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_Trader_C", "Init", TraderInitFallback),
            UFunctionHookPhase.Postfix,
            OnTradingTraderUiHook);

        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_Trader_C", "UpdateMagazineTab", TraderUpdateMagazineFallback),
            UFunctionHookPhase.Postfix,
            OnTradingTraderUiHook);

        TryAttachHook(
            hooks,
            ResolveFunctionHookName("UI_Trading_Trader_C", "UpdateMoneyAndWeight", TraderUpdateMoneyWeightFallback),
            UFunctionHookPhase.Postfix,
            OnTradingTraderUiHook);
    }

    private void TryAttachHook(
        UFunctionHookRegistry hooks,
        string fullFunctionName,
        UFunctionHookPhase phase,
        UFunctionHookHandler handler)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.TradeService",
                fullFunctionName,
                phase,
                handler));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Trade hook '{fullFunctionName}' not attached: {ex.Message}");
        }
    }

    private static string ResolveFunctionHookName(string className, string funcName, string fallbackFullName)
    {
        try
        {
            string? resolved = UClass.Find(className)?.FindFunction(funcName)?.GetFullName();
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }
        catch
        {
            // Fall back to canonical path when class is not loaded yet.
        }

        return fallbackFullName;
    }

    private unsafe void OnCalculateItemTradePricePerUnit(UFunctionHookContext ctx)
    {
        if (_disposed || ctx.UObject == 0 || ctx.UFunction == 0 || ctx.Params == 0)
        {
            return;
        }

        bool hasModifiers;
        bool hasMerchantScopedModifier = false;
        lock (_gate)
        {
            hasModifiers = _modifiers.Count > 0;
            if (hasModifiers)
            {
                for (int i = 0; i < _modifiers.Count; i++)
                {
                    if (_modifiers[i].MerchantActorPtr != 0)
                    {
                        hasMerchantScopedModifier = true;
                        break;
                    }
                }
            }
        }

        if (!hasModifiers)
        {
            return;
        }

        nint activeMerchant = Volatile.Read(ref _activeMerchantPtr);
        if (activeMerchant != 0 && NativeHostBridge.GetObjectClass(activeMerchant) == 0)
        {
            activeMerchant = 0;
            Volatile.Write(ref _activeMerchantPtr, 0);
        }

        if (activeMerchant == 0 && hasMerchantScopedModifier)
        {
            activeMerchant = ResolveActiveMerchantPtr(null);
            if (activeMerchant == 0)
            {
                // Fallback: use the merchant whose price modifier was most recently applied during dialogue bargaining.
                activeMerchant = Volatile.Read(ref _lastModifiedMerchantPtr);
            }

            if (activeMerchant != 0)
            {
                Volatile.Write(ref _activeMerchantPtr, activeMerchant);
            }
        }

        var (buyMul, sellMul) = GetEffectivePriceModifier(activeMerchant);
        if (MathF.Abs(buyMul - 1.0f) < 1e-5f && MathF.Abs(sellMul - 1.0f) < 1e-5f)
        {
            return;
        }

        var layout = GetOrParsePriceCalcLayout(ctx.UFunction);
        if (layout.PriceOffset < 0)
        {
            return;
        }

        bool isPlayerSelling;
        if (layout.DirectionOffset >= 0)
        {
            byte dirRaw = *(byte*)(ctx.Params + layout.DirectionOffset);
            bool flag = dirRaw != 0;
            isPlayerSelling = layout.DirectionTrueMeansSell ? flag : !flag;
        }
        else
        {
            var playerInv = GameObjectResolver.GetInventoryComponent(GameObjectResolver.FindPlayerCharacter());
            isPlayerSelling = playerInv != null && playerInv.IsValid && ctx.UObject == playerInv.Address;
        }

        float multiplier = isPlayerSelling ? sellMul : buyMul;
        if (MathF.Abs(multiplier - 1.0f) < 1e-5f)
        {
            return;
        }

        byte* pricePtr = (byte*)(ctx.Params + layout.PriceOffset);
        if (layout.PriceKind == PriceParamKind.Float)
        {
            float basePrice = *(float*)pricePtr;
            if (basePrice > 0f && !float.IsNaN(basePrice) && !float.IsInfinity(basePrice))
            {
                float adjusted = ApplyPriceMultiplier(basePrice, multiplier);
                *(float*)pricePtr = adjusted;
                if (Interlocked.Exchange(ref _priceAdjustLogged, 1) == 0)
                {
                    _logger.Info($"[Trade] Adjusted price: selling={isPlayerSelling}, base={basePrice:0.##}, mult={multiplier:0.###}, adjusted={adjusted:0.##}, merchant=0x{activeMerchant:X}");
                }
            }
        }
        else if (layout.PriceKind == PriceParamKind.Int)
        {
            int basePrice = *(int*)pricePtr;
            if (basePrice > 0)
            {
                int adjusted = ApplyPriceMultiplierInt(basePrice, multiplier);
                *(int*)pricePtr = adjusted;
                if (Interlocked.Exchange(ref _priceAdjustLogged, 1) == 0)
                {
                    _logger.Info($"[Trade] Adjusted price: selling={isPlayerSelling}, base={basePrice}, mult={multiplier:0.###}, adjusted={adjusted}, merchant=0x{activeMerchant:X}");
                }
            }
        }
        else
        {
            float asFloat = *(float*)pricePtr;
            int asInt = *(int*)pricePtr;
            if (!float.IsNaN(asFloat) && !float.IsInfinity(asFloat) && asFloat >= 0.01f && asFloat <= 10_000_000f)
            {
                float adjusted = ApplyPriceMultiplier(asFloat, multiplier);
                *(float*)pricePtr = adjusted;
                if (Interlocked.Exchange(ref _priceAdjustLogged, 1) == 0)
                {
                    _logger.Info($"[Trade] Adjusted price: selling={isPlayerSelling}, base={asFloat:0.##}, mult={multiplier:0.###}, adjusted={adjusted:0.##}, merchant=0x{activeMerchant:X}");
                }
            }
            else if (asInt > 0 && asInt <= 10_000_000)
            {
                int adjusted = ApplyPriceMultiplierInt(asInt, multiplier);
                *(int*)pricePtr = adjusted;
                if (Interlocked.Exchange(ref _priceAdjustLogged, 1) == 0)
                {
                    _logger.Info($"[Trade] Adjusted price: selling={isPlayerSelling}, base={asInt}, mult={multiplier:0.###}, adjusted={adjusted}, merchant=0x{activeMerchant:X}");
                }
            }
        }
    }

    private void OnTradingBuySellDeltaHook(UFunctionHookContext ctx)
    {
        if (_disposed || ctx.UObject == 0)
        {
            return;
        }

        Volatile.Write(ref _activeTradingWidget, ctx.UObject);
    }

    private void OnTradingTraderUiHook(UFunctionHookContext ctx)
    {
        if (_disposed || ctx.UObject == 0)
        {
            return;
        }

        Volatile.Write(ref _activeTradingTraderWidget, ctx.UObject);
        var traderWidget = new UObject(ctx.UObject);

        var parentTrading = traderWidget.GetObjectProperty("UI_Trading")
            ?? traderWidget.GetObjectProperty("TradingWidget")
            ?? traderWidget.GetObjectProperty("ParentWidget");
        if (parentTrading != null && parentTrading.IsValid && NativeHostBridge.GetObjectClass(parentTrading.Address) != 0)
        {
            Volatile.Write(ref _activeTradingWidget, parentTrading.Address);
        }

        nint merchantPtr = ResolveActiveMerchantPtr(traderWidget);
        if (merchantPtr != 0)
        {
            Volatile.Write(ref _activeMerchantPtr, merchantPtr);
        }

        SyncTradeUiPriceMultipliers(traderWidget, merchantPtr);
        if (parentTrading != null && parentTrading.IsValid)
        {
            SyncTradeUiPriceMultipliers(parentTrading, merchantPtr);
        }
    }

    private unsafe void OnTradingTransactionHook(UFunctionHookContext ctx)
    {
        if (_disposed || ctx.UObject == 0)
        {
            return;
        }

        Volatile.Write(ref _activeTradingWidget, ctx.UObject);
        var ui = new UObject(ctx.UObject);

        nint merchantPtr = ResolveActiveMerchantPtr(ui);
        if (merchantPtr != 0)
        {
            Volatile.Write(ref _activeMerchantPtr, merchantPtr);
        }

        var merchant = merchantPtr != 0 ? new UObject(merchantPtr) : null;
        string merchantName = ResolveMerchantDisplayName(merchant);

        string itemName = ReadTransactionItemName(ui, ctx);
        int qty = ReadTransactionQuantity(ui, ctx);
        int total = ReadTransactionTotalCoins(ui, ctx);
        TradeTransactionType txType = ReadTransactionType(ui, ctx);

        NotifyTransactionCompleted(new TradeTransactionEvent(
            merchantPtr,
            merchantName,
            itemName,
            Math.Max(1, qty),
            Math.Max(0, total),
            txType));
    }

    private nint ResolveActiveMerchantPtr(UObject? uiWidget)
    {
        if (uiWidget != null && uiWidget.IsValid)
        {
            var fromWidget = TryReadMerchantFromObject(uiWidget);
            if (fromWidget != 0)
            {
                return fromWidget;
            }
        }

        nint traderWidgetPtr = Volatile.Read(ref _activeTradingTraderWidget);
        if (traderWidgetPtr != 0 && NativeHostBridge.GetObjectClass(traderWidgetPtr) != 0)
        {
            var fromTraderWidget = TryReadMerchantFromObject(new UObject(traderWidgetPtr));
            if (fromTraderWidget != 0)
            {
                return fromTraderWidget;
            }
        }

        nint tradingWidgetPtr = Volatile.Read(ref _activeTradingWidget);
        if (tradingWidgetPtr != 0 && NativeHostBridge.GetObjectClass(tradingWidgetPtr) != 0)
        {
            var fromTradingWidget = TryReadMerchantFromObject(new UObject(tradingWidgetPtr));
            if (fromTradingWidget != 0)
            {
                return fromTradingWidget;
            }
        }

        var player = GameObjectResolver.FindPlayerCharacter();
        var relations = GameObjectResolver.GetRelationsComponent(player);
        var dialogueNpc = relations?.GetObjectProperty("InDialogueCharacter")
            ?? player?.GetObjectProperty("InDialogueCharacter");
        if (dialogueNpc != null && dialogueNpc.IsValid && NativeHostBridge.GetObjectClass(dialogueNpc.Address) != 0)
        {
            return dialogueNpc.Address;
        }

        nint cached = Volatile.Read(ref _activeMerchantPtr);
        if (cached != 0 && NativeHostBridge.GetObjectClass(cached) != 0)
        {
            return cached;
        }

        return 0;
    }

    private static nint TryReadMerchantFromObject(UObject obj)
    {
        foreach (string prop in MerchantPropertyCandidates)
        {
            var candidate = obj.GetObjectProperty(prop);
            if (candidate != null && candidate.IsValid && NativeHostBridge.GetObjectClass(candidate.Address) != 0)
            {
                return candidate.Address;
            }
        }

        return 0;
    }

    private static string ResolveMerchantDisplayName(UObject? merchant)
    {
        if (merchant == null || !merchant.IsValid)
        {
            return "Merchant";
        }

        foreach (string nameProp in new[] { "NPCName", "CharacterName", "DisplayName" })
        {
            if (merchant.TryGetStringProperty(nameProp, out string name) &&
                !string.IsNullOrWhiteSpace(name) &&
                !GameObjectResolver.IsRawUninitializedNpcName(name))
            {
                return name;
            }
        }

        string rawName = merchant.GetName();
        return !string.IsNullOrWhiteSpace(rawName) ? rawName : "Merchant";
    }

    private static unsafe string ReadTransactionItemName(UObject ui, UFunctionHookContext ctx)
    {
        foreach (string prop in new[] { "SelectedItemName", "ItemName", "ItemId", "ItemID" })
        {
            if (ui.TryGetStringProperty(prop, out string str) &&
                !string.IsNullOrWhiteSpace(str) &&
                !string.Equals(str, "None", StringComparison.OrdinalIgnoreCase))
            {
                return str;
            }

            if (ui.TryGetProperty<ulong>(prop, out ulong rawFName) && rawFName != 0)
            {
                string resolved = new FName(rawFName).ToString();
                if (!string.IsNullOrWhiteSpace(resolved) &&
                    !string.Equals(resolved, "None", StringComparison.OrdinalIgnoreCase))
                {
                    return resolved;
                }
            }
        }

        if (ctx.UFunction != 0 && ctx.Params != 0)
        {
            foreach (string param in new[] { "ItemId", "ItemID", "ItemName", "RowName" })
            {
                if (NativeHostBridge.TryGetPropertyOffset(ctx.UFunction, param, out int offset, out int size) &&
                    offset >= 0 && size == 8)
                {
                    ulong rawFName = *(ulong*)(ctx.Params + offset);
                    if (rawFName != 0)
                    {
                        string resolved = new FName(rawFName).ToString();
                        if (!string.IsNullOrWhiteSpace(resolved) &&
                            !string.Equals(resolved, "None", StringComparison.OrdinalIgnoreCase))
                        {
                            return resolved;
                        }
                    }
                }
            }
        }

        return string.Empty;
    }

    private static unsafe int ReadTransactionQuantity(UObject ui, UFunctionHookContext ctx)
    {
        foreach (string prop in new[] { "TransactionQuantity", "TradeCount", "SelectedCount", "Count", "Quantity" })
        {
            if (ui.TryGetProperty<int>(prop, out int val) && val > 0 && val <= 100_000)
            {
                return val;
            }
        }

        if (ctx.UFunction != 0 && ctx.Params != 0)
        {
            foreach (string param in new[] { "Count", "Quantity", "Amount", "NumberOfItems" })
            {
                if (NativeHostBridge.TryGetPropertyOffset(ctx.UFunction, param, out int offset, out int size) &&
                    offset >= 0 && size == 4)
                {
                    int val = *(int*)(ctx.Params + offset);
                    if (val > 0 && val <= 100_000)
                    {
                        return val;
                    }
                }
            }
        }

        return 1;
    }

    private static unsafe int ReadTransactionTotalCoins(UObject ui, UFunctionHookContext ctx)
    {
        foreach (string prop in new[] { "TransactionTotalPrice", "TotalPrice", "FinalPrice", "TradePrice", "Price" })
        {
            if (ui.TryGetProperty<int>(prop, out int intVal) && intVal > 0 && intVal <= 10_000_000)
            {
                return intVal;
            }

            if (ui.TryGetProperty<float>(prop, out float floatVal) &&
                !float.IsNaN(floatVal) && !float.IsInfinity(floatVal) &&
                floatVal >= 0.5f && floatVal <= 10_000_000f)
            {
                return (int)MathF.Round(floatVal);
            }
        }

        if (ctx.UFunction != 0 && ctx.Params != 0)
        {
            foreach (string param in new[] { "TotalPrice", "Price", "Coins", "Cost" })
            {
                if (NativeHostBridge.TryGetPropertyOffset(ctx.UFunction, param, out int offset, out int size) &&
                    offset >= 0 && size == 4)
                {
                    float fVal = *(float*)(ctx.Params + offset);
                    int iVal = *(int*)(ctx.Params + offset);
                    if (!float.IsNaN(fVal) && !float.IsInfinity(fVal) && fVal >= 0.5f && fVal <= 10_000_000f)
                    {
                        return (int)MathF.Round(fVal);
                    }

                    if (iVal > 0 && iVal <= 10_000_000)
                    {
                        return iVal;
                    }
                }
            }
        }

        return 0;
    }

    private static unsafe TradeTransactionType ReadTransactionType(UObject ui, UFunctionHookContext ctx)
    {
        if (ctx.UFunction != 0 && ctx.Params != 0)
        {
            foreach (string sellParam in new[] { "IsSelling", "bIsSelling", "Sell", "bSell", "PlayerSells" })
            {
                if (NativeHostBridge.TryGetPropertyOffset(ctx.UFunction, sellParam, out int offset, out int size) &&
                    offset >= 0 && size == 1)
                {
                    return *(byte*)(ctx.Params + offset) != 0
                        ? TradeTransactionType.Sell
                        : TradeTransactionType.Buy;
                }
            }

            foreach (string buyParam in new[] { "IsBuying", "bIsBuying", "Buy", "bBuy", "bPlayerBuys", "PlayerBuys" })
            {
                if (NativeHostBridge.TryGetPropertyOffset(ctx.UFunction, buyParam, out int offset, out int size) &&
                    offset >= 0 && size == 1)
                {
                    return *(byte*)(ctx.Params + offset) != 0
                        ? TradeTransactionType.Buy
                        : TradeTransactionType.Sell;
                }
            }
        }

        if (ui.TryGetProperty<byte>("IsSelling", out byte isSell) ||
            ui.TryGetProperty<byte>("bIsSelling", out isSell))
        {
            return isSell != 0 ? TradeTransactionType.Sell : TradeTransactionType.Buy;
        }

        if (ui.TryGetProperty<byte>("IsBuying", out byte isBuy) ||
            ui.TryGetProperty<byte>("bIsBuying", out isBuy))
        {
            return isBuy != 0 ? TradeTransactionType.Buy : TradeTransactionType.Sell;
        }

        return TradeTransactionType.Buy;
    }

    private void SyncTradeUiPriceMultipliers(UObject widget, nint merchantPtr)
    {
        if (!widget.IsValid || !NativeHostBridge.IsInitialized)
        {
            return;
        }

        var cls = widget.GetClass();
        if (cls == null || !cls.IsValid)
        {
            return;
        }

        var (buyMul, sellMul) = GetEffectivePriceModifier(merchantPtr);
        bool hasActiveModifier = MathF.Abs(buyMul - 1.0f) >= 1e-5f || MathF.Abs(sellMul - 1.0f) >= 1e-5f;

        ApplyUiMultiplierProps(widget, cls, BuyMultiplierUiProps, buyMul, hasActiveModifier);
        ApplyUiMultiplierProps(widget, cls, SellMultiplierUiProps, sellMul, hasActiveModifier);
    }

    private void ApplyUiMultiplierProps(
        UObject widget,
        UClass cls,
        string[] propNames,
        float multiplier,
        bool hasActiveModifier)
    {
        foreach (string prop in propNames)
        {
            if (!cls.TryGetPropertyOffset(prop, out _, out int size) || size != 4)
            {
                continue;
            }

            var key = (widget.Address, prop);
            float baseline;
            bool hadBaseline;
            lock (_gate)
            {
                hadBaseline = _uiMultiplierBaselines.TryGetValue(key, out baseline);
            }

            if (!hasActiveModifier && !hadBaseline)
            {
                continue;
            }

            if (!hadBaseline)
            {
                if (!widget.TryGetProperty<float>(prop, out float current) ||
                    float.IsNaN(current) || float.IsInfinity(current) || current <= 0f)
                {
                    continue;
                }

                baseline = current;
                lock (_gate)
                {
                    _uiMultiplierBaselines[key] = baseline;
                }
            }

            float target = hasActiveModifier ? MathF.Max(0.01f, baseline * multiplier) : baseline;
            widget.TrySetProperty(prop, target);

            if (!hasActiveModifier)
            {
                lock (_gate)
                {
                    _uiMultiplierBaselines.Remove(key);
                }
            }
        }
    }

    private void TryRefreshActiveTradeUi()
    {
        if (_disposed || !NativeHostBridge.IsInitialized)
        {
            return;
        }

        nint traderWidgetPtr = Volatile.Read(ref _activeTradingTraderWidget);
        nint tradingWidgetPtr = Volatile.Read(ref _activeTradingWidget);
        if (traderWidgetPtr == 0 && tradingWidgetPtr == 0)
        {
            return;
        }

        NativeHostBridge.EnqueueGameThreadTask(RefreshTradeUiOnGameThread);
    }

    private void RefreshTradeUiOnGameThread()
    {
        if (_disposed || !NativeHostBridge.IsInitialized)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _refreshingUi, 1, 0) != 0)
        {
            return;
        }

        try
        {
            nint merchantPtr = Volatile.Read(ref _activeMerchantPtr);
            if (merchantPtr != 0 && NativeHostBridge.GetObjectClass(merchantPtr) == 0)
            {
                merchantPtr = 0;
                Volatile.Write(ref _activeMerchantPtr, 0);
            }

            nint traderWidgetPtr = Volatile.Read(ref _activeTradingTraderWidget);
            if (traderWidgetPtr != 0)
            {
                if (NativeHostBridge.GetObjectClass(traderWidgetPtr) == 0)
                {
                    Volatile.Write(ref _activeTradingTraderWidget, 0);
                    PruneWidgetBaselines(traderWidgetPtr);
                }
                else
                {
                    var traderWidget = new UObject(traderWidgetPtr);
                    SyncTradeUiPriceMultipliers(traderWidget, merchantPtr);
                    try
                    {
                        traderWidget.InvokeNoParams("UpdateMagazineTab");
                    }
                    catch
                    {
                        // Ignore widget state transitions during close.
                    }

                    try
                    {
                        traderWidget.InvokeNoParams("UpdateMoneyAndWeight");
                    }
                    catch
                    {
                        // Ignore widget state transitions during close.
                    }
                }
            }

            nint tradingWidgetPtr = Volatile.Read(ref _activeTradingWidget);
            if (tradingWidgetPtr != 0)
            {
                if (NativeHostBridge.GetObjectClass(tradingWidgetPtr) == 0)
                {
                    Volatile.Write(ref _activeTradingWidget, 0);
                    PruneWidgetBaselines(tradingWidgetPtr);
                }
                else
                {
                    SyncTradeUiPriceMultipliers(new UObject(tradingWidgetPtr), merchantPtr);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _refreshingUi, 0);
        }
    }

    private void PruneWidgetBaselines(nint deadWidgetPtr)
    {
        lock (_gate)
        {
            List<(nint, string)>? toRemove = null;
            foreach (var key in _uiMultiplierBaselines.Keys)
            {
                if (key.WidgetPtr == deadWidgetPtr)
                {
                    toRemove ??= new List<(nint, string)>();
                    toRemove.Add(key);
                }
            }

            if (toRemove != null)
            {
                foreach (var key in toRemove)
                {
                    _uiMultiplierBaselines.Remove(key);
                }
            }
        }
    }

    private static PriceCalcFuncLayout GetOrParsePriceCalcLayout(nint fnPtr)
    {
        return PriceCalcLayoutCache.GetOrAdd(fnPtr, static ptr =>
        {
            var props = ReadFunctionMetadataParams(ptr);
            if (props.Count == 0)
            {
                return new PriceCalcFuncLayout(-1, PriceParamKind.Auto, -1, false);
            }

            MetadataParamEntry? priceParam = null;

            // 1. Prefer explicit ReturnValue or TryGetFunctionInfo returnOffset (output param).
            priceParam = props.FirstOrDefault(p =>
                p.Size == 4 && string.Equals(p.Name, "ReturnValue", StringComparison.OrdinalIgnoreCase));

            if (priceParam == null &&
                NativeHostBridge.TryGetFunctionInfo(ptr, out _, out _, out _, out int returnOffset) &&
                returnOffset >= 0)
            {
                priceParam = props.FirstOrDefault(p => p.Offset == returnOffset && p.Size == 4);
            }

            // 2. Next prefer exact output price param names (highest offset first, as UE4 outputs follow inputs).
            priceParam ??= props
                .Where(p => p.Size == 4 &&
                    (string.Equals(p.Name, "PricePerUnit", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(p.Name, "TradePrice", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(p.Name, "FinalPrice", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(p.Name, "Price", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(p => p.Offset)
                .FirstOrDefault();

            // 3. Fallback to any 4-byte param containing "Price" at highest offset.
            priceParam ??= props
                .Where(p => p.Size == 4 && p.Name.Contains("Price", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Offset)
                .FirstOrDefault();

            PriceParamKind priceKind = PriceParamKind.Auto;
            if (priceParam?.Type != null)
            {
                if (priceParam.Type.Contains("Float", StringComparison.OrdinalIgnoreCase) ||
                    priceParam.Type.Contains("Double", StringComparison.OrdinalIgnoreCase))
                {
                    priceKind = PriceParamKind.Float;
                }
                else if (priceParam.Type.Contains("Int", StringComparison.OrdinalIgnoreCase))
                {
                    priceKind = PriceParamKind.Int;
                }
            }

            var (dirOffset, dirTrueMeansSell) = ResolvePriceDirectionParam(props);

            return new PriceCalcFuncLayout(
                priceParam?.Offset ?? -1,
                priceKind,
                dirOffset,
                dirTrueMeansSell);
        });
    }

    /// <summary>
    /// Resolves which bool parameter represents trade direction on <c>CalculateItemTradePricePerUnit</c>.
    /// In Medieval Dynasty 2.7.0.5, <c>IsPlayerOwnerOfItem?</c> (off=56) is <c>true</c> when the player
    /// is selling, whereas <c>IsMarketSelling?</c> (off=57) must be ignored.
    /// </summary>
    internal static (int DirectionOffset, bool DirectionTrueMeansSell) ResolvePriceDirectionParam(
        IReadOnlyList<MetadataParamEntry> props)
    {
        // 1. Exact 2.7.0.5 priority: IsPlayerOwnerOfItem? (true = player sells).
        for (int i = 0; i < props.Count; i++)
        {
            var p = props[i];
            if (p.Size == 1 && p.Name.StartsWith("IsPlayerOwnerOfItem", StringComparison.OrdinalIgnoreCase))
            {
                return (p.Offset, true);
            }
        }

        // 2. Fallback scan, explicitly ignoring IsMarketSelling*.
        for (int i = 0; i < props.Count; i++)
        {
            var p = props[i];
            if (p.Size != 1)
            {
                continue;
            }

            if (p.Name.Contains("IsMarketSelling", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (p.Name.Contains("IsSelling", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("PlayerSells", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("Sell", StringComparison.OrdinalIgnoreCase))
            {
                return (p.Offset, true);
            }

            if (p.Name.Contains("IsBuying", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("PlayerBuys", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("IsTrader", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("Buy", StringComparison.OrdinalIgnoreCase))
            {
                return (p.Offset, false);
            }
        }

        return (-1, false);
    }

    private static List<MetadataParamEntry> ReadFunctionMetadataParams(nint fnPtr)
    {
        var list = new List<MetadataParamEntry>();
        if (fnPtr == 0 || !NativeHostBridge.IsInitialized)
        {
            return list;
        }

        string? json = NativeHostBridge.ExportClassMetadataEx(fnPtr, includeSuper: false)
            ?? NativeHostBridge.ExportClassMetadata(fnPtr);
        if (string.IsNullOrWhiteSpace(json))
        {
            return list;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("properties", out var propsEl) ||
                propsEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var p in propsEl.EnumerateArray())
            {
                string? name = p.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                int offset = p.TryGetProperty("offset", out var oEl) && oEl.TryGetInt32(out int off) ? off : -1;
                int size = p.TryGetProperty("size", out var sEl) && sEl.TryGetInt32(out int sz) ? sz : 0;
                string? type = p.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                list.Add(new MetadataParamEntry(name, offset, size, type));
            }
        }
        catch
        {
            // Ignore malformed metadata JSON.
        }

        return list;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Volatile.Write(ref _activeTradingTraderWidget, 0);
        Volatile.Write(ref _activeTradingWidget, 0);
        Volatile.Write(ref _activeMerchantPtr, 0);

        lock (_gate)
        {
            _uiMultiplierBaselines.Clear();
        }

        foreach (var h in _hooks)
        {
            h.Dispose();
        }

        _hooks.Clear();
    }
}
