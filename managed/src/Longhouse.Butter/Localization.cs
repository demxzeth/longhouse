using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Longhouse.Butter;

public interface ILocalizationService
{
    string CurrentCulture { get; set; }
    void LoadFromDirectory(string localizationDirectory);
    void RegisterString(string culture, string key, string value);
    string Get(string key, params object[] args);
}

public sealed class JsonLocalizationService : ILocalizationService
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _tables =
        new(StringComparer.OrdinalIgnoreCase);

    public string CurrentCulture { get; set; } = "en";

    public void LoadFromDirectory(string localizationDirectory)
    {
        if (!Directory.Exists(localizationDirectory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(localizationDirectory, "*.json"))
        {
            string culture = Path.GetFileNameWithoutExtension(file);
            string json = File.ReadAllText(file);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (dict == null)
            {
                continue;
            }

            foreach (var (key, value) in dict)
            {
                RegisterString(culture, key, value);
            }
        }
    }

    public void RegisterString(string culture, string key, string value)
    {
        var table = _tables.GetOrAdd(culture, _ => new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        table[key] = value;
    }

    public string Get(string key, params object[] args)
    {
        string? template = TryLookup(CurrentCulture, key) ?? TryLookup("en", key) ?? key;
        return args.Length > 0 ? string.Format(CultureInfo.InvariantCulture, template, args) : template;
    }

    private string? TryLookup(string culture, string key)
    {
        return _tables.TryGetValue(culture, out var table) && table.TryGetValue(key, out var val)
            ? val
            : null;
    }
}
