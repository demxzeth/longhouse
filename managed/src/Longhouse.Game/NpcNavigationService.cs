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

        var brain = controller.GetObjectProperty("BrainComponent");
        if (brain != null && brain.IsValid)
        {
            using var call = UFunctionCall.Create(brain, "PauseLogic");
            if (call.IsValid)
            {
                call.SetString("Reason", "LonghouseMod");
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return controller.InvokeNoParams("StopMovement");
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
        if (brain != null && brain.IsValid)
        {
            using var call = UFunctionCall.Create(brain, "ResumeLogic");
            if (call.IsValid)
            {
                call.SetString("Reason", "LonghouseMod");
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return false;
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
        foreach (var building in GameObjectResolver.FindLiveInstances(GameObjectResolver.BuildingBaseClassName))
        {
            string bName = building.TryGetStringProperty("BuildingName", out var bn) && !string.IsNullOrEmpty(bn)
                ? bn
                : building.GetName();
            if (bName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return GameObjectResolver.GetActorLocation(building);
            }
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
