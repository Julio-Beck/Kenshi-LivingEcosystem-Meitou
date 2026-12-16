using Meitou.Modding;

namespace LivingEcosystem;

public sealed class LivingEcosystemSettings
{
    [Setting("Strategic tick interval (SlowWorld ticks)", Min = 1, Max = 120, Step = 1)]
    public int StrategicTickInterval { get; set; } = 10;

    [Setting("Enable dynamic trade prices")]
    public bool EnableDynamicPrices { get; set; } = true;

    [Setting("Enable geopolitical map markers")]
    public bool EnableMapMarkers { get; set; } = true;

    [Setting("Post major world events to HUD")]
    public bool PostMajorEvents { get; set; } = true;
}
