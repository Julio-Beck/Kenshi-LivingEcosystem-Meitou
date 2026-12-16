using LivingEcosystem.Core;
using Xunit;

namespace LivingEcosystem.Tests;

public sealed class DeterminismAndSerializationTests
{
    [Fact]
    public void IdenticalSeeds_ProduceIdenticalStateHash_After50StrategicTicks()
    {
        var engineA = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 123456789UL));
        var engineB = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 123456789UL));

        for (int i = 0; i < 50; i++)
        {
            engineA.StepStrategicTick();
            engineB.StepStrategicTick();
        }

        Assert.Equal(engineA.State.ComputeHash(), engineB.State.ComputeHash());
        Assert.Equal(50UL, engineA.State.StrategicTick);
    }

    [Fact]
    public void BinarySaveRoundTrip_PreservesExactStateHash_AndFutureEvolution()
    {
        var original = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld(seed: 987654321UL));
        for (int i = 0; i < 20; i++)
        {
            original.StepStrategicTick();
        }

        ulong hashBeforeSave = original.State.ComputeHash();

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            StrategicSaveSerializer.Write(original.State, bw);
        }

        ms.Position = 0;
        StrategicWorldState loadedState;
        using (var br = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            loadedState = StrategicSaveSerializer.Read(br);
        }

        Assert.Equal(hashBeforeSave, loadedState.ComputeHash());

        var resumed = new StrategicSimulationEngine(loadedState);
        for (int i = 0; i < 15; i++)
        {
            original.StepStrategicTick();
            resumed.StepStrategicTick();
        }

        Assert.Equal(original.State.ComputeHash(), resumed.State.ComputeHash());
    }
}
