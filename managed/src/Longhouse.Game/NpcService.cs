using System.Security.Cryptography;
using System.Text;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Gender classification used when computing a stable <c>PersistentNpcId</c>.
/// </summary>
public enum NpcGender
{
    Unknown = 0,
    Male = 1,
    Female = 2
}

/// <summary>
/// Immutable snapshot of an NPC's identity, state, and skills.
/// </summary>
public sealed record NpcSnapshot(
    nint ActorPtr,
    string PersistentNpcId,
    string DisplayName,
    NpcGender Gender,
    int BirthYear,
    int Age,
    int Affection,
    int Mood,
    string Role,
    string VillageName,
    bool IsPlayerVillager,
    GameVector3 Location,
    IReadOnlyDictionary<PlayerSkillType, float> Skills);

/// <summary>
/// Event payload emitted when the player gives a gift item to an NPC.
/// </summary>
public sealed record GiftGivenToNpcEvent(
    nint NpcActorPtr,
    string PersistentNpcId,
    string ItemRowName,
    int Quantity,
    int AffectionDelta);

/// <summary>
/// Service for inspecting and modifying Medieval Dynasty NPCs with deterministic persistent IDs.
/// </summary>
public interface INpcService
{
    /// <summary>Raised when the player gives a gift to an NPC.</summary>
    event Action<GiftGivenToNpcEvent>? GiftGivenToNpc;

    /// <summary>
    /// Computes a deterministic, save-stable identifier from <c>DisplayName + Gender + BirthYear</c>
    /// that survives actor reloads and pointer changes across sessions.
    /// </summary>
    string ComputePersistentNpcId(string displayName, NpcGender gender, int birthYear);

    /// <summary>Extracts an NPC snapshot from an active <c>UI_Dialogue_C</c> widget.</summary>
    NpcSnapshot? GetFromDialogue(nint dialogueWidgetPtr);

    /// <summary>Extracts an NPC snapshot from a live <c>BP_NPC_C</c> actor pointer.</summary>
    NpcSnapshot? GetFromActor(nint npcActorPtr);

    /// <summary>Searches live NPCs for one matching the given <paramref name="persistentNpcId"/>.</summary>
    NpcSnapshot? FindByPersistentId(string persistentNpcId);

    /// <summary>Finds all live NPCs within <paramref name="radiusMeters"/> of the player character.</summary>
    IReadOnlyList<NpcSnapshot> FindNearbyNpcs(float radiusMeters = 30f);

    /// <summary>Sets the NPC's affection value (clamped to 0–100).</summary>
    bool SetAffection(nint npcActorPtr, int affection);

    /// <summary>Sets the NPC's mood value (clamped to -100–100).</summary>
    bool SetMood(nint npcActorPtr, int mood);

    /// <summary>Sets or updates an NPC's skill level/progress.</summary>
    bool SetNpcSkillProgress(nint npcActorPtr, PlayerSkillType skill, float value);

    /// <summary>Recruits the target NPC into the player's village.</summary>
    bool RecruitToPlayerVillage(nint npcActorPtr);
}

/// <summary>
/// Default implementation of <see cref="INpcService"/>.
/// </summary>
public sealed class NpcService : INpcService, IDisposable
{
    private static readonly IReadOnlyDictionary<PlayerSkillType, string> NpcSkillProperties =
        new Dictionary<PlayerSkillType, string>
        {
            [PlayerSkillType.Extraction] = "ExtractionSkill",
            [PlayerSkillType.Hunting] = "HuntingSkill",
            [PlayerSkillType.Farming] = "FarmingSkill",
            [PlayerSkillType.Diplomacy] = "DiplomacySkill",
            [PlayerSkillType.Survival] = "SurvivalSkill",
            [PlayerSkillType.Production] = "ProductionSkill"
        };

    private readonly IPlayerService _playerService;
    private readonly IWorldEnvironmentService _worldEnv;
    private readonly IEventBus? _eventBus;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private bool _disposed;

    public event Action<GiftGivenToNpcEvent>? GiftGivenToNpc;

