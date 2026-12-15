namespace Longhouse.Butter;

public enum Season
{
    Spring = 0,
    Summer = 1,
    Autumn = 2,
    Winter = 3
}

public sealed record GameInitializedEvent(string GameVersion);
public sealed record GameTickEvent(float DeltaSeconds);
public sealed record SaveLoadedEvent(string SaveSlotName);
public sealed record SaveSavingEvent(string SaveSlotName) : ICancellableEvent
{
    public bool IsCancelled { get; set; }
}

public sealed record SeasonChangedEvent(Season PreviousSeason, Season NewSeason, int Year);
public sealed record DayChangedEvent(int NewDay, Season CurrentSeason, int Year);
public sealed record HourChangedEvent(int NewHour, int CurrentDay, Season CurrentSeason, int Year);
public sealed record PlayerSpawnedEvent(nint PlayerControllerPtr, nint PawnPtr);

public interface IGameLifecycleService
{
    Season CurrentSeason { get; }
    int CurrentYear { get; }
    int CurrentDay { get; }
    int CurrentHour { get; }
    void NotifyGameInitialized(string gameVersion);
    void NotifyTick(float deltaSeconds);
    void NotifySaveLoaded(string saveSlotName);
    bool NotifySaveSaving(string saveSlotName);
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
    public int CurrentHour { get; private set; }

    public GameLifecycleService(IEventBus eventBus)
    {
        _eventBus = eventBus;
    }

    public void NotifyGameInitialized(string gameVersion)
        => _eventBus.Publish(new GameInitializedEvent(gameVersion));

    public void NotifyTick(float deltaSeconds)
        => _eventBus.Publish(new GameTickEvent(deltaSeconds));

    public void NotifySaveLoaded(string saveSlotName)
        => _eventBus.Publish(new SaveLoadedEvent(saveSlotName));

    public bool NotifySaveSaving(string saveSlotName)
    {
        var evt = new SaveSavingEvent(saveSlotName);
        _eventBus.Publish(evt);
        return !evt.IsCancelled;
    }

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
