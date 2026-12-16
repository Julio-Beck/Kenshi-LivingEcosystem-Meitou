using System.Text.Json;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

public sealed class LoggingAndExportTests
{
    [Fact]
    public void GlobalAndPerSegmentToggles_FilterLogsAccurately()
    {
        var logger = new EcosystemLogger { Enabled = true, MinimumLevel = LogLevel.Debug, EnabledSegments = LogSegment.All };
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(), logger);

        // Disable Economy segment only
        logger.SetSegmentEnabled(LogSegment.Economy, false);
        engine.State.Towns["heft"].SetStockpile(CommodityCategory.Food, 2.0);
        engine.StepStrategicTick();

        var snap = logger.Snapshot();
        Assert.NotEmpty(snap);
        Assert.DoesNotContain(snap, e => e.Segment == LogSegment.Economy);
        Assert.Contains(snap, e => e.Segment == LogSegment.Core || e.Segment == LogSegment.War);

        // Disable logging globally
        int countBeforeDisable = logger.Count;
        logger.Enabled = false;
        engine.StepStrategicTick();
        Assert.Equal(countBeforeDisable, logger.Count);
    }

    [Fact]
    public void Logger_CapturesReturnValuesAndErrors_AndExportsTxtJsonCsv()
    {
        var logger = new EcosystemLogger { Enabled = true, MinimumLevel = LogLevel.Debug };
        var state = KenshiPresetFactory.CreateDefaultWorld();

        var res = DiplomacyEngine.AttemptVassalage(state, "player", "tech_hunters", offerPragmaticBenefits: true, logger: logger);
        Assert.Equal(DiplomaticActionResult.Accepted, res);

        logger.Error(state.StrategicTick, LogSegment.Bridge, "TestOp", "Simulated failure", new InvalidOperationException("boom"));

        var entries = logger.Snapshot();
        Assert.Contains(entries, e => e.Segment == LogSegment.Diplomacy && e.ReturnValue is not null && e.ReturnValue.Contains("Accepted"));
        Assert.Contains(entries, e => e.Level == LogLevel.Error && e.ErrorDetail is not null && e.ErrorDetail.Contains("InvalidOperationException"));

        string tempDir = Path.Combine(Path.GetTempPath(), $"le_log_test_{Guid.NewGuid():N}");
        try
        {
            string txtPath = logger.ExportToFile(Path.Combine(tempDir, "out.txt"), LogExportFormat.Txt);
            string jsonPath = logger.ExportToFile(Path.Combine(tempDir, "out.json"), LogExportFormat.Json);
            string csvPath = logger.ExportToFile(Path.Combine(tempDir, "out.csv"), LogExportFormat.Csv);

            string txt = File.ReadAllText(txtPath);
            string json = File.ReadAllText(jsonPath);
            string csv = File.ReadAllText(csvPath);

            Assert.Contains("[Diplomacy]", txt);
            Assert.Contains("InvalidOperationException: boom", txt);

            using var doc = JsonDocument.Parse(json);
            Assert.Equal(entries.Count, doc.RootElement.GetProperty("totalEntries").GetInt32());

            Assert.StartsWith("Sequence,StrategicTick,Segment,Level,Operation,Message,ReturnValue,ErrorDetail", csv);
            Assert.Contains("Diplomacy", csv);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EnablingOrDisablingLogs_NeverChangesDeterministicWorldHash()
    {
        var verboseLogger = new EcosystemLogger { Enabled = true, MinimumLevel = LogLevel.Debug, EnabledSegments = LogSegment.All };
        var silentLogger = new EcosystemLogger { Enabled = false };

        var engineVerbose = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 55555UL), verboseLogger);
        var engineSilent = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 55555UL), silentLogger);

        for (int i = 0; i < 30; i++)
        {
            engineVerbose.StepStrategicTick();
            engineSilent.StepStrategicTick();
        }

        Assert.True(verboseLogger.Count > 20);
        Assert.Equal(0, silentLogger.Count);
        Assert.Equal(engineVerbose.State.ComputeHash(), engineSilent.State.ComputeHash());
    }

    [Fact]
    public async Task ConcurrentLogging_WithRingBufferEviction_IsThreadSafeAndOrdered()
    {
        var logger = new EcosystemLogger
        {
            Enabled = true,
            MinimumLevel = LogLevel.Debug,
            MaxEntries = 200,
            MirrorToHostLog = false
        };

        var tasks = new Task[8];
        for (int t = 0; t < tasks.Length; t++)
        {
            int workerId = t;
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 250; i++)
                {
                    logger.Info((ulong)i, LogSegment.Core, $"Worker{workerId}", $"Message {i}", $"Ret={i}");
                }
            });
        }

        await Task.WhenAll(tasks);

        var snap = logger.Snapshot();
        Assert.Equal(200, snap.Count);
        for (int i = 1; i < snap.Count; i++)
        {
            Assert.True(snap[i].Sequence > snap[i - 1].Sequence);
        }
    }
}
