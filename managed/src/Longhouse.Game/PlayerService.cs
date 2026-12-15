using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// The six core Medieval Dynasty character skills.
/// </summary>
public enum PlayerSkillType
{
    Extraction = 0,
    Hunting = 1,
    Farming = 2,
    Diplomacy = 3,
    Survival = 4,
    Production = 5
}

/// <summary>
/// Player survival and vital statistics.
/// </summary>
public enum PlayerStatKind
{
    Health = 0,
    Stamina = 1,
    Food = 2,
    Water = 3,
    Temperature = 4,
    Poison = 5,
    Alcohol = 6,
    Dirtiness = 7
}

/// <summary>
/// Immutable snapshot of the player character's current state.
/// </summary>
public sealed record PlayerStateSnapshot(
    nint ActorPtr,
    string Name,
    GameVector3 Location,
    float Health,
    float MaxHealth,
    float Stamina,
    float MaxStamina,
    float Food,
    float Water,
    float Temperature,
    int Coins,
    float CurrentWeightKg,
    float MaxWeightKg,
    bool IsMounted,
    bool IsInCombat,
    IReadOnlyDictionary<PlayerSkillType, float> Skills);

/// <summary>
/// Event payload emitted when the player character receives damage.
/// </summary>
public sealed record PlayerDamagedEvent(
    nint PlayerActorPtr,
    float DamageAmount,
    string DamageType,
    nint InstigatorActorPtr);

/// <summary>
/// Service for reading and modifying the live player character (<c>BP_PlayerCharacter_C</c>,
/// explicitly ignoring <c>P_InitPawn_C</c>).
/// </summary>
public interface IPlayerService
{
    /// <summary>Raised when the player character takes damage.</summary>
    event Action<PlayerDamagedEvent>? PlayerDamaged;

    /// <summary>
    /// Resolves the live <c>BP_PlayerCharacter_C</c> actor, returning <c>null</c> when offline,
    /// in the main menu, or when only <c>P_InitPawn_C</c> exists.
    /// </summary>
    UObject? GetPlayerCharacter();

    /// <summary>Captures a complete snapshot of the player character's state, or <c>null</c> if unavailable.</summary>
    PlayerStateSnapshot? GetSnapshot();

    /// <summary>Adds experience/progress to one of the player's six skills.</summary>
    bool AddSkillProgress(PlayerSkillType skill, float amount);

    /// <summary>Adjusts a player survival/vital stat by <paramref name="delta"/> (clamped to valid bounds).</summary>
    bool AdjustStat(PlayerStatKind stat, float delta);
}

/// <summary>
/// Default implementation of <see cref="IPlayerService"/>.
/// </summary>
public sealed class PlayerService : IPlayerService, IDisposable
{
    private static readonly IReadOnlyDictionary<PlayerSkillType, string> SkillPropertyNames =
        new Dictionary<PlayerSkillType, string>
        {
            [PlayerSkillType.Extraction] = "ExtractionSkill",
            [PlayerSkillType.Hunting] = "HuntingSkill",
            [PlayerSkillType.Farming] = "FarmingSkill",
            [PlayerSkillType.Diplomacy] = "DiplomacySkill",
            [PlayerSkillType.Survival] = "SurvivalSkill",
            [PlayerSkillType.Production] = "ProductionSkill"
        };

    private static readonly IReadOnlyDictionary<PlayerStatKind, (string PropName, float Min, float Max)> StatSpecs =
        new Dictionary<PlayerStatKind, (string, float, float)>
        {
            [PlayerStatKind.Health] = ("Health", 0f, 100f),
            [PlayerStatKind.Stamina] = ("Stamina", 0f, 100f),
            [PlayerStatKind.Food] = ("Food", 0f, 100f),
            [PlayerStatKind.Water] = ("Water", 0f, 100f),
            [PlayerStatKind.Temperature] = ("Temperature", -40f, 60f),
            [PlayerStatKind.Poison] = ("Poison", 0f, 100f),
            [PlayerStatKind.Alcohol] = ("Alcohol", 0f, 100f),
            [PlayerStatKind.Dirtiness] = ("Dirtiness", 0f, 100f)
        };

    private readonly IEventBus? _eventBus;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private bool _disposed;

    public event Action<PlayerDamagedEvent>? PlayerDamaged;

