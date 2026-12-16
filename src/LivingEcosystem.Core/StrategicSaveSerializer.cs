using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core;

/// <summary>
/// Section 1.1.1: Isolated binary serializer for MeitouClient's IModSaveData (meitou-mods/living_ecosystem.dat).
/// Leaves vanilla Kenshi save files completely untouched.
/// Fixes M3: Strict validation of counts, enums, finite coordinates/numbers, and sorted string lists on Read.
/// </summary>
public static class StrategicSaveSerializer
{
    private const int FormatVersion = 1;
    private const int MaxCollectionCount = 100_000;

    public static void Write(StrategicWorldState state, BinaryWriter w)
    {
        w.Write(FormatVersion);
        w.Write(state.WorldSeed);
        w.Write(state.StrategicTick);
        w.Write(state.NextCaravanOrderId);
        w.Write(state.RegionalBanditryBonus);

        w.Write(state.Factions.Count);
        foreach (var f in state.Factions.Values)
        {
            w.Write(f.FactionId);
            w.Write(f.Name);
            w.Write((uint)f.Traits);
            w.Write(f.Cats);
            w.Write(f.Supplies);
            w.Write(f.Manpower);
            w.Write(f.TechLevel);
            w.Write(f.GovernanceCap);
            w.Write(f.Overextension);
            w.Write(f.DesperationIndex);
            w.Write(f.GlobalThreatIndex);
            w.Write((uint)f.ActiveCrisisMeasures);
            w.Write(f.IsEradicated);
            w.Write(f.CommandChainAlive);
            w.Write(f.OverlordFactionId ?? string.Empty);
            w.Write(f.IsFalseSubmission);
            w.Write(f.ClandestineWeaponStock);
            w.Write(f.ClandestinePrepProgress);
            w.Write(f.PlotUncoveredByOverlord);
            w.Write(f.PoliticalHostagesHeldByOverlord);
            w.Write(f.OverlordGarrisonPresent);
            w.Write(f.TaxReliefActive);
            w.Write(f.TrustWithOverlord);
            w.Write(f.TicksAtMaxTrust);

            WriteStringList(w, f.ActiveWars);
            WriteStringList(w, f.ActiveAlliances);
            WriteStringList(w, f.TradeSanctionsAgainst);
            WriteStringList(w, f.VassalFactionIds);
        }

        w.Write(state.Towns.Count);
        foreach (var t in state.Towns.Values)
        {
            w.Write(t.TownId);
            w.Write(t.Name);
            w.Write(t.OwnerFactionId);
            w.Write(t.OriginalCultureFactionId);
            w.Write(t.X);
            w.Write(t.Z);
            w.Write(t.IsCapital);
            w.Write(t.IsRazed);
            w.Write(t.IsUnderSiege);
            w.Write(t.IsHarshEnvironment);
            w.Write(t.Population);
            w.Write(t.GarrisonStrength);
            w.Write(t.GarrisonMax);
            w.Write(t.GarrisonQuality);
            w.Write(t.Unrest);
            w.Write(t.InfrastructureLevel);
            for (int i = 0; i < TownState.CommodityCount; i++)
            {
                w.Write(t.Stockpiles[i]);
                w.Write(t.BaseDemand[i]);
                w.Write(t.ProductionRate[i]);
            }
        }

        w.Write(state.ActiveCaravans.Count);
        foreach (var c in state.ActiveCaravans)
        {
            w.Write(c.OrderId);
            w.Write(c.FactionId);
            w.Write(c.OriginTownId);
            w.Write(c.DestinationTownId);
            w.Write((byte)c.Commodity);
            w.Write(c.Quantity);
            w.Write(c.ExpectedProfit);
            w.Write(c.Distance);
            w.Write(c.Progress);
            w.Write(c.IsIntercepted);
            w.Write(c.IsCompleted);
            w.Write(c.LinkedPlatoonTag);
        }
    }

