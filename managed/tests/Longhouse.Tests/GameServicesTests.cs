using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.Interop;
using Longhouse.Patching;
using Longhouse.Runtime;
using Longhouse.UE5;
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
    public void ItemCatalogService_LiveRows_AdoptCanonicalCasingAndRemapLegacyRows()
    {
        var catalog = new ItemCatalogService();
        catalog.ApplyLiveRows(new[] { "APPLE", "Stick", "Rock", "Coin", "Log", "RoastedMeat" });

        var apple = catalog.FindByNameOrAlias("Apple");
        Assert.NotNull(apple);
        Assert.Equal("APPLE", apple!.RowName);
        Assert.Equal("Apple", apple.DisplayName);
        Assert.Equal("Food", apple.Category); // seeded metadata preserved across casing change
        Assert.Equal("APPLE", catalog.FindByRowName("apple")?.RowName);

        // 2.7.x renamed Stone -> Rock; legacy aliases follow the live row.
        Assert.Null(catalog.FindByRowName("Stone"));
        var stone = catalog.FindByNameOrAlias("Stone");
        Assert.NotNull(stone);
        Assert.Equal("Rock", stone!.RowName);
        Assert.Equal("Rock", catalog.FindByNameOrAlias("stones")?.RowName);
        Assert.Equal("Rock", catalog.FindByRowName("rock")?.RowName);

        // Unknown live rows are added as basic definitions.
        Assert.Equal("Rock", catalog.FindByNameOrAlias("Rock")?.RowName);
        Assert.Equal("DataTable", stone.Category);
        Assert.True(catalog.IsRemappedLegacyRow("Stone"));
        Assert.True(catalog.IsRemappedLegacyRow("stone"));
        Assert.False(catalog.IsRemappedLegacyRow("Rock"));

        // Legacy 2.1.x table keeps `Stone` as a real row and must not remap.
        var legacyCatalog = new ItemCatalogService();
        legacyCatalog.ApplyLiveRows(new[] { "Apple", "Stick", "Stone", "Coin", "Log" });
        Assert.Equal("Stone", legacyCatalog.FindByRowName("Stone")?.RowName);
        Assert.Null(legacyCatalog.FindByRowName("Rock"));
        Assert.False(legacyCatalog.IsRemappedLegacyRow("Stone"));
        Assert.Equal("Stone", legacyCatalog.FindByNameOrAlias("Rock")?.RowName); // seeded alias preserved
        Assert.Equal("Apple", legacyCatalog.FindByRowName("Apple")?.RowName); // no forced casing rewrite
    }

    [Fact]
    public void VillageService_WorkSlotOccupancy_ReadsIsOccupiedAtOffset16()
    {
        var slot = new byte[224];
        Assert.False(VillageService.IsWorkSlotOccupied(slot));

        slot[VillageService.WorkSlotIsOccupiedOffset] = 1;
        Assert.True(VillageService.IsWorkSlotOccupied(slot));

        Assert.False(VillageService.IsWorkSlotOccupied(new byte[16]));
        Assert.False(VillageService.IsWorkSlotOccupied(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void VillageService_ConditionPercent_ScalesFractionAndPassesPercentThrough()
    {
        // Undamaged buildings read 1 / 1.0 in both game versions.
        Assert.Equal(100f, VillageService.NormalizeConditionPercent(1f));
        Assert.Equal(0f, VillageService.NormalizeConditionPercent(0f));
        Assert.Equal(50f, VillageService.NormalizeConditionPercent(0.5f));
        // Percent-scale values are passed through unchanged.
        Assert.Equal(73f, VillageService.NormalizeConditionPercent(73f));
        Assert.Equal(1.5f, VillageService.NormalizeConditionPercent(1.5f));
        // Out-of-range values clamp.
        Assert.Equal(100f, VillageService.NormalizeConditionPercent(250f));
        Assert.Equal(0f, VillageService.NormalizeConditionPercent(-3f));
    }

    [Fact]
    public void VillageService_ExtendedFieldsAndIssuesSummary_ComputeAccurately()
    {
        var issues = VillageService.BuildBuildingStatusIssues(
            assignedWorkers: 0,
            maxWorkers: 2,
            assignedAnimals: 0,
            maxAnimals: 4,
            conditionPercent: 35f);
        Assert.Equal(new[] { "no_worker", "no_animal", "needs_repair" }, issues);

        var healthyIssues = VillageService.BuildBuildingStatusIssues(
            assignedWorkers: 1,
            maxWorkers: 2,
            assignedAnimals: 2,
            maxAnimals: 4,
            conditionPercent: 80f);
        Assert.Empty(healthyIssues);

        // Residential/storage/decor actors must not be flagged as unstaffed workplaces (no_worker)
        var houseIssues = VillageService.BuildBuildingStatusIssues(
            assignedWorkers: 0,
            maxWorkers: 2,
            assignedAnimals: 0,
            maxAnimals: 0,
            conditionPercent: 100f,
            buildingType: "BP_Building_SimpleHouse_C",
            buildingName: "Simple House");
        Assert.Empty(houseIssues);
        Assert.False(VillageService.IsWorkplaceBuilding("BP_Building_Decor_Torch_C", "Torch"));
        Assert.False(VillageService.IsWorkplaceBuilding("BP_Building_ResourceStorage_C", "Resource Storage"));
        Assert.True(VillageService.IsWorkplaceBuilding("BP_Building_Woodshed_C", "Woodshed"));

        var b1 = new VillageBuildingInfo(
            ActorPtr: 0x100,
            Name: "Barn",
            BuildingType: "BP_Building_Barn_C",
            Location: GameVector3.Zero,
            AssignedWorkers: 0,
            MaxWorkers: 2,
            ProductionFocus: "",
            ConditionPercent: 35f,
            AssignedAnimals: 0,
            MaxAnimals: 4,
            StatusIssues: issues);

        var summary = VillageService.BuildMissingSummary(
            foodStock: 10f, foodDemandPerDay: 25f,
            waterStock: 50f, waterDemandPerDay: 20f,
            woodStock: 5f, woodDemandPerDay: 15f,
            buildings: new[] { b1 });

        Assert.Contains("low_food", summary);
        Assert.DoesNotContain("low_water", summary);
        Assert.Contains("low_wood", summary);
        Assert.Contains("no_worker:1", summary);
        Assert.Contains("no_animal:1", summary);
        Assert.Contains("needs_repair:1", summary);

        var snapshot = new VillageOverviewSnapshot(
            VillageName: "MyVillage",
            PopulationCount: 5,
            BuildingCount: 1,
            DynastyReputation: 120f,
            TaxOwedCoins: 50,
            Buildings: new[] { b1 },
            FoodStock: 10f,
            FoodDemandPerDay: 25f,
            WaterStock: 50f,
            WaterDemandPerDay: 20f,
            WoodStock: 5f,
            WoodDemandPerDay: 15f,
            TotalWorkers: 0,
            MaxWorkers: 2,
            MaxBuildings: 20,
            DevelopmentStage: "Hamlet",
            MissingSummary: summary);

        Assert.Equal("Hamlet", snapshot.DevelopmentStage);
        Assert.Equal(20, snapshot.MaxBuildings);
        Assert.Equal(2, snapshot.MaxWorkers);
        Assert.Equal(summary, snapshot.MissingSummary);
        Assert.Equal(0, snapshot.TaxDebtCoins);
    }

    [Fact]
    public void VillageService_UiTextParsers_HandleLocalizedNumbersPairsAndTaxes()
    {
        Assert.True(VillageService.TryParseUiFloat("72162,0", out float f1));
        Assert.Equal(72162f, f1, precision: 2);

        Assert.True(VillageService.TryParseUiFloat("1\u00A0894,7/д", out float f2));
        Assert.Equal(1894.7f, f2, precision: 1);

        Assert.True(VillageService.TryParseUiFloat("24290.5", out float f3));
        Assert.Equal(24290.5f, f3, precision: 1);

        Assert.False(VillageService.TryParseUiFloat("—", out _));
        Assert.False(VillageService.TryParseUiFloat("", out _));

        Assert.True(VillageService.TryParsePair("119 / 119", out int w, out int mw));
        Assert.Equal(119, w);
        Assert.Equal(119, mw);

        Assert.True(VillageService.TryParsePair("157/700", out int b, out int mb));
        Assert.Equal(157, b);
        Assert.Equal(700, mb);

        Assert.False(VillageService.TryParsePair("119", out _, out _));

        Assert.True(VillageService.TryParseTaxPair("10969,7 (0)", out float curTax, out int debtTax));
        Assert.Equal(10969.7f, curTax, precision: 1);
        Assert.Equal(0, debtTax);

        Assert.True(VillageService.TryParseTaxPair("5400,0 (1250)", out float curTax2, out int debtTax2));
        Assert.Equal(5400f, curTax2, precision: 1);
        Assert.Equal(1250, debtTax2);

        Assert.True(VillageService.TryParseTaxPair("3200", out float curTax3, out int debtTax3));
        Assert.Equal(3200f, curTax3, precision: 1);
        Assert.Equal(0, debtTax3);
    }

    [Fact]
    public void VillageService_NormalizeDailyDemandFromManager_ScalesPerTickToDaily()
    {
        // 2.7.0.5 observed values: pop=135, food/water tick=6.31 -> 3786/day, wood tick=3.1578 -> 1894.68/day
        Assert.Equal(3786f, VillageService.NormalizeDailyDemandFromManager(6.31f, 135), precision: 1);
        Assert.Equal(1894.68f, VillageService.NormalizeDailyDemandFromManager(3.1578f, 135), precision: 1);

        // Already-daily demand (>= pop * 2) is passed through untouched
        Assert.Equal(3786f, VillageService.NormalizeDailyDemandFromManager(3786f, 135), precision: 1);

        // Zero, negative, NaN, or pop < 2 guards
        Assert.Equal(0f, VillageService.NormalizeDailyDemandFromManager(0f, 135));
        Assert.Equal(0f, VillageService.NormalizeDailyDemandFromManager(-5f, 135));
        Assert.Equal(0f, VillageService.NormalizeDailyDemandFromManager(float.NaN, 135));
        Assert.Equal(5f, VillageService.NormalizeDailyDemandFromManager(5f, 1));
    }

    [Fact]
    public void WorldEnvironmentService_NormalizeTemperatureCelsius_ConvertsKelvin()
    {
        Assert.Equal(14.65f, WorldEnvironmentService.NormalizeTemperatureCelsius(287.8f), precision: 2);
        Assert.Equal(0f, WorldEnvironmentService.NormalizeTemperatureCelsius(273.15f), precision: 2);
        Assert.Equal(16f, WorldEnvironmentService.NormalizeTemperatureCelsius(16f), precision: 2);
        Assert.Equal(-5f, WorldEnvironmentService.NormalizeTemperatureCelsius(-5f), precision: 2);
        Assert.Equal(16f, WorldEnvironmentService.NormalizeTemperatureCelsius(float.NaN), precision: 2);
    }

    [Fact]
    public void WorldEnvironmentService_ClassifyWeather_MapsAllConditions()
    {
        Assert.Equal(WeatherKind.Clear, WorldEnvironmentService.ClassifyWeather(false, 0f, 0.1f, 0.05f, 0.1f, 18f, Season.Summer));
        Assert.Equal(WeatherKind.Cloudy, WorldEnvironmentService.ClassifyWeather(false, 0f, 0.5f, 0.05f, 0.2f, 16f, Season.Spring));
        Assert.Equal(WeatherKind.Overcast, WorldEnvironmentService.ClassifyWeather(false, 0f, 0.85f, 0.05f, 0.2f, 12f, Season.Autumn));
        Assert.Equal(WeatherKind.Fog, WorldEnvironmentService.ClassifyWeather(false, 0f, 0.9f, 0.5f, 0.1f, 10f, Season.Autumn));
        Assert.Equal(WeatherKind.Rain, WorldEnvironmentService.ClassifyWeather(true, 0.4f, 0.8f, 0.1f, 0.2f, 12f, Season.Spring));
        Assert.Equal(WeatherKind.Storm, WorldEnvironmentService.ClassifyWeather(true, 0.8f, 0.95f, 0.2f, 0.7f, 14f, Season.Summer));
        Assert.Equal(WeatherKind.Snow, WorldEnvironmentService.ClassifyWeather(true, 0.3f, 0.8f, 0.1f, 0.2f, -3f, Season.Winter));
        Assert.Equal(WeatherKind.Snow, WorldEnvironmentService.ClassifyWeather(false, 0.2f, 0.7f, 0.1f, 0.1f, 0.2f, Season.Autumn));
    }

    [Fact]
    public void BuildingNameResolver_MatchesRussianAndEnglishAliases()
    {
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_Kitchen_C", "кухня"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_Smithy_C", "кузница"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_ResourceStorage_C", "склад ресурсов"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_FoodStorage_C", "продовольственный склад"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_Woodshed_C", "хижина дровосека"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_Tavern_C", "корчма"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_MarketStall_C", "прилавок"));
        Assert.True(BuildingNameResolver.MatchesQuery("BP_Building_FarmShed_C", "сарай фермера"));
        Assert.False(BuildingNameResolver.MatchesQuery("BP_Building_Kitchen_C", "кузница"));

        Assert.Equal("Kitchen", BuildingNameResolver.TryResolveCanonicalName("кухня"));
        Assert.Equal("Smithy", BuildingNameResolver.TryResolveCanonicalName("Кузница"));
        Assert.Equal("ResourceStorage", BuildingNameResolver.TryResolveCanonicalName("склад ресурсов"));
    }

    [Fact]
    public void TradeService_ResolvePriceDirectionParam_PrefersIsPlayerOwnerAndIgnoresIsMarketSelling()
    {
        var params2705 = new List<TradeService.MetadataParamEntry>
        {
            new("ItemReference", 0, 56, "StructProperty"),
            new("IsPlayerOwnerOfItem?", 56, 1, "BoolProperty"),
            new("IsMarketSelling?", 57, 1, "BoolProperty"),
            new("Price", 60, 4, "FloatProperty")
        };

        var (offset, trueMeansSell) = TradeService.ResolvePriceDirectionParam(params2705);
        Assert.Equal(56, offset);
        Assert.True(trueMeansSell);

        var onlyMarketSelling = new List<TradeService.MetadataParamEntry>
        {
            new("IsMarketSelling?", 57, 1, "BoolProperty"),
            new("Price", 60, 4, "FloatProperty")
        };
        var (missingOffset, _) = TradeService.ResolvePriceDirectionParam(onlyMarketSelling);
        Assert.Equal(-1, missingOffset);
    }

    [Fact]
    public void GameChatService_OperatesSafelyOffline()
    {
        NativeHostBridge.Reset();
        var chat = new GameChatService();
        Assert.False(chat.IsAvailable);
        Assert.False(chat.SendChatMessage("System", "Hello"));
        Assert.False(chat.SendSystemMessage("Notice", OverlayToastSeverity.Warning));
        Assert.False(chat.SendChatMessage("System", ""));
    }

    [Fact]
    public void NpcAnimationService_PlayNpcEmoteAndDumpCapabilities_WorkSafelyOffline()
    {
        NativeHostBridge.Reset();
        var anim = new NpcAnimationService();

        Assert.False(anim.PlayNpcEmote(0x1234, NpcEmoteKind.Wave, out string reason));
        Assert.Equal("native_runtime_not_initialized", reason);

        var caps = anim.DumpEmoteCapabilities();
        Assert.NotEmpty(caps);
        Assert.Contains("offline", caps[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlayerService_IsRawUeActorName_FiltersTechnicalNames()
    {
        Assert.True(PlayerService.IsRawUeActorName(null));
        Assert.True(PlayerService.IsRawUeActorName(""));
        Assert.True(PlayerService.IsRawUeActorName("   "));
        Assert.True(PlayerService.IsRawUeActorName("BP_PlayerCharacter_C_2147463912"));
        Assert.True(PlayerService.IsRawUeActorName("BP_NPC_C_2147460726"));
        Assert.True(PlayerService.IsRawUeActorName("Default__BP_PlayerCharacter_C"));
        Assert.True(PlayerService.IsRawUeActorName("SK_Male_Body"));
        Assert.True(PlayerService.IsRawUeActorName("SomeClass_C_12345"));

        Assert.False(PlayerService.IsRawUeActorName("Racimir"));
        Assert.False(PlayerService.IsRawUeActorName("Староста"));
        Assert.False(PlayerService.IsRawUeActorName("Oleg"));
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
    public void NpcService_DecodeRawAge_FamilySnapshot_AndGetActorLocation_WorkAsExpected()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        // IEEE-754 float bit patterns from live UE4 BP_CharacterStatsComponent_C.Age
        int bits58_25 = BitConverter.SingleToInt32Bits(58.25f);
        Assert.Equal(0x42690000, bits58_25);
        Assert.Equal(1114177536, bits58_25);
        Assert.Equal(58, NpcService.DecodeRawAge(58.25f, bits58_25));

        int bits35_0 = BitConverter.SingleToInt32Bits(35.0f);
        Assert.Equal(0x420C0000, bits35_0);
        Assert.Equal(1108082688, bits35_0);
        Assert.Equal(35, NpcService.DecodeRawAge(35.0f, bits35_0));

        // Fallback to int when floatCandidate is NaN or out of range; default 25 when both invalid
        Assert.Equal(42, NpcService.DecodeRawAge(float.NaN, 42));
        Assert.Equal(25, NpcService.DecodeRawAge(-1f, 1114177536));

        var skills = new Dictionary<PlayerSkillType, float>();
        var defaultSnapshot = new NpcSnapshot(
            ActorPtr: 0x1234,
            PersistentNpcId: "npc_0123456789abcdef",
            DisplayName: "Uniegost",
            Gender: NpcGender.Male,
            BirthYear: 980,
            Age: 45,
            Affection: 50,
            Mood: 10,
            Role: "Castellan",
            VillageName: "Gostovia",
            IsPlayerVillager: false,
            Location: GameVector3.Zero,
            Skills: skills);

        Assert.Null(defaultSnapshot.PartnerName);
        Assert.Null(defaultSnapshot.ChildrenNames);

        var familySnapshot = new NpcSnapshot(
            ActorPtr: 0x1234,
            PersistentNpcId: "npc_0123456789abcdef",
            DisplayName: "Uniegost",
            Gender: NpcGender.Male,
            BirthYear: 980,
            Age: 45,
            Affection: 50,
            Mood: 10,
            Role: "Castellan",
            VillageName: "Gostovia",
            IsPlayerVillager: false,
            Location: GameVector3.Zero,
            Skills: skills,
            PartnerName: "Dobroniega",
            ChildrenNames: new[] { "Marek" });

        Assert.Equal("Dobroniega", familySnapshot.PartnerName);
        Assert.Equal(new[] { "Marek" }, familySnapshot.ChildrenNames);

        var player = new PlayerService();
        using var worldEnv = new WorldEnvironmentService();
        using var npcService = new NpcService(player, worldEnv);
        INpcService npcInterface = npcService;
        Assert.Null(npcInterface.GetActorLocation(0x1234));
    }

    [Fact]
    public void WorldEnvironmentService_CacheInvalidationAndDispose_UnsubscribeCleanly()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        var bus = new EventBus();
        var lifecycle = new GameLifecycleService(bus);

        using (var env = new WorldEnvironmentService(lifecycle, bus))
        {
            env.InvalidateSettlementCache();
            bus.Publish(new SaveLoadedEvent("AutoSave_1"));
            bus.Publish(new NewCampaignStartedEvent("Valley"));
            Assert.Null(env.GetCurrentPlayerSettlement());
        }

        // Publishing after Dispose must not invoke disposed handler or throw
        bus.Publish(new SaveLoadedEvent("AutoSave_2"));
        bus.Publish(new NewCampaignStartedEvent("Oxbow"));
    }

    [Fact]
    public unsafe void InventoryService_ParseItemInventoryStructBytes_AndUFunctionCallRawBytes_WorkCorrectly()
    {
        byte[] structBytes = new byte[56];
        const int itemIdOffset = 0;
        const int countOffset = 16;
        const int conditionOffset = 20;
        const int equippedOffset = 24;

        ulong fnameKey = 0x1122;
        int count = 3;
        float condition = 87.5f;
        MemoryMarshal.Write(structBytes.AsSpan(itemIdOffset, 8), in fnameKey);
        MemoryMarshal.Write(structBytes.AsSpan(countOffset, 4), in count);
        MemoryMarshal.Write(structBytes.AsSpan(conditionOffset, 4), in condition);
        structBytes[equippedOffset] = 1;

        InventoryStack? parsed = InventoryService.ParseItemInventoryStructBytes(
            structBytes,
            itemIdOffset: itemIdOffset,
            itemIdSize: 8,
            countOffset: countOffset,
            conditionOffset: conditionOffset,
            equippedOffset: equippedOffset,
            forceEquipped: false,
            fnameResolver: raw => raw == 0x1122 ? "StrawHat" : "None");

        Assert.NotNull(parsed);
        Assert.Equal("StrawHat", parsed!.RowName);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(87.5f, parsed.Condition);
        Assert.True(parsed.IsEquipped);

        ulong noneKey = 0x9999;
        MemoryMarshal.Write(structBytes.AsSpan(itemIdOffset, 8), in noneKey);
        InventoryStack? noneParsed = InventoryService.ParseItemInventoryStructBytes(
            structBytes,
            itemIdOffset: itemIdOffset,
            itemIdSize: 8,
            countOffset: countOffset,
            conditionOffset: conditionOffset,
            equippedOffset: equippedOffset,
            forceEquipped: false,
            fnameResolver: raw => raw == 0x1122 ? "StrawHat" : "None");
        Assert.Null(noneParsed);

        // Verify UFunctionCall testable constructor + TryGetRawBytes + TryReadRawBytesAt
        const int valueOffset = 8;
        const int parmsSize = valueOffset + 56;
        using var call = new UFunctionCall(
            target: 0x1000,
            function: 0x2000,
            parmsSize: parmsSize,
            returnOffset: -1,
            propResolver: (string propName, out int offset, out int elementSize) =>
            {
                if (propName == "Value")
                {
                    offset = valueOffset;
                    elementSize = 56;
                    return true;
                }

                offset = 0;
                elementSize = 0;
                return false;
            },
            invoker: (_, _, parmsBuffer) =>
            {
                var destSpan = new Span<byte>((void*)(parmsBuffer + valueOffset), 56);
                for (int i = 0; i < destSpan.Length; i++)
                {
                    destSpan[i] = (byte)(i + 1);
                }
            });

        Assert.True(call.TryInvoke());

        byte[] readBack = new byte[56];
        Assert.True(call.TryGetRawBytes("Value", readBack, out int bytesCopied));
        Assert.Equal(56, bytesCopied);
        for (int i = 0; i < readBack.Length; i++)
        {
            Assert.Equal((byte)(i + 1), readBack[i]);
        }

        byte[] sliceAt = new byte[12];
        Assert.True(call.TryReadRawBytesAt(valueOffset + 4, sliceAt));
        for (int i = 0; i < sliceAt.Length; i++)
        {
            Assert.Equal((byte)(i + 5), sliceAt[i]);
        }

        Assert.False(call.TryGetRawBytes("MissingParam", readBack, out int missingCopied));
        Assert.Equal(0, missingCopied);
        Assert.False(call.TryReadRawBytesAt(-1, sliceAt));
        Assert.False(call.TryReadRawBytesAt(parmsSize - 4, sliceAt));
    }

    [Fact]
    public void TradeService_PriceMultipliers_ApplyDiscountMarkupClampAndZeroGuards()
    {
        Assert.Equal(80f, TradeService.ApplyPriceMultiplier(100f, 0.8f), precision: 4);
        Assert.Equal(125f, TradeService.ApplyPriceMultiplier(100f, 1.25f), precision: 4);
        Assert.Equal(0.1f, TradeService.ApplyPriceMultiplier(0.05f, 0.1f), precision: 4);
        Assert.Equal(0f, TradeService.ApplyPriceMultiplier(0f, 1.5f));
        Assert.Equal(0f, TradeService.ApplyPriceMultiplier(-10f, 1.5f));

        Assert.Equal(80, TradeService.ApplyPriceMultiplierInt(100, 0.8f));
        Assert.Equal(125, TradeService.ApplyPriceMultiplierInt(100, 1.25f));
        Assert.Equal(1, TradeService.ApplyPriceMultiplierInt(1, 0.1f));
        Assert.Equal(0, TradeService.ApplyPriceMultiplierInt(0, 1.5f));
        Assert.Equal(0, TradeService.ApplyPriceMultiplierInt(-5, 1.5f));
    }

    [Fact]
    public void NpcAnimationService_ExcludesAnimalAndPlayerMontages()
    {
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("AM_Horse_Idle", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("AM_Wolf_Attack", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("AM_Player_FPP_Wave", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("AM_Fists_Idle_FP", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("AM_NPC_Stagger_Front", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("AM_Axe_Attack_01", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("Boar_Run", null));
        Assert.True(NpcAnimationService.IsExcludedNpcMontage("Bear_Roar", "/Game/Animations/Animals/Bear_Roar"));

        Assert.False(NpcAnimationService.IsExcludedNpcMontage("AM_NPC_Wave", null));
        Assert.False(NpcAnimationService.IsExcludedNpcMontage("NPC_Greeting_Montage", null));

        var symbols = NpcAnimationService.ExtractMatchingMetadataSymbols(
            """{"functions":[{"name":"PlayEmote"},{"name":"MoveTo"}],"properties":[{"name":"CurrentMontage"},{"name":"Health"}]}""",
            "Emote",
            "Montage");
        Assert.Equal(new[] { "UFunction: PlayEmote", "FProperty: CurrentMontage" }, symbols);

        Assert.Equal(
            "NPC_Greet_01",
            NpcAnimationService.FindBestMontageMatch(
                new[] { "AM_Player_FPP_Wave", "AM_Horse_Wave", "NPC_Greet_01" },
                new[] { "Wave", "Greet" }));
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

    [Fact]
    public void DialogueUiAndSpeechBubble_OperateSafely_WhenNativeRuntimeOffline()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        using var dialogueUi = new DialogueUiService();
        var bubbleService = new WorldSpeechBubbleService();
        nint fakeDialogueWidget = 0x1000;
        nint fakeNpcActor = 0x2000;

        Assert.False(dialogueUi.InjectTopDialogueButton(fakeDialogueWidget, "mod.talk", "Talk", _ => { }));
        Assert.False(dialogueUi.ShowCustomDialogueOptions(
            fakeDialogueWidget,
            new[]
            {
                new CustomDialogueMenuItem("mod.header", "Select an option", _ => { }, IsInteractive: false),
                new CustomDialogueMenuItem("mod.action", "Greet", _ => { })
            }));
        Assert.False(dialogueUi.RestoreVanillaDialogueOptions(fakeDialogueWidget));
        Assert.Empty(dialogueUi.GetVanillaReplyTexts(fakeDialogueWidget));
        Assert.False(dialogueUi.SuppressVanillaConfirm(fakeDialogueWidget, true));
        Assert.False(dialogueUi.SuppressVanillaConfirm(fakeDialogueWidget, false));
        Assert.False(dialogueUi.IsMerchantDialogue(fakeDialogueWidget));
        Assert.False(bubbleService.ShowBubbleAboveNpc(fakeNpcActor, "Hello there!", 3.0f));
    }

    [Fact]
    public void DialogueUiService_ContainsMerchantKeyword_DetectsRuAndEnKeywords()
    {
        Assert.True(DialogueUiService.ContainsMerchantKeyword(new[] { "Показать товары" }));
        Assert.True(DialogueUiService.ContainsMerchantKeyword(new[] { "Торговать" }));
        Assert.True(DialogueUiService.ContainsMerchantKeyword(new[] { "Show me your wares" }));
        Assert.True(DialogueUiService.ContainsMerchantKeyword(new[] { "Let's trade" }));
        Assert.True(DialogueUiService.ContainsMerchantKeyword(new[] { "Open shop" }));

        Assert.False(DialogueUiService.ContainsMerchantKeyword(new[] { "How are you?" }));
        Assert.False(DialogueUiService.ContainsMerchantKeyword(new[] { "Как дела?" }));
        Assert.False(DialogueUiService.ContainsMerchantKeyword(new[] { "" }));
        Assert.False(DialogueUiService.ContainsMerchantKeyword(Array.Empty<string>()));
    }

    [Fact]
    public void ItemCatalogAndInventoryCaching_OperateSafely_WhenNativeRuntimeOffline()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        var catalog = new ItemCatalogService();

        var appleByRow = catalog.FindByRowName("Apple");
        Assert.NotNull(appleByRow);
        Assert.Equal("Apple", appleByRow!.RowName);

        var appleByRuAlias = catalog.FindByNameOrAlias("яблоко");
        Assert.NotNull(appleByRuAlias);
        Assert.Equal("Apple", appleByRuAlias!.RowName);

        var meatByDisplay = catalog.FindByNameOrAlias("Roasted Meat");
        Assert.NotNull(meatByDisplay);
        Assert.Equal("RoastedMeat", meatByDisplay!.RowName);

        catalog.InvalidateLiveCache();
        Assert.Equal("Apple", catalog.FindByNameOrAlias("яблоко")?.RowName);

        var eventBus = new EventBus();
        var playerService = new PlayerService();
        IInventoryService inventory = new InventoryService(playerService, catalog);
        var carryAndCoins = inventory.GetPlayerCarryWeightAndCoins();
        Assert.Equal(new PlayerWeightAndCoins(0f, 0f, 0f, 0), carryAndCoins);

        ((InventoryService)inventory).InvalidateCache();
        Assert.Equal(new PlayerWeightAndCoins(0f, 0f, 0f, 0), inventory.GetPlayerCarryWeightAndCoins());

        var npcInventory = new NpcInventoryService(catalog, eventBus);
        npcInventory.InvalidateNpcCache();
        npcInventory.InvalidateNpcCache(0x1234);

        eventBus.Publish(new SaveLoadedEvent("slot_1"));
        eventBus.Publish(new NewCampaignStartedEvent("Valley"));

        npcInventory.Dispose();
        npcInventory.Dispose(); // idempotent

        // Publishing after Dispose should not throw or hit disposed state
        eventBus.Publish(new SaveLoadedEvent("slot_2"));
        eventBus.Publish(new NewCampaignStartedEvent("Oxbow"));
    }

    [Fact]
    public void WorldEnvironmentService_IsolatesValleyAndOxbowSettlements()
    {
        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);

        IWorldEnvironmentService worldEnv = new WorldEnvironmentService();
        Assert.Equal("Valley", worldEnv.GetCurrentMapRegion());

        var piastoviaCoords = new GameVector3(0f, 0f, 0f);
        Assert.Equal(
            "Piastovia",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(piastoviaCoords, "Oxbow", 350f));
        Assert.NotEqual(
            "Piastovia",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(piastoviaCoords, "Valley", 350f));

        var gostoviaCoords = new GameVector3(20000f, 15000f, 0f);
        Assert.Equal(
            "Gostovia",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(gostoviaCoords, "Valley", 350f));
        Assert.NotEqual(
            "Gostovia",
            WorldEnvironmentService.ResolveNearestSettlementFromCoordinates(gostoviaCoords, "Oxbow", 350f));
    }

    [Theory]
    [InlineData("Merchant", true)]
    [InlineData("Trader", true)]
    [InlineData("Blacksmith", true)]
    [InlineData("Innkeeper", true)]
    [InlineData("Herbalist", true)]
    [InlineData("Торговец", true)]
    [InlineData("Кузнец", true)]
    [InlineData("Травник", true)]
    [InlineData("Villager", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void NpcService_IsMerchantProfessionName_DetectsMerchantRoles(string? role, bool expected)
    {
        Assert.Equal(expected, NpcService.IsMerchantProfessionName(role));
    }

    [Fact]
    public void NpcSnapshot_IsMerchant_DefaultsFalseAndStoresExplicitTrue()
    {
        var skills = new Dictionary<PlayerSkillType, float>();
        var location = new GameVector3(100f, 200f, 0f);

        var snapshot13 = new NpcSnapshot(
            ActorPtr: 0x1001,
            PersistentNpcId: "npc_1",
            DisplayName: "Alwin",
            Gender: NpcGender.Male,
            BirthYear: 1000,
            Age: 25,
            Affection: 50,
            Mood: 70,
            Role: "Villager",
            VillageName: "Gostovia",
            IsPlayerVillager: false,
            Location: location,
            Skills: skills);
        Assert.False(snapshot13.IsMerchant);

        var snapshot15 = new NpcSnapshot(
            ActorPtr: 0x1002,
            PersistentNpcId: "npc_2",
            DisplayName: "Dobroniega",
            Gender: NpcGender.Female,
            BirthYear: 995,
            Age: 30,
            Affection: 60,
            Mood: 80,
            Role: "Villager",
            VillageName: "Gostovia",
            IsPlayerVillager: false,
            Location: location,
            Skills: skills,
            PartnerName: "Uniegost",
            ChildrenNames: new[] { "ChildA" });
        Assert.False(snapshot15.IsMerchant);

        var snapshotMerchant = new NpcSnapshot(
            ActorPtr: 0x1003,
            PersistentNpcId: "npc_3",
            DisplayName: "Adelina",
            Gender: NpcGender.Female,
            BirthYear: 998,
            Age: 27,
            Affection: 55,
            Mood: 75,
            Role: "Merchant",
            VillageName: "Gostovia",
            IsPlayerVillager: false,
            Location: location,
            Skills: skills,
            IsMerchant: true);
        Assert.True(snapshotMerchant.IsMerchant);
    }
}
