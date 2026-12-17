using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

/// <summary>
/// Layer 2 & Layer 3 contract tests (via MetadataLoadContext against real MeitouClient 0.33.0 ref assemblies)
/// + 100-tick invariant soak test + second-audit regressions.
/// Guarantees MeitouClient startup rules ([Setting], manifest, FcsRecordType) never regress.
/// </summary>
public sealed class ModContractAndSoakTests
{
    private static MetadataLoadContext CreateModMetadataContext()
    {
        var paths = new List<string>();
        paths.AddRange(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
        paths.AddRange(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"));
        string refDir = Path.Combine(AppContext.BaseDirectory, "meitou-refs");
        if (Directory.Exists(refDir))
        {
            paths.AddRange(Directory.GetFiles(refDir, "*.dll"));
        }

        // Deduplicate by filename (prefer test output over runtime/refs)
        var unique = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            unique[Path.GetFileName(p)] = p;
        }
        return new MetadataLoadContext(new PathAssemblyResolver(unique.Values));
    }

    [Fact]
    public void C1_SettingsContract_SatisfiesAllMeitouClientStartupRules()
    {
        using var mlc = CreateModMetadataContext();
        var modAsm = mlc.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "LivingEcosystem.dll"));
        var settingsType = modAsm.GetType("LivingEcosystem.LivingEcosystemSettings", throwOnError: true)!;
        var props = settingsType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var headerSubGroups = new HashSet<string>(StringComparer.Ordinal);

        int settingCount = 0;
        foreach (var prop in props)
        {
            var attr = prop.GetCustomAttributesData()
                .FirstOrDefault(a => a.AttributeType.FullName == "Meitou.Modding.SettingAttribute");
            if (attr is null) continue;
            settingCount++;

            string label = attr.ConstructorArguments.Count > 0 ? attr.ConstructorArguments[0].Value?.ToString() ?? "" : "";
            Assert.False(string.IsNullOrWhiteSpace(label), $"Setting '{prop.Name}' must have a non-empty label.");

            bool header = attr.NamedArguments.FirstOrDefault(n => n.MemberName == "Header").TypedValue.Value is true;
            string subGroup = attr.NamedArguments.FirstOrDefault(n => n.MemberName == "SubGroup").TypedValue.Value?.ToString() ?? "";
            string visibleWhen = attr.NamedArguments.FirstOrDefault(n => n.MemberName == "VisibleWhen").TypedValue.Value?.ToString() ?? "";

            // Rule C1: Header = true MUST have a non-empty SubGroup, max 1 per SubGroup, and be bool or enum
            if (header)
            {
                Assert.False(string.IsNullOrWhiteSpace(subGroup),
                    $"Setting '{prop.Name}' sets Header=true without SubGroup — MeitouClient will refuse the mod!");
                Assert.True(headerSubGroups.Add(subGroup),
                    $"Duplicate Header=true in SubGroup '{subGroup}' — MeitouClient refuses the mod!");
                Assert.True(prop.PropertyType.FullName == "System.Boolean" || prop.PropertyType.IsEnum,
                    $"Header setting '{prop.Name}' must be bool or enum.");
            }

            // VisibleWhen must reference a public bool property on LivingEcosystemSettings
            if (!string.IsNullOrEmpty(visibleWhen))
            {
                var target = settingsType.GetProperty(visibleWhen, BindingFlags.Public | BindingFlags.Instance);
                Assert.NotNull(target);
                Assert.Equal("System.Boolean", target!.PropertyType.FullName);
            }

            // Numeric settings must specify finite Min < Max
            if (prop.PropertyType.FullName is "System.Int32" or "System.Single" or "System.Double")
            {
                var minArg = attr.NamedArguments.FirstOrDefault(n => n.MemberName == "Min");
                var maxArg = attr.NamedArguments.FirstOrDefault(n => n.MemberName == "Max");
                Assert.NotNull(minArg.MemberName);
                Assert.NotNull(maxArg.MemberName);
                double min = Convert.ToDouble(minArg.TypedValue.Value);
                double max = Convert.ToDouble(maxArg.TypedValue.Value);
                Assert.True(double.IsFinite(min) && double.IsFinite(max) && min < max,
                    $"Numeric setting '{prop.Name}' must declare valid Min < Max.");
            }
        }

