using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Runtime;

/// <summary>
/// Automatically drives <see cref="IGameLifecycleService"/> events from live UE4.27 world state:
/// - 0.5s throttled tick polling of <c>BP_TimeManager_C.Time</c> (<see cref="StGameTime"/>) -> <see cref="HourChangedEvent"/>, <see cref="DayChangedEvent"/>, <see cref="SeasonChangedEvent"/>
/// - 0.5s throttled tick polling of <c>PC_Player_C.PlayerCharacterReference</c> (ignoring <c>P_InitPawn_C</c>) -> <see cref="PlayerSpawnedEvent"/> and Continue-from-Menu <see cref="SaveLoadedEvent"/>
/// - ProcessEvent hooks on UE/Medieval Dynasty save, load, and new-campaign UFunctions -> <see cref="SaveLoadedEvent"/> / <see cref="SaveSavingEvent"/> / <see cref="NewCampaignStartedEvent"/>
/// - ~1s fallback <c>*.sav</c> directory watcher for saves not routed through hooked UFunctions
/// </summary>
public sealed class GameLifecycleObserver : IDisposable
{
    private const float PollIntervalSeconds = 1.5f;
    private const int SaveDirPollIntervalMs = 1500;
    private static readonly TimeSpan SaveDebounceWindow = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan PlayerSpawnSuppressWindow = TimeSpan.FromSeconds(3.0);

    // Saving hooks (Prefix)
    private const string SaveGameToSlotFn = "Function /Script/Engine.GameplayStatics.SaveGameToSlot";
    private const string SaveGameToSelectedSlotFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_SaveGameToSelectedSlot";
    private const string QuickSaveFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_QuickSave";
    private const string AutoSaveFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_AutoSave";
    private const string CreateNewSaveGameFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_CreateNewSaveGame";
    private const string SaveDataFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_SaveData";
    private const string SaveSystemsFn = "Function /Game/Blueprints/Systems/BP_SystemsManager.BP_SystemsManager_C:SaveSystems";

    // Loading hooks (Postfix / Prefix slot capture)
    private const string LoadGameFromSlotFn = "Function /Script/Engine.GameplayStatics.LoadGameFromSlot";
    private const string AsyncLoadGameFromSlotFn = "Function /Script/Engine.GameplayStatics.AsyncLoadGameFromSlot";
    private const string LoadGameFromSelectedSlotFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_LoadGameFromSelectedSlot";
    private const string QuickLoadFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_QuickLoad";
    private const string OnSaveLoadFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:BPI_OnSaveLoad";
    private const string SaveLoadTasksEndFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:SaveLoadTasksEnd";
    private const string VillageLoadFinishFn = "Function /Game/Blueprints/Systems/Village_Manager/BP_VillageManager.BP_VillageManager_C:LoadSaveFileIntoSystem_OnFinish";
    private const string StartMultiAndLoadGameFn = "Function /Game/Blueprints/GI_MedievalDynasty.GI_MedievalDynasty_C:StartMultiAndLoadGame_BPI";
    private const string CreateSessionAndLoadGameFn = "Function /Game/Blueprints/GI_MedievalDynasty.GI_MedievalDynasty_C:CreateSessionAndLoadGame_BPI";
    private const string VillageLoadIntoSystemFn = "Function /Game/Blueprints/Systems/BP_VillageManager.BP_VillageManager_C:LoadSaveFileIntoSystem";
    private static readonly TimeSpan ExplicitLoadedSlotTtl = TimeSpan.FromSeconds(15);

    // New campaign hook (Postfix)
    private const string LoadNewGameMapsFn = "Function /Game/Blueprints/GameModes/GM_MedievalDynasty.GM_MedievalDynasty_C:LoadNewGameMaps";

    private static readonly string[] GameModeSlotProperties =
    {
        "SaveGameSlotName",
        "SaveDataSlotName",
        "SaveGameNameTemp",
        "SaveDataNameTemp"
    };

    private readonly IGameLifecycleService _lifecycle;
    private readonly UFunctionHookRegistry _hooks;
    private readonly ILogger _logger;
    private readonly ISaveSessionService? _saveSession;
    private readonly string _saveGamesDirectory;
    private readonly List<UFunctionHookRegistration> _hookRegistrations = new();
    private readonly Dictionary<string, DateTime> _knownSaveFiles = new(StringComparer.OrdinalIgnoreCase);

