using System.Numerics;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Snapshots;
using Meitou.Game.Ui;

namespace LivingEcosystem.Ui;

/// <summary>
/// Layer 3 (UI & World Feedback): Renders:
/// 1. Colored translucent Faction Territory Zones (icons/territory_disc.png) — Orange=Holy Nation, Blue=Shek, etc.
///    Dynamically expands/shrinks with garrison/capital power and toggles ON/OFF from the World Map tab or Settings.
/// 2. Geopolitical Town Markers with rich tooltips (Owner, Vassalage, Tribute/Taxes, Wars, Garrison, Prices, Unrest).
/// 3. Live Marching Army Markers showing physical attack squads en route to enemy towns.
/// Zero bytes allocated per frame on cache hit (fixes FPS-2).
/// </summary>
public sealed class LivingEcosystemUiExtension : IUiExtension
{
    private const string TerritoryDiscImage = "icons/territory_disc.png";

    private static readonly Vector4 RazedTint = new(0.55f, 0.55f, 0.55f, 0.85f);
    private static readonly Vector4 SiegeTint = new(1.0f, 0.15f, 0.15f, 1.0f);
    private static readonly Vector4 ShortageTint = new(1.0f, 0.65f, 0.15f, 0.95f);

    private readonly EcosystemLogger _logger;
    private readonly LivingEcosystemUiPreferences _uiPrefs;

    // Host-thread render cache keyed by (snap reference, zoom level, toggles) -> 0 bytes/frame!
    private EcosystemSnapshot? _cachedSnap;
    private int _cachedLevel = -1;
    private bool _cachedShowTerritories;
    private bool _cachedShowMarkers;
    private UiMapMarker[] _cachedMarkers = Array.Empty<UiMapMarker>();
    private ulong _lastLoggedMarkerTick = ulong.MaxValue;

    public string Id => "living_ecosystem_ui";

    public LivingEcosystemUiExtension(EcosystemLogger logger, LivingEcosystemUiPreferences uiPrefs)
    {
        _logger = logger;
        _uiPrefs = uiPrefs;
    }

