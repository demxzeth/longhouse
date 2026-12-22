using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.Runtime;
using Xunit;

namespace Longhouse.Tests;

public class ButterServicesTests
{
    [Fact]
    public void EventBus_RespectsPriorityAndCancellation()
    {
        var bus = new EventBus();
        var log = new List<string>();

        using var subLow = bus.Subscribe<SaveSavingEvent>(e => log.Add("low"), priority: 0);
        using var subHigh = bus.Subscribe<SaveSavingEvent>(e =>
        {
            log.Add("high-cancel");
            e.IsCancelled = true;
        }, priority: 10);

        var lifecycle = new GameLifecycleService(bus);
        bool allowed = lifecycle.NotifySaveSaving("Slot1");

        Assert.False(allowed);
        Assert.Equal(new[] { "high-cancel" }, log);
    }

    [Fact]
    public void EventBus_UnsubscribesOnDispose()
    {
        var bus = new EventBus();
        int count = 0;

        var sub = bus.Subscribe<SeasonChangedEvent>(_ => count++);
        bus.Publish(new SeasonChangedEvent(Season.Spring, Season.Summer, 1));
        sub.Dispose();
        bus.Publish(new SeasonChangedEvent(Season.Summer, Season.Autumn, 1));

        Assert.Equal(1, count);
    }

    [Fact]
    public void HotkeyService_MatchesKeyAndModifiers()
    {
        var hotkeys = new HotkeyService();
        bool triggered = false;

        using var reg = hotkeys.Register("open-menu", 0x74 /* F5 */, KeyModifiers.Control, () => triggered = true);

        Assert.False(hotkeys.ProcessKeyEvent(0x74, KeyModifiers.None));
        Assert.False(triggered);

        Assert.True(hotkeys.ProcessKeyEvent(0x74, KeyModifiers.Control));
        Assert.True(triggered);
    }

    [Fact]
    public void LocalizationService_FallsBackToEnglishAndKey()
    {
        var loc = new JsonLocalizationService();
        loc.RegisterString("en", "greeting", "Hello {0}!");
        loc.RegisterString("de", "greeting", "Hallo {0}!");

        loc.CurrentCulture = "de";
        Assert.Equal("Hallo Racimir!", loc.Get("greeting", "Racimir"));

        loc.CurrentCulture = "fr";
        Assert.Equal("Hello Racimir!", loc.Get("greeting", "Racimir"));
        Assert.Equal("missing.key", loc.Get("missing.key"));
    }

    [Fact]
    public void ModSettingsService_StoresBoolAndFloatSettings()
    {
        var settings = new ModSettingsService();
        settings.RegisterBool("mod.test", "Enabled", "Enable feature", true);
        settings.RegisterFloat("mod.test", "Scale", "Scale multiplier", 1.5f, 0.5f, 3.0f, 0.1f);

        var bools = settings.GetBoolSettings("mod.test");
        var b = Assert.Single(bools);
        Assert.Equal("Enabled", b.Key);
        Assert.True(b.Value);

        var floats = settings.GetFloatSettings("mod.test");
        var f = Assert.Single(floats);
        Assert.Equal("Scale", f.Key);
        Assert.Equal(1.5f, f.Value);
        Assert.Equal(0.5f, f.MinValue);
        Assert.Equal(3.0f, f.MaxValue);
        Assert.Equal(0.1f, f.Step);
    }

    [Fact]
    public void ModSettingsService_StoresStringAndDropdownSettings()
    {
        var settings = new ModSettingsService();
        settings.RegisterString("mod.llm", "ApiKey", "API Key", "sk-secret", isPassword: true);
        settings.RegisterDropdown("mod.llm", "Provider", "LLM Provider", new[] { "Ollama", "OpenAI", "DeepSeek" }, 1);

        var strings = settings.GetStringSettings("mod.llm");
        var s = Assert.Single(strings);
        Assert.Equal("ApiKey", s.Key);
        Assert.Equal("sk-secret", s.Value);
        Assert.True(s.IsPassword);

        var dropdowns = settings.GetDropdownSettings("mod.llm");
        var d = Assert.Single(dropdowns);
        Assert.Equal("Provider", d.Key);
        Assert.Equal(1, d.SelectedIndex);
        Assert.Equal(new[] { "Ollama", "OpenAI", "DeepSeek" }, d.Options);
    }

