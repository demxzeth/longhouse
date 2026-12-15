using System.Text.Json.Serialization;

namespace Longhouse.Core;

// TODO - Coop: NetworkSide (ClientOnly/HostOnly/Both) will be added when Co-Op support is implemented.

public sealed class ModManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "0.1.0";

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("dependencies")]
    public List<ModDependency> Dependencies { get; set; } = new();

    [JsonPropertyName("entryAssembly")]
    public string EntryAssembly { get; set; } = string.Empty;

    [JsonPropertyName("entryType")]
    public string EntryType { get; set; } = string.Empty;

    [JsonPropertyName("loadPriority")]
    public int LoadPriority { get; set; } = 0;

    [JsonIgnore]
    public string ModDirectory { get; set; } = string.Empty;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new InvalidDataException("mod.json 'id' is required.");
        if (string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException($"mod.json '{Id}': 'name' is required.");
        if (string.IsNullOrWhiteSpace(Version))
            throw new InvalidDataException($"mod.json '{Id}': 'version' is required.");
        if (string.IsNullOrWhiteSpace(EntryAssembly))
            throw new InvalidDataException($"mod.json '{Id}': 'entryAssembly' is required.");
        if (string.IsNullOrWhiteSpace(EntryType))
            throw new InvalidDataException($"mod.json '{Id}': 'entryType' is required.");
    }
}

public sealed class ModDependency
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("versionRange")]
    public string? VersionRange { get; set; }

    [JsonPropertyName("optional")]
    public bool Optional { get; set; }
}
