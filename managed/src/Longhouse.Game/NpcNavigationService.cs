using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Desired locomotion speed for NPC navigation commands.
/// </summary>
public enum NpcMoveSpeed
{
    Walk = 0,
    Jog = 1,
    Sprint = 2
}

/// <summary>
/// Service for overriding NPC routine AI, moving/following actors, orienting gaze, and resolving landmarks.
/// </summary>
public interface INpcNavigationService
{
    /// <summary>Pauses the NPC's vanilla daily routine AI / Behavior Tree so mods can issue movement commands.</summary>
    bool PauseRoutineAi(nint npcActorPtr);

    /// <summary>Resumes the NPC's vanilla daily routine AI / Behavior Tree.</summary>
    bool ResumeRoutineAi(nint npcActorPtr);

    /// <summary>Commands an NPC to follow a target actor at the given acceptance radius and speed.</summary>
    bool FollowActor(
        nint npcActorPtr,
        nint targetActorPtr,
        float acceptanceRadiusMeters = 2.5f,
        NpcMoveSpeed speed = NpcMoveSpeed.Jog);

    /// <summary>Commands an NPC to move to a world-space location.</summary>
    bool MoveToLocation(
        nint npcActorPtr,
        GameVector3 destination,
        float acceptanceRadiusMeters = 1.5f,
        NpcMoveSpeed speed = NpcMoveSpeed.Walk);

    /// <summary>Immediately halts any active AI movement on the NPC.</summary>
    bool StopMovement(nint npcActorPtr);

    /// <summary>Rotates the NPC to face <paramref name="targetLocation"/>.</summary>
    bool LookAt(nint npcActorPtr, GameVector3 targetLocation);

    /// <summary>
    /// Resolves a named village landmark or building (e.g., <c>"Tavern"</c>, <c>"Well"</c>, <c>"Gostovia"</c>)
    /// to its world-space coordinates, or <c>null</c> if not found.
    /// </summary>
    GameVector3? ResolveLandmarkOrBuilding(string nameOrQuery);
}

/// <summary>
/// Default implementation of <see cref="INpcNavigationService"/>.
/// </summary>
public sealed class NpcNavigationService : INpcNavigationService
{
    private readonly record struct SettlementLandmark(
        string MapKey,
        string CanonicalName,
        string RussianAlias,
        GameVector3 Coordinates);

    private static readonly SettlementLandmark[] KnownSettlements =
    [
        // Valley
        new("Valley", "Gostovia", "Гостовия", new GameVector3(20000f, 15000f, 0f)),
        new("Valley", "Borowo", "Борово", new GameVector3(-18000f, 45000f, 0f)),
        new("Valley", "Baranica", "Бараница", new GameVector3(-45000f, 95000f, 0f)),
        new("Valley", "Tutki", "Тутки", new GameVector3(-65000f, 50000f, 0f)),
        new("Valley", "Rolnica", "Рольница", new GameVector3(-125000f, 75000f, 0f)),
        new("Valley", "Denica", "Деница", new GameVector3(-75000f, -10000f, 0f)),
        new("Valley", "Lesnica", "Лесница", new GameVector3(-145000f, -55000f, 0f)),
        new("Valley", "Jezerica", "Езерица", new GameVector3(-65000f, -110000f, 0f)),
        new("Valley", "Hornica", "Горница", new GameVector3(75000f, -95000f, 0f)),
        new("Valley", "Branica", "Браница", new GameVector3(-55000f, 115000f, 0f)),
        // Oxbow
        new("Oxbow", "Piastovia", "Пястовия", new GameVector3(0f, 0f, 0f)),
        new("Oxbow", "Klonica", "Клоница", new GameVector3(-75000f, 65000f, 0f)),
        new("Oxbow", "Ostoya", "Остоя", new GameVector3(65000f, -65000f, 0f)),
        new("Oxbow", "Skauki", "Скауки", new GameVector3(-65000f, -65000f, 0f))
    ];

    private static readonly string[] LandmarkClassNames =
    [
        "BP_Tavern_C",
        "BP_Campfire_C",
        "BP_Well_C",
        "BP_Marker_C",
        "BP_Tavern",
        "BP_Campfire",
        "BP_Well",
        "BP_Marker"
    ];

    private readonly INpcService? _npcService;

    public NpcNavigationService()
        : this(null, null)
    {
    }

