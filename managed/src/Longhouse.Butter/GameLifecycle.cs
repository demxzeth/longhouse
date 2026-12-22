using System.Runtime.InteropServices;

namespace Longhouse.Butter;

public enum Season
{
    Spring = 0,
    Summer = 1,
    Autumn = 2,
    Winter = 3
}

/// <summary>
/// UE4.27 <c>ST_Time</c> struct layout (24 bytes) on <c>BP_TimeManager_C.Time</c>.
/// Verified in Medieval Dynasty 2.7.0.5: Hour, Minute, Second, Day, Season, Year.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct StGameTime
{
    public int Hour;
    public int Minute;
    public int Second;
    public int Day;
    public int Season;
    public int Year;

    public int NormalizedDay => Day <= 0 ? 1 : Day;

    public bool IsValid => Year is >= 1 and <= 10000
        && Season is >= 0 and <= 3
        && Day is >= 0 and <= 31
        && Hour is >= 0 and <= 23
        && Minute is >= 0 and <= 59
        && Second is >= 0 and <= 59;
}

public sealed record GameInitializedEvent(string GameVersion);
public sealed record GameTickEvent(float DeltaSeconds);
public sealed record SaveLoadedEvent(string SaveSlotName, string? SaveFilePath = null, bool IsQuickOrAutoSave = false);
public sealed record SaveSavingEvent(string SaveSlotName, string? SaveFilePath = null, bool IsQuickOrAutoSave = false) : ICancellableEvent
{
    public bool IsCancelled { get; set; }
}

public sealed record NewCampaignStartedEvent(string WorldKey);
public sealed record SeasonChangedEvent(Season PreviousSeason, Season NewSeason, int Year);
public sealed record DayChangedEvent(int NewDay, Season CurrentSeason, int Year);
public sealed record HourChangedEvent(int NewHour, int CurrentDay, Season CurrentSeason, int Year);
public sealed record PlayerSpawnedEvent(nint PlayerControllerPtr, nint PawnPtr);

public interface ISaveSessionService
{
    string? ActiveSaveSlotName { get; }
    string? LastTouchedSaveFilePath { get; }
    bool IsNewCampaignSession { get; }
    void UpdateActiveSave(string? saveSlotName, string? saveFilePath = null, bool isNewCampaign = false);
}

public sealed class SaveSessionService : ISaveSessionService
{
    private readonly object _gate = new();
    private string? _activeSaveSlotName;
    private string? _lastTouchedSaveFilePath;
    private bool _isNewCampaignSession;

    public string? ActiveSaveSlotName
    {
        get
        {
            lock (_gate)
            {
                return _activeSaveSlotName;
            }
        }
    }

    public string? LastTouchedSaveFilePath
    {
        get
        {
            lock (_gate)
            {
                return _lastTouchedSaveFilePath;
            }
        }
    }

    public bool IsNewCampaignSession
    {
        get
        {
            lock (_gate)
            {
                return _isNewCampaignSession;
            }
        }
    }

    public void UpdateActiveSave(string? saveSlotName, string? saveFilePath = null, bool isNewCampaign = false)
    {
        lock (_gate)
        {
            _activeSaveSlotName = string.IsNullOrWhiteSpace(saveSlotName) ? null : saveSlotName.Trim();
            _lastTouchedSaveFilePath = string.IsNullOrWhiteSpace(saveFilePath) ? null : saveFilePath.Trim();
            _isNewCampaignSession = isNewCampaign;
        }
    }
}

public interface IGameLifecycleService
{
    Season CurrentSeason { get; }
    int CurrentYear { get; }
    int CurrentDay { get; }
    int CurrentHour { get; }
    int CurrentMinute { get; }
    void UpdateTimeSnapshot(int year, Season season, int day, int hour, int minute);
    void NotifyGameInitialized(string gameVersion);
    void NotifyTick(float deltaSeconds);
    void NotifySaveLoaded(string saveSlotName, string? saveFilePath = null, bool isQuickOrAutoSave = false);
    bool NotifySaveSaving(string saveSlotName, string? saveFilePath = null, bool isQuickOrAutoSave = false);
    void NotifyNewCampaignStarted(string worldKey);
    void NotifySeasonChanged(Season newSeason, int year);
    void NotifyDayChanged(int newDay, Season currentSeason, int year);
    void NotifyHourChanged(int newHour, int currentDay, Season currentSeason, int year);
    void NotifyPlayerSpawned(nint playerControllerPtr, nint pawnPtr);
}

public sealed class GameLifecycleService : IGameLifecycleService
{
    private readonly IEventBus _eventBus;

    public Season CurrentSeason { get; private set; } = Season.Spring;
    public int CurrentYear { get; private set; } = 1;
    public int CurrentDay { get; private set; } = 1;
    public int CurrentHour { get; private set; } = 8;
    public int CurrentMinute { get; private set; }

    public GameLifecycleService(IEventBus eventBus)
    {
        _eventBus = eventBus;
    }

    public void UpdateTimeSnapshot(int year, Season season, int day, int hour, int minute)
    {
        CurrentYear = Math.Max(1, year);
        CurrentSeason = (Season)Math.Clamp((int)season, 0, 3);
        CurrentDay = Math.Max(1, day);
        CurrentHour = Math.Clamp(hour, 0, 23);
        CurrentMinute = Math.Clamp(minute, 0, 59);
    }

    public void NotifyGameInitialized(string gameVersion)
        => _eventBus.Publish(new GameInitializedEvent(gameVersion));

    public void NotifyTick(float deltaSeconds)
        => _eventBus.Publish(new GameTickEvent(deltaSeconds));

    public void NotifySaveLoaded(string saveSlotName, string? saveFilePath = null, bool isQuickOrAutoSave = false)
        => _eventBus.Publish(new SaveLoadedEvent(saveSlotName, saveFilePath, isQuickOrAutoSave));

    public bool NotifySaveSaving(string saveSlotName, string? saveFilePath = null, bool isQuickOrAutoSave = false)
    {
        var evt = new SaveSavingEvent(saveSlotName, saveFilePath, isQuickOrAutoSave);
        _eventBus.Publish(evt);
        return !evt.IsCancelled;
    }

    public void NotifyNewCampaignStarted(string worldKey)
        => _eventBus.Publish(new NewCampaignStartedEvent(worldKey));

    public void NotifySeasonChanged(Season newSeason, int year)
    {
        var prev = CurrentSeason;
        CurrentSeason = newSeason;
        CurrentYear = year;
        _eventBus.Publish(new SeasonChangedEvent(prev, newSeason, year));
    }

    public void NotifyDayChanged(int newDay, Season currentSeason, int year)
    {
        CurrentDay = newDay;
        CurrentSeason = currentSeason;
        CurrentYear = year;
        _eventBus.Publish(new DayChangedEvent(newDay, currentSeason, year));
    }

    public void NotifyHourChanged(int newHour, int currentDay, Season currentSeason, int year)
    {
        CurrentHour = newHour;
        CurrentDay = currentDay;
        CurrentSeason = currentSeason;
        CurrentYear = year;
        _eventBus.Publish(new HourChangedEvent(newHour, currentDay, currentSeason, year));
    }

    public void NotifyPlayerSpawned(nint playerControllerPtr, nint pawnPtr)
        => _eventBus.Publish(new PlayerSpawnedEvent(playerControllerPtr, pawnPtr));
}
