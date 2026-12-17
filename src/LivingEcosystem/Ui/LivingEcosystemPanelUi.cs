using System.Numerics;
using LivingEcosystem.Snapshots;
using Meitou.Data.Ui;
using Meitou.Modding;

namespace LivingEcosystem.Ui;

/// <summary>
/// Layer 3 (MeitouUi Native HUD & Panel — API 7+):
/// - Adds a clickable "Territories" toggle button directly on the World Map (M) toolbar.
/// - Adds a "WORLD" nav button on the main HUD Command Dock to open/close the Geopolitics & City Status panel.
/// - Adds an auto-location Utility Pill when the player arrives at a town (clicking opens that town's full status).
/// - Renders the draggable native panel with City Status (Owner, Vassalage, Tribute/Taxes, Wars, Garrison, Prices),
///   All Towns list, and Factions & Wars overview.
/// </summary>
public sealed class LivingEcosystemPanelUi
{
    public const string PanelId = "living_ecosystem_panel";
    private const float TownProximityRadius = 2000f;

    private static readonly Vector4 ColourGood = new(0.32f, 0.88f, 0.48f, 1.0f);
    private static readonly Vector4 ColourWarn = new(1.00f, 0.72f, 0.22f, 1.0f);
    private static readonly Vector4 ColourBad = new(1.00f, 0.30f, 0.28f, 1.0f);
    private static readonly Vector4 ColourMuted = new(0.70f, 0.66f, 0.58f, 1.0f);
    private static readonly Vector4 ColourAccent = new(0.95f, 0.86f, 0.62f, 1.0f);

    private readonly ModContext _context;
    private readonly LivingEcosystemUiPreferences _uiPrefs;
    private readonly Action<bool> _persistTerritorySetting;

    private int _activeTab; // 0 = City Status, 1 = All Towns, 2 = Factions & Wars
    private string? _selectedTownId;
    private bool _pinnedSelection; // true when player explicitly clicked a town in All Towns

    public LivingEcosystemPanelUi(
        ModContext context,
        LivingEcosystemUiPreferences uiPrefs,
        Action<bool> persistTerritorySetting)
    {
        _context = context;
        _uiPrefs = uiPrefs;
        _persistTerritorySetting = persistTerritorySetting;
    }

