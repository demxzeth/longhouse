using System.Runtime.InteropServices;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// A stack of items held in an inventory.
/// </summary>
public sealed record InventoryStack(
    string RowName,
    string DisplayName,
    int Count,
    float UnitWeightKg,
    float Condition,
    bool IsEquipped);

/// <summary>
/// Summary of the player's current weight, maximum carry capacity, and overload threshold.
/// </summary>
public sealed record PlayerWeightSummary(
    float CurrentWeightKg,
    float MaxWeightKg,
    float OverloadThresholdKg);

/// <summary>
/// Service for querying and mutating the player's coins, inventory items, carry weight,
/// equipped items, NPC transfers, and village storage deposits.
/// </summary>
public interface IInventoryService
{
    /// <summary>Returns the player's current coin balance in whole coins (0 when offline).</summary>
    int GetPlayerCoins();

    /// <summary>Adds positive <paramref name="amount"/> whole coins to the player's inventory.</summary>
    bool TryAddPlayerCoins(int amount);

    /// <summary>Removes positive <paramref name="amount"/> whole coins if the player has sufficient balance.</summary>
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

    /// <summary>Returns the player's current weight, max weight, and overload threshold in kilograms.</summary>
    PlayerWeightSummary GetPlayerWeightSummary();

    /// <summary>Returns strictly the items currently equipped or slotted by the player (never backpack items).</summary>
    IReadOnlyList<InventoryStack> GetPlayerEquippedItems();

    /// <summary>
    /// Transfers <paramref name="count"/> units of <paramref name="itemRowNameOrAlias"/> between the player and an NPC.
    /// Rolls back the source removal if adding to the destination fails.
    /// </summary>
    bool TryTransferItemBetweenPlayerAndNpc(nint npcActorPtr, string itemRowNameOrAlias, int count, bool playerToNpc);

    /// <summary>Deposits <paramref name="count"/> units of an item into the player's village resource/food storage.</summary>
    bool TryDepositToPlayerVillageStorage(string itemRowNameOrAlias, int count = 1);
}

/// <summary>
/// Default implementation of <see cref="IInventoryService"/>.
/// </summary>
public sealed class InventoryService : IInventoryService
{
    /// <summary>
    /// Medieval Dynasty stores coins internally in tenths of a coin (10 internal units = 1 whole coin).
    /// </summary>
    public const int CoinUnitsPerWholeCoin = 10;

    private static readonly string[] CoinRowNames = { "Coin", "Coins" };
    private static readonly string[] InventoryArrayPropNames = { "Items", "Inventory_New" };
    private static readonly string[] ArmorSlotPropNames =
        { "Head", "Torso", "Body", "Legs", "Hands", "Feet", "Backpack", "Pouch" };

    private readonly IPlayerService _playerService;
    private readonly IItemCatalogService _catalog;

    [StructLayout(LayoutKind.Sequential)]
    private struct UeTArrayRaw
    {
        public nint Data;
        public int Num;
        public int Max;
    }

    public InventoryService(IPlayerService playerService, IItemCatalogService catalog)
    {
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    /// <summary>
    /// Converts whole coins into Medieval Dynasty's internal 1:10 inventory units (returns 0 if &lt;= 0).
    /// </summary>
    public static int ScaleCoinsToInternalUnits(int wholeCoins)
    {
        if (wholeCoins <= 0)
        {
            return 0;
        }

        return checked(wholeCoins * CoinUnitsPerWholeCoin);
    }

    /// <summary>
    /// Converts Medieval Dynasty's internal 1:10 coin units into whole coins.
    /// </summary>
    public static int ScaleInternalUnitsToCoins(int rawUnits)
        => Math.Max(0, rawUnits) / CoinUnitsPerWholeCoin;

    public int GetPlayerCoins()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return 0;
        }

        var inv = GetPlayerInventoryComponent();
        if (inv != null && inv.IsValid)
        {
            foreach (string coinRow in CoinRowNames)
            {
                if (TryFindItemCount(inv, coinRow, _catalog, out int rawUnits) && rawUnits > 0)
                {
                    return ScaleInternalUnitsToCoins(rawUnits);
                }
            }

            if (inv.TryGetProperty<int>("Coins", out int invCoins))
            {
                return Math.Max(0, invCoins);
            }
        }

