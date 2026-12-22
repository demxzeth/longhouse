using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Information about a building in the player's village.
/// </summary>
public sealed record VillageBuildingInfo(
    nint ActorPtr,
    string Name,
    string BuildingType,
    GameVector3 Location,
    int AssignedWorkers,
    int MaxWorkers,
    string ProductionFocus,
    float ConditionPercent,
    int AssignedAnimals = 0,
    int MaxAnimals = 0,
    IReadOnlyList<string>? StatusIssues = null);

/// <summary>
/// High-level overview snapshot of the player's village.
/// </summary>
public sealed record VillageOverviewSnapshot(
    string VillageName,
    int PopulationCount,
    int BuildingCount,
    float DynastyReputation,
    int TaxOwedCoins,
    IReadOnlyList<VillageBuildingInfo> Buildings,
    float FoodStock = 0f,
    float FoodDemandPerDay = 0f,
    float WaterStock = 0f,
    float WaterDemandPerDay = 0f,
    float WoodStock = 0f,
    float WoodDemandPerDay = 0f,
    int TotalWorkers = 0,
    int MaxWorkers = 0,
    int MaxBuildings = 0,
    string DevelopmentStage = "",
    IReadOnlyList<string>? MissingSummary = null,
    int TaxDebtCoins = 0);

/// <summary>
/// Service for querying and managing the player's village, buildings, villager assignments, and dynasty reputation.
/// </summary>
public interface IVillageService
{
    /// <summary>Returns an overview of the player's village (safe empty snapshot when offline).</summary>
    VillageOverviewSnapshot GetPlayerVillageOverview();

    /// <summary>Updates cached village statistics directly from a live <c>UI_Book_Management_C</c> widget.</summary>
    void UpdateFromManagementWidget(nint widgetPtr);

    /// <summary>Invalidates any cached village overview snapshot.</summary>
    void InvalidateCache();

    /// <summary>Adds (or subtracts) dynasty reputation points.</summary>
    bool AddDynastyReputation(float amount);

    /// <summary>Assigns a villager NPC to a workplace building.</summary>
    bool AssignVillagerToWorkplace(nint npcActorPtr, nint buildingActorPtr);

    /// <summary>Assigns a villager NPC to a residential house building.</summary>
    bool AssignVillagerToHouse(nint npcActorPtr, nint houseActorPtr);

    /// <summary>Sets a production building's recipe/item focus and intensity (0–100%).</summary>
    bool SetBuildingProductionFocus(nint buildingActorPtr, string recipeOrItemId, float intensityPercent);
}

/// <summary>
/// Default implementation of <see cref="IVillageService"/>.
/// </summary>
public sealed class VillageService : IVillageService
{
    private sealed record CachedManagementUiStats(
        float? FoodStock,
        float? FoodDemandPerDay,
        float? WaterStock,
        float? WaterDemandPerDay,
        float? WoodStock,
        float? WoodDemandPerDay,
        int? TotalWorkers,
        int? MaxWorkers,
        int? BuildingCount,
        int? MaxBuildings,
        string? DevelopmentStage,
        int? PopulationCount,
        float? DynastyReputation,
        int? CurrentTaxCoins,
        int? TaxDebtCoins);

    private static readonly TimeSpan OverviewCacheDuration = TimeSpan.FromSeconds(15);
    private readonly ILogger _logger;
    private readonly object _cacheLock = new();
    private VillageOverviewSnapshot? _cachedOverview;
    private CachedManagementUiStats? _uiStats;
    private long _cachedAtTickMs;
    private int _villageManagerMetaDumped;

    public VillageService(ILogger? logger = null)
    {
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Village");
    }

