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
        string villageName = villageMgr != null && villageMgr.TryGetStringProperty("VillageName", out var vn)
            ? vn
            : "Player Village";
        float rep = villageMgr != null && villageMgr.TryGetProperty<int>("DynastyReputation", out int dr) ? dr : 0f;
        int tax = villageMgr != null && villageMgr.TryGetProperty<int>("TaxToPay", out int tx) ? Math.Max(0, tx) : 0;

        var liveBuildings = GameObjectResolver.FindLiveInstances(GameObjectResolver.BuildingBaseClassName);
        var buildingInfos = new List<VillageBuildingInfo>(liveBuildings.Count);
        foreach (var b in liveBuildings)
        {
            string name = b.TryGetStringProperty("BuildingName", out var bn) && !string.IsNullOrEmpty(bn)
                ? bn
                : b.GetName();
            string type = b.GetClass()?.GetName() ?? "Building";
            int workers = b.TryGetProperty<int>("AssignedWorkersCount", out int w) ? Math.Max(0, w) : 0;
            int maxWorkers = b.TryGetProperty<int>("MaxWorkers", out int mw) ? Math.Max(0, mw) : 0;
            string focus = b.TryGetStringProperty("ProductionFocus", out var pf) ? pf : string.Empty;
            float cond = b.TryGetProperty<float>("Condition", out float hp) ? Math.Clamp(hp, 0f, 100f) : 100f;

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

        return new VillageOverviewSnapshot(
            villageName,
            pop,
            buildingInfos.Count,
            rep,
            tax,
            buildingInfos);
    }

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
