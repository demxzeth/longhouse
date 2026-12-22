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
/// Service for reading in-game date/time, weather state, and settlement resolution.
/// </summary>
public interface IWorldEnvironmentService
{
    /// <summary>Returns the current in-game date and time.</summary>
    GameDateTime GetDateTime();

    /// <summary>Returns the current weather snapshot.</summary>
    WeatherSnapshot GetWeather();

    /// <summary>
    /// Returns the active map region identifier: strictly <c>"Valley"</c> or <c>"Oxbow"</c>.
    /// </summary>
    string GetCurrentMapRegion();

    /// <summary>
    /// Resolves the nearest settlement (player village, live marker, or static Valley/Oxbow settlement)
    /// within <paramref name="maxRadiusMeters"/> of <paramref name="worldLocation"/>.
    /// </summary>
    string? ResolveNearestSettlement(GameVector3 worldLocation, float maxRadiusMeters = 350f);

    /// <summary>
    /// Resolves the settlement nearest to the current player character's world location.
    /// </summary>
    string? GetCurrentPlayerSettlement();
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
public sealed class WorldEnvironmentService : IWorldEnvironmentService, IDisposable
{
    private readonly record struct SettlementEntry(string Name, string RussianAlias, GameVector3 Coordinates);
    private readonly record struct CachedBuildingPos(float X, float Y);
    private readonly record struct CachedSettlementMarker(string Name, float X, float Y);

    private sealed class SettlementCacheSnapshot
    {
        public DateTime CachedAtUtc { get; init; }
        public CachedBuildingPos[] PlayerBuildings { get; init; } = Array.Empty<CachedBuildingPos>();
        public string PlayerVillageName { get; init; } = "Player Village";
        public CachedSettlementMarker[] LiveMarkers { get; init; } = Array.Empty<CachedSettlementMarker>();
        public string? ActiveMapName { get; init; }
    }

    private static readonly SettlementEntry[] ValleySettlements =
    {
        new("Gostovia", "Гостовия", new GameVector3(20000f, 15000f, 0f)),
        new("Borowo", "Борово", new GameVector3(-18000f, 45000f, 0f)),
        new("Baranica", "Бараница", new GameVector3(-45000f, 95000f, 0f)),
        new("Tutki", "Тутки", new GameVector3(-65000f, 50000f, 0f)),
        new("Rolnica", "Рольница", new GameVector3(-125000f, 75000f, 0f)),
        new("Denica", "Деница", new GameVector3(-75000f, -10000f, 0f)),
        new("Lesnica", "Лесница", new GameVector3(-145000f, -55000f, 0f)),
        new("Jezerica", "Езерица", new GameVector3(-65000f, -110000f, 0f)),
        new("Hornica", "Горница", new GameVector3(75000f, -95000f, 0f)),
        new("Branica", "Браница", new GameVector3(-55000f, 115000f, 0f))
    };

    private static readonly SettlementEntry[] OxbowSettlements =
    {
        new("Piastovia", "Пястовия", new GameVector3(0f, 0f, 0f)),
        new("Klonica", "Клоница", new GameVector3(-75000f, 65000f, 0f)),
        new("Ostoya", "Остоя", new GameVector3(65000f, -65000f, 0f)),
        new("Skauki", "Скауки", new GameVector3(-65000f, -65000f, 0f))
    };

    private static readonly string[] LiveSettlementClassNames =
    {
        "BP_Marker_Village_C",
        "BP_Village_C",
        "BP_Settlement_C",
        "BP_VillageMarker_C"
    };

    private static readonly string[] MapHintPropertyNames =
    {
        "MapName",
        "CurrentMapName",
        "CurrentMap",
        "WorldName",
        "LevelName",
        "CampaignMap",
        "SelectedMap",
        "MapType",
        "Map"
    };

    private static readonly TimeSpan SettlementCacheTtl = TimeSpan.FromSeconds(20);

    private readonly IGameLifecycleService? _lifecycle;
    private readonly ILogger _logger;
    private readonly object _settlementCacheLock = new();
    private readonly List<IDisposable> _subscriptions = new();
    private SettlementCacheSnapshot? _settlementCache;
    private bool _disposed;