    public void Register()
    {
        var ui = _context.MeitouUi;

        // 1. World Map (M) toolbar toggle button for Colored Faction Territories
        ui.AddOverviewTabButton(
            MeitouOverviewTab.Map,
            "le_territory_toggle",
            "Territories",
            isActive: _ => _uiPrefs.EnableTerritoryOverlay,
            onClick: _ => ToggleTerritories(),
            tooltip: "Toggle colored faction territory areas on the world map (Orange=Holy Nation, Blue=Shek, Gold=UC, etc.).",
            order: 10);

        // 2. World Map (M) toolbar button to open the Geopolitics & City Status Panel
        ui.AddOverviewTabButton(
            MeitouOverviewTab.Map,
            "le_open_panel_map",
            "World Status",
            isActive: _ => _context.Interface.IsWindowOpen(PanelId),
            onClick: _ => TogglePanel(),
            tooltip: "Open/Close LivingEcosystem City & Faction Status panel.",
            order: 20);

        // 2b. World Map (M) toolbar cheat button to reveal all towns on the map
        ui.AddOverviewTabButton(
            MeitouOverviewTab.Map,
            "le_reveal_map_btn",
            "Reveal Map",
            isActive: _ => false,
            onClick: _ =>
            {
                _context.Enqueue(new Commands.RevealAllTownsCommand { Tick = _context.Tick });
            },
            tooltip: "Cheat: Reveal & explore all towns on the World Map so you can see all cities and territories.",
            order: 30);

        // 3. Main HUD Command Dock Nav Button
        ui.AddNavButton(
            "le_world_nav",
            "WORLD",
            isActive: _ => _context.Interface.IsWindowOpen(PanelId),
            onClick: _ => TogglePanel(),
            tooltip: "LivingEcosystem: Open City Status, Vassalage, Taxes, Wars & Territory controls.");

        // 4. Auto-Location Utility Pill when standing in/near a monitored town
        ui.AddUtilityPill("le_town_pill", order: 15, draw: (ctx, canvas, area) =>
        {
            var snap = ctx.Snapshot?.Extra<EcosystemSnapshot>();
            if (snap is null || ctx.Lead is null) return;

            var pos = ctx.Lead.Position;
            var nearTown = snap.FindNearestTown(pos.X, pos.Z, TownProximityRadius);
            if (nearTown is null) return;

            var ownerFac = snap.FindFaction(nearTown.OwnerFactionId);
            bool atWar = ownerFac is not null && ownerFac.ActiveWars > 0;
            bool isVassal = ownerFac is not null && !string.IsNullOrEmpty(ownerFac.OverlordFactionId);
            string tag = nearTown.IsUnderSiege
                ? "SIEGE"
                : isVassal
                    ? $"Vassal: {ownerFac!.OverlordName}"
                    : atWar
                        ? "AT WAR"
                        : nearTown.OwnerName;

            string label = $"{nearTown.Name} [{tag}]";
            if (canvas.Button("le_pill_btn", area, label, selected: _context.Interface.IsWindowOpen(PanelId), danger: nearTown.IsUnderSiege, disabled: false,
                tooltip: $"Click to inspect {nearTown.Name} (Owner: {nearTown.OwnerName}, Food: {nearTown.FoodPriceMult:F2}x)"))
            {
                _selectedTownId = nearTown.TownId;
                _pinnedSelection = false;
                _activeTab = 0;
                if (!_context.Interface.IsWindowOpen(PanelId))
                {
                    _context.Interface.OpenWindow(PanelId);
                }
            }
        });

        // 5. Standalone Draggable Native Panel
        // IMPORTANT: ModInterface.OpenWindow(PanelId) passes ModObjects.WindowScreen(modId, PanelId) = "mod:<modId>:<id>"
        // into ModHudHost.OpenPanel(), so we register under that exact prefixed key so OpenWindow/CloseWindow/IsWindowOpen match!
        string screenKey = $"mod:{_context.Id}:{PanelId}";
        ui.AddPanel(
            screenKey,
            new MeitouPanelOptions(
                Title: "Living Ecosystem — Geopolitics & City Status",
                Width: 460f,
                Height: 540f,
                Draggable: true,
                Closable: true,
                HoldPause: false),
            draw: DrawPanel);
    }

    private void ToggleTerritories()
    {
        bool next = !_uiPrefs.EnableTerritoryOverlay;
        _uiPrefs.EnableTerritoryOverlay = next;
        _persistTerritorySetting(next);
    }

    private void TogglePanel()
    {
        if (_context.Interface.IsWindowOpen(PanelId))
            _context.Interface.CloseWindow(PanelId);
        else
            _context.Interface.OpenWindow(PanelId);
    }

    private void DrawPanel(MeitouHudContext ctx, IMeitouCanvas ui, UiRect body)
    {
        var snap = ctx.Snapshot?.Extra<EcosystemSnapshot>();
        if (snap is null)
        {
            ui.Text("LivingEcosystem simulation initializing...", body.X + 12f, body.Y + 16f, 14f, ColourMuted, false);
            return;
        }

        float pad = 10f;
        float x = body.X + pad;
        float y = body.Y + 8f;
        float w = body.Width - pad * 2f;

        // Top tab bar + territory toggle
        float tabW = 98f;
        float gap = 6f;
        if (ui.Button("le_tab_city", new UiRect(x, y, tabW, 26f), "City Status", _activeTab == 0, false, false, "Inspect current or selected city"))
            _activeTab = 0;
        if (ui.Button("le_tab_towns", new UiRect(x + tabW + gap, y, tabW, 26f), "All Towns", _activeTab == 1, false, false, "Browse all towns"))
            _activeTab = 1;
        if (ui.Button("le_tab_factions", new UiRect(x + (tabW + gap) * 2f, y, tabW + 14f, 26f), "Factions", _activeTab == 2, false, false, "Inspect factions, wars & vassals"))
            _activeTab = 2;

        float toggleX = x + (tabW + gap) * 3f + 16f;
        float toggleW = Math.Max(80f, x + w - toggleX);
        string terrLabel = _uiPrefs.EnableTerritoryOverlay ? "Map: ON" : "Map: OFF";
        if (ui.StanceToggle("le_panel_terr_toggle", new UiRect(toggleX, y, toggleW, 26f), terrLabel, _uiPrefs.EnableTerritoryOverlay, false,
            "Toggle colored faction territory areas on the World Map (M)"))
        {
            ToggleTerritories();
        }

        y += 34f;
        ui.Rule(x, y, w, soft: true);
        y += 8f;

        // Compact global header line + quick Reveal Full Map cheat button
        ui.Text($"Tick #{snap.StrategicTick} | Towns: {snap.Towns.Count} | Armies: {snap.ActiveArmies.Count} | Caravans: {snap.Caravans.Count}",
            x, y + 3f, 11f, ColourMuted, false);
        if (ui.PaperButton("le_panel_reveal_all", new UiRect(x + w - 92f, y - 2f, 92f, 22f), "Reveal Map", false,
            "Cheat: Reveal ALL towns, outposts, ruins, mines, labs, camps & nests on the World Map"))
        {
            _context.Enqueue(new Commands.RevealAllTownsCommand { Tick = _context.Tick });
        }
        y += 24f;

        var contentRect = new UiRect(x, y, w, Math.Max(100f, body.Y + body.Height - y - pad));
        switch (_activeTab)
        {
            case 0:
                DrawCityStatusTab(ctx, ui, snap, contentRect);
                break;
            case 1:
                DrawAllTownsTab(ui, snap, contentRect);
                break;
            default:
                DrawFactionsTab(ui, snap, contentRect);
                break;
        }
    }

