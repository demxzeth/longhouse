using Longhouse.Interop;

namespace Longhouse.UE5;

public readonly record struct ActorDistanceResult(UObject Actor, FVector Location, float DistanceCm);

/// <summary>
/// High-level world queries built on top of native <c>FindLiveInstances</c> (skipping CDOs and pending-kill objects).
/// </summary>
public static class UWorldQuery
{
    public static IReadOnlyList<UObject> FindLiveInstances(
        string className,
        bool persistentLevelOnly = true,
        int maxObjects = 4096)
    {
        if (string.IsNullOrWhiteSpace(className))
        {
            return Array.Empty<UObject>();
        }

        var uclass = UClass.Find(className);
        if (uclass == null || !uclass.IsValid)
        {
            return Array.Empty<UObject>();
        }

        return FindLiveInstances(uclass, persistentLevelOnly, maxObjects);
    }

    public static IReadOnlyList<UObject> FindLiveInstances(
        UClass targetClass,
        bool persistentLevelOnly = true,
        int maxObjects = 4096)
    {
        if (targetClass == null || !targetClass.IsValid)
        {
            return Array.Empty<UObject>();
        }

        var ptrs = NativeHostBridge.FindLiveInstances(targetClass.Address, persistentLevelOnly, maxObjects);
        if (ptrs.Length == 0)
        {
            return Array.Empty<UObject>();
        }

        var result = new List<UObject>(ptrs.Length);
        for (int i = 0; i < ptrs.Length; i++)
        {
            if (ptrs[i] != 0)
            {
                result.Add(new UObject(ptrs[i]));
            }
        }

        return result;
    }

    public static UObject? FindFirstLiveInstance(string className, bool persistentLevelOnly = true)
    {
        var instances = FindLiveInstances(className, persistentLevelOnly, maxObjects: 8);
        return instances.Count > 0 ? instances[0] : null;
    }

    public static bool TryGetActorLocation(UObject? actor, out FVector location)
    {
        location = default;
        if (actor == null || !actor.IsValid)
        {
            return false;
        }

        // Prefer AActor::K2_GetActorLocation()
        using (var call = UFunctionCall.Create(actor, "K2_GetActorLocation"))
        {
            if (call.IsValid && call.TryInvoke() && call.TryGetResult(out FVector pos))
            {
                location = pos;
                return true;
            }
        }

        // Fallback: RootComponent -> RelativeLocation
        var rootComp = actor.GetObjectProperty("RootComponent");
        if (rootComp != null && rootComp.TryGetProperty("RelativeLocation", out FVector relLoc))
        {
            location = relLoc;
            return true;
        }

        return false;
    }

    public static IReadOnlyList<ActorDistanceResult> FindActorsInRadius(
        FVector center,
        float radiusCm,
        string className = "Actor",
        bool persistentLevelOnly = true,
        int maxObjects = 4096)
    {
        if (radiusCm < 0f || string.IsNullOrWhiteSpace(className))
        {
            return Array.Empty<ActorDistanceResult>();
        }

        var candidates = FindLiveInstances(className, persistentLevelOnly, maxObjects);
        if (candidates.Count == 0)
        {
            return Array.Empty<ActorDistanceResult>();
        }

        float radiusSq = radiusCm * radiusCm;
        var results = new List<ActorDistanceResult>();
        for (int i = 0; i < candidates.Count; i++)
        {
            var actor = candidates[i];
            if (!TryGetActorLocation(actor, out var loc))
            {
                continue;
            }

            float distSq = FVector.DistanceSquared(center, loc);
            if (distSq <= radiusSq)
            {
                results.Add(new ActorDistanceResult(actor, loc, MathF.Sqrt(distSq)));
            }
        }

        results.Sort((a, b) => a.DistanceCm.CompareTo(b.DistanceCm));
        return results;
    }

    public static IReadOnlyList<ActorDistanceResult> FindActorsInRadius(
        UObject? centerActor,
        float radiusCm,
        string className = "Actor",
        bool persistentLevelOnly = true,
        int maxObjects = 4096)
    {
        if (!TryGetActorLocation(centerActor, out var center))
        {
            return Array.Empty<ActorDistanceResult>();
        }

        return FindActorsInRadius(center, radiusCm, className, persistentLevelOnly, maxObjects);
    }
}
