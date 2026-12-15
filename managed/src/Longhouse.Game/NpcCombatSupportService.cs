using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Information about a nearby hostile actor (bandit or predator).
/// </summary>
public sealed record HostileTargetInfo(
    nint ActorPtr,
    string Name,
    string ClassName,
    GameVector3 Location,
    float DistanceMeters,
    float Health,
    bool IsAlive);

/// <summary>
/// Event payload emitted when a hostile actor is killed near the player.
/// </summary>
public sealed record HostileKilledNearbyEvent(
    nint HostileActorPtr,
    string HostileName,
    nint KillerActorPtr,
    GameVector3 Location);

/// <summary>
/// Service for companion combat awareness, hostile queries, and damage application via
/// <c>UGameplayStatics::ApplyDamage</c>.
/// </summary>
public interface INpcCombatSupportService
{
    /// <summary>Raised when a hostile actor is killed nearby.</summary>
    event Action<HostileKilledNearbyEvent>? HostileKilledNearby;

    /// <summary>Finds hostile actors (bandits, wolves, bears, boars, wisents) within <paramref name="radiusMeters"/>.</summary>
    IReadOnlyList<HostileTargetInfo> FindHostilesInRadius(GameVector3 origin, float radiusMeters = 30f);

    /// <summary>Attempts to command a companion NPC to natively attack <paramref name="targetActorPtr"/>.</summary>
    bool TryCommandNativeAttack(nint npcActorPtr, nint targetActorPtr);

    /// <summary>
    /// Applies a companion melee/ranged strike to <paramref name="targetActorPtr"/> by invoking
    /// <c>UGameplayStatics::ApplyDamage</c> via <see cref="UFunctionCall"/>.
    /// </summary>
    bool ApplyCompanionStrike(nint attackerActorPtr, nint targetActorPtr, float baseDamage);
}

/// <summary>
/// Default implementation of <see cref="INpcCombatSupportService"/>.
/// </summary>
public sealed class NpcCombatSupportService : INpcCombatSupportService, IDisposable
{
    private static readonly string[] HostileClassNames =
    {
        "BP_Bandit_C",
        "BP_Animal_Wolf_C",
        "BP_Animal_Bear_C",
        "BP_Animal_Boar_C",
        "BP_Animal_Wisent_C",
        "BP_Animal_Lynx_C"
    };

    private readonly IEventBus? _eventBus;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private bool _disposed;

    public event Action<HostileKilledNearbyEvent>? HostileKilledNearby;

    public NpcCombatSupportService(
        IEventBus? eventBus = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null)
    {
        _eventBus = eventBus;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Combat");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterCombatHooks(hooks);
        }
    }

    public IReadOnlyList<HostileTargetInfo> FindHostilesInRadius(GameVector3 origin, float radiusMeters = 30f)
    {
        if (!NativeHostBridge.IsInitialized || radiusMeters <= 0f)
        {
            return Array.Empty<HostileTargetInfo>();
        }

        float radiusCm = radiusMeters * 100f;
        var center = GameObjectResolver.ToFVector(origin);
        var results = new List<HostileTargetInfo>();

        foreach (string className in HostileClassNames)
        {
            var found = UWorldQuery.FindActorsInRadius(center, radiusCm, className);
            foreach (var entry in found)
            {
                float health = entry.Actor.TryGetProperty<float>("Health", out float hp) ? hp : 100f;
                bool isDead = entry.Actor.TryGetProperty<byte>("bIsDead", out byte dead) && dead != 0;
                bool isAlive = !isDead && health > 0f;

                results.Add(new HostileTargetInfo(
                    ActorPtr: entry.Actor.Address,
                    Name: entry.Actor.GetName(),
                    ClassName: className,
                    Location: GameObjectResolver.FromFVector(entry.Location),
                    DistanceMeters: entry.DistanceCm / 100f,
                    Health: health,
                    IsAlive: isAlive));
            }
        }

        results.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));
        return results;
    }

    public bool TryCommandNativeAttack(nint npcActorPtr, nint targetActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || targetActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        using (var call = UFunctionCall.Create(npc, "AttackTarget"))
        {
            if (call.IsValid)
            {
                call.SetObject("Target", targetActorPtr);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return npc.TrySetProperty("CombatTarget", targetActorPtr)
            && npc.InvokeNoParams("StartAttack");
    }

    public bool ApplyCompanionStrike(nint attackerActorPtr, nint targetActorPtr, float baseDamage)
    {
        if (!NativeHostBridge.IsInitialized || targetActorPtr == 0 || baseDamage <= 0f || float.IsNaN(baseDamage))
        {
            return false;
        }

        var staticsCdo = UObject.Find("/Script/Engine.Default__GameplayStatics")
            ?? UObject.Find("Default__GameplayStatics");
        if (staticsCdo == null || !staticsCdo.IsValid)
        {
            return false;
        }

        nint instigatorController = 0;
        if (attackerActorPtr != 0)
        {
            var attacker = new UObject(attackerActorPtr);
            instigatorController = attacker.GetObjectProperty("Controller")?.Address ?? 0;
        }

        using var call = UFunctionCall.Create(staticsCdo, "ApplyDamage");
        if (!call.IsValid)
        {
            return false;
        }

        call.SetObject("DamagedActor", targetActorPtr)
            .Set("BaseDamage", baseDamage)
            .SetObject("EventInstigator", instigatorController)
            .SetObject("DamageCauser", attackerActorPtr)
            .SetObject("DamageTypeClass", (nint)0);

        return call.TryInvoke();
    }

    public void NotifyHostileKilled(HostileKilledNearbyEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        HostileKilledNearby?.Invoke(evt);
        _eventBus?.Publish(evt);
    }

    private void TryRegisterCombatHooks(UFunctionHookRegistry hooks)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.NpcCombatSupportService",
                "Function /Game/Blueprints/Bandits/BP_Bandit.BP_Bandit_C:OnDeath",
                UFunctionHookPhase.Postfix,
                OnHostileDeathHook));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Combat hooks not attached: {ex.Message}");
        }
    }

    private void OnHostileDeathHook(UFunctionHookContext ctx)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        var hostile = new UObject(ctx.UObject);
        var loc = GameObjectResolver.GetActorLocation(hostile);
        NotifyHostileKilled(new HostileKilledNearbyEvent(
            ctx.UObject,
            hostile.GetName(),
            0,
            loc));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var h in _hooks)
        {
            h.Dispose();
        }

        _hooks.Clear();
    }
}