    public static StrategicWorldState Read(BinaryReader r)
    {
        int version = r.ReadInt32();
        if (version != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported LivingEcosystem save version: {version}");
        }

        var state = new StrategicWorldState
        {
            WorldSeed = r.ReadUInt64(),
            StrategicTick = r.ReadUInt64(),
            NextCaravanOrderId = Math.Max(1L, r.ReadInt64()),
            RegionalBanditryBonus = Math.Clamp(ReadFiniteDouble(r, "RegionalBanditryBonus"), 0.0, 100.0)
        };

        int factionCount = ReadValidatedCount(r, "Factions");
        for (int i = 0; i < factionCount; i++)
        {
            var f = new FactionState
            {
                FactionId = r.ReadString(),
                Name = r.ReadString(),
                Traits = (FactionTraits)r.ReadUInt32(),
                Cats = Math.Max(0L, r.ReadInt64()),
                Supplies = Math.Clamp(ReadFiniteDouble(r, "Supplies"), 0.0, 100_000.0),
                Manpower = Math.Max(0, r.ReadInt32()),
                TechLevel = Math.Clamp(r.ReadInt32(), 1, 20),
                GovernanceCap = Math.Clamp(r.ReadInt32(), 1, 100),
                Overextension = Math.Clamp(ReadFiniteDouble(r, "Overextension"), 0.0, 100.0),
                DesperationIndex = Math.Clamp(ReadFiniteDouble(r, "DesperationIndex"), 0.0, 100.0),
                GlobalThreatIndex = Math.Clamp(ReadFiniteDouble(r, "GlobalThreatIndex"), 0.0, 100.0),
                ActiveCrisisMeasures = (CrisisMeasures)r.ReadUInt32(),
                IsEradicated = r.ReadBoolean(),
                CommandChainAlive = Math.Max(0, r.ReadInt32())
            };
            string overlord = r.ReadString();
            f.OverlordFactionId = string.IsNullOrEmpty(overlord) ? null : overlord;
            f.IsFalseSubmission = r.ReadBoolean();
            f.ClandestineWeaponStock = Math.Clamp(ReadFiniteDouble(r, "ClandestineWeaponStock"), 0.0, 100.0);
            f.ClandestinePrepProgress = Math.Clamp(ReadFiniteDouble(r, "ClandestinePrepProgress"), 0.0, 100.0);
            f.PlotUncoveredByOverlord = r.ReadBoolean();
            f.PoliticalHostagesHeldByOverlord = Math.Max(0, r.ReadInt32());
            f.OverlordGarrisonPresent = r.ReadBoolean();
            f.TaxReliefActive = r.ReadBoolean();
            f.TrustWithOverlord = Math.Clamp(ReadFiniteDouble(r, "TrustWithOverlord"), 0.0, 100.0);
            f.TicksAtMaxTrust = Math.Max(0, r.ReadInt32());

            ReadSortedStringList(r, f.ActiveWars);
            ReadSortedStringList(r, f.ActiveAlliances);
            ReadSortedStringList(r, f.TradeSanctionsAgainst);
            ReadSortedStringList(r, f.VassalFactionIds);

            state.Factions[f.FactionId] = f;
        }

        int townCount = ReadValidatedCount(r, "Towns");
        for (int i = 0; i < townCount; i++)
        {
            var t = new TownState
            {
                TownId = r.ReadString(),
                Name = r.ReadString(),
                OwnerFactionId = r.ReadString(),
                OriginalCultureFactionId = r.ReadString(),
                X = ReadFiniteSingle(r, "Town.X"),
                Z = ReadFiniteSingle(r, "Town.Z"),
                IsCapital = r.ReadBoolean(),
                IsRazed = r.ReadBoolean(),
                IsUnderSiege = r.ReadBoolean(),
                IsHarshEnvironment = r.ReadBoolean(),
                Population = Math.Max(0, r.ReadInt32()),
                GarrisonStrength = Math.Max(0, r.ReadInt32()),
                GarrisonMax = Math.Max(1, r.ReadInt32()),
                GarrisonQuality = Math.Clamp(ReadFiniteDouble(r, "GarrisonQuality"), 0.0, 100.0),
                Unrest = Math.Clamp(ReadFiniteDouble(r, "Unrest"), 0.0, 100.0),
                InfrastructureLevel = Math.Clamp(r.ReadInt32(), 1, 10)
            };
            for (int c = 0; c < TownState.CommodityCount; c++)
            {
                t.Stockpiles[c] = Math.Max(0.0, ReadFiniteDouble(r, "Stockpile"));
                t.BaseDemand[c] = Math.Max(1.0, ReadFiniteDouble(r, "BaseDemand"));
                t.ProductionRate[c] = Math.Max(0.0, ReadFiniteDouble(r, "ProductionRate"));
            }
            state.Towns[t.TownId] = t;
        }

        int caravanCount = ReadValidatedCount(r, "Caravans");
        for (int i = 0; i < caravanCount; i++)
        {
            long orderId = r.ReadInt64();
            string factionId = r.ReadString();
            string originId = r.ReadString();
            string destId = r.ReadString();
            byte rawCommodity = r.ReadByte();
            if (!Enum.IsDefined(typeof(CommodityCategory), rawCommodity))
            {
                throw new InvalidDataException($"Invalid CommodityCategory byte in save data: {rawCommodity}");
            }

            state.ActiveCaravans.Add(new CaravanOrder
            {
                OrderId = orderId,
                FactionId = factionId,
                OriginTownId = originId,
                DestinationTownId = destId,
                Commodity = (CommodityCategory)rawCommodity,
                Quantity = Math.Max(0.0, ReadFiniteDouble(r, "Caravan.Quantity")),
                ExpectedProfit = Math.Max(0.0, ReadFiniteDouble(r, "Caravan.ExpectedProfit")),
                Distance = Math.Max(1.0, ReadFiniteDouble(r, "Caravan.Distance")),
                Progress = Math.Clamp(ReadFiniteDouble(r, "Caravan.Progress"), 0.0, 1.0),
                IsIntercepted = r.ReadBoolean(),
                IsCompleted = r.ReadBoolean(),
                LinkedPlatoonTag = r.ReadString()
            });
        }

        return state;
    }

    private static int ReadValidatedCount(BinaryReader r, string name)
    {
        int count = r.ReadInt32();
        if (count < 0 || count > MaxCollectionCount)
        {
            throw new InvalidDataException($"Invalid {name} count in save data: {count}");
        }
        return count;
    }

    private static double ReadFiniteDouble(BinaryReader r, string field)
    {
        double v = r.ReadDouble();
        if (!double.IsFinite(v))
        {
            throw new InvalidDataException($"Non-finite double value for {field} in save data.");
        }
        return v;
    }

    private static float ReadFiniteSingle(BinaryReader r, string field)
    {
        float v = r.ReadSingle();
        if (!float.IsFinite(v))
        {
            throw new InvalidDataException($"Non-finite float value for {field} in save data.");
        }
        return v;
    }

    private static void WriteStringList(BinaryWriter w, List<string> list)
    {
        w.Write(list.Count);
        foreach (var s in list) w.Write(s);
    }

    private static void ReadSortedStringList(BinaryReader r, List<string> list)
    {
        int count = ReadValidatedCount(r, "StringList");
        for (int i = 0; i < count; i++)
        {
            FactionState.AddSortedUnique(list, r.ReadString());
        }
    }
}
