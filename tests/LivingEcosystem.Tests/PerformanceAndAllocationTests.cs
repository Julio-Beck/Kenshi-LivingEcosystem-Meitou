using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

/// <summary>
/// Performance & zero-allocation regression tests verifying FPS-1 through FPS-8 optimizations.
/// </summary>
public sealed class PerformanceAndAllocationTests
{
    [Fact]
    public void FPS6_ComputeHash_AllocatesZeroBytes()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        // Warm up flat town cache & JIT
        ulong expected = state.ComputeHash();

        long before = GC.GetAllocatedBytesForCurrentThread();
        ulong hash = 0;
        for (int i = 0; i < 1000; i++)
        {
            hash = state.ComputeHash();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(expected, hash);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void FPS6_TradePricingHelper_SimdClassifyAndSpatialLookup_AllocateZeroBytes()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        // Warm up span cache & JIT
        _ = TradePricingHelper.FindClosestTownWithinRadius(state, 32100f, -24100f);
        _ = TradePricingHelper.ClassifyItem("Dustwich");
        _ = TradePricingHelper.ClassifyItem("First Aid Kit");
        _ = TradePricingHelper.ClassifyItem("Samurai Armour");

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            var town = TradePricingHelper.FindClosestTownWithinRadius(state, 32100f, -24100f);
            var c1 = TradePricingHelper.ClassifyItem("Dustwich");
            var c2 = TradePricingHelper.ClassifyItem("First Aid Kit");
            var c3 = TradePricingHelper.ClassifyItem("Samurai Armour");
            if (town is null || c1 != CommodityCategory.Food || c2 != CommodityCategory.Medical || c3 != CommodityCategory.WeaponsArmour)
                throw new InvalidOperationException("Unexpected trade pricing result");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void FPS7_OwnershipQueriesAndMilitaryPower_AllocateZeroBytes()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var hn = state.Factions["holy_nation"];
        // Warm up cache & JIT
        _ = state.CountTownsOwnedBy("holy_nation");
        _ = state.HasAnyTownOwnedBy("holy_nation");
        _ = state.ComputeMilitaryPower(hn);

        long before = GC.GetAllocatedBytesForCurrentThread();
        double total = 0;
        for (int i = 0; i < 1000; i++)
        {
            total += state.CountTownsOwnedBy("holy_nation");
            if (state.HasAnyTownOwnedBy("holy_nation"))
                total += state.ComputeMilitaryPower(hn);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(total > 0);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void FPS3_DisabledInterpolatedDebugLog_AllocatesZeroBytes()
    {
        var logger = new EcosystemLogger { Enabled = true, MinimumLevel = LogLevel.Info };
        // Warm up JIT
        logger.Debug(1, LogSegment.Economy, "Warmup", $"Warmup {123}");

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            logger.Debug((ulong)i, LogSegment.Economy, "HotPath", $"Town={i} Price={i * 1.5:F2}x");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, logger.Count);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void FPS4_DeferredHostSink_NeverBlocksTickThread_AndEmptyDrainAllocatesZeroBytes()
    {
        var sinkLines = new List<string>();
        var logger = new EcosystemLogger
        {
            Enabled = true,
            MinimumLevel = LogLevel.Info,
            MirrorToHostLog = true,
            DeferHostSinkToFrame = true,
            HostSink = line => sinkLines.Add(line)
        };

        // Info logs queue asynchronously (0 immediate sink calls on tick thread)
        for (int i = 0; i < 20; i++)
        {
            logger.Info((ulong)i, LogSegment.Core, "Tick", $"Event {i}");
        }
        Assert.Empty(sinkLines);

        // Errors still flush immediately so crashes are never lost
        logger.Error(99, LogSegment.Core, "Crash", "Fatal", new InvalidOperationException("err"));
        Assert.Single(sinkLines);

        // Batch drain on host thread
        int batch1 = logger.DrainHostSink(maxLines: 12);
        Assert.Equal(12, batch1);
        Assert.Equal(13, sinkLines.Count);

        int batch2 = logger.DrainHostSink(maxLines: 12);
        Assert.Equal(8, batch2);
        Assert.Equal(21, sinkLines.Count);

        // Empty drain allocates 0 bytes per frame
        _ = logger.DrainHostSink(16);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _ = logger.DrainHostSink(16);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void FPS7_500StrategicTicks_CompleteFastUnderBudget()
    {
        var logger = new EcosystemLogger { Enabled = false };
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 777UL), logger);
        // Warm up JIT
        for (int i = 0; i < 10; i++) engine.StepStrategicTick();

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 500; i++)
        {
            engine.StepStrategicTick();
        }
        sw.Stop();

        Assert.Equal(510UL, engine.State.StrategicTick);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"500 strategic ticks took {sw.ElapsedMilliseconds} ms (budget < 1500 ms)");
    }

    [Fact]
    public void FPS8_LivingEcosystemSystem_DoesNotImplementUnusedStubHooks()
    {
        var paths = new List<string>();
        paths.AddRange(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
        paths.AddRange(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"));
        string refDir = Path.Combine(AppContext.BaseDirectory, "meitou-refs");
        if (Directory.Exists(refDir)) paths.AddRange(Directory.GetFiles(refDir, "*.dll"));

        var unique = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths) unique[Path.GetFileName(p)] = p;

        using var mlc = new MetadataLoadContext(new PathAssemblyResolver(unique.Values));
        var modAsm = mlc.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "LivingEcosystem.dll"));
        var sysType = modAsm.GetType("LivingEcosystem.Bridge.LivingEcosystemSystem", throwOnError: true)!;
        var ifaceNames = sysType.GetInterfaces().Select(i => i.FullName).ToHashSet();

        Assert.DoesNotContain("Meitou.Simulation.Population.IOffscreenFightRule", ifaceNames);
        Assert.DoesNotContain("Meitou.Simulation.Factions.IRelationChangeObserver", ifaceNames);
        Assert.Contains("Meitou.Simulation.Trading.ITradePriceFilter", ifaceNames);
        Assert.Contains("Meitou.Simulation.ISnapshotSource", ifaceNames);
    }
}