        var player = _playerService.GetPlayerCharacter();
        if (player != null && player.IsValid && player.TryGetProperty<int>("Coins", out int playerCoins))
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

        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return false;
        }

        int scaledUnits = ScaleCoinsToInternalUnits(amount);
        return TryGiveItemOnComponent(inv, "Coin", scaledUnits, condition: 100f, freshness: 100f, notify: true)
            || TryGiveItemOnComponent(inv, "Coins", scaledUnits, condition: 100f, freshness: 100f, notify: true);
    }

    public bool TryRemovePlayerCoins(int amount)
    {
        if (amount <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return false;
        }

        int scaledUnits = ScaleCoinsToInternalUnits(amount);
        return TryRemoveScaledCoins(inv, scaledUnits, _catalog, notify: true);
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

        return ReadInventoryStacks(inv, _catalog);
    }

    public int GetPlayerItemCount(string itemRowNameOrAlias)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) || !NativeHostBridge.IsInitialized)
        {
            return 0;
        }

        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return 0;
        }

        string trimmed = itemRowNameOrAlias.Trim();
        string canonical = ResolveCanonicalRowName(_catalog, trimmed);

        if (TryFindItemCount(inv, canonical, _catalog, out int count))
        {
            if (count > 0 || string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return count;
            }
        }

        if (!string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase) &&
            TryFindItemCount(inv, trimmed, _catalog, out int aliasCount))
        {
            return aliasCount;
        }

        return 0;
    }

    public bool TryGiveItemToPlayer(string itemRowNameOrAlias, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) || count <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return false;
        }

        string canonical = ResolveCanonicalRowName(_catalog, itemRowNameOrAlias);
        if (IsCoinRowName(canonical))
        {
            int scaledUnits = ScaleCoinsToInternalUnits(count);
            return TryGiveItemOnComponent(inv, "Coin", scaledUnits, condition: 100f, freshness: 100f, notify: true)
                || TryGiveItemOnComponent(inv, "Coins", scaledUnits, condition: 100f, freshness: 100f, notify: true);
        }

        return TryGiveItemOnComponent(inv, canonical, count, condition: 100f, freshness: 100f, notify: true);
    }

    public bool TryTakeItemFromPlayer(string itemRowNameOrAlias, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(itemRowNameOrAlias) || count <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var inv = GetPlayerInventoryComponent();
        if (inv == null || !inv.IsValid)
        {
            return false;
        }

        string canonical = ResolveCanonicalRowName(_catalog, itemRowNameOrAlias);
        if (IsCoinRowName(canonical))
        {
            int scaledUnits = ScaleCoinsToInternalUnits(count);
            return TryRemoveScaledCoins(inv, scaledUnits, _catalog, notify: true);
        }

        return TryTakeItemOnComponent(inv, canonical, count, notify: true);
    }

    public float GetPlayerCurrentWeightKg()
    {
        var inv = GetPlayerInventoryComponent();
        if (inv != null && inv.IsValid)
        {
            if (inv.TryGetProperty<float>("CurrentTotalWeightOfInventory", out float totalWeight))
            {
                return Math.Max(0f, totalWeight);
            }

            if (inv.TryGetProperty<float>("CurrentWeight", out float w))
            {
                return Math.Max(0f, w);
            }
        }

        return Math.Max(0f, _playerService.GetSnapshot()?.CurrentWeightKg ?? 0f);
    }

    public float GetPlayerMaxWeightKg()
    {
        var inv = GetPlayerInventoryComponent();
        if (inv != null && inv.IsValid)
        {
            if (inv.TryGetProperty<float>("FinalOverloadWeight", out float finalOverload))
            {
                return Math.Max(0f, finalOverload);
            }

            if (inv.TryGetProperty<float>("BaseFinalOverloadWeight", out float baseFinalOverload))
            {
                return Math.Max(0f, baseFinalOverload);
            }

            if (inv.TryGetProperty<float>("MaxWeight", out float maxW))
            {
                return Math.Max(0f, maxW);
            }
        }

        return Math.Max(0f, _playerService.GetSnapshot()?.MaxWeightKg ?? 0f);
    }

    public PlayerWeightSummary GetPlayerWeightSummary()
    {
        var inv = GetPlayerInventoryComponent();
        float current = GetPlayerCurrentWeightKg();
        float max = GetPlayerMaxWeightKg();
        float overload = inv != null && inv.IsValid && inv.TryGetProperty<float>("InitialOverloadWeight", out float io)
            ? Math.Max(0f, io)
            : (inv != null && inv.IsValid && inv.TryGetProperty<float>("BaseInitialOverloadWeight", out float bio)
                ? Math.Max(0f, bio)
                : max);

        return new PlayerWeightSummary(current, max, overload);
    }

    public IReadOnlyList<InventoryStack> GetPlayerEquippedItems()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return Array.Empty<InventoryStack>();
        }

        var player = _playerService.GetPlayerCharacter();
        var inv = GetPlayerInventoryComponent();
        if ((player == null || !player.IsValid) && (inv == null || !inv.IsValid))
        {
            return Array.Empty<InventoryStack>();
        }

        var result = new List<InventoryStack>();
        var seenRowNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(InventoryStack stack)
        {
            if (string.IsNullOrWhiteSpace(stack.RowName) ||
                string.Equals(stack.RowName, "None", StringComparison.OrdinalIgnoreCase) ||
                stack.Count <= 0)
            {
                return;
            }

            var normalized = stack.IsEquipped ? stack : stack with { IsEquipped = true };
            if (seenRowNames.Add(normalized.RowName))
            {
                result.Add(normalized);
            }
        }

        // 1. Equipped stacks already flagged on the inventory list (preserves richest metadata).
        IReadOnlyList<InventoryStack> allPlayerItems = inv != null && inv.IsValid
            ? ReadInventoryStacks(inv, _catalog)
            : Array.Empty<InventoryStack>();

        foreach (var stack in allPlayerItems)
        {
            if (stack.IsEquipped)
            {
                AddUnique(stack);
            }
        }

        // 2. Currently held/equipped item via InventoryComponent_C.GetCurrentlyEquippedItem (and property fallback).
        if (inv != null && inv.IsValid)
        {
            CollectFromEquippedFunction(inv, "GetCurrentlyEquippedItem", AddUnique);
            CollectFromObjectPropertyItem(inv, "CurrentlyEquippedItem", AddUnique);
            CollectFromObjectPropertyItem(inv, "EquippedItem", AddUnique);
        }

        if (player != null && player.IsValid)
        {
            CollectFromEquippedFunction(player, "GetCurrentlyEquippedItem", AddUnique);
            CollectFromObjectPropertyItem(player, "CurrentlyEquippedItem", AddUnique);
        }

        // 3. ArmorCharacter / FindArmor.
        if (player != null && player.IsValid)
        {
            CollectArmorItems(player, AddUnique);
            CollectFromEquippedFunction(player, "FindArmor", AddUnique);
        }

        if (inv != null && inv.IsValid)
        {
            CollectArmorItems(inv, AddUnique);
            CollectFromEquippedFunction(inv, "FindArmor", AddUnique);
        }

        // 4. QuickSlots (supports struct arrays, UObject* arrays, or inventory index arrays).
        if (inv != null && inv.IsValid)
        {
            CollectQuickSlots(inv, allPlayerItems, AddUnique);
        }

        if (player != null && player.IsValid)
        {
            CollectQuickSlots(player, allPlayerItems, AddUnique);
        }

        return result;
    }

    public bool TryTransferItemBetweenPlayerAndNpc(nint npcActorPtr, string itemRowNameOrAlias, int count, bool playerToNpc)
    {
        if (!NativeHostBridge.IsInitialized ||
            npcActorPtr == 0 ||
            count <= 0 ||
            string.IsNullOrWhiteSpace(itemRowNameOrAlias))
        {
            return false;
        }

        var playerInv = GetPlayerInventoryComponent();
        var npc = new UObject(npcActorPtr);
        var npcInv = ResolveInventoryComponent(npc);

        if (!HasLiveInventoryComponent(playerInv) || !HasLiveInventoryComponent(npcInv))
        {
            return false;
        }

        string canonical = ResolveCanonicalRowName(_catalog, itemRowNameOrAlias);
        bool isCoin = IsCoinRowName(canonical);
        int transferUnits = isCoin ? ScaleCoinsToInternalUnits(count) : count;
        if (transferUnits <= 0)
        {
            return false;
        }

        UObject sourceInv = playerToNpc ? playerInv! : npcInv!;
        UObject targetInv = playerToNpc ? npcInv! : playerInv!;

        string transferItemId = canonical;
        if (isCoin)
        {
            if (!TryResolveCoinRowForRemoval(sourceInv, transferUnits, _catalog, out transferItemId, out bool balanceKnownInsufficient))
            {
                if (balanceKnownInsufficient)
                {
                    return false;
                }

                transferItemId = "Coin";
            }
        }
        else if (TryFindItemCount(sourceInv, canonical, _catalog, out int availableUnits) && availableUnits < transferUnits)
        {
            return false;
        }

        if (!TryTakeItemOnComponent(sourceInv, transferItemId, transferUnits, notify: true))
        {
            return false;
        }

        bool gave = TryGiveItemOnComponent(targetInv, transferItemId, transferUnits, condition: 100f, freshness: 100f, notify: true);
        if (!gave && isCoin)
        {
            string altCoinId = string.Equals(transferItemId, "Coin", StringComparison.OrdinalIgnoreCase) ? "Coins" : "Coin";
            gave = TryGiveItemOnComponent(targetInv, altCoinId, transferUnits, condition: 100f, freshness: 100f, notify: true);
        }

        if (!gave)
        {
            TryGiveItemOnComponent(sourceInv, transferItemId, transferUnits, condition: 100f, freshness: 100f, notify: false);
            return false;
        }

        return true;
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

        string canonical = ResolveCanonicalRowName(_catalog, itemRowNameOrAlias);
        return storage.InvokeWithFText("AddItemByName", $"{canonical}:{count}");
    }

    internal static UObject? ResolveInventoryComponent(UObject? actor)
    {
        if (actor == null || !actor.IsValid)
        {
            return null;
        }

        return GameObjectResolver.GetInventoryComponent(actor)
            ?? actor.GetObjectProperty("VendorInventory");
    }

    internal static bool HasLiveInventoryComponent(UObject? inv)
    {
        if (inv == null || !inv.IsValid || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var cls = inv.GetClass();
        if (cls == null || !cls.IsValid)
        {
            return false;
        }

        return cls.TryGetPropertyOffset("Inventory_New", out _, out _)
            || cls.TryGetPropertyOffset("CurrentTotalWeightOfInventory", out _, out _)
            || cls.TryGetPropertyOffset("AddItemToInventory_BPI", out _, out _)
            || cls.TryGetPropertyOffset("Items", out _, out _)
            || cls.FindFunction("AddItemToInventory_BPI") != null;
    }

    internal static bool TryFindItemCount(UObject inv, string itemId, IItemCatalogService catalog, out int count)
    {
        count = 0;
        if (inv == null || !inv.IsValid || string.IsNullOrWhiteSpace(itemId) || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        string trimmed = itemId.Trim();
        string canonical = ResolveCanonicalRowName(catalog, trimmed);

        var fn = inv.GetClass()?.FindFunction("FindAllItemsOfID_InInventory");
        if (fn != null && fn.IsValid)
        {
            using var call = UFunctionCall.Create(inv, fn);
            if (call.IsValid)
            {
                call.SetFName("ItemId", canonical)
                    .SetFName("ItemName", canonical);
                if (call.TryInvoke())
                {
                    bool hasFound = fn.TryGetPropertyOffset("Found", out _, out int foundSize) && foundSize == 1;
                    bool foundFlag = !hasFound || (call.TryGetResult<byte>(out byte fb, "Found") && fb != 0);

                    if (TryReadIntParam(fn, call, "Count", out int fnCount) ||
                        TryReadIntParam(fn, call, "TotalCount", out fnCount) ||
                        TryReadIntParam(fn, call, "ItemCount", out fnCount))
                    {
                        count = foundFlag ? Math.Max(0, fnCount) : 0;
                        return true;
                    }

                    if (hasFound && !foundFlag)
                    {
                        count = 0;
                        return true;
                    }
                }
            }
        }

        var stacks = ReadInventoryStacksCore(inv, catalog, out bool wasReadable, forceEquipped: false);
        if (!wasReadable)
        {
            return false;
        }

        int total = 0;
        foreach (var stack in stacks)
        {
            if (string.Equals(stack.RowName, canonical, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stack.RowName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                total += stack.Count;
            }
        }

        count = total;
        return true;
    }

    internal static IReadOnlyList<InventoryStack> ReadInventoryStacks(UObject inv, IItemCatalogService catalog)
        => ReadInventoryStacksCore(inv, catalog, out _, forceEquipped: false);

    internal static bool TryGiveItemOnComponent(
        UObject inv,
        string itemId,
        int count,
        float condition = 100f,
        float freshness = 100f,
        bool notify = true)
    {
        if (inv == null || !inv.IsValid || string.IsNullOrWhiteSpace(itemId) || count <= 0 || !NativeHostBridge.IsInitialized)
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

    internal static bool TryTakeItemOnComponent(UObject inv, string itemId, int count, bool notify = true)
    {
        if (inv == null || !inv.IsValid || string.IsNullOrWhiteSpace(itemId) || count <= 0 || !NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var fn = inv.GetClass()?.FindFunction("RemoveItemFromInventory_ForTransfer");
        if (fn != null && fn.IsValid)
        {
            using var call = UFunctionCall.Create(inv, fn);
            if (call.IsValid)
            {
                call.Set("Count", count)
                    .Set<byte>("ShouldSpawn", 0)
                    .Set<byte>("DisplayNotification", (byte)(notify ? 1 : 0))
                    .Set<byte>("UpdateInventory", 1)
                    .SetFName("ItemName", itemId)
                    .SetFName("ItemId", itemId);
                if (call.TryInvoke())
                {
                    if (TryReadBoolParam(fn, call, "Success", out bool success) ||
                        TryReadBoolParam(fn, call, "ReturnValue", out success))
                    {
                        return success;
                    }

                    return true;
                }
            }
        }

        return inv.InvokeWithFText("RemoveItemByName", $"{itemId}:{count}");
    }

    internal static bool IsCoinRowName(string rowName)
    {
        if (string.IsNullOrWhiteSpace(rowName))
        {
            return false;
        }

        string trimmed = rowName.Trim();
        return string.Equals(trimmed, "Coin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Coins", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveCanonicalRowName(IItemCatalogService catalog, string query)
    {
        var def = catalog.FindByNameOrAlias(query);
        return def?.RowName ?? query.Trim();
    }

    internal static bool TryRemoveScaledCoins(UObject inv, int scaledUnits, IItemCatalogService catalog, bool notify)
    {
        if (scaledUnits <= 0 || inv == null || !inv.IsValid)
        {
            return false;
        }

        if (TryResolveCoinRowForRemoval(inv, scaledUnits, catalog, out string coinRow, out bool balanceKnownInsufficient))
        {
            return TryTakeItemOnComponent(inv, coinRow, scaledUnits, notify);
        }

        if (balanceKnownInsufficient)
        {
            return false;
        }

        return TryTakeItemOnComponent(inv, "Coin", scaledUnits, notify)
            || TryTakeItemOnComponent(inv, "Coins", scaledUnits, notify);
    }

    private static bool TryResolveCoinRowForRemoval(
        UObject inv,
        int requiredScaledUnits,
        IItemCatalogService catalog,
        out string matchedCoinRow,
        out bool balanceKnownInsufficient)
    {
        bool anyReadable = false;
        foreach (string coinRow in CoinRowNames)
        {
            if (TryFindItemCount(inv, coinRow, catalog, out int units))
            {
                anyReadable = true;
                if (units >= requiredScaledUnits)
                {
                    matchedCoinRow = coinRow;
                    balanceKnownInsufficient = false;
                    return true;
                }
            }
        }

        matchedCoinRow = string.Empty;
        balanceKnownInsufficient = anyReadable;
        return false;
    }

    private UObject? GetPlayerInventoryComponent()
        => ResolveInventoryComponent(_playerService.GetPlayerCharacter());

    private static IReadOnlyList<InventoryStack> ReadInventoryStacksCore(
        UObject inv,
        IItemCatalogService catalog,
        out bool wasReadable,
        bool forceEquipped)
    {
        wasReadable = false;
        if (inv == null || !inv.IsValid || !NativeHostBridge.IsInitialized)
        {
            return Array.Empty<InventoryStack>();
        }

        foreach (string propName in InventoryArrayPropNames)
        {
            var stacks = ReadStacksFromArrayProperty(inv, propName, catalog, forceEquipped, out bool propKnown);
            if (propKnown)
            {
                wasReadable = true;
            }

            if (stacks.Count > 0)
            {
                return stacks;
            }
        }

        // Probe GetInventoryItems_BPI if direct array properties were empty or absent.
        var fn = inv.GetClass()?.FindFunction("GetInventoryItems_BPI");
        if (fn != null && fn.IsValid)
        {
            using var call = UFunctionCall.Create(inv, fn);
            if (call.IsValid && call.TryInvoke())
            {
                var fnStacks = ReadStacksFromFunctionArrayParams(
                    fn,
                    call,
                    new[] { "Items", "Inventory", "Inventory_New", "InventoryItems", "ReturnValue" },
                    catalog,
                    forceEquipped,
                    out bool anyParamRead);
                if (anyParamRead)
                {
                    wasReadable = true;
                }

                if (fnStacks.Count > 0)
                {
                    return fnStacks;
                }

                // Some implementations populate backing arrays during GetInventoryItems_BPI.
                foreach (string propName in InventoryArrayPropNames)
                {
                    var refreshed = ReadStacksFromArrayProperty(inv, propName, catalog, forceEquipped, out bool propKnown);
                    if (propKnown)
                    {
                        wasReadable = true;
                    }

                    if (refreshed.Count > 0)
                    {
                        return refreshed;
                    }
                }
            }
        }

        return Array.Empty<InventoryStack>();
    }

    private static List<InventoryStack> ReadStacksFromArrayProperty(
        UObject target,
        string propName,
        IItemCatalogService catalog,
        bool forceEquipped,
        out bool propKnown)
    {
        propKnown = false;
        if (!target.IsValid)
        {
            return new List<InventoryStack>();
        }

        bool hasElemInfo = target.TryGetArrayElementInfo(propName, out int elemSize, out nint innerUStruct);
        if (hasElemInfo && elemSize >= 16)
        {
            int rawCount = target.GetArrayCount(propName);
            if (rawCount < 0)
            {
                return new List<InventoryStack>();
            }

            propKnown = true;
            if (rawCount == 0)
            {
                return new List<InventoryStack>();
            }

            return ReadRawStructArray(target, propName, rawCount, elemSize, innerUStruct, catalog, forceEquipped);
        }

        int objCount = target.GetArrayCount(propName);
        if (objCount < 0)
        {
            return new List<InventoryStack>();
        }

        propKnown = true;
        if (objCount == 0 || (hasElemInfo && elemSize != nint.Size))
        {
            return new List<InventoryStack>();
        }

        var itemObjects = target.GetObjectArray(propName);
        var result = new List<InventoryStack>(itemObjects.Count);
        foreach (var itemObj in itemObjects)
        {
            if (NativeHostBridge.GetObjectClass(itemObj.Address) == 0)
            {
                continue;
            }

            var stack = ReadStackFromUObject(itemObj, catalog, forceEquipped);
            if (stack != null)
            {
                result.Add(stack);
            }
        }

        return result;
    }

    private static List<InventoryStack> ReadRawStructArray(
        UObject target,
        string propName,
        int count,
        int elemSize,
        nint innerUStruct,
        IItemCatalogService catalog,
        bool forceEquipped)
    {
        var result = new List<InventoryStack>();
        if (innerUStruct == 0 || elemSize < 16 || count <= 0)
        {
            return result;
        }

        bool hasId = TryResolveFirstField(
            innerUStruct,
            new[] { "ItemId", "ItemID", "ItemName", "ID", "RowName" },
            out int idOffset,
            out int idSize);
        if (!hasId || (idSize != 8 && idSize != 16))
        {
            return result;
        }

        bool hasCount = TryResolveFirstField(
            innerUStruct,
            new[] { "Count", "Amount", "Quantity", "StackSize" },
            out int countOffset,
            out int countSize) && countSize == 4;

        bool hasCondition = TryResolveFirstField(
            innerUStruct,
            new[] { "Condition", "CurrentHP", "Durability", "HP" },
            out int condOffset,
            out int condSize) && condSize == 4;

        bool hasEquipped = TryResolveFirstField(
            innerUStruct,
            new[] { "bIsEquipped", "IsEquipped", "Equipped" },
            out int eqOffset,
            out int eqSize) && eqSize == 1;

        byte[] buffer = new byte[elemSize];
        for (int i = 0; i < count; i++)
        {
            if (!target.TryReadArrayElementRaw(propName, i, buffer))
            {
                continue;
            }

            string rowName = ReadStructItemId(buffer, idOffset, idSize);
            if (string.IsNullOrWhiteSpace(rowName) ||
                string.Equals(rowName, "None", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int stackCount = hasCount && countOffset >= 0 && countOffset + 4 <= elemSize
                ? Math.Max(0, MemoryMarshal.Read<int>(buffer.AsSpan(countOffset, 4)))
                : 1;
            if (stackCount <= 0)
            {
                continue;
            }

            float cond = hasCondition && condOffset >= 0 && condOffset + 4 <= elemSize
                ? MemoryMarshal.Read<float>(buffer.AsSpan(condOffset, 4))
                : 100f;

            bool equipped = forceEquipped || (hasEquipped && eqOffset >= 0 && eqOffset < elemSize && buffer[eqOffset] != 0);
            result.Add(BuildStackFromRowName(rowName, stackCount, cond, equipped, catalog));
        }

        return result;
    }

    private static string ReadStructItemId(byte[] buffer, int offset, int size)
    {
        if (offset < 0 || offset + size > buffer.Length)
        {
            return string.Empty;
        }

        if (size == 8)
        {
            ulong rawFName = MemoryMarshal.Read<ulong>(buffer.AsSpan(offset, 8));
            return rawFName != 0 ? new FName(rawFName).ToString() : string.Empty;
        }

        if (size == 16)
        {
            // FDataTableRowHandle: UDataTable* (8B) + FName RowName (8B)
            nint firstPtr = MemoryMarshal.Read<nint>(buffer.AsSpan(offset, 8));
            if (firstPtr != 0 && NativeHostBridge.GetObjectClass(firstPtr) != 0)
            {
                ulong rowFName = MemoryMarshal.Read<ulong>(buffer.AsSpan(offset + 8, 8));
                return rowFName != 0 ? new FName(rowFName).ToString() : string.Empty;
            }

            // FString: wchar_t* Data (8B) + int Num (4B) + int Max (4B)
            int num = MemoryMarshal.Read<int>(buffer.AsSpan(offset + 8, 4));
            int max = MemoryMarshal.Read<int>(buffer.AsSpan(offset + 12, 4));
            if (firstPtr > 0x10000 && num > 1 && num <= max && max < 1024)
            {
                return Marshal.PtrToStringUni(firstPtr, num - 1) ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static InventoryStack? ReadStackFromUObject(UObject itemObj, IItemCatalogService catalog, bool forceEquipped)
    {
        if (!itemObj.IsValid)
        {
            return null;
        }

        string rowName = string.Empty;
        if (itemObj.TryGetStringProperty("ItemId", out var strId) && !string.IsNullOrEmpty(strId))
        {
            rowName = strId;
        }
        else if (itemObj.TryGetStringProperty("ItemName", out var strName) && !string.IsNullOrEmpty(strName))
        {
            rowName = strName;
        }
        else if (itemObj.TryGetProperty<ulong>("ItemId", out ulong fnId) && fnId != 0)
        {
            rowName = new FName(fnId).ToString();
        }
        else if (itemObj.TryGetProperty<ulong>("ItemName", out ulong fnName) && fnName != 0)
        {
            rowName = new FName(fnName).ToString();
        }
        else
        {
            rowName = itemObj.GetName();
        }

        if (string.IsNullOrWhiteSpace(rowName) || string.Equals(rowName, "None", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int count = itemObj.TryGetProperty<int>("Count", out int c)
            ? Math.Max(0, c)
            : (itemObj.TryGetProperty<int>("Amount", out int amt) ? Math.Max(0, amt) : 1);
        float cond = itemObj.TryGetProperty<float>("Condition", out float hp)
            ? hp
            : (itemObj.TryGetProperty<float>("CurrentHP", out float chp) ? chp : 100f);
        bool equipped = forceEquipped
            || (itemObj.TryGetProperty<byte>("bIsEquipped", out byte eq) && eq != 0)
            || (itemObj.TryGetProperty<byte>("IsEquipped", out byte eq2) && eq2 != 0);

        return BuildStackFromRowName(rowName, count, cond, equipped, catalog);
    }

    private static InventoryStack BuildStackFromRowName(
        string rowName,
        int count,
        float condition,
        bool equipped,
        IItemCatalogService catalog)
    {
        var def = catalog.FindByNameOrAlias(rowName);
        return new InventoryStack(
            RowName: def?.RowName ?? rowName,
            DisplayName: def?.DisplayName ?? rowName,
            Count: count,
            UnitWeightKg: def?.WeightKg ?? 0f,
            Condition: condition,
            IsEquipped: equipped);
    }

    private static unsafe List<InventoryStack> ReadStacksFromFunctionArrayParams(
        UFunction fn,
        UFunctionCall call,
        string[] paramNames,
        IItemCatalogService catalog,
        bool forceEquipped,
        out bool anyParamRead)
    {
        anyParamRead = false;
        var result = new List<InventoryStack>();

        foreach (string paramName in paramNames)
        {
            if (!fn.TryGetPropertyOffset(paramName, out _, out int elemSize) || elemSize != 16)
            {
                continue;
            }

            if (!call.TryGetResult<UeTArrayRaw>(out var rawArr, paramName))
            {
                continue;
            }

            anyParamRead = true;
            if (rawArr.Data <= 0x10000 || rawArr.Num <= 0 || rawArr.Num > 10_000)
            {
                continue;
            }

            nint firstPtr = *(nint*)rawArr.Data;
            if (firstPtr <= 0x10000 || NativeHostBridge.GetObjectClass(firstPtr) == 0)
            {
                continue;
            }

            for (int i = 0; i < rawArr.Num; i++)
            {
                nint elemPtr = *(nint*)(rawArr.Data + i * nint.Size);
                if (elemPtr <= 0x10000 || NativeHostBridge.GetObjectClass(elemPtr) == 0)
                {
                    continue;
                }

                var stack = ReadStackFromUObject(new UObject(elemPtr), catalog, forceEquipped);
                if (stack != null)
                {
                    result.Add(stack);
                }
            }

            if (result.Count > 0)
            {
                return result;
            }
        }

        return result;
    }

    private void CollectFromEquippedFunction(UObject target, string functionName, Action<InventoryStack> addUnique)
    {
        var fn = target.GetClass()?.FindFunction(functionName);
        if (fn == null || !fn.IsValid)
        {
            return;
        }

        using var call = UFunctionCall.Create(target, fn);
        if (!call.IsValid || !call.TryInvoke())
        {
            return;
        }

        if ((TryReadBoolParam(fn, call, "IsValid", out bool isValidFlag) && !isValidFlag) ||
            (TryReadBoolParam(fn, call, "Success", out bool successFlag) && !successFlag))
        {
            return;
        }

        foreach (string objParam in new[] { "ReturnValue", "EquippedItem", "Item", "ItemObj", "Armor" })
        {
            if (fn.TryGetPropertyOffset(objParam, out _, out int size) &&
                size == nint.Size &&
                call.TryGetResult<nint>(out nint objPtr, objParam) &&
                objPtr > 0x10000 &&
                NativeHostBridge.GetObjectClass(objPtr) != 0)
            {
                var stack = ReadStackFromUObject(new UObject(objPtr), _catalog, forceEquipped: true);
                if (stack != null)
                {
                    addUnique(stack);
                }
            }
        }

        foreach (string nameParam in new[] { "ItemId", "ItemName", "RowName", "EquippedItemId" })
        {
            if (fn.TryGetPropertyOffset(nameParam, out _, out int size) &&
                size == 8 &&
                call.TryGetResult<ulong>(out ulong rawName, nameParam) &&
                rawName != 0)
            {
                string rowName = new FName(rawName).ToString();
                if (!string.IsNullOrWhiteSpace(rowName) &&
                    !string.Equals(rowName, "None", StringComparison.OrdinalIgnoreCase))
                {
                    addUnique(BuildStackFromRowName(rowName, 1, 100f, equipped: true, _catalog));
                }
            }
        }

        var arrayStacks = ReadStacksFromFunctionArrayParams(
            fn,
            call,
            new[] { "Armor", "ArmorItems", "EquippedArmor", "Items", "ReturnValue" },
            _catalog,
            forceEquipped: true,
            out _);
        foreach (var stack in arrayStacks)
        {
            addUnique(stack);
        }
    }

    private void CollectFromObjectPropertyItem(UObject target, string propName, Action<InventoryStack> addUnique)
    {
        var obj = target.GetObjectProperty(propName);
        if (obj == null || !obj.IsValid || NativeHostBridge.GetObjectClass(obj.Address) == 0)
        {
            return;
        }

        var stack = ReadStackFromUObject(obj, _catalog, forceEquipped: true);
        if (stack != null)
        {
            addUnique(stack);
        }
    }

    private void CollectArmorItems(UObject target, Action<InventoryStack> addUnique)
    {
        foreach (var arrStack in ReadStacksFromArrayProperty(target, "ArmorCharacter", _catalog, forceEquipped: true, out _))
        {
            addUnique(arrStack);
        }

        var armorComp = target.GetObjectProperty("ArmorCharacter");
        if (armorComp == null || !armorComp.IsValid || NativeHostBridge.GetObjectClass(armorComp.Address) == 0)
        {
            return;
        }

        foreach (string armorProp in new[] { "Items", "Inventory_New", "EquippedArmor", "ArmorSlots" })
        {
            foreach (var stack in ReadStacksFromArrayProperty(armorComp, armorProp, _catalog, forceEquipped: true, out _))
            {
                addUnique(stack);
            }
        }

        foreach (string slotProp in ArmorSlotPropNames)
        {
            CollectFromObjectPropertyItem(armorComp, slotProp, addUnique);
            if (armorComp.TryGetProperty<ulong>(slotProp, out ulong slotFName) && slotFName != 0)
            {
                string rowName = new FName(slotFName).ToString();
                if (!string.IsNullOrWhiteSpace(rowName) &&
                    !string.Equals(rowName, "None", StringComparison.OrdinalIgnoreCase))
                {
                    addUnique(BuildStackFromRowName(rowName, 1, 100f, equipped: true, _catalog));
                }
            }
        }
    }

    private void CollectQuickSlots(
        UObject target,
        IReadOnlyList<InventoryStack> allPlayerItems,
        Action<InventoryStack> addUnique)
    {
        bool hasElemInfo = target.TryGetArrayElementInfo("QuickSlots", out int elemSize, out _);
        int count = target.GetArrayCount("QuickSlots");
        if (count <= 0)
        {
            return;
        }

        if (hasElemInfo && elemSize == 4)
        {
            Span<byte> buf = stackalloc byte[4];
            for (int i = 0; i < count; i++)
            {
                if (!target.TryReadArrayElementRaw("QuickSlots", i, buf))
                {
                    continue;
                }

                int idx = MemoryMarshal.Read<int>(buf);
                if (idx >= 0 && idx < allPlayerItems.Count)
                {
                    addUnique(allPlayerItems[idx] with { IsEquipped = true });
                }
            }

            return;
        }

        foreach (var stack in ReadStacksFromArrayProperty(target, "QuickSlots", _catalog, forceEquipped: true, out _))
        {
            addUnique(stack);
        }
    }

    private static bool TryResolveFirstField(nint ustruct, string[] candidateNames, out int offset, out int elementSize)
    {
        foreach (string name in candidateNames)
        {
            if (NativeHostBridge.TryGetPropertyOffset(ustruct, name, out offset, out elementSize))
            {
                return true;
            }
        }

        offset = 0;
        elementSize = 0;
        return false;
    }

    private static bool TryReadIntParam(UFunction fn, UFunctionCall call, string paramName, out int value)
    {
        if (fn.TryGetPropertyOffset(paramName, out _, out int size) && size == 4)
        {
            return call.TryGetResult(out value, paramName);
        }

        value = 0;
        return false;
    }

    private static bool TryReadBoolParam(UFunction fn, UFunctionCall call, string paramName, out bool value)
    {
        if (fn.TryGetPropertyOffset(paramName, out _, out int size) && size == 1 &&
            call.TryGetResult<byte>(out byte raw, paramName))
        {
            value = raw != 0;
            return true;
        }

        value = false;
        return false;
    }
}
