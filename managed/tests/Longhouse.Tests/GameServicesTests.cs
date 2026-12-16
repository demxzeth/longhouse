using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.Runtime;
using Xunit;

namespace Longhouse.Tests;

public sealed class GameServicesTests
{
    [Theory]
    [InlineData(5, "Dawn")]
    [InlineData(6, "Dawn")]
    [InlineData(7, "Morning")]
    [InlineData(10, "Morning")]
    [InlineData(11, "Midday")]
    [InlineData(13, "Midday")]
    [InlineData(14, "Afternoon")]
    [InlineData(17, "Afternoon")]
    [InlineData(18, "Evening")]
    [InlineData(19, "Evening")]
    [InlineData(20, "Dusk")]
    [InlineData(21, "Dusk")]
    [InlineData(22, "Night")]
    [InlineData(0, "Night")]
    [InlineData(4, "Night")]
    [InlineData(29, "Dawn")]
    [InlineData(-1, "Night")]
    public void GameDateTime_TimeOfDayLabel_MapsHoursCorrectly(int hour, string expectedLabel)
    {
        var dt = new GameDateTime(Year: 3, Season: Season.Autumn, Day: 2, Hour: hour, Minute: 30);
        Assert.Equal(expectedLabel, dt.TimeOfDayLabel);
    }

    [Fact]
    public void PersistentNpcId_IsDeterministicAndNormalized()
    {
        string id1 = NpcService.ComputeStablePersistentId("Uniegost", NpcGender.Male, 1002);
        string id2 = NpcService.ComputeStablePersistentId("  uniegost  ", NpcGender.Male, 1002);
        string idDiffGender = NpcService.ComputeStablePersistentId("Uniegost", NpcGender.Female, 1002);
        string idDiffYear = NpcService.ComputeStablePersistentId("Uniegost", NpcGender.Male, 1003);
        string idDiffName = NpcService.ComputeStablePersistentId("Dobroniega", NpcGender.Female, 1002);

        Assert.StartsWith("npc_", id1);
        Assert.Equal(20, id1.Length); // "npc_" + 16 hex chars
        Assert.Equal(id1, id2);
        Assert.NotEqual(id1, idDiffGender);
        Assert.NotEqual(id1, idDiffYear);
        Assert.NotEqual(id1, idDiffName);
    }

