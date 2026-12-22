using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Patching;

namespace Longhouse.Game;

/// <summary>
/// Holds the instantiated domain services registered by <see cref="LonghouseGameServices.RegisterAll"/>
/// so the host runtime can cleanly dispose hooks on shutdown.
/// </summary>
public sealed class LonghouseGameServiceContainer : IDisposable
{
    private readonly List<IDisposable> _disposables;
    private bool _disposed;

    public IPlayerService Player { get; }
    public IItemCatalogService ItemCatalog { get; }
    public IInventoryService Inventory { get; }
    public INpcInventoryService NpcInventory { get; }
    public ITradeService Trade { get; }
    public INpcService Npc { get; }
    public INpcNavigationService NpcNavigation { get; }
    public INpcCombatSupportService NpcCombatSupport { get; }
    public INpcAnimationService NpcAnimation { get; }
    public IVillageService Village { get; }
    public IDialogueUiService DialogueUi { get; }
    public IWorldSpeechBubbleService WorldSpeechBubble { get; }
    public IWorldEnvironmentService WorldEnvironment { get; }
    public ICrimeService Crime { get; }
    public IGameChatService GameChat { get; }

    internal LonghouseGameServiceContainer(
        IPlayerService player,
        IItemCatalogService itemCatalog,
        IInventoryService inventory,
        INpcInventoryService npcInventory,
        ITradeService trade,
        INpcService npc,
        INpcNavigationService npcNavigation,
        INpcCombatSupportService npcCombatSupport,
        INpcAnimationService npcAnimation,
        IVillageService village,
        IDialogueUiService dialogueUi,
        IWorldSpeechBubbleService worldSpeechBubble,
        IWorldEnvironmentService worldEnvironment,
        ICrimeService crime,
        IGameChatService gameChat,
        List<IDisposable> disposables)
    {
        Player = player;
        ItemCatalog = itemCatalog;
        Inventory = inventory;
        NpcInventory = npcInventory;
        Trade = trade;
        Npc = npc;
        NpcNavigation = npcNavigation;
        NpcCombatSupport = npcCombatSupport;
        NpcAnimation = npcAnimation;
        Village = village;
        DialogueUi = dialogueUi;
        WorldSpeechBubble = worldSpeechBubble;
        WorldEnvironment = worldEnvironment;
        Crime = crime;
        GameChat = gameChat;
        _disposables = disposables;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var d in _disposables)
        {
            d.Dispose();
        }

        _disposables.Clear();
    }
}

/// <summary>
/// Registration entry point for wiring all 14 <c>Longhouse.Game</c> domain services into
/// <see cref="SimpleServiceProvider"/> inside <c>Longhouse.Runtime</c>'s <c>Bootstrap.cs</c>.
/// </summary>
public static class LonghouseGameServices
{
    /// <summary>
    /// Instantiates and registers all <c>Longhouse.Game</c> domain services into <paramref name="services"/>.
    /// Automatically resolves <see cref="IEventBus"/>, <see cref="IGameLifecycleService"/>, and
    /// <see cref="UFunctionHookRegistry"/> from <paramref name="services"/> when not explicitly supplied.
    /// </summary>
    public static LonghouseGameServiceContainer RegisterAll(
        SimpleServiceProvider services,
        IEventBus? eventBus = null,
        IGameLifecycleService? lifecycle = null,
        UFunctionHookRegistry? hooks = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        eventBus ??= services.GetService(typeof(IEventBus)) as IEventBus;
        lifecycle ??= services.GetService(typeof(IGameLifecycleService)) as IGameLifecycleService;
        hooks ??= services.GetService(typeof(UFunctionHookRegistry)) as UFunctionHookRegistry;

        var player = new PlayerService(eventBus, hooks, logger);
        var itemCatalog = new ItemCatalogService();
        var inventory = new InventoryService(player, itemCatalog);
        var npcInventory = new NpcInventoryService(itemCatalog, eventBus);
        var trade = new TradeService(eventBus, hooks, logger);
        var worldEnv = new WorldEnvironmentService(lifecycle, eventBus);
        var dialogueUi = new DialogueUiService(hooks, logger);
        var npc = new NpcService(player, worldEnv, eventBus, hooks, logger, dialogueUi);
        var npcNav = new NpcNavigationService(worldEnv, npc);
        var npcCombat = new NpcCombatSupportService(eventBus, hooks, logger);
        var npcAnim = new NpcAnimationService();
        var village = new VillageService();
        var speechBubble = new WorldSpeechBubbleService();
        var crime = new CrimeService(eventBus, hooks, logger);
        var gameChat = new GameChatService();

        services.Register<IPlayerService>(player);
        services.Register<IItemCatalogService>(itemCatalog);
        services.Register<IInventoryService>(inventory);
        services.Register<INpcInventoryService>(npcInventory);
        services.Register<ITradeService>(trade);
        services.Register<INpcService>(npc);
        services.Register<INpcNavigationService>(npcNav);
        services.Register<INpcCombatSupportService>(npcCombat);
        services.Register<INpcAnimationService>(npcAnim);
        services.Register<IVillageService>(village);
        services.Register<IDialogueUiService>(dialogueUi);
        services.Register<IWorldSpeechBubbleService>(speechBubble);
        services.Register<IWorldEnvironmentService>(worldEnv);
        services.Register<ICrimeService>(crime);
        services.Register<IGameChatService>(gameChat);

        var disposables = new List<IDisposable>
        {
            player,
            npcInventory,
            trade,
            npc,
            npcCombat,
            dialogueUi,
            worldEnv,
            crime
        };

        if (eventBus != null)
        {
            disposables.Add(eventBus.Subscribe<SaveLoadedEvent>(_ => itemCatalog.InvalidateLiveCache()));
            disposables.Add(eventBus.Subscribe<NewCampaignStartedEvent>(_ => itemCatalog.InvalidateLiveCache()));
        }

        return new LonghouseGameServiceContainer(
            player,
            itemCatalog,
            inventory,
            npcInventory,
            trade,
            npc,
            npcNav,
            npcCombat,
            npcAnim,
            village,
            dialogueUi,
            speechBubble,
            worldEnv,
            crime,
            gameChat,
            disposables);
    }
}
