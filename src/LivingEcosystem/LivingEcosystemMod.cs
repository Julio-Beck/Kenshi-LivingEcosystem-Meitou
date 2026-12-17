using System.Runtime.CompilerServices;
using System.Text;
using LivingEcosystem.Bridge;
using LivingEcosystem.Commands;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Snapshots;
using LivingEcosystem.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace LivingEcosystem;

/// <summary>
/// Entry point for the LivingEcosystem MeitouClient Code Mod (API v4+, .NET 11).
/// Fixes C1 (valid Header+SubGroup settings), C2 (PascalCase FcsRecordType + BaseName item index),
/// C3 (live Kenshi TownSite coordinate hydration), M1 (client-side AddFrame HUD notify + Tick = c.Tick),
/// M2 (ModSetting.Set persistence), M5 (strict CLI parsers), and B1/B2 (single-snapshot export & clamped output).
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
        bool syncingFromConsole = false;

        // 2. Build read-only FCS item category lookup (fixes C2) & live Kenshi town coordinates (fixes C3)
        var itemLookup = BuildItemCategoryLookup(c, logger);
        var townCoords = BuildLiveTownCoordinates(c, logger);

        logger.Info(0, LogSegment.Core, "Initialize",
            $"Initializing LivingEcosystem (ModFolder='{c.Folder}', IndexedItems={itemLookup.Count}, LiveTownSites={townCoords.Count})",
            logger.FormatStatus());

        group.Changed += _ =>
        {
            if (syncingFromConsole) return;

            settings.ApplyTo(logger, uiPrefs);
            logger.Info(0, LogSegment.Commands, "SettingsChanged", "Updated mod settings", logger.FormatStatus());

            // Fixes C2 & M1: Only enqueue simulation command on sim setting change, using live c.Tick
            if (settings.StrategicTickInterval != lastSimInterval ||
                settings.EnableDynamicPrices != lastSimDynamicPrices)
            {
                lastSimInterval = settings.StrategicTickInterval;
                lastSimDynamicPrices = settings.EnableDynamicPrices;
                c.Enqueue(new SyncSettingsCommand(lastSimInterval, lastSimDynamicPrices) { Tick = c.Tick });
            }
        };

        void PersistLoggerSettings()
        {
            syncingFromConsole = true;
            try
            {
                settings.SyncFromLogger(logger, group);
            }
            finally
            {
                syncingFromConsole = false;
            }
        }

        // 3. Per-World system lookup table for multi-world / mod-check isolation
        var worldSystems = new ConditionalWeakTable<World, LivingEcosystemSystem>();
        c.AddSystem("ecosystem", _ =>
            new LivingEcosystemSystem(
                settings,
                logger,
                itemLookup,
                townCoords,
                onWorldReady: (w, sys) => worldSystems.AddOrUpdate(w, sys)),
            SystemAnchor.AfterPart(StandardParts.Combat));

        // 4. Register Layer 3 UI Extension (Colored Faction Territory Overlay, Map Markers & Tooltips)
        c.AddUi(new LivingEcosystemUiExtension(logger, uiPrefs));

        // 4b. Register Layer 3 Native MeitouUi (World Map Territory Toggle, HUD WORLD Button, Auto-Location Pill & City Status Panel)
        var panelUi = new LivingEcosystemPanelUi(c, uiPrefs, enabled =>
        {
            syncingFromConsole = true;
            try
            {
                settings.SetTerritoryOverlay(enabled, group);
            }
            finally
            {
                syncingFromConsole = false;
            }
        });
        panelUi.Register();

        // 5. Client-side HUD notifications + deferred log.txt drain on host thread (fixes M1, FPS-4, FPS-5: 0 allocs/frame!)
        EcosystemSnapshot? lastFrameSnap = null;
        long lastNotifiedSequence = 0;
        ulong lastNotifiedTick = 0;
        c.AddFrame(frame =>
        {
            // Drain deferred log lines in small batches on host thread (never blocks simulation tick thread, FPS-4)
            logger.DrainHostSink(maxLines: 16);

            var snap = frame.Snapshot?.Extra<EcosystemSnapshot>();
            if (snap is null || ReferenceEquals(snap, lastFrameSnap)) return;
            lastFrameSnap = snap;

            if (snap.MajorEvents.Count == 0) return;

            if (snap.StrategicTick < lastNotifiedTick)
            {
                lastNotifiedSequence = snap.MajorEvents[^1].Sequence;
                lastNotifiedTick = snap.StrategicTick;
                return;
            }
            lastNotifiedTick = snap.StrategicTick;

            bool notifyEnabled = uiPrefs.PostMajorEvents;
            bool notifiedThisSnapshot = false;
            for (int i = 0; i < snap.MajorEvents.Count; i++)
            {
                var ev = snap.MajorEvents[i];
                if (ev.Sequence <= lastNotifiedSequence) continue;
                lastNotifiedSequence = ev.Sequence;
                if (notifyEnabled && !notifiedThisSnapshot)
                {
                    frame.Notify($"[LivingEcosystem] {ev.Summary}", error: false);
                    notifiedThisSnapshot = true;
                }
            }
        });

        // 6. Register Thread-Safe Dialogue Conditions (IDs 1100+, above reserved 1000..1006)
        c.AddDialogueCondition(1100, check =>
        {
            var readout = worldSystems.TryGetValue(check.World, out var sys)
                ? sys.CurrentDialogueReadout
                : DialogueReadout.Empty;
            bool result = check.Matches(readout.AnyTownShortage);
            if (logger.IsEnabled(LogSegment.Dialogue, LogLevel.Debug))
            {
                logger.Debug(readout.StrategicTick, LogSegment.Dialogue, "Condition.1100",
                    $"Checked AnyTownShortage={readout.AnyTownShortage}", $"Matches={result}");
            }
            return result;
        });

        c.AddDialogueCondition(1101, check =>
        {
            var readout = worldSystems.TryGetValue(check.World, out var sys)
                ? sys.CurrentDialogueReadout
                : DialogueReadout.Empty;
            bool result = check.Compare(readout.MaxFactionDesperation);
            if (logger.IsEnabled(LogSegment.Dialogue, LogLevel.Debug))
            {
                logger.Debug(readout.StrategicTick, LogSegment.Dialogue, "Condition.1101",
                    $"Checked MaxFactionDesperation={readout.MaxFactionDesperation:F1}", $"Compare={result}");
            }
            return result;
        });

        c.AddDialogueEffect(1100, act =>
        {
            ulong tick = worldSystems.TryGetValue(act.World, out var sys) ? sys.CurrentDialogueReadout.StrategicTick : 0;
            logger.Info(tick, LogSegment.Dialogue, "Effect.1100", "Diplomatic dialogue effect executed");
            act.World.Post("[LivingEcosystem] Diplomatic dialogue effect triggered.");
        });

        // 7. Register F10 Debug Menu Commands for quick in-game testing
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
            PersistLoggerSettings();
            return $"Logging {(logger.Enabled ? "ENABLED" : "DISABLED")} ({logger.Count} buffered).";
        }, hasField: false);

        c.AddDebugCommand("LE: Export Log Bundle (Mod + Meitou)", _ =>
        {
            return ExportDiagnosticBundle(logger, c.Folder, null);
        }, hasField: false);

        c.AddDebugCommand("LE: Reveal All Towns (Map Cheat)", d =>
        {
            d.Enqueue(new RevealAllTownsCommand { Tick = 0 });
            return "Revealing all towns, outposts, ruins, mines & camps...";
        }, hasField: false);

        // 8. Register Developer Console Commands for Simulation & Diplomacy
        c.AddConsoleCommand("le-reveal-map", "le-reveal-map", "Cheat: Reveal & explore all towns on the World Map.", ctx =>
        {
            ctx.Enqueue(new RevealAllTownsCommand { Tick = 0 });
            return "Revealing all towns, outposts, ruins, mines & camps...";
        });

        c.AddConsoleCommand("le-status", "le-status", "Show LivingEcosystem strategic summary and recent events.", ctx =>
        {
            var snap = ctx.Snapshot?.Extra<EcosystemSnapshot>();
            if (snap is null) return "LivingEcosystem snapshot not ready yet.";
            var sb = new StringBuilder();
            sb.AppendLine(snap.Summary);
            sb.AppendLine(logger.FormatStatus());
            foreach (var ev in snap.RecentEvents) sb.AppendLine("  " + ev);
            return sb.ToString();
        });

        c.AddConsoleCommand("le-towns", "le-towns", "List all towns, owners, garrisons, prices, and unrest.", ctx =>
        {
            var snap = ctx.Snapshot?.Extra<EcosystemSnapshot>();
            if (snap is null) return "LivingEcosystem snapshot not ready yet.";
            var sb = new StringBuilder();
            foreach (var t in snap.Towns)
            {
                sb.AppendLine($"{t.TownId,-16} | {t.OwnerFactionId,-14} | ({t.X,6:F0},{t.Z,6:F0}) | Gar {t.GarrisonStrength,3}/{t.GarrisonMax,-3} ({t.EquipmentTier}) | Food {t.FoodPriceMult:F2}x | Med {t.MedPriceMult:F2}x | Unrest {t.Unrest:F0}%{(t.IsUnderSiege ? " [SIEGE]" : "")}{(t.IsRazed ? " [RAZED]" : "")}");
            }
            return sb.ToString();
        });

        c.AddConsoleCommand("le-factions", "le-factions", "List all factions, war pools, desperation, crisis protocols, and vassals.", ctx =>
        {
            var snap = ctx.Snapshot?.Extra<EcosystemSnapshot>();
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

        c.AddConsoleCommand("le-tick", "le-tick [count]", "Advance the strategic simulation by N ticks (1..100, default 1).", ctx =>
        {
            int raw = ctx.Arguments.Count > 0 && int.TryParse(ctx.Arguments[0], out var parsed) ? parsed : 1;
            int clamped = Math.Clamp(raw, 1, 100);
            ctx.Enqueue(new ForceStrategicTickCommand(clamped) { Tick = ctx.Tick });
            return $"Queued {clamped} strategic tick(s).";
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

        // 9. Diagnostic Logging & Export Console Commands (persisted via ModSetting.Set & strict parsers)
        c.AddConsoleCommand("le-log-status", "le-log-status", "Show logging state, level, enabled segments, and buffer count.", _ => logger.FormatStatus());

        c.AddConsoleCommand("le-log-on", "le-log-on", "Enable diagnostic logging globally.", _ =>
        {
            logger.Enabled = true;
            PersistLoggerSettings();
            return $"Logging ENABLED. {logger.FormatStatus()}";
        });

        c.AddConsoleCommand("le-log-off", "le-log-off", "Disable diagnostic logging globally.", _ =>
        {
            logger.Enabled = false;
            PersistLoggerSettings();
            return "Logging DISABLED.";
        });

        c.AddConsoleCommand("le-log-level", "le-log-level <Debug|Info|Warning|Error>", "Set minimum log level.", ctx =>
        {
            if (ctx.Arguments.Count < 1 || !EcosystemLogger.TryParseLevel(ctx.Arguments[0], out var lvl))
                return "Usage: le-log-level <Debug|Info|Warning|Error>";
            logger.MinimumLevel = lvl;
            PersistLoggerSettings();
            return $"Minimum log level set to {lvl}.";
        });

        c.AddConsoleCommand("le-log-seg", "le-log-seg <Segment|All> <on|off>", "Enable or disable a specific log segment.", ctx =>
        {
            if (ctx.Arguments.Count < 2 ||
                !EcosystemLogger.TryParseSegment(ctx.Arguments[0], out var seg) ||
                !EcosystemLogger.TryParseStrictBool(ctx.Arguments[1], out bool on))
            {
                return "Usage: le-log-seg <Core|Economy|War|StrategicAi|Diplomacy|SaveLoad|Bridge|Commands|Dialogue|Ui|All> <on|off|true|false|1|0>";
            }
            logger.SetSegmentEnabled(seg, on);
            PersistLoggerSettings();
            return $"Segment {seg} => {(on ? "ON" : "OFF")}. Active: {logger.EnabledSegments}";
        });

        c.AddConsoleCommand("le-log-tail", "le-log-tail [count] [segment]", "Print the last N log entries (optionally filtered by segment).", ctx =>
        {
            int count = ctx.Arguments.Count > 0 && int.TryParse(ctx.Arguments[0], out var n) ? Math.Clamp(n, 1, 200) : 25;
            LogSegment? filter = null;
            if (ctx.Arguments.Count >= 2)
            {
                if (!EcosystemLogger.TryParseSegment(ctx.Arguments[1], out var seg))
                    return "Invalid segment. Use: Core|Economy|War|StrategicAi|Diplomacy|SaveLoad|Bridge|Commands|Dialogue|Ui|All";
                filter = seg;
            }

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
            if (ctx.Arguments.Count >= 1)
            {
                if (!EcosystemLogger.TryParseExportFormat(ctx.Arguments[0], out var parsedFmt))
                    return "Usage: le-log-export <txt|json|csv> [path]";
                format = parsedFmt;
            }

            string ext = format.ToString().ToLowerInvariant();
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            string targetPath = ctx.Arguments.Count >= 2
                ? ctx.Arguments[1]
                : Path.Combine(GetDefaultExportDir(c.Folder), $"living_ecosystem_{stamp}.{ext}");

            try
            {
                var snap = logger.Snapshot();
                string saved = EcosystemLogger.ExportSnapshotToFile(snap, targetPath, format);
                return $"Exported {snap.Count} log entries ({format}) to: {saved}";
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
        // Defer non-Error log.txt writes to AddFrame on host thread after startup (fixes FPS-4)
        logger.DeferHostSinkToFrame = true;
    }

    /// <summary>
    /// Fixes C2: Matches exact PascalCase FcsRecordType values and prefers untranslated BaseName.
    /// </summary>
    private static IReadOnlyDictionary<string, CommodityCategory> BuildItemCategoryLookup(ModContext c, EcosystemLogger logger)
    {
        var map = new Dictionary<string, CommodityCategory>(StringComparer.Ordinal);
        try
        {
            foreach (var rec in c.Data.Records.Values)
            {
                if (ItemCategoryMapper.IsIndexableRecordType(rec.Type))
                {
                    map[rec.StringId] = ItemCategoryMapper.MapFcsRecord(rec.Type, rec.BaseName, rec.Name);
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(0, LogSegment.Core, "BuildItemCategoryLookup", $"Fallback to dynamic classification ({ex.Message})");
        }
        return map;
    }

    /// <summary>
    /// Fixes C3: Extracts exact live Kenshi world (X, Z) coordinates from PopulationData.Sites.
    /// </summary>
    private static IReadOnlyDictionary<string, (float X, float Z)> BuildLiveTownCoordinates(ModContext c, EcosystemLogger logger)
    {
        var coords = new Dictionary<string, (float X, float Z)>(StringComparer.Ordinal);
        try
        {
            foreach (var site in c.Population.Sites)
            {
                if (!float.IsFinite(site.Position.X) || !float.IsFinite(site.Position.Z)) continue;

                string baseName = c.Data.Records.TryGetValue(site.Record.Id, out var rec)
                    ? rec.BaseName
                    : site.Record.Name;

                string baseKey = ItemCategoryMapper.NormalizeTownKey(baseName);
                if (!string.IsNullOrEmpty(baseKey))
                {
                    coords.TryAdd(baseKey, (site.Position.X, site.Position.Z));
                }

                string displayKey = ItemCategoryMapper.NormalizeTownKey(site.Record.Name);
                if (!string.IsNullOrEmpty(displayKey))
                {
                    coords.TryAdd(displayKey, (site.Position.X, site.Position.Z));
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(0, LogSegment.Core, "BuildLiveTownCoordinates", $"Fallback to preset coordinates ({ex.Message})");
        }
        return coords;
    }

    private static string GetDefaultExportDir(string modFolder)
    {
        string baseDir = string.IsNullOrWhiteSpace(modFolder) ? Environment.CurrentDirectory : modFolder;
        return Path.Combine(baseDir, "logs_export");
    }

    /// <summary>
    /// Fixes B1: Captures ONE single log snapshot so TXT, JSON, and CSV exports have identical entry counts under concurrency.
    /// </summary>
    private static string ExportDiagnosticBundle(EcosystemLogger logger, string modFolder, string? customDir)
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string dir = string.IsNullOrWhiteSpace(customDir)
            ? Path.Combine(GetDefaultExportDir(modFolder), $"bundle_{stamp}")
            : customDir;

        try
        {
            Directory.CreateDirectory(dir);
            var snapshot = logger.Snapshot();
            string txtPath = EcosystemLogger.ExportSnapshotToFile(snapshot, Path.Combine(dir, "living_ecosystem.txt"), LogExportFormat.Txt);
            string jsonPath = EcosystemLogger.ExportSnapshotToFile(snapshot, Path.Combine(dir, "living_ecosystem.json"), LogExportFormat.Json);
            string csvPath = EcosystemLogger.ExportSnapshotToFile(snapshot, Path.Combine(dir, "living_ecosystem.csv"), LogExportFormat.Csv);

            string? meitouLog = FindMeitouLogFile();
            string meitouStatus = "Meitou log.txt not found";
            if (meitouLog is not null)
            {
                string destMeitou = Path.Combine(dir, "meitou_log.txt");
                CopyFileShared(meitouLog, destMeitou);
                meitouStatus = $"Copied Meitou log.txt -> {destMeitou}";
            }

            return $"Diagnostic bundle exported ({snapshot.Count} mod entries) to: {Path.GetFullPath(dir)}\n" +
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