    public WorldEnvironmentService(IGameLifecycleService? lifecycle = null, IEventBus? eventBus = null, ILogger? logger = null)
    {
        _lifecycle = lifecycle;
        _logger = logger ?? new LonghouseLogger("Longhouse.Game.WorldEnv");
        if (eventBus != null)
        {
            _subscriptions.Add(eventBus.Subscribe<SaveLoadedEvent>(_ => InvalidateSettlementCache()));
            _subscriptions.Add(eventBus.Subscribe<NewCampaignStartedEvent>(_ => InvalidateSettlementCache()));
        }
    }

    public void InvalidateSettlementCache()
    {
        lock (_settlementCacheLock)
        {
            _settlementCache = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }

        _subscriptions.Clear();
        InvalidateSettlementCache();
    }

    public GameDateTime GetDateTime()
    {
        if (NativeHostBridge.IsInitialized)
        {
            int year = _lifecycle?.CurrentYear ?? 1;
            int seasonRaw = (int)(_lifecycle?.CurrentSeason ?? Season.Spring);
            int day = _lifecycle?.CurrentDay ?? 1;
            int hour = _lifecycle?.CurrentHour ?? 8;
            int minute = _lifecycle?.CurrentMinute ?? 0;
            bool readAny = false;

            var timeMgr = GameObjectResolver.FindTimeManager();
            if (timeMgr != null && timeMgr.IsValid)
            {
                bool hasRawStruct = timeMgr.TryGetProperty("Time", out StGameTime st)
                    || timeMgr.TryGetProperty("ST_Time", out st)
                    || timeMgr.TryGetProperty("CurrentTime", out st)
                    || timeMgr.TryGetProperty("GameTime", out st);

                if (hasRawStruct)
                {
                    if (st.Hour is >= 0 and <= 23) { hour = st.Hour; readAny = true; }
                    if (st.Minute is >= 0 and <= 59) { minute = st.Minute; readAny = true; }
                    if (st.Year is >= 1 and <= 10000) { year = st.Year; readAny = true; }
                    if (st.Day is >= 0 and <= 31) { day = st.NormalizedDay; readAny = true; }
                    if (st.Season is >= 0 and <= 3) { seasonRaw = st.Season; readAny = true; }
                }
                else
                {
                    if (timeMgr.TryGetProperty<int>("Year", out int y) && y >= 1) { year = y; readAny = true; }
                    if (timeMgr.TryGetProperty<int>("Season", out int s) && s >= 0 && s <= 3) { seasonRaw = s; readAny = true; }
                    if (timeMgr.TryGetProperty<int>("Day", out int d) && d >= 1) { day = d; readAny = true; }
                    if (timeMgr.TryGetProperty<int>("Hour", out int h) && h >= 0 && h <= 23) { hour = h; readAny = true; }
                    if (timeMgr.TryGetProperty<int>("Minute", out int m) && m >= 0 && m <= 59) { minute = m; readAny = true; }
                }

                // 2.7.0.5: GetCurrentYear / GetCurrentSeason authoritative cross-check.
                if (year <= 1)
                {
                    using var yearCall = UFunctionCall.Create(timeMgr, "GetCurrentYear");
                    if (yearCall.IsValid && yearCall.TryInvoke() && yearCall.TryGetResult<int>(out int fnYear, "Year") && fnYear >= 1)
                    {
                        year = fnYear;
                        readAny = true;
                    }
                }

                using (var seasonCall = UFunctionCall.Create(timeMgr, "GetCurrentSeason"))
                {
                    if (seasonCall.IsValid && seasonCall.TryInvoke())
                    {
                        if (seasonCall.TryGetResult<int>(out int fnSeason, "Season") && fnSeason >= 0 && fnSeason <= 3)
                        {
                            seasonRaw = fnSeason;
                            readAny = true;
                        }
                        else if (seasonCall.TryGetResult<byte>(out byte fnSeasonEnum, "Season_Enum") && fnSeasonEnum <= 3)
                        {
                            seasonRaw = fnSeasonEnum;
                            readAny = true;
                        }
                    }
                }
            }

            // Cross-check with BP_WeatherManager_C whenever timeMgr did not yield valid hours/date.
            var weatherMgr = GameObjectResolver.FindWeatherManager();
            if (weatherMgr != null && weatherMgr.IsValid)
            {
                if (!readAny && weatherMgr.TryGetProperty("Time", out StGameTime wst) && wst.Hour is >= 0 and <= 23)
                {
                    if (wst.Year is >= 1 and <= 10000) year = wst.Year;
                    if (wst.Season is >= 0 and <= 3) seasonRaw = wst.Season;
                    if (wst.Day is >= 0 and <= 31) day = wst.NormalizedDay;
                    hour = wst.Hour;
                    if (wst.Minute is >= 0 and <= 59) minute = wst.Minute;
                    readAny = true;
                }
                else if (!readAny)
                {
                    if (weatherMgr.TryGetProperty<int>("Season", out int ws) && ws >= 0 && ws <= 3)
                    {
                        seasonRaw = ws;
                        readAny = true;
                    }
                    else if (weatherMgr.TryGetProperty<byte>("CurrentSeason", out byte wcs) && wcs <= 3)
                    {
                        seasonRaw = wcs;
                        readAny = true;
                    }

                    if (weatherMgr.TryGetProperty<float>("TimeOfDay", out float tod) && float.IsFinite(tod))
                    {
                        float todHours = tod <= 1.01f && tod >= 0f ? tod * 24f : tod;
                        if (todHours >= 0f && todHours < 24f)
                        {
                            hour = (int)MathF.Floor(todHours);
                            minute = (int)MathF.Floor((todHours - hour) * 60f);
                            readAny = true;
                        }
                    }
                }
            }

            if (readAny)
            {
                return new GameDateTime(year, (Season)Math.Clamp(seasonRaw, 0, 3), day, hour, minute);
            }
        }

        return new GameDateTime(
            _lifecycle?.CurrentYear ?? 1,
            _lifecycle?.CurrentSeason ?? Season.Spring,
            _lifecycle?.CurrentDay ?? 1,
            _lifecycle?.CurrentHour ?? 8,
            _lifecycle?.CurrentMinute ?? 0);
    }

