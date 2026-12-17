using LivingEcosystem.Core.Models;
using Meitou.Simulation;

namespace LivingEcosystem.Commands;

public sealed record ForceStrategicTickCommand(int Count) : SimCommand, IPausedCommand;

public sealed record EcosystemDeclareWarCommand(string FactionA, string FactionB) : SimCommand, IPausedCommand;

public sealed record AttemptVassalageCommand(string OverlordId, string TargetId, bool Pragmatic) : SimCommand, IPausedCommand;

public sealed record SetVassalPolicyCommand(string VassalId, string Policy, string Value) : SimCommand, IPausedCommand;

public sealed record InspectVassalCommand(string OverlordId, string VassalId) : SimCommand, IPausedCommand;

public sealed record InterceptCaravanCommand(long OrderId, string Reason) : SimCommand, IPausedCommand;

public sealed record TriggerShortageCommand(string TownId, CommodityCategory Commodity) : SimCommand, IPausedCommand;

/// <summary>
/// Simulation-affecting settings only (fixes C2: UI/HUD/logging toggles never enter simulation commands or StateHasher).
/// </summary>
public sealed record SyncSettingsCommand(
    int StrategicTickInterval,
    bool EnableDynamicPrices) : SimCommand, IPausedCommand;

public sealed record RevealAllTownsCommand() : SimCommand, IPausedCommand;
