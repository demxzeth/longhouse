using Longhouse.Butter;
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
}
