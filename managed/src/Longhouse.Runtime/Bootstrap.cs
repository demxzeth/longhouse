using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;

namespace Longhouse.Runtime;

public sealed class LonghouseHostRuntime
{
    public ModLoader ModLoader { get; }
    public IEventBus EventBus { get; }
    public IGameLifecycleService GameLifecycle { get; }
    public IModPersistenceService Persistence { get; }
    public ILocalizationService Localization { get; }
    public IHotkeyService Hotkeys { get; }
    public IModSettingsService ModSettings { get; }
    public IGameThreadDispatcher GameThreadDispatcher { get; }
    // TODO - Coop: INetworkContext, ILonghouseNetwork, CoopHandshakeService, HostSettingsSyncService will be wired here.
    public UFunctionHookRegistry UFunctionHooks { get; }
    public ManagedPatchRegistry ManagedPatches { get; }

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
        Persistence = new JsonModPersistenceService(longhouseDir);
        Localization = new JsonLocalizationService();
        Hotkeys = new HotkeyService();
        ModSettings = new ModSettingsService();
        GameThreadDispatcher = new GameThreadDispatcher();
        UFunctionHooks = new UFunctionHookRegistry();
        ManagedPatches = new ManagedPatchRegistry();
        // TODO - Coop: register Co-Op services here.

        services.Register(EventBus);
        services.Register(GameLifecycle);
        services.Register(Persistence);
        services.Register(Localization);
        services.Register(Hotkeys);
        services.Register(ModSettings);
        services.Register(GameThreadDispatcher);
        services.Register(UFunctionHooks);
        services.Register(ManagedPatches);

        ModLoader = new ModLoader(logger, services);
    }

    public void Start()
    {
        ModLoader.LoadAll(GameRootDirectory, LonghouseDirectory);
        // TODO - Coop: attach local manifests for handshake.

        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.RegisterTickCallback(dt =>
            {
                ModLoader.TickAll(dt);
                GameLifecycle.NotifyTick(dt);
            });

            NativeHostBridge.RegisterKeyCallback((vk, keyFlags) =>
            {
                bool isDown = (keyFlags & 1) != 0;
                if (!isDown) return;

                var modifiers = KeyModifiers.None;
                if ((keyFlags & 2) != 0) modifiers |= KeyModifiers.Control;
                if ((keyFlags & 4) != 0) modifiers |= KeyModifiers.Shift;
                if ((keyFlags & 8) != 0) modifiers |= KeyModifiers.Alt;

                Hotkeys.ProcessKeyEvent(vk, modifiers);
            });
        }

        GameLifecycle.NotifyGameInitialized("MedievalDynasty-UE4.27");
    }

    public void Stop()
    {
        ModLoader.UnloadAll();
    }
}

/// <summary>
/// Native-callable entry points resolved by C++ hostfxr (<c>native/include/longhouse/abi.h</c>).
/// </summary>
public static unsafe class Bootstrap
{
    private static LonghouseHostRuntime? _runtime;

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

            string gameDir = Marshal.PtrToStringUTF8((nint)gameRootDir) ?? AppContext.BaseDirectory;
            string lhDir = Marshal.PtrToStringUTF8((nint)longhouseDir) ?? Path.Combine(gameDir, "Longhouse");

            NativeHostBridge.Log(LhLogLevel.Info, "Longhouse.Runtime", $"Initializing managed runtime in '{lhDir}'...");

            _runtime = new LonghouseHostRuntime(gameDir, lhDir);
            _runtime.Start();

            int objectCount = NativeHostBridge.GetObjectCount();
            var loadedMods = _runtime.ModLoader.LoadedMods;
            NativeHostBridge.SetOverlayStatus($"UE 4.27 | GObjects: {objectCount} | Mods: {loadedMods.Count}");
            foreach (var mod in loadedMods)
            {
                NativeHostBridge.RegisterOverlayMod(
                    mod.Manifest.Id,
                    mod.Manifest.Name,
                    mod.Manifest.Version,
                    mod.Manifest.Author);
            }

            foreach (var diag in _runtime.ModLoader.Diagnostics)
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
        try
        {
            _runtime?.Stop();
            _runtime = null;
        }
        finally
        {
            NativeHostBridge.Reset();
        }
    }
}
