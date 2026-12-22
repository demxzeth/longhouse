using System.Text.Json;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// High-level expressive emotes that can be played on Medieval Dynasty NPCs.
/// </summary>
public enum NpcEmoteKind
{
    Wave = 0,
    Nod = 1,
    ShakeHead = 2,
    Cheer = 3,
    Laugh = 4,
    Shrug = 5,
    Point = 6,
    Bow = 7,
    Sit = 8,
    Clap = 9
}

/// <summary>
/// Service for querying NPC workstation/furniture occupancy and triggering emotes or AnimMontages.
/// </summary>
public interface INpcAnimationService
{
    /// <summary>Returns <c>true</c> if the NPC is currently seated or using a furniture/workstation slot.</summary>
    bool IsUsingFurnitureOrWorkstation(nint npcActorPtr);

    /// <summary>Plays a high-level emote animation on the target NPC.</summary>
    bool PlayEmote(nint npcActorPtr, NpcEmoteKind emote);

    /// <summary>
    /// Plays a high-level emote on the target NPC, verifying real playback and returning
    /// a diagnostic reason when the emote cannot be played.
    /// </summary>
    bool PlayNpcEmote(nint npcActorPtr, NpcEmoteKind emote, out string diagnosticReason);

    /// <summary>
    /// Inspects live emote capabilities (E_EmoteType, ST_MontagesSettings, BP_NPC / AnimInstance
    /// emote functions/properties, and filtered UAnimMontage assets).
    /// </summary>
    IReadOnlyList<string> DumpEmoteCapabilities();

    /// <summary>Plays a named UE4 <c>UAnimMontage</c> on the target NPC's skeletal mesh anim instance.</summary>
    bool PlayAnimMontageByName(nint npcActorPtr, string montageName, float playRate = 1.0f);

    /// <summary>Stops any active emote or montage on the target NPC.</summary>
    bool StopActiveEmote(nint npcActorPtr, float blendOutSeconds = 0.25f);

    /// <summary>
    /// Refreshes and returns all discovered non-excluded NPC AnimMontage names in the live world.
    /// Useful for diagnostics on new game versions (e.g. Medieval Dynasty 2.7.0.5).
    /// </summary>
    IReadOnlyList<string> DumpAvailableMontages(bool forceRefresh = true);

    /// <summary>
    /// Builds a best-effort mapping from each <see cref="NpcEmoteKind"/> to the closest live AnimMontage name.
    /// </summary>
    IReadOnlyDictionary<NpcEmoteKind, string?> BuildLiveEmoteMap(bool forceRefresh = false);
}

/// <summary>
/// Default implementation of <see cref="INpcAnimationService"/>.
/// </summary>
public sealed class NpcAnimationService : INpcAnimationService
{
    private readonly record struct CachedMontage(nint Address, string Name, string FullName);

    private static readonly IReadOnlyDictionary<NpcEmoteKind, string[]> EmoteMontageMap =
        new Dictionary<NpcEmoteKind, string[]>
        {
            [NpcEmoteKind.Wave] = ["AM_NPC_Wave", "Wave", "Greet", "Hello", "AM_Idle_LookAroundLively_NPC", "AM_Marketplace_1_NPC"],
            [NpcEmoteKind.Nod] = ["AM_NPC_Nod", "Nod", "Agree", "Yes", "AM_Idle_Rest1_NPC", "AM_Marketplace_2_NPC"],
            [NpcEmoteKind.ShakeHead] = ["AM_NPC_ShakeHead", "Shake", "Disagree", "No", "AM_Tavern_UnSuccessfulOrder1_NPC"],
            [NpcEmoteKind.Cheer] = ["AM_NPC_Cheer", "Cheer", "Celebrate", "Happy", "AM_Marketplace_3_NPC", "AM_Idle_Rest2_NPC"],
            [NpcEmoteKind.Laugh] = ["AM_NPC_Laugh", "Laugh", "Chuckle", "AM_Marketplace_4_NPC", "AM_Idle_Rest3_NPC"],
            [NpcEmoteKind.Shrug] = ["AM_NPC_Shrug", "Shrug", "AM_Tavern_UnSuccessfulOrder1_NPC", "AM_Idle_LookAroundLively_NPC"],
            [NpcEmoteKind.Point] = ["AM_NPC_Point", "Point", "AM_Marketplace_1_NPC", "AM_Marketplace_2_NPC"],
            [NpcEmoteKind.Bow] = ["AM_NPC_Bow", "Bow", "AM_Idle_AfterWork1_NPC", "AM_Idle_Rest1_NPC"],
            [NpcEmoteKind.Sit] = ["AM_NPC_Sit", "Sit", "AM_Sit_SitDown_NPC"],
            [NpcEmoteKind.Clap] = ["AM_NPC_Clap", "Clap", "Applaud", "AM_Marketplace_3_NPC", "AM_Marketplace_4_NPC"]
        };