    public NpcNavigationService(IWorldEnvironmentService? worldEnv = null, INpcService? npcService = null)
    {
        _ = worldEnv;
        _npcService = npcService;
    }
    public bool PauseRoutineAi(nint npcActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var controller = GetAiController(npcActorPtr);
        if (controller == null || !controller.IsValid)
        {
            return false;
        }

        bool brainStoppedOrPaused = false;
        var brain = controller.GetObjectProperty("BrainComponent");
        if (brain != null && brain.IsValid)
        {
            brainStoppedOrPaused = TryInvokeReasonFunction(brain, "StopLogic", "LonghouseMod")
                || TryInvokeReasonFunction(brain, "PauseLogic", "LonghouseMod");
        }

        if (!TryInvokeZeroOrOptionalParams(controller, "K2_ClearFocus"))
        {
            TryInvokeZeroOrOptionalParams(controller, "ClearFocus");
        }

        bool stoppedMovement = controller.InvokeNoParams("StopMovement");
        return brainStoppedOrPaused || stoppedMovement;
    }

    public bool ResumeRoutineAi(nint npcActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var controller = GetAiController(npcActorPtr);
        if (controller == null || !controller.IsValid)
        {
            return false;
        }

        var brain = controller.GetObjectProperty("BrainComponent");
        if (brain == null || !brain.IsValid)
        {
            return false;
        }

        return TryInvokeZeroOrOptionalParams(brain, "RestartLogic")
            || TryInvokeReasonFunction(brain, "ResumeLogic", "LonghouseMod");
    }

    private static bool TryInvokeReasonFunction(UObject target, string funcName, string reason)
    {
        using var call = UFunctionCall.Create(target, funcName);
        if (!call.IsValid)
        {
            return false;
        }

        call.SetString("Reason", reason);
        return call.TryInvoke();
    }

    private static bool TryInvokeZeroOrOptionalParams(UObject target, string funcName)
    {
        using var call = UFunctionCall.Create(target, funcName);
        if (call.IsValid)
        {
            return call.TryInvoke();
        }

        return target.InvokeNoParams(funcName);
    }

    public bool FollowActor(
        nint npcActorPtr,
        nint targetActorPtr,
        float acceptanceRadiusMeters = 2.5f,
        NpcMoveSpeed speed = NpcMoveSpeed.Jog)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || targetActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        var controller = GetAiController(npcActorPtr);
        if (!npc.IsValid || controller == null || !controller.IsValid)
        {
            return false;
        }

        ApplyMoveSpeed(npc, speed);

        using var call = UFunctionCall.Create(controller, "MoveToActor");
        if (!call.IsValid)
        {
            return false;
        }

