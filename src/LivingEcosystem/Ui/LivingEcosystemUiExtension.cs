using System.Numerics;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Snapshots;
using Meitou.Game.Ui;

namespace LivingEcosystem.Ui;

/// <summary>
/// Layer 3 (UI & World Feedback): Exposes geopolitical map markers and tooltips
/// on the Overview World Map using cached immutable UiMapMarker[] arrays (fixes FPS-2: 0 bytes/frame!).
/// </summary>
public sealed class LivingEcosystemUiExtension : IUiExtension
{
    private static readonly Vector4 RazedTint = new(0.55f, 0.55f, 0.55f, 0.85f);
    private static readonly Vector4 SiegeTint = new(1.0f, 0.15f, 0.15f, 1.0f);
    private static readonly Vector4 ShortageTint = new(1.0f, 0.65f, 0.15f, 0.95f);
    private static readonly Vector4 StableTint = new(0.25f, 0.85f, 0.45f, 0.85f);

    private readonly EcosystemLogger _logger;
    private readonly LivingEcosystemUiPreferences _uiPrefs;

    // Host-thread render cache keyed by immutable EcosystemSnapshot reference (fixes FPS-2)
    private EcosystemSnapshot? _cachedSnap;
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
                if (!_uiPrefs.EnableMapMarkers)
                {
                    return Array.Empty<UiMapMarker>();
                }

                var snap = ctx.Snapshot.Extra<EcosystemSnapshot>();
                if (snap is null)
                {
                    return Array.Empty<UiMapMarker>();
                }

                // Fast path (99.9% of frames): snapshot reference unchanged -> 0 bytes allocated!
                if (ReferenceEquals(snap, _cachedSnap))
                {
                    return _cachedMarkers;
                }

                var towns = snap.Towns;
                var markers = towns.Count == 0 ? Array.Empty<UiMapMarker>() : new UiMapMarker[towns.Count];

                for (int i = 0; i < towns.Count; i++)
                {
                    var town = towns[i];
                    string group = town.IsRazed ? "Ruin" : town.IsUnderSiege ? "Camp" : "Town";
                    var tint = town.IsRazed
                        ? RazedTint
                        : town.IsUnderSiege
                            ? SiegeTint
                            : (town.FoodShortage || town.MedShortage)
                                ? ShortageTint
                                : StableTint;

                    string status = town.IsRazed
                        ? "RAZED RUIN"
                        : town.IsUnderSiege
                            ? "UNDER SIEGE"
                            : (town.FoodShortage || town.MedShortage)
                                ? "SHORTAGE"
                                : "STABLE";

                    string tooltip =
                        $"Owner\t{town.OwnerFactionId}\n" +
                        $"Status\t{status}\n" +
                        $"Garrison\t{town.GarrisonStrength}/{town.GarrisonMax} ({town.EquipmentTier})\n" +
                        $"Food Price\t{town.FoodPriceMult:F2}x\n" +
                        $"Med Price\t{town.MedPriceMult:F2}x\n" +
                        $"Unrest\t{town.Unrest:F0}%";

                    markers[i] = new UiMapMarker(
                        new Vector2(town.X, town.Z),
                        group,
                        tint,
                        $"{town.Name} [{status}]",
                        tooltip,
                        FromLevel: 0,
                        Scale: 0.9f);
                }

                _cachedSnap = snap;
                _cachedMarkers = markers;

                if (_lastLoggedMarkerTick != snap.StrategicTick && _logger.IsEnabled(LogSegment.Ui, LogLevel.Debug))
                {
                    _lastLoggedMarkerTick = snap.StrategicTick;
                    _logger.Debug(snap.StrategicTick, LogSegment.Ui, "AddMapMarkers",
                        "Rebuilt geopolitical map markers cache", $"Markers={markers.Length}");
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