    private float _elapsed;
    private System.Threading.Timer? _saveDirTimer;
    private int _saveDirPollRunning;
    private nint _cachedTimeMgrPtr;
    private nint _cachedPcPtr;
    private bool _hasTimeBaseline;
    private bool _hasEverHadTimeBaseline;
    private bool _pendingTimeFollowupProbe;
    private DateTime _timeProbeInitialUtc = DateTime.MinValue;
    private bool _hasSaveDirectoryBaseline;
    private int _lastYear;
    private int _lastSeason;
    private int _lastDay;
    private int _lastHour;
    private nint _lastPlayerPawnPtr;
    private string? _lastExplicitLoadedSlotName;
    private DateTime _lastExplicitLoadedSlotUtc = DateTime.MinValue;
    private DateTime _lastSaveSavingUtc = DateTime.MinValue;
    private DateTime _lastSaveLoadedUtc = DateTime.MinValue;
    private DateTime _lastNewCampaignUtc = DateTime.MinValue;
    private bool _disposed;

    public GameLifecycleObserver(
        IGameLifecycleService lifecycle,
        UFunctionHookRegistry hooks,
        ILogger? logger = null,
        ISaveSessionService? saveSession = null,
        string? saveGamesDirectoryOverride = null)
    {
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
        _logger = logger ?? new LonghouseLogger("Longhouse.LifecycleObserver");
        _saveSession = saveSession;
        _saveGamesDirectory = !string.IsNullOrWhiteSpace(saveGamesDirectoryOverride)
            ? saveGamesDirectoryOverride
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Medieval_Dynasty",
                "Saved",
                "SaveGames");
    }

    public void Start()
    {
        // Establish baseline of existing *.sav files so initial poll does not emit spurious save events.
        PollSaveDirectory();

        if (!NativeHostBridge.IsInitialized)
        {
            return;
        }

        _saveDirTimer?.Dispose();
        _saveDirTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed || Interlocked.Exchange(ref _saveDirPollRunning, 1) != 0)
            {
                return;
            }

            try
            {
                PollSaveDirectory();
            }
            finally
            {
                Interlocked.Exchange(ref _saveDirPollRunning, 0);
            }
        }, null, SaveDirPollIntervalMs, SaveDirPollIntervalMs);

        // Saving hooks (Prefix)
        TryRegisterHook(SaveGameToSlotFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(SaveGameToSelectedSlotFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(QuickSaveFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: true));
        TryRegisterHook(AutoSaveFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: true));
        TryRegisterHook(CreateNewSaveGameFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(SaveDataFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(SaveSystemsFn, UFunctionHookPhase.Prefix, ctx => OnSaveHookPrefix(ctx, isQuickOrAutoSave: false));

        // Loading hooks (Prefix slot capture + Postfix)
        TryRegisterHook(StartMultiAndLoadGameFn, UFunctionHookPhase.Prefix, OnExplicitLoadPrefix);
        TryRegisterHook(StartMultiAndLoadGameFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(CreateSessionAndLoadGameFn, UFunctionHookPhase.Prefix, OnExplicitLoadPrefix);
        TryRegisterHook(CreateSessionAndLoadGameFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(LoadGameFromSlotFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(AsyncLoadGameFromSlotFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(LoadGameFromSelectedSlotFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(QuickLoadFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: true));
        TryRegisterHook(OnSaveLoadFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(SaveLoadTasksEndFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(VillageLoadFinishFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));
        TryRegisterHook(VillageLoadIntoSystemFn, UFunctionHookPhase.Postfix, ctx => OnLoadHookPostfix(ctx, isQuickOrAutoSave: false));

        // New campaign hook (Postfix)
        TryRegisterHook(LoadNewGameMapsFn, UFunctionHookPhase.Postfix, OnLoadNewGameMapsPostfix);
    }

    private void TryRegisterHook(string fullFunctionName, UFunctionHookPhase phase, UFunctionHookHandler handler)
    {
        try
        {
            _hookRegistrations.Add(_hooks.Register(
                "Longhouse.Runtime",
                fullFunctionName,
                phase,
                handler));
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to register lifecycle hook '{fullFunctionName}': {ex.Message}");
        }
    }

    public void OnTick(float deltaSeconds)
    {
        if (_disposed || !NativeHostBridge.IsInitialized)
        {
            return;
        }

        _elapsed += deltaSeconds;
        if (_elapsed < PollIntervalSeconds)
        {
            return;
        }

        _elapsed = 0f;

        try
        {
            PollTimeManager();
            PollPlayerSpawn();
        }
        catch (Exception ex)
        {
            _logger.Debug($"GameLifecycleObserver poll error: {ex.Message}");
        }
    }

    public void PollSaveDirectory()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_saveGamesDirectory))
        {
            return;
        }

        try
        {
            if (!_hasSaveDirectoryBaseline)
            {
                _hasSaveDirectoryBaseline = true;
                if (!Directory.Exists(_saveGamesDirectory))
                {
                    return;
                }

                foreach (string file in Directory.GetFiles(_saveGamesDirectory, "*.sav", SearchOption.TopDirectoryOnly))
                {
                    _knownSaveFiles[file] = File.GetLastWriteTimeUtc(file);
                }

                return;
            }

            if (!Directory.Exists(_saveGamesDirectory))
            {
                return;
            }

            string? latestChangedPath = null;
            DateTime latestChangedTime = DateTime.MinValue;

            foreach (string file in Directory.GetFiles(_saveGamesDirectory, "*.sav", SearchOption.TopDirectoryOnly))
            {
                DateTime writeTime = File.GetLastWriteTimeUtc(file);
                if (!_knownSaveFiles.TryGetValue(file, out DateTime prevTime) || writeTime > prevTime)
                {
                    _knownSaveFiles[file] = writeTime;
                    if (writeTime >= latestChangedTime)
                    {
                        latestChangedTime = writeTime;
                        latestChangedPath = file;
                    }
                }
            }

            if (latestChangedPath == null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (now - _lastSaveSavingUtc < SaveDebounceWindow)
            {
                if (_saveSession != null && string.IsNullOrWhiteSpace(_saveSession.LastTouchedSaveFilePath))
                {
                    string existingSlot = _saveSession.ActiveSaveSlotName
                        ?? Path.GetFileNameWithoutExtension(latestChangedPath);
                    _saveSession.UpdateActiveSave(existingSlot, latestChangedPath, isNewCampaign: false);
                }

                return;
            }

            string slotName = Path.GetFileNameWithoutExtension(latestChangedPath);
            if (string.IsNullOrWhiteSpace(slotName))
            {
                slotName = "default";
            }

            bool isQuickOrAutoSave = IsQuickOrAutoSaveName(slotName);
            _lastSaveSavingUtc = now;
            _saveSession?.UpdateActiveSave(slotName, latestChangedPath, isNewCampaign: false);
            _lifecycle.NotifySaveSaving(slotName, latestChangedPath, isQuickOrAutoSave);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Save directory poll error: {ex.Message}");
        }
    }

    public string? TryResolveActiveSaveSlot()
        => TryResolveActiveSaveSlot(ctx: null, out _, forSave: false);

    public static bool IsPlaceholderSaveSlotName(string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return true;
        }

        string trimmed = slotName.Trim();
        return string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Save", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ResolveActiveSaveSlotCandidate(
        string? paramSlot,
        string? gmSlot,
        string? latestSaveFilePath,
        Func<string, string?> findFileForSlot,
        out string? resolvedFilePath,
        bool allowLatestFileFallback = true)
    {
        resolvedFilePath = null;

        // 1. Prefer real hook parameter SlotName (ignore placeholder "Save" / "None").
        if (!string.IsNullOrWhiteSpace(paramSlot))
        {
            string trimmedParam = paramSlot.Trim();
            string? paramFile = findFileForSlot(trimmedParam);
            if (!IsPlaceholderSaveSlotName(trimmedParam) || !string.IsNullOrWhiteSpace(paramFile))
            {
                resolvedFilePath = paramFile;
                return trimmedParam;
            }
        }

        // 2. GameMode slot name (ignore placeholder "Save" unless a real Save.sav exists on disk).
        if (!string.IsNullOrWhiteSpace(gmSlot))
        {
            string trimmedGm = gmSlot.Trim();
            string? gmFile = findFileForSlot(trimmedGm);
            if (!IsPlaceholderSaveSlotName(trimmedGm) || !string.IsNullOrWhiteSpace(gmFile))
            {
                resolvedFilePath = gmFile;
                return trimmedGm;
            }
        }

        // 3. Fallback to most recently modified *.sav file stem (only allowed when saving!).
        if (allowLatestFileFallback && !string.IsNullOrWhiteSpace(latestSaveFilePath))
        {
            resolvedFilePath = latestSaveFilePath;
            string stem = Path.GetFileNameWithoutExtension(latestSaveFilePath);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                return stem;
            }
        }

        return null;
    }

    private string? TryResolveActiveSaveSlot(UFunctionHookContext? ctx, out string? resolvedFilePath, bool forSave = false)
    {
        string? paramSlot = ctx != null
            ? (TryReadFStringParam(ctx, "SlotName") ?? TryReadFStringParam(ctx, "SaveSlotName"))
            : null;
        if (!forSave && string.IsNullOrWhiteSpace(paramSlot)
            && !string.IsNullOrWhiteSpace(_lastExplicitLoadedSlotName)
            && DateTime.UtcNow - _lastExplicitLoadedSlotUtc <= ExplicitLoadedSlotTtl)
        {
            paramSlot = _lastExplicitLoadedSlotName;
        }

        string? gmSlot = TryReadGameModeSlotName();
        string? latestFile = forSave ? TryGetLatestSaveFilePath() : null;

        return ResolveActiveSaveSlotCandidate(
            paramSlot,
            gmSlot,
            latestFile,
            TryFindSaveFilePathForSlot,
            out resolvedFilePath,
            allowLatestFileFallback: forSave);
    }

    private void OnExplicitLoadPrefix(UFunctionHookContext ctx)
    {
        string? slot = TryReadFStringParam(ctx, "SlotName") ?? TryReadFStringParam(ctx, "SaveSlotName");
        if (!IsPlaceholderSaveSlotName(slot))
        {
            _lastExplicitLoadedSlotName = slot!.Trim();
            _lastExplicitLoadedSlotUtc = DateTime.UtcNow;
        }
    }

    private static string? TryReadGameModeSlotName()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        var gm = UWorldQuery.FindFirstLiveInstance("GM_MedievalDynasty_C", persistentLevelOnly: true)
            ?? UWorldQuery.FindFirstLiveInstance("GM_MedievalDynasty_C", persistentLevelOnly: false);
        if (gm == null || !gm.IsValid)
        {
            return null;
        }

        foreach (string propName in GameModeSlotProperties)
        {
            if (gm.TryGetStringProperty(propName, out string value) &&
                !IsPlaceholderSaveSlotName(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private string? TryFindSaveFilePathForSlot(string slotName)
    {
        if (string.IsNullOrWhiteSpace(_saveGamesDirectory) || string.IsNullOrWhiteSpace(slotName))
        {
            return null;
        }

        try
        {
            string candidate = Path.Combine(_saveGamesDirectory, $"{slotName}.sav");
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private string? TryGetLatestSaveFilePath()
    {
        if (string.IsNullOrWhiteSpace(_saveGamesDirectory))
        {
            return null;
        }

        try
        {
            if (!Directory.Exists(_saveGamesDirectory))
            {
                return null;
            }

            string? latestFile = null;
            DateTime latestWrite = DateTime.MinValue;
            foreach (string file in Directory.GetFiles(_saveGamesDirectory, "*.sav", SearchOption.TopDirectoryOnly))
            {
                DateTime writeTime = File.GetLastWriteTimeUtc(file);
                if (writeTime >= latestWrite)
                {
                    latestWrite = writeTime;
                    latestFile = file;
                }
            }

            return latestFile;
        }
        catch
        {
            return null;
        }
    }

    private void PollTimeManager()
    {
        UObject? timeMgr = null;
        int candidateCount = 0;
        string sysMgrRefDesc = "cached";

        // Fast path: reuse cached BP_TimeManager_C pointer (0 world scans).
        if (_cachedTimeMgrPtr != 0 && NativeHostBridge.GetObjectClass(_cachedTimeMgrPtr) != 0)
        {
            timeMgr = new UObject(_cachedTimeMgrPtr);
        }

        int year = 0, seasonRaw = 0, day = 0, hour = 0, minute = 0;
        bool hasTime = timeMgr != null && timeMgr.IsValid && TryReadGameTime(timeMgr, out year, out seasonRaw, out day, out hour, out minute);

        if (!hasTime)
        {
            var candidates = new List<UObject>();
            var seen = new HashSet<nint>();
            UObject? sysMgrTimeRef = null;

            var sysMgr = UWorldQuery.FindFirstLiveInstance("BP_SystemsManager_C", persistentLevelOnly: true)
                ?? UWorldQuery.FindFirstLiveInstance("BP_SystemsManager_C", persistentLevelOnly: false);
            if (sysMgr != null && sysMgr.IsValid)
            {
                sysMgrTimeRef = sysMgr.GetObjectProperty("TimeManagerReference");
                if (sysMgrTimeRef != null && sysMgrTimeRef.IsValid && seen.Add(sysMgrTimeRef.Address))
                {
                    candidates.Add(sysMgrTimeRef);
                }
            }

            var instances = UWorldQuery.FindLiveInstances("BP_TimeManager_C", persistentLevelOnly: false);
            for (int i = 0; i < instances.Count; i++)
            {
                var inst = instances[i];
                if (inst.IsValid && seen.Add(inst.Address))
                {
                    candidates.Add(inst);
                }
            }

            candidateCount = candidates.Count;
            sysMgrRefDesc = sysMgrTimeRef != null && sysMgrTimeRef.IsValid
                ? sysMgrTimeRef.GetName()
                : "none";

            if (candidates.Count == 0)
            {
                return;
            }

            UObject? lastValid = null;
            int lastY = 0, lastS = 0, lastD = 0, lastH = 0, lastM = 0;
            bool hasLastValidTime = false;

            for (int i = 0; i < candidates.Count; i++)
            {
                var inst = candidates[i];
                if (!inst.IsValid)
                {
                    continue;
                }

                if (TryReadGameTime(inst, out int y, out int s, out int d, out int h, out int m))
                {
                    lastValid = inst;
                    lastY = y;
                    lastS = s;
                    lastD = d;
                    lastH = h;
                    lastM = m;
                    hasLastValidTime = true;

                    if (y > 1 || s > 0 || d > 1)
                    {
                        timeMgr = inst;
                        year = y;
                        seasonRaw = s;
                        day = d;
                        hour = h;
                        minute = m;
                        hasTime = true;
                        break;
                    }
                }
            }

            if (!hasTime)
            {
                if (!hasLastValidTime || lastValid == null)
                {
                    return;
                }

                timeMgr = lastValid;
                year = lastY;
                seasonRaw = lastS;
                day = lastD;
                hour = lastH;
                minute = lastM;
            }

            _cachedTimeMgrPtr = timeMgr!.Address;
        }

        var season = (Season)Math.Clamp(seasonRaw, 0, 3);
        _lifecycle.UpdateTimeSnapshot(year, season, day, hour, minute);

        if (!_hasTimeBaseline)
        {
            bool wasPreviouslyInitialized = _hasEverHadTimeBaseline;
            int prevYear = _lastYear;
            int prevSeason = _lastSeason;
            int prevDay = _lastDay;
            int prevHour = _lastHour;

            _hasTimeBaseline = true;
            _hasEverHadTimeBaseline = true;
            _lastYear = year;
            _lastSeason = seasonRaw;
            _lastDay = day;
            _lastHour = hour;
            _timeProbeInitialUtc = DateTime.UtcNow;
            _pendingTimeFollowupProbe = year == 1 && seasonRaw == 0 && day == 1;

            _logger.Info($"[Lifecycle] TimeMgr probe after load: count={candidateCount}, sysMgrRef={sysMgrRefDesc}, name={timeMgr!.GetName()}, year={year}, season={seasonRaw} ({season}), day={day}, hour={hour}, min={minute}, rawInts=[{FormatRawGameTimeInts(timeMgr)}]");
            if (year == 1 && seasonRaw == 0 && day == 1)
            {
                bool hasCurrentTime = timeMgr.TryGetProperty("CurrentTime", out StGameTime ct) && ct.IsValid;
                bool hasGameTime = timeMgr.TryGetProperty("GameTime", out StGameTime gt) && gt.IsValid;
                if (hasCurrentTime || hasGameTime)
                {
                    _logger.Info($"[Lifecycle] TimeMgr alt structs: CurrentTime={(hasCurrentTime ? $"Y{ct.Year}/S{ct.Season}/D{ct.NormalizedDay}" : "n/a")}, GameTime={(hasGameTime ? $"Y{gt.Year}/S{gt.Season}/D{gt.NormalizedDay}" : "n/a")}");
                }
            }

            if (wasPreviouslyInitialized || seasonRaw != prevSeason || year != prevYear || day != prevDay)
            {
                _lifecycle.NotifySeasonChanged(season, year);
                _lifecycle.NotifyDayChanged(day, season, year);
                if (hour != prevHour)
                {
                    _lifecycle.NotifyHourChanged(hour, day, season, year);
                }
            }

            return;
        }

        bool dateChanged = seasonRaw != _lastSeason || year != _lastYear || day != _lastDay;
        if (_pendingTimeFollowupProbe && (dateChanged || DateTime.UtcNow - _timeProbeInitialUtc >= TimeSpan.FromSeconds(10)))
        {
            _pendingTimeFollowupProbe = false;
            _logger.Info($"[Lifecycle] TimeMgr probe followup: count={candidateCount}, sysMgrRef={sysMgrRefDesc}, name={timeMgr!.GetName()}, year={year}, season={seasonRaw} ({season}), day={day}, hour={hour}, min={minute}, rawInts=[{FormatRawGameTimeInts(timeMgr)}]");
        }

        if (seasonRaw != _lastSeason || year != _lastYear)
        {
            _lastSeason = seasonRaw;
            _lastYear = year;
            _lifecycle.NotifySeasonChanged(season, year);
        }

        if (day != _lastDay)
        {
            _lastDay = day;
            _lifecycle.NotifyDayChanged(day, season, year);
        }

        if (hour != _lastHour)
        {
            _lastHour = hour;
            _lifecycle.NotifyHourChanged(hour, day, season, year);
        }
    }

    private static string FormatRawGameTimeInts(UObject timeMgr)
    {
        if (timeMgr.TryGetProperty("Time", out StGameTime st)
            || timeMgr.TryGetProperty("ST_Time", out st)
            || timeMgr.TryGetProperty("CurrentTime", out st)
            || timeMgr.TryGetProperty("GameTime", out st))
        {
            return $"h={st.Hour},m={st.Minute},s={st.Second},day={st.Day},season={st.Season},year={st.Year}";
        }

        return "n/a";
    }

    private static bool TryReadGameTime(
        UObject timeMgr,
        out int year,
        out int season,
        out int day,
        out int hour,
        out int minute)
    {
        if (timeMgr.TryGetProperty("Time", out StGameTime st)
            || timeMgr.TryGetProperty("ST_Time", out st)
            || timeMgr.TryGetProperty("CurrentTime", out st)
            || timeMgr.TryGetProperty("GameTime", out st))
        {
            bool anyValid = false;
            year = 1; season = 0; day = 1; hour = 8; minute = 0;

            if (st.Hour is >= 0 and <= 23) { hour = st.Hour; anyValid = true; }
            if (st.Minute is >= 0 and <= 59) { minute = st.Minute; anyValid = true; }
            if (st.Year is >= 1 and <= 10000) { year = st.Year; anyValid = true; }
            if (st.Day is >= 0 and <= 31) { day = st.NormalizedDay; anyValid = true; }
            if (st.Season is >= 0 and <= 3) { season = st.Season; anyValid = true; }

            using (var seasonCall = UFunctionCall.Create(timeMgr, "GetCurrentSeason"))
            {
                if (seasonCall.IsValid && seasonCall.TryInvoke())
                {
                    if (seasonCall.TryGetResult<int>(out int fnSeason, "Season") && fnSeason is >= 0 and <= 3)
                    {
                        season = fnSeason;
                        anyValid = true;
                    }
                    else if (seasonCall.TryGetResult<byte>(out byte fnSeasonEnum, "Season_Enum") && fnSeasonEnum <= 3)
                    {
                        season = fnSeasonEnum;
                        anyValid = true;
                    }
                }
            }

            if (anyValid)
            {
                return true;
            }
        }

        // Fallback to individual properties if present
        bool hasHour = timeMgr.TryGetProperty("Hour", out hour);
        bool hasMinute = timeMgr.TryGetProperty("Minute", out minute);
        bool hasDay = timeMgr.TryGetProperty("Day", out day);
        bool hasSeason = timeMgr.TryGetProperty("Season", out season);
        bool hasYear = timeMgr.TryGetProperty("Year", out year);

        if (hasHour || hasMinute || hasDay || hasSeason || hasYear)
        {
            if (!hasYear) year = 1;
            if (!hasSeason) season = 0;
            if (!hasDay) day = 1;
            if (!hasHour) hour = 0;
            if (!hasMinute) minute = 0;
            return true;
        }

        year = 0;
        season = 0;
        day = 0;
        hour = 0;
        minute = 0;
        return false;
    }

    private void PollPlayerSpawn()
    {
        UObject? pc = null;
        if (_cachedPcPtr != 0 && NativeHostBridge.GetObjectClass(_cachedPcPtr) != 0)
        {
            pc = new UObject(_cachedPcPtr);
        }
        else
        {
            pc = UWorldQuery.FindFirstLiveInstance("PC_Player_C", persistentLevelOnly: true);
            _cachedPcPtr = pc != null && pc.IsValid ? pc.Address : 0;
        }

        if (pc == null || !pc.IsValid)
        {
            _lastPlayerPawnPtr = 0;
            return;
        }

        var pawn = pc.GetObjectProperty("PlayerCharacterReference")
            ?? pc.GetObjectProperty("AcknowledgedPawn");
        if (pawn == null || !pawn.IsValid)
        {
            _lastPlayerPawnPtr = 0;
            return;
        }

        // Explicitly ignore the menu / loading placeholder pawn P_InitPawn_C
        string className = pawn.GetClass()?.GetName() ?? string.Empty;
        if (string.Equals(className, "P_InitPawn_C", StringComparison.OrdinalIgnoreCase) ||
            pawn.GetName().Contains("P_InitPawn", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (pawn.Address != _lastPlayerPawnPtr)
        {
            _lastPlayerPawnPtr = pawn.Address;
            _cachedTimeMgrPtr = 0;
            _hasTimeBaseline = false;
            _pendingTimeFollowupProbe = false;

            var now = DateTime.UtcNow;
            if (now - _lastSaveLoadedUtc >= PlayerSpawnSuppressWindow &&
                now - _lastNewCampaignUtc >= PlayerSpawnSuppressWindow)
            {
                string? resolvedSlot = TryResolveActiveSaveSlot(ctx: null, out string? filePath, forSave: false);
                if (string.IsNullOrWhiteSpace(resolvedSlot) && _saveSession != null && !_saveSession.IsNewCampaignSession)
                {
                    resolvedSlot = _saveSession.ActiveSaveSlotName;
                    filePath ??= _saveSession.LastTouchedSaveFilePath;
                }

                string slotName = string.IsNullOrWhiteSpace(resolvedSlot) ? "default" : resolvedSlot;
                bool isQuickOrAutoSave = IsQuickOrAutoSaveName(slotName);
                _lastSaveLoadedUtc = now;
                _saveSession?.UpdateActiveSave(slotName, filePath, isNewCampaign: false);
                _lifecycle.NotifySaveLoaded(slotName, filePath, isQuickOrAutoSave);
            }

            _lifecycle.NotifyPlayerSpawned(pc.Address, pawn.Address);
        }
    }

    private void OnLoadHookPostfix(UFunctionHookContext ctx, bool isQuickOrAutoSave)
    {
        var now = DateTime.UtcNow;
        if (now - _lastSaveLoadedUtc < SaveDebounceWindow)
        {
            return;
        }

        string? paramSlot = TryReadFStringParam(ctx, "SlotName") ?? TryReadFStringParam(ctx, "SaveSlotName");
        if (!IsPlaceholderSaveSlotName(paramSlot))
        {
            _lastExplicitLoadedSlotName = paramSlot!.Trim();
            _lastExplicitLoadedSlotUtc = now;
        }

        string? resolvedSlot = TryResolveActiveSaveSlot(ctx, out string? filePath, forSave: false);
        string slotName = string.IsNullOrWhiteSpace(resolvedSlot) ? "default" : resolvedSlot;
        if (!isQuickOrAutoSave)
        {
            isQuickOrAutoSave = IsQuickOrAutoSaveName(slotName);
        }

        _lastSaveLoadedUtc = now;
        _cachedTimeMgrPtr = 0;
        _cachedPcPtr = 0;
        _hasTimeBaseline = false;
        _pendingTimeFollowupProbe = false;
        _lastPlayerPawnPtr = 0;
        _saveSession?.UpdateActiveSave(slotName, filePath, isNewCampaign: false);
        _lifecycle.NotifySaveLoaded(slotName, filePath, isQuickOrAutoSave);
    }

    private void OnSaveHookPrefix(UFunctionHookContext ctx, bool isQuickOrAutoSave)
    {
        var now = DateTime.UtcNow;
        if (now - _lastSaveSavingUtc < SaveDebounceWindow)
        {
            return;
        }

        string? resolvedSlot = TryResolveActiveSaveSlot(ctx, out string? filePath, forSave: true);
        string slotName = string.IsNullOrWhiteSpace(resolvedSlot)
            ? (_saveSession?.ActiveSaveSlotName ?? "default")
            : resolvedSlot;
        if (!isQuickOrAutoSave)
        {
            isQuickOrAutoSave = IsQuickOrAutoSaveName(slotName);
        }

        _lastSaveSavingUtc = now;
        _saveSession?.UpdateActiveSave(slotName, filePath, isNewCampaign: false);
        if (!_lifecycle.NotifySaveSaving(slotName, filePath, isQuickOrAutoSave))
        {
            ctx.SkipOriginal = true;
        }
    }

    private void OnLoadNewGameMapsPostfix(UFunctionHookContext ctx)
    {
        string? slotName = TryReadGameModeSlotName()
            ?? TryReadFStringParam(ctx, "SlotName");
        string? filePath = !string.IsNullOrWhiteSpace(slotName)
            ? TryFindSaveFilePathForSlot(slotName)
            : null;
        string worldKey = TryReadFStringParam(ctx, "MapName")
            ?? TryReadFStringParam(ctx, "LevelName")
            ?? TryReadFStringParam(ctx, "WorldName")
            ?? (!string.IsNullOrWhiteSpace(slotName) ? slotName : "NewCampaign");

        _lastNewCampaignUtc = DateTime.UtcNow;
        _hasTimeBaseline = false;
        _lastPlayerPawnPtr = 0;
        _saveSession?.UpdateActiveSave(slotName, filePath, isNewCampaign: true);
        _lifecycle.NotifyNewCampaignStarted(worldKey);
    }

    private static bool IsQuickOrAutoSaveName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.Contains("QuickSave", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AutoSave", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Quick_Save", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Auto_Save", StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe string? TryReadFStringParam(UFunctionHookContext ctx, string paramName)
    {
        if (ctx.Params == 0 || ctx.UFunction == 0)
        {
            return null;
        }

        if (!NativeHostBridge.TryGetPropertyOffset(ctx.UFunction, paramName, out int offset, out _))
        {
            return null;
        }

        byte* basePtr = (byte*)ctx.Params + offset;
        nint dataPtr = *(nint*)basePtr;
        int num = *(int*)(basePtr + 8);
        if (dataPtr == 0 || num <= 0 || num > 4096)
        {
            return null;
        }

        return Marshal.PtrToStringUni(dataPtr, Math.Max(0, num - 1));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _saveDirTimer?.Dispose();
        _saveDirTimer = null;
        foreach (var reg in _hookRegistrations)
        {
            reg.Dispose();
        }

        _hookRegistrations.Clear();
    }
}
