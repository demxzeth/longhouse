using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Runtime;

/// <summary>
/// Automatically drives <see cref="IGameLifecycleService"/> events from live UE4.27 world state:
/// - 0.5s throttled tick polling of <c>BP_TimeManager_C.Time</c> -> <see cref="HourChangedEvent"/>, <see cref="DayChangedEvent"/>, <see cref="SeasonChangedEvent"/>
/// - 0.5s throttled tick polling of <c>PC_Player_C.PlayerCharacterReference</c> (ignoring <c>P_InitPawn_C</c>) -> <see cref="PlayerSpawnedEvent"/>
/// - ProcessEvent hooks on <c>GameplayStatics.LoadGameFromSlot</c> / <c>SaveGameToSlot</c> -> <see cref="SaveLoadedEvent"/> / <see cref="SaveSavingEvent"/>
/// </summary>
public sealed class GameLifecycleObserver : IDisposable
{
    private const float PollIntervalSeconds = 0.5f;
    private const string LoadGameFn = "Function /Script/Engine.GameplayStatics.LoadGameFromSlot";
    private const string SaveGameFn = "Function /Script/Engine.GameplayStatics.SaveGameToSlot";

    [StructLayout(LayoutKind.Sequential)]
    private struct RawGameTime
    {
        public int Year;
        public int Season;
        public int Day;
        public int Hour;
        public int Minute;
    }

    private readonly IGameLifecycleService _lifecycle;
    private readonly UFunctionHookRegistry _hooks;
    private readonly ILogger _logger;
    private readonly List<UFunctionHookRegistration> _hookRegistrations = new();

    private float _elapsed;
    private bool _hasTimeBaseline;
    private int _lastYear;
    private int _lastSeason;
    private int _lastDay;
    private int _lastHour;
    private nint _lastPlayerPawnPtr;
    private bool _disposed;

    public GameLifecycleObserver(
        IGameLifecycleService lifecycle,
        UFunctionHookRegistry hooks,
        ILogger? logger = null)
    {
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
        _logger = logger ?? new LonghouseLogger("Longhouse.LifecycleObserver");
    }

    public void Start()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return;
        }

        try
        {
            _hookRegistrations.Add(_hooks.Register(
                "Longhouse.Runtime",
                LoadGameFn,
                UFunctionHookPhase.Postfix,
                OnLoadGameFromSlotPostfix));

            _hookRegistrations.Add(_hooks.Register(
                "Longhouse.Runtime",
                SaveGameFn,
                UFunctionHookPhase.Prefix,
                OnSaveGameToSlotPrefix));
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to register save/load lifecycle hooks: {ex.Message}");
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

    private void PollTimeManager()
    {
        var timeMgr = UWorldQuery.FindFirstLiveInstance("BP_TimeManager_C", persistentLevelOnly: true);
        if (timeMgr == null || !timeMgr.IsValid)
        {
            return;
        }

        if (!TryReadGameTime(timeMgr, out int year, out int seasonRaw, out int day, out int hour))
        {
            return;
        }

        var season = (Season)Math.Clamp(seasonRaw, 0, 3);

        if (!_hasTimeBaseline)
        {
            _hasTimeBaseline = true;
            _lastYear = year;
            _lastSeason = seasonRaw;
            _lastDay = day;
            _lastHour = hour;
            return;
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

    private static bool TryReadGameTime(UObject timeMgr, out int year, out int season, out int day, out int hour)
    {
        if (timeMgr.TryGetProperty("Time", out RawGameTime raw) &&
            raw.Year >= 1 && raw.Year <= 10000 &&
            raw.Season >= 0 && raw.Season <= 3 &&
            raw.Day >= 1 && raw.Day <= 31 &&
            raw.Hour >= 0 && raw.Hour <= 23)
        {
            year = raw.Year;
            season = raw.Season;
            day = raw.Day;
            hour = raw.Hour;
            return true;
        }

        // Fallback to individual properties if present
        bool hasHour = timeMgr.TryGetProperty("Hour", out hour);
        bool hasDay = timeMgr.TryGetProperty("Day", out day);
        bool hasSeason = timeMgr.TryGetProperty("Season", out season);
        bool hasYear = timeMgr.TryGetProperty("Year", out year);

        if (hasHour || hasDay || hasSeason || hasYear)
        {
            if (!hasYear) year = 1;
            if (!hasSeason) season = 0;
            if (!hasDay) day = 1;
            if (!hasHour) hour = 0;
            return true;
        }

        year = 0;
        season = 0;
        day = 0;
        hour = 0;
        return false;
    }

    private void PollPlayerSpawn()
    {
        var pc = UWorldQuery.FindFirstLiveInstance("PC_Player_C", persistentLevelOnly: true);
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
            _lifecycle.NotifyPlayerSpawned(pc.Address, pawn.Address);
        }
    }

    private void OnLoadGameFromSlotPostfix(UFunctionHookContext ctx)
    {
        string slotName = TryReadFStringParam(ctx, "SlotName") ?? "default";
        _hasTimeBaseline = false;
        _lastPlayerPawnPtr = 0;
        _lifecycle.NotifySaveLoaded(slotName);
    }

    private void OnSaveGameToSlotPrefix(UFunctionHookContext ctx)
    {
        string slotName = TryReadFStringParam(ctx, "SlotName") ?? "default";
        if (!_lifecycle.NotifySaveSaving(slotName))
        {
            ctx.SkipOriginal = true;
        }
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
        foreach (var reg in _hookRegistrations)
        {
            reg.Dispose();
        }

        _hookRegistrations.Clear();
    }
}
