using System.Collections.Concurrent;
using Longhouse.Butter;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Service for inspecting and mutating live NPC inventories and coin balances.
/// </summary>
public interface INpcInventoryService
{
    /// <summary>Returns <c>true</c> if the specified NPC actor exposes a live inventory component.</summary>
    bool HasInventoryComponent(nint npcActorPtr);

    /// <summary>Returns the NPC's current coin balance in whole coins (0 if offline or without an inventory).</summary>
    int GetNpcCoins(nint npcActorPtr);

    /// <summary>Returns all item stacks held in the NPC's inventory.</summary>
    IReadOnlyList<InventoryStack> GetNpcItems(nint npcActorPtr);

    /// <summary>Adds <paramref name="count"/> units of an item (scaling whole coins 1:10) to the NPC's inventory.</summary>
    bool TryAddNpcItem(nint npcActorPtr, string itemRowNameOrAlias, int count);

    /// <summary>Removes <paramref name="count"/> units of an item (scaling whole coins 1:10) from the NPC's inventory.</summary>
    bool TryRemoveNpcItem(nint npcActorPtr, string itemRowNameOrAlias, int count);
}

/// <summary>
/// Default implementation of <see cref="INpcInventoryService"/> delegating to shared
/// <see cref="InventoryService"/> inventory helpers.
/// </summary>
public sealed class NpcInventoryService : INpcInventoryService, IDisposable
{
    private static readonly TimeSpan ComponentCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ItemsCacheTtl = TimeSpan.FromSeconds(3);

    internal static event Action<nint>? ActorInventoryMutated;

    private readonly IItemCatalogService _catalog;
    private readonly ConcurrentDictionary<nint, (nint InvPtr, bool HasInventory, DateTime CheckedUtc)> _componentCache = new();
    private readonly ConcurrentDictionary<nint, (IReadOnlyList<InventoryStack> Items, DateTime CachedUtc)> _itemsCache = new();
    private readonly List<IDisposable> _subscriptions = new();
    private long _cacheGeneration;
    private int _disposed;

    public NpcInventoryService(IItemCatalogService catalog, IEventBus? eventBus = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        ActorInventoryMutated += OnActorInventoryMutated;

        if (eventBus != null)
        {
            _subscriptions.Add(eventBus.Subscribe<SaveLoadedEvent>(_ => InvalidateNpcCache(0)));
            _subscriptions.Add(eventBus.Subscribe<NewCampaignStartedEvent>(_ => InvalidateNpcCache(0)));
        }
    }

    internal static void NotifyActorInventoryMutated(nint npcActorPtr)
        => ActorInventoryMutated?.Invoke(npcActorPtr);

    /// <summary>
    /// Invalidates cached component/item snapshots for <paramref name="npcActorPtr"/>,
    /// or all cached NPC entries when <paramref name="npcActorPtr"/> is <c>0</c>.
    /// </summary>
    public void InvalidateNpcCache(nint npcActorPtr = 0)
    {
        Interlocked.Increment(ref _cacheGeneration);
        if (npcActorPtr == 0)
        {
            _itemsCache.Clear();
            _componentCache.Clear();
            return;
        }

        _itemsCache.TryRemove(npcActorPtr, out _);
        _componentCache.TryRemove(npcActorPtr, out _);
    }

    public bool HasInventoryComponent(nint npcActorPtr)
        => TryResolveLiveNpcInventory(npcActorPtr, out _);

    public int GetNpcCoins(nint npcActorPtr)
    {
        if (!TryResolveLiveNpcInventory(npcActorPtr, out var inv))
        {
            return 0;
        }

        if (InventoryService.TryFindItemCount(inv!, "Coin", _catalog, out int coinUnits) && coinUnits > 0)
        {
            return InventoryService.ScaleInternalUnitsToCoins(coinUnits);
        }

        if (InventoryService.TryFindItemCount(inv!, "Coins", _catalog, out int coinsUnits) && coinsUnits > 0)
        {
            return InventoryService.ScaleInternalUnitsToCoins(coinsUnits);
        }

        return 0;
    }

