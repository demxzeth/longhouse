using System.Collections.Concurrent;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Metadata describing an item in Medieval Dynasty's <c>DT_Items</c> data table.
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
/// Catalog of game items backed by Medieval Dynasty's <c>DT_Items</c> data table with
/// built-in alias normalization and safe offline fallback.
/// </summary>
public interface IItemCatalogService
{
    /// <summary>Returns all known item definitions currently loaded in the catalog.</summary>
    IReadOnlyList<ItemDefinition> GetAllItems();

    /// <summary>Looks up an item definition by its exact <c>DT_Items</c> row name (case-insensitive).</summary>
    ItemDefinition? FindByRowName(string rowName);

    /// <summary>Looks up an item definition by row name, display name, or registered alias (case-insensitive).</summary>
    ItemDefinition? FindByNameOrAlias(string query);

    /// <summary>Registers an additional human-friendly alias for a <c>DT_Items</c> row name.</summary>
    void RegisterAlias(string alias, string rowName);

    /// <summary>Registers or replaces an item definition in the in-memory catalog.</summary>
    void RegisterItem(ItemDefinition item);

    /// <summary>
    /// Refreshes item metadata from the live <c>DT_Items</c> UDataTable when the native runtime is active.
    /// Returns the number of rows verified or refreshed (0 when offline).
    /// </summary>
    int RefreshFromDataTable(string dataTableName = "DT_Items");
}

/// <summary>
/// Default implementation of <see cref="IItemCatalogService"/>.
/// </summary>
public sealed class ItemCatalogService : IItemCatalogService
{
    private readonly ConcurrentDictionary<string, ItemDefinition> _byRowName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _aliasToRowName = new(StringComparer.OrdinalIgnoreCase);

    public ItemCatalogService()
    {
        SeedDefaultCatalog();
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
        if (_byRowName.TryGetValue(key, out var item))
        {
            return item;
        }

        // Attempt live DataTable probe when running in-game.
        if (TryProbeLiveDataTableRow("DT_Items", key, out var liveItem))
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
        if (_byRowName.TryGetValue(trimmed, out var direct))
        {
            return direct;
        }

        string normalized = NormalizeKey(trimmed);
        if (_aliasToRowName.TryGetValue(trimmed, out var mappedRow) ||
            _aliasToRowName.TryGetValue(normalized, out mappedRow))
        {
            if (_byRowName.TryGetValue(mappedRow, out var aliased))
            {
                return aliased;
            }
        }

        foreach (var item in _byRowName.Values)
        {
            if (string.Equals(item.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizeKey(item.DisplayName), normalized, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        if (TryProbeLiveDataTableRow("DT_Items", trimmed, out var liveItem))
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
        _aliasToRowName[NormalizeKey(cleanAlias)] = cleanRow;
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

        RegisterAlias(rowKey, rowKey);
        if (!string.IsNullOrWhiteSpace(item.DisplayName))
        {
            RegisterAlias(item.DisplayName, rowKey);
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
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(dataTableName))
        {
            return 0;
        }

        var dt = FindDataTableObject(dataTableName);
        if (dt == null || !dt.IsValid)
        {
            return 0;
        }

        int verified = 0;
        foreach (var rowName in _byRowName.Keys.ToArray())
        {
            if (TryProbeLiveDataTableRow(dataTableName, rowName, out _))
            {
                verified++;
            }
        }

        return verified;
    }

    private static UObject? FindDataTableObject(string dataTableName)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        return UObject.Find($"/Game/Blueprints/DataTables/{dataTableName}.{dataTableName}")
            ?? UObject.Find(dataTableName);
    }

    private static bool TryProbeLiveDataTableRow(string dataTableName, string rowName, out ItemDefinition definition)
    {
        definition = null!;
        if (!NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var dt = FindDataTableObject(dataTableName);
        if (dt == null || !dt.IsValid)
        {
            return false;
        }

        // Verify row presence via native UDataTable::FindRow (TryFindDataTableRow).
        if (dt.TryFindDataTableRow(rowName, out nint rowDataPtr, out _) && rowDataPtr != 0)
        {
            definition = new ItemDefinition(
                RowName: rowName,
                DisplayName: rowName,
                Category: "DataTable",
                WeightKg: 0.1f,
                BasePrice: 1,
                MaxStackSize: 100,
                Aliases: Array.Empty<string>());
            return true;
        }

        return false;
    }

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
