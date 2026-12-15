using System.Text.Json;

namespace Longhouse.Core;

public interface IConfigService
{
    T Load<T>(string fileName = "config.json") where T : new();
    void Save<T>(T config, string fileName = "config.json");
}

public sealed class JsonConfigService : IConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _baseDirectory;

    public JsonConfigService(string baseDirectory)
    {
        _baseDirectory = baseDirectory;
    }

    public T Load<T>(string fileName = "config.json") where T : new()
    {
        string path = Path.Combine(_baseDirectory, fileName);
        if (!File.Exists(path))
        {
            var created = new T();
            Save(created, fileName);
            return created;
        }

        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? new T();
    }

    public void Save<T>(T config, string fileName = "config.json")
    {
        Directory.CreateDirectory(_baseDirectory);
        string path = Path.Combine(_baseDirectory, fileName);
        string json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(path, json);
    }
}
