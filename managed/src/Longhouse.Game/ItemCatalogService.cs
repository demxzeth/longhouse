using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Metadata describing an item in Medieval Dynasty's <c>DT_Items</c> (2.1.x) /
/// <c>DT_ListOfItems</c> (2.7.x) data table.
/// </summary>
public sealed record ItemDefinition(
    string RowName,
    string DisplayName,
    string Category,
    float WeightKg,
    int BasePrice,
    int MaxStackSize,
    IReadOnlyList<string> Aliases);

/// <summary>
/// Catalog of game items backed by Medieval Dynasty's live items data table
/// (<c>DT_Items</c> on 2.1.x, <c>DT_ListOfItems</c> on 2.7.x) with
/// built-in alias normalization and safe offline fallback.
/// </summary>
public interface IItemCatalogService
{
    /// <summary>Returns all known item definitions currently loaded in the catalog.</summary>
    IReadOnlyList<ItemDefinition> GetAllItems();

    /// <summary>Looks up an item definition by its exact live data-table row name (case-insensitive).</summary>
    ItemDefinition? FindByRowName(string rowName);

    /// <summary>Looks up an item definition by row name, display name, or registered alias (case-insensitive).</summary>
    ItemDefinition? FindByNameOrAlias(string query);

    /// <summary>Registers an additional human-friendly alias for a live data-table row name.</summary>
    void RegisterAlias(string alias, string rowName);

    /// <summary>Registers or replaces an item definition in the in-memory catalog.</summary>
    void RegisterItem(ItemDefinition item);

    /// <summary>
    /// Refreshes item metadata from the live items <c>UDataTable</c> when the native runtime is active
    /// (<c>DT_Items</c> on 2.1.x; on 2.7.x the renamed <c>DT_ListOfItems</c> is used as fallback).
    /// Returns the number of live rows enumerated (0 when offline).
    /// </summary>
    int RefreshFromDataTable(string dataTableName = "DT_Items");
}

/// <summary>
/// Default implementation of <see cref="IItemCatalogService"/>.
/// </summary>
public sealed class ItemCatalogService : IItemCatalogService
{
    private static readonly TimeSpan DataTableNegativeCacheTtl = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Known item data table object names. Medieval Dynasty 2.1.x used <c>DT_Items</c>;
    /// 2.7.x renamed it to <c>DT_ListOfItems</c>.
    /// </summary>
    private static readonly string[] LiveDataTableCandidates = { "DT_Items", "DT_ListOfItems" };

