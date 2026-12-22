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
    Dirtiness = 7,
    Cold = 8,
    Overheating = 9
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

    private readonly record struct StatSpec(
        string PrimaryProp,
        string? FallbackProp,
        float Min,
        float DefaultMax,
        bool IsNormalized);

    private static readonly IReadOnlyDictionary<PlayerStatKind, StatSpec> StatSpecs =
        new Dictionary<PlayerStatKind, StatSpec>
        {
            [PlayerStatKind.Health] = new("health", "Health", 0f, 1.0f, true),
            [PlayerStatKind.Stamina] = new("Stamina", "stamina", 0f, 1.0f, true),
            [PlayerStatKind.Food] = new("Food", "food", 0f, 1.0f, true),
            [PlayerStatKind.Water] = new("water", "Water", 0f, 1.0f, true),
            [PlayerStatKind.Temperature] = new("Temperature", null, -40f, 60f, false),
            [PlayerStatKind.Poison] = new("Poison", "poison", 0f, 1.0f, true),
            [PlayerStatKind.Alcohol] = new("Alcohol", "alcohol", 0f, 1.0f, true),
            [PlayerStatKind.Dirtiness] = new("Dirtiness", "dirtiness", 0f, 1.0f, true),
            [PlayerStatKind.Cold] = new("Cold", null, 0f, 1.0f, true),
            [PlayerStatKind.Overheating] = new("Overheating", null, 0f, 1.0f, true)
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

        var statsComp = GetStatsComponent(player);
        string name = ResolvePlayerName(player, statsComp);
        var location = GameObjectResolver.GetActorLocation(player);
        float health = ReadFloat(statsComp, player, "health", "Health", 1.0f);
        float maxHealth = ReadFloat(statsComp, player, "MaxHealth", null, health <= 1.05f ? 1.0f : 100f);
        float stamina = ReadFloat(statsComp, player, "Stamina", "stamina", 1.0f);
        float maxStamina = ReadFloat(statsComp, player, "MaxStamina", null, stamina <= 1.05f ? 1.0f : 100f);
        float food = ReadFloat(statsComp, player, "Food", "food", 1.0f);
        float water = ReadFloat(statsComp, player, "water", "Water", 1.0f);
        float temperature = ReadFloat(statsComp, player, "Temperature", null, 20f);
        int coins = player.TryGetProperty<int>("Coins", out int c) ? c : 0;
        float weight = ReadFloat(statsComp, player, "CurrentWeight", null, 0f);
        float maxWeight = ReadFloat(statsComp, player, "MaxWeight", null, 35f);
        bool isMounted = player.TryGetProperty<byte>("bIsMounted", out byte mounted) && mounted != 0;
        bool isInCombat = player.TryGetProperty<byte>("bIsInCombat", out byte combat) && combat != 0;

        var skills = new Dictionary<PlayerSkillType, float>(6);
        foreach (var (skillType, propName) in SkillPropertyNames)
        {
            skills[skillType] = ReadFloat(statsComp, player, propName, null, 0f);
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

        var statsComp = GetStatsComponent(player);
        using (var call = UFunctionCall.Create(statsComp, "SetSkillActualProgress"))
        {
            if (call.IsValid)
            {
                call.Set<byte>("SkillToUpdate", (byte)skill)
                    .Set("NewProgress", amount);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        if (!SkillPropertyNames.TryGetValue(skill, out string? propName))
        {
            return false;
        }

        float current = ReadFloat(statsComp, player, propName, null, 0f);
        float updated = Math.Max(0f, current + amount);
        return statsComp.TrySetProperty(propName, updated) || player.TrySetProperty(propName, updated);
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

        var statsComp = GetStatsComponent(player);
        bool found = TryReadFloat(
            statsComp,
            player,
            spec.PrimaryProp,
            spec.FallbackProp,
            out float current,
            out var target,
            out string propName);

        if (!found)
        {
            current = spec.DefaultMax;
        }

        float max = spec.IsNormalized
            ? (current <= 1.05f ? 1.0f : 100.0f)
            : spec.DefaultMax;

        float updated = Math.Clamp(current + delta, spec.Min, max);
        return target.TrySetProperty(propName, updated);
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

    /// <summary>
    /// Reads whether the player currently has the <c>IsInjured</c> status flag on <c>BP_CharacterStatsComponent</c>.
    /// </summary>
    public bool IsPlayerInjured() => ReadBoolStat("IsInjured");

    /// <summary>
    /// Reads whether the player currently has the <c>IsSick</c> status flag on <c>BP_CharacterStatsComponent</c>.
    /// </summary>
    public bool IsPlayerSick() => ReadBoolStat("IsSick");

    private bool ReadBoolStat(string propName)
    {
        var player = GetPlayerCharacter();
        if (player == null || !player.IsValid)
        {
            return false;
        }

        var statsComp = GetStatsComponent(player);
        if (statsComp.TryGetProperty<byte>(propName, out byte b))
        {
            return b != 0;
        }

        return statsComp.Address != player.Address
            && player.TryGetProperty<byte>(propName, out byte pb)
            && pb != 0;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="name"/> looks like a raw Unreal Engine object/actor
    /// identifier (e.g. <c>BP_PlayerCharacter_C_2147463912</c>, <c>Default__*</c>, <c>SK_*</c>)
    /// rather than a human-readable character name.
    /// </summary>
    public static bool IsRawUeActorName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        string trimmed = name.Trim();
        if (GameObjectResolver.IsRawUninitializedNpcName(trimmed))
        {
            return true;
        }

        return trimmed.StartsWith("BP_PlayerCharacter", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("BP_NPC", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("Default__", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("SK_", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("_C_", StringComparison.Ordinal);
    }

    private static string ResolvePlayerName(UObject player, UObject? statsComp)
    {
        string? name = TryReadHumanName(statsComp, "Name", "DisplayName", "CharacterName", "PlayerName")
            ?? TryReadHumanName(player, "PlayerName", "CharacterName", "DisplayName", "Name");
        if (name != null)
        {
            return name;
        }

        var playerState = player.GetObjectProperty("PlayerState")
            ?? GameObjectResolver.FindPlayerController()?.GetObjectProperty("PlayerState");
        if (playerState != null && playerState.IsValid)
        {
            name = TryReadHumanName(playerState, "PlayerNamePrivate", "PlayerName", "Name");
            if (name != null)
            {
                return name;
            }
        }

        return string.Empty;
    }

    private static string? TryReadHumanName(UObject? source, params string[] propNames)
    {
        if (source == null || !source.IsValid)
        {
            return null;
        }

        foreach (string prop in propNames)
        {
            if (source.TryGetStringProperty(prop, out string value) && !IsRawUeActorName(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static UObject GetStatsComponent(UObject player)
        => player.GetObjectProperty("BP_CharacterStatsComponent") ?? player;

    private static float ReadFloat(UObject statsComp, UObject player, string primaryProp, string? fallbackProp, float fallback)
        => TryReadFloat(statsComp, player, primaryProp, fallbackProp, out float val, out _, out _) ? val : fallback;

    private static bool TryReadFloat(
        UObject statsComp,
        UObject player,
        string primaryProp,
        string? fallbackProp,
        out float value,
        out UObject resolvedTarget,
        out string resolvedProp)
    {
        if (statsComp.TryGetProperty<float>(primaryProp, out value))
        {
            resolvedTarget = statsComp;
            resolvedProp = primaryProp;
            return true;
        }

        if (fallbackProp != null && statsComp.TryGetProperty<float>(fallbackProp, out value))
        {
            resolvedTarget = statsComp;
            resolvedProp = fallbackProp;
            return true;
        }

        if (statsComp.Address != player.Address)
        {
            if (player.TryGetProperty<float>(primaryProp, out value))
            {
                resolvedTarget = player;
                resolvedProp = primaryProp;
                return true;
            }

            if (fallbackProp != null && player.TryGetProperty<float>(fallbackProp, out value))
            {
                resolvedTarget = player;
                resolvedProp = fallbackProp;
                return true;
            }
        }

        value = 0f;
        resolvedTarget = statsComp;
        resolvedProp = primaryProp;
        return false;
    }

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
