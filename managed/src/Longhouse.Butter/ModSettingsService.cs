using System.Collections.Concurrent;
using Longhouse.Interop;

namespace Longhouse.Butter;

public sealed record ModBoolSetting(string ModId, string Key, string Label, bool Value);

public sealed record ModFloatSetting(
    string ModId,
    string Key,
    string Label,
    float Value,
    float MinValue,
    float MaxValue,
    float Step);

public sealed record ModStringSetting(
    string ModId,
    string Key,
    string Label,
    string Value,
    bool IsPassword);

public sealed record ModDropdownSetting(
    string ModId,
    string Key,
    string Label,
    IReadOnlyList<string> Options,
    int SelectedIndex);

public sealed record ModButtonSetting(
    string ModId,
    string Key,
    string Label,
    string? Category = null,
    string? Tooltip = null);

public sealed record ModSettingMeta(string? Category, string? Tooltip);

public interface IModSettingsService
{
    void RegisterBool(string modId, string key, string label, bool defaultValue, Action<bool>? onChanged = null);
    void RegisterFloat(
        string modId,
        string key,
        string label,
        float defaultValue,
        float min,
        float max,
        float step,
        Action<float>? onChanged = null);
    void RegisterString(
        string modId,
        string key,
        string label,
        string defaultValue,
        Action<string>? onChanged = null,
        bool isPassword = false);
    void RegisterDropdown(
        string modId,
        string key,
        string label,
        IReadOnlyList<string> options,
        int defaultIndex,
        Action<int, string>? onChanged = null);
    void RegisterButton(
        string modId,
        string key,
        string label,
        Action onClicked,
        string? category = null,
        string? tooltip = null);
    void SetSettingMetadata(string modId, string key, string? category, string? tooltip);
    ModSettingMeta? GetSettingMetadata(string modId, string key);
    bool InvokeButton(string modId, string key);
    IReadOnlyList<ModBoolSetting> GetBoolSettings(string modId);
    IReadOnlyList<ModFloatSetting> GetFloatSettings(string modId);
    IReadOnlyList<ModStringSetting> GetStringSettings(string modId);
    IReadOnlyList<ModDropdownSetting> GetDropdownSettings(string modId);
    IReadOnlyList<ModButtonSetting> GetButtonSettings(string modId);
    void ResetToDefaults(string modId);
}

public sealed class ModSettingsService : IModSettingsService
{
    private sealed record BoolEntry(ModBoolSetting Setting, bool DefaultValue, Action<bool>? OnChanged);
    private sealed record FloatEntry(ModFloatSetting Setting, float DefaultValue, Action<float>? OnChanged);
    private sealed record StringEntry(ModStringSetting Setting, string DefaultValue, Action<string>? OnChanged);
    private sealed record DropdownEntry(ModDropdownSetting Setting, int DefaultIndex, Action<int, string>? OnChanged);
    private sealed record ButtonEntry(ModButtonSetting Setting, Action OnClicked);

    private readonly ConcurrentDictionary<(string ModId, string Key), BoolEntry> _boolSettings = new();
    private readonly ConcurrentDictionary<(string ModId, string Key), FloatEntry> _floatSettings = new();
    private readonly ConcurrentDictionary<(string ModId, string Key), StringEntry> _stringSettings = new();
    private readonly ConcurrentDictionary<(string ModId, string Key), DropdownEntry> _dropdownSettings = new();
    private readonly ConcurrentDictionary<(string ModId, string Key), ButtonEntry> _buttonSettings = new();
    private readonly ConcurrentDictionary<(string ModId, string Key), ModSettingMeta> _metadata = new();