    [Fact]
    public void ModSettingsService_ResetToDefaults_RestoresDefaultsAndFiresCallbacks()
    {
        var settings = new ModSettingsService();
        bool? boolCb = null;
        float? floatCb = null;
        string? strCb = null;
        int? dropCb = null;

        settings.RegisterBool("mod.reset", "B", "Bool", true, v => boolCb = v);
        settings.RegisterFloat("mod.reset", "F", "Float", 1.5f, 0.5f, 3.0f, 0.1f, v => floatCb = v);
        settings.RegisterString("mod.reset", "S", "Str", "default", v => strCb = v);
        settings.RegisterDropdown("mod.reset", "D", "Drop", new[] { "A", "B" }, 1, (idx, _) => dropCb = idx);

        settings.ResetToDefaults("mod.reset");

        Assert.True(boolCb);
        Assert.Equal(1.5f, floatCb);
        Assert.Equal("default", strCb);
        Assert.Equal(1, dropCb);
    }

    [Fact]
    public async Task GameThreadDispatcher_ExecutesAndReturnsResult()
    {
        var queue = new Queue<Action>();
        var dispatcher = new GameThreadDispatcher(action => queue.Enqueue(action));

        var task = dispatcher.InvokeAsync(() => 42);
        Assert.False(task.IsCompleted);
        Assert.Single(queue);

        queue.Dequeue()();
        Assert.Equal(42, await task);
    }

