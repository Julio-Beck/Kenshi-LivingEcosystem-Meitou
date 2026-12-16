using System.Text;
using LivingEcosystem.Bridge;
using LivingEcosystem.Commands;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Snapshots;
using LivingEcosystem.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace LivingEcosystem;

/// <summary>
/// Entry point for the LivingEcosystem MeitouClient Code Mod (API v9+, .NET 11).
/// </summary>
public sealed class LivingEcosystemMod : IMod
{
    public void Initialize(ModContext c)
    {
        c.Log("[LivingEcosystem] Initializing Ecossistema Vivo, Geopolítica e Simulação Dinâmica (API v9+)...");

        // 1. Settings (Settings -> Mods tab)
        var settings = new LivingEcosystemSettings();
        var group = c.AddSettings(settings);
        group.Changed += _ =>
        {
            c.Enqueue(new SyncSettingsCommand(
                settings.StrategicTickInterval,
                settings.EnableDynamicPrices,
                settings.EnableMapMarkers,
                settings.PostMajorEvents) { Tick = 0 });
        };

        // 2. Register Layer 1 + Layer 2 Tick System
        LivingEcosystemSystem? activeSystem = null;
        c.AddSystem("ecosystem", _ =>
        {
            activeSystem = new LivingEcosystemSystem(settings);
            return activeSystem;
        }, SystemAnchor.AfterPart(StandardParts.Combat));

        // 3. Register Layer 3 UI Extension (Geopolitical Map Markers & Tooltips)
        c.AddUi(new LivingEcosystemUiExtension());

        // 4. Register Dialogue Conditions (IDs 1100+, safely above reserved 1000..1006)
        c.AddDialogueCondition(1100, check =>
        {
            // True if any town currently suffers a Food or Medical shortage
            bool anyShortage = activeSystem?.Engine.State.Towns.Values.Any(
                t => !t.IsRazed && (t.HasShortage(CommodityCategory.Food) || t.HasShortage(CommodityCategory.Medical))) ?? false;
            return check.Matches(anyShortage);
        });

        c.AddDialogueCondition(1101, check =>
        {
            // Compare highest faction desperation index in the world
            double maxDesp = activeSystem?.Engine.State.Factions.Values
                .Where(f => !f.IsEradicated)
                .Select(f => f.DesperationIndex)
                .DefaultIfEmpty(0.0)
                .Max() ?? 0.0;
            return check.Compare(maxDesp);
        });

        c.AddDialogueEffect(1100, act =>
        {
            act.World.Post("[LivingEcosystem] Diplomatic dialogue effect triggered.");
        });

        // 5. Register F10 Debug Menu Commands for quick in-game testing
        c.AddDebugCommand("LE: Step 1 Strategic Tick", d =>
        {
            d.Enqueue(new ForceStrategicTickCommand(1) { Tick = d.Tick });
            return "Queued 1 strategic tick.";
        }, hasField: false);

        c.AddDebugCommand("LE: Step 10 Strategic Ticks", d =>
        {
            d.Enqueue(new ForceStrategicTickCommand(10) { Tick = d.Tick });
            return "Queued 10 strategic ticks.";
        }, hasField: false);

        c.AddDebugCommand("LE: Trigger Food Shortage (townId)", d =>
        {
            string townId = string.IsNullOrWhiteSpace(d.Field) ? "heft" : d.Field.Trim();
            d.Enqueue(new TriggerShortageCommand(townId, CommodityCategory.Food) { Tick = d.Tick });
            return $"Queued Food shortage in '{townId}'.";
        }, hasField: true);

        c.AddDebugCommand("LE: Declare War (facA facB)", d =>
        {
            var parts = (d.Field ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string a = parts.Length > 0 ? parts[0] : "holy_nation";
            string b = parts.Length > 1 ? parts[1] : "united_cities";
            d.Enqueue(new EcosystemDeclareWarCommand(a, b) { Tick = d.Tick });
            return $"Queued war declaration: {a} vs {b}.";
        }, hasField: true);

        // 6. Register Developer Console Commands for full interactive testing
        c.AddConsoleCommand("le-status", "le-status", "Show LivingEcosystem strategic summary and recent events.", ctx =>
        {
            var snap = ctx.Snapshot.Extra<EcosystemSnapshot>();
            if (snap is null) return "LivingEcosystem snapshot not ready yet.";
            var sb = new StringBuilder();
            sb.AppendLine(snap.Summary);
            foreach (var ev in snap.RecentEvents) sb.AppendLine("  " + ev);
            return sb.ToString();
        });

        c.AddConsoleCommand("le-towns", "le-towns", "List all towns, owners, garrisons, prices, and unrest.", ctx =>
        {
            var snap = ctx.Snapshot.Extra<EcosystemSnapshot>();
            if (snap is null) return "LivingEcosystem snapshot not ready yet.";
            var sb = new StringBuilder();
            foreach (var t in snap.Towns)
            {
                sb.AppendLine($"{t.TownId,-16} | {t.OwnerFactionId,-14} | Gar {t.GarrisonStrength,3}/{t.GarrisonMax,-3} ({t.EquipmentTier}) | Food {t.FoodPriceMult:F2}x | Med {t.MedPriceMult:F2}x | Unrest {t.Unrest:F0}%{(t.IsUnderSiege ? " [SIEGE]" : "")}{(t.IsRazed ? " [RAZED]" : "")}");
            }
            return sb.ToString();
        });

        c.AddConsoleCommand("le-factions", "le-factions", "List all factions, war pools, desperation, crisis protocols, and vassals.", ctx =>
        {
            var snap = ctx.Snapshot.Extra<EcosystemSnapshot>();
            if (snap is null) return "LivingEcosystem snapshot not ready yet.";
            var sb = new StringBuilder();
            foreach (var f in snap.Factions)
            {
                string vassalInfo = string.IsNullOrEmpty(f.OverlordFactionId)
                    ? $"Vassals:{f.VassalCount}"
                    : $"VassalOf:{f.OverlordFactionId}{(f.IsFalseSubmission ? "(PLOT)" : "")}";
                sb.AppendLine($"{f.FactionId,-15} | Cats {f.Cats,7} | Sup {f.Supplies,5:F0} | MP {f.Manpower,3} | Desp {f.DesperationIndex,4:F0}% | Wars {f.ActiveWars} | {vassalInfo} | {(f.IsEradicated ? "ERADICATED" : f.CrisisMeasures)}");
            }
            return sb.ToString();
        });

        c.AddConsoleCommand("le-tick", "le-tick [count]", "Advance the strategic simulation by N ticks (default 1).", ctx =>
        {
            int n = ctx.Arguments.Count > 0 && int.TryParse(ctx.Arguments[0], out var parsed) ? parsed : 1;
            ctx.Enqueue(new ForceStrategicTickCommand(n) { Tick = ctx.Tick });
            return $"Queued {n} strategic tick(s).";
        });

        c.AddConsoleCommand("le-war", "le-war <factionA> <factionB>", "Declare war between two factions.", ctx =>
        {
            if (ctx.Arguments.Count < 2) return "Usage: le-war <factionA> <factionB>";
            ctx.Enqueue(new EcosystemDeclareWarCommand(ctx.Arguments[0], ctx.Arguments[1]) { Tick = ctx.Tick });
            return $"Queued war: {ctx.Arguments[0]} vs {ctx.Arguments[1]}.";
        });

        c.AddConsoleCommand("le-vassal", "le-vassal <overlordId> <targetId> [pragmatic]", "Attempt to vassalize a faction.", ctx =>
        {
            if (ctx.Arguments.Count < 2) return "Usage: le-vassal <overlordId> <targetId> [pragmatic]";
            bool pragmatic = ctx.Arguments.Count >= 3 && ctx.Arguments[2].Equals("pragmatic", StringComparison.OrdinalIgnoreCase);
            ctx.Enqueue(new AttemptVassalageCommand(ctx.Arguments[0], ctx.Arguments[1], pragmatic) { Tick = ctx.Tick });
            return $"Queued vassalage request: {ctx.Arguments[0]} -> {ctx.Arguments[1]} (pragmatic={pragmatic}).";
        });

        c.AddConsoleCommand("le-inspect", "le-inspect <overlordId> <vassalId>", "Run counter-espionage inspection on a vassal.", ctx =>
        {
            if (ctx.Arguments.Count < 2) return "Usage: le-inspect <overlordId> <vassalId>";
            ctx.Enqueue(new InspectVassalCommand(ctx.Arguments[0], ctx.Arguments[1]) { Tick = ctx.Tick });
            return $"Queued counter-espionage inspection: {ctx.Arguments[0]} inspecting {ctx.Arguments[1]}.";
        });

        c.AddConsoleCommand("le-intercept", "le-intercept <orderId>", "Simulate interception of an active caravan order.", ctx =>
        {
            if (ctx.Arguments.Count < 1 || !long.TryParse(ctx.Arguments[0], out long id)) return "Usage: le-intercept <orderId>";
            ctx.Enqueue(new InterceptCaravanCommand(id, "Console Test Raid") { Tick = ctx.Tick });
            return $"Queued caravan interception for order #{id}.";
        });

        c.Log("[LivingEcosystem] Initialization complete.");
    }
}