    public IReadOnlyList<InventoryStack> GetNpcItems(nint npcActorPtr)
    {
        if (!TryResolveLiveNpcInventory(npcActorPtr, out var inv))
        {
            _itemsCache.TryRemove(npcActorPtr, out _);
            return Array.Empty<InventoryStack>();
        }

        DateTime now = DateTime.UtcNow;
        if (_itemsCache.TryGetValue(npcActorPtr, out var cached) &&
            (now - cached.CachedUtc) < ItemsCacheTtl)
        {
            return cached.Items;
        }

        long generation = Interlocked.Read(ref _cacheGeneration);
        var items = InventoryService.ReadInventoryStacks(inv!, _catalog);
        IReadOnlyList<InventoryStack> snapshot = items is InventoryStack[] arr ? arr : items.ToArray();

        if (Interlocked.Read(ref _cacheGeneration) == generation)
        {
            _itemsCache[npcActorPtr] = (snapshot, DateTime.UtcNow);
        }

        return snapshot;
    }

    public bool TryAddNpcItem(nint npcActorPtr, string itemRowNameOrAlias, int count)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) ||
            count <= 0 ||
            !TryResolveLiveNpcInventory(npcActorPtr, out var inv))
        {
            return false;
        }

        string canonical = InventoryService.ResolveCanonicalRowName(_catalog, itemRowNameOrAlias);
        bool succeeded;
        if (InventoryService.IsCoinRowName(canonical))
        {
            int scaledUnits = InventoryService.ScaleCoinsToInternalUnits(count);
            succeeded = InventoryService.TryGiveItemOnComponent(inv!, "Coin", scaledUnits, condition: 100f, freshness: 100f, notify: false)
                || InventoryService.TryGiveItemOnComponent(inv!, "Coins", scaledUnits, condition: 100f, freshness: 100f, notify: false);
        }
        else
        {
            succeeded = InventoryService.TryGiveItemOnComponent(inv!, canonical, count, condition: 100f, freshness: 100f, notify: false);
        }

        if (succeeded)
        {
            InvalidateNpcCache(npcActorPtr);
        }

        return succeeded;
    }

    public bool TryRemoveNpcItem(nint npcActorPtr, string itemRowNameOrAlias, int count)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) ||
            count <= 0 ||
            !TryResolveLiveNpcInventory(npcActorPtr, out var inv))
        {
            return false;
        }

        string canonical = InventoryService.ResolveCanonicalRowName(_catalog, itemRowNameOrAlias);
        bool succeeded;
        if (InventoryService.IsCoinRowName(canonical))
        {
            int scaledUnits = InventoryService.ScaleCoinsToInternalUnits(count);
            succeeded = InventoryService.TryRemoveScaledCoins(inv!, scaledUnits, _catalog, notify: false);
        }
        else if (InventoryService.TryFindItemCount(inv!, canonical, _catalog, out int available) && available < count)
        {
            return false;
        }
        else
        {
            succeeded = InventoryService.TryTakeItemOnComponent(inv!, canonical, count, notify: false);
        }

        if (succeeded)
        {
            InvalidateNpcCache(npcActorPtr);
        }

        return succeeded;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ActorInventoryMutated -= OnActorInventoryMutated;
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }

        _subscriptions.Clear();
        InvalidateNpcCache(0);
    }

    private void OnActorInventoryMutated(nint npcActorPtr)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            InvalidateNpcCache(npcActorPtr);
        }
    }

    private bool TryResolveLiveNpcInventory(nint npcActorPtr, out UObject? inv)
    {
        inv = null;
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        if (_componentCache.TryGetValue(npcActorPtr, out var cached) &&
            (now - cached.CheckedUtc) < ComponentCacheTtl)
        {
            if (!cached.HasInventory)
            {
                return false;
            }

            if (cached.InvPtr != 0 &&
                NativeHostBridge.GetObjectClass(npcActorPtr) != 0 &&
                NativeHostBridge.GetObjectClass(cached.InvPtr) != 0)
            {
                inv = new UObject(cached.InvPtr);
                return true;
            }
        }

        long generation = Interlocked.Read(ref _cacheGeneration);
        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid || NativeHostBridge.GetObjectClass(npcActorPtr) == 0)
        {
            _componentCache.TryRemove(npcActorPtr, out _);
            _itemsCache.TryRemove(npcActorPtr, out _);
            return false;
        }

        var candidate = InventoryService.ResolveInventoryComponent(npc);
        bool hasInventory = InventoryService.HasLiveInventoryComponent(candidate);
        nint invPtr = hasInventory && candidate != null ? candidate.Address : 0;

        if (Interlocked.Read(ref _cacheGeneration) == generation)
        {
            _componentCache[npcActorPtr] = (invPtr, hasInventory, DateTime.UtcNow);
        }

        if (!hasInventory || invPtr == 0)
        {
            return false;
        }

        inv = candidate;
        return true;
    }
}
