using Longhouse.Butter;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Internal helper for resolving live Medieval Dynasty UE4.27 actors, managers, and transforms safely.
/// </summary>
internal static class GameObjectResolver
{
    public const string InitPawnClassName = "P_InitPawn_C";
    public const string PlayerCharacterClassName = "BP_PlayerCharacter_C";
    public const string PlayerControllerClassName = "PC_Player_C";
    public const string GameModeClassName = "GM_MedievalDynasty_C";
    public const string GameInstanceClassName = "GI_MedievalDynasty_C";
    public const string TimeManagerClassName = "BP_TimeManager_C";
    public const string WeatherManagerClassName = "BP_WeatherManager_C";
    public const string VillageManagerClassName = "BP_VillageManager_C";
    public const string NpcBaseClassName = "BP_NPC_C";

    /// <summary>Legacy (Medieval Dynasty 2.1.x) building base class.</summary>
    public const string BuildingBaseClassName = "BP_MasterBuild_C";

    /// <summary>Medieval Dynasty 2.7.x building base class.</summary>
    public const string BuildingBaseClassNameNew = "BP_MasterBuilding_C";

    private static readonly string[] BuildingBaseClassNames =
    {
        BuildingBaseClassNameNew,
        BuildingBaseClassName
    };

    /// <summary>
    /// Returns <c>true</c> if the given <see cref="UObject"/> is Medieval Dynasty's menu/init pawn
    /// (<c>P_InitPawn_C</c>), which must never be treated as the gameplay player character.
    /// </summary>
    public static bool IsInitPawn(UObject? obj)
    {
        if (obj == null || !obj.IsValid)
        {
            return false;
        }

        string? className = obj.GetClass()?.GetName();
        if (string.Equals(className, InitPawnClassName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string name = obj.GetName();
        return name.Contains(InitPawnClassName, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, nint> SingletonCache = new(StringComparer.Ordinal);

    /// <summary>Clears cached singleton UObject pointers (call on save load / world transition).</summary>
    public static void InvalidateCaches()
    {
        lock (CacheLock)
        {
            SingletonCache.Clear();
        }
    }

    private static UObject? GetCachedSingleton(string key, Func<UObject?> resolver, Func<UObject, bool>? extraValidator = null)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        nint cachedPtr;
        lock (CacheLock)
        {
            SingletonCache.TryGetValue(key, out cachedPtr);
        }

        if (cachedPtr != 0 && NativeHostBridge.GetObjectClass(cachedPtr) != 0)
        {
            var cachedObj = new UObject(cachedPtr);
            if (extraValidator == null || extraValidator(cachedObj))
            {
                return cachedObj;
            }
        }

        var resolved = resolver();
        if (resolved != null && resolved.IsValid && (extraValidator == null || extraValidator(resolved)))
        {
            lock (CacheLock)
            {
                SingletonCache[key] = resolved.Address;
            }

            return resolved;
        }

        lock (CacheLock)
        {
            SingletonCache.Remove(key);
        }

        return null;
    }

    /// <summary>
    /// Resolves the live <c>BP_PlayerCharacter_C</c>, explicitly ignoring <c>P_InitPawn_C</c>.
    /// </summary>
    public static UObject? FindPlayerCharacter()
        => GetCachedSingleton(PlayerCharacterClassName, FindPlayerCharacterUncached, static obj => !IsInitPawn(obj));

    private static UObject? FindPlayerCharacterUncached()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        // Preferred path: PC_Player_C.PlayerCharacterReference
        var pc = FindPlayerController();
        if (pc != null && pc.IsValid)
        {
            var playerRef = pc.GetObjectProperty("PlayerCharacterReference")
                ?? pc.GetObjectProperty("AcknowledgedPawn")
                ?? pc.GetObjectProperty("Pawn");
            if (playerRef != null && playerRef.IsValid && !IsInitPawn(playerRef))
            {
                return playerRef;
            }
        }

        // Direct fallback: live BP_PlayerCharacter_C instance
        foreach (var candidate in FindLiveInstances(PlayerCharacterClassName))
        {
            if (candidate.IsValid && !IsInitPawn(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static UObject? FindPlayerController()
        => GetCachedSingleton(PlayerControllerClassName, static () =>
            FindFirstLiveInstance(PlayerControllerClassName)
            ?? FindFirstLiveInstance("PlayerController"));

    public static UObject? FindGameMode()
        => GetCachedSingleton(GameModeClassName, static () =>
            FindFirstLiveInstance(GameModeClassName)
            ?? UWorldQuery.FindFirstLiveInstance(GameModeClassName, persistentLevelOnly: false)
            ?? FindFirstLiveInstance("GameModeBase"));

    public static UObject? FindGameInstance()
        => GetCachedSingleton(GameInstanceClassName, static () =>
            UWorldQuery.FindFirstLiveInstance(GameInstanceClassName, persistentLevelOnly: false)
            ?? UWorldQuery.FindFirstLiveInstance("BP_GameInstance_C", persistentLevelOnly: false)
            ?? UWorldQuery.FindFirstLiveInstance("GameInstance", persistentLevelOnly: false));

    public static UObject? FindSystemsManager()
        => GetCachedSingleton("BP_SystemsManager_C", static () =>
            FindFirstLiveInstance("BP_SystemsManager_C")
            ?? UWorldQuery.FindFirstLiveInstance("BP_SystemsManager_C", persistentLevelOnly: false));

    public static UObject? GetStatsComponent(UObject? actor)
    {
        if (actor == null || !actor.IsValid)
        {
            return null;
        }

        return actor.GetObjectProperty("BP_CharacterStatsComponent")
            ?? actor.GetObjectProperty("CharacterStatsComponent")
            ?? actor.GetObjectProperty("StatsComponent");
    }

    public static UObject? GetRelationsComponent(UObject? actor)
    {
        if (actor == null || !actor.IsValid)
        {
            return null;
        }

        return actor.GetObjectProperty("BP_NPC_RelationsComponent")
            ?? actor.GetObjectProperty("BP_RelationsComponent")
            ?? actor.GetObjectProperty("NPCRelationsComponent")
            ?? actor.GetObjectProperty("RelationsComponent");
    }

    public static UObject? GetInventoryComponent(UObject? actor)
    {
        if (actor == null || !actor.IsValid)
        {
            return null;
        }

        return actor.GetObjectProperty("InventoryComponent")
            ?? actor.GetObjectProperty("BP_InventoryComponent")
            ?? actor.GetObjectProperty("Inventory");
    }

    public static bool IsRawUninitializedNpcName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        string trimmed = name.Trim();
        return trimmed.StartsWith("BP_NPC_C", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("BP_BaseCharacter_C", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("Default__", StringComparison.OrdinalIgnoreCase);
    }

    public static UObject? FindTimeManager()
        => GetCachedSingleton(TimeManagerClassName, FindTimeManagerUncached);

    private static UObject? FindTimeManagerUncached()
    {
        var candidates = new List<UObject>();
        var seen = new HashSet<nint>();

        void AddCandidate(UObject? obj)
        {
            if (obj != null && obj.IsValid && seen.Add(obj.Address))
            {
                candidates.Add(obj);
            }
        }

        // Primary path (2.7.0.5): BP_SystemsManager_C.TimeManagerReference (ObjectProperty, off 624).
        var sysMgr = FindSystemsManager();
        if (sysMgr != null && sysMgr.IsValid)
        {
            AddCandidate(sysMgr.GetObjectProperty("TimeManagerReference"));
        }

        // Fallback: all live BP_TimeManager_C instances (including non-persistent level).
        var instances = FindLiveInstances(TimeManagerClassName, persistentLevelOnly: false);
        for (int i = 0; i < instances.Count; i++)
        {
            AddCandidate(instances[i]);
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        UObject? lastValid = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var inst = candidates[i];
            if (!inst.IsValid)
            {
                continue;
            }

            lastValid = inst;
            if ((inst.TryGetProperty("Time", out StGameTime st)
                 || inst.TryGetProperty("ST_Time", out st)
                 || inst.TryGetProperty("CurrentTime", out st)
                 || inst.TryGetProperty("GameTime", out st))
                && st.IsValid
                && (st.Year > 1 || st.Season > 0 || st.NormalizedDay > 1))
            {
                return inst;
            }

            if ((inst.TryGetProperty<int>("Year", out int y) && y > 1)
                || (inst.TryGetProperty<int>("Season", out int s) && s > 0)
                || (inst.TryGetProperty<int>("Day", out int d) && d > 1))
            {
                return inst;
            }
        }

        return lastValid;
    }

    public static UObject? FindWeatherManager()
        => GetCachedSingleton(WeatherManagerClassName, static () =>
        {
            // 2.7.0.5: BP_SystemsManager_C.WeatherSystemReference (off=560).
            var sysMgr = FindSystemsManager();
            if (sysMgr != null && sysMgr.IsValid)
            {
                var weatherRef = sysMgr.GetObjectProperty("WeatherSystemReference");
                if (weatherRef != null && weatherRef.IsValid)
                {
                    return weatherRef;
                }
            }

            return FindFirstLiveInstance(WeatherManagerClassName)
                ?? UWorldQuery.FindFirstLiveInstance(WeatherManagerClassName, persistentLevelOnly: false)
                ?? FindFirstLiveInstance("BP_Weather_C");
        });

    /// <summary>
    /// Resolves the live HUD widget (<c>UI_HUD_C</c> in 2.7.x, <c>HUD_Player_C</c> in 2.1.x).
    /// </summary>
    public static UObject? FindHudWidget()
        => UWorldQuery.FindFirstLiveInstance("UI_HUD_C", persistentLevelOnly: false)
           ?? UWorldQuery.FindFirstLiveInstance("HUD_Player_C", persistentLevelOnly: false);

    public static UObject? FindVillageManager()
        => GetCachedSingleton(VillageManagerClassName, static () =>
            FindFirstLiveInstance(VillageManagerClassName)
            ?? FindSystemsManager());

    public static UObject? FindFirstLiveInstance(string className)
    {
        var list = FindLiveInstances(className);
        return list.Count > 0 ? list[0] : null;
    }

    /// <summary>
    /// Finds live non-CDO instances of <paramref name="className"/> via <see cref="UWorldQuery"/>.
    /// </summary>
    public static IReadOnlyList<UObject> FindLiveInstances(string className, bool persistentLevelOnly = true)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(className))
        {
            return Array.Empty<UObject>();
        }

        return UWorldQuery.FindLiveInstances(className, persistentLevelOnly);
    }

    /// <summary>
    /// Returns live building actors, supporting both the legacy <c>BP_MasterBuild_C</c> base class
    /// (Medieval Dynasty 2.1.x) and the newer <c>BP_MasterBuilding_C</c> base class (2.7.x).
    /// </summary>
    public static IReadOnlyList<UObject> FindLiveBuildings(bool persistentLevelOnly = true)
    {
        foreach (string className in BuildingBaseClassNames)
        {
            var instances = FindLiveInstances(className, persistentLevelOnly);
            if (instances.Count > 0)
            {
                return instances;
            }
        }

        return Array.Empty<UObject>();
    }

    /// <summary>
    /// Reads the live player character's <c>Ownership</c> byte (used in Medieval Dynasty 2.7.x
    /// to identify player-owned NPCs and buildings).
    /// </summary>
    public static bool TryGetPlayerOwnership(out byte playerOwnership)
    {
        playerOwnership = 0;
        var player = FindPlayerCharacter();
        if (player == null || !player.IsValid || IsInitPawn(player))
        {
            return false;
        }

        return player.TryGetProperty<byte>("Ownership", out playerOwnership);
    }

    /// <summary>
    /// Attempts to distinguish player-owned buildings from NPC town buildings in Medieval Dynasty
    /// 2.1.x and 2.7.x (where <c>BP_MasterBuilding_C</c> is shared by both).
    /// Returns <c>true</c> if explicitly player-owned, <c>false</c> if explicitly NPC/town-owned,
    /// or <c>null</c> if ownership cannot be determined from live UE properties.
    /// </summary>
    public static bool? TryIsPlayerOwnedBuilding(UObject? building)
    {
        if (building == null || !building.IsValid)
        {
            return null;
        }

        // 2.7.0.5: BP_MasterBuilding_C.Ownership (ByteProperty) matches BP_PlayerCharacter_C.Ownership.
        if (building.TryGetProperty<byte>("Ownership", out byte buildingOwn)
            && TryGetPlayerOwnership(out byte playerOwn))
        {
            return buildingOwn == playerOwn;
        }

        foreach (string flagName in new[] { "bIsPlayerBuilding", "IsPlayerBuilding", "bPlayerBuilding", "PlayerOwned", "bIsOwnedByPlayer" })
        {
            if (building.TryGetProperty<byte>(flagName, out byte flag))
            {
                return flag != 0;
            }
        }

        foreach (string npcFlag in new[] { "bIsNPCBuilding", "IsNPCBuilding", "bIsTownBuilding", "IsTownBuilding" })
        {
            if (building.TryGetProperty<byte>(npcFlag, out byte flag) && flag != 0)
            {
                return false;
            }
        }

        // In some builds, player buildings belong to VillageID == 0 or have a non-empty custom owner/village tag.
        if (building.TryGetProperty<int>("VillageID", out int villageId))
        {
            return villageId == 0;
        }

        if (building.TryGetProperty<int>("OwnerVillageID", out int ownerVillageId))
        {
            return ownerVillageId == 0;
        }

        return null;
    }

    public static GameVector3 GetActorLocation(UObject? actor)
    {
        if (actor == null || !actor.IsValid)
        {
            return GameVector3.Zero;
        }

        if (UWorldQuery.TryGetActorLocation(actor, out var pos))
        {
            return new GameVector3(pos.X, pos.Y, pos.Z);
        }

        if (actor.TryGetProperty<GameVector3>("Location", out var loc))
        {
            return loc;
        }

        return GameVector3.Zero;
    }

    public static FVector ToFVector(GameVector3 v) => new(v.X, v.Y, v.Z);
    public static GameVector3 FromFVector(FVector v) => new(v.X, v.Y, v.Z);
}
