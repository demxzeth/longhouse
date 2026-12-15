using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// In-game calendar date and time snapshot from Medieval Dynasty's <c>BP_TimeManager_C</c>.
/// </summary>
public sealed record GameDateTime(
    int Year,
    Season Season,
    int Day,
    int Hour,
    int Minute)
{
    /// <summary>
    /// Human-readable time-of-day label derived from <see cref="Hour"/> (0–23).
    /// </summary>
    public string TimeOfDayLabel
    {
        get
        {
            int normalizedHour = ((Hour % 24) + 24) % 24;
            return normalizedHour switch
            {
                >= 5 and < 7 => "Dawn",
                >= 7 and < 11 => "Morning",
                >= 11 and < 14 => "Midday",
                >= 14 and < 18 => "Afternoon",
                >= 18 and < 20 => "Evening",
                >= 20 and < 22 => "Dusk",
                _ => "Night"
            };
        }
    }
}

/// <summary>
/// High-level weather condition in Medieval Dynasty.
/// </summary>
public enum WeatherKind
{
    Clear = 0,
    Cloudy = 1,
    Overcast = 2,
    Rain = 3,
    Storm = 4,
    Fog = 5,
    Snow = 6
}

/// <summary>
/// Current weather conditions snapshot.
/// </summary>
public sealed record WeatherSnapshot(
    WeatherKind Kind,
    float TemperatureCelsius,
    float WindStrength,
    float PrecipitationIntensity);

/// <summary>
/// Event payload emitted when a player crime is witnessed or recorded.
/// </summary>
public sealed record CrimeEvent(
    string CrimeType,
    nint WitnessActorPtr,
    GameVector3 Location,
    float DynastyReputationPenalty,
    int FineCoins);

/// <summary>
/// Service for reading in-game date/time and weather state.
/// </summary>
public interface IWorldEnvironmentService
{
    /// <summary>Returns the current in-game date and time.</summary>
    GameDateTime GetDateTime();

    /// <summary>Returns the current weather snapshot.</summary>
    WeatherSnapshot GetWeather();
}

/// <summary>
/// Service for observing player crime events (theft, assault, trespass).
/// </summary>
public interface ICrimeService
{
    /// <summary>Raised whenever a crime event is detected or reported.</summary>
    event Action<CrimeEvent>? CrimeCommitted;

    /// <summary>Manually publishes a crime event to subscribers and the shared event bus.</summary>
    void ReportCrime(CrimeEvent crimeEvent);
}

/// <summary>
/// Default implementation of <see cref="IWorldEnvironmentService"/>.
/// </summary>
public sealed class WorldEnvironmentService : IWorldEnvironmentService
{
    private readonly IGameLifecycleService? _lifecycle;

    public WorldEnvironmentService(IGameLifecycleService? lifecycle = null)
    {
        _lifecycle = lifecycle;
    }

    public GameDateTime GetDateTime()
    {
        if (NativeHostBridge.IsInitialized)
        {
            var timeMgr = GameObjectResolver.FindTimeManager();
            if (timeMgr != null && timeMgr.IsValid)
            {
                int year = timeMgr.TryGetProperty<int>("Year", out int y) ? Math.Max(1, y) : (_lifecycle?.CurrentYear ?? 1);
                int seasonRaw = timeMgr.TryGetProperty<int>("Season", out int s) ? s : (int)(_lifecycle?.CurrentSeason ?? Season.Spring);
                int day = timeMgr.TryGetProperty<int>("Day", out int d) ? Math.Max(1, d) : (_lifecycle?.CurrentDay ?? 1);
                int hour = timeMgr.TryGetProperty<int>("Hour", out int h) ? h : 8;
                int minute = timeMgr.TryGetProperty<int>("Minute", out int m) ? m : 0;

                if (hour == 8 && minute == 0 && timeMgr.TryGetProperty<float>("Time", out float timeOfDay) && timeOfDay >= 0f)
                {
                    int totalMinutes = (int)MathF.Floor(timeOfDay * 60f);
                    hour = (totalMinutes / 60) % 24;
                    minute = totalMinutes % 60;
                }

                Season season = (Season)Math.Clamp(seasonRaw, 0, 3);
                return new GameDateTime(year, season, day, Math.Clamp(hour, 0, 23), Math.Clamp(minute, 0, 59));
            }
        }

        return new GameDateTime(
            Year: _lifecycle?.CurrentYear ?? 1,
            Season: _lifecycle?.CurrentSeason ?? Season.Spring,
            Day: _lifecycle?.CurrentDay ?? 1,
            Hour: 8,
            Minute: 0);
    }

    public WeatherSnapshot GetWeather()
    {
        if (NativeHostBridge.IsInitialized)
        {
            var weatherMgr = GameObjectResolver.FindWeatherManager();
            if (weatherMgr != null && weatherMgr.IsValid)
            {
                int rawKind = weatherMgr.TryGetProperty<int>("CurrentWeather", out int wk) ? wk : 0;
                float temp = weatherMgr.TryGetProperty<float>("Temperature", out float t) ? t : 16f;
                float wind = weatherMgr.TryGetProperty<float>("WindStrength", out float w) ? w : 0.2f;
                float precip = weatherMgr.TryGetProperty<float>("Precipitation", out float p) ? p : 0f;

                var kind = Enum.IsDefined(typeof(WeatherKind), rawKind) ? (WeatherKind)rawKind : WeatherKind.Clear;
                return new WeatherSnapshot(kind, temp, Math.Clamp(wind, 0f, 1f), Math.Clamp(precip, 0f, 1f));
            }
        }

        return new WeatherSnapshot(WeatherKind.Clear, TemperatureCelsius: 16.0f, WindStrength: 0.1f, PrecipitationIntensity: 0.0f);
    }
}

/// <summary>
/// Default implementation of <see cref="ICrimeService"/>.
/// </summary>
public sealed class CrimeService : ICrimeService, IDisposable
{
    private readonly IEventBus? _eventBus;
    private readonly ILogger _logger;
    private readonly List<IDisposable> _hooks = new();
    private bool _disposed;

    public event Action<CrimeEvent>? CrimeCommitted;

    public CrimeService(
        IEventBus? eventBus = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null)
    {
        _eventBus = eventBus;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.Crime");

        if (hooks != null && NativeHostBridge.IsInitialized)
        {
            TryRegisterCrimeHooks(hooks);
        }
    }

    public void ReportCrime(CrimeEvent crimeEvent)
    {
        ArgumentNullException.ThrowIfNull(crimeEvent);
        CrimeCommitted?.Invoke(crimeEvent);
        _eventBus?.Publish(crimeEvent);
    }

    private void TryRegisterCrimeHooks(UFunctionHookRegistry hooks)
    {
        try
        {
            _hooks.Add(hooks.Register(
                "Longhouse.Game.CrimeService",
                "Function /Game/Blueprints/NPC/BP_NPC.BP_NPC_C:ReportCrime",
                UFunctionHookPhase.Postfix,
                OnCrimeHook));
        }
        catch (Exception ex)
        {
            _logger.Debug($"Crime hooks not attached: {ex.Message}");
        }
    }

    private void OnCrimeHook(UFunctionHookContext ctx)
    {
        var witness = ctx.UObject != 0 ? new UObject(ctx.UObject) : null;
        var loc = witness != null ? GameObjectResolver.GetActorLocation(witness) : GameVector3.Zero;
        ReportCrime(new CrimeEvent(
            CrimeType: "WitnessedCrime",
            WitnessActorPtr: ctx.UObject,
            Location: loc,
            DynastyReputationPenalty: 50f,
            FineCoins: 0));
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