    [Fact]
    public void TradeService_TemporaryPriceModifier_StacksAndRevertsOnDispose()
    {
        using var trade = new TradeService();
        nint merchantA = 0x1001;
        nint merchantB = 0x2002;

        Assert.Equal((1.0f, 1.0f), trade.GetEffectivePriceModifier(merchantA));

        var globalScope = trade.SetTemporaryPriceModifier(0.8f, 1.25f);
        Assert.Equal(0.8f, trade.GetEffectivePriceModifier(merchantA).BuyMultiplier, precision: 4);
        Assert.Equal(1.25f, trade.GetEffectivePriceModifier(merchantB).SellMultiplier, precision: 4);

        var merchantAScope = trade.SetTemporaryPriceModifier(0.5f, 2.0f, merchantA);
        var effectiveA = trade.GetEffectivePriceModifier(merchantA);
        var effectiveB = trade.GetEffectivePriceModifier(merchantB);

        Assert.Equal(0.4f, effectiveA.BuyMultiplier, precision: 4);
        Assert.Equal(2.5f, effectiveA.SellMultiplier, precision: 4);
        Assert.Equal(0.8f, effectiveB.BuyMultiplier, precision: 4);
        Assert.Equal(1.25f, effectiveB.SellMultiplier, precision: 4);

        // Dispose merchant-specific scope twice (idempotent)
        merchantAScope.Dispose();
        merchantAScope.Dispose();

        Assert.Equal(0.8f, trade.GetEffectivePriceModifier(merchantA).BuyMultiplier, precision: 4);
        Assert.Equal(1.25f, trade.GetEffectivePriceModifier(merchantA).SellMultiplier, precision: 4);

        // Dispose global scope -> reverts to 1.0 / 1.0
        globalScope.Dispose();
        Assert.Equal((1.0f, 1.0f), trade.GetEffectivePriceModifier(merchantA));

        Assert.Throws<ArgumentOutOfRangeException>(() => trade.SetTemporaryPriceModifier(0f, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => trade.SetTemporaryPriceModifier(1f, -0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => trade.SetTemporaryPriceModifier(float.NaN, 1f));
    }

    [Fact]
    public void DialogueUiService_CustomTopOption_OrdersReplacesAndDisposes()
    {
        using var dialogueUi = new DialogueUiService();

        var low = dialogueUi.RegisterCustomTopOption("mod.low", "Low Priority", _ => { }, priority: 1);
        var high = dialogueUi.RegisterCustomTopOption("mod.high", "High Priority", _ => { }, priority: 10);
        var mid = dialogueUi.RegisterCustomTopOption("mod.mid", "Mid Priority", _ => { }, priority: 5);

        var options = dialogueUi.GetRegisteredCustomOptions();
        Assert.Equal(3, options.Count);
        Assert.Equal("mod.high", options[0].Id);
        Assert.Equal("mod.mid", options[1].Id);
        Assert.Equal("mod.low", options[2].Id);

        // Re-registering same ID replaces label/priority
        using var highUpdated = dialogueUi.RegisterCustomTopOption("mod.high", "Updated High", _ => { }, priority: 2);
        options = dialogueUi.GetRegisteredCustomOptions();
        Assert.Equal(3, options.Count);
        Assert.Equal("mod.mid", options[0].Id);
        Assert.Equal("mod.high", options[1].Id);
        Assert.Equal("Updated High", options[1].Label);

        // Disposing unregisters cleanly
        low.Dispose();
        mid.Dispose();
        high.Dispose(); // already replaced by id; removes "mod.high"
        Assert.Empty(dialogueUi.GetRegisteredCustomOptions());
    }

    [Fact]
    public void ItemCatalogService_AliasLookup_FindsBuiltInAndCustomItems()
    {
        var catalog = new ItemCatalogService();

        Assert.NotEmpty(catalog.GetAllItems());

        var coinByAlias = catalog.FindByNameOrAlias("gold");
        Assert.NotNull(coinByAlias);
        Assert.Equal("Coin", coinByAlias!.RowName);

        var meatNormalized = catalog.FindByNameOrAlias("Roasted-Meat");
        Assert.NotNull(meatNormalized);
        Assert.Equal("RoastedMeat", meatNormalized!.RowName);

        var russianAlias = catalog.FindByNameOrAlias("бревно");
        Assert.NotNull(russianAlias);
        Assert.Equal("Log", russianAlias!.RowName);

        // Register custom item + extra alias
        catalog.RegisterItem(new ItemDefinition(
            RowName: "MeadBottle",
            DisplayName: "Mead Bottle",
            Category: "Drink",
            WeightKg: 0.5f,
            BasePrice: 45,
            MaxStackSize: 20,
            Aliases: new[] { "honey wine" }));
        catalog.RegisterAlias("mead", "MeadBottle");

        Assert.Equal("MeadBottle", catalog.FindByNameOrAlias("MEAD")?.RowName);
        Assert.Equal("MeadBottle", catalog.FindByNameOrAlias("Honey_Wine")?.RowName);
        Assert.Null(catalog.FindByNameOrAlias("nonexistent_item_xyz"));
    }

    [Fact]
    public void AllGameServices_RegisterAndOperateSafely_WhenNativeRuntimeOffline()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        var services = new SimpleServiceProvider();
        var eventBus = new EventBus();
        var lifecycle = new GameLifecycleService(eventBus);
        var hooks = new UFunctionHookRegistry();
        services.Register<IEventBus>(eventBus);
        services.Register<IGameLifecycleService>(lifecycle);
        services.Register(hooks);

        using var container = LonghouseGameServices.RegisterAll(services);

        // Verify all 14 interfaces resolve from DI
        Assert.Same(container.Player, services.GetService(typeof(IPlayerService)));
        Assert.Same(container.ItemCatalog, services.GetService(typeof(IItemCatalogService)));
        Assert.Same(container.Inventory, services.GetService(typeof(IInventoryService)));
        Assert.Same(container.NpcInventory, services.GetService(typeof(INpcInventoryService)));
        Assert.Same(container.Trade, services.GetService(typeof(ITradeService)));
        Assert.Same(container.Npc, services.GetService(typeof(INpcService)));
        Assert.Same(container.NpcNavigation, services.GetService(typeof(INpcNavigationService)));
        Assert.Same(container.NpcCombatSupport, services.GetService(typeof(INpcCombatSupportService)));
        Assert.Same(container.NpcAnimation, services.GetService(typeof(INpcAnimationService)));
        Assert.Same(container.Village, services.GetService(typeof(IVillageService)));
        Assert.Same(container.DialogueUi, services.GetService(typeof(IDialogueUiService)));
        Assert.Same(container.WorldSpeechBubble, services.GetService(typeof(IWorldSpeechBubbleService)));
        Assert.Same(container.WorldEnvironment, services.GetService(typeof(IWorldEnvironmentService)));
        Assert.Same(container.Crime, services.GetService(typeof(ICrimeService)));

        // Player service safe offline
        Assert.Null(container.Player.GetPlayerCharacter());
        Assert.Null(container.Player.GetSnapshot());
        Assert.False(container.Player.AddSkillProgress(PlayerSkillType.Diplomacy, 10f));
        Assert.False(container.Player.AdjustStat(PlayerStatKind.Health, 5f));

        // Inventory & catalog safe offline
        Assert.Equal(0, container.ItemCatalog.RefreshFromDataTable());
        Assert.Equal(0, container.Inventory.GetPlayerCoins());
        Assert.False(container.Inventory.TryAddPlayerCoins(50));
        Assert.False(container.Inventory.TryRemovePlayerCoins(10));
        Assert.Empty(container.Inventory.GetPlayerItems());
        Assert.Equal(0, container.Inventory.GetPlayerItemCount("Log"));
        Assert.False(container.Inventory.TryGiveItemToPlayer("Log", 2));
        Assert.False(container.Inventory.TryTakeItemFromPlayer("Log", 1));
        Assert.Equal(0f, container.Inventory.GetPlayerCurrentWeightKg());
        Assert.Equal(0f, container.Inventory.GetPlayerMaxWeightKg());
        Assert.False(container.Inventory.TryDepositToPlayerVillageStorage("Log", 1));

        // Trade safe offline
        Assert.False(container.Trade.OpenTradeWindow(0x1234));

        // NPC, navigation, combat, animation safe offline
        Assert.Null(container.Npc.GetFromDialogue(0x1234));
        Assert.Null(container.Npc.GetFromActor(0x1234));
        Assert.Null(container.Npc.FindByPersistentId("npc_0000000000000000"));
        Assert.Empty(container.Npc.FindNearbyNpcs(25f));
        Assert.False(container.Npc.SetAffection(0x1234, 80));
        Assert.False(container.Npc.SetMood(0x1234, 50));
        Assert.False(container.Npc.SetNpcSkillProgress(0x1234, PlayerSkillType.Farming, 4f));
        Assert.False(container.Npc.RecruitToPlayerVillage(0x1234));

        Assert.False(container.NpcNavigation.PauseRoutineAi(0x1234));
        Assert.False(container.NpcNavigation.ResumeRoutineAi(0x1234));
        Assert.False(container.NpcNavigation.FollowActor(0x1234, 0x5678));
        Assert.False(container.NpcNavigation.MoveToLocation(0x1234, new GameVector3(100, 200, 0)));
        Assert.False(container.NpcNavigation.StopMovement(0x1234));
        Assert.False(container.NpcNavigation.LookAt(0x1234, GameVector3.Zero));
        Assert.Null(container.NpcNavigation.ResolveLandmarkOrBuilding("Tavern"));

        Assert.Empty(container.NpcCombatSupport.FindHostilesInRadius(GameVector3.Zero, 30f));
        Assert.False(container.NpcCombatSupport.TryCommandNativeAttack(0x1234, 0x5678));
        Assert.False(container.NpcCombatSupport.ApplyCompanionStrike(0x1234, 0x5678, 25f));

        Assert.False(container.NpcAnimation.IsUsingFurnitureOrWorkstation(0x1234));
        Assert.False(container.NpcAnimation.PlayEmote(0x1234, NpcEmoteKind.Wave));
        Assert.False(container.NpcAnimation.PlayAnimMontageByName(0x1234, "AM_NPC_Wave"));
        Assert.False(container.NpcAnimation.StopActiveEmote(0x1234));

        // Village, dialogue UI, speech bubble safe offline
        var villageOverview = container.Village.GetPlayerVillageOverview();
        Assert.NotNull(villageOverview);
        Assert.Empty(villageOverview.Buildings);
        Assert.False(container.Village.AddDynastyReputation(25f));
        Assert.False(container.Village.AssignVillagerToWorkplace(0x1234, 0x5678));
        Assert.False(container.Village.AssignVillagerToHouse(0x1234, 0x5678));
        Assert.False(container.Village.SetBuildingProductionFocus(0x5678, "Log", 50f));

        Assert.False(container.DialogueUi.SetNpcReplyText(0x1234, "Hello"));
        Assert.Empty(container.DialogueUi.GetCurrentVanillaReplies(0x1234));
        Assert.False(container.DialogueUi.TriggerVanillaReply(0x1234, 0));
        Assert.False(container.DialogueUi.ShowHudToast("Title", "Body"));
        Assert.False(container.WorldSpeechBubble.ShowBubbleAboveNpc(0x1234, "Hi there"));

        // Environment & Crime safe offline (and event propagation works)
        var dt = container.WorldEnvironment.GetDateTime();
        Assert.Equal(1, dt.Year);
        Assert.Equal("Morning", dt.TimeOfDayLabel);
        var weather = container.WorldEnvironment.GetWeather();
        Assert.Equal(WeatherKind.Clear, weather.Kind);

        CrimeEvent? receivedCrime = null;
        container.Crime.CrimeCommitted += evt => receivedCrime = evt;
        var sampleCrime = new CrimeEvent("Theft", 0x1234, new GameVector3(10, 20, 30), 100f, 50);
        container.Crime.ReportCrime(sampleCrime);
        Assert.Equal(sampleCrime, receivedCrime);
    }

    [Fact]
    public void InventoryService_CoinScaling_ConvertsBetweenWholeCoinsAndInternalUnits()
    {
        Assert.Equal(10, InventoryService.CoinUnitsPerWholeCoin);
        Assert.Equal(250, InventoryService.ScaleCoinsToInternalUnits(25));
        Assert.Equal(0, InventoryService.ScaleCoinsToInternalUnits(0));
        Assert.Equal(0, InventoryService.ScaleCoinsToInternalUnits(-5));
        Assert.Equal(25, InventoryService.ScaleInternalUnitsToCoins(250));
        Assert.Equal(2, InventoryService.ScaleInternalUnitsToCoins(25));
    }

    [Fact]
    public void InventoryAndNpcInventoryServices_ReturnSafeDefaults_WhenOffline()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        var player = new PlayerService();
        var catalog = new ItemCatalogService();
        var inventory = new InventoryService(player, catalog);
        var npcInventory = new NpcInventoryService(catalog);

        var weight = inventory.GetPlayerWeightSummary();
        Assert.NotNull(weight);
        Assert.Equal(0f, weight.CurrentWeightKg);
        Assert.Equal(0f, weight.MaxWeightKg);
        Assert.Equal(0f, weight.OverloadThresholdKg);
        Assert.Empty(inventory.GetPlayerEquippedItems());
        Assert.False(inventory.TryTransferItemBetweenPlayerAndNpc(0x1234, "Coin", 10, playerToNpc: true));

        Assert.False(npcInventory.HasInventoryComponent(0x1234));
        Assert.Equal(0, npcInventory.GetNpcCoins(0x1234));
        Assert.Empty(npcInventory.GetNpcItems(0x1234));
        Assert.False(npcInventory.TryAddNpcItem(0x1234, "Wood", 1));
        Assert.False(npcInventory.TryRemoveNpcItem(0x1234, "Wood", 1));
    }

