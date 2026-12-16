using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core;

/// <summary>
/// Section 1.1.1: Isolated binary serializer for MeitouClient's IModSaveData (meitou-mods/living_ecosystem.dat).
/// Leaves vanilla Kenshi save files completely untouched.
/// </summary>
public static class StrategicSaveSerializer
{
    private const int FormatVersion = 1;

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
            NextCaravanOrderId = r.ReadInt64(),
            RegionalBanditryBonus = r.ReadDouble()
        };

        int factionCount = r.ReadInt32();
        for (int i = 0; i < factionCount; i++)
        {
            var f = new FactionState
            {
                FactionId = r.ReadString(),
                Name = r.ReadString(),
                Traits = (FactionTraits)r.ReadUInt32(),
                Cats = r.ReadInt64(),
                Supplies = r.ReadDouble(),
                Manpower = r.ReadInt32(),
                TechLevel = r.ReadInt32(),
                GovernanceCap = r.ReadInt32(),
                Overextension = r.ReadDouble(),
                DesperationIndex = r.ReadDouble(),
                GlobalThreatIndex = r.ReadDouble(),
                ActiveCrisisMeasures = (CrisisMeasures)r.ReadUInt32(),
                IsEradicated = r.ReadBoolean(),
                CommandChainAlive = r.ReadInt32()
            };
            string overlord = r.ReadString();
            f.OverlordFactionId = string.IsNullOrEmpty(overlord) ? null : overlord;
            f.IsFalseSubmission = r.ReadBoolean();
            f.ClandestineWeaponStock = r.ReadDouble();
            f.ClandestinePrepProgress = r.ReadDouble();
            f.PlotUncoveredByOverlord = r.ReadBoolean();
            f.PoliticalHostagesHeldByOverlord = r.ReadInt32();
            f.OverlordGarrisonPresent = r.ReadBoolean();
            f.TaxReliefActive = r.ReadBoolean();
            f.TrustWithOverlord = r.ReadDouble();
            f.TicksAtMaxTrust = r.ReadInt32();

            ReadStringList(r, f.ActiveWars);
            ReadStringList(r, f.ActiveAlliances);
            ReadStringList(r, f.TradeSanctionsAgainst);
            ReadStringList(r, f.VassalFactionIds);

            state.Factions[f.FactionId] = f;
        }

        int townCount = r.ReadInt32();
        for (int i = 0; i < townCount; i++)
        {
            var t = new TownState
            {
                TownId = r.ReadString(),
                Name = r.ReadString(),
                OwnerFactionId = r.ReadString(),
                OriginalCultureFactionId = r.ReadString(),
                X = r.ReadSingle(),
                Z = r.ReadSingle(),
                IsCapital = r.ReadBoolean(),
                IsRazed = r.ReadBoolean(),
                IsUnderSiege = r.ReadBoolean(),
                IsHarshEnvironment = r.ReadBoolean(),
                Population = r.ReadInt32(),
                GarrisonStrength = r.ReadInt32(),
                GarrisonMax = r.ReadInt32(),
                GarrisonQuality = r.ReadDouble(),
                Unrest = r.ReadDouble(),
                InfrastructureLevel = r.ReadInt32()
            };
            for (int c = 0; c < TownState.CommodityCount; c++)
            {
                t.Stockpiles[c] = r.ReadDouble();
                t.BaseDemand[c] = r.ReadDouble();
                t.ProductionRate[c] = r.ReadDouble();
            }
            state.Towns[t.TownId] = t;
        }

        int caravanCount = r.ReadInt32();
        for (int i = 0; i < caravanCount; i++)
        {
            state.ActiveCaravans.Add(new CaravanOrder
            {
                OrderId = r.ReadInt64(),
                FactionId = r.ReadString(),
                OriginTownId = r.ReadString(),
                DestinationTownId = r.ReadString(),
                Commodity = (CommodityCategory)r.ReadByte(),
                Quantity = r.ReadDouble(),
                ExpectedProfit = r.ReadDouble(),
                Distance = r.ReadDouble(),
                Progress = r.ReadDouble(),
                IsIntercepted = r.ReadBoolean(),
                IsCompleted = r.ReadBoolean(),
                LinkedPlatoonTag = r.ReadString()
            });
        }

        return state;
    }

    private static void WriteStringList(BinaryWriter w, List<string> list)
    {
        w.Write(list.Count);
        foreach (var s in list) w.Write(s);
    }

    private static void ReadStringList(BinaryReader r, List<string> list)
    {
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++) list.Add(r.ReadString());
    }
}