    /// <summary>
    /// Converts raw temperature values from Medieval Dynasty <c>BP_WeatherManager_C</c>
    /// to Celsius. In UE4/2.7.0.5 <c>WorldTemperature</c> is stored in Kelvin
    /// (e.g. <c>287.8 K</c> = <c>+14.65 °C</c>).
    /// </summary>
    public static float NormalizeTemperatureCelsius(float rawTemp)
    {
        if (!float.IsFinite(rawTemp))
        {
            return 16f;
        }

        if (rawTemp > 150f && rawTemp < 400f)
        {
            return rawTemp - 273.15f;
        }

        return rawTemp;
    }

    /// <summary>
    /// Classifies raw weather parameters (Medieval Dynasty 2.7.0.5 <c>BP_WeatherManager_C</c>)
    /// into a high-level <see cref="WeatherKind"/>.
    /// </summary>
    public static WeatherKind ClassifyWeather(
        bool isPrecipitating,
        float precipIntensity,
        float cloudDensity,
        float fogDensity,
        float windIntensity,
        float tempCelsius,
        Season season)
    {
        if (isPrecipitating || precipIntensity > 0.05f)
        {
            if (season == Season.Winter || tempCelsius <= 0.5f)
            {
                return WeatherKind.Snow;
            }

            if (precipIntensity >= 0.7f && windIntensity >= 0.5f)
            {
                return WeatherKind.Storm;
            }

            return WeatherKind.Rain;
        }

        if (fogDensity >= 0.4f)
        {
            return WeatherKind.Fog;
        }

        if (cloudDensity >= 0.75f)
        {
            return WeatherKind.Overcast;
        }

        if (cloudDensity >= 0.35f)
        {
            return WeatherKind.Cloudy;
        }

        return WeatherKind.Clear;
    }