    [Fact]
    public void WorldEnvironmentService_SettlementLookup_ResolvesOfflineCutoffsAndCoordinates()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        var bus = new EventBus();
        var lifecycle = new GameLifecycleService(bus);
        var worldEnv = new WorldEnvironmentService(lifecycle);

        // Live settlement resolution returns null offline when outside static settlements or zero radius
        Assert.Null(worldEnv.GetCurrentPlayerSettlement());
        Assert.Null(worldEnv.ResolveNearestSettlement(new GameVector3(500000f, 500000f, 0f)));
        Assert.Null(worldEnv.ResolveNearestSettlement(GameVector3.Zero, maxRadiusMeters: 0f));

        // Valley settlements
        Assert.Equal(
            "Gostovia",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(
                new GameVector3(20500f, 15200f, 0f), "Valley", 350f));
        Assert.Equal(
            "Hornica",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(
                new GameVector3(74000f, -95500f, 0f), "Map_Gameplay", 350f));

        // Oxbow settlements
        Assert.Equal(
            "Piastovia",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(
                new GameVector3(1000f, -1000f, 0f), "Oxbow", 350f));
        Assert.Equal(
            "Klonica",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(
                new GameVector3(-75200f, 64800f, 0f), "Oxbow", 350f));

        // Max-radius cutoff returns null
        Assert.Null(
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(
                new GameVector3(60000f, 15000f, 0f), "Valley", 350f));