    public PlayerService(
        IEventBus? eventBus = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null)
    {
        _eventBus = eventBus;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Player");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterDamageHooks(hooks);
        }
    }

    public UObject? GetPlayerCharacter()
        => GameObjectResolver.FindPlayerCharacter();

    public PlayerStateSnapshot? GetSnapshot()
    {
        var player = GetPlayerCharacter();
        if (player == null || !player.IsValid || GameObjectResolver.IsInitPawn(player))
        {
            return null;
        }

        string name = player.TryGetStringProperty("PlayerName", out var pn) && !string.IsNullOrEmpty(pn)
            ? pn
            : player.GetName();
        var location = GameObjectResolver.GetActorLocation(player);

        float health = ReadFloat(player, "Health", 100f);
        float maxHealth = ReadFloat(player, "MaxHealth", 100f);
        float stamina = ReadFloat(player, "Stamina", 100f);
        float maxStamina = ReadFloat(player, "MaxStamina", 100f);
        float food = ReadFloat(player, "Food", 100f);
        float water = ReadFloat(player, "Water", 100f);
        float temperature = ReadFloat(player, "Temperature", 20f);
        int coins = player.TryGetProperty<int>("Coins", out int c) ? c : 0;
        float weight = ReadFloat(player, "CurrentWeight", 0f);
        float maxWeight = ReadFloat(player, "MaxWeight", 35f);
        bool isMounted = player.TryGetProperty<byte>("bIsMounted", out byte mounted) && mounted != 0;
        bool isInCombat = player.TryGetProperty<byte>("bIsInCombat", out byte combat) && combat != 0;

        var skills = new Dictionary<PlayerSkillType, float>(6);
        foreach (var (skillType, propName) in SkillPropertyNames)
        {
            skills[skillType] = ReadFloat(player, propName, 0f);
        }

        return new PlayerStateSnapshot(
            player.Address,
            name,
            location,
            health,
            maxHealth,
            stamina,
            maxStamina,
            food,
            water,
            temperature,
            coins,
            weight,
            maxWeight,
            isMounted,
            isInCombat,
            skills);
    }

    public bool AddSkillProgress(PlayerSkillType skill, float amount)
    {
        if (amount == 0f || float.IsNaN(amount) || float.IsInfinity(amount))
        {
            return false;
        }

        var player = GetPlayerCharacter();
        if (player == null || !player.IsValid)
        {
            return false;
        }

        if (!SkillPropertyNames.TryGetValue(skill, out string? propName))
        {
            return false;
        }

        float current = ReadFloat(player, propName, 0f);
        float updated = Math.Max(0f, current + amount);
        return player.TrySetProperty(propName, updated);
    }

    public bool AdjustStat(PlayerStatKind stat, float delta)
    {
        if (delta == 0f || float.IsNaN(delta) || float.IsInfinity(delta))
        {
            return false;
        }

        var player = GetPlayerCharacter();
        if (player == null || !player.IsValid)
        {
            return false;
        }

        if (!StatSpecs.TryGetValue(stat, out var spec))
        {
            return false;
        }

        float current = ReadFloat(player, spec.PropName, spec.Max);
        float updated = Math.Clamp(current + delta, spec.Min, spec.Max);
        return player.TrySetProperty(spec.PropName, updated);
    }

    /// <summary>
    /// Publishes a <see cref="PlayerDamagedEvent"/> to subscribers and the shared event bus.
    /// </summary>
    public void NotifyPlayerDamaged(PlayerDamagedEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        PlayerDamaged?.Invoke(evt);
        _eventBus?.Publish(evt);
    }

    private static float ReadFloat(UObject obj, string propName, float fallback)
        => obj.TryGetProperty<float>(propName, out float val) ? val : fallback;

    private void TryRegisterDamageHooks(UFunctionHookRegistry hooks)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.PlayerService",
                "Function /Game/Blueprints/Player/BP_PlayerCharacter.BP_PlayerCharacter_C:ReceiveAnyDamage",
                UFunctionHookPhase.Postfix,
                OnPlayerDamagedHook));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Player damage hook not attached: {ex.Message}");
        }
    }

    private void OnPlayerDamagedHook(UFunctionHookContext ctx)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        var player = new UObject(ctx.UObject);
        if (GameObjectResolver.IsInitPawn(player))
        {
            return;
        }

        float damage = 0f;
        if (ctx.Params != 0)
        {
            unsafe
            {
                damage = *(float*)ctx.Params;
            }
        }

        NotifyPlayerDamaged(new PlayerDamagedEvent(
            ctx.UObject,
            Math.Max(0f, damage),
            "AnyDamage",
            0));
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