    [Fact]
    public async Task GameThreadDispatcher_PropagatesExceptionsAndWorksOffline()
    {
        var strict = new GameThreadDispatcher();
        Assert.Throws<InvalidOperationException>(() => strict.Enqueue(() => { }));

        var dispatcher = new GameThreadDispatcher(allowInlineFallback: true);
        bool ran = false;
        await dispatcher.InvokeAsync(() => ran = true);
        Assert.True(ran);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.InvokeAsync((Action)(() => throw new InvalidOperationException("gt-fail"))));
    }

    [Fact]
    public void EventBus_IsolatesSubscriberExceptions()
    {
        Exception? captured = null;
        var bus = new EventBus(ex => captured = ex);
        bool secondRan = false;

        using var s1 = bus.Subscribe<SeasonChangedEvent>(_ => throw new InvalidOperationException("bad sub"), priority: 10);
        using var s2 = bus.Subscribe<SeasonChangedEvent>(_ => secondRan = true, priority: 0);

        bus.Publish(new SeasonChangedEvent(Season.Spring, Season.Summer, 1));
        Assert.True(secondRan);
        Assert.IsType<InvalidOperationException>(captured);
    }

    [Fact]
    public void JsonModPersistenceService_SavesAtomicallyAndLoads()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "longhouse_persist_" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new JsonModPersistenceService(tempDir);
            svc.Save("mod.test", "slot1", new Dictionary<string, int> { ["Gold"] = 500 });
            svc.Save("mod.test", "slot1", new Dictionary<string, int> { ["Gold"] = 999 });

            var loaded = svc.Load<Dictionary<string, int>>("mod.test", "slot1");
            Assert.NotNull(loaded);
            Assert.Equal(999, loaded!["Gold"]);
            Assert.False(File.Exists(Path.Combine(tempDir, "SaveData", "slot1", "mod.test.json.tmp")));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void HotkeyService_RegisterHold_HandlesPressRepeatReleaseAndFocusLost()
    {
        var hotkeys = new HotkeyService();
        int pressed = 0;
        int released = 0;

        using var reg = hotkeys.RegisterHold(
            "ptt",
            0x56 /* V */,
            KeyModifiers.Shift,
            () => pressed++,
            () => released++);

        // Wrong modifiers should not trigger
        Assert.False(hotkeys.ProcessKeyEvent(0x56, KeyModifiers.None, isDown: true));
        Assert.Equal(0, pressed);

        // Press triggers once; auto-repeat while held does not re-trigger
        Assert.True(hotkeys.ProcessKeyEvent(0x56, KeyModifiers.Shift, isDown: true));
        Assert.False(hotkeys.ProcessKeyEvent(0x56, KeyModifiers.Shift, isDown: true));
        Assert.Equal(1, pressed);
        Assert.Equal(0, released);

        // Key-up releases even if Shift was released first
        Assert.True(hotkeys.ProcessKeyEvent(0x56, KeyModifiers.None, isDown: false));
        Assert.Equal(1, released);

        // Press again, then simulate WM_KILLFOCUS via ReleaseAllHeld()
        Assert.True(hotkeys.ProcessKeyEvent(0x56, KeyModifiers.Shift, isDown: true));
        Assert.Equal(2, pressed);
        hotkeys.ReleaseAllHeld();
        Assert.Equal(2, released);

        // Calling ReleaseAllHeld again is a no-op
        hotkeys.ReleaseAllHeld();
        Assert.Equal(2, released);
    }

    private sealed class RecordingTextInputHandler : ITextInputSessionHandler
    {
        public readonly List<string> Changes = new();
        public string? Submitted;
        public string? Cancelled;
        public int ArrowUpCount;
        public int ArrowDownCount;

        public void OnTextChanged(string currentText) => Changes.Add(currentText);
        public void OnSubmitted(string finalText) => Submitted = finalText;
        public void OnCancelled(string currentText) => Cancelled = currentText;
        public void OnArrowUp() => ArrowUpCount++;
        public void OnArrowDown() => ArrowDownCount++;
    }

    [Fact]
    public void TextInputService_CapturesTypingBackspacePasteAndSubmit()
    {
        bool nativeEnabled = false;
        Action<LhTextInputEventKind, uint, string?>? nativeCb = null;

        var svc = new TextInputService((enabled, cb) =>
        {
            nativeEnabled = enabled;
            nativeCb = cb;
            return LhStatus.Ok;
        });

        var handler = new RecordingTextInputHandler();
        using var session = svc.BeginCapture(new TextInputCaptureOptions(InitialText: "Hi", MaxLength: 10), handler);

        Assert.True(svc.IsCapturing);
        Assert.True(nativeEnabled);
        Assert.NotNull(nativeCb);
        Assert.Equal("Hi", svc.CurrentText);

        nativeCb!(LhTextInputEventKind.Char, '!', null);
        Assert.Equal("Hi!", svc.CurrentText);

        nativeCb(LhTextInputEventKind.Backspace, 0, null);
        Assert.Equal("Hi", svc.CurrentText);

        nativeCb(LhTextInputEventKind.PasteUtf8, 0, " there, world");
        Assert.Equal("Hi there, ", svc.CurrentText); // clamped to MaxLength=10

        nativeCb(LhTextInputEventKind.ArrowUp, 0, null);
        nativeCb(LhTextInputEventKind.ArrowDown, 0, null);
        Assert.Equal(1, handler.ArrowUpCount);
        Assert.Equal(1, handler.ArrowDownCount);

        nativeCb(LhTextInputEventKind.Enter, 0, null);
        Assert.False(svc.IsCapturing);
        Assert.False(nativeEnabled);
        Assert.Equal("Hi there, ", handler.Submitted);
        Assert.Null(handler.Cancelled);
    }

    [Fact]
    public void TextInputService_CancelsOnEscapeAndFocusLost()
    {
        bool nativeEnabled = false;
        Action<LhTextInputEventKind, uint, string?>? nativeCb = null;

        var svc = new TextInputService((enabled, cb) =>
        {
            nativeEnabled = enabled;
            nativeCb = cb;
            return LhStatus.Ok;
        });

        var h1 = new RecordingTextInputHandler();
        using (svc.BeginCapture(new TextInputCaptureOptions(InitialText: "abc"), h1))
        {
            nativeCb!(LhTextInputEventKind.Escape, 0, null);
            Assert.False(svc.IsCapturing);
            Assert.False(nativeEnabled);
            Assert.Equal("abc", h1.Cancelled);
        }

        var h2 = new RecordingTextInputHandler();
        using (svc.BeginCapture(new TextInputCaptureOptions(InitialText: "xyz"), h2))
        {
            nativeCb!(LhTextInputEventKind.FocusLost, 0, null);
            Assert.False(svc.IsCapturing);
            Assert.False(nativeEnabled);
            Assert.Equal("xyz", h2.Cancelled);
        }
    }

    [Fact]
    public void GameLifecycle_PublishesHourChangedEvent()
    {
        var bus = new EventBus();
        var lifecycle = new GameLifecycleService(bus);
        HourChangedEvent? captured = null;

        using var sub = bus.Subscribe<HourChangedEvent>(e => captured = e);
        lifecycle.NotifyHourChanged(14, 2, Season.Summer, 3);

        Assert.NotNull(captured);
        Assert.Equal(14, lifecycle.CurrentHour);
        Assert.Equal(14, captured!.NewHour);
        Assert.Equal(2, captured.CurrentDay);
        Assert.Equal(Season.Summer, captured.CurrentSeason);
        Assert.Equal(3, captured.Year);
    }

    [Fact]
    public unsafe void StGameTime_LayoutMatches24ByteUe4StructAndValidatesBoundaries()
    {
        Assert.Equal(24, Marshal.SizeOf<StGameTime>());

        // Verify sequential [Hour, Minute, Second, Day, Season, Year] layout via pinned int[] conversion
        // Verified in Medieval Dynasty 2.7.0.5: e.g. Hour=14, Minute=35, Second=22, Day=4, Season=2 (Autumn), Year=4.
        int[] raw = { 14, 35, 22, 4, (int)Season.Autumn, 4 };
        StGameTime fromPinned;
        fixed (int* ptr = raw)
        {
            fromPinned = *(StGameTime*)ptr;
        }

        Assert.Equal(14, fromPinned.Hour);
        Assert.Equal(35, fromPinned.Minute);
        Assert.Equal(22, fromPinned.Second);
        Assert.Equal(4, fromPinned.Day);
        Assert.Equal((int)Season.Autumn, fromPinned.Season);
        Assert.Equal(4, fromPinned.Year);
        Assert.True(fromPinned.IsValid);

        // Also verify reverse memory layout back into int[]
        int[] roundTrip = new int[6];
        var handle = GCHandle.Alloc(roundTrip, GCHandleType.Pinned);
        try
        {
            Marshal.StructureToPtr(fromPinned, handle.AddrOfPinnedObject(), fDeleteOld: false);
            Assert.Equal(raw, roundTrip);
        }
        finally
        {
            handle.Free();
        }

        // Valid boundaries (Day = 0 is valid in UE 4.27 0-based BP_TimeManager_C.Time; NormalizedDay maps 0 -> 1)
        int[] zeroBasedRaw = { 9, 1, 18, 0, 0, 1 };
        StGameTime zeroBasedTime;
        fixed (int* ptr = zeroBasedRaw)
        {
            zeroBasedTime = *(StGameTime*)ptr;
        }

        Assert.True(zeroBasedTime.IsValid);
        Assert.Equal(0, zeroBasedTime.Day);
        Assert.Equal(1, zeroBasedTime.NormalizedDay);
        Assert.Equal(9, zeroBasedTime.Hour);
        Assert.Equal(1, zeroBasedTime.Minute);
        Assert.Equal(18, zeroBasedTime.Second);
        Assert.Equal(0, zeroBasedTime.Season);
        Assert.Equal(1, zeroBasedTime.Year);

        var dayTwoTime = new StGameTime { Year = 1, Season = 0, Day = 2, Hour = 0, Minute = 0, Second = 0 };
        Assert.True(dayTwoTime.IsValid);
        Assert.Equal(2, dayTwoTime.NormalizedDay);

        Assert.True(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.True(new StGameTime { Year = 10000, Season = 3, Day = 31, Hour = 23, Minute = 59, Second = 59 }.IsValid);

        // Invalid boundaries
        Assert.False(new StGameTime { Year = 0, Season = 0, Day = 1, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 10001, Season = 0, Day = 1, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = -1, Day = 1, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 4, Day = 1, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = -1, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 32, Hour = 0, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = -1, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = 24, Minute = 0, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = 0, Minute = -1, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = 0, Minute = 60, Second = 0 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = 0, Minute = 0, Second = -1 }.IsValid);
        Assert.False(new StGameTime { Year = 1, Season = 0, Day = 1, Hour = 0, Minute = 0, Second = 60 }.IsValid);
    }

    [Fact]
    public void GameLifecycleService_DefaultsAndEnrichedEvents_WorkCorrectly()
    {
        var bus = new EventBus();
        var lifecycle = new GameLifecycleService(bus);

        Assert.Equal(Season.Spring, lifecycle.CurrentSeason);
        Assert.Equal(1, lifecycle.CurrentYear);
        Assert.Equal(1, lifecycle.CurrentDay);
        Assert.Equal(8, lifecycle.CurrentHour);
        Assert.Equal(0, lifecycle.CurrentMinute);

        lifecycle.UpdateTimeSnapshot(year: 4, season: Season.Winter, day: 12, hour: 19, minute: 45);
        Assert.Equal(4, lifecycle.CurrentYear);
        Assert.Equal(Season.Winter, lifecycle.CurrentSeason);
        Assert.Equal(12, lifecycle.CurrentDay);
        Assert.Equal(19, lifecycle.CurrentHour);
        Assert.Equal(45, lifecycle.CurrentMinute);

        // Verify clamping
        lifecycle.UpdateTimeSnapshot(year: 0, season: (Season)99, day: 0, hour: 30, minute: -5);
        Assert.Equal(1, lifecycle.CurrentYear);
        Assert.Equal(Season.Winter, lifecycle.CurrentSeason);
        Assert.Equal(1, lifecycle.CurrentDay);
        Assert.Equal(23, lifecycle.CurrentHour);
        Assert.Equal(0, lifecycle.CurrentMinute);

        SaveLoadedEvent? loaded = null;
        SaveSavingEvent? saving = null;
        NewCampaignStartedEvent? newCampaign = null;
        using var subLoaded = bus.Subscribe<SaveLoadedEvent>(e => loaded = e);
        using var subSaving = bus.Subscribe<SaveSavingEvent>(e => saving = e);
        using var subNew = bus.Subscribe<NewCampaignStartedEvent>(e => newCampaign = e);

        lifecycle.NotifySaveLoaded("AutoSave_2", @"C:\Saves\AutoSave_2.sav", isQuickOrAutoSave: true);
        Assert.NotNull(loaded);
        Assert.Equal("AutoSave_2", loaded!.SaveSlotName);
        Assert.Equal(@"C:\Saves\AutoSave_2.sav", loaded.SaveFilePath);
        Assert.True(loaded.IsQuickOrAutoSave);

        bool allowed = lifecycle.NotifySaveSaving("ManualSlot", @"C:\Saves\ManualSlot.sav", isQuickOrAutoSave: false);
        Assert.True(allowed);
        Assert.NotNull(saving);
        Assert.Equal("ManualSlot", saving!.SaveSlotName);
        Assert.Equal(@"C:\Saves\ManualSlot.sav", saving.SaveFilePath);
        Assert.False(saving.IsQuickOrAutoSave);

        lifecycle.NotifyNewCampaignStarted("Oxbow");
        Assert.NotNull(newCampaign);
        Assert.Equal("Oxbow", newCampaign!.WorldKey);
    }

    [Fact]
    public void SaveSessionService_TracksAndClearsActiveSaveAcrossLoadsAndNewCampaigns()
    {
        var session = new SaveSessionService();

        Assert.Null(session.ActiveSaveSlotName);
        Assert.Null(session.LastTouchedSaveFilePath);
        Assert.False(session.IsNewCampaignSession);

        session.UpdateActiveSave("  Slot_Alpha  ", @"  C:\Saves\Slot_Alpha.sav  ", isNewCampaign: false);
        Assert.Equal("Slot_Alpha", session.ActiveSaveSlotName);
        Assert.Equal(@"C:\Saves\Slot_Alpha.sav", session.LastTouchedSaveFilePath);
        Assert.False(session.IsNewCampaignSession);

        // Transition to new campaign clears slot/path and marks new-campaign state
        session.UpdateActiveSave(null, null, isNewCampaign: true);
        Assert.Null(session.ActiveSaveSlotName);
        Assert.Null(session.LastTouchedSaveFilePath);
        Assert.True(session.IsNewCampaignSession);

        // Subsequent load/save replaces new-campaign flag and trims whitespace-only values to null
        session.UpdateActiveSave("QuickSave_1", "   ", isNewCampaign: false);
        Assert.Equal("QuickSave_1", session.ActiveSaveSlotName);
        Assert.Null(session.LastTouchedSaveFilePath);
        Assert.False(session.IsNewCampaignSession);
    }

    [Fact]
    public void GameLifecycleObserver_SaveDirectoryWatcher_BaselinesEmitsOnceAndDebounces()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "longhouse_sav_watch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string savePath = Path.Combine(tempDir, "QuickSave_1.sav");
            File.WriteAllText(savePath, "initial-save");
            DateTime baselineUtc = DateTime.UtcNow.AddSeconds(-10);
            File.SetLastWriteTimeUtc(savePath, baselineUtc);

            var bus = new EventBus();
            var lifecycle = new GameLifecycleService(bus);
            var hooks = new UFunctionHookRegistry();
            var session = new SaveSessionService();
            var savingEvents = new List<SaveSavingEvent>();
            using var sub = bus.Subscribe<SaveSavingEvent>(e => savingEvents.Add(e));
            using var observer = new GameLifecycleObserver(
                lifecycle,
                hooks,
                saveSession: session,
                saveGamesDirectoryOverride: tempDir);

            // Start() baselines existing *.sav files without firing spurious events
            observer.Start();
            Assert.Empty(savingEvents);
            Assert.Null(session.ActiveSaveSlotName);

            // Advance write timestamp and poll -> fires once with enriched metadata & updates SaveSessionService
            File.WriteAllText(savePath, "updated-save-1");
            File.SetLastWriteTimeUtc(savePath, baselineUtc.AddSeconds(5));
            observer.PollSaveDirectory();

            var evt = Assert.Single(savingEvents);
            Assert.Equal("QuickSave_1", evt.SaveSlotName);
            Assert.True(evt.IsQuickOrAutoSave);
            Assert.Equal(savePath, evt.SaveFilePath);
            Assert.Equal("QuickSave_1", session.ActiveSaveSlotName);
            Assert.Equal(savePath, session.LastTouchedSaveFilePath);

            // Immediate second poll with unchanged timestamp does not fire
            observer.PollSaveDirectory();
            Assert.Single(savingEvents);

            // Immediate touch inside 2s debounce window is suppressed even with newer timestamp
            File.WriteAllText(savePath, "updated-save-2");
            File.SetLastWriteTimeUtc(savePath, baselineUtc.AddSeconds(15));
            observer.PollSaveDirectory();
            Assert.Single(savingEvents);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void WindowsAudioService_ScalePcm16_ScalesClampsAndMutesCleanly()
    {
        byte[] pcm = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 10000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2, 2), -10000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4, 2), short.MaxValue);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(6, 2), short.MinValue);

        byte[] half = WindowsAudioService.ScalePcm16(pcm, 0.5f);
        Assert.Equal(5000, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(half.AsSpan(0, 2)));
        Assert.Equal(-5000, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(half.AsSpan(2, 2)));
        Assert.Equal(16384, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(half.AsSpan(4, 2)));
        Assert.Equal(-16384, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(half.AsSpan(6, 2)));

        byte[] muted = WindowsAudioService.ScalePcm16(pcm, 0f);
        Assert.All(muted, b => Assert.Equal(0, b));

        // Volume > 1 clamps to 1.0 (no overflow/wrap)
        byte[] clampedHigh = WindowsAudioService.ScalePcm16(pcm, 2.5f);
        Assert.Equal(short.MaxValue, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clampedHigh.AsSpan(4, 2)));
        Assert.Equal(short.MinValue, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clampedHigh.AsSpan(6, 2)));

        // Volume < 0 clamps to 0.0 (silence)
        byte[] clampedLow = WindowsAudioService.ScalePcm16(pcm, -1.0f);
        Assert.All(clampedLow, b => Assert.Equal(0, b));
    }

    [Fact]
    public void OverlayNotificationService_IsSafeNoOpWhenOffline()
    {
        NativeHostBridge.Reset();
        var svc = new NativeOverlayNotificationService();
        svc.ShowToast("hello", OverlayToastSeverity.Warning, 5f);
        svc.SetBanner("banner", visible: true);
        svc.ClearBanner();
    }

    [Fact]
    public void WindowsAudioService_ScaleAndPanMonoToStereoPcm16_FollowsEqualPowerCurve()
    {
        byte[] mono = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(mono.AsSpan(0, 2), 10000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(mono.AsSpan(2, 2), -10000);

        // Center (pan = 0): L == R ~= 10000 * sqrt(2)/2 ~= 7071
        byte[] center = WindowsAudioService.ScaleAndPanMonoToStereoPcm16(mono, volume: 1f, pan: 0f);
        Assert.Equal(8, center.Length);
        short cL = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(center.AsSpan(0, 2));
        short cR = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(center.AsSpan(2, 2));
        Assert.InRange(cL, 7065, 7075);
        Assert.Equal(cL, cR);

        // Hard left (pan = -1): L == 10000, R == 0
        byte[] left = WindowsAudioService.ScaleAndPanMonoToStereoPcm16(mono, volume: 1f, pan: -1f);
        Assert.Equal(10000, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(left.AsSpan(0, 2)));
        Assert.Equal(0, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(left.AsSpan(2, 2)));

        // Hard right (pan = +1) at half volume: L == 0, R == 5000
        byte[] right = WindowsAudioService.ScaleAndPanMonoToStereoPcm16(mono, volume: 0.5f, pan: 1f);
        Assert.Equal(0, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(right.AsSpan(0, 2)));
        Assert.Equal(5000, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(right.AsSpan(2, 2)));

        // Muted
        byte[] muted = WindowsAudioService.ScaleAndPanMonoToStereoPcm16(mono, volume: 0f, pan: 0.3f);
        Assert.All(muted, b => Assert.Equal(0, b));

        // Out-of-range pan clamps cleanly
        byte[] clamped = WindowsAudioService.ScaleAndPanMonoToStereoPcm16(mono, volume: 2f, pan: -5f);
        Assert.Equal(10000, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clamped.AsSpan(0, 2)));
        Assert.Equal(0, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clamped.AsSpan(2, 2)));
    }

    [Fact]
    public void ModSettingsService_RegisterButton_WorksOfflineAndInvokesCallback()
    {
        NativeHostBridge.Reset();
        var settings = new ModSettingsService();
        int clicks = 0;

        settings.RegisterButton("mod.btn", "ping", "Ping LLM", () => clicks++, category: "Tools", tooltip: "Checks connectivity");
        var btn = Assert.Single(settings.GetButtonSettings("mod.btn"));
        Assert.Equal("Ping LLM", btn.Label);
        Assert.Equal("Tools", btn.Category);
        Assert.Equal("Checks connectivity", btn.Tooltip);

        Assert.True(settings.InvokeButton("mod.btn", "ping"));
        Assert.Equal(1, clicks);
        Assert.False(settings.InvokeButton("mod.btn", "missing"));
    }

    [Fact]
    public void SharedButterWin32Helpers_AreSafeOfflineAndBuildValidWav()
    {
        using var audio = new WindowsAudioService();
        using var mic = audio.CreateMicrophoneCapture();
        Assert.False(mic.IsRecording);
        Assert.Empty(mic.StopAndGetPcm());
        Assert.Empty(mic.StopAndGetWav());
        Assert.False(audio.PlayWavBytes(Array.Empty<byte>()));
        Assert.False(audio.PlayWavBytes(new byte[16]));

        byte[] wav = WindowsAudioService.BuildWavBytes(new byte[320], sampleRate: 16000, channels: 1);
        Assert.Equal(44 + 320, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));

        var hotkeys = new HotkeyService();
        Assert.False(hotkeys.IsKeyDown(-1));
        Assert.False(hotkeys.IsKeyDown(0));
        Assert.False(hotkeys.IsComboDown(-1, requireAlt: true));

        var textInput = new TextInputService();
        Assert.False(textInput.IsKeyDown(-1));
        Assert.False(textInput.IsKeyDown(0));
        _ = textInput.GetGameWindowHandle();
    }

    [Fact]
    public void GameLifecycleObserver_ResolveActiveSaveSlotCandidate_FiltersPlaceholderSaveName()
    {
        Assert.True(GameLifecycleObserver.IsPlaceholderSaveSlotName(null));
        Assert.True(GameLifecycleObserver.IsPlaceholderSaveSlotName(""));
        Assert.True(GameLifecycleObserver.IsPlaceholderSaveSlotName("None"));
        Assert.True(GameLifecycleObserver.IsPlaceholderSaveSlotName("Save"));
        Assert.True(GameLifecycleObserver.IsPlaceholderSaveSlotName("save"));
        Assert.False(GameLifecycleObserver.IsPlaceholderSaveSlotName("MyVillage_1"));

        // Placeholder gmSlot "Save" without Save.sav falls through to latest *.sav file
        string? resolved = GameLifecycleObserver.ResolveActiveSaveSlotCandidate(
            paramSlot: null,
            gmSlot: "Save",
            latestSaveFilePath: @"C:\Saves\Oxbow_Year3.sav",
            findFileForSlot: _ => null,
            out string? filePath);
        Assert.Equal("Oxbow_Year3", resolved);
        Assert.Equal(@"C:\Saves\Oxbow_Year3.sav", filePath);

        // Real paramSlot wins over placeholder gmSlot and latest file
        resolved = GameLifecycleObserver.ResolveActiveSaveSlotCandidate(
            paramSlot: "ManualSlot_7",
            gmSlot: "Save",
            latestSaveFilePath: @"C:\Saves\Oxbow_Year3.sav",
            findFileForSlot: slot => slot == "ManualSlot_7" ? @"C:\Saves\ManualSlot_7.sav" : null,
            out filePath);
        Assert.Equal("ManualSlot_7", resolved);
        Assert.Equal(@"C:\Saves\ManualSlot_7.sav", filePath);

        // Placeholder "Save" IS accepted if Save.sav actually exists on disk
        resolved = GameLifecycleObserver.ResolveActiveSaveSlotCandidate(
            paramSlot: null,
            gmSlot: "Save",
            latestSaveFilePath: @"C:\Saves\Other.sav",
            findFileForSlot: slot => slot == "Save" ? @"C:\Saves\Save.sav" : null,
            out filePath);
        Assert.Equal("Save", resolved);
        Assert.Equal(@"C:\Saves\Save.sav", filePath);

        // When loading (allowLatestFileFallback: false), must NOT fall back to latest *.sav file on disk
        resolved = GameLifecycleObserver.ResolveActiveSaveSlotCandidate(
            paramSlot: null,
            gmSlot: "Save",
            latestSaveFilePath: @"C:\Saves\Autosave1_Label.sav",
            findFileForSlot: _ => null,
            out filePath,
            allowLatestFileFallback: false);
        Assert.Null(resolved);
        Assert.Null(filePath);
    }

    [Fact]
    public void ModSettingsService_StoresCategoryMetadata_AndOverlayModalIsSafeOffline()
    {
        NativeHostBridge.Reset();
        var settings = new ModSettingsService();
        settings.RegisterBool("mod.cat", "EnableFoo", "Enable Foo", true);
        settings.SetSettingMetadata("mod.cat", "EnableFoo", "General", "Toggles foo behavior");

        var meta = settings.GetSettingMetadata("mod.cat", "EnableFoo");
        Assert.NotNull(meta);
        Assert.Equal("General", meta!.Category);
        Assert.Equal("Toggles foo behavior", meta.Tooltip);

        var overlay = new NativeOverlayNotificationService();
        overlay.ShowOrUpdateToast("k1", "Updated toast", OverlayToastSeverity.Info, 5f);
        overlay.DismissToast("k1");
        overlay.ShowModalWizard("welcome", "Welcome", new[] { "Page 1", "Page 2" }, "Start", "Close", _ => { });
        overlay.CloseModal();
    }
}