        // EN and RU coordinate lookup
        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Gostovia", "Valley", out var gostoviaEn));
        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Гостовия", "Valley", out var gostoviaRu));
        Assert.Equal(gostoviaEn, gostoviaRu);

        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Hornica", null, out var hornicaEn));
        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Горница", null, out var hornicaRu));
        Assert.Equal(hornicaEn, hornicaRu);

        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Piastovia", "Oxbow", out var piastoviaEn));
        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Пястовия", "Oxbow", out var piastoviaRu));
        Assert.Equal(piastoviaEn, piastoviaRu);

        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Klonica", "Oxbow", out var klonicaEn));
        Assert.True(WorldEnvironmentService.TryGetSettlementCoordinates("Клоница", "Oxbow", out var klonicaRu));
        Assert.Equal(klonicaEn, klonicaRu);

        Assert.False(WorldEnvironmentService.TryGetSettlementCoordinates("UnknownVillageXYZ", null, out _));
    }

    [Fact]
    public void NpcService_FiltersRawNames_AndRefreshDialogueStatsReturnsFalseOffline()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        Assert.True(NpcService.IsRawUninitializedNpcName("BP_NPC_C_2147460726"));
        Assert.True(NpcService.IsRawUninitializedNpcName(null));
        Assert.False(NpcService.IsRawUninitializedNpcName("Uniegost"));

        var player = new PlayerService();
        var worldEnv = new WorldEnvironmentService();
        using var npc = new NpcService(player, worldEnv);
        Assert.False(npc.RefreshDialogueStats(0x1234, 0x5678));
    }

    [Fact]
    public void NpcAnimationService_FindBestMontageMatch_RanksExactThenSuffixThenSubstring()
    {
        // Exact match wins over higher-scored suffix match
        Assert.Equal(
            "Wave",
            NpcAnimationService.FindBestMontageMatch(
                new[] { "AM_NPC_Emote_Wave", "Wave" },
                new[] { "Wave" }));

        // Suffix match wins over substring match
        Assert.Equal(
            "AM_Wave",
            NpcAnimationService.FindBestMontageMatch(
                new[] { "AM_NPC_Wave_Loop", "AM_Wave" },
                new[] { "Wave" }));

        // Substring match ranks NPC/Emote montages above Player montages
        Assert.Equal(
            "AM_NPC_Wave_Loop",
            NpcAnimationService.FindBestMontageMatch(
                new[] { "Player_Wave_Loop", "AM_NPC_Wave_Loop" },
                new[] { "Wave" }));

        // No match returns null
        Assert.Null(
            NpcAnimationService.FindBestMontageMatch(
                new[] { "AM_NPC_Wave", "AM_NPC_Nod" },
                new[] { "Backflip" }));
    }

    [Fact]
    public void LonghouseHostRuntime_RegistersSaveSessionAndAllGameServices()
    {
        NativeHostBridge.Reset();
        string tempRoot = Path.Combine(Path.GetTempPath(), "longhouse_runtime_test_" + Guid.NewGuid().ToString("N"));
        string tempGame = Path.Combine(tempRoot, "Game");
        string tempLh = Path.Combine(tempRoot, "Longhouse");
        Directory.CreateDirectory(tempGame);
        Directory.CreateDirectory(tempLh);

        try
        {
            var runtime = new LonghouseHostRuntime(tempGame, tempLh);
            try
            {
                Assert.NotNull(runtime.SaveSession);
                Assert.IsAssignableFrom<ISaveSessionService>(runtime.SaveSession);
                Assert.Null(runtime.SaveSession.ActiveSaveSlotName);
                Assert.False(runtime.SaveSession.IsNewCampaignSession);
                Assert.NotNull(runtime.GameServices.NpcInventory);
                Assert.NotNull(runtime.GameServices.NpcNavigation);
                Assert.Equal("Morning", runtime.GameServices.WorldEnvironment.GetDateTime().TimeOfDayLabel);
            }
            finally
            {
                runtime.Stop();
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
