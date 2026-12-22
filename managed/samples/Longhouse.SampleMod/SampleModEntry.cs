using System.Diagnostics;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Longhouse.SampleMod;

public sealed class SampleModConfig
{
    public bool EnableSeasonGreeting { get; set; } = true;
    public float StaminaMultiplier { get; set; } = 1.0f;
}

public sealed class SampleModEntry : ModBase
{
    private IDisposable? _seasonSub;
    private IDisposable? _ufuncHook;
    private SampleModConfig _config = new();

    public override void OnLoad(IModContext context)
    {
        base.OnLoad(context);
        _config = Config.Load<SampleModConfig>();
        Logger.Info($"SampleMod loaded (StaminaMultiplier={_config.StaminaMultiplier}).");
        VerifyUeReflectionSafe();
    }

    public override void OnInitialize()
    {
        if (Context.Services.GetService(typeof(IEventBus)) is IEventBus eventBus)
        {
            _seasonSub = eventBus.Subscribe<SeasonChangedEvent>(OnSeasonChanged);
        }

        if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
        {
            settings.RegisterBool(
                Context.Manifest.Id,
                "EnableSeasonGreeting",
                "Приветствие при смене сезона",
                _config.EnableSeasonGreeting,
                newValue =>
                {
                    _config.EnableSeasonGreeting = newValue;
                    Config.Save(_config);
                    Logger.Info($"EnableSeasonGreeting updated to {newValue}");
                });

            settings.RegisterFloat(
                Context.Manifest.Id,
                "StaminaMultiplier",
                "Множитель выносливости",
                _config.StaminaMultiplier,
                min: 0.5f,
                max: 3.0f,
                step: 0.1f,
                newValue =>
                {
                    _config.StaminaMultiplier = newValue;
                    Config.Save(_config);
                    Logger.Info($"StaminaMultiplier updated to {newValue:F1}");
                });

            const string aboutCategory = "О моде / About";
            settings.RegisterButton(
                Context.Manifest.Id,
                "AboutAuthor",
                "Автор: demxzeth",
                () => OpenUrl("https://github.com/demxzeth"),
                category: aboutCategory,
                tooltip: "https://github.com/demxzeth");

            settings.RegisterButton(
                Context.Manifest.Id,
                "AboutGitHub",
                "GitHub: demxzeth/longhouse",
                () => OpenUrl("https://github.com/demxzeth/longhouse"),
                category: aboutCategory,
                tooltip: "https://github.com/demxzeth/longhouse");

            settings.RegisterButton(
                Context.Manifest.Id,
                "AboutNexus",
                "Nexus Mods (#173)",
                () => OpenUrl("https://www.nexusmods.com/medievaldynasty/mods/173"),
                category: aboutCategory,
                tooltip: "https://www.nexusmods.com/medievaldynasty/mods/173");
        }

        if (Context.Services.GetService(typeof(UFunctionHookRegistry)) is UFunctionHookRegistry hooks)
        {
            _ufuncHook = hooks.Register(
                Context.Manifest.Id,
                "Function /Game/Blueprints/Player/BP_PlayerCharacter.BP_PlayerCharacter_C:ReceiveBeginPlay",
                UFunctionHookPhase.Postfix,
                ctx => Logger.Debug($"Player BeginPlay observed on UObject 0x{ctx.UObject:X}"));
        }
    }

    private void VerifyUeReflectionSafe()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            Logger.Debug("NativeHostBridge not initialized (offline/test mode); skipping live UE reflection check.");
            return;
        }

        try
        {
            nint gobjects = NativeHostBridge.GetGObjects();
            int count = UObject.TotalObjectCount;
            Logger.Info($"UE4.27/UE5 Reflection: GObjects=0x{gobjects:X}, ObjectCount={count}");

            if (count > 0)
            {
                var firstObj = UObject.GetByIndex(0);
                Logger.Info($"GObjects[0]: {(firstObj != null ? firstObj.GetFullName() : "<null>")}");
            }

            var objectClass = UClass.Find("Object");
            Logger.Info($"FindClass(\"Object\"): {(objectClass != null && objectClass.IsValid ? $"0x{objectClass.Address:X}" : "<not found>")}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"UE reflection probe threw: {ex.Message}");
        }
    }

    private void OnSeasonChanged(SeasonChangedEvent evt)
    {
        if (_config.EnableSeasonGreeting)
        {
            Logger.Info($"Season changed: {evt.PreviousSeason} -> {evt.NewSeason} (Year {evt.Year})");
        }
    }

    public override void OnUnload()
    {
        _ufuncHook?.Dispose();
        _seasonSub?.Dispose();
        Logger.Info("SampleMod unloaded.");
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to open URL '{url}': {ex.Message}");
        }
    }
}
