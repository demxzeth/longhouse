using System.Runtime.InteropServices;
using System.Text;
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
    float ConditionPercent);

/// <summary>
/// High-level overview snapshot of the player's village.
/// </summary>
public sealed record VillageOverviewSnapshot(
    string VillageName,
    int PopulationCount,
    int BuildingCount,
    float DynastyReputation,
    int TaxOwedCoins,
    IReadOnlyList<VillageBuildingInfo> Buildings);

/// <summary>
/// Service for querying and managing the player's village, buildings, villager assignments, and dynasty reputation.
/// </summary>
public interface IVillageService
{
    /// <summary>Returns an overview of the player's village (safe empty snapshot when offline).</summary>
    VillageOverviewSnapshot GetPlayerVillageOverview();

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

        var villageMgr = GameObjectResolver.FindVillageManager();
        string villageName = ResolveVillageName(villageMgr);
        float rep = villageMgr != null && villageMgr.TryGetProperty<int>("DynastyReputation", out int dr) ? dr : 0f;
        int tax = ResolveTaxOwed(villageMgr);

        var liveBuildings = GameObjectResolver.FindLiveBuildings();
        var buildingInfos = new List<VillageBuildingInfo>(liveBuildings.Count);
        foreach (var b in liveBuildings)
        {
            string name = ResolveBuildingName(b);
            string type = b.GetClass()?.GetName() ?? "Building";
            var (workers, maxWorkers) = ResolveBuildingWorkerCounts(b);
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

            buildingInfos.Add(new VillageBuildingInfo(
                b.Address,
                name,
                type,
                GameObjectResolver.GetActorLocation(b),
                workers,
                maxWorkers,
                focus,
                cond));
        }

        int pop = 0;
        if (villageMgr != null && villageMgr.TryGetProperty<int>("PopulationCount", out int p))
        {
            pop = Math.Max(0, p);
        }
        else if (villageMgr != null && villageMgr.TryGetProperty<int>("Population", out int newP))
        {
            pop = Math.Max(0, newP);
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
        if (buildingCount == 0 && villageMgr != null && villageMgr.IsValid
            && villageMgr.TryGetProperty<int>("NumberOfBuildings", out int nb))
        {
            buildingCount = Math.Max(0, nb);
        }

        return new VillageOverviewSnapshot(
            villageName,
            pop,
            buildingCount,
            rep,
            tax,
            buildingInfos);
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

        return "Player Village";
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

    private static int ResolveTaxOwed(UObject? villageMgr)
    {
        if (villageMgr == null || !villageMgr.IsValid)
        {
            return 0;
        }

        if (villageMgr.TryGetProperty<int>("TaxToPay", out int legacyTax))
        {
            return Math.Max(0, legacyTax);
        }

        float total = 0f;
        if (villageMgr.TryGetProperty<float>("CurrentTax", out float current))
        {
            total += current;
        }

        if (villageMgr.TryGetProperty<float>("DebtTax", out float debt))
        {
            total += debt;
        }

        return total > 0f ? (int)MathF.Round(total) : 0;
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
