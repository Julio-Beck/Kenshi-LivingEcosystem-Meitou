using LivingEcosystem.Core.Diagnostics;
using Meitou.Modding;

namespace LivingEcosystem;

/// <summary>
/// Thread-safe holder for UI/HUD-only preferences so toggling visuals never enters StateHasher (fixes C2).
/// </summary>
public sealed class LivingEcosystemUiPreferences
{
    private volatile bool _enableMapMarkers = true;
    private volatile bool _enableTerritoryOverlay = true;
    private volatile bool _postMajorEvents = true;

    public bool EnableMapMarkers
    {
        get => _enableMapMarkers;
        set => _enableMapMarkers = value;
    }

    public bool EnableTerritoryOverlay
    {
        get => _enableTerritoryOverlay;
        set => _enableTerritoryOverlay = value;
    }

    public bool PostMajorEvents
    {
        get => _postMajorEvents;
        set => _postMajorEvents = value;
    }
}

public sealed class LivingEcosystemSettings
{
    public const string LoggingSubGroup = "Logging";

    [Setting("Strategic tick interval (SlowWorld ticks)", Min = 60, Max = 3600, Step = 60)]
    public int StrategicTickInterval { get; set; } = 600;

    [Setting("Enable dynamic trade prices")]
    public bool EnableDynamicPrices { get; set; } = true;

    [Setting("Enable geopolitical map markers")]
    public bool EnableMapMarkers { get; set; } = true;

    [Setting("Show faction territory areas on map")]
    public bool EnableTerritoryOverlay { get; set; } = true;

    [Setting("Post major world events to HUD")]
    public bool PostMajorEvents { get; set; } = true;

    // --- Diagnostics & Logging Controls ---
    // Fixes C1: Header = true MUST have a SubGroup, otherwise MeitouClient refuses the mod on startup!
    [Setting("Enable diagnostic logging", SubGroup = LoggingSubGroup, Header = true,
        Hint = "Toggle segmented diagnostic logs for LivingEcosystem (does not affect determinism).")]
    public bool EnableLogging { get; set; } = true;

    [Setting("Minimum log level", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public LogLevel MinimumLogLevel { get; set; } = LogLevel.Info;

    [Setting("Mirror logs to Meitou log.txt", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool MirrorToMeitouLog { get; set; } = true;

    [Setting("Log: Core & Tick", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogCore { get; set; } = true;

    [Setting("Log: Economy & Caravans", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogEconomy { get; set; } = true;

    [Setting("Log: War & Conquest", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogWar { get; set; } = true;

    [Setting("Log: Strategic AI", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogStrategicAi { get; set; } = true;

    [Setting("Log: Diplomacy & Vassalage", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogDiplomacy { get; set; } = true;

    [Setting("Log: Save / Load", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogSaveLoad { get; set; } = true;

    [Setting("Log: World Bridge (Prices / Platoons)", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogBridge { get; set; } = true;

    [Setting("Log: Commands (F10 / Console)", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogCommands { get; set; } = true;

    [Setting("Log: Dialogue", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
    public bool LogDialogue { get; set; } = true;

    [Setting("Log: UI & Map Markers", SubGroup = LoggingSubGroup, VisibleWhen = nameof(EnableLogging))]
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
            uiPrefs.EnableTerritoryOverlay = EnableTerritoryOverlay;
            uiPrefs.PostMajorEvents = PostMajorEvents;
        }
    }

    public void SetTerritoryOverlay(bool enabled, ModSettingsGroup? group = null)
    {
        if (group is null)
        {
            EnableTerritoryOverlay = enabled;
            return;
        }
        SetSettingIfPresent(group, nameof(EnableTerritoryOverlay), enabled);
    }

    /// <summary>
    /// Persists console/F10 logger changes back through ModSettingsGroup so MeitouClient saves them to meitou.user.json (fixes M2).
    /// </summary>
    public void SyncFromLogger(EcosystemLogger logger, ModSettingsGroup? group = null)
    {
        var mask = logger.EnabledSegments;
        if (group is null)
        {
            EnableLogging = logger.Enabled;
            MinimumLogLevel = logger.MinimumLevel;
            MirrorToMeitouLog = logger.MirrorToHostLog;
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
            return;
        }

        SetSettingIfPresent(group, nameof(EnableLogging), logger.Enabled);
        SetSettingIfPresent(group, nameof(MinimumLogLevel), logger.MinimumLevel);
        SetSettingIfPresent(group, nameof(MirrorToMeitouLog), logger.MirrorToHostLog);
        SetSettingIfPresent(group, nameof(LogCore), (mask & LogSegment.Core) != 0);
        SetSettingIfPresent(group, nameof(LogEconomy), (mask & LogSegment.Economy) != 0);
        SetSettingIfPresent(group, nameof(LogWar), (mask & LogSegment.War) != 0);
        SetSettingIfPresent(group, nameof(LogStrategicAi), (mask & LogSegment.StrategicAi) != 0);
        SetSettingIfPresent(group, nameof(LogDiplomacy), (mask & LogSegment.Diplomacy) != 0);
        SetSettingIfPresent(group, nameof(LogSaveLoad), (mask & LogSegment.SaveLoad) != 0);
        SetSettingIfPresent(group, nameof(LogBridge), (mask & LogSegment.Bridge) != 0);
        SetSettingIfPresent(group, nameof(LogCommands), (mask & LogSegment.Commands) != 0);
        SetSettingIfPresent(group, nameof(LogDialogue), (mask & LogSegment.Dialogue) != 0);
        SetSettingIfPresent(group, nameof(LogUi), (mask & LogSegment.Ui) != 0);
    }

    private static void SetSettingIfPresent(ModSettingsGroup group, string propertyName, object value)
    {
        foreach (var setting in group.Settings)
        {
            if (string.Equals(setting.Key, propertyName, StringComparison.Ordinal))
            {
                setting.Set(value);
                return;
            }
        }
    }
}