    private void DrawCityStatusTab(MeitouHudContext ctx, IMeitouCanvas ui, EcosystemSnapshot snap, UiRect area)
    {
        // Auto-detect nearest town when player moves near one (unless user pinned another town)
        TownSnapshotView? nearTown = null;
        if (ctx.Lead is not null)
        {
            nearTown = snap.FindNearestTown(ctx.Lead.Position.X, ctx.Lead.Position.Z, TownProximityRadius);
        }

        TownSnapshotView? town = null;
        if (!_pinnedSelection && nearTown is not null)
        {
            town = nearTown;
            _selectedTownId = nearTown.TownId;
        }
        else if (!string.IsNullOrEmpty(_selectedTownId))
        {
            town = snap.FindTown(_selectedTownId);
        }

        town ??= nearTown ?? (snap.Towns.Count > 0 ? snap.Towns[0] : null);
        if (town is null)
        {
            ui.Text("No towns available.", area.X + 8f, area.Y + 8f, 13f, ColourMuted, false);
            return;
        }

        var ownerFac = snap.FindFaction(town.OwnerFactionId);
        var ownerCol = FactionPalette.GetSolidColour(town.OwnerFactionId);

        float scroll = ui.BeginScrollWell("le_city_scroll", area, 470f);
        float x = area.X + 10f;
        float w = area.Width - 20f;
        float y = area.Y + 8f - scroll;

        // City Header
        string locationBadge = (nearTown is not null && nearTown.TownId == town.TownId) ? "  (YOU ARE HERE)" : "";
        ui.Text($"{town.Name}{(town.IsCapital ? " [CAPITAL]" : "")}{locationBadge}", x, y, 16f, ColourAccent, true);
        y += 24f;

        if (_pinnedSelection && nearTown is not null && nearTown.TownId != town.TownId)
        {
            if (ui.PaperButton("le_jump_here", new UiRect(x, y, 210f, 22f), $"Jump to current: {nearTown.Name}", false, "Focus the city your squad is currently in"))
            {
                _selectedTownId = nearTown.TownId;
                _pinnedSelection = false;
            }
            y += 28f;
        }

        // Sovereignty & Ownership
        ui.KeyValue(new UiRect(x, y, w, 20f), "Controlling Faction", town.OwnerName, ownerCol, 13f, null);
        y += 22f;
        bool foreignOcc = !string.Equals(town.OwnerFactionId, town.OriginalCultureFactionId, StringComparison.Ordinal);
        ui.KeyValue(new UiRect(x, y, w, 20f), "Original Culture",
            foreignOcc ? $"{town.OriginalCultureName} (Occupied)" : town.OriginalCultureName,
            foreignOcc ? ColourWarn : ColourMuted, 13f, null);
        y += 24f;

        ui.Rule(x, y, w, soft: true);
        y += 8f;

        // Vassalage & Taxes / Tribute
        ui.Text("VASSALAGE & TRIBUTE", x, y, 12f, ColourAccent, true);
        y += 18f;

        bool isVassal = ownerFac is not null && !string.IsNullOrEmpty(ownerFac.OverlordFactionId);
        if (isVassal && ownerFac is not null)
        {
            ui.KeyValue(new UiRect(x, y, w, 20f), "Subordinated To", ownerFac.OverlordName ?? ownerFac.OverlordFactionId!, ColourWarn, 13f, null);
            y += 22f;

            string taxStatus = ownerFac.TaxReliefActive ? "Tax Relief Active (0% Tribute)" : "Paying Tribute to Overlord";
            ui.KeyValue(new UiRect(x, y, w, 20f), "Tax / Tribute", taxStatus, ownerFac.TaxReliefActive ? ColourGood : ColourWarn, 13f, null);
            y += 22f;

            string controls = $"Trust {ownerFac.TrustWithOverlord:F0}%"
                + (ownerFac.HostagesHeld ? " | Hostages" : "")
                + (ownerFac.GarrisonedByOverlord ? " | Garrisoned" : "")
                + (ownerFac.IsFalseSubmission ? " | Plotting!" : "");
            ui.KeyValue(new UiRect(x, y, w, 20f), "Loyalty & Control", controls, ownerFac.IsFalseSubmission ? ColourBad : ColourMuted, 12f, null);
            y += 24f;
        }
        else
        {
            ui.KeyValue(new UiRect(x, y, w, 20f), "Subordination", "Independent Sovereign", ColourGood, 13f, null);
            y += 22f;
            ui.KeyValue(new UiRect(x, y, w, 20f), "Tax / Tribute", "None (Not paying tribute)", ColourMuted, 13f, null);
            y += 24f;
        }

        ui.Rule(x, y, w, soft: true);
        y += 8f;

        // War & Military Status
        ui.Text("WAR & SECURITY", x, y, 12f, ColourAccent, true);
        y += 18f;

        bool atWar = ownerFac is not null && ownerFac.ActiveWars > 0;
        ui.KeyValue(new UiRect(x, y, w, 20f), "War Status",
            atWar ? $"AT WAR ({ownerFac!.ActiveWars}): {ownerFac.ActiveWarNames}" : "At Peace",
            atWar ? ColourBad : ColourGood, 13f, null);
        y += 22f;

        string cityState = town.IsRazed ? "RAZED RUIN"
            : town.IsUnderSiege ? "UNDER SIEGE"
            : town.Unrest >= 50.0 ? "HIGH UNREST"
            : "STABLE";
        ui.KeyValue(new UiRect(x, y, w, 20f), "City State", cityState,
            (town.IsRazed || town.IsUnderSiege) ? ColourBad : town.Unrest >= 50.0 ? ColourWarn : ColourGood, 13f, null);
        y += 22f;

        ui.KeyValue(new UiRect(x, y, w, 20f), "Garrison",
            $"{town.GarrisonStrength} / {town.GarrisonMax}  ({town.EquipmentTier})",
            town.GarrisonStrength < town.GarrisonMax / 3 ? ColourBad : ColourGood, 13f, null);
        y += 20f;
        float garrisonFrac = town.GarrisonMax > 0 ? Math.Clamp((float)town.GarrisonStrength / town.GarrisonMax, 0f, 1f) : 0f;
        ui.ProgressBar("le_garrison_bar", new UiRect(x, y, w, 8f), garrisonFrac);
        y += 14f;

        ui.KeyValue(new UiRect(x, y, w, 20f), "Unrest", $"{town.Unrest:F0}%",
            town.Unrest >= 60.0 ? ColourBad : town.Unrest >= 25.0 ? ColourWarn : ColourGood, 13f, null);
        y += 20f;
        ui.ProgressBar("le_unrest_bar", new UiRect(x, y, w, 8f), Math.Clamp((float)(town.Unrest / 100.0), 0f, 1f));
        y += 16f;

        ui.Rule(x, y, w, soft: true);
        y += 8f;

        // Local Economy & Prices
        ui.Text("LOCAL ECONOMY & PRICES", x, y, 12f, ColourAccent, true);
        y += 18f;

        ui.KeyValue(new UiRect(x, y, w, 20f), "Food Price Multiplier",
            $"{town.FoodPriceMult:F2}x" + (town.FoodShortage ? " (SHORTAGE)" : ""),
            town.FoodShortage ? ColourBad : town.FoodPriceMult < 0.90 ? ColourGood : ColourMuted, 13f, null);
        y += 22f;

        ui.KeyValue(new UiRect(x, y, w, 20f), "Medical Price Multiplier",
            $"{town.MedPriceMult:F2}x" + (town.MedShortage ? " (SHORTAGE)" : ""),
            town.MedShortage ? ColourBad : town.MedPriceMult < 0.90 ? ColourGood : ColourMuted, 13f, null);
        y += 24f;

        // Incoming / Marching Armies targeting this town
        int incoming = 0;
        for (int i = 0; i < snap.ActiveArmies.Count; i++)
        {
            var army = snap.ActiveArmies[i];
            if (string.Equals(army.TargetTownId, town.TownId, StringComparison.Ordinal))
            {
                incoming++;
                ui.KeyValue(new UiRect(x, y, w, 20f), "Incoming Army",
                    $"{army.AttackerName} ({(army.Arrived ? "Assaulting" : "Marching")})", ColourBad, 12f, null);
                y += 20f;
            }
        }
        if (incoming == 0)
        {
            ui.KeyValue(new UiRect(x, y, w, 20f), "Incoming Armies", "None spotted", ColourMuted, 12f, null);
        }

        ui.EndScrollWell();
    }

