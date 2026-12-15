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

    private readonly object _gate = new();
    private readonly List<PriceModifierEntry> _modifiers = new();
    private readonly IEventBus? _eventBus;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private long _nextModifierId;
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
        }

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
        lock (_gate)
        {
            for (int i = _modifiers.Count - 1; i >= 0; i--)
            {
                if (_modifiers[i].Id == id)
                {
                    _modifiers.RemoveAt(i);
                    break;
                }
            }
        }
    }

    private void TryRegisterTradeHooks(UFunctionHookRegistry hooks)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.TradeService",
                "Function /Game/Blueprints/UI/Trade/UI_Trade.UI_Trade_C:BuyItem",
                UFunctionHookPhase.Postfix,
                ctx => OnTradeHook(ctx, TradeTransactionType.Buy)));

            _hooks.Add(hooks.Register(
                "Longhouse.Game.TradeService",
                "Function /Game/Blueprints/UI/Trade/UI_Trade.UI_Trade_C:SellItem",
                UFunctionHookPhase.Postfix,
                ctx => OnTradeHook(ctx, TradeTransactionType.Sell)));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Trade hooks not attached: {ex.Message}");
        }
    }

    private void OnTradeHook(UFunctionHookContext ctx, TradeTransactionType type)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        var ui = new UObject(ctx.UObject);
        var merchant = ui.GetObjectProperty("NPCReference") ?? ui.GetObjectProperty("MerchantReference");
        string merchantName = merchant != null
            ? (merchant.TryGetStringProperty("NPCName", out var n) && !string.IsNullOrEmpty(n) ? n : merchant.GetName())
            : "Merchant";

        string itemName = ui.TryGetStringProperty("SelectedItemName", out var item) ? item : string.Empty;
        ui.TryGetProperty<int>("TransactionQuantity", out int qty);
        ui.TryGetProperty<int>("TransactionTotalPrice", out int total);

        NotifyTransactionCompleted(new TradeTransactionEvent(
            merchant?.Address ?? 0,
            merchantName,
            itemName,
            Math.Max(1, qty),
            Math.Max(0, total),
            type));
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
