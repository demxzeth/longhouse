using System.Text.Json;

namespace Longhouse.Butter;

public interface IModPersistenceService
{
    void Save<T>(string modId, string saveSlot, T data);
    T? Load<T>(string modId, string saveSlot);
    bool Delete(string modId, string saveSlot);
}

public sealed class JsonModPersistenceService : IModPersistenceService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _saveRootDirectory;

    public JsonModPersistenceService(string longhouseDirectory)
    {
        _saveRootDirectory = Path.Combine(longhouseDirectory, "SaveData");
    }

    public void Save<T>(string modId, string saveSlot, T data)
    {
        string path = GetFilePath(modId, saveSlot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(data, JsonOptions);
        string tmpPath = path + ".tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, path, overwrite: true);
    }

    public T? Load<T>(string modId, string saveSlot)
    {
        string path = GetFilePath(modId, saveSlot);
        if (!File.Exists(path))
        {
            return default;
        }

        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    public bool Delete(string modId, string saveSlot)
    {
        string path = GetFilePath(modId, saveSlot);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private string GetFilePath(string modId, string saveSlot)
    {
        string safeSlot = SanitizeName(string.IsNullOrWhiteSpace(saveSlot) ? "default" : saveSlot);
        string safeMod = SanitizeName(modId);
        return Path.Combine(_saveRootDirectory, safeSlot, $"{safeMod}.json");
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