    public WeatherSnapshot GetWeather()
    {
        if (NativeHostBridge.IsInitialized)
        {
            var weatherMgr = GameObjectResolver.FindWeatherManager();
            if (weatherMgr != null && weatherMgr.IsValid)
            {
                bool hasPrecipBool = weatherMgr.TryGetProperty<byte>("Precipitation", out byte precipBool);
                bool isPrecipitating = hasPrecipBool && precipBool != 0;

                float precipIntensity = 0f;
                bool hasPrecipFloat = weatherMgr.TryGetProperty<float>("PrecipitationIntensity", out precipIntensity)
                    || weatherMgr.TryGetProperty<float>("Precipitation", out precipIntensity);
                if (!hasPrecipFloat && isPrecipitating)
                {
                    precipIntensity = 0.5f;
                }

                float temp = 16f;
                if (weatherMgr.TryGetProperty<float>("WorldTemperature", out float wt) && float.IsFinite(wt))
                {
                    temp = NormalizeTemperatureCelsius(wt);
                }
                else if (weatherMgr.TryGetProperty<int>("WorldTemperatureRep", out int wtr))
                {
                    temp = NormalizeTemperatureCelsius(wtr);
                }
                else if (weatherMgr.TryGetProperty<float>("CurrentTemperature", out float ct) && float.IsFinite(ct))
                {
                    temp = NormalizeTemperatureCelsius(ct);
                }
                else if (weatherMgr.TryGetProperty<float>("Temperature", out float lt) && float.IsFinite(lt))
                {
                    temp = NormalizeTemperatureCelsius(lt);
                }

                float cloudDensity = weatherMgr.TryGetProperty<float>("CloudDensity", out float cd) && float.IsFinite(cd) ? cd : 0f;
                float fogDensity = weatherMgr.TryGetProperty<float>("FogDensity", out float fd) && float.IsFinite(fd) ? fd : 0f;
                float wind = 0.1f;
                if (weatherMgr.TryGetProperty<float>("WindIntensity", out float wi) && float.IsFinite(wi))
                {
                    wind = wi;
                }
                else if (weatherMgr.TryGetProperty<float>("WindStrength", out float ws) && float.IsFinite(ws))
                {
                    wind = ws;
                }

                Season season = GetDateTime().Season;
                WeatherKind kind;
                if (hasPrecipBool || hasPrecipFloat || cloudDensity > 0f || fogDensity > 0f)
                {
                    kind = ClassifyWeather(isPrecipitating, precipIntensity, cloudDensity, fogDensity, wind, temp, season);
                }
                else if (weatherMgr.TryGetProperty<int>("CurrentWeather", out int wk) && Enum.IsDefined(typeof(WeatherKind), wk))
                {
                    kind = (WeatherKind)wk;
                }
                else
                {
                    kind = ClassifyWeather(isPrecipitating, precipIntensity, cloudDensity, fogDensity, wind, temp, season);
                }

                return new WeatherSnapshot(kind, temp, Math.Clamp(wind, 0f, 1f), Math.Clamp(precipIntensity, 0f, 1f));
            }
        }

        return new WeatherSnapshot(WeatherKind.Clear, TemperatureCelsius: 16.0f, WindStrength: 0.1f, PrecipitationIntensity: 0.0f);
    }

    public string GetCurrentMapRegion()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return "Valley";
        }