    public void Register(UiRegistration registration)
    {
        registration.AddMapMarkers(ctx =>
        {
            try
            {
                bool showMarkers = _uiPrefs.EnableMapMarkers;
                bool showTerritories = _uiPrefs.EnableTerritoryOverlay;
                if (!showMarkers && !showTerritories)
                {
                    return Array.Empty<UiMapMarker>();
                }

                var snap = ctx.Snapshot.Extra<EcosystemSnapshot>();
                if (snap is null)
                {
                    return Array.Empty<UiMapMarker>();
                }

                int level = ctx.Level;

                // Fast path (99.9% of frames): snapshot + zoom + toggles unchanged -> 0 bytes allocated!
                if (ReferenceEquals(snap, _cachedSnap) &&
                    _cachedLevel == level &&
                    _cachedShowTerritories == showTerritories &&
                    _cachedShowMarkers == showMarkers)
                {
                    return _cachedMarkers;
                }

                var towns = snap.Towns;
                var armies = snap.ActiveArmies;
                int capacity = (showTerritories ? towns.Count : 0) + (showMarkers ? towns.Count + armies.Count : 0);
                var list = new List<UiMapMarker>(capacity);

                // Zoom scaling so territory discs grow smoothly as you zoom in
                float zoomScale = level switch
                {
                    0 => 3.8f,
                    1 => 6.2f,
                    _ => 9.5f
                };

                // 1. Colored Faction Territory Zones (drawn first so town pins sit cleanly on top)
                if (showTerritories)
                {
                    for (int i = 0; i < towns.Count; i++)
                    {
                        var town = towns[i];
                        if (town.IsRazed) continue;

                        float garrisonRatio = town.GarrisonMax > 0
                            ? Math.Clamp((float)town.GarrisonStrength / town.GarrisonMax, 0.25f, 1.0f)
                            : 0.5f;
                        float importance = (town.IsCapital ? 1.25f : 0.90f) * (0.70f + 0.30f * garrisonRatio);
                        float discScale = zoomScale * importance;

                        var territoryColour = FactionPalette.GetTerritoryColour(town.OwnerFactionId, alpha: 0.46f);

                        list.Add(new UiMapMarker(
                            new Vector2(town.X, town.Z),
                            Group: string.Empty,
                            territoryColour,
                            Label: string.Empty,
                            Tooltip: string.Empty,
                            FromLevel: 0,
                            Scale: discScale)
                        {
                            Image = TerritoryDiscImage
                        });
                    }
                }

                // 2. Geopolitical Town Markers & Rich Tooltips
                if (showMarkers)
                {
                    for (int i = 0; i < towns.Count; i++)
                    {
                        var town = towns[i];
                        var ownerFac = snap.FindFaction(town.OwnerFactionId);

                        string group = town.IsRazed ? "Ruin" : town.IsUnderSiege ? "Camp" : "Town";
                        var tint = town.IsRazed
                            ? RazedTint
                            : town.IsUnderSiege
                                ? SiegeTint
                                : (town.FoodShortage || town.MedShortage)
                                    ? ShortageTint
                                    : FactionPalette.GetSolidColour(town.OwnerFactionId);

                        string status = town.IsRazed
                            ? "RAZED RUIN"
                            : town.IsUnderSiege
                                ? "UNDER SIEGE"
                                : (town.FoodShortage || town.MedShortage)
                                    ? "SHORTAGE"
                                    : "STABLE";

                        string vassalLine = ownerFac is null || string.IsNullOrEmpty(ownerFac.OverlordFactionId)
                            ? "Independent"
                            : $"Vassal of {ownerFac.OverlordName ?? ownerFac.OverlordFactionId}";

                        string taxLine = ownerFac is null || string.IsNullOrEmpty(ownerFac.OverlordFactionId)
                            ? "None (Independent)"
                            : ownerFac.TaxReliefActive
                                ? "Tax Relief (0%)"
                                : "Paying Tribute";

                        string warLine = ownerFac is null || ownerFac.ActiveWars == 0
                            ? "Peace"
                            : ownerFac.ActiveWarNames;

                        string tooltip =
                            $"Owner\t{town.OwnerName}\n" +
                            $"Subordination\t{vassalLine}\n" +
                            $"Tribute/Tax\t{taxLine}\n" +
                            $"Wars\t{warLine}\n" +
                            $"Status\t{status}\n" +
                            $"Garrison\t{town.GarrisonStrength}/{town.GarrisonMax} ({town.EquipmentTier})\n" +
                            $"Food Price\t{town.FoodPriceMult:F2}x\n" +
                            $"Med Price\t{town.MedPriceMult:F2}x\n" +
                            $"Unrest\t{town.Unrest:F0}%";

                        list.Add(new UiMapMarker(
                            new Vector2(town.X, town.Z),
                            group,
                            tint,
                            $"{town.Name} [{town.OwnerName}]",
                            tooltip,
                            FromLevel: 1,
                            Scale: 0.9f));
                    }

                    // 3. Live Marching Attack Squads
                    for (int i = 0; i < armies.Count; i++)
                    {
                        var army = armies[i];
                        var colour = FactionPalette.GetSolidColour(army.AttackerFactionId);
                        string stateLabel = army.Arrived ? "Assaulting" : "Marching";
                        string tooltip =
                            $"Force\t{army.AttackerName} War Party\n" +
                            $"Target\t{army.TargetTownName}\n" +
                            $"Status\t{stateLabel}";

                        list.Add(new UiMapMarker(
                            new Vector2(army.X, army.Z),
                            "Movement",
                            colour,
                            $"{army.AttackerName} -> {army.TargetTownName}",
                            tooltip,
                            FromLevel: 0,
                            Scale: 0.95f));
                    }
                }

                var markers = list.Count == 0 ? Array.Empty<UiMapMarker>() : list.ToArray();
                _cachedSnap = snap;
                _cachedLevel = level;
                _cachedShowTerritories = showTerritories;
                _cachedShowMarkers = showMarkers;
                _cachedMarkers = markers;

                if (_lastLoggedMarkerTick != snap.StrategicTick && _logger.IsEnabled(LogSegment.Ui, LogLevel.Debug))
                {
                    _lastLoggedMarkerTick = snap.StrategicTick;
                    _logger.Debug(snap.StrategicTick, LogSegment.Ui, "AddMapMarkers",
                        "Rebuilt geopolitical map markers & territory overlay cache",
                        $"Markers={markers.Length}, Territories={showTerritories}, Armies={armies.Count}");
                }

                return markers;
            }
            catch (Exception ex)
            {
                _logger.Error(0, LogSegment.Ui, "AddMapMarkers", "Failed rendering geopolitical map markers", ex);
                return Array.Empty<UiMapMarker>();
            }
        });
    }
}
