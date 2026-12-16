using LivingEcosystem.Core.Diagnostics;
using Meitou.Modding;

namespace LivingEcosystem;

/// <summary>
/// Thread-safe holder for UI/HUD-only preferences so toggling visuals never enters StateHasher (fixes C2).
/// </summary>
public sealed class LivingEcosystemUiPreferences
{
    private volatile bool _enableMapMarkers = true;
    private volatile bool _postMajorEvents = true;

    public bool EnableMapMarkers
    {
        get => _enableMapMarkers;
        set => _enableMapMarkers = value;
    }

    public bool PostMajorEvents
    {
        get => _postMajorEvents;
        set => _postMajorEvents = value;
    }
}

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

    // --- Diagnostics & Logging Controls ---
    [Setting("Logging", Header = true)]
    public bool LoggingHeader { get; set; } = true;

    [Setting("Enable diagnostic logging")]
    public bool EnableLogging { get; set; } = true;

    [Setting("Minimum log level")]
    public LogLevel MinimumLogLevel { get; set; } = LogLevel.Info;

    [Setting("Mirror logs to Meitou log.txt")]
    public bool MirrorToMeitouLog { get; set; } = true;

    [Setting("Log: Core & Tick")]
    public bool LogCore { get; set; } = true;

    [Setting("Log: Economy & Caravans")]
    public bool LogEconomy { get; set; } = true;

    [Setting("Log: War & Conquest")]
    public bool LogWar { get; set; } = true;

    [Setting("Log: Strategic AI")]
    public bool LogStrategicAi { get; set; } = true;

    [Setting("Log: Diplomacy & Vassalage")]
    public bool LogDiplomacy { get; set; } = true;

    [Setting("Log: Save / Load")]
    public bool LogSaveLoad { get; set; } = true;

    [Setting("Log: World Bridge (Prices / Platoons)")]
    public bool LogBridge { get; set; } = true;

    [Setting("Log: Commands (F10 / Console)")]
    public bool LogCommands { get; set; } = true;

    [Setting("Log: Dialogue")]
    public bool LogDialogue { get; set; } = true;

    [Setting("Log: UI & Map Markers")]
    public bool LogUi { get; set; } = false;

    public LogSegment BuildSegmentMask()
    {
        var mask = LogSegment.None;
        if (LogCore) mask |= LogSegment.Core;
        if (LogEconomy) mask |= LogSegment.Economy;
        if (LogWar) mask |= LogSegment.War;
        if (LogStrategicAi) mask |= LogSegment.StrategicAi;
        if (LogDiplomacy) mask |= LogSegment.Diplomacy;
        if (LogSaveLoad) mask |= LogSegment.SaveLoad;
        if (LogBridge) mask |= LogSegment.Bridge;
        if (LogCommands) mask |= LogSegment.Commands;
        if (LogDialogue) mask |= LogSegment.Dialogue;
        if (LogUi) mask |= LogSegment.Ui;
        return mask;
    }

    public void ApplyTo(EcosystemLogger logger, LivingEcosystemUiPreferences? uiPrefs = null)
    {
        logger.Enabled = EnableLogging;
        logger.MinimumLevel = MinimumLogLevel;
        logger.MirrorToHostLog = MirrorToMeitouLog;
        logger.EnabledSegments = BuildSegmentMask();

        if (uiPrefs is not null)
        {
            uiPrefs.EnableMapMarkers = EnableMapMarkers;
            uiPrefs.PostMajorEvents = PostMajorEvents;
        }
    }

    /// <summary>
    /// Synchronizes settings properties back from logger after console/F10 commands (fixes B1).
    /// </summary>
    public void SyncFromLogger(EcosystemLogger logger)
    {
        EnableLogging = logger.Enabled;
        MinimumLogLevel = logger.MinimumLevel;
        MirrorToMeitouLog = logger.MirrorToHostLog;

        var mask = logger.EnabledSegments;
        LogCore = (mask & LogSegment.Core) != 0;
        LogEconomy = (mask & LogSegment.Economy) != 0;
        LogWar = (mask & LogSegment.War) != 0;
        LogStrategicAi = (mask & LogSegment.StrategicAi) != 0;
        LogDiplomacy = (mask & LogSegment.Diplomacy) != 0;
        LogSaveLoad = (mask & LogSegment.SaveLoad) != 0;
        LogBridge = (mask & LogSegment.Bridge) != 0;
        LogCommands = (mask & LogSegment.Commands) != 0;
        LogDialogue = (mask & LogSegment.Dialogue) != 0;
        LogUi = (mask & LogSegment.Ui) != 0;
    }
}