    public void RegisterBool(string modId, string key, string label, bool defaultValue, Action<bool>? onChanged = null)
    {
        if (string.IsNullOrWhiteSpace(modId)) throw new ArgumentException("modId cannot be empty.", nameof(modId));
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key cannot be empty.", nameof(key));

        var setting = new ModBoolSetting(modId, key, label, defaultValue);
        _boolSettings[(modId, key)] = new BoolEntry(setting, defaultValue, onChanged);

        void Wrapper(bool newValue)
        {
            if (_boolSettings.TryGetValue((modId, key), out var existing))
            {
                _boolSettings[(modId, key)] = existing with { Setting = existing.Setting with { Value = newValue } };
            }
            onChanged?.Invoke(newValue);
        }

        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.RegisterModBoolSetting(modId, key, label, defaultValue, Wrapper);
        }
    }

    public void RegisterFloat(
        string modId,
        string key,
        string label,
        float defaultValue,
        float min,
        float max,
        float step,
        Action<float>? onChanged = null)
    {
        if (string.IsNullOrWhiteSpace(modId)) throw new ArgumentException("modId cannot be empty.", nameof(modId));
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key cannot be empty.", nameof(key));

        var setting = new ModFloatSetting(modId, key, label, defaultValue, min, max, step);
        _floatSettings[(modId, key)] = new FloatEntry(setting, defaultValue, onChanged);

        void Wrapper(float newValue)
        {
            if (_floatSettings.TryGetValue((modId, key), out var existing))
            {
                _floatSettings[(modId, key)] = existing with { Setting = existing.Setting with { Value = newValue } };
            }
            onChanged?.Invoke(newValue);
        }

        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.RegisterModFloatSetting(modId, key, label, defaultValue, min, max, step, Wrapper);
        }
    }

    public IReadOnlyList<ModBoolSetting> GetBoolSettings(string modId)
        => _boolSettings.Values
            .Select(e => e.Setting)
            .Where(s => string.Equals(s.ModId, modId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public IReadOnlyList<ModFloatSetting> GetFloatSettings(string modId)
        => _floatSettings.Values
            .Select(e => e.Setting)
            .Where(s => string.Equals(s.ModId, modId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public void RegisterString(
        string modId,
        string key,
        string label,
        string defaultValue,
        Action<string>? onChanged = null,
        bool isPassword = false)
    {
        if (string.IsNullOrWhiteSpace(modId)) throw new ArgumentException("modId cannot be empty.", nameof(modId));
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key cannot be empty.", nameof(key));

        string val = defaultValue ?? string.Empty;
        var setting = new ModStringSetting(modId, key, label, val, isPassword);
        _stringSettings[(modId, key)] = new StringEntry(setting, val, onChanged);

        void Wrapper(string newValue)
        {
            if (_stringSettings.TryGetValue((modId, key), out var existing))
            {
                _stringSettings[(modId, key)] = existing with { Setting = existing.Setting with { Value = newValue } };
            }
            onChanged?.Invoke(newValue);
        }

        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.RegisterModStringSetting(modId, key, label, val, isPassword, Wrapper);
        }
    }

    public void RegisterDropdown(
        string modId,
        string key,
        string label,
        IReadOnlyList<string> options,
        int defaultIndex,
        Action<int, string>? onChanged = null)
    {
        if (string.IsNullOrWhiteSpace(modId)) throw new ArgumentException("modId cannot be empty.", nameof(modId));
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key cannot be empty.", nameof(key));
        ArgumentNullException.ThrowIfNull(options);
        if (options.Count == 0) throw new ArgumentException("options cannot be empty.", nameof(options));

        int clampedIndex = Math.Clamp(defaultIndex, 0, options.Count - 1);
        var snapshotOptions = options.ToList().AsReadOnly();
        var setting = new ModDropdownSetting(modId, key, label, snapshotOptions, clampedIndex);
        _dropdownSettings[(modId, key)] = new DropdownEntry(setting, clampedIndex, onChanged);

        void Wrapper(int newIndex, string newOption)
        {
            if (_dropdownSettings.TryGetValue((modId, key), out var existing))
            {
                _dropdownSettings[(modId, key)] = existing with { Setting = existing.Setting with { SelectedIndex = newIndex } };
            }
            onChanged?.Invoke(newIndex, newOption);
        }

        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.RegisterModDropdownSetting(modId, key, label, snapshotOptions, clampedIndex, Wrapper);
        }
    }

    public IReadOnlyList<ModStringSetting> GetStringSettings(string modId)
        => _stringSettings.Values
            .Select(e => e.Setting)
            .Where(s => string.Equals(s.ModId, modId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public IReadOnlyList<ModDropdownSetting> GetDropdownSettings(string modId)
        => _dropdownSettings.Values
            .Select(e => e.Setting)
            .Where(s => string.Equals(s.ModId, modId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public void RegisterButton(
        string modId,
        string key,
        string label,
        Action onClicked,
        string? category = null,
        string? tooltip = null)
    {
        if (string.IsNullOrWhiteSpace(modId)) throw new ArgumentException("modId cannot be empty.", nameof(modId));
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key cannot be empty.", nameof(key));
        ArgumentNullException.ThrowIfNull(onClicked);

        var setting = new ModButtonSetting(modId, key, label, category, tooltip);
        _buttonSettings[(modId, key)] = new ButtonEntry(setting, onClicked);
        if (!string.IsNullOrWhiteSpace(category) || !string.IsNullOrWhiteSpace(tooltip))
        {
            _metadata[(modId, key)] = new ModSettingMeta(category, tooltip);
        if (!string.IsNullOrWhiteSpace(category) && NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.SetModSettingCategory(modId, key, category);
        }
        }

        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.RegisterModButtonSetting(modId, key, label, category, tooltip, onClicked);
        }
    }

    public void SetSettingMetadata(string modId, string key, string? category, string? tooltip)
    {
        if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        _metadata[(modId, key)] = new ModSettingMeta(category, tooltip);
        if (!string.IsNullOrWhiteSpace(category) && NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.SetModSettingCategory(modId, key, category);
        }
    }

    public ModSettingMeta? GetSettingMetadata(string modId, string key)
        => _metadata.TryGetValue((modId, key), out var meta) ? meta : null;

    public bool InvokeButton(string modId, string key)
    {
        if (_buttonSettings.TryGetValue((modId, key), out var entry))
        {
            entry.OnClicked();
            return true;
        }

        return false;
    }

    public IReadOnlyList<ModButtonSetting> GetButtonSettings(string modId)
        => _buttonSettings.Values
            .Select(e => e.Setting)
            .Where(s => string.Equals(s.ModId, modId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public void ResetToDefaults(string modId)
    {
        foreach (var (k, entry) in _boolSettings.ToArray())
        {
            if (string.Equals(k.ModId, modId, StringComparison.OrdinalIgnoreCase))
            {
                _boolSettings[k] = entry with { Setting = entry.Setting with { Value = entry.DefaultValue } };
                entry.OnChanged?.Invoke(entry.DefaultValue);
            }
        }

        foreach (var (k, entry) in _floatSettings.ToArray())
        {
            if (string.Equals(k.ModId, modId, StringComparison.OrdinalIgnoreCase))
            {
                _floatSettings[k] = entry with { Setting = entry.Setting with { Value = entry.DefaultValue } };
                entry.OnChanged?.Invoke(entry.DefaultValue);
            }
        }

        foreach (var (k, entry) in _stringSettings.ToArray())
        {
            if (string.Equals(k.ModId, modId, StringComparison.OrdinalIgnoreCase))
            {
                _stringSettings[k] = entry with { Setting = entry.Setting with { Value = entry.DefaultValue } };
                entry.OnChanged?.Invoke(entry.DefaultValue);
            }
        }

        foreach (var (k, entry) in _dropdownSettings.ToArray())
        {
            if (string.Equals(k.ModId, modId, StringComparison.OrdinalIgnoreCase))
            {
                _dropdownSettings[k] = entry with { Setting = entry.Setting with { SelectedIndex = entry.DefaultIndex } };
                entry.OnChanged?.Invoke(entry.DefaultIndex, entry.Setting.Options[entry.DefaultIndex]);
            }
        }
    }
}
