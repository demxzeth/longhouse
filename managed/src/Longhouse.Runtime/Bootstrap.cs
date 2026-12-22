using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.Interop;
using Longhouse.Patching;

namespace Longhouse.Runtime;

public sealed class LonghouseHostRuntime
{
    public ModLoader ModLoader { get; }
    public IEventBus EventBus { get; }
    public IGameLifecycleService GameLifecycle { get; }
    public ISaveSessionService SaveSession { get; }
    public IModPersistenceService Persistence { get; }
    public ILocalizationService Localization { get; }
    public IHotkeyService Hotkeys { get; }
    public ITextInputService TextInput { get; }
    public IModSettingsService ModSettings { get; }
    public IGameThreadDispatcher GameThreadDispatcher { get; }
    public ICoopTransportService CoopTransport { get; }
    public IAudioService Audio { get; }
    public IOverlayNotificationService OverlayNotifications { get; }
    public UFunctionHookRegistry UFunctionHooks { get; }
    public ManagedPatchRegistry ManagedPatches { get; }
    public GameLifecycleObserver LifecycleObserver { get; }
    public LonghouseGameServiceContainer GameServices { get; }

    public string GameRootDirectory { get; }
    public string LonghouseDirectory { get; }

    public LonghouseHostRuntime(string gameRootDir, string longhouseDir)
    {
        GameRootDirectory = gameRootDir;
        LonghouseDirectory = longhouseDir;

        var services = new SimpleServiceProvider();
        ILogger logger = new LonghouseLogger("Longhouse.Runtime");
        EventBus = new EventBus(ex => logger.Error($"EventBus subscriber error: {ex.Message}"));
        GameLifecycle = new GameLifecycleService(EventBus);
        SaveSession = new SaveSessionService();
        Persistence = new JsonModPersistenceService(longhouseDir);
        Localization = new JsonLocalizationService();
        Hotkeys = new HotkeyService();
        TextInput = new TextInputService();
        ModSettings = new ModSettingsService();
        GameThreadDispatcher = new GameThreadDispatcher();
        UFunctionHooks = new UFunctionHookRegistry();
        ManagedPatches = new ManagedPatchRegistry();
        LifecycleObserver = new GameLifecycleObserver(GameLifecycle, UFunctionHooks, logger, SaveSession);
        CoopTransport = new CoopTransportService(logger);
        Audio = new WindowsAudioService(logger);
        OverlayNotifications = new NativeOverlayNotificationService();

        services.Register(EventBus);
        services.Register(GameLifecycle);
        services.Register(SaveSession);
        services.Register(Persistence);
        services.Register(Localization);
        services.Register(Hotkeys);
        services.Register(TextInput);
        services.Register(ModSettings);
        services.Register(GameThreadDispatcher);
        services.Register(CoopTransport);
        services.Register(Audio);
        services.Register(OverlayNotifications);
        services.Register(UFunctionHooks);
        services.Register(ManagedPatches);

        GameServices = LonghouseGameServices.RegisterAll(services, EventBus, GameLifecycle, UFunctionHooks, logger);

        ModLoader = new ModLoader(logger, services);
    }

    public void Start()
    {
        ModLoader.LoadAll(GameRootDirectory, LonghouseDirectory);

        if (NativeHostBridge.IsInitialized)
        {
            LifecycleObserver.Start();

            NativeHostBridge.RegisterTickCallback(dt =>
            {
                LifecycleObserver.OnTick(dt);
                ModLoader.TickAll(dt);
                GameLifecycle.NotifyTick(dt);
            });

            NativeHostBridge.RegisterKeyCallback((vk, isDown, lhModifiers, isFocusLost) =>
            {
                if (isFocusLost)
                {
                    Hotkeys.ReleaseAllHeld();
                    return;
                }

                var modifiers = KeyModifiers.None;
                if ((lhModifiers & LhKeyModifiers.Control) != 0) modifiers |= KeyModifiers.Control;
                if ((lhModifiers & LhKeyModifiers.Shift) != 0) modifiers |= KeyModifiers.Shift;
                if ((lhModifiers & LhKeyModifiers.Alt) != 0) modifiers |= KeyModifiers.Alt;

                Hotkeys.ProcessKeyEvent(vk, modifiers, isDown);
            });
        }

        GameLifecycle.NotifyGameInitialized("MedievalDynasty-UE4.27");
    }

