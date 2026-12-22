using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace Longhouse.Core;

public enum ModLoadStatus
{
    Loaded = 0,
    MissingDependency = 1,
    CycleDetected = 2,
    Failed = 3,
    IncompatibleVersion = 4
}

public sealed record ModLoadDiagnostic(
    string ModId,
    string ModName,
    string Version,
    ModLoadStatus Status,
    string? ErrorMessage);

public sealed class LoadedMod
{
    public ModManifest Manifest { get; }
    public IMod Instance { get; }
    public IModContext Context { get; }
    public Assembly Assembly { get; }

    internal LoadedMod(ModManifest manifest, IMod instance, IModContext context, Assembly assembly)
    {
        Manifest = manifest;
        Instance = instance;
        Context = context;
        Assembly = assembly;
    }
}

public sealed class SimpleServiceProvider : IServiceProvider
{
    private readonly Dictionary<Type, object> _services = new();

    public void Register<T>(T instance) where T : class
    {
        _services[typeof(T)] = instance;
    }

    public object? GetService(Type serviceType)
        => _services.TryGetValue(serviceType, out var service) ? service : null;
}

public sealed class ModLoader
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly List<LoadedMod> _loadedMods = new();
    private readonly List<ModLoadDiagnostic> _diagnostics = new();
    private readonly ILogger _logger;
    private readonly SimpleServiceProvider _services;

    public IReadOnlyList<LoadedMod> LoadedMods => _loadedMods;
    public IReadOnlyList<ModLoadDiagnostic> Diagnostics => _diagnostics;
    public SimpleServiceProvider Services => _services;

    public ModLoader(ILogger? logger = null, SimpleServiceProvider? services = null)
    {
        _logger = logger ?? new LonghouseLogger("Longhouse.ModLoader");
        _services = services ?? new SimpleServiceProvider();
    }

    public static IReadOnlyList<ModManifest> DiscoverManifests(string modsDirectory)
    {
        if (!Directory.Exists(modsDirectory))
        {
            return Array.Empty<ModManifest>();
        }

        var manifests = new List<ModManifest>();
        foreach (var dir in Directory.EnumerateDirectories(modsDirectory))
        {
            string manifestPath = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            string json = File.ReadAllText(manifestPath);
            var manifest = JsonSerializer.Deserialize<ModManifest>(json, ManifestJsonOptions)
                ?? throw new InvalidDataException($"Failed to deserialize '{manifestPath}'.");
            manifest.ModDirectory = dir;
            manifest.Validate();
            manifests.Add(manifest);
        }

        return manifests;
    }

    public IReadOnlyList<LoadedMod> LoadAll(string modsRootDirectory, string? longhouseDirectory = null)
    {
        UnloadAll();
        _diagnostics.Clear();
        string lhDir = longhouseDirectory ?? modsRootDirectory;
        string modsDir = Path.Combine(modsRootDirectory, "Mods");
        Directory.CreateDirectory(modsDir);

        var discovered = new List<ModManifest>();
        foreach (var dir in Directory.EnumerateDirectories(modsDir))
        {
            string manifestPath = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                string json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<ModManifest>(json, ManifestJsonOptions)
                    ?? throw new InvalidDataException($"Failed to deserialize '{manifestPath}'.");
                manifest.ModDirectory = dir;
                manifest.Validate();
                discovered.Add(manifest);
            }
            catch (Exception ex)
            {
                string fallbackId = Path.GetFileName(dir);
                _logger.Error($"Failed to read manifest '{manifestPath}': {ex.Message}");
                _diagnostics.Add(new ModLoadDiagnostic(fallbackId, fallbackId, "0.0.0", ModLoadStatus.Failed, ex.Message));
            }
        }

        if (discovered.Count == 0)
        {
            _logger.Info($"No mods found in '{modsDir}'.");
            return _loadedMods;
        }

        var ordered = ResolveFaultTolerant(discovered);
        _logger.Info($"Resolved {ordered.Count} mod(s): {string.Join(" -> ", ordered.Select(m => m.Id))}");

        var loadedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in ordered)
        {
            // Skip if a required dependency failed to load earlier in this pass
            var failedDep = manifest.Dependencies.FirstOrDefault(d => !d.Optional && !loadedIds.Contains(d.Id));
            if (failedDep != null)
            {
                string msg = $"Required dependency '{failedDep.Id}' failed to load.";
                _logger.Warn($"Skipping '{manifest.Id}': {msg}");
                _diagnostics.Add(new ModLoadDiagnostic(manifest.Id, manifest.Name, manifest.Version, ModLoadStatus.MissingDependency, msg));
                continue;
            }

            try
            {
                LoadSingle(manifest, lhDir);
                loadedIds.Add(manifest.Id);
                _diagnostics.Add(new ModLoadDiagnostic(manifest.Id, manifest.Name, manifest.Version, ModLoadStatus.Loaded, null));
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to load mod '{manifest.Id}': {ex.Message}");
                _diagnostics.Add(new ModLoadDiagnostic(manifest.Id, manifest.Name, manifest.Version, ModLoadStatus.Failed, ex.Message));
            }
        }

        var failedMods = new List<LoadedMod>();
        for (int i = 0; i < _loadedMods.Count; i++)
        {
            var mod = _loadedMods[i];
            try
            {
                mod.Instance.OnInitialize();
            }
            catch (Exception ex)
            {
                _logger.Error($"Error initializing mod '{mod.Manifest.Id}': {ex.Message}");
                failedMods.Add(mod);
                int idx = _diagnostics.FindIndex(d => string.Equals(d.ModId, mod.Manifest.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    _diagnostics[idx] = _diagnostics[idx] with
                    {
                        Status = ModLoadStatus.Failed,
                        ErrorMessage = $"OnInitialize failed: {ex.Message}"
                    };
                }
            }
        }

        foreach (var failed in failedMods)
        {
            try
            {
                failed.Instance.OnUnload();
            }
            catch (Exception unloadEx)
            {
                _logger.Error($"Error unloading mod '{failed.Manifest.Id}' after OnInitialize failure: {unloadEx.Message}");
            }

            _loadedMods.Remove(failed);
        }

        return _loadedMods;
    }

    private IReadOnlyList<ModManifest> ResolveFaultTolerant(List<ModManifest> discovered)
    {
        var remaining = new Dictionary<string, ModManifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in discovered)
        {
            if (!remaining.TryAdd(m.Id, m))
            {
                _diagnostics.Add(new ModLoadDiagnostic(m.Id, m.Name, m.Version, ModLoadStatus.Failed, $"Duplicate mod ID '{m.Id}'."));
            }
        }

        // Iteratively prune mods with missing required dependencies or incompatible versions
        bool changed;
        do
        {
            changed = false;
            foreach (var mod in remaining.Values.ToList())
            {
                foreach (var dep in mod.Dependencies)
                {
                    if (!remaining.TryGetValue(dep.Id, out var targetDep))
                    {
                        if (dep.Optional)
                        {
                            continue;
                        }

                        string msg = $"Missing required dependency '{dep.Id}'.";
                        _logger.Warn($"Mod '{mod.Id}': {msg}");
                        _diagnostics.Add(new ModLoadDiagnostic(mod.Id, mod.Name, mod.Version, ModLoadStatus.MissingDependency, msg));
                        remaining.Remove(mod.Id);
                        changed = true;
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(dep.VersionRange) &&
                        !ModDependencyResolver.SatisfiesVersionRange(targetDep.Version, dep.VersionRange))
                    {
                        string msg = $"Incompatible dependency '{dep.Id}': requires '{dep.VersionRange}', found '{targetDep.Version}'.";
                        _logger.Warn($"Mod '{mod.Id}': {msg}");
                        _diagnostics.Add(new ModLoadDiagnostic(mod.Id, mod.Name, mod.Version, ModLoadStatus.IncompatibleVersion, msg));
                        remaining.Remove(mod.Id);
                        changed = true;
                        break;
                    }
                }
            }
        } while (changed);

        // Iteratively resolve cycles if any remain
        while (remaining.Count > 0)
        {
            try
            {
                return ModDependencyResolver.ResolveLoadOrder(remaining.Values);
            }
            catch (DependencyResolutionException ex)
            {
                _logger.Error($"Dependency resolution error: {ex.Message}");
                // Remove mods involved in cycles (required or optional) until acyclic
                var cycleCandidate = remaining.Values.FirstOrDefault(m => m.Dependencies.Any(d => !d.Optional && remaining.ContainsKey(d.Id)))
                    ?? remaining.Values.FirstOrDefault(m => m.Dependencies.Any(d => remaining.ContainsKey(d.Id)))
                    ?? remaining.Values.FirstOrDefault();
                if (cycleCandidate == null)
                {
                    break;
                }

                _diagnostics.Add(new ModLoadDiagnostic(
                    cycleCandidate.Id,
                    cycleCandidate.Name,
                    cycleCandidate.Version,
                    ModLoadStatus.CycleDetected,
                    ex.Message));
                remaining.Remove(cycleCandidate.Id);
            }
        }

        return Array.Empty<ModManifest>();
    }

    private void LoadSingle(ModManifest manifest, string longhouseDirectory)
    {
        string assemblyPath = Path.Combine(manifest.ModDirectory, manifest.EntryAssembly);
        if (!File.Exists(assemblyPath))
        {
            throw new FileNotFoundException(
                $"Entry assembly '{manifest.EntryAssembly}' not found for mod '{manifest.Id}'.",
                assemblyPath);
        }

        var alc = new ModAssemblyLoadContext(assemblyPath);
        var assembly = alc.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        var entryType = assembly.GetType(manifest.EntryType, throwOnError: true)!;

        if (Activator.CreateInstance(entryType) is not IMod modInstance)
        {
            throw new InvalidCastException($"Type '{manifest.EntryType}' does not implement IMod.");
        }

        var modLogger = new LonghouseLogger(manifest.Id);
        var configService = new JsonConfigService(manifest.ModDirectory);
        var context = new ModContext(manifest, modLogger, configService, longhouseDirectory, _services);

        modInstance.OnLoad(context);
        _loadedMods.Add(new LoadedMod(manifest, modInstance, context, assembly));
        _logger.Info($"Loaded mod '{manifest.Name}' ({manifest.Id} v{manifest.Version}).");
    }

    public void TickAll(float deltaSeconds)
    {
        for (int i = 0; i < _loadedMods.Count; i++)
        {
            try
            {
                _loadedMods[i].Instance.OnTick(deltaSeconds);
            }
            catch (Exception ex)
            {
                _logger.Error($"Error ticking mod '{_loadedMods[i].Manifest.Id}': {ex.Message}");
            }
        }
    }

    public void UnloadAll()
    {
        for (int i = _loadedMods.Count - 1; i >= 0; i--)
        {
            try
            {
                _loadedMods[i].Instance.OnUnload();
            }
            catch (Exception ex)
            {
                _logger.Error($"Error unloading mod '{_loadedMods[i].Manifest.Id}': {ex.Message}");
            }
        }

        _loadedMods.Clear();
    }

    private sealed class ModAssemblyLoadContext : AssemblyLoadContext
    {
        private static readonly AssemblyLoadContext HostAlc =
            GetLoadContext(typeof(ModLoader).Assembly) ?? Default;

        private static readonly string HostDir =
            Path.GetDirectoryName(typeof(ModLoader).Assembly.Location) ?? AppContext.BaseDirectory;

        private readonly AssemblyDependencyResolver _resolver;

        public ModAssemblyLoadContext(string pluginPath) : base(isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Share Longhouse.* host assemblies from the host's own AssemblyLoadContext (e.g. hostfxr isolated ALC)
            if (assemblyName.Name != null && assemblyName.Name.StartsWith("Longhouse.", StringComparison.Ordinal))
            {
                try
                {
                    return HostAlc.LoadFromAssemblyName(assemblyName);
                }
                catch
                {
                    string candidate = Path.Combine(HostDir, assemblyName.Name + ".dll");
                    if (File.Exists(candidate))
                    {
                        return HostAlc.LoadFromAssemblyPath(candidate);
                    }
                    throw;
                }
            }

            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