        Assert.True(settingCount >= 12);
    }

    [Fact]
    public void FcsModHeaderContract_LivingEcosystemMod_HasValidType16BinaryHeader()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string modPath = Path.Combine(repoRoot, "mod", "LivingEcosystem", "LivingEcosystem.mod");
        Assert.True(File.Exists(modPath), $"Missing .mod file at {modPath}");

        using var fs = File.OpenRead(modPath);
        Assert.True(fs.Length >= 32, "LivingEcosystem.mod must not be empty; MeitouClient rejects files shorter than 4 bytes.");

        using var br = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: true);
        int fileType = br.ReadInt32();
        Assert.Equal(16, fileType); // FCS Type 16 (canonical mod format)
        int version = br.ReadInt32();
        Assert.Equal(1, version);

        // 4 length-prefixed strings: author, description, dependencies, references
        for (int i = 0; i < 4; i++)
        {
            int len = br.ReadInt32();
            Assert.True(len >= 0 && len <= 4096);
            byte[] bytes = br.ReadBytes(len);
            Assert.Equal(len, bytes.Length);
        }

        int nextId = br.ReadInt32();
        int recordCount = br.ReadInt32();
        Assert.Equal(0, nextId);
        Assert.Equal(0, recordCount);
        Assert.Equal(fs.Length, fs.Position); // Exact EOF
    }

    [Fact]
    public void TerritoryAssetContract_TerritoryDiscPng_IsValidUnder8MbAnd1024Px()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string iconPath = Path.Combine(repoRoot, "mod", "LivingEcosystem", "icons", "territory_disc.png");
        Assert.True(File.Exists(iconPath), $"Missing map territory icon at {iconPath}");

        byte[] bytes = File.ReadAllBytes(iconPath);
        Assert.True(bytes.Length > 64 && bytes.Length < 8 * 1024 * 1024);
        // PNG magic signature
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        // Big-endian IHDR width/height
        int width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        int height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        Assert.InRange(width, 64, 1024);
        Assert.InRange(height, 64, 1024);
    }

    [Fact]
    public void ManifestContract_EntryTypeImplementsIModWithPublicParameterlessCtor()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string manifestPath = Path.Combine(repoRoot, "mod", "LivingEcosystem", "meitou.json");
        Assert.True(File.Exists(manifestPath), $"Missing manifest at {manifestPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        string entryName = doc.RootElement.GetProperty("entry").GetString()!;
        int apiVersion = doc.RootElement.GetProperty("apiVersion").GetInt32();
        Assert.InRange(apiVersion, 1, 10);

        using var mlc = CreateModMetadataContext();
        var modAsm = mlc.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "LivingEcosystem.dll"));
        var entryType = modAsm.GetType(entryName, throwOnError: true)!;

        Assert.Contains(entryType.GetInterfaces(), i => i.FullName == "Meitou.Modding.IMod");
        Assert.NotNull(entryType.GetConstructor(Type.EmptyTypes));
    }

    [Fact]
    public void C2_FcsRecordTypeNames_MatchRealMeitouDataEnum_AndClassifyNonEnglishItemsViaBaseName()
    {
        using var mlc = CreateModMetadataContext();
        var dataAsm = mlc.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "meitou-refs", "Meitou.Data.dll"));
        var fcsEnum = dataAsm.GetType("Meitou.Data.Fcs.FcsRecordType", throwOnError: true)!;
        var realNames = Enum.GetNames(fcsEnum);

        // Verify exact PascalCase enum names exist in Meitou.Data.dll
        Assert.Contains("Item", realNames);
        Assert.Contains("Weapon", realNames);
        Assert.Contains("Armour", realNames);
        Assert.Contains("Crossbow", realNames);
        Assert.Contains("LimbReplacement", realNames);
        Assert.Contains("MapItem", realNames);

        Assert.Equal(CommodityCategory.WeaponsArmour, TradePricingHelper.MapFcsRecordName("Weapon", "123-gamedata.base", "Katana"));
        Assert.Equal(CommodityCategory.WeaponsArmour, TradePricingHelper.MapFcsRecordName("Armour", "456-gamedata.base", "Samurai Armour"));
        Assert.Equal(CommodityCategory.WeaponsArmour, TradePricingHelper.MapFcsRecordName("Crossbow", "789-gamedata.base", "Eagle's Cross"));
        Assert.Equal(CommodityCategory.Medical, TradePricingHelper.MapFcsRecordName("LimbReplacement", "Scout Leg"));
        Assert.Equal(CommodityCategory.LuxuryContraband, TradePricingHelper.MapFcsRecordName("MapItem", "Ancient Map"));
        // Non-English displayName still classifies accurately via untranslated BaseName!
        Assert.Equal(CommodityCategory.Food, TradePricingHelper.MapFcsRecordName("Item", "Dustwich", "Sanduíche de Poeira"));
        Assert.Equal(CommodityCategory.Medical, TradePricingHelper.MapFcsRecordName("Item", "First Aid Kit", "Kit de Primeiros Socorros"));
        Assert.Equal(CommodityCategory.LuxuryContraband, TradePricingHelper.MapFcsRecordName("Item", "Hashish", "Haxixe"));
    }

    [Fact]
    public void C3_PresetCoordinates_UseKenshiNorthNegativeZ_AndNormalizeTownKeys()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        Assert.True(state.Towns["blister_hill"].Z < 0f);
        Assert.True(state.Towns["worlds_end"].Z < 0f);
        Assert.True(state.Towns["fishing_village"].Z < 0f);
        Assert.True(state.Towns["admag"].Z > 0f);
        Assert.True(state.Towns["squin"].Z > 0f);

        Assert.Equal("worldsend", TradePricingHelper.NormalizeTownKey("World's End"));
        Assert.Equal("shobattai", TradePricingHelper.NormalizeTownKey("Sho-Battai"));
    }

    [Fact]
    public void A1_TaxReliefDoesNotPenalizeVassalOwnIncome_AndVassalPoliciesClearOnLiberation()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var deadcat = state.Factions["deadcat"];
        var village = state.Towns["fishing_village"];
        village.SetStockpile(CommodityCategory.Food, 200.0);
        village.SetStockpile(CommodityCategory.Medical, 100.0);

        DiplomacyEngine.AttemptVassalage(state, "player", "deadcat", offerPragmaticBenefits: true);
        DiplomacyEngine.SetVassalPolicy(state, "deadcat", "taxrelief", "on");
        DiplomacyEngine.SetVassalPolicy(state, "deadcat", "hostages", "2");
        DiplomacyEngine.SetVassalPolicy(state, "deadcat", "garrison", "on");

        long catsBefore = deadcat.Cats;
        engine.Economy.Tick(state);
        long gainedWithTaxRelief = deadcat.Cats - catsBefore;
        Assert.Equal(village.Population * 4L, gainedWithTaxRelief);

        engine.DeclareWar("player", "deadcat");
        Assert.Null(deadcat.OverlordFactionId);
        Assert.False(deadcat.TaxReliefActive);
        Assert.False(deadcat.OverlordGarrisonPresent);
        Assert.Equal(0, deadcat.PoliticalHostagesHeldByOverlord);
        Assert.DoesNotContain("deadcat", state.Factions["player"].VassalFactionIds);
    }

    [Fact]
    public void A2_A3_SoakTest100Ticks_PreservesAllEconomicMilitaryAndDiplomaticInvariants()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 20261216UL));
        for (int i = 0; i < 100; i++)
        {
            engine.StepStrategicTick();
        }

        var state = engine.State;
        int healthyFoodTowns = 0;
        var capitalsPerFaction = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var town in state.Towns.Values)
        {
            Assert.InRange(town.GarrisonQuality, 0.0, 100.0);
            Assert.InRange(town.Unrest, 0.0, 100.0);
            Assert.True(float.IsFinite(town.X) && float.IsFinite(town.Z));

            for (int c = 0; c < TownState.CommodityCount; c++)
            {
                double cap = Math.Max(300.0, town.GetDemand((CommodityCategory)c) * 4.5);
                Assert.True(town.Stockpiles[c] >= 0.0 && town.Stockpiles[c] <= cap + 1.0,
                    $"Town {town.TownId} stockpile {(CommodityCategory)c}={town.Stockpiles[c]} exceeded cap {cap}");
            }

            if (!town.IsRazed)
            {
                if (!town.HasShortage(CommodityCategory.Food)) healthyFoodTowns++;
                if (town.IsCapital)
                {
                    capitalsPerFaction[town.OwnerFactionId] = capitalsPerFaction.GetValueOrDefault(town.OwnerFactionId) + 1;
                }
            }
        }

        Assert.True(healthyFoodTowns >= 5, $"Expected at least 5 food-healthy towns after 100 ticks, got {healthyFoodTowns}");

        foreach (var kvp in capitalsPerFaction)
        {
            Assert.True(kvp.Value <= 1, $"Faction '{kvp.Key}' accumulated {kvp.Value} simultaneous capitals!");
        }

        foreach (var f in state.Factions.Values)
        {
            if (f.IsEradicated)
            {
                Assert.Empty(f.ActiveWars);
                Assert.Empty(f.ActiveAlliances);
                Assert.Empty(f.VassalFactionIds);
                Assert.Null(f.OverlordFactionId);
            }
            else if (!string.IsNullOrEmpty(f.OverlordFactionId))
            {
                Assert.False(f.IsAtWarWith(f.OverlordFactionId));
            }
        }
        Assert.Empty(state.Factions["traders_guild"].ActiveWars);
    }

    [Fact]
    public void A3_UnifyFactions_ProtectsPlayerFaction_AndTransfersSubVassals()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var uc = state.Factions["united_cities"];
        var player = state.Factions["player"];
        var deadcat = state.Factions["deadcat"];
        var tech = state.Factions["tech_hunters"];

        Assert.False(DiplomacyEngine.UnifyFactions(state, uc, player));
        Assert.False(player.IsEradicated);

        DiplomacyEngine.AttemptVassalage(state, "player", "deadcat", offerPragmaticBenefits: true);
        tech.OverlordFactionId = "deadcat";
        FactionState.AddSortedUnique(deadcat.VassalFactionIds, "tech_hunters");

        Assert.True(DiplomacyEngine.UnifyFactions(state, player, deadcat));
        Assert.Equal("player", tech.OverlordFactionId);
        Assert.Contains("tech_hunters", player.VassalFactionIds);
    }

    [Fact]
    public void A4_CaravanArrivingAtRazedTown_PaysNoPhantomProfit_AndRespectsTradersGuildWar()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var tg = state.Factions["traders_guild"];

        long tgCatsBefore = tg.Cats;
        state.Towns["heft"].IsRazed = true;
        state.ActiveCaravans.Add(new CaravanOrder
        {
            OrderId = 99,
            FactionId = "traders_guild",
            OriginTownId = "blister_hill",
            DestinationTownId = "heft",
            Commodity = CommodityCategory.Food,
            Quantity = 40,
            ExpectedProfit = 5_000,
            Distance = 1000,
            Progress = 0.95
        });

        engine.Economy.Tick(state);
        Assert.Equal(tgCatsBefore, tg.Cats);

        var state2 = KenshiPresetFactory.CreateDefaultWorld();
        FactionState.AddSortedUnique(state2.Factions["traders_guild"].ActiveWars, "united_cities");
        FactionState.AddSortedUnique(state2.Factions["united_cities"].ActiveWars, "traders_guild");
        state2.Towns["blister_hill"].SetStockpile(CommodityCategory.Food, 450.0);
        state2.Towns["heft"].SetStockpile(CommodityCategory.Food, 4.0);

        new EconomyEngine().Tick(state2);
        var dispatched = Assert.Single(state2.ActiveCaravans, c => c.DestinationTownId == "heft" && c.Commodity == CommodityCategory.Food);
        Assert.NotEqual("traders_guild", dispatched.FactionId);
    }

    [Fact]
    public void M3_M5_B2_CorruptSaveRejected_StrictParsersRejectNumbers_AndNegativeZeroNormalized()
    {
        Assert.False(EcosystemLogger.TryParseLevel("99", out _));
        Assert.False(EcosystemLogger.TryParseLevel("0", out _));
        Assert.True(EcosystemLogger.TryParseLevel("Debug", out var lvl) && lvl == LogLevel.Debug);

        Assert.False(EcosystemLogger.TryParseSegment("99999", out _));
        Assert.False(EcosystemLogger.TryParseSegment("1", out _));
        Assert.True(EcosystemLogger.TryParseSegment("Economy", out var seg) && seg == LogSegment.Economy);

        Assert.False(EcosystemLogger.TryParseExportFormat("99", out _));
        Assert.True(EcosystemLogger.TryParseExportFormat("json", out var fmt) && fmt == LogExportFormat.Json);

        Assert.False(EcosystemLogger.TryParseStrictBool("yes", out _));
        Assert.True(EcosystemLogger.TryParseStrictBool("on", out var b1) && b1);
        Assert.True(EcosystemLogger.TryParseStrictBool("off", out var b2) && !b2);

        var hPos = new FnvStateHasher();
        var hNeg = new FnvStateHasher();
        hPos.Add(0.0);
        hNeg.Add(-0.0);
        Assert.Equal(hPos.Value, hNeg.Value);

        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(1);
                bw.Write(1UL);
                bw.Write(1UL);
                bw.Write(1L);
                bw.Write(double.NaN);
            }
            ms.Position = 0;
            using var br = new BinaryReader(ms);
            Assert.Throws<InvalidDataException>(() => StrategicSaveSerializer.Read(br));
        }

        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(1);
                bw.Write(1UL);
                bw.Write(1UL);
                bw.Write(1L);
                bw.Write(0.0);
                bw.Write(-5);
            }
            ms.Position = 0;
            using var br = new BinaryReader(ms);
            Assert.Throws<InvalidDataException>(() => StrategicSaveSerializer.Read(br));
        }
    }
}