    /// <summary>
    /// Item rows renamed between game versions (2.1.x name -> 2.7.x name). Applied only when
    /// the live data table contains the new row and no longer contains the legacy row.
    /// </summary>
    private static readonly Dictionary<string, string> LegacyRowRemaps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Stone"] = "Rock"
    };

    private readonly ConcurrentDictionary<string, ItemDefinition> _byRowName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _aliasToRowName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _normalizedDisplayNameToRow = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _missingRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _dtCacheLock = new();
    private readonly Dictionary<string, (nint Address, DateTime CheckedUtc)> _dtCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _liveLoadLock = new();
    private readonly HashSet<string> _remappedLegacyRows = new(StringComparer.OrdinalIgnoreCase);
    private bool _liveCatalogLoaded;
    private DateTime _liveLoadAttemptedUtc = DateTime.MinValue;

    /// <summary>Returns true when <paramref name="rowName"/> was a legacy row remapped to a 2.7.x row.</summary>
    internal bool IsRemappedLegacyRow(string rowName)
        => _remappedLegacyRows.Contains(rowName);

    public ItemCatalogService()
    {
        SeedDefaultCatalog();
    }

    /// <summary>
    /// Clears cached live <c>UDataTable</c> pointers and negative row lookup misses.
    /// </summary>
    public void InvalidateLiveCache()
    {
        lock (_dtCacheLock)
        {
            _dtCache.Clear();
        }

        _missingRows.Clear();
        lock (_liveLoadLock)
        {
            _liveCatalogLoaded = false;
            _liveLoadAttemptedUtc = DateTime.MinValue;
        }
    }

    public IReadOnlyList<ItemDefinition> GetAllItems()
        => _byRowName.Values.OrderBy(i => i.RowName, StringComparer.OrdinalIgnoreCase).ToArray();

    public ItemDefinition? FindByRowName(string rowName)
    {
        if (string.IsNullOrWhiteSpace(rowName))
        {
            return null;
        }

        string key = rowName.Trim();
        EnsureLiveCatalogLoaded();
        if (_byRowName.TryGetValue(key, out var item))
        {
            return item;
        }

        // Attempt live DataTable probe when running in-game and the catalog has not
        // yet been populated from row names.
        if (!_liveCatalogLoaded && TryProbeLiveDataTableRow("DT_Items", key, out var liveItem))
        {
            RegisterItem(liveItem);
            return liveItem;
        }

        return null;
    }

    public ItemDefinition? FindByNameOrAlias(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        string trimmed = query.Trim();
        EnsureLiveCatalogLoaded();
        if (_byRowName.TryGetValue(trimmed, out var direct))
        {
            return direct;
        }

        string normalized = NormalizeKey(trimmed);
        if ((_aliasToRowName.TryGetValue(trimmed, out var mappedRow) ||
             (!string.IsNullOrEmpty(normalized) && _aliasToRowName.TryGetValue(normalized, out mappedRow))) &&
            _byRowName.TryGetValue(mappedRow, out var aliased))
        {
            return aliased;
        }

        if ((_normalizedDisplayNameToRow.TryGetValue(trimmed, out var displayRow) ||
             (!string.IsNullOrEmpty(normalized) && _normalizedDisplayNameToRow.TryGetValue(normalized, out displayRow))) &&
            _byRowName.TryGetValue(displayRow, out var byDisplay))
        {
            return byDisplay;
        }

        if (!_liveCatalogLoaded && TryProbeLiveDataTableRow("DT_Items", trimmed, out var liveItem))
        {
            RegisterItem(liveItem);
            return liveItem;
        }

        return null;
    }

    public void RegisterAlias(string alias, string rowName)
    {
        if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(rowName))
        {
            return;
        }

        string cleanAlias = alias.Trim();
        string cleanRow = rowName.Trim();
        _aliasToRowName[cleanAlias] = cleanRow;

        string normalizedAlias = NormalizeKey(cleanAlias);
        if (!string.IsNullOrEmpty(normalizedAlias))
        {
            _aliasToRowName[normalizedAlias] = cleanRow;
        }

        _missingRows.TryRemove(MakeMissingRowKey("DT_Items", cleanAlias), out _);
        _missingRows.TryRemove(MakeMissingRowKey("DT_Items", cleanRow), out _);
    }

    public void RegisterItem(ItemDefinition item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.RowName))
        {
            throw new ArgumentException("Item RowName cannot be empty.", nameof(item));
        }

        string rowKey = item.RowName.Trim();
        _byRowName[rowKey] = item;
        _missingRows.TryRemove(MakeMissingRowKey("DT_Items", rowKey), out _);

        RegisterAlias(rowKey, rowKey);
        if (!string.IsNullOrWhiteSpace(item.DisplayName))
        {
            string cleanDisplay = item.DisplayName.Trim();
            _normalizedDisplayNameToRow[cleanDisplay] = rowKey;

            string normalizedDisplay = NormalizeKey(cleanDisplay);
            if (!string.IsNullOrEmpty(normalizedDisplay))
            {
                _normalizedDisplayNameToRow[normalizedDisplay] = rowKey;
            }

            RegisterAlias(cleanDisplay, rowKey);
        }

        if (item.Aliases != null)
        {
            foreach (var alias in item.Aliases)
            {
                RegisterAlias(alias, rowKey);
            }
        }
    }

    public int RefreshFromDataTable(string dataTableName = "DT_Items")
    {
        InvalidateLiveCache();

        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(dataTableName))
        {
            return 0;
        }

        var dt = FindDataTableObject(dataTableName);
        if (dt == null || !dt.IsValid)
        {
            return 0;
        }

        var rows = TryReadDataTableRowNames(dt);
        if (rows.Count == 0)
        {
            return 0;
        }

        lock (_liveLoadLock)
        {
            ApplyLiveRows(rows);
            _liveCatalogLoaded = true;
            _liveLoadAttemptedUtc = DateTime.UtcNow;
        }

        return rows.Count;
    }

    /// <summary>
    /// Populates the catalog from the live data table row names once per game session.
    /// Safe to call before native initialization (no-op offline).
    /// </summary>
    private void EnsureLiveCatalogLoaded()
    {
        if (!NativeHostBridge.IsInitialized || _liveCatalogLoaded)
        {
            return;
        }

        lock (_liveLoadLock)
        {
            if (_liveCatalogLoaded)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (_liveLoadAttemptedUtc != DateTime.MinValue &&
                (now - _liveLoadAttemptedUtc) < DataTableNegativeCacheTtl)
            {
                return;
            }

            _liveLoadAttemptedUtc = now;
            var dt = FindDataTableObject("DT_Items");
            if (dt == null || !dt.IsValid)
            {
                return;
            }

            var rows = TryReadDataTableRowNames(dt);
            if (rows.Count == 0)
            {
                return;
            }

            ApplyLiveRows(rows);
            _liveCatalogLoaded = true;
        }
    }

    internal void ApplyLiveRows(IReadOnlyList<string> rows)
    {
        _remappedLegacyRows.Clear();
        foreach (string row in rows)
        {
            if (_byRowName.TryGetValue(row, out var existing))
            {
                if (!string.Equals(existing.RowName, row, StringComparison.Ordinal))
                {
                    // Adopt the table's canonical casing (e.g. 2.7.x `APPLE`) while keeping
                    // the richer seeded metadata and the old spelling as an alias.
                    _byRowName.TryRemove(existing.RowName, out _);
                    RegisterItem(existing with { RowName = row });
                    RegisterAlias(existing.RowName, row);
                }
            }
            else
            {
                RegisterItem(new ItemDefinition(
                    RowName: row,
                    DisplayName: row,
                    Category: "DataTable",
                    WeightKg: 0.1f,
                    BasePrice: 1,
                    MaxStackSize: 100,
                    Aliases: Array.Empty<string>()));
            }
        }

        // Map legacy row ids to their renamed 2.7.x counterparts only when the live table
        // confirms the new row exists and the old one is gone.
        var rowSet = new HashSet<string>(rows, StringComparer.OrdinalIgnoreCase);
        foreach (var remap in LegacyRowRemaps)
        {
            if (rowSet.Contains(remap.Key) || !rowSet.Contains(remap.Value))
            {
                continue;
            }

            _remappedLegacyRows.Add(remap.Key);
            if (_byRowName.TryRemove(remap.Key, out var legacy))
            {
                foreach (string alias in legacy.Aliases)
                {
                    RegisterAlias(alias, remap.Value);
                }
            }

            RegisterAlias(remap.Key, remap.Value);
        }
    }

    /// <summary>
    /// Enumerates <c>UDataTable</c> row names through <c>UDataTableFunctionLibrary::GetDataTableRowNames</c>.
    /// Works identically on 2.1.x (<c>DT_Items</c>) and 2.7.x (<c>DT_ListOfItems</c>).
    /// </summary>
    private static IReadOnlyList<string> TryReadDataTableRowNames(UObject dataTable)
    {
        var rows = new List<string>();
        try
        {
            var library = FindDataTableFunctionLibrary();
            var function = library?.GetClass()?.FindFunction("GetDataTableRowNames");
            if (library == null || function == null || !function.IsValid)
            {
                return rows;
            }

            using var call = UFunctionCall.Create(library, function);
            if (!call.IsValid)
            {
                return rows;
            }

            call.SetObject("Table", dataTable);
            if (!call.TryInvoke())
            {
                return rows;
            }

            var buffer = new byte[16];
            if (!call.TryGetRawBytes("OutRowNames", buffer, out _) &&
                !call.TryGetRawBytes("ReturnValue", buffer, out _) &&
                !call.TryGetRawBytes("RowNames", buffer, out _))
            {
                return rows;
            }

            nint data = MemoryMarshal.Read<nint>(buffer);
            int count = MemoryMarshal.Read<int>(buffer.AsSpan(8));
            if (data == 0 || count <= 0 || count > 1_000_000)
            {
                return rows;
            }

            for (int i = 0; i < count; i++)
            {
                ulong rawName = (ulong)Marshal.ReadInt64(data + (i * 8));
                if (rawName == 0)
                {
                    continue;
                }

                string name = new FName(rawName).ToString();
                if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, "None", StringComparison.Ordinal))
                {
                    rows.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            rows.Clear();
        }

        return rows;
    }

    private static UObject? FindDataTableFunctionLibrary()
    {
        var library = UObject.Find("DataTableFunctionLibrary /Script/Engine.Default__DataTableFunctionLibrary")
            ?? UObject.Find("/Script/Engine.Default__DataTableFunctionLibrary");
        if (library != null && library.IsValid)
        {
            return library;
        }

        // Fallback for engines whose class path differs: scan GObjects for the CDO by name.
        int total = UObject.TotalObjectCount;
        for (int i = 0; i < total; i++)
        {
            var obj = UObject.GetByIndex(i);
            if (obj != null && obj.IsValid &&
                string.Equals(obj.GetName(), "Default__DataTableFunctionLibrary", StringComparison.Ordinal))
            {
                return obj;
            }
        }

        return null;
    }

    private UObject? FindDataTableObject(string dataTableName)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(dataTableName))
        {
            return null;
        }

        string dtKey = dataTableName.Trim();
        DateTime now = DateTime.UtcNow;

        lock (_dtCacheLock)
        {
            if (_dtCache.TryGetValue(dtKey, out var cached))
            {
                if (cached.Address != 0)
                {
                    if (NativeHostBridge.GetObjectClass(cached.Address) != 0)
                    {
                        return new UObject(cached.Address);
                    }
                }
                else if ((now - cached.CheckedUtc) < DataTableNegativeCacheTtl)
                {
                    return null;
                }
            }

            nint resolvedPtr = TryResolveDataTablePointer(dtKey);
            if (resolvedPtr == 0)
            {
                // 2.7.x fallback: DT_Items was renamed to DT_ListOfItems.
                foreach (string candidate in LiveDataTableCandidates)
                {
                    if (string.Equals(candidate, dtKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    resolvedPtr = TryResolveDataTablePointer(candidate);
                    if (resolvedPtr != 0)
                    {
                        break;
                    }
                }
            }

            _dtCache[dtKey] = (resolvedPtr, now);
            return resolvedPtr != 0 ? new UObject(resolvedPtr) : null;
        }
    }

    private static nint TryResolveDataTablePointer(string dataTableName)
    {
        var found = UObject.Find($"/Game/Blueprints/DataTables/{dataTableName}.{dataTableName}")
            ?? UObject.Find(dataTableName);
        return found != null && found.IsValid && NativeHostBridge.GetObjectClass(found.Address) != 0
            ? found.Address
            : 0;
    }

    private bool TryProbeLiveDataTableRow(string dataTableName, string rowName, out ItemDefinition definition)
    {
        definition = null!;
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(dataTableName) || string.IsNullOrWhiteSpace(rowName))
        {
            return false;
        }

        string cleanDt = dataTableName.Trim();
        string cleanRow = rowName.Trim();
        string missKey = MakeMissingRowKey(cleanDt, cleanRow);
        if (_missingRows.ContainsKey(missKey))
        {
            return false;
        }

        var dt = FindDataTableObject(cleanDt);
        if (dt == null || !dt.IsValid)
        {
            return false;
        }

        // Verify row presence via native UDataTable::FindRow (TryFindDataTableRow).
        if (dt.TryFindDataTableRow(cleanRow, out nint rowDataPtr, out _) && rowDataPtr != 0)
        {
            definition = new ItemDefinition(
                RowName: cleanRow,
                DisplayName: cleanRow,
                Category: "DataTable",
                WeightKg: 0.1f,
                BasePrice: 1,
                MaxStackSize: 100,
                Aliases: Array.Empty<string>());
            return true;
        }

        _missingRows.TryAdd(missKey, 0);
        return false;
    }

    private static string MakeMissingRowKey(string dataTableName, string rowName)
        => $"{dataTableName}:{rowName}";

    private static string NormalizeKey(string text)
    {
        Span<char> buf = text.Length <= 128 ? stackalloc char[text.Length] : new char[text.Length];
        int pos = 0;
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buf[pos++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buf[..pos]);
    }

    private void SeedDefaultCatalog()
    {
        RegisterItem(new ItemDefinition("Coin", "Coin", "Currency", 0.0f, 1, 999999, new[] { "coins", "gold", "money", "silver", "монеты" }));
        RegisterItem(new ItemDefinition("Log", "Log", "Resource", 2.0f, 2, 100, new[] { "logs", "wood", "timber", "бревно" }));
        RegisterItem(new ItemDefinition("Stick", "Stick", "Resource", 0.1f, 1, 500, new[] { "sticks", "branch", "палка" }));
        RegisterItem(new ItemDefinition("Stone", "Stone", "Resource", 0.5f, 1, 200, new[] { "stones", "rock", "камень" }));
        RegisterItem(new ItemDefinition("Firewood", "Firewood", "Resource", 0.5f, 2, 200, new[] { "fuel", "дрова" }));
        RegisterItem(new ItemDefinition("Straw", "Straw", "Resource", 0.05f, 1, 500, new[] { "reed", "солома" }));
        RegisterItem(new ItemDefinition("Apple", "Apple", "Food", 0.1f, 3, 100, new[] { "apples", "яблоко" }));
        RegisterItem(new ItemDefinition("RoastedMeat", "Roasted Meat", "Food", 0.2f, 12, 100, new[] { "meat", "cooked_meat", "жареное мясо" }));
        RegisterItem(new ItemDefinition("Flatbread", "Flatbread", "Food", 0.15f, 18, 100, new[] { "bread", "лепешка", "хлеб" }));
        RegisterItem(new ItemDefinition("BroadleafPlantain", "Broadleaf Plantain", "Herb", 0.05f, 2, 200, new[] { "plantain", "herb", "подорожник" }));
        RegisterItem(new ItemDefinition("SimpleTorch", "Simple Torch", "Tool", 0.5f, 10, 10, new[] { "torch", "факел" }));
        RegisterItem(new ItemDefinition("StoneAxe", "Stone Axe", "Tool", 1.5f, 25, 1, new[] { "axe", "каменный топор" }));
        RegisterItem(new ItemDefinition("IronAxe", "Iron Axe", "Tool", 2.0f, 180, 1, new[] { "железный топор" }));
        RegisterItem(new ItemDefinition("WoodenSpear", "Wooden Spear", "Weapon", 1.2f, 20, 1, new[] { "spear", "деревянное копье" }));
        RegisterItem(new ItemDefinition("RecurveBow", "Recurve Bow", "Weapon", 1.1f, 220, 1, new[] { "bow", "лук" }));
        RegisterItem(new ItemDefinition("StoneArrow", "Stone Arrow", "Ammo", 0.02f, 4, 200, new[] { "arrow", "arrows", "стрела" }));
    }
}