    private static readonly string[] ExcludedMontageTokens =
    [
        "Animal", "Horse", "Mount", "Wolf", "Boar", "Bear", "Deer", "Wisent", "Bison",
        "Fox", "Rabbit", "Badger", "Moose", "Lynx", "Bird", "Chicken", "Pig", "Sheep",
        "Goat", "Cow", "Donkey", "Player", "FPP", "_FP", "1P_", "_1P", "FirstPerson", "Camera",
        "Fists", "Stagger", "Attack"
    ];

    private static readonly string[] EmoteKeywordTokens =
    [
        "Emote", "Wave", "Nod", "Shake", "Cheer", "Laugh", "Shrug", "Point",
        "Bow", "Sit", "Clap", "Talk", "Greet", "Gesture", "Idle", "Dialogue"
    ];

    private readonly ILogger _logger;
    private readonly object _cacheLock = new();
    private readonly List<CachedMontage> _montageCache = new();
    private nint _emoteEnumCache;
    private bool _emoteEnumLookedUp;
    private readonly Dictionary<string, nint> _montageStructCache = new(StringComparer.OrdinalIgnoreCase);

    public NpcAnimationService(ILogger? logger = null)
    {
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.NpcAnimation");
    }

    /// <summary>
    /// Returns <c>true</c> if the montage name or full name belongs to an animal, mount, player,
    /// first-person, or camera montage that is incompatible with NPC skeletal meshes.
    /// </summary>
    public static bool IsExcludedNpcMontage(string? name, string? fullName)
    {
        for (int i = 0; i < ExcludedMontageTokens.Length; i++)
        {
            string token = ExcludedMontageTokens[i];
            if ((!string.IsNullOrEmpty(name) && name.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(fullName) && fullName.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Selects the best matching montage name from <paramref name="availableNames"/> for the ranked
    /// <paramref name="candidates"/> (exact name match -&gt; ends-with match -&gt; case-insensitive substring match,
    /// preferring NPC/dialogue/emote montages when multiple candidates match).
    /// </summary>
    public static string? FindBestMontageMatch(IEnumerable<string> availableNames, IReadOnlyList<string> candidates)
    {
        if (availableNames == null || candidates == null || candidates.Count == 0)
        {
            return null;
        }

        var names = new List<string>();
        foreach (string raw in availableNames)
        {
            if (!string.IsNullOrWhiteSpace(raw) && !IsExcludedNpcMontage(raw, null))
            {
                names.Add(raw);
            }
        }

        if (names.Count == 0)
        {
            return null;
        }

        var cleanCandidates = new List<string>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(candidates[i]))
            {
                cleanCandidates.Add(candidates[i].Trim());
            }
        }

        if (cleanCandidates.Count == 0)
        {
            return null;
        }

        // 1. Exact match (ranked by candidate order)
        for (int c = 0; c < cleanCandidates.Count; c++)
        {
            string candidate = cleanCandidates[c];
            for (int n = 0; n < names.Count; n++)
            {
                if (string.Equals(names[n], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return names[n];
                }
            }
        }

        // 2. Ends-with match (ranked by candidate order, then montage preference score)
        for (int c = 0; c < cleanCandidates.Count; c++)
        {
            string candidate = cleanCandidates[c];
            string? best = PickBestScoredMatch(
                names,
                candidate,
                static (name, cand) => name.EndsWith(cand, StringComparison.OrdinalIgnoreCase));
            if (best != null)
            {
                return best;
            }
        }

        // 3. Case-insensitive substring match (ranked by candidate order, then montage preference score)
        for (int c = 0; c < cleanCandidates.Count; c++)
        {
            string candidate = cleanCandidates[c];
            string? best = PickBestScoredMatch(
                names,
                candidate,
                static (name, cand) => name.Contains(cand, StringComparison.OrdinalIgnoreCase));
            if (best != null)
            {
                return best;
            }
        }

        return null;
    }

    private static string? PickBestScoredMatch(
        IReadOnlyList<string> names,
        string candidate,
        Func<string, string, bool> predicate)
    {
        string? best = null;
        int bestScore = int.MinValue;

        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i];
            if (!predicate(name, candidate))
            {
                continue;
            }

            int score = ScoreMontageName(name, candidate);
            if (best == null ||
                score > bestScore ||
                (score == bestScore && (name.Length < best.Length ||
                    (name.Length == best.Length && StringComparer.OrdinalIgnoreCase.Compare(name, best) < 0))))
            {
                best = name;
                bestScore = score;
            }
        }

        return best;
    }

    private static int ScoreMontageName(string name, string candidate)
    {
        int score = 0;
        if (name.Contains("NPC", StringComparison.OrdinalIgnoreCase))
        {
            score += 100;
        }

        if (name.Contains("Emote", StringComparison.OrdinalIgnoreCase))
        {
            score += 60;
        }

        if (name.Contains("Dialogue", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Dialog", StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
        }

        if (name.Contains("AM_", StringComparison.OrdinalIgnoreCase))
        {
            score += 30;
        }

        if (name.Contains("Montage", StringComparison.OrdinalIgnoreCase))
        {
            score += 10;
        }

        if (name.Contains("Player", StringComparison.OrdinalIgnoreCase) &&
            !candidate.Contains("Player", StringComparison.OrdinalIgnoreCase))
        {
            score -= 50;
        }

        return score;
    }

    public bool IsUsingFurnitureOrWorkstation(nint npcActorPtr)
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

        if (npc.TryGetProperty<byte>("bIsSitting", out byte sitting) && sitting != 0)
        {
            return true;
        }

        if (npc.TryGetProperty<byte>("IsUsingFurniture", out byte usingFurniture) && usingFurniture != 0)
        {
            return true;
        }

        if (npc.TryGetProperty<byte>("bIsInDialogue", out byte inDialogue) && inDialogue != 0)
        {
            // During active dialogue NPCs are free to perform dialogue body gestures.
            return false;
        }

        if (npc.TryGetProperty<byte>("bIsWorking", out byte working) && working != 0)
        {
            return true;
        }

        if (npc.TryGetProperty<byte>("IsWorking", out byte isWorking) && isWorking != 0)
        {
            return true;
        }

        var workstation = npc.GetObjectProperty("CurrentWorkstation")
            ?? npc.GetObjectProperty("OccupiedFurniture")
            ?? npc.GetObjectProperty("InteractionTarget");
        return workstation != null && workstation.IsValid;
    }

    public bool PlayEmote(nint npcActorPtr, NpcEmoteKind emote)
        => PlayNpcEmote(npcActorPtr, emote, out _);

    public bool PlayNpcEmote(nint npcActorPtr, NpcEmoteKind emote, out string diagnosticReason)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            diagnosticReason = "native_runtime_not_initialized";
            return false;
        }