    private void DrawAllTownsTab(IMeitouCanvas ui, EcosystemSnapshot snap, UiRect area)
    {
        float rowH = 32f;
        float contentH = Math.Max(area.Height, snap.Towns.Count * (rowH + 4f) + 12f);
        float scroll = ui.BeginScrollWell("le_towns_scroll", area, contentH);

        float x = area.X + 8f;
        float w = area.Width - 16f;
        float y = area.Y + 6f - scroll;

        for (int i = 0; i < snap.Towns.Count; i++)
        {
            var t = snap.Towns[i];
            string badge = t.IsRazed ? "RAZED" : t.IsUnderSiege ? "SIEGE" : (t.FoodShortage || t.MedShortage) ? "SHORTAGE" : "OK";
            string label = $"{t.Name}  —  {t.OwnerName}  [{badge} | Gar {t.GarrisonStrength}/{t.GarrisonMax}]";
            bool selected = string.Equals(_selectedTownId, t.TownId, StringComparison.Ordinal);

            if (ui.Button($"le_town_row_{i}", new UiRect(x, y, w, rowH), label, selected, danger: t.IsUnderSiege, disabled: false,
                tooltip: $"Click to inspect {t.Name} (Food {t.FoodPriceMult:F2}x, Med {t.MedPriceMult:F2}x, Unrest {t.Unrest:F0}%)"))
            {
                _selectedTownId = t.TownId;
                _pinnedSelection = true;
                _activeTab = 0;
            }
            y += rowH + 4f;
        }

        ui.EndScrollWell();
    }

