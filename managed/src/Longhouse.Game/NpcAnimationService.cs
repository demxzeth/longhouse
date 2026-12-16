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

    /// <summary>Plays a named UE4 <c>UAnimMontage</c> on the target NPC's skeletal mesh anim instance.</summary>
    bool PlayAnimMontageByName(nint npcActorPtr, string montageName, float playRate = 1.0f);

    /// <summary>Stops any active emote or montage on the target NPC.</summary>
    bool StopActiveEmote(nint npcActorPtr, float blendOutSeconds = 0.25f);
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
            [NpcEmoteKind.Wave] = ["AM_NPC_Wave", "Wave", "Greet", "Hello"],
            [NpcEmoteKind.Nod] = ["AM_NPC_Nod", "Nod", "Agree", "Yes"],
            [NpcEmoteKind.ShakeHead] = ["AM_NPC_ShakeHead", "Shake", "Disagree", "No"],
            [NpcEmoteKind.Cheer] = ["AM_NPC_Cheer", "Cheer", "Celebrate", "Happy"],
            [NpcEmoteKind.Laugh] = ["AM_NPC_Laugh", "Laugh", "Chuckle"],
            [NpcEmoteKind.Shrug] = ["AM_NPC_Shrug", "Shrug"],
            [NpcEmoteKind.Point] = ["AM_NPC_Point", "Point"],
            [NpcEmoteKind.Bow] = ["AM_NPC_Bow", "Bow"],
            [NpcEmoteKind.Sit] = ["AM_NPC_Sit", "Sit"],
            [NpcEmoteKind.Clap] = ["AM_NPC_Clap", "Clap", "Applaud"]
        };

    private static readonly string[] ExcludedMontageTokens =
    [
        "Animal", "Horse", "Mount", "Wolf", "Boar", "Bear", "Deer", "Wisent", "Bison",
        "Fox", "Rabbit", "Badger", "Moose", "Lynx", "Bird", "Chicken", "Pig", "Sheep",
        "Goat", "Cow", "Donkey", "Player", "FPP", "1P_", "_1P", "FirstPerson", "Camera"
    ];

    private readonly ILogger _logger;
    private readonly object _cacheLock = new();
    private readonly List<CachedMontage> _montageCache = new();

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

        if (npc.TryGetProperty<byte>("bIsWorking", out byte working) && working != 0)
        {
            return true;
        }

        var workstation = npc.GetObjectProperty("CurrentWorkstation")
            ?? npc.GetObjectProperty("OccupiedFurniture")
            ?? npc.GetObjectProperty("InteractionTarget");
        return workstation != null && workstation.IsValid;
    }

    public bool PlayEmote(nint npcActorPtr, NpcEmoteKind emote)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        if (!EmoteMontageMap.TryGetValue(emote, out string[]? candidates) || candidates.Length == 0)
        {
            return false;
        }

        string? matched = FindBestMontageMatch(GetCachedMontageNames(forceRefresh: false), candidates);
        string targetName = matched ?? candidates[0];
        _logger.Debug($"PlayEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Matched=\"{matched ?? "<none>"}\", Target=\"{targetName}\".");
        if (PlayAnimMontageByName(npcActorPtr, targetName, 1.0f))
        {
            _logger.Info($"PlayEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Selected=\"{targetName}\", Outcome=played.");
            return true;
        }

        // If the cache had stale names from a previous map and PlayAnimMontageByName refreshed it,
        // re-run matching once against the refreshed catalog.
        if (matched != null)
        {
            string? refreshedMatch = FindBestMontageMatch(GetCachedMontageNames(forceRefresh: false), candidates);
            if (refreshedMatch != null && !string.Equals(refreshedMatch, matched, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Debug($"PlayEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Retrying refreshed match \"{refreshedMatch}\".");
                bool retryOk = PlayAnimMontageByName(npcActorPtr, refreshedMatch, 1.0f);
                _logger.Info($"PlayEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Selected=\"{refreshedMatch}\", Outcome={(retryOk ? "played" : "failed")}.");
                return retryOk;
            }
        }

        _logger.Info($"PlayEmote: Emote={emote}, NPC=0x{npcActorPtr:X}, Selected=\"{targetName}\", Outcome=failed.");
        return false;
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

    private bool InvokePlayMontage(
        UObject npc,
        UObject montage,
        float playRate,
        string montageName,
        string montageFullName)
    {
        var animInstance = TryGetAnimInstance(npc);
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
                            _logger.Info($"PlayAnimMontage: Montage_Play accepted Name=\"{montageName}\", FullName=\"{montageFullName}\", Duration={duration:0.###}s, PlayRate={playRate:0.##}, Outcome=accepted.");
                            return true;
                        }

                        _logger.Debug($"PlayAnimMontage: Montage_Play rejected Name=\"{montageName}\", FullName=\"{montageFullName}\", Duration={duration:0.###}, Outcome=rejected.");
                    }
                    else
                    {
                        _logger.Debug($"PlayAnimMontage: Montage_Play rejected Name=\"{montageName}\", FullName=\"{montageFullName}\", Duration=<unavailable>, Outcome=rejected.");
                    }
                }
                else
                {
                    _logger.Debug($"PlayAnimMontage: Montage_Play TryInvoke failed for Name=\"{montageName}\", FullName=\"{montageFullName}\", Outcome=invoke_failed.");
                }
            }
            else
            {
                _logger.Debug($"PlayAnimMontage: Montage_Play UFunctionCall invalid on AnimInstance 0x{animInstance.Address:X} for Name=\"{montageName}\", FullName=\"{montageFullName}\".");
            }
        }
        else
        {
            _logger.Debug($"PlayAnimMontage: No valid AnimInstance on NPC 0x{npc.Address:X} for Name=\"{montageName}\", FullName=\"{montageFullName}\"; trying PlayAnimMontage fallback.");
        }

        using var call = UFunctionCall.Create(npc, "PlayAnimMontage");
        if (!call.IsValid)
        {
            _logger.Info($"PlayAnimMontage: Fallback npc.PlayAnimMontage unavailable for Name=\"{montageName}\", FullName=\"{montageFullName}\", Outcome=rejected.");
            return false;
        }

        call.SetObject("AnimMontage", montage)
            .Set("InPlayRate", playRate);
        if (call.TryInvoke())
        {
            if (call.TryGetResult<float>(out float fallbackDuration))
            {
                if (!float.IsNaN(fallbackDuration) && fallbackDuration > 0.0f)
                {
                    _logger.Info($"PlayAnimMontage: Fallback npc.PlayAnimMontage accepted Name=\"{montageName}\", FullName=\"{montageFullName}\", Duration={fallbackDuration:0.###}s, PlayRate={playRate:0.##}, Outcome=accepted.");
                    return true;
                }

                _logger.Info($"PlayAnimMontage: Fallback npc.PlayAnimMontage rejected Name=\"{montageName}\", FullName=\"{montageFullName}\", Duration={fallbackDuration:0.###}, Outcome=rejected.");
                return false;
            }

            _logger.Info($"PlayAnimMontage: Fallback npc.PlayAnimMontage rejected Name=\"{montageName}\", FullName=\"{montageFullName}\", Duration=<unavailable>, Outcome=rejected.");
            return false;
        }

        _logger.Info($"PlayAnimMontage: Fallback npc.PlayAnimMontage TryInvoke failed for Name=\"{montageName}\", FullName=\"{montageFullName}\", Outcome=invoke_failed.");
        return false;
    }
}