    /// <summary>Invalidates the cached village overview snapshot and Management UI stats.</summary>
    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedOverview = null;
            _uiStats = null;
            _cachedAtTickMs = 0;
        }
    }

    /// <summary>
    /// Reads formatted village statistics from a live <c>UI_Book_Management_C</c> widget's TextBlocks
    /// and caches them for subsequent <see cref="GetPlayerVillageOverview"/> calls.
    /// </summary>
    public void UpdateFromManagementWidget(nint widgetPtr)
    {
        if (!NativeHostBridge.IsInitialized || widgetPtr == 0)
        {
            return;
        }

        var widget = new UObject(widgetPtr);
        if (!widget.IsValid)
        {
            return;
        }

        float? food = TryReadWidgetFloat(widget, "txt_Food");
        float? foodDemand = TryReadWidgetFloat(widget, "txt_FoodDemand");
        float? water = TryReadWidgetFloat(widget, "txt_Water");
        float? waterDemand = TryReadWidgetFloat(widget, "txt_WaterDemand");
        float? wood = TryReadWidgetFloat(widget, "txt_Wood");
        float? woodDemand = TryReadWidgetFloat(widget, "txt_WoodDemand");

        int? workers = null, maxWorkers = null;
        if (TryParsePair(TryReadWidgetText(widget, "txt_Workers"), out int w, out int mw))
        {
            workers = w;
            maxWorkers = mw;
        }

        int? buildings = null, maxBuildings = null;
        if (TryParsePair(TryReadWidgetText(widget, "txt_Buildings"), out int b, out int mb))
        {
            buildings = b;
            maxBuildings = mb;
        }

        string? stage = TryReadWidgetText(widget, "txt_DevelopmentValue");
        if (string.IsNullOrWhiteSpace(stage))
        {
            stage = null;
        }

        int? population = TryReadWidgetFloat(widget, "txt_Population") is float popF ? (int)MathF.Round(popF) : null;
        float? reputation = TryReadWidgetFloat(widget, "txt_DynastyReputationValue");

        int? currentTax = null, debtTax = null;
        if (TryParseTaxPair(TryReadWidgetText(widget, "txt_TaxAmount"), out float curTaxF, out int debt))
        {
            currentTax = (int)MathF.Round(curTaxF);
            debtTax = debt;
        }

        var stats = new CachedManagementUiStats(
            food, foodDemand,
            water, waterDemand,
            wood, woodDemand,
            workers, maxWorkers,
            buildings, maxBuildings,
            stage,
            population,
            reputation,
            currentTax,
            debtTax);

        lock (_cacheLock)
        {
            _uiStats = stats;
            _cachedOverview = null;
            _cachedAtTickMs = 0;
        }
    }

    private static string? TryReadWidgetText(UObject widget, string childPropName)
    {
        var child = widget.GetObjectProperty(childPropName);
        if (child == null || !child.IsValid)
        {
            return null;
        }

        string? text = child.GetWidgetText();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static float? TryReadWidgetFloat(UObject widget, string childPropName)
        => TryParseUiFloat(TryReadWidgetText(widget, childPropName), out float value) ? value : null;

    /// <summary>
    /// Parses a localized numeric UI string (supporting comma/dot decimals and normal/non-breaking spaces).
    /// </summary>
    public static bool TryParseUiFloat(string? raw, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var sb = new StringBuilder(raw.Length);
        bool seenDigit = false;
        foreach (char c in raw)
        {
            if (char.IsDigit(c))
            {
                sb.Append(c);
                seenDigit = true;
            }
            else if (c is ',' or '.')
            {
                if (seenDigit)
                {
                    sb.Append('.');
                }
            }
            else if (c == '-' && !seenDigit && sb.Length == 0)
            {
                sb.Append(c);
            }
            else if (c is ' ' or '\u00A0' or '\u202F')
            {
                continue;
            }
            else if (seenDigit)
            {
                // Stop at trailing units/annotations like "/д" or "(".
                break;
            }
        }

        if (!seenDigit)
        {
            return false;
        }

        string cleaned = sb.ToString();
        // If multiple dots survived (e.g. thousands separator + decimal), keep only the last dot as decimal.
        int lastDot = cleaned.LastIndexOf('.');
        if (lastDot >= 0 && cleaned.IndexOf('.') != lastDot)
        {
            cleaned = cleaned.Replace(".", string.Empty);
            int tailLen = sb.Length - 1 - lastDot;
            if (tailLen > 0 && tailLen < cleaned.Length)
            {
                cleaned = cleaned.Insert(cleaned.Length - tailLen, ".");
            }
        }

        return float.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && float.IsFinite(value);
    }

    /// <summary>
    /// Parses a slash-separated integer pair such as <c>"119 / 119"</c> or <c>"157 / 700"</c>.
    /// </summary>
    public static bool TryParsePair(string? raw, out int first, out int second)
    {
        first = 0;
        second = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string[] parts = raw.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        if (!TryParseUiFloat(parts[0], out float a) || !TryParseUiFloat(parts[1], out float b))
        {
            return false;
        }

        first = Math.Max(0, (int)MathF.Round(a));
        second = Math.Max(0, (int)MathF.Round(b));
        return true;
    }

    /// <summary>
    /// Parses a tax string such as <c>"10969,7 (0)"</c> into current seasonal tax and overdue debt in parentheses.
    /// </summary>
    public static bool TryParseTaxPair(string? raw, out float currentTax, out int debtTax)
    {
        currentTax = 0f;
        debtTax = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        int openParen = raw.IndexOf('(');
        string mainPart = openParen >= 0 ? raw[..openParen] : raw;
        if (!TryParseUiFloat(mainPart, out float cur))
        {
            return false;
        }

        currentTax = MathF.Max(0f, cur);
        if (openParen >= 0)
        {
            int closeParen = raw.IndexOf(')', openParen + 1);
            string debtPart = closeParen > openParen
                ? raw[(openParen + 1)..closeParen]
                : raw[(openParen + 1)..];
            if (TryParseUiFloat(debtPart, out float debtF))
            {
                debtTax = Math.Max(0, (int)MathF.Round(debtF));
            }
        }

        return true;
    }

    public VillageOverviewSnapshot GetPlayerVillageOverview()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return new VillageOverviewSnapshot(
                VillageName: string.Empty,
                PopulationCount: 0,
                BuildingCount: 0,
                DynastyReputation: 0f,
                TaxOwedCoins: 0,
                Buildings: Array.Empty<VillageBuildingInfo>());
        }

        long now = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_cachedOverview != null && now - _cachedAtTickMs < (long)OverviewCacheDuration.TotalMilliseconds)
            {
                return _cachedOverview;
            }
        }

        var snapshot = CapturePlayerVillageOverviewUncached();
        lock (_cacheLock)
        {
            _cachedOverview = snapshot;
            _cachedAtTickMs = Environment.TickCount64;
        }

        return snapshot;
    }

    private VillageOverviewSnapshot CapturePlayerVillageOverviewUncached()
    {

        var villageMgr = GameObjectResolver.FindVillageManager();
        if (villageMgr != null && villageMgr.IsValid && Interlocked.Exchange(ref _villageManagerMetaDumped, 1) == 0)
        {
            var mgrClass = villageMgr.GetClass();
            string? metaJson = mgrClass != null && mgrClass.IsValid ? mgrClass.ExportMetadataJson() : null;
            if (!string.IsNullOrWhiteSpace(metaJson))
            {
                _logger.Info($"[VillageService] VillageManager metadata dumped ({metaJson.Length} chars).");
                _logger.Debug($"[VillageService] VillageManager metadata: {metaJson}");
            }
        }

        string villageName = ResolveVillageName(villageMgr);
        float rep = villageMgr != null && villageMgr.TryGetProperty<int>("DynastyReputation", out int dr) ? dr : 0f;
        var (currentTax, debtTax) = ResolveTaxBreakdown(villageMgr);

        var liveBuildings = GameObjectResolver.FindLiveBuildings();
        var buildingInfos = new List<VillageBuildingInfo>(liveBuildings.Count);
        int totalWorkers = 0;
        int totalMaxWorkers = 0;
        foreach (var b in liveBuildings)
        {
            string name = ResolveBuildingName(b);
            string type = b.GetClass()?.GetName() ?? "Building";
            var (workers, maxWorkers) = ResolveBuildingWorkerCounts(b);
            var (animals, maxAnimals) = ResolveBuildingAnimalCounts(b);
            string focus = b.TryGetStringProperty("ProductionFocus", out var pf) ? pf : string.Empty;
            float cond;
            if (b.TryGetProperty<float>("Condition", out float hp))
            {
                cond = NormalizeConditionPercent(hp);
            }
            else if (b.TryGetProperty<float>("condition", out float newCond))
            {
                // 2.7.x stores building condition as a 0..1 fraction in lowercase `condition`.
                cond = NormalizeConditionPercent(newCond);
            }
            else
            {
                cond = 100f;
            }

            totalWorkers += workers;
            totalMaxWorkers += maxWorkers;

            var issues = BuildBuildingStatusIssues(workers, maxWorkers, animals, maxAnimals, cond, type, name);
            buildingInfos.Add(new VillageBuildingInfo(
                b.Address,
                name,
                type,
                GameObjectResolver.GetActorLocation(b),
                workers,
                maxWorkers,
                focus,
                cond,
                AssignedAnimals: animals,
                MaxAnimals: maxAnimals,
                StatusIssues: issues));
        }

        int pop = 0;
        if (villageMgr != null && villageMgr.TryGetProperty<int>("Population", out int newP))
        {
            pop = Math.Max(0, newP);
        }
        else if (villageMgr != null && villageMgr.TryGetProperty<int>("PopulationCount", out int p))
        {
            pop = Math.Max(0, p);
        }
        else
        {
            foreach (var npc in GameObjectResolver.FindLiveInstances(GameObjectResolver.NpcBaseClassName))
            {
                if (npc.TryGetProperty<byte>("bIsPlayerVillager", out byte pv) && pv != 0)
                {
                    pop++;
                }
            }
        }

        int buildingCount = buildingInfos.Count;
        bool hasRealBuildingCount = false;
        if (villageMgr != null && villageMgr.IsValid
            && villageMgr.TryGetProperty<int>("NumberOfBuildings", out int nb)
            && nb >= 0)
        {
            buildingCount = nb;
            hasRealBuildingCount = true;
        }

        bool hasFoodStock = TryReadFirstFloat(villageMgr, out float foodStock, "TotalNumberOfFood", "FoodStock", "CurrentFood", "FoodAmount", "Food", "TotalFood", "FoodValue", "FoodInStorage");
        bool hasFoodDemand = TryReadFirstFloat(villageMgr, out float foodDemand, "TotalFoodToConsume", "FoodDemandPerDay", "FoodDemand", "DailyFoodDemand", "FoodConsumption", "TotalFoodDemand", "DailyFood");
        bool hasWaterStock = TryReadFirstFloat(villageMgr, out float waterStock, "TotalNumberOfWater", "WaterStock", "CurrentWater", "WaterAmount", "Water", "TotalWater", "WaterValue", "WaterInStorage");
        bool hasWaterDemand = TryReadFirstFloat(villageMgr, out float waterDemand, "TotalWaterToConsume", "WaterDemandPerDay", "WaterDemand", "DailyWaterDemand", "WaterConsumption", "TotalWaterDemand", "DailyWater");
        bool hasWoodStock = TryReadFirstFloat(villageMgr, out float woodStock, "TotalNumberOfWood", "WoodStock", "FirewoodStock", "CurrentWood", "WoodAmount", "Wood", "TotalWood", "FirewoodAmount", "WoodValue", "FirewoodValue");
        bool hasWoodDemand = TryReadFirstFloat(villageMgr, out float woodDemand, "TotalWoodToConsume", "WoodDemandPerDay", "WoodDemand", "FirewoodDemand", "DailyWoodDemand", "WoodConsumption", "TotalWoodDemand", "DailyWood", "TotalFirewoodDemand");
        int maxBuildings = ReadFirstInt(villageMgr, "MaxBuildings", "BuildingLimit", "BuildingsLimit", "BuildingsMaxCount", "MaxBuildingCount");
        string stage = ReadFirstString(villageMgr, "DevelopmentStage", "StageName", "VillageStage", "CurrentStage", "SettlementStage");

        // Try native GetWorkersStats on BP_VillageManager_C if available.
        if (villageMgr != null && villageMgr.IsValid && TryReadWorkersStatsFunction(villageMgr, out int fnWorkers, out int fnMaxWorkers))
        {
            totalWorkers = fnWorkers;
            totalMaxWorkers = fnMaxWorkers;
        }

        CachedManagementUiStats? ui;
        lock (_cacheLock)
        {
            ui = _uiStats;
        }

        if (villageMgr != null && villageMgr.IsValid && ui == null
            && foodStock <= 0f && waterStock <= 0f && woodStock <= 0f
            && (pop > 1 || buildingCount > 0))
        {
            if (villageMgr.InvokeNoParams("UpdateStorage"))
            {
                hasFoodStock = TryReadFirstFloat(villageMgr, out foodStock, "TotalNumberOfFood", "FoodStock", "CurrentFood", "FoodAmount", "Food", "TotalFood", "FoodValue", "FoodInStorage");
                hasWaterStock = TryReadFirstFloat(villageMgr, out waterStock, "TotalNumberOfWater", "WaterStock", "CurrentWater", "WaterAmount", "Water", "TotalWater", "WaterValue", "WaterInStorage");
                hasWoodStock = TryReadFirstFloat(villageMgr, out woodStock, "TotalNumberOfWood", "WoodStock", "FirewoodStock", "CurrentWood", "WoodAmount", "Wood", "TotalWood", "FirewoodAmount", "WoodValue", "FirewoodValue");
            }
        }

        // In 2.7.0.5 BP_VillageManager_C.Total*ToConsume is a per-tick rate; daily demand = rawDemand * 600f.
        if (hasFoodDemand && (ui == null || !ui.FoodDemandPerDay.HasValue))
        {
            foodDemand = NormalizeDailyDemandFromManager(foodDemand, pop);
        }

        if (hasWaterDemand && (ui == null || !ui.WaterDemandPerDay.HasValue))
        {
            waterDemand = NormalizeDailyDemandFromManager(waterDemand, pop);
        }

        if (hasWoodDemand && (ui == null || !ui.WoodDemandPerDay.HasValue))
        {
            woodDemand = NormalizeDailyDemandFromManager(woodDemand, pop);
        }

        if (maxBuildings <= 0 && villageMgr != null && villageMgr.IsValid)
        {
            using var limitCall = UFunctionCall.Create(villageMgr, "CheckBuildingLimit");
            if (limitCall.IsValid)
            {
                limitCall.Set<byte>("TrapType", 0);
                if (limitCall.TryInvoke() && limitCall.TryGetResult<int>(out int fnLimit, "Limit") && fnLimit > 0)
                {
                    maxBuildings = fnLimit;
                }
            }
        }

        if (ui != null)
        {
            if (ui.FoodStock.HasValue) { foodStock = ui.FoodStock.Value; hasFoodStock = true; }
            if (ui.FoodDemandPerDay.HasValue) { foodDemand = ui.FoodDemandPerDay.Value; hasFoodDemand = true; }
            if (ui.WaterStock.HasValue) { waterStock = ui.WaterStock.Value; hasWaterStock = true; }
            if (ui.WaterDemandPerDay.HasValue) { waterDemand = ui.WaterDemandPerDay.Value; hasWaterDemand = true; }
            if (ui.WoodStock.HasValue) { woodStock = ui.WoodStock.Value; hasWoodStock = true; }
            if (ui.WoodDemandPerDay.HasValue) { woodDemand = ui.WoodDemandPerDay.Value; hasWoodDemand = true; }
            if (ui.TotalWorkers.HasValue) { totalWorkers = ui.TotalWorkers.Value; }
            if (ui.MaxWorkers.HasValue) { totalMaxWorkers = ui.MaxWorkers.Value; }
            if (ui.BuildingCount.HasValue) { buildingCount = ui.BuildingCount.Value; }
            if (ui.MaxBuildings.HasValue) { maxBuildings = ui.MaxBuildings.Value; }
            if (!string.IsNullOrWhiteSpace(ui.DevelopmentStage)) { stage = ui.DevelopmentStage; }
            if (ui.PopulationCount.HasValue) { pop = ui.PopulationCount.Value; }
            if (ui.DynastyReputation.HasValue) { rep = ui.DynastyReputation.Value; }
            if (ui.CurrentTaxCoins.HasValue) { currentTax = ui.CurrentTaxCoins.Value; }
            if (ui.TaxDebtCoins.HasValue) { debtTax = ui.TaxDebtCoins.Value; }
        }

        var managerIssues = BuildVillageManagerMissingSummary(villageMgr, out bool hasManagerIssueFields);
        IReadOnlyList<string> missingSummary;
        if (hasManagerIssueFields || hasRealBuildingCount)
        {
            var merged = new List<string>(managerIssues);
            if (hasFoodStock && hasFoodDemand && foodStock > 0f && foodDemand > 0f && foodStock < foodDemand && !merged.Contains("low_food"))
                merged.Add("low_food");
            if (hasWaterStock && hasWaterDemand && waterStock > 0f && waterDemand > 0f && waterStock < waterDemand && !merged.Contains("low_water"))
                merged.Add("low_water");
            if (hasWoodStock && hasWoodDemand && woodStock > 0f && woodDemand > 0f && woodStock < woodDemand && !merged.Contains("low_wood"))
                merged.Add("low_wood");
            missingSummary = merged.Count == 0 ? Array.Empty<string>() : merged;
        }
        else
        {
            missingSummary = BuildMissingSummary(
                hasFoodStock && hasFoodDemand ? foodStock : 0f,
                hasFoodStock && hasFoodDemand ? foodDemand : 0f,
                hasWaterStock && hasWaterDemand ? waterStock : 0f,
                hasWaterStock && hasWaterDemand ? waterDemand : 0f,
                hasWoodStock && hasWoodDemand ? woodStock : 0f,
                hasWoodStock && hasWoodDemand ? woodDemand : 0f,
                buildingInfos);
        }

        return new VillageOverviewSnapshot(
            villageName,
            pop,
            buildingCount,
            rep,
            currentTax,
            buildingInfos,
            FoodStock: foodStock,
            FoodDemandPerDay: foodDemand,
            WaterStock: waterStock,
            WaterDemandPerDay: waterDemand,
            WoodStock: woodStock,
            WoodDemandPerDay: woodDemand,
            TotalWorkers: totalWorkers,
            MaxWorkers: totalMaxWorkers,
            MaxBuildings: maxBuildings,
            DevelopmentStage: stage,
            MissingSummary: missingSummary,
            TaxDebtCoins: debtTax);
    }

    /// <summary>
    /// Reads the player village name from legacy string properties or the 2.7.x
    /// <c>VillageNameData</c> struct (<c>ST_VillageNameSettings</c>, whose
    /// <c>Name</c> field is an <c>FString</c> at offset 0).
    /// </summary>
    private static string ResolveVillageName(UObject? villageMgr)
    {
        if (villageMgr != null && villageMgr.IsValid)
        {
            foreach (string prop in VillageNamePropertyNames)
            {
                if (villageMgr.TryGetStringProperty(prop, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            if (TryResolveVillageNameFromStruct(villageMgr, out var structuredName))
            {
                return structuredName;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Safely attempts to read the village name from <c>VillageNameData</c>.
    /// </summary>
    private static bool TryResolveVillageNameFromStruct(UObject villageMgr, out string name)
    {
        name = string.Empty;
        if (villageMgr == null || !villageMgr.IsValid)
        {
            return false;
        }

        if (!NativeHostBridge.IsInitialized)
        {
            return false;
        }

        if (!villageMgr.TryGetProperty<VillageNameDataRaw>("VillageNameData", out var raw))
        {
            return false;
        }

        string? value = TryReadProcessUtf16(raw.NameData, raw.NameNum, raw.NameMax);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        name = value.Trim();
        return true;
    }

    /// <summary>
    /// Reads a UTF-16 string from an <c>FString</c> field in the local process,
    /// validating the pointer and length first. Uses <c>ReadProcessMemory</c> so
    /// an invalid pointer simply fails instead of raising an access violation.
    /// </summary>
    internal static string? TryReadProcessUtf16(nint dataPtr, int numIncludingNull, int maxCapacity)
    {
        if (dataPtr == 0 || numIncludingNull <= 0 || numIncludingNull > 4096 || maxCapacity < numIncludingNull)
        {
            return null;
        }

        int byteCount = numIncludingNull * 2;
        var buffer = new byte[byteCount];
        try
        {
            if (!ReadProcessMemory(GetCurrentProcess(), dataPtr, buffer, (nuint)byteCount, out nuint bytesRead) || bytesRead == 0)
            {
                return null;
            }

            int usable = (int)Math.Min((ulong)bytesRead, (ulong)byteCount);
            usable &= ~1;
            int charCount = usable / 2;
            while (charCount > 0 && buffer[(charCount * 2) - 1] == 0 && buffer[(charCount * 2) - 2] == 0)
            {
                charCount--;
            }

            return charCount > 0 ? Encoding.Unicode.GetString(buffer, 0, charCount * 2) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(
        IntPtr hProcess,
        nint lpBaseAddress,
        [Out] byte[] lpBuffer,
        nuint nSize,
        out nuint lpNumberOfBytesRead);

    /// <summary>
    /// Raw 32-byte view over <c>ST_VillageNameSettings</c> (2.7.x):
    /// <c>FString Name</c> at offset 0, <c>float Scale</c>, <c>FVector2D MapLocation</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct VillageNameDataRaw
    {
        public nint NameData;
        public int NameNum;
        public int NameMax;
        public float Scale;
        public float MapX;
        public float MapY;
        public uint Padding;
    }

    private static (int CurrentTaxCoins, int TaxDebtCoins) ResolveTaxBreakdown(UObject? villageMgr)
    {
        if (villageMgr == null || !villageMgr.IsValid)
        {
            return (0, 0);
        }

        if (villageMgr.TryGetProperty<int>("TaxToPay", out int legacyTax))
        {
            return (Math.Max(0, legacyTax), 0);
        }

        int currentCoins = 0;
        if (villageMgr.TryGetProperty<float>("CurrentTax", out float current) && float.IsFinite(current))
        {
            currentCoins = Math.Max(0, (int)MathF.Round(current));
        }

        int debtCoins = 0;
        if (villageMgr.TryGetProperty<float>("DebtTax", out float debt) && float.IsFinite(debt))
        {
            debtCoins = Math.Max(0, (int)MathF.Round(debt));
        }

        return (currentCoins, debtCoins);
    }

    private static string ResolveBuildingName(UObject building)
    {
        foreach (string prop in BuildingNamePropertyNames)
        {
            if (building.TryGetStringProperty(prop, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        string fallback = building.GetName();
        return string.IsNullOrWhiteSpace(fallback) ? "Building" : fallback;
    }

    /// <summary>
    /// Offset of <c>ST_SlotSettings.IsOccupied</c> (bool) inside each <c>WorkSlots</c> element
    /// on 2.7.x (element size 224 bytes).
    /// </summary>
    internal const int WorkSlotIsOccupiedOffset = 16;

    /// <summary>
    /// Reads assigned/max worker counts from legacy scalar properties or, on 2.7.x, from the
    /// <c>WorkSlots</c> array (<c>ST_SlotSettings</c> elements with <c>IsOccupied</c> at offset 16).
    /// </summary>
    internal static (int Workers, int MaxWorkers) ResolveBuildingWorkerCounts(UObject building)
    {
        int workers = building.TryGetProperty<int>("AssignedWorkersCount", out int w) ? Math.Max(0, w) : -1;
        int maxWorkers = building.TryGetProperty<int>("MaxWorkers", out int mw) ? Math.Max(0, mw) : -1;
        if (workers >= 0 && maxWorkers >= 0)
        {
            return (workers, maxWorkers);
        }

        int slotCount = building.GetArrayCount("WorkSlots");
        if (slotCount > 0 &&
            building.TryGetArrayElementInfo("WorkSlots", out int elementSize, out _) &&
            elementSize > WorkSlotIsOccupiedOffset)
        {
            if (maxWorkers < 0)
            {
                maxWorkers = slotCount;
            }

            if (workers < 0)
            {
                int occupied = 0;
                for (int i = 0; i < slotCount; i++)
                {
                    byte[]? raw = building.ReadArrayElementRaw("WorkSlots", i);
                    if (raw != null && IsWorkSlotOccupied(raw))
                    {
                        occupied++;
                    }
                }

                workers = occupied;
            }
        }

        return (Math.Max(0, workers), Math.Max(0, maxWorkers));
    }

    /// <summary>
    /// Building condition is a 0..1 fraction in both supported game versions
    /// (2.1.x <c>Condition</c> = <c>1</c> for undamaged buildings, 2.7.x lowercase
    /// <c>condition</c> = <c>1.0</c>/<c>0.0</c>); percent-scale values pass through.
    /// </summary>
    internal static float NormalizeConditionPercent(float raw)
    {
        float scaled = raw >= 0f && raw <= 1.0001f ? raw * 100f : raw;
        return Math.Clamp(scaled, 0f, 100f);
    }

    internal static bool IsWorkSlotOccupied(ReadOnlySpan<byte> slotBytes)
        => slotBytes.Length > WorkSlotIsOccupiedOffset && slotBytes[WorkSlotIsOccupiedOffset] != 0;

    internal static (int Animals, int MaxAnimals) ResolveBuildingAnimalCounts(UObject building)
    {
        int animals = ReadFirstInt(building, "AssignedAnimalsCount", "AssignedAnimals", "AnimalsCount", "NumberOfAnimals");
        int maxAnimals = ReadFirstInt(building, "MaxAnimals", "MaxAnimalsCount", "AnimalCapacity");
        if (maxAnimals == 0)
        {
            int animalSlots = building.GetArrayCount("AnimalSlots");
            if (animalSlots > 0)
            {
                maxAnimals = animalSlots;
            }
        }

        return (Math.Max(0, animals), Math.Max(0, maxAnimals));
    }

    private static readonly string[] NonWorkplaceBuildingTokens =
    [
        "House", "Home", "Fence", "Gate", "Road", "Path", "Decor", "Torch", "Lamp",
        "Campfire", "Bonfire", "Bench", "Table", "Chair", "Sign", "Well", "Storage",
        "ResourceStorage", "FoodStorage", "Compost", "Wash", "Platform", "Bridge", "Wall"
    ];

    /// <summary>
    /// Returns <c>false</c> for residential, storage, or decorative actors that should not be
    /// reported as unstaffed workplaces (<c>no_worker</c>).
    /// </summary>
    public static bool IsWorkplaceBuilding(string? buildingType, string? buildingName)
    {
        for (int i = 0; i < NonWorkplaceBuildingTokens.Length; i++)
        {
            string tok = NonWorkplaceBuildingTokens[i];
            if ((!string.IsNullOrEmpty(buildingType) && buildingType.Contains(tok, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(buildingName) && buildingName.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Computes normalized issue tags for a single building (<c>no_worker</c>, <c>no_animal</c>, <c>needs_repair</c>).
    /// </summary>
    public static IReadOnlyList<string> BuildBuildingStatusIssues(
        int assignedWorkers,
        int maxWorkers,
        int assignedAnimals,
        int maxAnimals,
        float conditionPercent,
        string? buildingType = null,
        string? buildingName = null)
    {
        var issues = new List<string>(3);
        if (maxWorkers > 0 && assignedWorkers <= 0 && IsWorkplaceBuilding(buildingType, buildingName))
        {
            issues.Add("no_worker");
        }

        if (maxAnimals > 0 && assignedAnimals <= 0)
        {
            issues.Add("no_animal");
        }

        if (conditionPercent < 50f)
        {
            issues.Add("needs_repair");
        }

        return issues.Count == 0 ? Array.Empty<string>() : issues;
    }

    /// <summary>
    /// Builds a high-level list of village shortages/issues suitable for LLM prompts and UI badges.
    /// </summary>
    public static IReadOnlyList<string> BuildMissingSummary(
        float foodStock,
        float foodDemandPerDay,
        float waterStock,
        float waterDemandPerDay,
        float woodStock,
        float woodDemandPerDay,
        IReadOnlyList<VillageBuildingInfo> buildings)
    {
        var summary = new List<string>();
        if (foodStock > 0f && foodDemandPerDay > 0f && foodStock < foodDemandPerDay)
        {
            summary.Add("low_food");
        }

        if (waterStock > 0f && waterDemandPerDay > 0f && waterStock < waterDemandPerDay)
        {
            summary.Add("low_water");
        }

        if (woodStock > 0f && woodDemandPerDay > 0f && woodStock < woodDemandPerDay)
        {
            summary.Add("low_wood");
        }

        int noWorker = 0;
        int noAnimal = 0;
        int needsRepair = 0;
        for (int i = 0; i < buildings.Count; i++)
        {
            var issues = buildings[i].StatusIssues;
            if (issues == null)
            {
                continue;
            }

            for (int j = 0; j < issues.Count; j++)
            {
                switch (issues[j])
                {
                    case "no_worker": noWorker++; break;
                    case "no_animal": noAnimal++; break;
                    case "needs_repair": needsRepair++; break;
                }
            }
        }

        if (noWorker > 0) summary.Add($"no_worker:{noWorker}");
        if (noAnimal > 0) summary.Add($"no_animal:{noAnimal}");
        if (needsRepair > 0) summary.Add($"needs_repair:{needsRepair}");

        return summary.Count == 0 ? Array.Empty<string>() : summary;
    }

    private static bool TryReadWorkersStatsFunction(UObject villageMgr, out int workers, out int maxWorkers)
    {
        workers = 0;
        maxWorkers = 0;
        using var call = UFunctionCall.Create(villageMgr, "GetWorkersStats");
        if (!call.IsValid || !call.TryInvoke())
        {
            return false;
        }

        bool foundW = false;
        bool foundMax = false;
        foreach (string wName in new[] { "Workers", "CurrentWorkers", "AssignedWorkers", "WorkingWorkers", "Employed" })
        {
            if (call.TryGetResult<int>(out int w, wName) && w >= 0)
            {
                workers = w;
                foundW = true;
                break;
            }
        }

        foreach (string mName in new[] { "MaxWorkers", "AllWorkers", "TotalWorkers", "AvailableWorkers", "WorkSlots" })
        {
            if (call.TryGetResult<int>(out int mw, mName) && mw >= 0)
            {
                maxWorkers = mw;
                foundMax = true;
                break;
            }
        }

        return foundW && foundMax && maxWorkers > 0;
    }

    /// <summary>
    /// Converts a raw <c>BP_VillageManager_C.Total*ToConsume</c> per-tick consumption value
    /// (observed in 2.7.0.5 as <c>daily / 600</c>) into a daily demand rate.
    /// </summary>
    public static float NormalizeDailyDemandFromManager(float rawDemand, int populationCount)
    {
        if (!float.IsFinite(rawDemand) || rawDemand <= 0f)
        {
            return 0f;
        }

        if (populationCount >= 2 && rawDemand < populationCount * 2f)
        {
            return rawDemand * 600f;
        }

        return rawDemand;
    }

    private static IReadOnlyList<string> BuildVillageManagerMissingSummary(UObject? villageMgr, out bool hasAnyField)
    {
        hasAnyField = false;
        if (villageMgr == null || !villageMgr.IsValid)
        {
            return Array.Empty<string>();
        }

        var summary = new List<string>();
        (string Prop, string Tag)[] intCounters =
        [
            ("NoFood_People", "no_food_people"),
            ("NoWood_People", "no_wood_people"),
            ("NoWater_People", "no_water_people"),
            ("NoHome_People", "no_home_people"),
            ("NoFood_Animals", "no_food_animals"),
            ("NoHome_Animals", "no_home_animals"),
            ("LowMood_People", "low_mood_people"),
            ("TasksNoProgress", "tasks_no_progress"),
            ("TradesNoProgress", "trades_no_progress"),
            ("FarmShedNoProgress", "farm_shed_no_progress")
        ];

        foreach (var (prop, tag) in intCounters)
        {
            if (villageMgr.TryGetProperty<int>(prop, out int count))
            {
                hasAnyField = true;
                if (count > 0)
                {
                    summary.Add($"{tag}:{count}");
                }
            }
        }

        int toRepair = villageMgr.GetArrayCount("BuildingsForRepairing");
        if (toRepair < 0)
        {
            toRepair = villageMgr.GetArrayCount("BuildingsToRepair");
        }

        if (toRepair >= 0)
        {
            hasAnyField = true;
            if (toRepair > 0) summary.Add($"needs_repair:{toRepair}");
        }

        return summary.Count == 0 ? Array.Empty<string>() : summary;
    }

    private static bool TryReadFirstFloat(UObject? obj, out float value, params string[] names)
    {
        value = 0f;
        if (obj == null || !obj.IsValid)
        {
            return false;
        }

        foreach (string name in names)
        {
            if (obj.TryGetProperty<float>(name, out float f) && float.IsFinite(f))
            {
                value = MathF.Max(0f, f);
                return true;
            }

            if (obj.TryGetProperty<int>(name, out int i))
            {
                value = MathF.Max(0f, i);
                return true;
            }
        }

        return false;
    }

    private static float ReadFirstFloat(UObject? obj, params string[] names)
        => TryReadFirstFloat(obj, out float val, names) ? val : 0f;

    private static int ReadFirstInt(UObject? obj, params string[] names)
    {
        if (obj == null || !obj.IsValid)
        {
            return 0;
        }

        foreach (string name in names)
        {
            if (obj.TryGetProperty<int>(name, out int i))
            {
                return Math.Max(0, i);
            }
        }

        return 0;
    }

    private static string ReadFirstString(UObject? obj, params string[] names)
    {
        if (obj == null || !obj.IsValid)
        {
            return string.Empty;
        }

        foreach (string name in names)
        {
            if (obj.TryGetStringProperty(name, out string value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static readonly string[] VillageNamePropertyNames = { "VillageName", "TownName" };

    private static readonly string[] BuildingNamePropertyNames = { "CustomName", "BuildingName", "ID" };

    public bool AddDynastyReputation(float amount)
    {
        if (!NativeHostBridge.IsInitialized || amount == 0f || float.IsNaN(amount) || float.IsInfinity(amount))
        {
            return false;
        }

        var villageMgr = GameObjectResolver.FindVillageManager();
        if (villageMgr == null || !villageMgr.IsValid)
        {
            return false;
        }

        int delta = (int)MathF.Round(amount);
        if (delta == 0)
        {
            return false;
        }

        using (var call = UFunctionCall.Create(villageMgr, "AddDynastyReputation"))
        {
            if (call.IsValid)
            {
                call.Set("Amount", delta);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        int current = villageMgr.TryGetProperty<int>("DynastyReputation", out int dr) ? dr : 0;
        long updated = (long)current + delta;
        int clamped = updated < 0 ? 0 : (updated > int.MaxValue ? int.MaxValue : (int)updated);
        return villageMgr.TrySetProperty<int>("DynastyReputation", clamped);
    }

    public bool AssignVillagerToWorkplace(nint npcActorPtr, nint buildingActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || buildingActorPtr == 0)
        {
            return false;
        }

        var building = new UObject(buildingActorPtr);
        if (!building.IsValid)
        {
            return false;
        }

        using var call = UFunctionCall.Create(building, "AssignWorker");
        if (call.IsValid)
        {
            call.SetObject("NPC", npcActorPtr);
            if (call.TryInvoke())
            {
                return true;
            }
        }

        var npc = new UObject(npcActorPtr);
        return npc.IsValid && npc.TrySetProperty("WorkplaceReference", buildingActorPtr);
    }

    public bool AssignVillagerToHouse(nint npcActorPtr, nint houseActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || houseActorPtr == 0)
        {
            return false;
        }

        var house = new UObject(houseActorPtr);
        if (!house.IsValid)
        {
            return false;
        }

        using var call = UFunctionCall.Create(house, "AssignResident");
        if (call.IsValid)
        {
            call.SetObject("NPC", npcActorPtr);
            if (call.TryInvoke())
            {
                return true;
            }
        }

        var npc = new UObject(npcActorPtr);
        return npc.IsValid && npc.TrySetProperty("HouseReference", houseActorPtr);
    }

    public bool SetBuildingProductionFocus(nint buildingActorPtr, string recipeOrItemId, float intensityPercent)
    {
        if (!NativeHostBridge.IsInitialized || buildingActorPtr == 0 || string.IsNullOrWhiteSpace(recipeOrItemId)
            || float.IsNaN(intensityPercent) || float.IsInfinity(intensityPercent))
        {
            return false;
        }

        var building = new UObject(buildingActorPtr);
        if (!building.IsValid)
        {
            return false;
        }

        float clamped = Math.Clamp(intensityPercent, 0f, 100f);

        using var call = UFunctionCall.Create(building, "SetProductionIntensity");
        if (call.IsValid)
        {
            call.SetFName("RecipeName", recipeOrItemId.Trim())
                .Set("Intensity", clamped);
            if (call.TryInvoke())
            {
                return true;
            }
        }

        return building.WriteStringProperty("ProductionFocus", recipeOrItemId.Trim())
            && building.TrySetProperty("ProductionIntensity", clamped);
    }
}