        call.SetObject("Goal", targetActorPtr)
            .Set("AcceptanceRadius", Math.Max(50f, acceptanceRadiusMeters * 100f))
            .Set<byte>("bStopOnOverlap", 1)
            .Set<byte>("bUsePathfinding", 1);
        return call.TryInvoke();
    }

    public bool MoveToLocation(
        nint npcActorPtr,
        GameVector3 destination,
        float acceptanceRadiusMeters = 1.5f,
        NpcMoveSpeed speed = NpcMoveSpeed.Walk)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        var controller = GetAiController(npcActorPtr);
        if (!npc.IsValid || controller == null || !controller.IsValid)
        {
            return false;
        }

        ApplyMoveSpeed(npc, speed);

        using var call = UFunctionCall.Create(controller, "MoveToLocation");
        if (!call.IsValid)
        {
            return false;
        }

        call.Set("Dest", GameObjectResolver.ToFVector(destination))
            .Set("AcceptanceRadius", Math.Max(25f, acceptanceRadiusMeters * 100f))
            .Set<byte>("bStopOnOverlap", 1)
            .Set<byte>("bUsePathfinding", 1);
        return call.TryInvoke();
    }

    public bool StopMovement(nint npcActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var controller = GetAiController(npcActorPtr);
        if (controller == null || !controller.IsValid)
        {
            return false;
        }

        return controller.InvokeNoParams("StopMovement");
    }

    public bool LookAt(nint npcActorPtr, GameVector3 targetLocation)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        var origin = GameObjectResolver.GetActorLocation(npc);
        float dx = targetLocation.X - origin.X;
        float dy = targetLocation.Y - origin.Y;
        float yawDegrees = MathF.Atan2(dy, dx) * (180f / MathF.PI);

        using var call = UFunctionCall.Create(npc, "K2_SetActorRotation");
        if (!call.IsValid)
        {
            return false;
        }

        call.Set("NewRotation", new FRotator(0f, yawDegrees, 0f))
            .Set<byte>("bTeleportPhysics", 0);
        return call.TryInvoke();
    }

    public GameVector3? ResolveLandmarkOrBuilding(string nameOrQuery)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(nameOrQuery))
        {
            return null;
        }

        string needle = nameOrQuery.Trim();

        // 1. Live player village buildings (BP_MasterBuilding_C in 2.7.x, BP_MasterBuild_C in 2.1.x)
        // Use RU <-> EN alias matching and pick the closest matching building to the player.
        var player = GameObjectResolver.FindPlayerCharacter();
        var playerLoc = player != null && player.IsValid ? GameObjectResolver.GetActorLocation(player) : (GameVector3?)null;
        GameVector3? bestMatchLoc = null;
        float bestDistSq = float.MaxValue;

        foreach (var building in GameObjectResolver.FindLiveBuildings())
        {
            string bName = GetBuildingDisplayName(building);
            string bType = building.GetClass()?.GetName() ?? string.Empty;
            if (!BuildingNameResolver.MatchesQuery(bName, needle) && !BuildingNameResolver.MatchesQuery(bType, needle))
            {
                continue;
            }

            var loc = GameObjectResolver.GetActorLocation(building);
            if (!playerLoc.HasValue)
            {
                return loc;
            }

            float dx = loc.X - playerLoc.Value.X;
            float dy = loc.Y - playerLoc.Value.Y;
            float dz = loc.Z - playerLoc.Value.Z;
            float distSq = dx * dx + dy * dy + dz * dz;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestMatchLoc = loc;
            }
        }

        if (bestMatchLoc.HasValue)
        {
            return bestMatchLoc.Value;
        }

        // 2. Known Valley & Oxbow settlement coordinates (EN + RU)
        if (TryGetKnownSettlementCoordinates(needle, DetectActiveMapHint(), out var settlementCoords))
        {
            return settlementCoords;
        }

        // 3. Live landmark actors (specific landmark classes, then general Actor query)
        var landmarkPos = FindLiveLandmarkLocation(needle);
        if (landmarkPos.HasValue)
        {
            return landmarkPos;
        }

        // 4. Live NPCs (BP_NPC_C), ignoring raw uninitialized actor names
        foreach (var npc in GameObjectResolver.FindLiveInstances(GameObjectResolver.NpcBaseClassName))
        {
            string? npcDisplayName = ResolveNpcDisplayName(npc);
            if (npcDisplayName != null &&
                !GameObjectResolver.IsRawUninitializedNpcName(npcDisplayName) &&
                npcDisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return GameObjectResolver.GetActorLocation(npc);
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a Valley or Oxbow settlement name (English or Russian) to approximate world-space coordinates.
    /// </summary>
    public static bool TryGetKnownSettlementCoordinates(
        string nameOrQuery,
        string? activeMapHint,
        out GameVector3 coordinates)
    {
        coordinates = default;
        if (string.IsNullOrWhiteSpace(nameOrQuery))
        {
            return false;
        }

        string needle = nameOrQuery.Trim();
        string? normalizedMap = NormalizeMapHint(activeMapHint);

        // Exact match first (preferring active map if specified)
        if (TryMatchSettlement(needle, normalizedMap, exactOnly: true, out coordinates))
        {
            return true;
        }

        // Partial substring match
        if (TryMatchSettlement(needle, normalizedMap, exactOnly: false, out coordinates))
        {
            return true;
        }

        // If a map hint filtered out a valid settlement name from the other map, allow fallback if exact match exists
        if (normalizedMap != null && TryMatchSettlement(needle, mapFilter: null, exactOnly: true, out coordinates))
        {
            return true;
        }

        return false;
    }

    private static bool TryMatchSettlement(
        string needle,
        string? mapFilter,
        bool exactOnly,
        out GameVector3 coordinates)
    {
        for (int i = 0; i < KnownSettlements.Length; i++)
        {
            ref readonly var entry = ref KnownSettlements[i];
            if (mapFilter != null && !string.Equals(entry.MapKey, mapFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool matched = exactOnly
                ? string.Equals(entry.CanonicalName, needle, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(entry.RussianAlias, needle, StringComparison.OrdinalIgnoreCase)
                : entry.CanonicalName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                  entry.RussianAlias.Contains(needle, StringComparison.OrdinalIgnoreCase);

            if (matched)
            {
                coordinates = entry.Coordinates;
                return true;
            }
        }

        coordinates = default;
        return false;
    }

    private static string? NormalizeMapHint(string? activeMapHint)
    {
        if (string.IsNullOrWhiteSpace(activeMapHint))
        {
            return null;
        }

        if (activeMapHint.Contains("Oxbow", StringComparison.OrdinalIgnoreCase))
        {
            return "Oxbow";
        }

        if (activeMapHint.Contains("Valley", StringComparison.OrdinalIgnoreCase) ||
            activeMapHint.Contains("Map_Gameplay", StringComparison.OrdinalIgnoreCase))
        {
            return "Valley";
        }

        return null;
    }

    private static string? DetectActiveMapHint()
    {
        string? giName = GameObjectResolver.FindGameInstance()?.GetFullName();
        if (NormalizeMapHint(giName) != null)
        {
            return giName;
        }

        string? gmName = GameObjectResolver.FindGameMode()?.GetFullName();
        if (NormalizeMapHint(gmName) != null)
        {
            return gmName;
        }

        string? tmName = GameObjectResolver.FindTimeManager()?.GetFullName();
        return NormalizeMapHint(tmName) != null ? tmName : null;
    }

    private static string GetBuildingDisplayName(UObject building)
    {
        if (building.TryGetStringProperty("BuildingName", out var bn) && !string.IsNullOrWhiteSpace(bn))
        {
            return bn;
        }

        if (building.TryGetStringProperty("Name", out var n) && !string.IsNullOrWhiteSpace(n))
        {
            return n;
        }

        return building.GetName();
    }

    private static GameVector3? FindLiveLandmarkLocation(string needle)
    {
        var keywords = ExpandLandmarkKeywords(needle);

        for (int c = 0; c < LandmarkClassNames.Length; c++)
        {
            var instances = GameObjectResolver.FindLiveInstances(LandmarkClassNames[c]);
            for (int i = 0; i < instances.Count; i++)
            {
                var actor = instances[i];
                if (ActorMatchesKeywords(actor, keywords) &&
                    UWorldQuery.TryGetActorLocation(actor, out var loc))
                {
                    return GameObjectResolver.FromFVector(loc);
                }
            }
        }

        var allActors = UWorldQuery.FindLiveInstances("Actor", persistentLevelOnly: true, maxObjects: 4096);
        for (int i = 0; i < allActors.Count; i++)
        {
            var actor = allActors[i];
            if (!actor.IsValid || GameObjectResolver.IsInitPawn(actor))
            {
                continue;
            }

            string actorName = actor.GetName();
            if (actorName.StartsWith("Default__", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ActorMatchesKeywords(actor, keywords) &&
                UWorldQuery.TryGetActorLocation(actor, out var loc))
            {
                return GameObjectResolver.FromFVector(loc);
            }
        }

        return null;
    }

    private static string[] ExpandLandmarkKeywords(string needle)
    {
        var list = new List<string>(2) { needle };

        if (needle.Contains("Inn", StringComparison.OrdinalIgnoreCase) ||
            needle.Contains("Таверна", StringComparison.OrdinalIgnoreCase) ||
            needle.Contains("Корчма", StringComparison.OrdinalIgnoreCase))
        {
            list.Add("Tavern");
        }
        else if (needle.Contains("Костер", StringComparison.OrdinalIgnoreCase) ||
                 needle.Contains("Костёр", StringComparison.OrdinalIgnoreCase))
        {
            list.Add("Campfire");
        }
        else if (needle.Contains("Колодец", StringComparison.OrdinalIgnoreCase))
        {
            list.Add("Well");
        }

        return list.ToArray();
    }

    private static bool ActorMatchesKeywords(UObject actor, string[] keywords)
    {
        string actorName = actor.GetName();
        string? className = actor.GetClass()?.GetName();
        actor.TryGetStringProperty("Name", out string propName);
        actor.TryGetStringProperty("DisplayName", out string displayName);

        for (int i = 0; i < keywords.Length; i++)
        {
            string kw = keywords[i];
            if ((!string.IsNullOrEmpty(actorName) && actorName.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(className) && className.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(propName) && propName.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(displayName) && displayName.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private string? ResolveNpcDisplayName(UObject npc)
    {
        if (_npcService != null)
        {
            var snap = _npcService.GetFromActor(npc.Address);
            if (snap != null && !string.IsNullOrWhiteSpace(snap.DisplayName))
            {
                return snap.DisplayName;
            }
        }

        var statsComp = GameObjectResolver.GetStatsComponent(npc);
        if (statsComp != null &&
            statsComp.TryGetStringProperty("Name", out var statsName) &&
            !string.IsNullOrWhiteSpace(statsName))
        {
            return statsName;
        }

        if (npc.TryGetStringProperty("NPCName", out var npcName) && !string.IsNullOrWhiteSpace(npcName))
        {
            return npcName;
        }

        if (npc.TryGetStringProperty("DisplayName", out var displayName) && !string.IsNullOrWhiteSpace(displayName))
        {
            return displayName;
        }

        return null;
    }

    private static UObject? GetAiController(nint npcActorPtr)
    {
        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return null;
        }

        return npc.GetObjectProperty("Controller")
            ?? npc.GetObjectProperty("AIController");
    }

    private static void ApplyMoveSpeed(UObject npc, NpcMoveSpeed speed)
    {
        var moveComp = npc.GetObjectProperty("CharacterMovement");
        if (moveComp == null || !moveComp.IsValid)
        {
            return;
        }

        float maxWalkSpeed = speed switch
        {
            NpcMoveSpeed.Walk => 150f,
            NpcMoveSpeed.Jog => 350f,
            NpcMoveSpeed.Sprint => 550f,
            _ => 200f
        };
        moveComp.TrySetProperty("MaxWalkSpeed", maxWalkSpeed);
    }
}