    public NpcService(
        IPlayerService playerService,
        IWorldEnvironmentService worldEnv,
        IEventBus? eventBus = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null)
    {
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _worldEnv = worldEnv ?? throw new ArgumentNullException(nameof(worldEnv));
        _eventBus = eventBus;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Npc");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterGiftHooks(hooks);
        }
    }

    /// <summary>
    /// Pure static helper computing a deterministic <c>npc_&lt;16-hex&gt;</c> persistent ID
    /// from <c>DisplayName + Gender + BirthYear</c>.
    /// </summary>
    public static string ComputeStablePersistentId(string displayName, NpcGender gender, int birthYear)
    {
        string cleanName = string.IsNullOrWhiteSpace(displayName)
            ? "unnamed"
            : displayName.Trim().ToLowerInvariant();
        string canonical = $"{cleanName}|{(int)gender}|{birthYear}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return $"npc_{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}";
    }

    public string ComputePersistentNpcId(string displayName, NpcGender gender, int birthYear)
        => ComputeStablePersistentId(displayName, gender, birthYear);

    public NpcSnapshot? GetFromDialogue(nint dialogueWidgetPtr)
    {
        if (!NativeHostBridge.IsInitialized || dialogueWidgetPtr == 0)
        {
            return null;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return null;
        }

        var npcActor = dialogue.GetObjectProperty("NPCReference")
            ?? dialogue.GetObjectProperty("TalkTarget")
            ?? dialogue.GetObjectProperty("NPCRef");
        if (npcActor != null && npcActor.IsValid)
        {
            return GetFromActor(npcActor.Address);
        }

        return null;
    }

    public NpcSnapshot? GetFromActor(nint npcActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return null;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return null;
        }

        string displayName = npc.TryGetStringProperty("NPCName", out var n) && !string.IsNullOrEmpty(n)
            ? n
            : (npc.TryGetStringProperty("DisplayName", out var dn) && !string.IsNullOrEmpty(dn) ? dn : npc.GetName());

        NpcGender gender = ReadGender(npc);
        int age = npc.TryGetProperty<int>("Age", out int a) ? Math.Max(0, a) : 25;
        int currentYear = _worldEnv.GetDateTime().Year;
        int birthYear = npc.TryGetProperty<int>("BirthYear", out int by) && by != 0
            ? by
            : currentYear - age;

        int affection = npc.TryGetProperty<int>("Affection", out int aff) ? aff : 0;
        int mood = npc.TryGetProperty<int>("Mood", out int m) ? m : 0;
        string role = npc.TryGetStringProperty("ProfessionName", out var prof) && !string.IsNullOrEmpty(prof)
            ? prof
            : (npc.TryGetStringProperty("Role", out var r) ? r : "Villager");
        string villageName = npc.TryGetStringProperty("VillageName", out var vn) ? vn : string.Empty;
        bool isPlayerVillager = npc.TryGetProperty<byte>("bIsPlayerVillager", out byte pv) && pv != 0;

        var loc = GameObjectResolver.GetActorLocation(npc);
        var skills = new Dictionary<PlayerSkillType, float>(6);
        foreach (var (skillType, propName) in NpcSkillProperties)
        {
            skills[skillType] = npc.TryGetProperty<float>(propName, out float val) ? val : 0f;
        }

        string persistentId = ComputeStablePersistentId(displayName, gender, birthYear);

        return new NpcSnapshot(
            npcActorPtr,
            persistentId,
            displayName,
            gender,
            birthYear,
            age,
            affection,
            mood,
            role,
            villageName,
            isPlayerVillager,
            loc,
            skills);
    }

    public NpcSnapshot? FindByPersistentId(string persistentNpcId)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(persistentNpcId))
        {
            return null;
        }

        foreach (var actor in GameObjectResolver.FindLiveInstances(GameObjectResolver.NpcBaseClassName))
        {
            var snap = GetFromActor(actor.Address);
            if (snap != null && string.Equals(snap.PersistentNpcId, persistentNpcId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return snap;
            }
        }

        return null;
    }

    public IReadOnlyList<NpcSnapshot> FindNearbyNpcs(float radiusMeters = 30f)
    {
        if (!NativeHostBridge.IsInitialized || radiusMeters <= 0f)
        {
            return Array.Empty<NpcSnapshot>();
        }

        var player = _playerService.GetPlayerCharacter();
        if (player == null || !player.IsValid)
        {
            return Array.Empty<NpcSnapshot>();
        }

        float radiusCm = radiusMeters * 100f;
        var nearby = UWorldQuery.FindActorsInRadius(player, radiusCm, GameObjectResolver.NpcBaseClassName);
        if (nearby.Count == 0)
        {
            return Array.Empty<NpcSnapshot>();
        }

        var results = new List<NpcSnapshot>(nearby.Count);
        foreach (var entry in nearby)
        {
            var snap = GetFromActor(entry.Actor.Address);
            if (snap != null)
            {
                results.Add(snap);
            }
        }

        return results;
    }

    public bool SetAffection(nint npcActorPtr, int affection)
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

        return npc.TrySetProperty("Affection", Math.Clamp(affection, 0, 100));
    }

    public bool SetMood(nint npcActorPtr, int mood)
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

        return npc.TrySetProperty("Mood", Math.Clamp(mood, -100, 100));
    }

    public bool SetNpcSkillProgress(nint npcActorPtr, PlayerSkillType skill, float value)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || float.IsNaN(value) || float.IsInfinity(value))
        {
            return false;
        }

        if (!NpcSkillProperties.TryGetValue(skill, out string? propName))
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        return npc.TrySetProperty(propName, Math.Clamp(value, 0f, 10f));
    }

    public bool RecruitToPlayerVillage(nint npcActorPtr)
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

        if (npc.InvokeNoParams("RecruitToVillage") || npc.InvokeNoParams("AddToPlayerVillage"))
        {
            return true;
        }

        return npc.TrySetProperty<byte>("bIsPlayerVillager", 1);
    }

    public void NotifyGiftGiven(GiftGivenToNpcEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        GiftGivenToNpc?.Invoke(evt);
        _eventBus?.Publish(evt);
    }

    private static NpcGender ReadGender(UObject npc)
    {
        if (npc.TryGetProperty<byte>("Gender", out byte g))
        {
            return g switch
            {
                0 => NpcGender.Male,
                1 => NpcGender.Female,
                _ => NpcGender.Unknown
            };
        }

        if (npc.TryGetProperty<byte>("bIsFemale", out byte isFemale))
        {
            return isFemale != 0 ? NpcGender.Female : NpcGender.Male;
        }

        return NpcGender.Unknown;
    }

    private void TryRegisterGiftHooks(UFunctionHookRegistry hooks)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.NpcService",
                "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C:GiveGift",
                UFunctionHookPhase.Postfix,
                OnGiveGiftHook));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Gift hook not attached: {ex.Message}");
        }
    }

    private void OnGiveGiftHook(UFunctionHookContext ctx)
    {
        if (ctx.UObject == 0)
        {
            return;
        }

        var snap = GetFromDialogue(ctx.UObject);
        if (snap == null)
        {
            return;
        }

        var dialogue = new UObject(ctx.UObject);
        string itemRow = dialogue.TryGetStringProperty("SelectedGiftItem", out var item) ? item : "Gift";
        NotifyGiftGiven(new GiftGivenToNpcEvent(snap.ActorPtr, snap.PersistentNpcId, itemRow, 1, 5));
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