    public void Stop()
    {
        LifecycleObserver.Dispose();
        GameServices.Dispose();
        CoopTransport.Dispose();
        Audio.Dispose();
        TextInput.EndCapture(cancel: true);
        Hotkeys.ReleaseAllHeld();
        ModLoader.UnloadAll();
    }
}

/// <summary>
/// Native-callable entry points resolved by C++ hostfxr (<c>native/include/longhouse/abi.h</c>).
/// </summary>
public static unsafe class Bootstrap
{
    private static readonly object LifecycleLock = new();
    private static LonghouseHostRuntime? _runtime;
    private static int _exitHandlersRegistered;
    private static int _shutdownCompleted;

    public static LonghouseHostRuntime? Current => _runtime;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static int Initialize(LhHostApi* hostApi, byte* gameRootDir, byte* longhouseDir)
    {
        try
        {
            var status = NativeHostBridge.Initialize(hostApi);
            if (status != LhStatus.Ok)
            {
                return (int)status;
            }

            RegisterExitHandlers();
            Interlocked.Exchange(ref _shutdownCompleted, 0);

            string gameDir = Marshal.PtrToStringUTF8((nint)gameRootDir) ?? AppContext.BaseDirectory;
            string lhDir = Marshal.PtrToStringUTF8((nint)longhouseDir) ?? Path.Combine(gameDir, "Longhouse");

            NativeHostBridge.Log(LhLogLevel.Info, "Longhouse.Runtime", $"Initializing managed runtime in '{lhDir}'...");

            var runtime = new LonghouseHostRuntime(gameDir, lhDir);
            lock (LifecycleLock)
            {
                _runtime = runtime;
            }

            runtime.Start();

            int objectCount = NativeHostBridge.GetObjectCount();
            var loadedMods = runtime.ModLoader.LoadedMods;
            NativeHostBridge.SetOverlayStatus($"UE 4.27 | GObjects: {objectCount} | Mods: {loadedMods.Count}");
            foreach (var mod in loadedMods)
            {
                NativeHostBridge.RegisterOverlayMod(
                    mod.Manifest.Id,
                    mod.Manifest.Name,
                    mod.Manifest.Version,
                    mod.Manifest.Author);
            }

            foreach (var diag in runtime.ModLoader.Diagnostics)
            {
                NativeHostBridge.RegisterModDiagnostic(
                    diag.ModId,
                    diag.ModName,
                    diag.Version,
                    diag.Status.ToString(),
                    diag.ErrorMessage);
            }

            NativeHostBridge.Log(LhLogLevel.Info, "Longhouse.Runtime",
                $"Managed runtime initialized ({loadedMods.Count} mod(s) loaded).");
            return (int)LhStatus.Ok;
        }
        catch (Exception ex)
        {
            if (NativeHostBridge.IsInitialized)
            {
                NativeHostBridge.Log(LhLogLevel.Fatal, "Longhouse.Runtime", $"Bootstrap.Initialize failed: {ex}");
            }

            return (int)LhStatus.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static void Shutdown()
    {
        ShutdownCore();
    }

    private static void RegisterExitHandlers()
    {
        if (Interlocked.Exchange(ref _exitHandlersRegistered, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        ShutdownCore();
    }

    private static void OnDomainUnload(object? sender, EventArgs e)
    {
        ShutdownCore();
    }

    private static void ShutdownCore()
    {
        if (Interlocked.Exchange(ref _shutdownCompleted, 1) != 0)
        {
            return;
        }

        LonghouseHostRuntime? runtime;
        lock (LifecycleLock)
        {
            runtime = _runtime;
            _runtime = null;
        }

        try
        {
            runtime?.Stop();
        }
        catch
        {
            // Best-effort cleanup during shutdown / ProcessExit.
        }
        finally
        {
            NativeHostBridge.Reset();
        }
    }
}