    private void DrawFactionsTab(IMeitouCanvas ui, EcosystemSnapshot snap, UiRect area)
    {
        float rowH = 68f;
        float contentH = Math.Max(area.Height, snap.Factions.Count * (rowH + 6f) + 12f);
        float scroll = ui.BeginScrollWell("le_factions_scroll", area, contentH);

        float x = area.X + 8f;
        float w = area.Width - 16f;
        float y = area.Y + 6f - scroll;

        for (int i = 0; i < snap.Factions.Count; i++)
        {
            var f = snap.Factions[i];
            var card = new UiRect(x, y, w, rowH);
            ui.Well(card, 4f);

            var col = f.IsEradicated ? ColourMuted : FactionPalette.GetSolidColour(f.FactionId);
            string title = f.IsEradicated
                ? $"{f.Name} [ERADICATED]"
                : string.IsNullOrEmpty(f.OverlordFactionId)
                    ? f.Name
                    : $"{f.Name} (Vassal of {f.OverlordName ?? f.OverlordFactionId})";

            ui.Text(title, x + 8f, y + 6f, 13f, col, false);
            ui.Text($"Cats: {f.Cats:N0} | Sup: {f.Supplies:F0} | MP: {f.Manpower} | Desp: {f.DesperationIndex:F0}%",
                x + 8f, y + 25f, 11f, ColourMuted, false);
            ui.Text($"Wars: {f.ActiveWarNames}  |  Vassals: {f.VassalCount}",
                x + 8f, y + 43f, 11f, f.ActiveWars > 0 ? ColourBad : ColourGood, false);

            y += rowH + 6f;
        }

        ui.EndScrollWell();
    }
}
