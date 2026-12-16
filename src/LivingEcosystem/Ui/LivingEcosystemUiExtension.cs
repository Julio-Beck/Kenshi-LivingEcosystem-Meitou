using System.Numerics;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Snapshots;
using Meitou.Game.Ui;

namespace LivingEcosystem.Ui;

/// <summary>
/// Layer 3 (UI & World Feedback): Exposes geopolitical map markers and tooltips
/// on the Overview World Map using the immutable EcosystemSnapshot and thread-safe UI prefs.
/// </summary>
public sealed class LivingEcosystemUiExtension : IUiExtension
{
    private readonly EcosystemLogger _logger;
    private readonly LivingEcosystemUiPreferences _uiPrefs;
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

                var markers = new List<UiMapMarker>(snap.Towns.Count);
                foreach (var town in snap.Towns)
                {
                    string group = town.IsRazed ? "Ruin" : town.IsUnderSiege ? "Camp" : "Town";
                    var tint = town.IsRazed
                        ? new Vector4(0.55f, 0.55f, 0.55f, 0.85f)
                        : town.IsUnderSiege
                            ? new Vector4(1.0f, 0.15f, 0.15f, 1.0f)
                            : (town.FoodShortage || town.MedShortage)
                                ? new Vector4(1.0f, 0.65f, 0.15f, 0.95f)
                                : new Vector4(0.25f, 0.85f, 0.45f, 0.85f);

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

                    markers.Add(new UiMapMarker(
                        new Vector2(town.X, town.Z),
                        group,
                        tint,
                        $"{town.Name} [{status}]",
                        tooltip,
                        FromLevel: 0,
                        Scale: 0.9f));
                }

                if (_lastLoggedMarkerTick != snap.StrategicTick)
                {
                    _lastLoggedMarkerTick = snap.StrategicTick;
                    _logger.Debug(snap.StrategicTick, LogSegment.Ui, "AddMapMarkers",
                        "Rendered geopolitical map markers", $"Markers={markers.Count}");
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
