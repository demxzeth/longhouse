using System.Globalization;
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
    IReadOnlyDictionary<PlayerSkillType, float> Skills,
    string? PartnerName = null,
    IReadOnlyList<string>? ChildrenNames = null,
    bool IsMerchant = false,
    bool IsPregnant = false,
    bool IsPartnerPregnant = false,
    string? PregnantRelativeName = null);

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

    /// <summary>Reads only the NPC's world-space location without scanning world objects or components.</summary>
    GameVector3? GetActorLocation(nint npcActorPtr);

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

    /// <summary>Refreshes <c>txt_Affection</c> and <c>txt_Mood</c> on an open <c>UI_Dialogue_C</c> widget.</summary>
    bool RefreshDialogueStats(nint dialogueWidgetPtr, nint npcActorPtr);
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

    private static readonly string[] MerchantProfessionKeywords =
    {
        "Merchant",
        "Trader",
        "Vendor",
        "Innkeeper",
        "Blacksmith",
        "Herbalist",
        "Seamstress",
        "Shopkeeper",
        "Торговец",
        "Кузнец",
        "Травник",
        "Трактирщик",
        "Портной",
        "Швея",
        "Лавочник"
    };

    private static readonly string[] MerchantComponentPropertyNames =
    {
        "ShopComponent",
        "TradeComponent",
        "MerchantInventory",
        "VendorInventory"
    };

    private readonly IPlayerService _playerService;
    private readonly IWorldEnvironmentService _worldEnv;
    private readonly IEventBus? _eventBus;
    private readonly IDialogueUiService? _dialogueUi;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private IDisposable? _saveLoadedSub;
    private int _npcMetaDumped;
    private int _npcProbeLogged;
    private bool _disposed;

    public event Action<GiftGivenToNpcEvent>? GiftGivenToNpc;

    public NpcService(
        IPlayerService playerService,
        IWorldEnvironmentService worldEnv,
        IEventBus? eventBus = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null,
        IDialogueUiService? dialogueUi = null)
    {
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _worldEnv = worldEnv ?? throw new ArgumentNullException(nameof(worldEnv));
        _eventBus = eventBus;
        _dialogueUi = dialogueUi;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Npc");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterGiftHooks(hooks);
        }

        if (_eventBus != null)
        {
            _saveLoadedSub = _eventBus.Subscribe<SaveLoadedEvent>(_ => Interlocked.Exchange(ref _npcProbeLogged, 0));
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

    public static bool IsRawUninitializedNpcName(string? name)
        => GameObjectResolver.IsRawUninitializedNpcName(name);

    /// <summary>
    /// Returns <c>true</c> if <paramref name="roleOrProfession"/> matches a known English or Russian
    /// merchant, vendor, or shopkeeper profession.
    /// </summary>
    public static bool IsMerchantProfessionName(string? roleOrProfession)
    {
        if (string.IsNullOrWhiteSpace(roleOrProfession))
        {
            return false;
        }

        string trimmed = roleOrProfession.Trim();
        for (int i = 0; i < MerchantProfessionKeywords.Length; i++)
        {
            if (trimmed.Contains(MerchantProfessionKeywords[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public NpcSnapshot? GetFromDialogue(nint dialogueWidgetPtr)
    {
        var snap = ResolveDialogueNpcCore(dialogueWidgetPtr);
        if (snap == null)
        {
            return null;
        }

        if (!snap.IsMerchant && _dialogueUi != null && _dialogueUi.IsMerchantDialogue(dialogueWidgetPtr))
        {
            snap = snap with
            {
                IsMerchant = true,
                Role = string.IsNullOrWhiteSpace(snap.Role) || string.Equals(snap.Role, "Villager", StringComparison.OrdinalIgnoreCase)
                    ? "Merchant / Trader"
                    : snap.Role
            };
        }

        return snap;
    }

    private NpcSnapshot? ResolveDialogueNpcCore(nint dialogueWidgetPtr)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        // Primary path: inspect player controller -> PlayerCharacterReference -> RelationsComponent -> InDialogueCharacter
        // as well as PC_Player_C's RelationsComponent (InDialogueCharacter, BaseCharacterReference, PlayersInDialogue).
        var pc = GameObjectResolver.FindPlayerController();
        if (pc != null && pc.IsValid)
        {
            var playerRef = pc.GetObjectProperty("PlayerCharacterReference")
                ?? pc.GetObjectProperty("AcknowledgedPawn")
                ?? pc.GetObjectProperty("Pawn");
            nint playerAddr = playerRef != null && playerRef.IsValid ? playerRef.Address : 0;

            if (playerRef != null && playerRef.IsValid && !GameObjectResolver.IsInitPawn(playerRef))
            {
                var playerRel = GameObjectResolver.GetRelationsComponent(playerRef);
                var snap = TryResolveDialogueNpcFromRelations(playerRel, playerAddr);
                if (snap != null)
                {
                    return snap;
                }
            }

            var pcRel = GameObjectResolver.GetRelationsComponent(pc);
            var pcRelSnap = TryResolveDialogueNpcFromRelations(pcRel, playerAddr);
            if (pcRelSnap != null)
            {
                return pcRelSnap;
            }

            var pcDirectSnap = TryResolveDialogueNpcFromRelations(pc, playerAddr);
            if (pcDirectSnap != null)
            {
                return pcDirectSnap;
            }
        }

        if (dialogueWidgetPtr == 0)
        {
            return null;
        }

        var dialogue = new UObject(dialogueWidgetPtr);
        if (!dialogue.IsValid)
        {
            return null;
        }

        // Secondary path: legacy widget object references
        var npcActor = dialogue.GetObjectProperty("NPCReference")
            ?? dialogue.GetObjectProperty("TalkTarget")
            ?? dialogue.GetObjectProperty("NPCRef");
        if (npcActor != null && npcActor.IsValid)
        {
            var snap = GetFromActor(npcActor.Address);
            if (snap != null)
            {
                return snap;
            }
        }

        // Fallback path: read SpeakerName from UI_Dialogue_C and match nearest live BP_NPC_C within 600 cm (6m)
        string? speakerName = dialogue.GetObjectProperty("SpeakerName")?.GetWidgetText();
        if (string.IsNullOrWhiteSpace(speakerName)
            && dialogue.TryGetStringProperty("SpeakerName", out var speakerProp))
        {
            speakerName = speakerProp;
        }

        if (!string.IsNullOrWhiteSpace(speakerName))
        {
            string trimmedSpeaker = speakerName.Trim();
            var player = _playerService.GetPlayerCharacter() ?? GameObjectResolver.FindPlayerCharacter();
            if (player != null && player.IsValid)
            {
                var nearby = UWorldQuery.FindActorsInRadius(player, 600f, GameObjectResolver.NpcBaseClassName);
                foreach (var entry in nearby)
                {
                    var snap = GetFromActor(entry.Actor.Address);
                    if (snap != null
                        && !GameObjectResolver.IsRawUninitializedNpcName(snap.DisplayName)
                        && string.Equals(snap.DisplayName.Trim(), trimmedSpeaker, StringComparison.OrdinalIgnoreCase))
                    {
                        return snap;
                    }
                }
            }
        }

        return null;
    }

    public GameVector3? GetActorLocation(nint npcActorPtr)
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

        if (UWorldQuery.TryGetActorLocation(npc, out var pos))
        {
            return new GameVector3(pos.X, pos.Y, pos.Z);
        }

        if (npc.TryGetProperty<GameVector3>("Location", out var loc))
        {
            return loc;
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

        var statsComp = GameObjectResolver.GetStatsComponent(npc);
        var relComp = GameObjectResolver.GetRelationsComponent(npc);
        DumpNpcMetadataOnce(npc, relComp, statsComp);

        string displayName = ResolveNpcDisplayName(npc, statsComp);
        NpcGender gender = ResolveNpcGender(npc, statsComp);
        int age = ResolveNpcAge(npc, statsComp);
        int currentYear = _worldEnv.GetDateTime().Year;
        int birthYear = npc.TryGetProperty<int>("BirthYear", out int by) && by != 0
            ? by
            : (statsComp != null && statsComp.IsValid && statsComp.TryGetProperty<int>("BirthYear", out int cby) && cby != 0
                ? cby
                : currentYear - age);

        int affection = ResolveNpcAffection(npc, relComp);
        int mood = ResolveNpcMood(npc, statsComp);
        string role = npc.TryGetStringProperty("ProfessionName", out var prof) && !string.IsNullOrEmpty(prof)
            ? prof
            : (npc.TryGetStringProperty("Role", out var r) ? r : "Villager");
        bool isPlayerVillager = ResolveIsPlayerVillager(npc, relComp, statsComp);
        bool isPregnant = ResolveIsPregnant(npc, relComp, statsComp, role);
        LogNpcProbeOnce(displayName, npc, relComp, statsComp, isPregnant, isPlayerVillager);

        var loc = GameObjectResolver.GetActorLocation(npc);
        string villageName = ResolveNpcVillageName(npc, relComp, isPlayerVillager, loc);
        bool isMerchant = DetectNpcIsMerchant(npc, relComp, role);

        var skills = new Dictionary<PlayerSkillType, float>(6);
        foreach (var (skillType, propName) in NpcSkillProperties)
        {
            skills[skillType] = npc.TryGetProperty<float>(propName, out float val) ? val : 0f;
        }

        string persistentId = ComputeStablePersistentId(displayName, gender, birthYear);
        var (partnerName, childrenNames, isPartnerPregnant, pregnantRelativeName) = ResolveNpcFamily(relComp);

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
            skills,
            partnerName,
            childrenNames,
            IsMerchant: isMerchant,
            IsPregnant: isPregnant,
            IsPartnerPregnant: isPartnerPregnant,
            PregnantRelativeName: pregnantRelativeName);
    }

    public NpcSnapshot? FindByPersistentId(string persistentNpcId)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(persistentNpcId))
        {
            return null;
        }

        string targetId = persistentNpcId.Trim();
        foreach (var actor in GameObjectResolver.FindLiveInstances(GameObjectResolver.NpcBaseClassName))
        {
            var snap = GetFromActor(actor.Address);
            if (snap != null
                && !GameObjectResolver.IsRawUninitializedNpcName(snap.DisplayName)
                && string.Equals(snap.PersistentNpcId, targetId, StringComparison.OrdinalIgnoreCase))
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

        // Fast path: filter by squared distance BEFORE constructing heavy NpcSnapshot objects.
        var playerLoc = GameObjectResolver.GetActorLocation(player);
        float radiusCm = radiusMeters * 100f;
        float radiusCmSq = radiusCm * radiusCm;
        var allNpcs = GameObjectResolver.FindLiveInstances(GameObjectResolver.NpcBaseClassName);
        if (allNpcs.Count == 0)
        {
            return Array.Empty<NpcSnapshot>();
        }

        var results = new List<NpcSnapshot>();
        for (int i = 0; i < allNpcs.Count; i++)
        {
            var actor = allNpcs[i];
            if (!actor.IsValid || actor.Address == player.Address)
            {
                continue;
            }

            var loc = GameObjectResolver.GetActorLocation(actor);
            float dx = loc.X - playerLoc.X;
            float dy = loc.Y - playerLoc.Y;
            float dz = loc.Z - playerLoc.Z;
            if (dx * dx + dy * dy + dz * dz > radiusCmSq)
            {
                continue;
            }

            var snap = GetFromActor(actor.Address);
            if (snap != null && !GameObjectResolver.IsRawUninitializedNpcName(snap.DisplayName))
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

        int clamped = Math.Clamp(affection, 0, 100);
        var relComp = GameObjectResolver.GetRelationsComponent(npc);
        bool updated = false;

        if (relComp != null && relComp.IsValid)
        {
            int current = relComp.TryGetProperty<int>("Affection", out int cur) ? cur : 0;
            int delta = clamped - current;
            if (delta > 0)
            {
                using var call = UFunctionCall.Create(relComp, "IncreaseAffection");
                if (call.IsValid)
                {
                    call.Set("Amount", delta)
                        .Set("Value", delta)
                        .Set("Delta", delta)
                        .Set("Affection", delta);
                    updated = call.TryInvoke();
                }
            }
            else if (delta < 0)
            {
                int absDelta = -delta;
                using var call = UFunctionCall.Create(relComp, "Decrease Affection");
                if (call.IsValid)
                {
                    call.Set("Amount", absDelta)
                        .Set("Value", absDelta)
                        .Set("Delta", absDelta)
                        .Set("Affection", absDelta);
                    updated = call.TryInvoke();
                }
            }

            if (relComp.TrySetProperty("Affection", clamped))
            {
                updated = true;
            }
        }
        else
        {
            updated = npc.TrySetProperty("Affection", clamped);
        }

        if (updated)
        {
            RefreshDialogueStats(0, npcActorPtr);
        }

        return updated;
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

        int clamped = Math.Clamp(mood, -100, 100);
        var statsComp = GameObjectResolver.GetStatsComponent(npc);
        bool updated;

        if (statsComp != null && statsComp.IsValid)
        {
            float moodFloat = clamped;
            bool currentSet = statsComp.TrySetProperty("CurrentMood", moodFloat);
            bool targetSet = statsComp.TrySetProperty("TargetMood", moodFloat);
            updated = currentSet || targetSet;
        }
        else
        {
            updated = npc.TrySetProperty("Mood", clamped);
        }

        if (updated)
        {
            RefreshDialogueStats(0, npcActorPtr);
        }

        return updated;
    }

    public bool RefreshDialogueStats(nint dialogueWidgetPtr, nint npcActorPtr)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return false;
        }

        var dialogue = dialogueWidgetPtr != 0
            ? new UObject(dialogueWidgetPtr)
            : UWorldQuery.FindFirstLiveInstance("UI_Dialogue_C", persistentLevelOnly: false);
        if (dialogue == null || !dialogue.IsValid)
        {
            return false;
        }

        var snap = npcActorPtr != 0
            ? GetFromActor(npcActorPtr)
            : GetFromDialogue(dialogue.Address);
        if (snap == null)
        {
            return false;
        }

        bool affectionUpdated = TryUpdateDialogueStatText(dialogue, "txt_Affection", snap.Affection);
        bool moodUpdated = TryUpdateDialogueStatText(dialogue, "txt_Mood", snap.Mood);
        return affectionUpdated || moodUpdated;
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

    private NpcSnapshot? TryResolveDialogueNpcFromRelations(UObject? source, nint playerAddr)
    {
        if (source == null || !source.IsValid)
        {
            return null;
        }

        string[] singleProps = { "InDialogueCharacter", "BaseCharacterReference" };
        foreach (string prop in singleProps)
        {
            var candidate = source.GetObjectProperty(prop);
            var snap = TryGetValidDialogueNpc(candidate, playerAddr);
            if (snap != null)
            {
                return snap;
            }
        }

        foreach (var entry in source.GetObjectArray("PlayersInDialogue"))
        {
            var snap = TryGetValidDialogueNpc(entry, playerAddr);
            if (snap != null)
            {
                return snap;
            }
        }

        return null;
    }

    private NpcSnapshot? TryGetValidDialogueNpc(UObject? candidate, nint playerAddr)
    {
        if (candidate == null || !candidate.IsValid)
        {
            return null;
        }

        if ((playerAddr != 0 && candidate.Address == playerAddr) || GameObjectResolver.IsInitPawn(candidate))
        {
            return null;
        }

        string? className = candidate.GetClass()?.GetName();
        if (string.Equals(className, GameObjectResolver.PlayerCharacterClassName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return GetFromActor(candidate.Address);
    }

    private static string ResolveNpcDisplayName(UObject npc, UObject? statsComp)
    {
        if (statsComp != null && statsComp.IsValid
            && statsComp.TryGetStringProperty("Name", out var compName)
            && !string.IsNullOrWhiteSpace(compName))
        {
            return compName.Trim();
        }

        if (npc.TryGetStringProperty("NPCName", out var npcName) && !string.IsNullOrWhiteSpace(npcName))
        {
            return npcName.Trim();
        }

        if (npc.TryGetStringProperty("DisplayName", out var displayName) && !string.IsNullOrWhiteSpace(displayName))
        {
            return displayName.Trim();
        }

        return npc.GetName();
    }

    private static NpcGender ResolveNpcGender(UObject npc, UObject? statsComp)
    {
        if (statsComp != null && statsComp.IsValid && statsComp.TryGetProperty<byte>("Sex", out byte sex))
        {
            if (sex == 0) return NpcGender.Male;
            if (sex == 1) return NpcGender.Female;
        }

        return ReadGender(npc);
    }

    public static int DecodeRawAge(float floatCandidate, int intCandidate, int defaultAge = 25)
    {
        if (!float.IsNaN(floatCandidate) && !float.IsInfinity(floatCandidate) && floatCandidate is >= 0f and <= 150f)
        {
            return (int)MathF.Floor(floatCandidate);
        }

        if (intCandidate is >= 0 and <= 150)
        {
            return intCandidate;
        }

        return defaultAge;
    }

    private static int ResolveNpcAge(UObject npc, UObject? statsComp)
    {
        if (TryReadFloatAge(statsComp, out int age) || TryReadFloatAge(npc, out age))
        {
            return age;
        }

        if (TryReadIntAge(statsComp, out age) || TryReadIntAge(npc, out age))
        {
            return age;
        }

        return 25;
    }

    private static bool TryReadFloatAge(UObject? target, out int age)
    {
        if (target != null && target.IsValid && target.TryGetProperty<float>("Age", out float floatAge)
            && !float.IsNaN(floatAge) && !float.IsInfinity(floatAge) && floatAge is >= 0f and <= 150f)
        {
            age = (int)MathF.Floor(floatAge);
            return true;
        }

        age = 0;
        return false;
    }

    private static bool TryReadIntAge(UObject? target, out int age)
    {
        if (target != null && target.IsValid && target.TryGetProperty<int>("Age", out int intAge)
            && intAge is >= 0 and <= 150)
        {
            age = intAge;
            return true;
        }

        age = 0;
        return false;
    }

    private static (string? PartnerName, IReadOnlyList<string> ChildrenNames, bool IsPartnerPregnant, string? PregnantRelativeName) ResolveNpcFamily(UObject? relComp)
    {
        if (relComp == null || !relComp.IsValid)
        {
            return (null, Array.Empty<string>(), false, null);
        }

        string? partnerName = null;
        bool isPartnerPregnant = false;
        string? pregnantRelativeName = null;

        var partner = relComp.GetObjectProperty("Partner");
        if (partner != null && partner.IsValid)
        {
            var partnerStats = GameObjectResolver.GetStatsComponent(partner);
            var partnerRel = GameObjectResolver.GetRelationsComponent(partner);
            string resolved = ResolveNpcDisplayName(partner, partnerStats);
            if (!GameObjectResolver.IsRawUninitializedNpcName(resolved))
            {
                partnerName = resolved;
            }

            if (ResolveIsPregnant(partner, partnerRel, partnerStats, string.Empty))
            {
                isPartnerPregnant = true;
                pregnantRelativeName = partnerName;
            }
        }

        if (!isPartnerPregnant)
        {
            var mother = relComp.GetObjectProperty("Mother");
            if (mother != null && mother.IsValid)
            {
                var motherStats = GameObjectResolver.GetStatsComponent(mother);
                var motherRel = GameObjectResolver.GetRelationsComponent(mother);
                if (ResolveIsPregnant(mother, motherRel, motherStats, string.Empty))
                {
                    string motherName = ResolveNpcDisplayName(mother, motherStats);
                    if (!GameObjectResolver.IsRawUninitializedNpcName(motherName))
                    {
                        pregnantRelativeName = motherName;
                    }
                }
            }
        }

        IReadOnlyList<string> childrenNames = Array.Empty<string>();
        var children = relComp.GetObjectArray("Children");
        if (children.Count > 0)
        {
            var uniqueNames = new List<string>(children.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child == null || !child.IsValid)
                {
                    continue;
                }

                string childName = ResolveNpcDisplayName(child, GameObjectResolver.GetStatsComponent(child));
                if (!GameObjectResolver.IsRawUninitializedNpcName(childName) && seen.Add(childName))
                {
                    uniqueNames.Add(childName);
                }
            }

            if (uniqueNames.Count > 0)
            {
                childrenNames = uniqueNames;
            }
        }

        return (partnerName, childrenNames, isPartnerPregnant, pregnantRelativeName);
    }

    private static int ResolveNpcAffection(UObject npc, UObject? relComp)
    {
        if (relComp != null && relComp.IsValid)
        {
            if (relComp.TryGetProperty<int>("Affection", out int relAffInt) && relAffInt > 0 && relAffInt <= 100)
            {
                return relAffInt;
            }

            using (var call = UFunctionCall.Create(relComp, "GetAffection"))
            {
                if (call.IsValid && call.TryInvoke())
                {
                    if (call.TryGetResult<int>(out int fnAffInt) && fnAffInt is >= 0 and <= 100)
                    {
                        return fnAffInt;
                    }

                    if (call.TryGetResult<float>(out float fnAffFloat)
                        && !float.IsNaN(fnAffFloat)
                        && fnAffFloat is >= 0f and <= 100f)
                    {
                        return (int)MathF.Round(fnAffFloat);
                    }
                }
            }

            if (relComp.TryGetProperty<float>("Affection", out float relAffFloat)
                && !float.IsNaN(relAffFloat)
                && relAffFloat is >= 0f and <= 100f)
            {
                return (int)MathF.Round(relAffFloat);
            }

            if (relComp.TryGetProperty<int>("Affection", out int relAffZero) && relAffZero == 0)
            {
                return 0;
            }
        }

        return npc.TryGetProperty<int>("Affection", out int npcAff) ? Math.Clamp(npcAff, 0, 100) : 0;
    }

    private static int ResolveNpcMood(UObject npc, UObject? statsComp)
    {
        if (statsComp != null && statsComp.IsValid)
        {
            if (statsComp.TryGetProperty<float>("CurrentMood", out float currentMood)
                && !float.IsNaN(currentMood)
                && !float.IsInfinity(currentMood))
            {
                return Math.Clamp((int)MathF.Round(currentMood), -100, 100);
            }

            if (statsComp.TryGetProperty<float>("TargetMood", out float targetMood)
                && !float.IsNaN(targetMood)
                && !float.IsInfinity(targetMood))
            {
                return Math.Clamp((int)MathF.Round(targetMood), -100, 100);
            }
        }

        return npc.TryGetProperty<int>("Mood", out int npcMood) ? Math.Clamp(npcMood, -100, 100) : 0;
    }

    private static readonly string[] PlayerVillagerBoolProps =
    [
        "bIsPlayerVillager",
        "IsPlayerVillager",
        "IsInPlayerVillage",
        "bIsVillager",
        "IsVillager",
        "BelongsToPlayerVillage",
        "IsPlayerOwned",
        "IsRecruited",
        "bRecruited",
        "IsInVillage"
    ];

    private void DumpNpcMetadataOnce(UObject npc, UObject? relComp, UObject? statsComp)
    {
        if (Interlocked.Exchange(ref _npcMetaDumped, 1) != 0)
        {
            return;
        }

        DumpClassMetadataOnce("BP_NPC", npc.GetClass());
        DumpClassMetadataOnce("RelationshipComponent", relComp?.GetClass());
        DumpClassMetadataOnce("StatsComponent", statsComp?.GetClass());
    }

    private void DumpClassMetadataOnce(string label, UClass? uclass)
    {
        if (uclass == null || !uclass.IsValid)
        {
            return;
        }

        string? meta = uclass.ExportMetadataJson();
        if (!string.IsNullOrWhiteSpace(meta))
        {
            _logger.Info($"[NpcService] {label} metadata dumped ({meta.Length} chars).");
            _logger.Debug($"[NpcService] {label} metadata: {meta}");
        }
    }

    private void LogNpcProbeOnce(string displayName, UObject npc, UObject? relComp, UObject? statsComp, bool isPregnant, bool isPlayerVillager)
    {
        if (Interlocked.Exchange(ref _npcProbeLogged, 1) != 0)
        {
            return;
        }

        byte charType = 255;
        bool hasCharType = statsComp != null && statsComp.IsValid && statsComp.TryGetProperty<byte>("CharacterType", out charType);
        float mood = float.NaN;
        if (statsComp != null && statsComp.IsValid)
        {
            statsComp.TryGetProperty<float>("CurrentMood", out mood);
        }

        bool hasIsPregByte = relComp != null && relComp.IsValid && relComp.TryGetProperty<byte>("IsPregnant", out byte isPregByte);
        byte rawIsPregByte = hasIsPregByte && relComp != null ? (relComp.TryGetProperty<byte>("IsPregnant", out byte pb) ? pb : (byte)0) : (byte)0;
        bool hasTimeToBirth = relComp != null && relComp.IsValid && relComp.TryGetProperty<int>("TimeToBirth", out int timeToBirth);
        int rawTimeToBirth = hasTimeToBirth && relComp != null ? (relComp.TryGetProperty<int>("TimeToBirth", out int tb) ? tb : 0) : 0;

        bool hasNpcOwn = npc.TryGetProperty<byte>("Ownership", out byte npcOwn);
        bool hasOutsideOwn = npc.TryGetProperty<byte>("OutsideOwnership", out byte outsideOwn);
        bool hasPlayerOwn = GameObjectResolver.TryGetPlayerOwnership(out byte playerOwn);

        var houseRef = npc.GetObjectProperty("HouseReference")
            ?? (relComp != null && relComp.IsValid ? relComp.GetObjectProperty("HouseReference") : null);
        var workRef = npc.GetObjectProperty("WorkPlaceReference")
            ?? npc.GetObjectProperty("WorkplaceReference")
            ?? (relComp != null && relComp.IsValid ? relComp.GetObjectProperty("WorkPlaceReference") : null);

        string houseOwnStr = houseRef != null && houseRef.IsValid && houseRef.TryGetProperty<byte>("Ownership", out byte hOwn)
            ? hOwn.ToString(CultureInfo.InvariantCulture)
            : "n/a";
        string workOwnStr = workRef != null && workRef.IsValid && workRef.TryGetProperty<byte>("Ownership", out byte wOwn)
            ? wOwn.ToString(CultureInfo.InvariantCulture)
            : "n/a";

        _logger.Info($"[NpcService] Probe '{displayName}': CharacterType={(hasCharType ? charType.ToString(CultureInfo.InvariantCulture) : "n/a")}, " +
            $"CurrentMood={(float.IsNaN(mood) ? "n/a" : mood.ToString("0.0", CultureInfo.InvariantCulture))}, " +
            $"NpcOwnership={(hasNpcOwn ? npcOwn.ToString(CultureInfo.InvariantCulture) : "n/a")}, " +
            $"OutsideOwnership={(hasOutsideOwn ? outsideOwn.ToString(CultureInfo.InvariantCulture) : "n/a")}, " +
            $"PlayerOwnership={(hasPlayerOwn ? playerOwn.ToString(CultureInfo.InvariantCulture) : "n/a")}, " +
            $"HouseOwnership={houseOwnStr}, WorkOwnership={workOwnStr}, " +
            $"IsPlayerVillager={isPlayerVillager}, " +
            $"HouseRef={(houseRef != null && houseRef.IsValid ? houseRef.GetName() : "none")}, " +
            $"WorkPlaceRef={(workRef != null && workRef.IsValid ? workRef.GetName() : "none")}, " +
            $"IsPregnantByte={(hasIsPregByte ? rawIsPregByte.ToString(CultureInfo.InvariantCulture) : "n/a")}, " +
            $"TimeToBirthInt={(hasTimeToBirth ? rawTimeToBirth.ToString(CultureInfo.InvariantCulture) : "n/a")}, " +
            $"IsPregnant={isPregnant}");
    }

    public static bool IsPregnantRoleName(string? role)
        => !string.IsNullOrWhiteSpace(role)
            && (role.Contains("Pregnant", StringComparison.OrdinalIgnoreCase)
                || role.Contains("Беремен", StringComparison.OrdinalIgnoreCase));

    private static bool ResolveIsPregnant(UObject npc, UObject? relComp, UObject? statsComp, string role)
    {
        if (IsPregnantRoleName(role))
        {
            return true;
        }

        // Confirmed in 2.7.0.5 live dump: BP_CharacterRelationsComponent_C.IsPregnant is BoolProperty (off 488, sz 1)
        // and TimeToBirth is IntProperty (off 448, sz 4) with a non-zero default on non-pregnant women.
        // Treat IsPregnant / bIsPregnant on relComp as authoritative and never infer pregnancy from TimeToBirth.
        if (relComp != null && relComp.IsValid)
        {
            if (relComp.TryGetProperty<byte>("IsPregnant", out byte rp))
            {
                return rp != 0;
            }

            if (relComp.TryGetProperty<byte>("bIsPregnant", out byte rbp))
            {
                return rbp != 0;
            }
        }

        string[] boolProps = ["bIsPregnant", "IsPregnant", "Pregnant"];
        foreach (string prop in boolProps)
        {
            if ((npc.TryGetProperty<byte>(prop, out byte b) && b != 0)
                || (statsComp != null && statsComp.IsValid && statsComp.TryGetProperty<byte>(prop, out byte sb) && sb != 0))
            {
                return true;
            }
        }

        if ((npc.TryGetProperty<float>("Pregnancy", out float np) && np > 0f)
            || (statsComp != null && statsComp.IsValid && statsComp.TryGetProperty<float>("Pregnancy", out float sp) && sp > 0f))
        {
            return true;
        }

        return false;
    }

    private static bool ResolveIsPlayerVillager(UObject npc, UObject? relComp, UObject? statsComp)
    {
        // 2.7.0.5: BP_BaseCharacter_C.Ownership (ByteProperty) matches BP_PlayerCharacter_C.Ownership,
        // and BP_MasterBuilding_C.Ownership on HouseReference / WorkPlaceReference confirms village membership.
        if (GameObjectResolver.TryGetPlayerOwnership(out byte playerOwn))
        {
            bool hasNpcOwn = npc.TryGetProperty<byte>("Ownership", out byte npcOwn);
            if (hasNpcOwn && npcOwn == playerOwn)
            {
                return true;
            }

            var houseRef = npc.GetObjectProperty("HouseReference")
                ?? (relComp != null && relComp.IsValid ? relComp.GetObjectProperty("HouseReference") : null);
            if (GameObjectResolver.TryIsPlayerOwnedBuilding(houseRef) == true)
            {
                return true;
            }

            var workRef = npc.GetObjectProperty("WorkPlaceReference")
                ?? npc.GetObjectProperty("WorkplaceReference")
                ?? (relComp != null && relComp.IsValid ? relComp.GetObjectProperty("WorkPlaceReference") : null);
            if (GameObjectResolver.TryIsPlayerOwnedBuilding(workRef) == true)
            {
                return true;
            }

            if (hasNpcOwn)
            {
                return false;
            }
        }

        // Legacy 2.1.1.2 fallback (and unit tests).
        foreach (string prop in PlayerVillagerBoolProps)
        {
            if ((npc.TryGetProperty<byte>(prop, out byte b) && b != 0)
                || (relComp != null && relComp.IsValid && relComp.TryGetProperty<byte>(prop, out byte rb) && rb != 0)
                || (statsComp != null && statsComp.IsValid && statsComp.TryGetProperty<byte>(prop, out byte sb) && sb != 0))
            {
                return true;
            }
        }

        return false;
    }

    private string ResolveNpcVillageName(UObject npc, UObject? relComp, bool isPlayerVillager, GameVector3 location)
    {
        if (npc.TryGetStringProperty("VillageName", out var vn) && !string.IsNullOrWhiteSpace(vn))
        {
            return vn.Trim();
        }

        if (isPlayerVillager)
        {
            var villageMgr = GameObjectResolver.FindVillageManager();
            if (villageMgr != null && villageMgr.IsValid)
            {
                if (villageMgr.TryGetStringProperty("VillageName", out var pvn) && !string.IsNullOrWhiteSpace(pvn))
                {
                    return pvn.Trim();
                }

                if (villageMgr.TryGetStringProperty("TownName", out var ptn) && !string.IsNullOrWhiteSpace(ptn))
                {
                    return ptn.Trim();
                }
            }

            return "Player Village";
        }

        if (TryReadSettlementReferenceName(npc, out var npcSettlement)
            || TryReadSettlementReferenceName(relComp, out npcSettlement))
        {
            return npcSettlement;
        }

        return _worldEnv.ResolveNearestSettlement(location) ?? string.Empty;
    }

    private static bool TryReadSettlementReferenceName(UObject? source, out string settlementName)
    {
        settlementName = string.Empty;
        if (source == null || !source.IsValid)
        {
            return false;
        }

        var settlementRef = source.GetObjectProperty("SettlementReference");
        if (settlementRef == null || !settlementRef.IsValid)
        {
            return false;
        }

        string[] propNames = { "VillageName", "TownName", "SettlementName", "DisplayName", "Name" };
        foreach (string prop in propNames)
        {
            if (settlementRef.TryGetStringProperty(prop, out var value)
                && !string.IsNullOrWhiteSpace(value)
                && !GameObjectResolver.IsRawUninitializedNpcName(value))
            {
                settlementName = value.Trim();
                return true;
            }
        }

        return false;
    }

    private static bool DetectNpcIsMerchant(UObject npc, UObject? relComp, string role)
    {
        if (IsMerchantProfessionName(role))
        {
            return true;
        }

        return HasMerchantComponentOrFlag(npc) || HasMerchantComponentOrFlag(relComp);
    }

    private static bool HasMerchantComponentOrFlag(UObject? target)
    {
        if (target == null || !target.IsValid)
        {
            return false;
        }

        foreach (string compProp in MerchantComponentPropertyNames)
        {
            var comp = target.GetObjectProperty(compProp);
            if (comp != null && comp.IsValid)
            {
                return true;
            }
        }

        if ((target.TryGetProperty<byte>("bIsMerchant", out byte isMerchantByte) && isMerchantByte != 0)
            || (target.TryGetProperty<byte>("IsTrader", out byte isTraderByte) && isTraderByte != 0))
        {
            return true;
        }

        if (target.TryGetStringProperty("MerchantType", out string merchantTypeStr))
        {
            string trimmed = merchantTypeStr.Trim();
            if (!string.IsNullOrEmpty(trimmed)
                && !string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        else if (target.GetClass()?.TryGetPropertyOffset("MerchantType", out _, out int elemSize) == true)
        {
            if (elemSize == 1 && target.TryGetProperty<byte>("MerchantType", out byte mtByte) && mtByte != 0)
            {
                return true;
            }

            if (elemSize == 4 && target.TryGetProperty<int>("MerchantType", out int mtInt) && mtInt > 0)
            {
                return true;
            }

            if (elemSize == 8 && target.TryGetProperty<FName>("MerchantType", out FName mtName)
                && !mtName.IsNone
                && !string.Equals(mtName.ToString(), "None", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryUpdateDialogueStatText(UObject dialogue, string widgetPropName, int value)
    {
        var widget = dialogue.GetObjectProperty(widgetPropName);
        if (widget == null || !widget.IsValid)
        {
            return false;
        }

        string? existing = widget.GetWidgetText();
        string text = existing != null && existing.Contains('%')
            ? $"{value.ToString(CultureInfo.InvariantCulture)}%"
            : value.ToString(CultureInfo.InvariantCulture);

        using (var call = UFunctionCall.Create(widget, "SetText"))
        {
            if (call.IsValid)
            {
                call.SetString("InText", text);
                if (call.TryInvoke())
                {
                    return true;
                }
            }
        }

        return widget.InvokeWithFText("SetText", text);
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
        _saveLoadedSub?.Dispose();
        _saveLoadedSub = null;
        foreach (var h in _hooks)
        {
            h.Dispose();
        }

        _hooks.Clear();
    }
}
