namespace Longhouse.Core;

public interface IModContext
{
    ModManifest Manifest { get; }
    ILogger Logger { get; }
    IConfigService Config { get; }
    string ModDirectory { get; }
    string LonghouseDirectory { get; }
    IServiceProvider Services { get; }
}

public interface IMod
{
    void OnLoad(IModContext context);
    void OnInitialize();
    void OnTick(float deltaSeconds);
    void OnUnload();
}

public abstract class ModBase : IMod
{
    protected IModContext Context { get; private set; } = null!;
    protected ILogger Logger => Context.Logger;
    protected IConfigService Config => Context.Config;

    public virtual void OnLoad(IModContext context)
    {
        Context = context;
    }

    public virtual void OnInitialize() { }
    public virtual void OnTick(float deltaSeconds) { }
    public virtual void OnUnload() { }
}

public sealed class ModContext : IModContext
{
    public ModManifest Manifest { get; }
    public ILogger Logger { get; }
    public IConfigService Config { get; }
    public string ModDirectory => Manifest.ModDirectory;
    public string LonghouseDirectory { get; }
    public IServiceProvider Services { get; }

    public ModContext(
        ModManifest manifest,
        ILogger logger,
        IConfigService config,
        string longhouseDirectory,
        IServiceProvider services)
    {
        Manifest = manifest;
        Logger = logger;
        Config = config;
        LonghouseDirectory = longhouseDirectory;
        Services = services;
    }
}
