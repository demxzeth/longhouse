using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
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
/// Summary of the player's current weight, maximum carry capacity, overload threshold, and coin balance.
/// </summary>
public sealed record PlayerWeightAndCoins(
    float CurrentWeightKg,
    float MaxWeightKg,
    float OverloadThresholdKg,
    int Coins);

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

    /// <summary>
    /// Returns the player's current weight, max weight, overload threshold, and coin balance
    /// using scalar reads without scanning inventory slots.
    /// </summary>
    PlayerWeightAndCoins GetPlayerCarryWeightAndCoins();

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
    private static readonly string[] InventoryArrayPropNames = { "Items" };
    private static readonly string[] ArmorContainerPropNames = { "ArmorCharacter", "ArmorParams" };
    private static readonly string[] ArmorSlotPropNames =
        { "Head", "Torso", "Body", "Legs", "Hands", "Feet", "Backpack", "Pouch" };
    private static readonly int[] FallbackCountScanOffsets = { 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 48 };
    private static readonly int[] FallbackConditionScanOffsets = { 12, 16, 20, 24, 28, 32, 36, 40, 44, 48, 52 };

    private const int DefaultItemInventoryStructSize = 56;
    private const int InventoryNewMapElementSize = 32;
    private static readonly TimeSpan PlayerCacheTtl = TimeSpan.FromSeconds(1.5);

    private static readonly ItemInventoryStructSchema DefaultItemInventorySchema = new(
        StructSize: DefaultItemInventoryStructSize,
        ItemIdOffset: 0,
        ItemIdSize: 8,
        CountOffset: -1,
        ConditionOffset: -1,
        EquippedOffset: -1);

    private static readonly ConcurrentDictionary<nint, ItemInventoryStructSchema> StructSchemaCache = new();
    private static readonly ConcurrentDictionary<nint, FindArmorFuncLayout> FindArmorLayoutCache = new();
    private static readonly ConcurrentDictionary<nint, EquippedStructFuncLayout> EquippedFuncLayoutCache = new();
    private static nint _cachedItemInventoryStructPtr;

    private readonly IPlayerService _playerService;
    private readonly IItemCatalogService _catalog;
    private readonly object _playerCacheLock = new();
    private (nint InvPtr, IReadOnlyList<InventoryStack> Items, DateTime CachedUtc)? _cachedPlayerItems;
    private (nint InvPtr, IReadOnlyList<InventoryStack> Items, DateTime CachedUtc)? _cachedPlayerEquipped;
    private long _playerCacheEpoch;

    private sealed record MetadataPropertyEntry(string Name, int Offset, int Size, string? Type);

    private sealed record ItemInventoryStructSchema(
        int StructSize,
        int ItemIdOffset,
        int ItemIdSize,
        int CountOffset,
        int ConditionOffset,
        int EquippedOffset);

    private sealed record FindArmorFuncLayout(
        string? SlotParamName,
        string? StructParamName,
        int StructParamOffset,
        int StructParamSize,
        string? FoundParamName);

    private sealed record EquippedStructFuncLayout(
        string? StructParamName,
        int StructParamOffset,
        int StructParamSize,
        string? FoundParamName);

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
    /// Invalidates cached player inventory and equipped item snapshots.
    /// </summary>
    public void InvalidateCache()
    {
        lock (_playerCacheLock)
        {
            _playerCacheEpoch++;
            _cachedPlayerItems = null;
            _cachedPlayerEquipped = null;
        }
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

    /// <summary>
    /// Pure parser for a raw <c>ST_ItemInventorys</c> (56-byte) struct buffer.
    /// Supports both discovered field offsets and safe fallback heuristics when metadata is unavailable.
    /// </summary>
    public static InventoryStack? ParseItemInventoryStructBytes(
        ReadOnlySpan<byte> structBytes,
        int itemIdOffset,
        int itemIdSize,
        int countOffset,
        int conditionOffset,
        int equippedOffset,
        bool forceEquipped,
        Func<ulong, string>? fnameResolver = null,
        IItemCatalogService? catalog = null,
        string? fallbackRowName = null)
    {
        if (structBytes.IsEmpty)
        {
            return null;
        }

        string rowName = ReadStructItemId(structBytes, itemIdOffset, itemIdSize, fnameResolver);
        if (string.IsNullOrWhiteSpace(rowName) ||
            string.Equals(rowName, "None", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(fallbackRowName) &&
                !string.Equals(fallbackRowName.Trim(), "None", StringComparison.OrdinalIgnoreCase))
            {
                rowName = fallbackRowName.Trim();
            }
            else
            {
                return null;
            }
        }

        int resolvedCountOffset = countOffset;
        int stackCount;
        if (countOffset >= 0 && countOffset <= structBytes.Length - 4)
        {
            stackCount = MemoryMarshal.Read<int>(structBytes.Slice(countOffset, 4));
            if (stackCount <= 0)
            {
                return null;
            }
        }
        else
        {
            stackCount = 1;
            foreach (int candOffset in FallbackCountScanOffsets)
            {
                if (candOffset > structBytes.Length - 4 ||
                    OverlapsRange(candOffset, 4, itemIdOffset, itemIdSize) ||
                    (conditionOffset >= 0 && OverlapsRange(candOffset, 4, conditionOffset, 4)))
                {
                    continue;
                }

                int candidate = MemoryMarshal.Read<int>(structBytes.Slice(candOffset, 4));
                if (candidate >= 1 && candidate <= 100_000)
                {
                    stackCount = candidate;
                    resolvedCountOffset = candOffset;
                    break;
                }
            }
        }

        float condition;
        if (conditionOffset >= 0 && conditionOffset <= structBytes.Length - 4)
        {
            float rawCond = MemoryMarshal.Read<float>(structBytes.Slice(conditionOffset, 4));
            condition = float.IsNaN(rawCond) || float.IsInfinity(rawCond) || rawCond < 0f
                ? 100f
                : rawCond;
        }
        else
        {
            condition = 100f;
            foreach (int candOffset in FallbackConditionScanOffsets)
            {
                if (candOffset > structBytes.Length - 4 ||
                    OverlapsRange(candOffset, 4, itemIdOffset, itemIdSize) ||
                    (resolvedCountOffset >= 0 && OverlapsRange(candOffset, 4, resolvedCountOffset, 4)))
                {
                    continue;
                }

                float candidate = MemoryMarshal.Read<float>(structBytes.Slice(candOffset, 4));
                if (!float.IsNaN(candidate) && !float.IsInfinity(candidate) && candidate > 0.001f && candidate <= 100f)
                {
                    condition = candidate;
                    break;
                }
            }
        }

        bool equipped = forceEquipped ||
            (equippedOffset >= 0 && equippedOffset < structBytes.Length && structBytes[equippedOffset] != 0);

        return catalog != null
            ? BuildStackFromRowName(rowName, stackCount, condition, equipped, catalog)
            : new InventoryStack(rowName, rowName, stackCount, 0f, condition, equipped);
    }

    public int GetPlayerCoins()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return 0;
        }

        return GetPlayerCoinsFromComponent(GetPlayerInventoryComponent());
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
        bool added = TryGiveItemOnComponent(inv, "Coin", scaledUnits, condition: 100f, freshness: 100f, notify: true)
            || TryGiveItemOnComponent(inv, "Coins", scaledUnits, condition: 100f, freshness: 100f, notify: true);
        if (added)
        {
            InvalidateCache();
        }

        return added;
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
        bool removed = TryRemoveScaledCoins(inv, scaledUnits, _catalog, notify: true);
        if (removed)
        {
            InvalidateCache();
        }

        return removed;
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

        long epoch;
        DateTime now = DateTime.UtcNow;
        lock (_playerCacheLock)
        {
            if (_cachedPlayerItems is { } cached &&
                cached.InvPtr == inv.Address &&
                (now - cached.CachedUtc) < PlayerCacheTtl &&
                NativeHostBridge.GetObjectClass(inv.Address) != 0)
            {
                return cached.Items;
            }

            epoch = _playerCacheEpoch;
        }

        var rawStacks = ReadInventoryStacks(inv, _catalog);
        IReadOnlyList<InventoryStack> snapshot = rawStacks is InventoryStack[] arr ? arr : rawStacks.ToArray();

        lock (_playerCacheLock)
        {
            if (epoch == _playerCacheEpoch)
            {
                _cachedPlayerItems = (inv.Address, snapshot, DateTime.UtcNow);
            }
        }

        return snapshot;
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
        return TryFindItemCount(inv, trimmed, _catalog, out int count) ? count : 0;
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
        bool added;
        if (IsCoinRowName(canonical))
        {
            int scaledUnits = ScaleCoinsToInternalUnits(count);
            added = TryGiveItemOnComponent(inv, "Coin", scaledUnits, condition: 100f, freshness: 100f, notify: true)
                || TryGiveItemOnComponent(inv, "Coins", scaledUnits, condition: 100f, freshness: 100f, notify: true);
        }
        else
        {
            // AddItemToInventory_BPI has no return value; verify the stack count actually
            // grew. On 2.7.x the function silently ignores rows missing from
            // DT_ListOfItems (e.g. legacy `Stone` stacks from 2.1.x saves).
            int before = -1;
            if (TryFindItemCount(inv, canonical, _catalog, out int knownBefore))
            {
                before = knownBefore;
            }

            added = TryGiveItemOnComponent(inv, canonical, count, condition: 100f, freshness: 100f, notify: true);
            if (added && before >= 0)
            {
                added = TryFindItemCount(inv, canonical, _catalog, out int after) && after > before;
            }
        }

        if (added)
        {
            InvalidateCache();
        }

        return added;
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
        bool removed;
        if (IsCoinRowName(canonical))
        {
            int scaledUnits = ScaleCoinsToInternalUnits(count);
            removed = TryRemoveScaledCoins(inv, scaledUnits, _catalog, notify: true);
        }
        else
        {
            // RemoveItemFromInventory_ForTransfer is void on 2.7.x and can silently do
            // nothing for rows missing from DT_ListOfItems; verify the count decreased.
            int before = -1;
            if (TryFindItemCount(inv, canonical, _catalog, out int knownBefore))
            {
                before = knownBefore;
            }

            removed = TryTakeItemOnComponent(inv, canonical, count, notify: true);
            if (removed && before >= 0)
            {
                removed = TryFindItemCount(inv, canonical, _catalog, out int after) && after < before;
            }
        }

        if (removed)
        {
            InvalidateCache();
        }

        return removed;
    }

    public float GetPlayerCurrentWeightKg()
    {
        var inv = GetPlayerInventoryComponent();
        return TryReadCurrentWeightKg(inv, out float current)
            ? current
            : Math.Max(0f, _playerService.GetSnapshot()?.CurrentWeightKg ?? 0f);
    }

    public float GetPlayerMaxWeightKg()
    {
        var inv = GetPlayerInventoryComponent();
        return TryReadMaxWeightKg(inv, out float max)
            ? max
            : Math.Max(0f, _playerService.GetSnapshot()?.MaxWeightKg ?? 0f);
    }

    public PlayerWeightSummary GetPlayerWeightSummary()
        => ReadPlayerWeightSummary(GetPlayerInventoryComponent());

    public PlayerWeightAndCoins GetPlayerCarryWeightAndCoins()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return new PlayerWeightAndCoins(0f, 0f, 0f, 0);
        }

        var inv = GetPlayerInventoryComponent();
        var summary = ReadPlayerWeightSummary(inv);
        int coins = GetPlayerCoinsFromComponent(inv);
        return new PlayerWeightAndCoins(
            summary.CurrentWeightKg,
            summary.MaxWeightKg,
            summary.OverloadThresholdKg,
            coins);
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

        nint cacheKey = inv != null && inv.IsValid ? inv.Address : player!.Address;
        long epoch;
        IReadOnlyList<InventoryStack>? warmItemsCache = null;
        DateTime now = DateTime.UtcNow;
        lock (_playerCacheLock)
        {
            if (_cachedPlayerEquipped is { } cached &&
                cached.InvPtr == cacheKey &&
                (now - cached.CachedUtc) < PlayerCacheTtl &&
                NativeHostBridge.GetObjectClass(cacheKey) != 0)
            {
                return cached.Items;
            }

            if (_cachedPlayerItems is { } itemsCached &&
                inv != null &&
                inv.IsValid &&
                itemsCached.InvPtr == inv.Address &&
                (now - itemsCached.CachedUtc) < PlayerCacheTtl)
            {
                warmItemsCache = itemsCached.Items;
            }

            epoch = _playerCacheEpoch;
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

        // 1. Currently held/equipped item via InventoryComponent_C.GetCurrentlyEquippedItem (and property fallback).
        if (inv != null && inv.IsValid)
        {
            CollectFromCurrentlyEquippedItem(inv, AddUnique);
            CollectFromObjectPropertyItem(inv, "CurrentlyEquippedItem", AddUnique);
            CollectFromObjectPropertyItem(inv, "EquippedItem", AddUnique);
        }

        if (player != null && player.IsValid)
        {
            CollectFromCurrentlyEquippedItem(player, AddUnique);
            CollectFromObjectPropertyItem(player, "CurrentlyEquippedItem", AddUnique);
        }

        // 2. ArmorCharacter / ArmorParams / FindArmor (slots 0..9).
        if (player != null && player.IsValid)
        {
            CollectArmorItems(player, AddUnique);
            CollectFromFindArmor(player, AddUnique);
        }

        if (inv != null && inv.IsValid)
        {
            CollectArmorItems(inv, AddUnique);
            CollectFromFindArmor(inv, AddUnique);
        }

        // 3. QuickSlots (reads only QuickSlots entries or exact indexed slots without scanning backpack).
        if (inv != null && inv.IsValid)
        {
            CollectQuickSlots(inv, inv, warmItemsCache, AddUnique);
        }

        if (player != null && player.IsValid)
        {
            CollectQuickSlots(player, inv, warmItemsCache, AddUnique);
        }

        IReadOnlyList<InventoryStack> snapshot = result.Count == 0
            ? Array.Empty<InventoryStack>()
            : result.ToArray();

        lock (_playerCacheLock)
        {
            if (epoch == _playerCacheEpoch)
            {
                _cachedPlayerEquipped = (cacheKey, snapshot, DateTime.UtcNow);
            }
        }

        return snapshot;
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

        int sourceBefore = -1;
        if (!isCoin && TryFindItemCount(sourceInv, transferItemId, _catalog, out int sourceCount))
        {
            sourceBefore = sourceCount;
        }

        if (!TryTakeItemOnComponent(sourceInv, transferItemId, transferUnits, notify: true))
        {
            return false;
        }

        if (sourceBefore >= 0 &&
            (!TryFindItemCount(sourceInv, transferItemId, _catalog, out int sourceAfter) || sourceAfter >= sourceBefore))
        {
            return false;
        }

        int targetBefore = -1;
        if (!isCoin && TryFindItemCount(targetInv, transferItemId, _catalog, out int targetCount))
        {
            targetBefore = targetCount;
        }

        bool gave = TryGiveItemOnComponent(targetInv, transferItemId, transferUnits, condition: 100f, freshness: 100f, notify: true);
        if (!gave && isCoin)
        {
            string altCoinId = string.Equals(transferItemId, "Coin", StringComparison.OrdinalIgnoreCase) ? "Coins" : "Coin";
            gave = TryGiveItemOnComponent(targetInv, altCoinId, transferUnits, condition: 100f, freshness: 100f, notify: true);
        }

        if (gave && !isCoin && targetBefore >= 0)
        {
            gave = TryFindItemCount(targetInv, transferItemId, _catalog, out int targetAfter) && targetAfter > targetBefore;
        }

        if (!gave)
        {
            TryGiveItemOnComponent(sourceInv, transferItemId, transferUnits, condition: 100f, freshness: 100f, notify: false);
            InvalidateCache();
            NpcInventoryService.NotifyActorInventoryMutated(npcActorPtr);
            return false;
        }

        InvalidateCache();
        NpcInventoryService.NotifyActorInventoryMutated(npcActorPtr);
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
        bool deposited = storage.InvokeWithFText("AddItemByName", $"{canonical}:{count}");
        if (deposited)
        {
            InvalidateCache();
        }

        return deposited;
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
                    // 2.1.x exposes `Found`, 2.7.x renamed it to lowercase `found`.
                    bool hasFound = fn.TryGetPropertyOffset("found", out _, out int foundSize) && foundSize == 1;
                    string foundParam = "found";
                    if (!hasFound)
                    {
                        hasFound = fn.TryGetPropertyOffset("Found", out _, out foundSize) && foundSize == 1;
                        foundParam = "Found";
                    }

                    bool foundFlag = !hasFound || (call.TryGetResult<byte>(out byte fb, foundParam) && fb != 0);

                    if (foundFlag)
                    {
                        int fnCount = 0;
                        if (TryReadIntParam(fn, call, "Count", out fnCount) ||
                            TryReadIntParam(fn, call, "TotalCount", out fnCount) ||
                            TryReadIntParam(fn, call, "ItemCount", out fnCount))
                        {
                            count = Math.Max(0, fnCount);

                            // Legacy 2.1.x stacks (e.g. `Stone`) may still exist beside the
                            // renamed 2.7.x row (`Rock`). Count both when queried by legacy name.
                            if (!string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase) &&
                                catalog is ItemCatalogService catalogImpl &&
                                catalogImpl.IsRemappedLegacyRow(trimmed))
                            {
                                var legacyStacks = ReadInventoryStacksCore(inv, catalog, out bool stacksReadable, forceEquipped: false);
                                if (stacksReadable)
                                {
                                    foreach (var stack in legacyStacks)
                                    {
                                        if (string.Equals(stack.RowName, trimmed, StringComparison.OrdinalIgnoreCase))
                                        {
                                            count += stack.Count;
                                        }
                                    }
                                }
                            }

                            return true;
                        }
                    }
                    else if (!hasFound)
                    {
                        count = 0;
                        return true;
                    }

                    // 2.7.x: the native lookup reports `found=false` for stacks whose
                    // row is absent from DT_ListOfItems (for example legacy `Stone`
                    // stacks carried over from 2.1.x saves). Fall through to the
                    // direct Inventory_New map scan so such stacks are still counted.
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
                // 2.7.x added a leading `Server` flag. Unknown parameters are ignored by
                // UFunctionCall, so this stays compatible with the 2.1.x signature.
                call.Set<byte>("Server", 1)
                    .SetFName("ItemId", itemId)
                    .Set("Count", count)
                    .Set<byte>("PassCondition", 1)
                    .Set("CurrentHP", condition)
                    .Set("MaxHP", 100f)
                    .Set("Freshness", freshness)
                    .Set<byte>("DisplayNotification", (byte)(notify ? 1 : 0))
                    .Set<byte>("UpdateInventory", 1)
                    .Set<byte>("CountAsPickUp", 1)
                    .Set("NotificationDelay", 0f)
                    .Set("AddedAtIndex", 0);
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
                    .Set<byte>("UseCustomTransformForSpawn", 0)
                    .Set<byte>("DisplayNotification", (byte)(notify ? 1 : 0))
                    .Set<byte>("UpdateInventory", 1)
                    .Set("NotificationDelay", 0f)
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

    private int GetPlayerCoinsFromComponent(UObject? inv)
    {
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

    private PlayerWeightSummary ReadPlayerWeightSummary(UObject? inv)
    {
        bool hasCurrent = TryReadCurrentWeightKg(inv, out float current);
        bool hasMax = TryReadMaxWeightKg(inv, out float max);
        if (!hasCurrent || !hasMax)
        {
            var snap = _playerService.GetSnapshot();
            if (!hasCurrent)
            {
                current = Math.Max(0f, snap?.CurrentWeightKg ?? 0f);
            }

            if (!hasMax)
            {
                max = Math.Max(0f, snap?.MaxWeightKg ?? 0f);
            }
        }

        float overload = inv != null && inv.IsValid && inv.TryGetProperty<float>("InitialOverloadWeight", out float io)
            ? Math.Max(0f, io)
            : (inv != null && inv.IsValid && inv.TryGetProperty<float>("BaseInitialOverloadWeight", out float bio)
                ? Math.Max(0f, bio)
                : max);

        return new PlayerWeightSummary(current, max, overload);
    }

    private static bool TryReadCurrentWeightKg(UObject? inv, out float currentWeightKg)
    {
        if (inv != null && inv.IsValid)
        {
            if (inv.TryGetProperty<float>("CurrentTotalWeightOfInventory", out float totalWeight))
            {
                currentWeightKg = Math.Max(0f, totalWeight);
                return true;
            }

            if (inv.TryGetProperty<float>("CurrentWeight", out float w))
            {
                currentWeightKg = Math.Max(0f, w);
                return true;
            }
        }

        currentWeightKg = 0f;
        return false;
    }

    private static bool TryReadMaxWeightKg(UObject? inv, out float maxWeightKg)
    {
        if (inv != null && inv.IsValid)
        {
            if (inv.TryGetProperty<float>("FinalOverloadWeight", out float finalOverload))
            {
                maxWeightKg = Math.Max(0f, finalOverload);
                return true;
            }

            if (inv.TryGetProperty<float>("BaseFinalOverloadWeight", out float baseFinalOverload))
            {
                maxWeightKg = Math.Max(0f, baseFinalOverload);
                return true;
            }

            if (inv.TryGetProperty<float>("MaxWeight", out float maxW))
            {
                maxWeightKg = Math.Max(0f, maxW);
                return true;
            }
        }

        maxWeightKg = 0f;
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

        // 1. Direct InventoryComponent_C.Inventory_New TMap<FName, ST_InventoryItemsArray> read
        // (populates both player and merchant/NPC inventories).
        var mapStacks = ReadStacksFromInventoryNewMap(inv, catalog, forceEquipped, out bool mapReadable);
        if (mapReadable)
        {
            wasReadable = true;
        }

        if (mapStacks.Count > 0)
        {
            return mapStacks;
        }

        // 2. Direct TArray properties (e.g. Items, or Inventory_New only when not a TMap).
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

        if (!mapReadable)
        {
            var invNewArray = ReadStacksFromArrayProperty(inv, "Inventory_New", catalog, forceEquipped, out bool propKnown);
            if (propKnown)
            {
                wasReadable = true;
            }

            if (invNewArray.Count > 0)
            {
                return invNewArray;
            }
        }

        // 3. Probe GetInventoryItems_BPI if direct map/array properties were empty or absent.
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

                // Some implementations populate backing storage during GetInventoryItems_BPI.
                var refreshedMap = ReadStacksFromInventoryNewMap(inv, catalog, forceEquipped, out bool refreshedMapReadable);
                if (refreshedMapReadable)
                {
                    wasReadable = true;
                }

                if (refreshedMap.Count > 0)
                {
                    return refreshedMap;
                }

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

    private static unsafe List<InventoryStack> ReadStacksFromInventoryNewMap(
        UObject inv,
        IItemCatalogService catalog,
        bool forceEquipped,
        out bool mapReadable)
    {
        mapReadable = false;
        var result = new List<InventoryStack>();
        if (!inv.IsValid || !NativeHostBridge.IsInitialized)
        {
            return result;
        }

        var cls = inv.GetClass();
        if (cls == null || !cls.IsValid ||
            !cls.TryGetPropertyOffset("Inventory_New", out int mapOffset, out int mapSize) ||
            mapOffset < 0 ||
            mapSize < 64)
        {
            return result;
        }

        // UE 4.27 Win64 TMap<FName, ST_InventoryItemsArray> (TSet / TSparseArray layout):
        //   +0..7   : TSparseArray::Data.DataPtr (nint)
        //   +8..11  : TSparseArray::Data.Num (int)
        //   +12..15 : TSparseArray::Data.Max (int)
        //   +16..31 : TBitArray::InlineData[4] (uint[4])
        //   +32..39 : TBitArray::SecondaryData (nint)
        //   +40..43 : TBitArray::NumBits (int)
        //   +44..47 : TBitArray::MaxBits (int)
        byte* mapBase = (byte*)(inv.Address + mapOffset);
        nint dataPtr = *(nint*)(mapBase + 0);
        int num = *(int*)(mapBase + 8);
        int max = *(int*)(mapBase + 12);
        nint secondaryData = *(nint*)(mapBase + 32);
        int numBits = *(int*)(mapBase + 40);
        int maxBits = *(int*)(mapBase + 44);

        if (num == 0 && max >= 0 && max <= 16_384)
        {
            mapReadable = true;
            return result;
        }

        if (!IsPlausibleUserPointer(dataPtr) || num <= 0 || num > max || max > 4096)
        {
            return result;
        }

        if (numBits < 0 || maxBits < 0 || numBits > maxBits || maxBits > 65_536)
        {
            return result;
        }

        uint* bitWords;
        int bitWordCount;
        if (maxBits > 128)
        {
            if (!IsPlausibleUserPointer(secondaryData))
            {
                return result;
            }

            bitWords = (uint*)secondaryData;
            bitWordCount = (maxBits + 31) / 32;
        }
        else
        {
            bitWords = (uint*)(mapBase + 16);
            bitWordCount = 4;
        }

        mapReadable = true;
        int slotLimit = numBits > 0 ? Math.Min(num, numBits) : num;
        var schema = GetItemInventoryStructSchema();
        int structSize = schema.StructSize;

        for (int i = 0; i < slotLimit; i++)
        {
            int wordIdx = i >> 5;
            if (wordIdx >= bitWordCount)
            {
                break;
            }

            if ((bitWords[wordIdx] & (1u << (i & 31))) == 0)
            {
                continue;
            }

            // TSetElement<TPair<FName(8B), ST_InventoryItemsArray(16B)>> = 32 bytes:
            //   [0..7]   : FName Key
            //   [8..15]  : inner TArray.Data
            //   [16..19] : inner TArray.Num
            //   [20..23] : inner TArray.Max
            //   [24..31] : HashNextId + HashIndex
            byte* elem = (byte*)(dataPtr + (nint)i * InventoryNewMapElementSize);
            ulong keyFNameRaw = *(ulong*)(elem + 0);
            if (keyFNameRaw == 0)
            {
                continue;
            }

            string keyName = new FName(keyFNameRaw).ToString();
            if (string.IsNullOrWhiteSpace(keyName) ||
                string.Equals(keyName, "None", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            nint innerData = *(nint*)(elem + 8);
            int innerNum = *(int*)(elem + 16);
            int innerMax = *(int*)(elem + 20);
            if (!IsPlausibleUserPointer(innerData) || innerNum <= 0 || innerNum > innerMax || innerMax > 1024)
            {
                continue;
            }

            for (int j = 0; j < innerNum; j++)
            {
                var itemBytes = new ReadOnlySpan<byte>((void*)(innerData + (nint)j * structSize), structSize);
                var stack = ParseItemInventoryStructBytes(
                    itemBytes,
                    schema.ItemIdOffset,
                    schema.ItemIdSize,
                    schema.CountOffset,
                    schema.ConditionOffset,
                    schema.EquippedOffset,
                    forceEquipped,
                    fnameResolver: null,
                    catalog: catalog,
                    fallbackRowName: keyName);
                if (stack != null)
                {
                    result.Add(stack);
                }
            }
        }

        return result;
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

    private static ItemInventoryStructSchema ResolveStructArrayLayout(nint innerUStruct)
    {
        var schema = innerUStruct != 0 ? GetOrParseStructSchema(innerUStruct) : DefaultItemInventorySchema;
        int idOffset = schema.ItemIdOffset;
        int idSize = schema.ItemIdSize;
        int countOffset = schema.CountOffset;
        int condOffset = schema.ConditionOffset;
        int eqOffset = schema.EquippedOffset;

        if (TryResolveFirstField(innerUStruct, new[] { "ItemId", "ItemID", "ItemName", "ID", "RowName" }, out int exactIdOff, out int exactIdSize) &&
            (exactIdSize == 8 || exactIdSize == 16))
        {
            idOffset = exactIdOff;
            idSize = exactIdSize;
        }

        if (TryResolveFirstField(innerUStruct, new[] { "Count", "Amount", "Quantity", "StackSize" }, out int exactCountOff, out int exactCountSize) &&
            exactCountSize == 4)
        {
            countOffset = exactCountOff;
        }

        if (TryResolveFirstField(innerUStruct, new[] { "Condition", "CurrentHP", "Durability", "HP" }, out int exactCondOff, out int exactCondSize) &&
            exactCondSize == 4)
        {
            condOffset = exactCondOff;
        }

        if (TryResolveFirstField(innerUStruct, new[] { "bIsEquipped", "IsEquipped", "Equipped" }, out int exactEqOff, out int exactEqSize) &&
            exactEqSize == 1)
        {
            eqOffset = exactEqOff;
        }

        return new ItemInventoryStructSchema(schema.StructSize, idOffset, idSize, countOffset, condOffset, eqOffset);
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

        var layout = ResolveStructArrayLayout(innerUStruct);
        byte[] buffer = new byte[elemSize];
        for (int i = 0; i < count; i++)
        {
            if (!target.TryReadArrayElementRaw(propName, i, buffer))
            {
                continue;
            }

            var stack = ParseItemInventoryStructBytes(
                buffer,
                layout.ItemIdOffset,
                layout.ItemIdSize,
                layout.CountOffset,
                layout.ConditionOffset,
                layout.EquippedOffset,
                forceEquipped,
                fnameResolver: null,
                catalog: catalog);
            if (stack != null)
            {
                result.Add(stack);
            }
        }

        return result;
    }

    private static string ReadStructItemId(
        ReadOnlySpan<byte> buffer,
        int offset,
        int size,
        Func<ulong, string>? fnameResolver = null)
    {
        if (offset < 0 || size <= 0 || offset > buffer.Length - size)
        {
            return string.Empty;
        }

        if (size == 8)
        {
            ulong rawFName = MemoryMarshal.Read<ulong>(buffer.Slice(offset, 8));
            if (rawFName == 0)
            {
                return string.Empty;
            }

            if (fnameResolver != null)
            {
                return fnameResolver(rawFName) ?? string.Empty;
            }

            return NativeHostBridge.IsInitialized ? new FName(rawFName).ToString() : string.Empty;
        }

        if (size == 16)
        {
            if (fnameResolver != null)
            {
                ulong rowFName = MemoryMarshal.Read<ulong>(buffer.Slice(offset + 8, 8));
                return rowFName != 0 ? (fnameResolver(rowFName) ?? string.Empty) : string.Empty;
            }

            if (!NativeHostBridge.IsInitialized)
            {
                return string.Empty;
            }

            // FDataTableRowHandle: UDataTable* (8B) + FName RowName (8B)
            nint firstPtr = MemoryMarshal.Read<nint>(buffer.Slice(offset, 8));
            if (firstPtr != 0 && NativeHostBridge.GetObjectClass(firstPtr) != 0)
            {
                ulong rowFName = MemoryMarshal.Read<ulong>(buffer.Slice(offset + 8, 8));
                return rowFName != 0 ? new FName(rowFName).ToString() : string.Empty;
            }

            // FString: wchar_t* Data (8B) + int Num (4B) + int Max (4B)
            int num = MemoryMarshal.Read<int>(buffer.Slice(offset + 8, 4));
            int max = MemoryMarshal.Read<int>(buffer.Slice(offset + 12, 4));
            if (IsPlausibleUserPointer(firstPtr) && num > 1 && num <= max && max < 1024)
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
        bool readAny = false;
        var result = new List<InventoryStack>();
        var triedParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryReadParam(string paramName)
        {
            if (string.IsNullOrWhiteSpace(paramName) || !triedParams.Add(paramName))
            {
                return;
            }

            if (!fn.TryGetPropertyOffset(paramName, out _, out int elemSize) || elemSize != 16)
            {
                return;
            }

            if (!call.TryGetResult<UeTArrayRaw>(out var rawArr, paramName))
            {
                return;
            }

            readAny = true;
            if (!IsPlausibleUserPointer(rawArr.Data) ||
                rawArr.Num <= 0 ||
                rawArr.Num > 4096 ||
                (rawArr.Max > 0 && rawArr.Num > rawArr.Max))
            {
                return;
            }

            nint firstPtr = *(nint*)rawArr.Data;
            if (IsPlausibleUserPointer(firstPtr) && NativeHostBridge.GetObjectClass(firstPtr) != 0)
            {
                for (int i = 0; i < rawArr.Num; i++)
                {
                    nint elemPtr = *(nint*)(rawArr.Data + (nint)i * nint.Size);
                    if (!IsPlausibleUserPointer(elemPtr) || NativeHostBridge.GetObjectClass(elemPtr) == 0)
                    {
                        continue;
                    }

                    var stack = ReadStackFromUObject(new UObject(elemPtr), catalog, forceEquipped);
                    if (stack != null)
                    {
                        result.Add(stack);
                    }
                }

                return;
            }

            // Elements are raw ST_ItemInventorys value structs (56 bytes each).
            var schema = GetItemInventoryStructSchema();
            int structSize = schema.StructSize;
            for (int i = 0; i < rawArr.Num; i++)
            {
                var elemSpan = new ReadOnlySpan<byte>((void*)(rawArr.Data + (nint)i * structSize), structSize);
                var stack = ParseItemInventoryStructBytes(
                    elemSpan,
                    schema.ItemIdOffset,
                    schema.ItemIdSize,
                    schema.CountOffset,
                    schema.ConditionOffset,
                    schema.EquippedOffset,
                    forceEquipped,
                    fnameResolver: null,
                    catalog: catalog);
                if (stack != null)
                {
                    result.Add(stack);
                }
            }
        }

        foreach (string paramName in paramNames)
        {
            TryReadParam(paramName);
            if (result.Count > 0)
            {
                anyParamRead = readAny;
                return result;
            }
        }

        // Fallback: inspect UFunction metadata for any 16-byte ArrayProperty output parameter.
        foreach (var prop in ReadMetadataProperties(fn.Address))
        {
            if (prop.Size != 16)
            {
                continue;
            }

            if (prop.Type != null && !prop.Type.Equals("ArrayProperty", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryReadParam(prop.Name);
            if (result.Count > 0)
            {
                anyParamRead = readAny;
                return result;
            }
        }

        anyParamRead = readAny;
        return result;
    }

    private void CollectFromFindArmor(UObject target, Action<InventoryStack> addUnique)
    {
        var fn = target.GetClass()?.FindFunction("FindArmor");
        if (fn == null || !fn.IsValid)
        {
            return;
        }

        var layout = GetOrParseFindArmorLayout(fn.Address);
        if (string.IsNullOrEmpty(layout.SlotParamName) || string.IsNullOrEmpty(layout.StructParamName))
        {
            CollectFromEquippedFunction(target, "FindArmor", addUnique);
            return;
        }

        var schema = GetItemInventoryStructSchema();
        int bufSize = Math.Max(layout.StructParamSize, schema.StructSize);
        byte[] structBuf = new byte[bufSize];

        for (byte slot = 0; slot <= 9; slot++)
        {
            using var call = UFunctionCall.Create(target, fn);
            if (!call.IsValid)
            {
                break;
            }

            call.Set(layout.SlotParamName, slot);
            if (!call.TryInvoke())
            {
                continue;
            }

            if (!string.IsNullOrEmpty(layout.FoundParamName) &&
                call.TryGetResult<byte>(out byte foundByte, layout.FoundParamName) &&
                foundByte == 0)
            {
                continue;
            }

            Array.Clear(structBuf);
            int copied = 0;
            bool gotBytes = call.TryGetRawBytes(layout.StructParamName, structBuf, out copied);
            if (!gotBytes && layout.StructParamOffset >= 0 && layout.StructParamSize > 0)
            {
                int toRead = Math.Min(layout.StructParamSize, structBuf.Length);
                if (call.TryReadRawBytesAt(layout.StructParamOffset, structBuf.AsSpan(0, toRead)))
                {
                    gotBytes = true;
                    copied = toRead;
                }
            }

            if (!gotBytes || copied < 8)
            {
                continue;
            }

            var stack = ParseItemInventoryStructBytes(
                structBuf.AsSpan(0, copied),
                schema.ItemIdOffset,
                schema.ItemIdSize,
                schema.CountOffset,
                schema.ConditionOffset,
                schema.EquippedOffset,
                forceEquipped: true,
                fnameResolver: null,
                catalog: _catalog);
            if (stack != null)
            {
                addUnique(stack);
            }
        }
    }

    private void CollectFromCurrentlyEquippedItem(UObject target, Action<InventoryStack> addUnique)
    {
        var fn = target.GetClass()?.FindFunction("GetCurrentlyEquippedItem");
        if (fn == null || !fn.IsValid)
        {
            return;
        }

        var layout = GetOrParseEquippedStructFuncLayout(fn.Address);
        if (string.IsNullOrEmpty(layout.StructParamName))
        {
            CollectFromEquippedFunction(target, "GetCurrentlyEquippedItem", addUnique);
            return;
        }

        using var call = UFunctionCall.Create(target, fn);
        if (!call.IsValid || !call.TryInvoke())
        {
            return;
        }

        if (!string.IsNullOrEmpty(layout.FoundParamName) &&
            call.TryGetResult<byte>(out byte foundByte, layout.FoundParamName) &&
            foundByte == 0)
        {
            return;
        }

        var schema = GetItemInventoryStructSchema();
        int bufSize = Math.Max(layout.StructParamSize, schema.StructSize);
        byte[] structBuf = new byte[bufSize];
        int copied = 0;
        bool gotBytes = call.TryGetRawBytes(layout.StructParamName, structBuf, out copied);
        if (!gotBytes && layout.StructParamOffset >= 0 && layout.StructParamSize > 0)
        {
            int toRead = Math.Min(layout.StructParamSize, structBuf.Length);
            if (call.TryReadRawBytesAt(layout.StructParamOffset, structBuf.AsSpan(0, toRead)))
            {
                gotBytes = true;
                copied = toRead;
            }
        }

        if (!gotBytes || copied < 8)
        {
            return;
        }

        var stack = ParseItemInventoryStructBytes(
            structBuf.AsSpan(0, copied),
            schema.ItemIdOffset,
            schema.ItemIdSize,
            schema.CountOffset,
            schema.ConditionOffset,
            schema.EquippedOffset,
            forceEquipped: true,
            fnameResolver: null,
            catalog: _catalog);
        if (stack != null)
        {
            addUnique(stack);
        }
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
        foreach (string containerProp in ArmorContainerPropNames)
        {
            foreach (var arrStack in ReadStacksFromArrayProperty(target, containerProp, _catalog, forceEquipped: true, out _))
            {
                addUnique(arrStack);
            }

            var armorComp = target.GetObjectProperty(containerProp);
            if (armorComp == null || !armorComp.IsValid || NativeHostBridge.GetObjectClass(armorComp.Address) == 0)
            {
                continue;
            }

            foreach (string armorProp in new[] { "Items", "Inventory_New", "EquippedArmor", "ArmorSlots", "ArmorParams" })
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
    }

    private void CollectQuickSlots(
        UObject target,
        UObject? inv,
        IReadOnlyList<InventoryStack>? warmItemsCache,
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
            CollectQuickSlotsByIndex(target, count, inv, warmItemsCache, addUnique);
            return;
        }

        if (hasElemInfo && elemSize == 8)
        {
            var itemObjects = target.GetObjectArray("QuickSlots");
            if (itemObjects.Count > 0)
            {
                foreach (var itemObj in itemObjects)
                {
                    if (IsPlausibleUserPointer(itemObj.Address) &&
                        NativeHostBridge.GetObjectClass(itemObj.Address) != 0)
                    {
                        var stack = ReadStackFromUObject(itemObj, _catalog, forceEquipped: true);
                        if (stack != null)
                        {
                            addUnique(stack);
                        }
                    }
                }

                return;
            }

            Span<byte> buf8 = stackalloc byte[8];
            for (int i = 0; i < count; i++)
            {
                if (!target.TryReadArrayElementRaw("QuickSlots", i, buf8))
                {
                    continue;
                }

                ulong rawFName = MemoryMarshal.Read<ulong>(buf8);
                if (rawFName == 0)
                {
                    continue;
                }

                string rowName = new FName(rawFName).ToString();
                if (!string.IsNullOrWhiteSpace(rowName) &&
                    !string.Equals(rowName, "None", StringComparison.OrdinalIgnoreCase))
                {
                    addUnique(BuildStackFromRowName(rowName, 1, 100f, equipped: true, _catalog));
                }
            }

            return;
        }

        foreach (var stack in ReadStacksFromArrayProperty(target, "QuickSlots", _catalog, forceEquipped: true, out _))
        {
            addUnique(stack);
        }
    }

    private void CollectQuickSlotsByIndex(
        UObject target,
        int quickSlotCount,
        UObject? inv,
        IReadOnlyList<InventoryStack>? warmItemsCache,
        Action<InventoryStack> addUnique)
    {
        UObject? arraySource = null;
        string arrayPropName = string.Empty;
        int arrayCount = 0;
        int itemElemSize = 0;
        nint itemInnerUStruct = 0;

        if (inv != null && inv.IsValid &&
            TryFindIndexableItemsArray(inv, out arrayPropName, out arrayCount, out itemElemSize, out itemInnerUStruct))
        {
            arraySource = inv;
        }
        else if (TryFindIndexableItemsArray(target, out arrayPropName, out arrayCount, out itemElemSize, out itemInnerUStruct))
        {
            arraySource = target;
        }

        ItemInventoryStructSchema? structLayout = arraySource != null && itemElemSize >= 16 && itemInnerUStruct != 0
            ? ResolveStructArrayLayout(itemInnerUStruct)
            : null;
        byte[]? structBuf = structLayout != null ? new byte[itemElemSize] : null;
        Span<byte> idxBuf = stackalloc byte[4];
        Span<byte> ptrBuf = stackalloc byte[nint.Size];

        for (int i = 0; i < quickSlotCount; i++)
        {
            if (!target.TryReadArrayElementRaw("QuickSlots", i, idxBuf))
            {
                continue;
            }

            int idx = MemoryMarshal.Read<int>(idxBuf);
            if (idx < 0)
            {
                continue;
            }

            if (arraySource != null && idx < arrayCount)
            {
                if (structLayout != null && structBuf != null)
                {
                    if (arraySource.TryReadArrayElementRaw(arrayPropName, idx, structBuf))
                    {
                        var stack = ParseItemInventoryStructBytes(
                            structBuf,
                            structLayout.ItemIdOffset,
                            structLayout.ItemIdSize,
                            structLayout.CountOffset,
                            structLayout.ConditionOffset,
                            structLayout.EquippedOffset,
                            forceEquipped: true,
                            fnameResolver: null,
                            catalog: _catalog);
                        if (stack != null)
                        {
                            addUnique(stack);
                        }
                    }
                }
                else if (itemElemSize == nint.Size &&
                         arraySource.TryReadArrayElementRaw(arrayPropName, idx, ptrBuf))
                {
                    nint objPtr = MemoryMarshal.Read<nint>(ptrBuf);
                    if (IsPlausibleUserPointer(objPtr) && NativeHostBridge.GetObjectClass(objPtr) != 0)
                    {
                        var stack = ReadStackFromUObject(new UObject(objPtr), _catalog, forceEquipped: true);
                        if (stack != null)
                        {
                            addUnique(stack);
                        }
                    }
                }
            }
            else if (warmItemsCache != null && idx < warmItemsCache.Count)
            {
                addUnique(warmItemsCache[idx] with { IsEquipped = true });
            }
        }
    }

    private static bool TryFindIndexableItemsArray(
        UObject candidate,
        out string propName,
        out int arrayCount,
        out int elemSize,
        out nint innerUStruct)
    {
        foreach (string candidateProp in new[] { "Items", "Inventory_New" })
        {
            int count = candidate.GetArrayCount(candidateProp);
            if (count > 0 &&
                candidate.TryGetArrayElementInfo(candidateProp, out elemSize, out innerUStruct) &&
                ((elemSize >= 16 && innerUStruct != 0) || elemSize == nint.Size))
            {
                propName = candidateProp;
                arrayCount = count;
                return true;
            }
        }

        propName = string.Empty;
        arrayCount = 0;
        elemSize = 0;
        innerUStruct = 0;
        return false;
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

    private static ItemInventoryStructSchema GetItemInventoryStructSchema()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return DefaultItemInventorySchema;
        }

        nint structPtr = Volatile.Read(ref _cachedItemInventoryStructPtr);
        if (structPtr == 0)
        {
            structPtr = UClass.Find("ST_ItemInventorys")?.Address
                ?? UObject.Find("/Game/Blueprints/Items/Structures/ST_ItemInventorys.ST_ItemInventorys")?.Address
                ?? UObject.Find("UserDefinedStruct /Game/Blueprints/Items/Structures/ST_ItemInventorys.ST_ItemInventorys")?.Address
                ?? 0;
            if (structPtr != 0)
            {
                Volatile.Write(ref _cachedItemInventoryStructPtr, structPtr);
            }
        }

        return structPtr != 0 ? GetOrParseStructSchema(structPtr) : DefaultItemInventorySchema;
    }

    private static ItemInventoryStructSchema GetOrParseStructSchema(nint ustructPtr)
    {
        if (ustructPtr == 0 || !NativeHostBridge.IsInitialized)
        {
            return DefaultItemInventorySchema;
        }

        return StructSchemaCache.GetOrAdd(ustructPtr, static ptr =>
        {
            var props = ReadMetadataProperties(ptr);
            if (props.Count == 0)
            {
                return DefaultItemInventorySchema;
            }

            int itemIdOffset = -1;
            int itemIdSize = 8;
            int countOffset = -1;
            int conditionOffset = -1;
            int equippedOffset = -1;
            int maxEnd = 0;

            foreach (var p in props)
            {
                if (p.Offset >= 0 && p.Size > 0)
                {
                    maxEnd = Math.Max(maxEnd, p.Offset + p.Size);
                }

                if (itemIdOffset < 0 &&
                    (p.Size == 8 || p.Size == 16) &&
                    (MatchesAnyPrefix(p.Name, "ItemID", "ItemId", "ItemName", "RowName", "ID_") ||
                     string.Equals(p.Name, "ID", StringComparison.OrdinalIgnoreCase)))
                {
                    itemIdOffset = p.Offset;
                    itemIdSize = p.Size;
                }
                else if (countOffset < 0 &&
                    p.Size == 4 &&
                    MatchesAnyPrefix(p.Name, "Count", "Amount", "Quantity", "StackSize"))
                {
                    countOffset = p.Offset;
                }
                else if (conditionOffset < 0 &&
                    p.Size == 4 &&
                    MatchesAnyPrefix(p.Name, "CurrentHP", "Condition", "Durability", "HP"))
                {
                    conditionOffset = p.Offset;
                }
                else if (equippedOffset < 0 &&
                    p.Size == 1 &&
                    MatchesAnyPrefix(p.Name, "IsEquipped", "bIsEquipped", "Equipped"))
                {
                    equippedOffset = p.Offset;
                }
            }

            if (itemIdOffset < 0)
            {
                itemIdOffset = 0;
                itemIdSize = 8;
            }

            int alignedSize = maxEnd > 0 ? ((maxEnd + 7) & ~7) : DefaultItemInventoryStructSize;
            int structSize = Math.Max(DefaultItemInventoryStructSize, alignedSize);
            return new ItemInventoryStructSchema(
                structSize,
                itemIdOffset,
                itemIdSize,
                countOffset,
                conditionOffset,
                equippedOffset);
        });
    }

    private static FindArmorFuncLayout GetOrParseFindArmorLayout(nint fnPtr)
    {
        return FindArmorLayoutCache.GetOrAdd(fnPtr, static ptr =>
        {
            var props = ReadMetadataProperties(ptr);
            if (props.Count == 0)
            {
                return new FindArmorFuncLayout(null, null, -1, 0, null);
            }

            MetadataPropertyEntry? slotParam = null;
            MetadataPropertyEntry? structParam = null;
            MetadataPropertyEntry? foundParam = null;

            // 1. Identify 1-byte input slot param (prefer named ArmorSlot/Slot/Key, else lowest-offset 1-byte param).
            foreach (var p in props)
            {
                if (p.Size == 1 && MatchesAnyContains(p.Name, "ArmorSlot", "Slot", "Key", "BodyPart", "ArmorType"))
                {
                    slotParam = p;
                    break;
                }
            }

            if (slotParam == null)
            {
                foreach (var p in props.OrderBy(x => x.Offset))
                {
                    if (p.Size == 1 && !MatchesAnyContains(p.Name, "Found", "ReturnValue", "Success", "IsValid"))
                    {
                        slotParam = p;
                        break;
                    }
                }
            }

            if (slotParam == null)
            {
                slotParam = props.Where(x => x.Size == 1).OrderBy(x => x.Offset).FirstOrDefault();
            }

            // 2. Identify >= 40-byte output struct param (prefer named Value/Item/Armor, then size 56).
            foreach (var p in props)
            {
                if (p.Size >= 40 && MatchesAnyContains(p.Name, "Value", "Item", "Armor", "ReturnValue"))
                {
                    structParam = p;
                    break;
                }
            }

            structParam ??= props.FirstOrDefault(x => x.Size == DefaultItemInventoryStructSize)
                ?? props.FirstOrDefault(x => x.Size >= 40);

            // 3. Identify 1-byte output bool param distinct from slotParam.
            int slotOffset = slotParam?.Offset ?? -1;
            foreach (var p in props)
            {
                if (p.Size == 1 &&
                    p.Offset != slotOffset &&
                    MatchesAnyContains(p.Name, "Found", "ReturnValue", "bFound", "Success", "IsValid"))
                {
                    foundParam = p;
                    break;
                }
            }

            foundParam ??= props
                .Where(x => x.Size == 1 && x.Offset != slotOffset)
                .OrderByDescending(x => string.Equals(x.Type, "BoolProperty", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Offset)
                .FirstOrDefault();

            return new FindArmorFuncLayout(
                slotParam?.Name,
                structParam?.Name,
                structParam?.Offset ?? -1,
                structParam?.Size ?? 0,
                foundParam?.Name);
        });
    }

    private static EquippedStructFuncLayout GetOrParseEquippedStructFuncLayout(nint fnPtr)
    {
        return EquippedFuncLayoutCache.GetOrAdd(fnPtr, static ptr =>
        {
            var props = ReadMetadataProperties(ptr);
            if (props.Count == 0)
            {
                return new EquippedStructFuncLayout(null, -1, 0, null);
            }

            MetadataPropertyEntry? structParam = null;
            foreach (var p in props)
            {
                if (p.Size >= 40 && MatchesAnyContains(p.Name, "Item", "ReturnValue", "Equipped", "Value"))
                {
                    structParam = p;
                    break;
                }
            }

            structParam ??= props.FirstOrDefault(x => x.Size == DefaultItemInventoryStructSize)
                ?? props.FirstOrDefault(x => x.Size >= 40);

            int structOffset = structParam?.Offset ?? -1;
            MetadataPropertyEntry? foundParam = null;
            foreach (var p in props)
            {
                if (p.Size == 1 &&
                    p.Offset != structOffset &&
                    MatchesAnyContains(p.Name, "Found", "bFound", "IsValid", "Success", "ReturnValue"))
                {
                    foundParam = p;
                    break;
                }
            }

            foundParam ??= props.FirstOrDefault(x =>
                x.Size == 1 &&
                x.Offset != structOffset &&
                string.Equals(x.Type, "BoolProperty", StringComparison.OrdinalIgnoreCase));

            return new EquippedStructFuncLayout(
                structParam?.Name,
                structParam?.Offset ?? -1,
                structParam?.Size ?? 0,
                foundParam?.Name);
        });
    }

    private static List<MetadataPropertyEntry> ReadMetadataProperties(nint ustructOrFuncPtr)
    {
        var list = new List<MetadataPropertyEntry>();
        if (ustructOrFuncPtr == 0 || !NativeHostBridge.IsInitialized)
        {
            return list;
        }

        string? json = NativeHostBridge.ExportClassMetadataEx(ustructOrFuncPtr, includeSuper: false)
            ?? NativeHostBridge.ExportClassMetadata(ustructOrFuncPtr);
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
                list.Add(new MetadataPropertyEntry(name, offset, size, type));
            }
        }
        catch
        {
            // Ignore malformed metadata JSON and fall back cleanly.
        }

        return list;
    }

    private static bool MatchesAnyPrefix(string name, params string[] prefixes)
    {
        foreach (string prefix in prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAnyContains(string name, params string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool OverlapsRange(int startA, int lenA, int startB, int lenB)
    {
        if (startB < 0 || lenB <= 0)
        {
            return false;
        }

        return startA < startB + lenB && startB < startA + lenA;
    }

    private static bool IsPlausibleUserPointer(nint ptr)
    {
        ulong addr = unchecked((ulong)ptr);
        return addr > 0x10000UL && addr < 0x00007FFFFFFFFFFFUL;
    }
}