        if (npcActorPtr == 0)
        {
            diagnosticReason = "null_npc_actor";
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            diagnosticReason = "invalid_npc_actor";
            return false;
        }

        if (!EmoteMontageMap.TryGetValue(emote, out string[]? candidates) || candidates.Length == 0)
        {
            diagnosticReason = $"unsupported_emote:{emote}";
            return false;
        }

        // 1. Check native emote functions on BP_NPC (using E_EmoteType byte enum value when accepted).
        foreach (string funcName in NativeEmoteFunctionNames)
        {
            using var emoteCall = UFunctionCall.Create(npc, funcName);
            if (!emoteCall.IsValid)
            {
                continue;
            }

            byte emoteByte = (byte)emote;
            emoteCall.Set("EmoteType", emoteByte)
                .Set("Emote", emoteByte)
                .Set("InEmote", emoteByte);
            if (emoteCall.TryInvoke())
            {
                var animInstance = TryGetAnimInstance(npc);
                if (IsAnyMontagePlaying(animInstance))
                {
                    diagnosticReason = $"played_via_native_function:{funcName}";
                    _logger.Info($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Outcome=played, Reason={diagnosticReason}.");
                    return true;
                }

                _logger.Debug($"PlayNpcEmote: Native function '{funcName}' invoked for Emote={emote} on NPC=0x{npcActorPtr:X}, but AnimInstance reports no active montage.");
            }
        }

        // 2. Fallback to AnimMontage resolution via cache / ST_MontagesSettings catalog.
        string? matched = FindBestMontageMatch(GetCachedMontageNames(forceRefresh: false), candidates);
        if (matched == null)
        {
            // Force one refresh in case the map finished loading after the last scan.
            matched = FindBestMontageMatch(GetCachedMontageNames(forceRefresh: true), candidates);
        }

        if (matched == null)
        {
            if (TryPlayDialogueBpiRandom(npc))
            {
                diagnosticReason = "played_via_dialogue_bpi_random";
                _logger.Info($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Outcome=played, Reason={diagnosticReason}.");
                return true;
            }

            var emoteEnum = FindEmoteEnumCached();
            bool hasSettingsStruct = FindMontageStructCached("/Game/Blueprints/Core/Structures/ST_MontagesSettings.ST_MontagesSettings", "ST_MontagesSettings") != 0;
            var availableMatches = GetCachedMontageNames(forceRefresh: false)
                .Where(n => EmoteKeywordTokens.Any(tok => n.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                .Take(5)
                .ToList();
            string matchesHint = availableMatches.Count > 0 ? $", EmoteMatches=[{string.Join(", ", availableMatches)}]" : string.Empty;
            diagnosticReason = $"no_matching_montage_for:{emote} (E_EmoteType={(emoteEnum != 0 ? "present" : "missing")}, ST_MontagesSettings={(hasSettingsStruct ? "present" : "missing")}{matchesHint})";
            _logger.Info($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Outcome=failed, Reason={diagnosticReason}.");
            return false;
        }

        _logger.Debug($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Matched=\"{matched}\".");
        if (PlayAnimMontageByName(npcActorPtr, matched, 1.0f))
        {
            var animInstance = TryGetAnimInstance(npc);
            bool verifiedPlaying = animInstance == null || !animInstance.IsValid || IsAnyMontagePlaying(animInstance);
            if (verifiedPlaying)
            {
                diagnosticReason = $"played_montage:{matched}";
                _logger.Info($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Selected=\"{matched}\", Outcome=played.");
                return true;
            }

            diagnosticReason = $"montage_did_not_start:{matched}";
            _logger.Warn($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Selected=\"{matched}\", Outcome=failed, Reason={diagnosticReason}.");
            return false;
        }

        diagnosticReason = $"montage_play_rejected:{matched}";
        _logger.Info($"PlayNpcEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Selected=\"{matched}\", Outcome=failed, Reason={diagnosticReason}.");
        return false;
    }

    public IReadOnlyList<string> DumpEmoteCapabilities()
    {
        var report = new List<string>();
        if (!NativeHostBridge.IsInitialized)
        {
            report.Add("NativeHostBridge: offline");
            return report;
        }

        nint emoteEnumPtr = FindEmoteEnumCached(forceRefresh: true);
        if (emoteEnumPtr != 0)
        {
            var emoteEnum = new UObject(emoteEnumPtr);
            report.Add($"E_EmoteType: found at 0x{emoteEnumPtr:X} ({emoteEnum.GetFullName()})");
        }
        else
        {
            report.Add("E_EmoteType: not found");
        }

        (string FullPath, string ShortName)[] structTargets =
        [
            ("/Game/Blueprints/Core/Structures/ST_MontagesSettings.ST_MontagesSettings", "ST_MontagesSettings"),
            ("/Game/Blueprints/Core/Structures/ST_MontagesSettingsEnum.ST_MontagesSettingsEnum", "ST_MontagesSettingsEnum"),
            ("/Game/Blueprints/Core/Structures/ST_MontagesSettingsArray.ST_MontagesSettingsArray", "ST_MontagesSettingsArray")
        ];
        foreach (var (fullPath, shortName) in structTargets)
        {
            nint structPtr = FindMontageStructCached(fullPath, shortName, forceRefresh: true);
            if (structPtr != 0)
            {
                var s = new UObject(structPtr);
                report.Add($"Struct found: {s.GetFullName()} (0x{structPtr:X})");
            }
            else
            {
                report.Add($"Struct missing: {fullPath}");
            }
        }

        var npcClass = UObject.Find("BP_NPC_C") ?? UObject.Find("Class /Script/Engine.Character");
        if (npcClass != null && npcClass.IsValid)
        {
            foreach (string fn in NativeEmoteFunctionNames)
            {
                nint fnPtr = NativeHostBridge.FindFunction(npcClass.Address, fn);
                if (fnPtr != 0)
                {
                    report.Add($"NPC function found: {fn} (0x{fnPtr:X})");
                }
            }

            string? meta = NativeHostBridge.ExportClassMetadataEx(npcClass.Address, includeSuper: true);
            if (!string.IsNullOrEmpty(meta))
            {
                var symbols = ExtractMatchingMetadataSymbols(meta, "Emote", "Montage", "BreakAnimID", "BreakAnimType");
                if (symbols.Count > 0)
                {
                    report.Add($"BP_NPC Emote/Montage/BreakAnim symbols ({symbols.Count}):");
                    foreach (string sym in symbols)
                    {
                        report.Add($"  Symbol: {sym}");
                    }
                }
                else
                {
                    report.Add("BP_NPC Emote/Montage/BreakAnim symbols: none matched");
                }
            }
        }
        else
        {
            report.Add("BP_NPC class: not found");
        }

        var montages = GetCachedMontageNames(forceRefresh: true);
        var keywordMatches = montages
            .Where(name => EmoteKeywordTokens.Any(tok => name.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        report.Add($"Emote/social keyword UAnimMontage matches ({keywordMatches.Count}):");
        foreach (string name in keywordMatches)
        {
            report.Add($"  EmoteMatch: {name}");
        }

        report.Add($"Filtered UAnimMontage count: {montages.Count}");
        foreach (string name in montages)
        {
            report.Add($"  Montage: {name}");
        }

        _logger.Info($"DumpEmoteCapabilities: collected {report.Count} diagnostic entries.");
        foreach (string line in report)
        {
            _logger.Debug($"  [EmoteCap] {line}");
        }

        return report;
    }

    internal static IReadOnlyList<string> ExtractMatchingMetadataSymbols(string metadataJson, params string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(metadataJson) || tokens.Length == 0)
        {
            return Array.Empty<string>();
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            var root = doc.RootElement;
            ExtractFromArray(root, "functions", "UFunction", tokens, results, seen);
            ExtractFromArray(root, "properties", "FProperty", tokens, results, seen);
        }
        catch (JsonException)
        {
            // Fallback for partial/non-JSON metadata dumps: line-based scan.
            foreach (string rawLine in metadataJson.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (tokens.Any(tok => line.Contains(tok, StringComparison.OrdinalIgnoreCase)) && seen.Add(line))
                {
                    results.Add(line);
                }
            }
        }

        return results;
    }

    private static void ExtractFromArray(
        JsonElement root,
        string arrayName,
        string kindLabel,
        string[] tokens,
        List<string> results,
        HashSet<string> seen)
    {
        if (!root.TryGetProperty(arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in arr.EnumerateArray())
        {
            string? name = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Object when item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String => n.GetString(),
                JsonValueKind.Object when item.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String => n.GetString(),
                _ => null
            };

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (tokens.Any(tok => name.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            {
                string entry = $"{kindLabel}: {name.Trim()}";
                if (seen.Add(entry))
                {
                    results.Add(entry);
                }
            }
        }
    }

    private nint FindEmoteEnumCached(bool forceRefresh = false)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh && _emoteEnumLookedUp)
            {
                if (_emoteEnumCache == 0 || new UObject(_emoteEnumCache).IsValid)
                {
                    return _emoteEnumCache;
                }
            }

            _emoteEnumCache = FindAssetByPathOrShortName(
                "/Game/Blueprints/UI/RadialMenu/Emotes/E_EmoteType.E_EmoteType",
                "E_EmoteType");
            _emoteEnumLookedUp = true;
            return _emoteEnumCache;
        }
    }

    private nint FindMontageStructCached(string fullPath, string shortName, bool forceRefresh = false)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh && _montageStructCache.TryGetValue(shortName, out nint cached))
            {
                if (cached == 0 || new UObject(cached).IsValid)
                {
                    return cached;
                }
            }

            nint found = FindAssetByPathOrShortName(fullPath, shortName);
            _montageStructCache[shortName] = found;
            return found;
        }
    }

    private static nint FindAssetByPathOrShortName(string fullPath, string shortName)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return 0;
        }