        var cache = GetOrRefreshSettlementCache();
        return IsOxbowMap(cache.ActiveMapName) ? "Oxbow" : "Valley";
    }

    public string? ResolveNearestSettlement(GameVector3 worldLocation, float maxRadiusMeters = 350f)
    {
        if (maxRadiusMeters <= 0f || float.IsNaN(maxRadiusMeters) || float.IsInfinity(maxRadiusMeters))
        {
            return null;
        }

        if (!NativeHostBridge.IsInitialized)
        {
            return ResolveNearestSettlementFromCoordinates(worldLocation, "Valley", maxRadiusMeters);
        }

        var cache = GetOrRefreshSettlementCache();
        float maxRadiusCm = maxRadiusMeters * 100f;
        float maxRadiusCmSq = maxRadiusCm * maxRadiusCm;

        // 1) Check live settlement/village marker actors first (BP_Marker_Village_C etc.).
        // In Medieval Dynasty 2.7.x, BP_MasterBuilding_C is the base class for NPC town buildings
        // as well as player buildings, so checking live town markers first prevents Piastovia/Klonica/etc.
        // from being misclassified as "Player Village".
        string? nearestLiveName = null;
        float bestLiveDistSq = maxRadiusCmSq;
        var markers = cache.LiveMarkers;
        for (int i = 0; i < markers.Length; i++)
        {
            float dx = worldLocation.X - markers[i].X;
            float dy = worldLocation.Y - markers[i].Y;
            float distSq = dx * dx + dy * dy;
            if (distSq <= bestLiveDistSq)
            {
                bestLiveDistSq = distSq;
                nearestLiveName = markers[i].Name;
            }
        }

        if (!string.IsNullOrWhiteSpace(nearestLiveName))
        {
            return nearestLiveName;
        }

        // 2) Fall back to static active region settlement coordinate table
        string activeRegion = IsOxbowMap(cache.ActiveMapName) ? "Oxbow" : "Valley";
        string? staticSettlement = ResolveNearestSettlementFromCoordinates(worldLocation, activeRegion, maxRadiusMeters);
        if (!string.IsNullOrWhiteSpace(staticSettlement))
        {
            return staticSettlement;
        }

        // 3) Check player village buildings (BP_MasterBuilding_C in 2.7.x, BP_MasterBuild_C in 2.1.x)
        var buildings = cache.PlayerBuildings;
        for (int i = 0; i < buildings.Length; i++)
        {
            float dx = worldLocation.X - buildings[i].X;
            float dy = worldLocation.Y - buildings[i].Y;
            if (dx * dx + dy * dy <= maxRadiusCmSq)
            {
                return cache.PlayerVillageName;
            }
        }

        return null;
    }

    private SettlementCacheSnapshot GetOrRefreshSettlementCache()
    {
        var now = DateTime.UtcNow;
        lock (_settlementCacheLock)
        {
            if (_settlementCache != null && now - _settlementCache.CachedAtUtc < SettlementCacheTtl)
            {
                return _settlementCache;
            }

            var refreshed = BuildSettlementCache(now, _logger);
            _settlementCache = refreshed;
            return refreshed;
        }
    }

    private static SettlementCacheSnapshot BuildSettlementCache(DateTime now, ILogger? logger = null)
    {
        var buildings = new List<CachedBuildingPos>();
        foreach (var building in GameObjectResolver.FindLiveBuildings())
        {
            if (UWorldQuery.TryGetActorLocation(building, out var bPos))
            {
                buildings.Add(new CachedBuildingPos(bPos.X, bPos.Y));
            }
        }

        string playerVillageName = buildings.Count > 0 ? ReadPlayerVillageName() : "Player Village";

        var markers = new List<CachedSettlementMarker>();
        foreach (string markerClass in LiveSettlementClassNames)
        {
            foreach (var marker in GameObjectResolver.FindLiveInstances(markerClass))
            {
                if (UWorldQuery.TryGetActorLocation(marker, out var mPos)
                    && TryReadSettlementName(marker, out string markerName)
                    && !string.IsNullOrWhiteSpace(markerName))
                {
                    markers.Add(new CachedSettlementMarker(markerName, mPos.X, mPos.Y));
                }
            }
        }

        var markerArray = markers.ToArray();
        string activeMap = DetectActiveMapName(markerArray, logger);
        return new SettlementCacheSnapshot
        {
            CachedAtUtc = now,
            PlayerBuildings = buildings.ToArray(),
            PlayerVillageName = playerVillageName,
            LiveMarkers = markerArray,
            ActiveMapName = activeMap
        };
    }

    public string? GetCurrentPlayerSettlement()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return null;
        }

        var player = GameObjectResolver.FindPlayerCharacter();
        if (player == null || !player.IsValid)
        {
            return null;
        }

        if (UWorldQuery.TryGetActorLocation(player, out var pos))
        {
            return ResolveNearestSettlement(new GameVector3(pos.X, pos.Y, pos.Z));
        }

        if (player.TryGetProperty<GameVector3>("Location", out var propLoc))
        {
            return ResolveNearestSettlement(propLoc);
        }

        return null;
    }

    /// <summary>
    /// Deterministically resolves the nearest named settlement on Valley or Oxbow within
    /// <paramref name="maxRadiusMeters"/> (2D horizontal XY distance in UE4 centimeters).
    /// </summary>
    public static string? ResolveNearestSettlementFromCoordinates(
        GameVector3 worldLocation,
        string? activeMapHint,
        float maxRadiusMeters)
    {
        if (maxRadiusMeters <= 0f || float.IsNaN(maxRadiusMeters) || float.IsInfinity(maxRadiusMeters))
        {
            return null;
        }

        var candidates = IsOxbowMap(activeMapHint) ? OxbowSettlements : ValleySettlements;
        float maxRadiusCm = maxRadiusMeters * 100f;
        float bestDistSq = maxRadiusCm * maxRadiusCm;
        string? bestName = null;

        for (int i = 0; i < candidates.Length; i++)
        {
            var entry = candidates[i];
            float dx = worldLocation.X - entry.Coordinates.X;
            float dy = worldLocation.Y - entry.Coordinates.Y;
            float distSq = dx * dx + dy * dy;
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                bestName = entry.Name;
            }
        }

        return bestName;
    }

    /// <summary>
    /// Looks up settlement coordinates by English or Russian name/query, optionally scoped by <paramref name="activeMapHint"/>.
    /// </summary>
    public static bool TryGetSettlementCoordinates(
        string nameOrQuery,
        string? activeMapHint,
        out GameVector3 coords)
    {
        coords = GameVector3.Zero;
        if (string.IsNullOrWhiteSpace(nameOrQuery))
        {
            return false;
        }

        string query = nameOrQuery.Trim();

        if (IsOxbowMap(activeMapHint))
        {
            return TryMatchSettlement(OxbowSettlements, query, out coords);
        }

        if (IsExplicitValleyMap(activeMapHint))
        {
            return TryMatchSettlement(ValleySettlements, query, out coords);
        }

        return TryMatchSettlement(ValleySettlements, query, out coords)
            || TryMatchSettlement(OxbowSettlements, query, out coords);
    }

    private static bool TryMatchSettlement(SettlementEntry[] entries, string query, out GameVector3 coords)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (string.Equals(entries[i].Name, query, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entries[i].RussianAlias, query, StringComparison.OrdinalIgnoreCase))
            {
                coords = entries[i].Coordinates;
                return true;
            }
        }

        for (int i = 0; i < entries.Length; i++)
        {
            if (query.Contains(entries[i].Name, StringComparison.OrdinalIgnoreCase)
                || query.Contains(entries[i].RussianAlias, StringComparison.OrdinalIgnoreCase)
                || (query.Length >= 3 && (entries[i].Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                                         || entries[i].RussianAlias.StartsWith(query, StringComparison.OrdinalIgnoreCase))))
            {
                coords = entries[i].Coordinates;
                return true;
            }
        }

        coords = GameVector3.Zero;
        return false;
    }

    /// <summary>
    /// Classifies a map hint, full UE object path, or property string into <c>"Oxbow"</c>,
    /// <c>"Valley"</c>, or <c>null</c> when undetermined.
    /// </summary>
    public static string? ClassifyMapRegionHint(string? mapHint)
    {
        if (string.IsNullOrWhiteSpace(mapHint))
        {
            return null;
        }

        if (IsOxbowMap(mapHint))
        {
            return "Oxbow";
        }

        if (IsExplicitValleyMap(mapHint))
        {
            return "Valley";
        }

        return null;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="settlementName"/> matches an Oxbow settlement
    /// (<c>Piastovia</c>, <c>Klonica</c>, <c>Ostoya</c>, <c>Skauki</c>, or Russian aliases).
    /// </summary>
    public static bool IsOxbowSettlementName(string? settlementName)
        => MatchesAnySettlementName(OxbowSettlements, settlementName);

    /// <summary>
    /// Returns <c>true</c> if <paramref name="settlementName"/> matches a Valley settlement.
    /// </summary>
    public static bool IsValleySettlementName(string? settlementName)
        => MatchesAnySettlementName(ValleySettlements, settlementName);

    /// <summary>
    /// Deterministically resolves the active map region (<c>"Oxbow"</c> or <c>"Valley"</c>)
    /// from UE object/property hints and live settlement marker names, defaulting safely to <c>"Valley"</c>.
    /// </summary>
    public static string ResolveMapRegionFromHints(
        IEnumerable<string?>? objectOrPropertyHints,
        IEnumerable<string?>? liveMarkerNames = null)
    {
        if (objectOrPropertyHints != null)
        {
            foreach (string? hint in objectOrPropertyHints)
            {
                string? region = ClassifyMapRegionHint(hint);
                if (region != null)
                {
                    return region;
                }
            }
        }

        if (liveMarkerNames != null)
        {
            foreach (string? markerName in liveMarkerNames)
            {
                if (IsOxbowSettlementName(markerName))
                {
                    return "Oxbow";
                }
            }

            foreach (string? markerName in liveMarkerNames)
            {
                if (IsValleySettlementName(markerName))
                {
                    return "Valley";
                }
            }
        }

        return "Valley";
    }

    private static bool MatchesAnySettlementName(SettlementEntry[] entries, string? settlementName)
    {
        if (string.IsNullOrWhiteSpace(settlementName))
        {
            return false;
        }

        string trimmed = settlementName.Trim();
        for (int i = 0; i < entries.Length; i++)
        {
            if (string.Equals(entries[i].Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entries[i].RussianAlias, trimmed, StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains(entries[i].Name, StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains(entries[i].RussianAlias, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOxbowMap(string? mapHint)
        => !string.IsNullOrWhiteSpace(mapHint)
           && (mapHint.Contains("Oxbow", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("MP_Map", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("_Multi", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("Coop", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("Piastovia", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("Klonica", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("Ostoya", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("Skauki", StringComparison.OrdinalIgnoreCase));

    private static bool IsExplicitValleyMap(string? mapHint)
        => !string.IsNullOrWhiteSpace(mapHint)
           && (mapHint.Contains("Valley", StringComparison.OrdinalIgnoreCase)
               || mapHint.Contains("Map_Gameplay", StringComparison.OrdinalIgnoreCase));

    private static string DetectActiveMapName(IReadOnlyList<CachedSettlementMarker>? liveMarkers = null, ILogger? logger = null)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return "Valley";
        }

        UObject?[] objects =
        {
            GameObjectResolver.FindPlayerCharacter(),
            GameObjectResolver.FindTimeManager(),
            GameObjectResolver.FindGameMode(),
            UObject.Find("GS_GameState_C"),
            GameObjectResolver.FindVillageManager(),
            GameObjectResolver.FindPlayerController(),
            GameObjectResolver.FindGameInstance()
        };

        var hints = new List<string?>(objects.Length * 2);
        foreach (var obj in objects)
        {
            if (obj == null || !obj.IsValid)
            {
                continue;
            }

            string fullName = obj.GetFullName();
            if (!string.IsNullOrWhiteSpace(fullName))
            {
                hints.Add(fullName);
            }

            if ((obj.TryGetProperty<byte>("bIsOxbow", out byte isOxbow) && isOxbow != 0)
                || (obj.TryGetProperty<byte>("IsOxbow", out byte isOxbow2) && isOxbow2 != 0)
                || (obj.TryGetProperty<byte>("bIsCoopMap", out byte isCoopMap) && isCoopMap != 0)
                || (obj.TryGetProperty<byte>("bIsCoop", out byte isCoop) && isCoop != 0))
            {
                logger?.Info($"[WorldEnv] Active map detected as 'Oxbow' via bool flag on '{obj.GetName()}'.");
                return "Oxbow";
            }

            foreach (string prop in MapHintPropertyNames)
            {
                if (obj.TryGetStringProperty(prop, out string propValue) && !string.IsNullOrWhiteSpace(propValue))
                {
                    hints.Add(propValue);
                }
            }
        }

        string[]? markerNames = null;
        if (liveMarkers != null && liveMarkers.Count > 0)
        {
            markerNames = new string[liveMarkers.Count];
            for (int i = 0; i < liveMarkers.Count; i++)
            {
                markerNames[i] = liveMarkers[i].Name;
            }
        }

        string resolved = ResolveMapRegionFromHints(hints, markerNames);
        logger?.Info(
            $"[WorldEnv] DetectActiveMapName resolved='{resolved}', markers={liveMarkers?.Count ?? 0}, " +
            $"playerHint='{hints.FirstOrDefault() ?? "<none>"}'.");
        return resolved;
    }

    private static string ReadPlayerVillageName()
    {
        var villageMgr = GameObjectResolver.FindVillageManager();
        if (villageMgr != null && villageMgr.IsValid)
        {
            if (villageMgr.TryGetStringProperty("VillageName", out var vn) && !string.IsNullOrWhiteSpace(vn))
            {
                return vn.Trim();
            }

            if (villageMgr.TryGetStringProperty("TownName", out var tn) && !string.IsNullOrWhiteSpace(tn))
            {
                return tn.Trim();
            }
        }

        return "Player Village";
    }

    private static bool TryReadSettlementName(UObject actor, out string name)
    {
        string[] propNames = { "VillageName", "TownName", "SettlementName", "DisplayName", "Name" };
        foreach (string prop in propNames)
        {
            if (actor.TryGetStringProperty(prop, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                name = value.Trim();
                return true;
            }
        }

        name = string.Empty;
        return false;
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
