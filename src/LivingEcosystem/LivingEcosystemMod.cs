using System.Runtime.CompilerServices;
using System.Text;
using LivingEcosystem.Bridge;
using LivingEcosystem.Commands;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using LivingEcosystem.Snapshots;
using LivingEcosystem.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace LivingEcosystem;

/// <summary>
/// Entry point for the LivingEcosystem MeitouClient Code Mod (API v4+, .NET 11).
/// Fixes C1 (per-World ConditionalWeakTable + immutable DialogueReadout),
/// C2 (SyncSettingsCommand only on simulation changes), A2 (pre-indexed FCS item category table),
/// M4 (le-vassal-policy command), and B1 (console/F10 logger sync with settings).
/// </summary>
public sealed class LivingEcosystemMod : IMod
{
    public void Initialize(ModContext c)
    {
        var logger = new EcosystemLogger
        {
            HostSink = line => c.Log(line)
        };
        var uiPrefs = new LivingEcosystemUiPreferences();

        // 1. Settings (Settings -> Mods tab)
        var settings = new LivingEcosystemSettings();
        var group = c.AddSettings(settings);
        settings.ApplyTo(logger, uiPrefs);

        int lastSimInterval = settings.StrategicTickInterval;
        bool lastSimDynamicPrices = settings.EnableDynamicPrices;

        // 2. Build read-only FCS item category lookup once from merged GameDatabase (fixes A2)
        var itemLookup = BuildItemCategoryLookup(c, logger);

        logger.Info(0, LogSegment.Core, "Initialize",
            $"Initializing LivingEcosystem (ModFolder='{c.Folder}', IndexedItems={itemLookup.Count})",
            logger.FormatStatus());

        group.Changed += _ =>
        {
            settings.ApplyTo(logger, uiPrefs);
            logger.Info(0, LogSegment.Commands, "SettingsChanged", "Updated mod settings", logger.FormatStatus());

            // Fixes C2: Only push a simulation command when simulation-affecting settings actually changed
            if (settings.StrategicTickInterval != lastSimInterval ||
                settings.EnableDynamicPrices != lastSimDynamicPrices)
            {
                lastSimInterval = settings.StrategicTickInterval;
                lastSimDynamicPrices = settings.EnableDynamicPrices;
                c.Enqueue(new SyncSettingsCommand(lastSimInterval, lastSimDynamicPrices) { Tick = 0 });
            }
        };

        // 3. Per-World system lookup table for multi-world / mod-check isolation (fixes C1)
        var worldSystems = new ConditionalWeakTable<World, LivingEcosystemSystem>();
        c.AddSystem("ecosystem", _ =>
            new LivingEcosystemSystem(
                settings,
                logger,
                uiPrefs,
                itemLookup,
                onWorldReady: (w, sys) => worldSystems.AddOrUpdate(w, sys)),
            SystemAnchor.AfterPart(StandardParts.Combat));

        // 4. Register Layer 3 UI Extension (Geopolitical Map Markers & Tooltips)
        c.AddUi(new LivingEcosystemUiExtension(logger, uiPrefs));

        // 5. Register Thread-Safe Dialogue Conditions (IDs 1100+, above reserved 1000..1006) (fixes C1)
        c.AddDialogueCondition(1100, check =>
        {
            var readout = worldSystems.TryGetValue(check.World, out var sys)
                ? sys.CurrentDialogueReadout
                : DialogueReadout.Empty;
            bool result = check.Matches(readout.AnyTownShortage);
            logger.Debug(readout.StrategicTick, LogSegment.Dialogue, "Condition.1100",
                $"Checked AnyTownShortage={readout.AnyTownShortage}", $"Matches={result}");
            return result;
        });

        c.AddDialogueCondition(1101, check =>
        {
            var readout = worldSystems.TryGetValue(check.World, out var sys)
                ? sys.CurrentDialogueReadout
                : DialogueReadout.Empty;
            bool result = check.Compare(readout.MaxFactionDesperation);
            logger.Debug(readout.StrategicTick, LogSegment.Dialogue, "Condition.1101",
                $"Checked MaxFactionDesperation={readout.MaxFactionDesperation:F1}", $"Compare={result}");
            return result;
        });

        c.AddDialogueEffect(1100, act =>
        {
            ulong tick = worldSystems.TryGetValue(act.World, out var sys) ? sys.CurrentDialogueReadout.StrategicTick : 0;
            logger.Info(tick, LogSegment.Dialogue, "Effect.1100", "Diplomatic dialogue effect executed");
            act.World.Post("[LivingEcosystem] Diplomatic dialogue effect triggered.");
        });

        // 6. Register F10 Debug Menu Commands for quick in-game testing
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

        c.AddDebugCommand("LE: Toggle Logging (On/Off)", _ =>
        {
            logger.Enabled = !logger.Enabled;
            settings.SyncFromLogger(logger);
            return $"Logging {(logger.Enabled ? "ENABLED" : "DISABLED")} ({logger.Count} buffered).";
        }, hasField: false);

        c.AddDebugCommand("LE: Export Log Bundle (Mod + Meitou)", _ =>
        {
            return ExportDiagnosticBundle(logger, c.Folder, null);
        }, hasField: false);

        // 7. Register Developer Console Commands for Simulation & Diplomacy
        c.AddConsoleCommand("le-status", "le-status", "Show LivingEcosystem strategic summary and recent events.", ctx =>
        {
            var snap = ctx.Snapshot.Extra<EcosystemSnapshot>();
            if (snap is null) return "LivingEcosystem snapshot not ready yet.";
            var sb = new StringBuilder();
            sb.AppendLine(snap.Summary);
            sb.AppendLine(logger.FormatStatus());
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
                sb.AppendLine($"{f.FactionId,-18} | Cats {f.Cats,7} | Sup {f.Supplies,5:F0} | MP {f.Manpower,3} | Desp {f.DesperationIndex,4:F0}% | Wars {f.ActiveWars} | {vassalInfo} | {(f.IsEradicated ? "ERADICATED" : f.CrisisMeasures)}");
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

        c.AddConsoleCommand("le-vassal-policy", "le-vassal-policy <vassalId> <hostages|garrison|taxrelief> <value>", "Configure active vassal control tools (Section 5.1.6).", ctx =>
        {
            if (ctx.Arguments.Count < 3) return "Usage: le-vassal-policy <vassalId> <hostages|garrison|taxrelief> <value>";
            ctx.Enqueue(new SetVassalPolicyCommand(ctx.Arguments[0], ctx.Arguments[1], ctx.Arguments[2]) { Tick = ctx.Tick });
            return $"Queued policy update: {ctx.Arguments[0]} {ctx.Arguments[1]}={ctx.Arguments[2]}.";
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

        // 8. Diagnostic Logging & Export Console Commands (synced with Settings via B1 fix)
        c.AddConsoleCommand("le-log-status", "le-log-status", "Show logging state, level, enabled segments, and buffer count.", _ => logger.FormatStatus());

        c.AddConsoleCommand("le-log-on", "le-log-on", "Enable diagnostic logging globally.", _ =>
        {
            logger.Enabled = true;
            settings.SyncFromLogger(logger);
            return $"Logging ENABLED. {logger.FormatStatus()}";
        });

        c.AddConsoleCommand("le-log-off", "le-log-off", "Disable diagnostic logging globally.", _ =>
        {
            logger.Enabled = false;
            settings.SyncFromLogger(logger);
            return "Logging DISABLED.";
        });

        c.AddConsoleCommand("le-log-level", "le-log-level <Debug|Info|Warning|Error>", "Set minimum log level.", ctx =>
        {
            if (ctx.Arguments.Count < 1 || !EcosystemLogger.TryParseLevel(ctx.Arguments[0], out var lvl))
                return "Usage: le-log-level <Debug|Info|Warning|Error>";
            logger.MinimumLevel = lvl;
            settings.SyncFromLogger(logger);
            return $"Minimum log level set to {lvl}.";
        });

        c.AddConsoleCommand("le-log-seg", "le-log-seg <Segment|All> <on|off>", "Enable or disable a specific log segment.", ctx =>
        {
            if (ctx.Arguments.Count < 2 || !EcosystemLogger.TryParseSegment(ctx.Arguments[0], out var seg))
                return "Usage: le-log-seg <Core|Economy|War|StrategicAi|Diplomacy|SaveLoad|Bridge|Commands|Dialogue|Ui|All> <on|off>";
            bool on = ctx.Arguments[1].Equals("on", StringComparison.OrdinalIgnoreCase) || ctx.Arguments[1] == "1" || ctx.Arguments[1].Equals("true", StringComparison.OrdinalIgnoreCase);
            logger.SetSegmentEnabled(seg, on);
            settings.SyncFromLogger(logger);
            return $"Segment {seg} => {(on ? "ON" : "OFF")}. Active: {logger.EnabledSegments}";
        });

        c.AddConsoleCommand("le-log-tail", "le-log-tail [count] [segment]", "Print the last N log entries (optionally filtered by segment).", ctx =>
        {
            int count = ctx.Arguments.Count > 0 && int.TryParse(ctx.Arguments[0], out var n) ? Math.Clamp(n, 1, 200) : 25;
            LogSegment? filter = null;
            if (ctx.Arguments.Count >= 2 && EcosystemLogger.TryParseSegment(ctx.Arguments[1], out var seg))
                filter = seg;

            var entries = logger.Snapshot(filter, count);
            if (entries.Count == 0) return "No matching log entries in buffer.";
            var sb = new StringBuilder();
            foreach (var e in entries) sb.AppendLine(EcosystemLogger.FormatLine(e));
            return sb.ToString();
        });

        c.AddConsoleCommand("le-log-clear", "le-log-clear", "Clear the in-memory diagnostic log buffer.", _ =>
        {
            logger.Clear();
            return "LivingEcosystem log buffer cleared.";
        });

        c.AddConsoleCommand("le-log-export", "le-log-export [txt|json|csv] [path]", "Export LivingEcosystem logs to a file.", ctx =>
        {
            var format = LogExportFormat.Txt;
            if (ctx.Arguments.Count >= 1 && EcosystemLogger.TryParseExportFormat(ctx.Arguments[0], out var parsedFmt))
                format = parsedFmt;

            string ext = format.ToString().ToLowerInvariant();
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            string targetPath = ctx.Arguments.Count >= 2
                ? ctx.Arguments[1]
                : Path.Combine(GetDefaultExportDir(c.Folder), $"living_ecosystem_{stamp}.{ext}");

            try
            {
                string saved = logger.ExportToFile(targetPath, format);
                return $"Exported {logger.Count} log entries ({format}) to: {saved}";
            }
            catch (Exception ex)
            {
                return $"Export failed: {ex.Message}";
            }
        });

        c.AddConsoleCommand("le-log-bundle", "le-log-bundle [directory]", "Export full diagnostic bundle (TXT + JSON + CSV + MeitouClient log.txt).", ctx =>
        {
            string? customDir = ctx.Arguments.Count >= 1 ? ctx.Arguments[0] : null;
            return ExportDiagnosticBundle(logger, c.Folder, customDir);
        });

        c.AddConsoleCommand("le-log-meitou", "le-log-meitou [lines]", "Show the last N lines of MeitouClient's log.txt.", ctx =>
        {
            int count = ctx.Arguments.Count > 0 && int.TryParse(ctx.Arguments[0], out var n) ? Math.Clamp(n, 1, 200) : 30;
            string? meitouLog = FindMeitouLogFile();
            if (meitouLog is null) return "Could not locate MeitouClient log.txt next to the executable or working directory.";
            try
            {
                var lines = ReadTailLinesShared(meitouLog, count);
                return $"=== {meitouLog} (last {lines.Count} lines) ===\n" + string.Join("\n", lines);
            }
            catch (Exception ex)
            {
                return $"Failed reading Meitou log.txt: {ex.Message}";
            }
        });

        logger.Info(0, LogSegment.Core, "Initialize", "LivingEcosystem initialization complete.");
    }

    private static IReadOnlyDictionary<string, CommodityCategory> BuildItemCategoryLookup(ModContext c, EcosystemLogger logger)
    {
        var map = new Dictionary<string, CommodityCategory>(StringComparer.Ordinal);
        try
        {
            foreach (var rec in c.Data.Records.Values)
            {
                string typeName = rec.Type.ToString();
                if (typeName is "ITEM" or "WEAPON" or "ARMOUR" or "CROSSBOW" or "CONTAINER")
                {
                    map[rec.StringId] = TradePricingHelper.ClassifyItem(rec.Name, typeName);
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(0, LogSegment.Core, "BuildItemCategoryLookup", $"Fallback to dynamic classification ({ex.Message})");
        }
        return map;
    }

    private static string GetDefaultExportDir(string modFolder)
    {
        string baseDir = string.IsNullOrWhiteSpace(modFolder) ? Environment.CurrentDirectory : modFolder;
        return Path.Combine(baseDir, "logs_export");
    }

    private static string ExportDiagnosticBundle(EcosystemLogger logger, string modFolder, string? customDir)
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string dir = string.IsNullOrWhiteSpace(customDir)
            ? Path.Combine(GetDefaultExportDir(modFolder), $"bundle_{stamp}")
            : customDir;

        try
        {
            Directory.CreateDirectory(dir);
            string txtPath = logger.ExportToFile(Path.Combine(dir, "living_ecosystem.txt"), LogExportFormat.Txt);
            string jsonPath = logger.ExportToFile(Path.Combine(dir, "living_ecosystem.json"), LogExportFormat.Json);
            string csvPath = logger.ExportToFile(Path.Combine(dir, "living_ecosystem.csv"), LogExportFormat.Csv);

            string? meitouLog = FindMeitouLogFile();
            string meitouStatus = "Meitou log.txt not found";
            if (meitouLog is not null)
            {
                string destMeitou = Path.Combine(dir, "meitou_log.txt");
                CopyFileShared(meitouLog, destMeitou);
                meitouStatus = $"Copied Meitou log.txt -> {destMeitou}";
            }

            return $"Diagnostic bundle exported ({logger.Count} mod entries) to: {Path.GetFullPath(dir)}\n" +
                   $"  - {txtPath}\n  - {jsonPath}\n  - {csvPath}\n  - {meitouStatus}";
        }
        catch (Exception ex)
        {
            return $"Bundle export failed: {ex.Message}";
        }
    }

    private static string? FindMeitouLogFile()
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "log.txt"),
            Path.Combine(Environment.CurrentDirectory, "log.txt")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static void CopyFileShared(string sourcePath, string destPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        src.CopyTo(dst);
    }

    private static List<string> ReadTailLinesShared(string path, int maxLines)
    {
        var queue = new Queue<string>(maxLines + 1);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        while (sr.ReadLine() is { } line)
        {
            queue.Enqueue(line);
            if (queue.Count > maxLines) queue.Dequeue();
        }
        return queue.ToList();
    }
}