        nint byPath = NativeHostBridge.FindObject(fullPath);
        if (byPath != 0)
        {
            return byPath;
        }

        nint byShortObj = NativeHostBridge.FindObject(shortName);
        if (byShortObj != 0)
        {
            return byShortObj;
        }

        nint byClass = NativeHostBridge.FindClass(shortName);
        if (byClass != 0)
        {
            return byClass;
        }

        int count = NativeHostBridge.GetObjectCount();
        for (int i = 0; i < count; i++)
        {
            nint obj = NativeHostBridge.GetObjectByIndex(i);
            if (obj == 0)
            {
                continue;
            }

            string name = NativeHostBridge.GetObjectName(obj);
            if (string.Equals(name, shortName, StringComparison.OrdinalIgnoreCase))
            {
                return obj;
            }
        }

        return 0;
    }

    private static readonly string[] NativeEmoteFunctionNames =
    [
        "PlayEmote",
        "TriggerEmote",
        "StartEmote",
        "SetEmote",
        "Server_PlayEmote",
        "Multicast_PlayEmote"
    ];

    private static bool IsAnyMontagePlaying(UObject? animInstance)
    {
        if (animInstance == null || !animInstance.IsValid)
        {
            return false;
        }

        using var isPlayingCall = UFunctionCall.Create(animInstance, "IsAnyMontagePlaying");
        if (isPlayingCall.IsValid && isPlayingCall.TryInvoke() && isPlayingCall.TryGetResult<byte>(out byte playing))
        {
            return playing != 0;
        }

        using var montageIsPlaying = UFunctionCall.Create(animInstance, "Montage_IsPlaying");
        if (montageIsPlaying.IsValid)
        {
            montageIsPlaying.SetObject("Montage", 0);
            if (montageIsPlaying.TryInvoke() && montageIsPlaying.TryGetResult<byte>(out byte mPlaying))
            {
                return mPlaying != 0;
            }
        }

        // If the query function itself isn't present on this UE version, don't falsely reject a valid duration>0 call.
        return true;
    }

    public bool PlayAnimMontageByName(nint npcActorPtr, string montageName, float playRate = 1.0f)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || string.IsNullOrWhiteSpace(montageName))
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        string trimmed = montageName.Trim();
        var montage = UObject.Find(trimmed);
        if (montage != null && montage.IsValid && IsExcludedNpcMontage(montage.GetName(), montage.GetFullName()))
        {
            _logger.Debug($"PlayAnimMontageByName: Ignoring excluded montage from UObject.Find(\"{trimmed}\"): Name=\"{montage.GetName()}\", FullName=\"{montage.GetFullName()}\".");
            montage = null;
        }

        if (montage == null || !montage.IsValid)
        {
            montage = ResolveMontageFromCache(trimmed);
        }

        if (montage == null || !montage.IsValid)
        {
            _logger.Debug($"PlayAnimMontageByName: Montage \"{trimmed}\" not found for NPC 0x{npcActorPtr:X}; Outcome=not_found.");
            return false;
        }

        string resolvedName = montage.GetName();
        string resolvedFullName = montage.GetFullName();
        if (IsExcludedNpcMontage(resolvedName, resolvedFullName))
        {
            _logger.Debug($"PlayAnimMontageByName: Rejected excluded montage Name=\"{resolvedName}\", FullName=\"{resolvedFullName}\".");
            return false;
        }

        float clampedRate = Math.Clamp(playRate, 0.1f, 4.0f);
        _logger.Debug($"PlayAnimMontageByName: Selected montage Query=\"{trimmed}\", Name=\"{resolvedName}\", FullName=\"{resolvedFullName}\", PlayRate={clampedRate:0.##}.");
        return InvokePlayMontage(npc, montage, clampedRate, resolvedName, resolvedFullName);
    }

    public bool StopActiveEmote(nint npcActorPtr, float blendOutSeconds = 0.25f)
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

        float clampedBlend = Math.Clamp(blendOutSeconds, 0f, 5f);
        var animInstance = TryGetAnimInstance(npc);
        if (animInstance != null && animInstance.IsValid)
        {
            using var stopCall = UFunctionCall.Create(animInstance, "Montage_Stop");
            if (stopCall.IsValid)
            {
                stopCall.Set("InBlendOutTime", clampedBlend)
                    .SetObject("Montage", 0);
                if (stopCall.TryInvoke())
                {
                    return true;
                }
            }
        }

        return npc.InvokeNoParams("StopAnimMontage")
            || npc.InvokeNoParams("StopActiveEmote");
    }

    public IReadOnlyList<string> DumpAvailableMontages(bool forceRefresh = true)
    {
        var names = GetCachedMontageNames(forceRefresh);
        _logger.Info($"DumpAvailableMontages: found {names.Count} non-excluded NPC AnimMontage asset(s).");
        foreach (string name in names.Take(100))
        {
            _logger.Debug($"  [AnimMontage] {name}");
        }

        return names;
    }

    public IReadOnlyDictionary<NpcEmoteKind, string?> BuildLiveEmoteMap(bool forceRefresh = false)
    {
        var names = GetCachedMontageNames(forceRefresh);
        var map = new Dictionary<NpcEmoteKind, string?>();
        foreach (var (emote, candidates) in EmoteMontageMap)
        {
            string? match = FindBestMontageMatch(names, candidates);
            map[emote] = match;
            _logger.Info($"LiveEmoteMap: {emote} -> {match ?? "<unmapped>"}");
        }

        return map;
    }

    private IReadOnlyList<string> GetCachedMontageNames(bool forceRefresh)
    {
        lock (_cacheLock)
        {
            EnsureCachePopulatedLocked(forceRefresh);
            var names = new List<string>(_montageCache.Count);
            for (int i = 0; i < _montageCache.Count; i++)
            {
                string name = !string.IsNullOrWhiteSpace(_montageCache[i].Name)
                    ? _montageCache[i].Name
                    : _montageCache[i].FullName;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }

            return names;
        }
    }

    private UObject? ResolveMontageFromCache(string query)
    {
        var entry = FindCachedMontageEntry(query, forceRefresh: false);
        if (entry == null)
        {
            return null;
        }

        var resolved = ValidateCachedEntry(entry.Value);
        if (resolved != null && resolved.IsValid)
        {
            return resolved;
        }

        // Cached entry failed validation (e.g., across map/level reloads): invalidate and refresh once.
        entry = FindCachedMontageEntry(query, forceRefresh: true);
        if (entry == null)
        {
            return null;
        }

        resolved = ValidateCachedEntry(entry.Value);
        return resolved != null && resolved.IsValid ? resolved : null;
    }

    private CachedMontage? FindCachedMontageEntry(string query, bool forceRefresh)
    {
        lock (_cacheLock)
        {
            EnsureCachePopulatedLocked(forceRefresh);
            if (_montageCache.Count == 0)
            {
                return null;
            }

            var candidate = new[] { query };
            var shortNames = new string[_montageCache.Count];
            for (int i = 0; i < _montageCache.Count; i++)
            {
                shortNames[i] = _montageCache[i].Name;
            }

            string? matchedName = FindBestMontageMatch(shortNames, candidate);
            if (matchedName != null)
            {
                for (int i = 0; i < _montageCache.Count; i++)
                {
                    if (string.Equals(_montageCache[i].Name, matchedName, StringComparison.OrdinalIgnoreCase))
                    {
                        return _montageCache[i];
                    }
                }
            }

            var fullNames = new string[_montageCache.Count];
            for (int i = 0; i < _montageCache.Count; i++)
            {
                fullNames[i] = _montageCache[i].FullName;
            }

            string? matchedFull = FindBestMontageMatch(fullNames, candidate);
            if (matchedFull != null)
            {
                for (int i = 0; i < _montageCache.Count; i++)
                {
                    if (string.Equals(_montageCache[i].FullName, matchedFull, StringComparison.OrdinalIgnoreCase))
                    {
                        return _montageCache[i];
                    }
                }
            }

            return null;
        }
    }

    private void EnsureCachePopulatedLocked(bool forceRefresh)
    {
        if (!forceRefresh && _montageCache.Count > 0)
        {
            return;
        }

        _montageCache.Clear();
        var instances = UWorldQuery.FindLiveInstances("AnimMontage", persistentLevelOnly: false, maxObjects: 2048);
        int excludedCount = 0;
        for (int i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            if (!inst.IsValid)
            {
                continue;
            }

            string name = inst.GetName();
            string fullName = inst.GetFullName();
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(fullName))
            {
                continue;
            }

            if (IsExcludedNpcMontage(name, fullName))
            {
                excludedCount++;
                continue;
            }

            _montageCache.Add(new CachedMontage(inst.Address, name, fullName));
        }

        _logger.Info($"Populated NPC AnimMontage cache: {_montageCache.Count} entries (scanned {instances.Count}, excluded {excludedCount}).");
    }

    private static UObject? ValidateCachedEntry(CachedMontage entry)
    {
        if (entry.Address == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(entry.FullName))
        {
            var live = UObject.Find(entry.FullName);
            return live != null && live.IsValid ? live : null;
        }

        var obj = new UObject(entry.Address);
        return obj.IsValid ? obj : null;
    }

    private static UObject? TryGetAnimInstance(UObject npc)
    {
        var mesh = npc.GetObjectProperty("Mesh");
        if (mesh == null || !mesh.IsValid)
        {
            return null;
        }

        using (var getAnimCall = UFunctionCall.Create(mesh, "GetAnimInstance"))
        {
            if (getAnimCall.IsValid && getAnimCall.TryInvoke())
            {
                var animInstance = getAnimCall.GetObjectResult();
                if (animInstance != null && animInstance.IsValid)
                {
                    return animInstance;
                }
            }
        }

        var fallback = mesh.GetObjectProperty("AnimScriptInstance");
        return fallback != null && fallback.IsValid ? fallback : null;
    }

    private static bool TryPlayDialogueBpiWithMontage(UObject npc, UObject montage)
    {
        using (var bodyCall = UFunctionCall.Create(npc, "StartBodyDialogueAnimation_BPI"))
        {
            if (bodyCall.IsValid)
            {
                bodyCall.Set<byte>("IsPersistent", 0)
                    .SetObject("AnimMontage", montage);
                if (bodyCall.TryInvoke())
                {
                    return true;
                }
            }
        }

        using (var dlgCall = UFunctionCall.Create(npc, "PlayDialogueAnimation_BPI"))
        {
            if (dlgCall.IsValid)
            {
                dlgCall.SetObject("DialogueAnimMontage", montage)
                    .SetObject("LipsyncAnimMontage", 0)
                    .Set<byte>("IsRandomMontage", 0);
                if (dlgCall.TryInvoke())
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryPlayDialogueBpiRandom(UObject npc)
    {
        using var dlgCall = UFunctionCall.Create(npc, "PlayDialogueAnimation_BPI");
        if (!dlgCall.IsValid)
        {
            return false;
        }

        dlgCall.SetObject("DialogueAnimMontage", 0)
            .SetObject("LipsyncAnimMontage", 0)
            .Set<byte>("IsRandomMontage", 1);
        return dlgCall.TryInvoke();
    }

    private bool InvokePlayMontage(
        UObject npc,
        UObject montage,
        float playRate,
        string montageName,
        string montageFullName)
    {
        var animInstance = TryGetAnimInstance(npc);
        string animInstClass = animInstance != null && animInstance.IsValid
            ? (animInstance.GetClass()?.GetName() ?? "<unknown>")
            : "<none>";

        // 1. Try dialogue BPI with explicit montage, but only short-circuit if a montage actually started playing.
        if (TryPlayDialogueBpiWithMontage(npc, montage) && animInstance != null && animInstance.IsValid && IsAnyMontagePlaying(animInstance))
        {
            _logger.Info($"PlayAnimMontage: Dialogue BPI started Name=\"{montageName}\", AnimInst={animInstClass}, Outcome=accepted.");
            return true;
        }

        // 2. Direct AnimInstance.Montage_Play.
        if (animInstance != null && animInstance.IsValid)
        {
            using var montageCall = UFunctionCall.Create(animInstance, "Montage_Play");
            if (montageCall.IsValid)
            {
                montageCall.SetObject("MontageToPlay", montage)
                    .Set("InPlayRate", playRate)
                    .Set("InTimeToStartMontageAt", 0f)
                    .Set("InTimeToStartMontage", 0f)
                    .Set<byte>("bStopAllMontages", 1);
                if (montageCall.TryInvoke())
                {
                    if (montageCall.TryGetResult<float>(out float duration))
                    {
                        if (!float.IsNaN(duration) && duration > 0.0f)
                        {
                            _logger.Info($"PlayAnimMontage: Montage_Play accepted Name=\"{montageName}\", FullName=\"{montageFullName}\", AnimInst={animInstClass}, Duration={duration:0.###}s, PlayRate={playRate:0.##}, Outcome=accepted.");
                            return true;
                        }

                        _logger.Debug($"PlayAnimMontage: Montage_Play rejected Name=\"{montageName}\", AnimInst={animInstClass}, Duration={duration:0.###}, Outcome=rejected.");
                    }
                    else
                    {
                        _logger.Debug($"PlayAnimMontage: Montage_Play rejected Name=\"{montageName}\", AnimInst={animInstClass}, Duration=<unavailable>, Outcome=rejected.");
                    }
                }
                else
                {
                    _logger.Debug($"PlayAnimMontage: Montage_Play TryInvoke failed for Name=\"{montageName}\", AnimInst={animInstClass}, Outcome=invoke_failed.");
                }
            }
            else
            {
                _logger.Debug($"PlayAnimMontage: Montage_Play UFunctionCall invalid on AnimInstance 0x{animInstance.Address:X} ({animInstClass}) for Name=\"{montageName}\".");
            }
        }
        else
        {
            _logger.Debug($"PlayAnimMontage: No valid AnimInstance on NPC 0x{npc.Address:X} for Name=\"{montageName}\"; trying PlayAnimMontage fallback.");
        }

        // 3. Fallback npc.PlayAnimMontage.
        using (var call = UFunctionCall.Create(npc, "PlayAnimMontage"))
        {
            if (call.IsValid)
            {
                call.SetObject("AnimMontage", montage)
                    .Set("InPlayRate", playRate);
                if (call.TryInvoke())
                {
                    if (call.TryGetResult<float>(out float fallbackDuration) && !float.IsNaN(fallbackDuration) && fallbackDuration > 0.0f)
                    {
                        _logger.Info($"PlayAnimMontage: Fallback npc.PlayAnimMontage accepted Name=\"{montageName}\", AnimInst={animInstClass}, Duration={fallbackDuration:0.###}s, PlayRate={playRate:0.##}, Outcome=accepted.");
                        return true;
                    }
                }
            }
        }

        // 4. Final fallback: PlayDialogueAnimation_BPI with IsRandomMontage=1 (2.7.0.5 AnimBP may start next tick).
        if (TryPlayDialogueBpiRandom(npc))
        {
            _logger.Info($"PlayAnimMontage: bpiFallback=PlayDialogueAnimation_BPI(IsRandomMontage=1) succeeded for Name=\"{montageName}\", AnimInst={animInstClass}, Outcome=accepted.");
            return true;
        }

        _logger.Info($"PlayAnimMontage: All paths failed for Name=\"{montageName}\", FullName=\"{montageFullName}\", AnimInst={animInstClass}, Outcome=rejected.");
        return false;
    }
}
