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
    public const string TimeManagerClassName = "BP_TimeManager_C";
    public const string WeatherManagerClassName = "BP_WeatherManager_C";
    public const string VillageManagerClassName = "BP_VillageManager_C";
    public const string NpcBaseClassName = "BP_NPC_C";
    public const string BuildingBaseClassName = "BP_MasterBuild_C";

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

    /// <summary>
    /// Resolves the live <c>BP_PlayerCharacter_C</c>, explicitly ignoring <c>P_InitPawn_C</c>.
    /// </summary>
    public static UObject? FindPlayerCharacter()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        // Preferred path: PC_Player_C.PlayerCharacterReference
        foreach (var pc in FindLiveInstances(PlayerControllerClassName))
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

    public static UObject? FindTimeManager()
        => FindFirstLiveInstance(TimeManagerClassName);

    public static UObject? FindWeatherManager()
        => FindFirstLiveInstance(WeatherManagerClassName)
           ?? FindFirstLiveInstance("BP_Weather_C");

    public static UObject? FindVillageManager()
        => FindFirstLiveInstance(VillageManagerClassName)
           ?? FindFirstLiveInstance("BP_SystemsManager_C");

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
