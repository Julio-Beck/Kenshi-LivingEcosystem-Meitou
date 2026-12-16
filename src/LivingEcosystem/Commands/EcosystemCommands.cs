using LivingEcosystem.Core.Models;
using Meitou.Simulation;

namespace LivingEcosystem.Commands;

public sealed record ForceStrategicTickCommand(int Count) : SimCommand, IPausedCommand;

public sealed record EcosystemDeclareWarCommand(string FactionA, string FactionB) : SimCommand, IPausedCommand;

public sealed record AttemptVassalageCommand(string OverlordId, string TargetId, bool Pragmatic) : SimCommand, IPausedCommand;

public sealed record InspectVassalCommand(string OverlordId, string VassalId) : SimCommand, IPausedCommand;

public sealed record InterceptCaravanCommand(long OrderId, string Reason) : SimCommand, IPausedCommand;

public sealed record TriggerShortageCommand(string TownId, CommodityCategory Commodity) : SimCommand, IPausedCommand;

public sealed record SyncSettingsCommand(
    int StrategicTickInterval,
    bool EnableDynamicPrices,
    bool EnableMapMarkers,
    bool PostMajorEvents) : SimCommand, IPausedCommand;
