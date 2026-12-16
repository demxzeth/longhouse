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
public sealed class NpcInventoryService : INpcInventoryService
{
    private readonly IItemCatalogService _catalog;

    public NpcInventoryService(IItemCatalogService catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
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
            return Array.Empty<InventoryStack>();
        }

        return InventoryService.ReadInventoryStacks(inv!, _catalog);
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
        if (InventoryService.IsCoinRowName(canonical))
        {
            int scaledUnits = InventoryService.ScaleCoinsToInternalUnits(count);
            return InventoryService.TryGiveItemOnComponent(inv!, "Coin", scaledUnits, condition: 100f, freshness: 100f, notify: false)
                || InventoryService.TryGiveItemOnComponent(inv!, "Coins", scaledUnits, condition: 100f, freshness: 100f, notify: false);
        }

        return InventoryService.TryGiveItemOnComponent(inv!, canonical, count, condition: 100f, freshness: 100f, notify: false);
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
        if (InventoryService.IsCoinRowName(canonical))
        {
            int scaledUnits = InventoryService.ScaleCoinsToInternalUnits(count);
            return InventoryService.TryRemoveScaledCoins(inv!, scaledUnits, _catalog, notify: false);
        }

        if (InventoryService.TryFindItemCount(inv!, canonical, _catalog, out int available) && available < count)
        {
            return false;
        }

        return InventoryService.TryTakeItemOnComponent(inv!, canonical, count, notify: false);
    }

    private static bool TryResolveLiveNpcInventory(nint npcActorPtr, out UObject? inv)
    {
        inv = null;
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        var candidate = InventoryService.ResolveInventoryComponent(npc);
        if (!InventoryService.HasLiveInventoryComponent(candidate))
        {
            return false;
        }

        inv = candidate;
        return true;
    }
}
