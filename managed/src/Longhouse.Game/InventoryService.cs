using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// A stack of items held in the player's inventory.
/// </summary>
public sealed record InventoryStack(
    string RowName,
    string DisplayName,
    int Count,
    float UnitWeightKg,
    float Condition,
    bool IsEquipped);

/// <summary>
/// Service for querying and mutating the player's coins, inventory items, carry weight, and village storage deposits.
/// </summary>
public interface IInventoryService
{
    /// <summary>Returns the player's current coin balance (0 when offline).</summary>
    int GetPlayerCoins();

    /// <summary>Adds positive <paramref name="amount"/> coins to the player's inventory.</summary>
    bool TryAddPlayerCoins(int amount);

    /// <summary>Removes positive <paramref name="amount"/> coins if the player has sufficient balance.</summary>
    bool TryRemovePlayerCoins(int amount);

    /// <summary>Returns a snapshot of all item stacks in the player's inventory.</summary>
    IReadOnlyList<InventoryStack> GetPlayerItems();

    /// <summary>Returns the total quantity of an item (by row name or alias) held by the player.</summary>
    int GetPlayerItemCount(string itemRowNameOrAlias);

    /// <summary>Grants <paramref name="count"/> units of an item to the player.</summary>
    bool TryGiveItemToPlayer(string itemRowNameOrAlias, int count = 1);

    /// <summary>Removes <paramref name="count"/> units of an item from the player's inventory.</summary>
    bool TryTakeItemFromPlayer(string itemRowNameOrAlias, int count = 1);

    /// <summary>Returns the player's current carried weight in kilograms.</summary>
    float GetPlayerCurrentWeightKg();

    /// <summary>Returns the player's maximum carry weight in kilograms.</summary>
    float GetPlayerMaxWeightKg();

    /// <summary>Deposits <paramref name="count"/> units of an item into the player's village resource/food storage.</summary>
    bool TryDepositToPlayerVillageStorage(string itemRowNameOrAlias, int count = 1);
}

/// <summary>
/// Default implementation of <see cref="IInventoryService"/>.
/// </summary>
public sealed class InventoryService : IInventoryService
{
    private readonly IPlayerService _playerService;
    private readonly IItemCatalogService _catalog;

    public InventoryService(IPlayerService playerService, IItemCatalogService catalog)
    {
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public int GetPlayerCoins()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return 0;
        }

        int coinCount = GetPlayerItemCount("Coin");
        if (coinCount > 0)
        {
            return coinCount;
        }

        int coinsFallbackCount = GetPlayerItemCount("Coins");
        if (coinsFallbackCount > 0)
        {
            return coinsFallbackCount;
        }

        var inv = GetPlayerInventoryComponent();
        if (inv != null && inv.TryGetProperty<int>("Coins", out int invCoins))
        {
            return Math.Max(0, invCoins);
        }

        var player = _playerService.GetPlayerCharacter();
        if (player != null && player.TryGetProperty<int>("Coins", out int playerCoins))
        {
            return Math.Max(0, playerCoins);
        }

        return 0;
    }

    public bool TryAddPlayerCoins(int amount)
    {
        if (amount <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        return TryGiveItemToPlayer("Coin", amount)
            || TryGiveItemCore("Coins", amount, condition: 100f, freshness: 100f, notify: true);
    }

    public bool TryRemovePlayerCoins(int amount)
    {
        if (amount <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        return TryTakeItemFromPlayer("Coin", amount)
            || TryTakeItemCore("Coins", amount, notify: true);
    }

    public IReadOnlyList<InventoryStack> GetPlayerItems()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return Array.Empty<InventoryStack>();
        }

        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return Array.Empty<InventoryStack>();
        }

        var itemObjects = inv.GetObjectArray("Items");
        if (itemObjects.Count == 0)
        {
            return Array.Empty<InventoryStack>();
        }

        var result = new List<InventoryStack>(itemObjects.Count);
        foreach (var itemObj in itemObjects)
        {
            string rowName = itemObj.TryGetStringProperty("ItemId", out var id) && !string.IsNullOrEmpty(id)
                ? id
                : itemObj.GetName();
            var def = _catalog.FindByNameOrAlias(rowName);
            int count = itemObj.TryGetProperty<int>("Count", out int c) ? Math.Max(0, c) : 1;
            float cond = itemObj.TryGetProperty<float>("Condition", out float hp) ? hp : 100f;
            bool equipped = itemObj.TryGetProperty<byte>("bIsEquipped", out byte eq) && eq != 0;

            result.Add(new InventoryStack(
                RowName: def?.RowName ?? rowName,
                DisplayName: def?.DisplayName ?? rowName,
                Count: count,
                UnitWeightKg: def?.WeightKg ?? 0f,
                Condition: cond,
                IsEquipped: equipped));
        }

        return result;
    }

    public int GetPlayerItemCount(string itemRowNameOrAlias)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias))
        {
            return 0;
        }

        string trimmed = itemRowNameOrAlias.Trim();
        string canonical = ResolveCanonicalRowName(trimmed);

        int total = 0;
        foreach (var stack in GetPlayerItems())
        {
            if (string.Equals(stack.RowName, canonical, StringComparison.OrdinalIgnoreCase)
                || string.Equals(stack.RowName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                total += stack.Count;
            }
        }

        return total;
    }

    public bool TryGiveItemToPlayer(string itemRowNameOrAlias, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) || count <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        string canonical = ResolveCanonicalRowName(itemRowNameOrAlias);
        return TryGiveItemCore(canonical, count, condition: 100f, freshness: 100f, notify: true);
    }

    public bool TryTakeItemFromPlayer(string itemRowNameOrAlias, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) || count <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        string canonical = ResolveCanonicalRowName(itemRowNameOrAlias);
        return TryTakeItemCore(canonical, count, notify: true);
    }

    private bool TryGiveItemCore(string itemId, int count, float condition, float freshness, bool notify)
    {
        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return false;
        }

        using (var call = UFunctionCall.Create(inv, "AddItemToInventory_BPI"))
        {
            if (call.IsValid)
            {
                call.SetFName("ItemId", itemId)
                    .Set("Count", count)
                    .Set<byte>("PassCondition", 1)
                    .Set("CurrentHP", condition)
                    .Set("MaxHP", 100f)
                    .Set("Freshness", freshness)
                    .Set<byte>("DisplayNotification", (byte)(notify ? 1 : 0))
                    .Set<byte>("UpdateInventory", 1)
                    .Set<byte>("CountAsPickUp", 1);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return inv.InvokeWithFText("AddItemByName", $"{itemId}:{count}");
    }

    private bool TryTakeItemCore(string itemId, int count, bool notify)
    {
        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return false;
        }

        using (var call = UFunctionCall.Create(inv, "RemoveItemFromInventory_ForTransfer"))
        {
            if (call.IsValid)
            {
                call.Set("Count", count)
                    .Set<byte>("ShouldSpawn", 0)
                    .Set<byte>("DisplayNotification", (byte)(notify ? 1 : 0))
                    .Set<byte>("UpdateInventory", 1)
                    .SetFName("ItemName", itemId);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return inv.InvokeWithFText("RemoveItemByName", $"{itemId}:{count}");
    }

    public float GetPlayerCurrentWeightKg()
    {
        var inv = GetPlayerInventoryComponent();
        if (inv != null && inv.TryGetProperty<float>("CurrentWeight", out float w))
        {
            return Math.Max(0f, w);
        }

        return _playerService.GetSnapshot()?.CurrentWeightKg ?? 0f;
    }

    public float GetPlayerMaxWeightKg()
    {
        var inv = GetPlayerInventoryComponent();
        if (inv != null && inv.TryGetProperty<float>("MaxWeight", out float maxW))
        {
            return Math.Max(0f, maxW);
        }

        return _playerService.GetSnapshot()?.MaxWeightKg ?? 0f;
    }

    public bool TryDepositToPlayerVillageStorage(string itemRowNameOrAlias, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) || count <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var villageMgr = GameObjectResolver.FindVillageManager();
        if (villageMgr == null || !villageMgr.IsValid)
        {
            return false;
        }

        var storage = villageMgr.GetObjectProperty("ResourceStorageInventory")
            ?? villageMgr.GetObjectProperty("StorageInventory");
        if (storage == null || !storage.IsValid)
        {
            return false;
        }

        string canonical = ResolveCanonicalRowName(itemRowNameOrAlias);
        return storage.InvokeWithFText("AddItemByName", $"{canonical}:{count}");
    }

    private UObject? GetPlayerInventoryComponent()
    {
        var player = _playerService.GetPlayerCharacter();
        if (player == null || !player.IsValid)
        {
            return null;
        }

        return player.GetObjectProperty("InventoryComponent")
            ?? player.GetObjectProperty("BP_InventoryComponent")
            ?? player.GetObjectProperty("Inventory");
    }

    private string ResolveCanonicalRowName(string query)
    {
        var def = _catalog.FindByNameOrAlias(query);
        return def?.RowName ?? query.Trim();
    }
}
