using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SavePerspectiveRequest(
    [property: JsonRequired] Guid RequestId,
    Guid? Id,
    Guid? ExpectedVersion,
    [property: JsonRequired] JsonElement Definition,
    bool? Activate = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeletePerspectiveRequest(
    [property: JsonRequired] Guid RequestId,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] Guid ExpectedVersion);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectPerspectiveRequest(
    [property: JsonRequired] Guid RequestId,
    [property: JsonRequired] string SelectedKind,
    string? PresetCode,
    Guid? PerspectiveId);

public sealed record PerspectivePageSpec(string Id, string Label, string Group);
public sealed record ComposablePanelSpec(string Kind, string Label, string Group, bool SupportsChannels);
public sealed record PerspectiveEntry(string Kind, string? Id, string? Name, string? DockId = null);
public sealed record PerspectiveGroup(string Label, PerspectiveEntry[] Entries);
public sealed record PerspectiveLanding(string Kind, string? Target, string? Name, string? DockId = null);
public sealed record PerspectiveDockPanel(
    string PanelId,
    string Kind,
    string? Title,
    JsonElement Config,
    string? LinkChannel);
public sealed record PerspectiveDock(
    string Id,
    string Name,
    PerspectiveDockPanel[] Panels,
    JsonElement Arrangement);
public sealed record ParsedPerspectiveDefinition(
    string Name,
    string? BasePreset,
    string? SchedulingDesk,
    PerspectiveLanding Landing,
    PerspectiveGroup[] Groups,
    PerspectiveDock[] Docks);
public sealed record PerspectivePreset(
    string Code,
    string Name,
    string? SchedulingDesk,
    PerspectiveLanding? Landing,
    PerspectiveGroup[] Groups,
    PerspectiveDock[] Docks);
public sealed record UnavailablePerspectiveEntry(
    string Kind,
    string? Id,
    string? Name,
    string Label,
    string Reason);

// Account-owned sidebar perspectives and composed docks inside a single security.workspace (D79, D238, D545, D579).
// Structural navigation and panel composition only: never stores dates, closes, cutoffs, figures, or authority.
public static partial class Perspectives
{
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,39}\z")]
    private static partial Regex DockIdPattern();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z")]
    private static partial Regex CurveCodePattern();
    public const string Page = "perspectives";
    public const int Version = 1;
    public const int MaxPerspectives = 20;
    public const int MaxGroups = 8;
    public const int MaxEntriesPerGroup = 16;
    public const int MaxNameLength = 60;
    public const int MaxGroupLabelLength = 40;
    public const int MaxDocks = 8;
    public const int MaxPanelsPerDock = 6;
    public const int MaxDockIdLength = 40;
    public const int MaxPanelTitleLength = 40;
    public const int MaxDockDepth = 3;
    public const double MinSplitRatio = 0.05;
    public const double MaxSplitRatio = 0.95;
    public const int MaxScopeIdsPerPanel = 64;
    public const int MaxScopeIdsPerDock = 128;
    public const int MaxBytes = 24000;

    private const string ReviewNote =
        "Perspectives only organize sidebar navigation, landing views, composed multi-pane docks, and selection channels. Permissions, market close, knowledge cutoff, and pricing policies are not changed.";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
    };

    private sealed record PageRegistration(string Id, string Label, string Group, Func<HashSet<string>, bool> Allowed);
    private sealed record ComposablePanelRegistration(
        string Kind,
        string Label,
        string Group,
        bool SupportsChannels,
        Func<HashSet<string>, bool> Allowed);
    private sealed record PresetDockPanelSpec(
        string PanelId,
        string Kind,
        string? Title,
        object Config,
        string? LinkChannel);
    private sealed record PresetDockSpec(
        string Id,
        string Name,
        PresetDockPanelSpec[] Panels);
    private sealed record PresetSpec(
        string Code,
        string Name,
        string? SchedulingDesk,
        Func<HashSet<string>, bool> Offered,
        string[] LandingPriority,
        (string Label, string[] Pages)[] Groups,
        PresetDockSpec? Dock = null);

    private static readonly string[] AiPermissions =
        ["ReadModelUsage", "ManageModelProviders", "ManageAgents", "ManageAssistantPrompts"];

    private static readonly Dictionary<string, string> DeskLabels = new(StringComparer.Ordinal)
    {
        ["gas"] = "Gas",
        ["power"] = "Power",
        ["crude"] = "Crude",
        ["lng"] = "LNG",
    };

    private static readonly Dictionary<string, string> LinkChannelLabels = new(StringComparer.Ordinal)
    {
        ["a"] = "Channel A",
        ["b"] = "Channel B",
        ["c"] = "Channel C",
        ["d"] = "Channel D",
    };

    private static bool All(HashSet<string> held, params string[] needed) => needed.All(held.Contains);

    // Every registered composable panel kind matches an exact assistant.prompt_panel_scopes row (0528, D562)
    // and PageReports.Pages entry so multi-panel prompt pinning and per-panel tool dispatch work without dual maps.
    private static readonly ComposablePanelRegistration[] RegisteredComposablePanels =
    [
        new("blotter", "Positions & trades", "Trading", true, h => All(h, "ReadMarketData", "ReadTrades")),
        new("curves", "Forward curves & prices", "Markets", true, h => All(h, "ReadMarketData")),
        new("iso_auctions", "ISO LMPs & auctions", "Markets", true, h => All(h, "ReadMarketData")),
        new("risk_jobs", "Risk reports & runs", "Risk", true, h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("jobs", "Jobs & activity", "Operations", false, h => h.Count > 0),
        new("parties", "Entities & counterparties", "Reference", true, h => All(h, "ReadMarketData", "ReadTradeParties")),
    ];

    private static readonly Dictionary<string, ComposablePanelRegistration> ComposablePanelsByKind =
        RegisteredComposablePanels.ToDictionary(p => p.Kind, StringComparer.Ordinal);

    // Matches web/src/navigation-groups.ts, web/src/facilities-views.ts, and web/src/agent-settings.ts exactly.
    private static readonly PageRegistration[] RegisteredPages =
    [
        new("dashboard", "Dashboard", "Overview", h => All(h, "ReadMarketData")),
        new("new-trade", "New trade", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("futures", "Blotter", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("options", "Options", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("lifecycle", "Lifecycle", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("physical-power", "Operating facilities", "Trading", h => All(h, "ReadMarketData", "ReadPhysical")),
        new("market", "Curves & prices", "Markets", h => All(h, "ReadMarketData")),
        new("fx-markets", "FX markets", "Markets", h => All(h, "ReadMarketData")),
        new("iso-auctions", "ISO LMPs & auctions", "Markets", h => All(h, "ReadMarketData")),
        new("delivery", "Delivery prices", "Markets", h => All(h, "ReadMarketData")),
        new("interval-series", "Interval data", "Markets", h => All(h, "ReadMarketData")),
        new("exchange-intake", "Exchange intake", "Markets", h => All(h, "ReadMarketData")),
        new("curve-marks", "Volatility & correlation", "Markets", h => All(h, "ReadMarketData")),
        new("vol-surfaces", "Vol surfaces", "Markets", h => All(h, "ReadMarketData", "ReadTrades")),
        new("risk", "Reports", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-pnl", "P&L explain", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-scenarios", "Scenarios & Greeks", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-var", "VaR / ES", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("margin", "Margin", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-runs", "Run history", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("facilities-position", "Gas day position", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades", "ReadGasOperations")),
        new("physical-operations", "Trade deliveries", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("facilities-transport", "Nominations & transport", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades", "ReadGasOperations")),
        new("facilities", "Storage & allocations", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("facilities-crude", "Receipts & dispatches", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("rec-inventory", "REC inventory", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("settlement-statements", "Statements", "Settlements", h => All(h, "ReadMarketData", "ReadTrades", "ReadTradeParties", "ReadSettlementStatements")),
        new("settlement-documents", "Documents", "Settlements", h => All(h, "ReadMarketData", "ReadTrades", "ReadTradeParties", "ReadSettlementStatements")),
        new("reference", "Reference Data", "Reference Data", h => All(h, "ReadMarketData")),
        new("end-of-day", "End of day", "Administration", h => All(h, "ReadJobs", "ReadMarketData")),
        new("jobs", "Jobs", "Administration", h => h.Count > 0),
        new("admin", "Users & access", "Administration", h => All(h, "ManageAccess")),
        new("ai", "AI", "Administration", h => AiPermissions.Any(h.Contains)),
    ];

    private static readonly Dictionary<string, PageRegistration> PagesById =
        RegisteredPages.ToDictionary(p => p.Id, StringComparer.Ordinal);

    private static object DefaultBlotterConfig() =>
        new { blotterView = (string?)null, mode = "trades", bookIds = Array.Empty<Guid>(), portfolioIds = Array.Empty<Guid>() };

    private static object DefaultCurvesConfig() =>
        new { curve = (string?)null, tab = "prices" };

    private static object DefaultIsoAuctionsConfig() =>
        new { isoMarket = (string?)null, view = "lmp" };

    private static object DefaultRiskJobsConfig() =>
        new { view = "run_history" };

    private static readonly PresetSpec[] CuratedPresets =
    [
        new(
            "power",
            "Power & ISO",
            "power",
            h => All(h, "ReadMarketData"),
            ["physical-power", "futures", "iso-auctions", "delivery", "market"],
            [
                ("Trading", ["physical-power", "new-trade", "futures", "options", "lifecycle"]),
                ("Markets", ["iso-auctions", "delivery", "interval-series", "market", "vol-surfaces"]),
                ("Scheduling", ["rec-inventory"]),
                ("Risk", ["risk", "risk-scenarios", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ],
            new("power-desk", "Power & ISO Desk", [
                new("positions", "blotter", "Positions", DefaultBlotterConfig(), "a"),
                new("curves", "curves", "Forward curves", DefaultCurvesConfig(), "a"),
                new("iso", "iso_auctions", "ISO LMPs & auctions", DefaultIsoAuctionsConfig(), "b"),
            ])),
        new(
            "gas",
            "Gas",
            "gas",
            h => All(h, "ReadMarketData", "ReadTrades"),
            ["facilities-position", "physical-operations", "futures", "market"],
            [
                ("Scheduling", ["facilities-position", "physical-operations", "facilities-transport", "facilities"]),
                ("Trading", ["new-trade", "futures", "options", "lifecycle"]),
                ("Markets", ["market", "curve-marks", "vol-surfaces"]),
                ("Risk", ["risk", "risk-pnl", "risk-scenarios", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ],
            new("gas-desk", "Gas Desk", [
                new("positions", "blotter", "Positions", DefaultBlotterConfig(), "a"),
                new("curves", "curves", "Forward curves", DefaultCurvesConfig(), "a"),
                new("risk", "risk_jobs", "Risk runs", DefaultRiskJobsConfig(), "a"),
            ])),
        new(
            "crude",
            "Crude",
            "crude",
            h => All(h, "ReadMarketData", "ReadTrades"),
            ["physical-operations", "facilities-crude", "futures", "market"],
            [
                ("Scheduling", ["physical-operations", "facilities-crude"]),
                ("Trading", ["new-trade", "futures", "options", "lifecycle"]),
                ("Markets", ["market", "exchange-intake", "vol-surfaces"]),
                ("Risk", ["risk", "risk-pnl", "risk-scenarios", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ],
            new("crude-desk", "Crude Desk", [
                new("positions", "blotter", "Positions", DefaultBlotterConfig(), "a"),
                new("curves", "curves", "Forward curves", DefaultCurvesConfig(), "a"),
                new("risk", "risk_jobs", "Risk runs", DefaultRiskJobsConfig(), "a"),
            ])),
        new(
            "lng",
            "LNG",
            "lng",
            h => All(h, "ReadMarketData", "ReadTrades"),
            ["physical-operations", "futures", "market"],
            [
                ("Scheduling", ["physical-operations"]),
                ("Trading", ["new-trade", "futures", "lifecycle"]),
                ("Markets", ["market"]),
                ("Risk", ["risk", "risk-pnl", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ],
            new("lng-desk", "LNG Desk", [
                new("positions", "blotter", "Positions", DefaultBlotterConfig(), "a"),
                new("curves", "curves", "Forward curves", DefaultCurvesConfig(), "a"),
                new("risk", "risk_jobs", "Risk runs", DefaultRiskJobsConfig(), "a"),
            ])),
        new(
            "risk_settlements",
            "Risk & Settlements",
            null,
            h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")
                || All(h, "ReadMarketData", "ReadTrades", "ReadTradeParties", "ReadSettlementStatements"),
            ["risk", "settlement-statements", "dashboard", "futures"],
            [
                ("Overview", ["dashboard", "futures"]),
                ("Markets", ["fx-markets"]),
                ("Risk", ["risk", "risk-pnl", "risk-scenarios", "risk-var", "margin", "risk-runs"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Operations", ["end-of-day", "jobs"]),
            ],
            new("risk-desk", "Risk & Operations Desk", [
                new("risk", "risk_jobs", "Risk runs", DefaultRiskJobsConfig(), "a"),
                new("positions", "blotter", "Positions", DefaultBlotterConfig(), "a"),
                new("jobs", "jobs", "Jobs", new { }, null),
            ])),
    ];

    private static readonly Dictionary<string, string> PresetNames = new(StringComparer.Ordinal)
    {
        ["all"] = "All",
        ["power"] = "Power & ISO",
        ["gas"] = "Gas",
        ["crude"] = "Crude",
        ["lng"] = "LNG",
        ["risk_settlements"] = "Risk & Settlements",
    };

    private static readonly HashSet<string> ValidPresetCodes = new(PresetNames.Keys, StringComparer.Ordinal);

    private static readonly HashSet<string> ReservedNames = new(
        PresetNames.Keys.Concat(PresetNames.Values),
        StringComparer.OrdinalIgnoreCase);

    private static MarketDataException Invalid(string? detail = null) =>
        new("perspective_invalid", detail ?? "Supply a valid perspective definition. Dates, market closes, authority, and figures cannot be saved in a perspective.");

    private static MarketDataException Conflict() =>
        new("perspective_conflict", "This perspective changed. Reload perspectives before saving or deleting it.");

    private static MarketDataException NameConflict() =>
        new("perspective_name_conflict", "Another personal perspective already uses this name. Choose a distinct name.");

    private static MarketDataException RequestConflict() =>
        new("perspective_request_conflict", "This request id already carried a different perspective change. Reload before trying again.");

    private static MarketDataException Limit() =>
        new("perspective_limit", $"Keep at most {MaxPerspectives} personal perspectives per account.");

    private static int SafeUtf8ByteCount(string text)
    {
        try
        {
            return StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException)
        {
            throw Invalid();
        }
    }

    private static void EnsureValidText(string? text)
    {
        if (text is null) return;
        _ = SafeUtf8ByteCount(text);
    }

    private static void Exactly(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw Invalid();
        }
        if (seen.Count != names.Length) throw Invalid();
    }

    private static string RequiredText(JsonElement value, int maxLength, string field)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || text.Length > maxLength || text.Any(char.IsControl))
            throw Invalid($"Supply a trimmed {field} of 1 to {maxLength} printable characters.");
        EnsureValidText(text);
        return text;
    }

    public static PerspectivePageSpec[] AvailablePages(IEnumerable<string> permissions)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        return RegisteredPages
            .Where(p => p.Allowed(held))
            .Select(p => new PerspectivePageSpec(p.Id, p.Label, p.Group))
            .ToArray();
    }

    public static ComposablePanelSpec[] AvailableComposablePanels(IEnumerable<string> permissions)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        return RegisteredComposablePanels
            .Where(p => p.Allowed(held))
            .Select(p => new ComposablePanelSpec(p.Kind, p.Label, p.Group, p.SupportsChannels))
            .ToArray();
    }

    private static JsonElement BuildDefaultArrangement(string[] panelIds)
    {
        object layout = panelIds.Length switch
        {
            1 => new { kind = "group", tabs = panelIds, active = panelIds[0] },
            2 => new
            {
                kind = "split",
                direction = "row",
                ratio = 0.5,
                children = new object[]
                {
                    new { kind = "group", tabs = new[] { panelIds[0] }, active = panelIds[0] },
                    new { kind = "group", tabs = new[] { panelIds[1] }, active = panelIds[1] },
                }
            },
            _ => new
            {
                kind = "split",
                direction = "row",
                ratio = 0.55,
                children = new object[]
                {
                    new { kind = "group", tabs = new[] { panelIds[0] }, active = panelIds[0] },
                    new
                    {
                        kind = "split",
                        direction = "column",
                        ratio = 0.5,
                        children = new object[]
                        {
                            new { kind = "group", tabs = new[] { panelIds[1] }, active = panelIds[1] },
                            new { kind = "group", tabs = panelIds[2..], active = panelIds[2] },
                        }
                    }
                }
            }
        };
        return Serialize(new { layout, collapsed = Array.Empty<string>() });
    }

    private static PerspectiveDock? BuildPresetDock(PresetDockSpec? dockSpec, HashSet<string> held)
    {
        if (dockSpec is null) return null;
        var panels = dockSpec.Panels
            .Where(p => ComposablePanelsByKind.TryGetValue(p.Kind, out var reg) && reg.Allowed(held))
            .Select(p => new PerspectiveDockPanel(p.PanelId, p.Kind, p.Title, Serialize(p.Config), p.LinkChannel))
            .ToArray();
        if (panels.Length < 2) return null;
        var arrangement = BuildDefaultArrangement(panels.Select(p => p.PanelId).ToArray());
        return new PerspectiveDock(dockSpec.Id, dockSpec.Name, panels, arrangement);
    }

    public static PerspectivePreset[] BuiltInPresets(IEnumerable<string> permissions)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var available = RegisteredPages.Where(p => p.Allowed(held)).ToArray();
        if (available.Length == 0) return [];

        var allGroups = available
            .GroupBy(p => p.Group, StringComparer.Ordinal)
            .Select(g => new PerspectiveGroup(g.Key, g.Select(p => new PerspectiveEntry("page", p.Id, null)).ToArray()))
            .ToArray();
        var presets = new List<PerspectivePreset>
        {
            new("all", "All", null, null, allGroups, [])
        };

        var availableIds = available.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var spec in CuratedPresets)
        {
            if (!spec.Offered(held)) continue;
            var groups = spec.Groups
                .Select(g => new PerspectiveGroup(
                    g.Label,
                    g.Pages.Where(availableIds.Contains).Select(id => new PerspectiveEntry("page", id, null)).ToArray()))
                .Where(g => g.Entries.Length > 0)
                .ToList();
            if (groups.Count == 0) continue;
            var listed = groups.SelectMany(g => g.Entries).Select(e => e.Id!).ToHashSet(StringComparer.Ordinal);
            var landingTarget = spec.LandingPriority.FirstOrDefault(listed.Contains) ?? groups[0].Entries[0].Id!;
            var dock = BuildPresetDock(spec.Dock, held);
            PerspectiveDock[] docks = dock is null ? [] : [dock];
            if (dock is not null)
            {
                groups.Insert(0, new PerspectiveGroup("Composed desk", [new PerspectiveEntry("dock", null, null, dock.Id)]));
            }
            presets.Add(new(spec.Code, spec.Name, spec.SchedulingDesk, new("page", landingTarget, null), groups.ToArray(), docks));
        }
        return presets.ToArray();
    }

    private static string? OptionalText(JsonElement value, int maxLength, string field)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        return RequiredText(value, maxLength, field);
    }

    private static int ValidateUuidList(JsonElement value, int maxCount, string fieldLabel)
    {
        if (value.ValueKind != JsonValueKind.Array) throw Invalid($"Supply a valid {fieldLabel} list.");
        var count = value.GetArrayLength();
        if (count > maxCount) throw Invalid($"Include at most {maxCount} items in {fieldLabel}.");
        var seen = new HashSet<Guid>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || item.GetString() is not string text
                || !Guid.TryParseExact(text, "D", out var id)
                || id == Guid.Empty
                || !string.Equals(id.ToString("D"), text, StringComparison.Ordinal))
            {
                throw Invalid($"Every {fieldLabel} entry must be a canonical lowercase identifier.");
            }
            if (!seen.Add(id))
                throw Invalid($"Duplicate identifier in {fieldLabel}.");
        }
        return count;
    }

    private static int ValidatePanelConfig(string kind, JsonElement config, HashSet<string> blotterViews)
    {
        if (config.ValueKind != JsonValueKind.Object) throw Invalid("Every dock panel requires an explicit configuration.");
        switch (kind)
        {
            case "blotter":
                Exactly(config, "blotterView", "mode", "bookIds", "portfolioIds");
                var blotterView = OptionalText(config.GetProperty("blotterView"), MaxNameLength, "Blotter view name");
                if (blotterView is not null && !blotterViews.Contains(blotterView))
                    throw Invalid($"Saved Blotter view \"{blotterView}\" was not found.");
                var modeProp = config.GetProperty("mode");
                if (modeProp.ValueKind != JsonValueKind.String || modeProp.GetString() != "trades")
                    throw Invalid("Composed Positions panels currently support trade rows only.");
                var books = ValidateUuidList(config.GetProperty("bookIds"), MaxScopeIdsPerPanel, "book filter");
                var portfolios = ValidateUuidList(config.GetProperty("portfolioIds"), MaxScopeIdsPerPanel, "portfolio filter");
                return books + portfolios;

            case "curves":
                Exactly(config, "curve", "tab");
                var curveCode = OptionalText(config.GetProperty("curve"), 64, "curve code");
                if (curveCode is not null && !CurveCodePattern().IsMatch(curveCode))
                    throw Invalid("Curve code must start with a letter or digit and use only letters, digits, '.', '_', or '-'.");
                var tabProp = config.GetProperty("tab");
                if (tabProp.ValueKind != JsonValueKind.String || tabProp.GetString() is not ("prices" or "inputs"))
                    throw Invalid("Curves panel tab must be Prices or Inputs & observations.");
                return 0;

            case "iso_auctions":
                Exactly(config, "isoMarket", "view");
                _ = OptionalText(config.GetProperty("isoMarket"), 32, "ISO market code");
                var isoView = config.GetProperty("view");
                if (isoView.ValueKind != JsonValueKind.String || isoView.GetString() is not ("lmp" or "clearing"))
                    throw Invalid("ISO auctions panel view must be LMP prices or Auction clearing.");
                return 0;

            case "risk_jobs":
                Exactly(config, "view");
                var riskView = config.GetProperty("view");
                if (riskView.ValueKind != JsonValueKind.String || riskView.GetString() is not ("reports" or "run_history"))
                    throw Invalid("Risk panel view must be Reports or Run history.");
                return 0;

            case "jobs":
                Exactly(config);
                return 0;

            case "parties":
                Exactly(config, "kind");
                var partyKind = config.GetProperty("kind");
                if (partyKind.ValueKind != JsonValueKind.String || partyKind.GetString() is not ("counterparty" or "legal_entity"))
                    throw Invalid("Parties panel kind must be Counterparties or Legal entities.");
                return 0;

            default:
                throw Invalid("Unknown composable panel kind.");
        }
    }

    private static void ValidateDockLayoutNode(
        JsonElement node,
        int depth,
        HashSet<string> validPanels,
        HashSet<string> seenTabs,
        List<string> activeTabs)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("kind", out var kindProp) || kindProp.ValueKind != JsonValueKind.String)
            throw Invalid("Invalid dock arrangement node.");

        switch (kindProp.GetString())
        {
            case "group":
                Exactly(node, "kind", "tabs", "active");
                var tabsProp = node.GetProperty("tabs");
                if (tabsProp.ValueKind != JsonValueKind.Array || tabsProp.GetArrayLength() == 0)
                    throw Invalid("Every dock tab group must hold at least one panel.");
                var groupTabs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tab in tabsProp.EnumerateArray())
                {
                    if (tab.ValueKind != JsonValueKind.String) throw Invalid("Invalid panel tab reference.");
                    var panelId = tab.GetString()!;
                    if (!validPanels.Contains(panelId) || !seenTabs.Add(panelId))
                        throw Invalid("Every dock panel must appear exactly once in the dock arrangement.");
                    groupTabs.Add(panelId);
                }
                var activeProp = node.GetProperty("active");
                if (activeProp.ValueKind != JsonValueKind.String || !groupTabs.Contains(activeProp.GetString()!))
                    throw Invalid("Every dock tab group must name an active panel from its tabs.");
                activeTabs.Add(activeProp.GetString()!);
                break;

            case "split":
                if (depth >= MaxDockDepth)
                    throw Invalid($"Composed dock splits may nest at most {MaxDockDepth} levels deep.");
                Exactly(node, "kind", "direction", "ratio", "children");
                var dirProp = node.GetProperty("direction");
                if (dirProp.ValueKind != JsonValueKind.String || dirProp.GetString() is not ("row" or "column"))
                    throw Invalid("Dock split direction must be row or column.");
                var ratioProp = node.GetProperty("ratio");
                if (ratioProp.ValueKind != JsonValueKind.Number || !ratioProp.TryGetDouble(out var ratio)
                    || !double.IsFinite(ratio) || ratio < MinSplitRatio || ratio > MaxSplitRatio)
                    throw Invalid($"Dock split ratio must be between {MinSplitRatio:0.00} and {MaxSplitRatio:0.00}.");
                var childrenProp = node.GetProperty("children");
                if (childrenProp.ValueKind != JsonValueKind.Array || childrenProp.GetArrayLength() != 2)
                    throw Invalid("Every dock split must have exactly two children.");
                ValidateDockLayoutNode(childrenProp[0], depth + 1, validPanels, seenTabs, activeTabs);
                ValidateDockLayoutNode(childrenProp[1], depth + 1, validPanels, seenTabs, activeTabs);
                break;

            default:
                throw Invalid("Invalid dock arrangement node kind.");
        }
    }

    private static void ValidateDockArrangement(JsonElement arrangement, HashSet<string> panelIds)
    {
        Exactly(arrangement, "layout", "collapsed");
        var seenTabs = new HashSet<string>(StringComparer.Ordinal);
        var activeTabs = new List<string>();
        ValidateDockLayoutNode(arrangement.GetProperty("layout"), 0, panelIds, seenTabs, activeTabs);
        if (seenTabs.Count != panelIds.Count)
            throw Invalid("Every dock panel must appear exactly once in the dock arrangement.");

        var collapsedProp = arrangement.GetProperty("collapsed");
        if (collapsedProp.ValueKind != JsonValueKind.Array)
            throw Invalid("Dock collapsed list must be an array.");
        var collapsedSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in collapsedProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw Invalid("Invalid collapsed panel reference.");
            var panelId = item.GetString()!;
            if (!panelIds.Contains(panelId) || !collapsedSet.Add(panelId))
                throw Invalid("Collapsed panels must name distinct panels in this dock.");
        }
        if (!activeTabs.Any(t => !collapsedSet.Contains(t)))
            throw Invalid("At least one active panel group in a composed dock must remain expanded.");
    }

    private static PerspectiveDock ValidateDock(
        JsonElement dockElement,
        HashSet<string> held,
        HashSet<string> blotterViews,
        HashSet<string> seenDockIds,
        HashSet<string> seenDockNames)
    {
        Exactly(dockElement, "id", "name", "panels", "arrangement");
        var idProp = dockElement.GetProperty("id");
        if (idProp.ValueKind != JsonValueKind.String) throw Invalid("Supply a valid dock id.");
        var dockId = idProp.GetString()!;
        EnsureValidText(dockId);
        if (!DockIdPattern().IsMatch(dockId))
            throw Invalid($"Dock id must be 1 to {MaxDockIdLength} lowercase letters, digits, or hyphens.");
        if (!seenDockIds.Add(dockId))
            throw Invalid("Composed dock ids must be distinct.");

        var dockName = RequiredText(dockElement.GetProperty("name"), MaxNameLength, "dock name");
        if (!seenDockNames.Add(dockName))
            throw Invalid("Composed dock names must be distinct.");

        var panelsElement = dockElement.GetProperty("panels");
        if (panelsElement.ValueKind != JsonValueKind.Array)
            throw Invalid("A composed dock requires a panels array.");
        var panelCount = panelsElement.GetArrayLength();
        if (panelCount is < 1 or > MaxPanelsPerDock)
            throw Invalid($"Each composed dock must include between 1 and {MaxPanelsPerDock} panels.");

        var seenPanelIds = new HashSet<string>(StringComparer.Ordinal);
        var parsedPanels = new List<PerspectiveDockPanel>(panelCount);
        var totalScopeIds = 0;
        foreach (var panelElement in panelsElement.EnumerateArray())
        {
            Exactly(panelElement, "panelId", "kind", "title", "config", "linkChannel");
            var panelIdProp = panelElement.GetProperty("panelId");
            if (panelIdProp.ValueKind != JsonValueKind.String) throw Invalid("Supply a valid panel identifier.");
            var panelId = panelIdProp.GetString()!;
            EnsureValidText(panelId);
            if (!PageReports.PanelIdPattern().IsMatch(panelId))
                throw Invalid("Panel identifier must start with a letter or digit and use only letters, digits, '.', '_', or '-'.");
            if (!seenPanelIds.Add(panelId))
                throw Invalid("Panel identifiers inside a composed dock must be distinct.");

            var kindProp = panelElement.GetProperty("kind");
            if (kindProp.ValueKind != JsonValueKind.String) throw Invalid("Supply a registered composable panel kind.");
            var kind = kindProp.GetString()!;
            if (!ComposablePanelsByKind.TryGetValue(kind, out var registration))
                throw Invalid("Every dock panel must name a registered composable panel kind.");
            if (!registration.Allowed(held))
                throw Invalid($"Your current permissions do not allow adding the {registration.Label} panel.");

            var title = OptionalText(panelElement.GetProperty("title"), MaxPanelTitleLength, "panel title");

            string? linkChannel = null;
            var channelProp = panelElement.GetProperty("linkChannel");
            if (channelProp.ValueKind != JsonValueKind.Null)
            {
                if (channelProp.ValueKind != JsonValueKind.String || channelProp.GetString() is not string ch || !LinkChannelLabels.ContainsKey(ch))
                    throw Invalid("Selection channel must be unlinked or one of Channel A through Channel D.");
                if (!registration.SupportsChannels)
                    throw Invalid($"The {registration.Label} panel does not support linked selection channels.");
                linkChannel = ch;
            }

            var configElement = panelElement.GetProperty("config");
            totalScopeIds += ValidatePanelConfig(kind, configElement, blotterViews);
            if (totalScopeIds > MaxScopeIdsPerDock)
                throw Invalid($"Include at most {MaxScopeIdsPerDock} total book and portfolio filters across panels in one composed dock.");

            parsedPanels.Add(new(panelId, kind, title, configElement.Clone(), linkChannel));
        }

        var arrangementElement = dockElement.GetProperty("arrangement");
        ValidateDockArrangement(arrangementElement, seenPanelIds);
        return new(dockId, dockName, parsedPanels.ToArray(), arrangementElement.Clone());
    }

    public static ParsedPerspectiveDefinition ValidateDefinition(
        JsonElement definition,
        IEnumerable<string> permissions,
        IEnumerable<string> blotterViews)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var views = blotterViews.ToHashSet(StringComparer.Ordinal);
        var canReadBlotter = All(held, "ReadMarketData", "ReadTrades");

        try
        {
            if (SafeUtf8ByteCount(definition.GetRawText()) > MaxBytes)
                throw Invalid($"A perspective definition may be at most {MaxBytes} bytes.");
            JsonElement docksElement = default;
            var hasDocks = definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("docks", out docksElement);
            if (hasDocks)
                Exactly(definition, "version", "name", "basePreset", "schedulingDesk", "landing", "sidebar", "docks");
            else
                Exactly(definition, "version", "name", "basePreset", "schedulingDesk", "landing", "sidebar");

            var versionProp = definition.GetProperty("version");
            if (versionProp.ValueKind != JsonValueKind.Number || !versionProp.TryGetInt32(out var version) || version != Version)
                throw Invalid();

            var name = RequiredText(definition.GetProperty("name"), MaxNameLength, "perspective name");
            if (ReservedNames.Contains(name))
                throw Invalid("Choose a personal name distinct from the built-in presets.");

            string? basePreset = null;
            var basePresetProp = definition.GetProperty("basePreset");
            if (basePresetProp.ValueKind != JsonValueKind.Null)
            {
                if (basePresetProp.ValueKind != JsonValueKind.String || basePresetProp.GetString() is not string bp || !ValidPresetCodes.Contains(bp))
                    throw Invalid();
                basePreset = bp;
            }

            string? schedulingDesk = null;
            var deskProp = definition.GetProperty("schedulingDesk");
            if (deskProp.ValueKind != JsonValueKind.Null)
            {
                if (deskProp.ValueKind != JsonValueKind.String || deskProp.GetString() is not string dk || !DeskLabels.ContainsKey(dk))
                    throw Invalid();
                schedulingDesk = dk;
            }

            var parsedDocks = new List<PerspectiveDock>();
            var docksById = new Dictionary<string, PerspectiveDock>(StringComparer.Ordinal);
            if (hasDocks)
            {
                if (docksElement.ValueKind != JsonValueKind.Array)
                    throw Invalid("Docks must be an array of composed dock definitions.");
                var dockCount = docksElement.GetArrayLength();
                if (dockCount > MaxDocks)
                    throw Invalid($"Include at most {MaxDocks} composed docks per perspective.");
                var seenDockIds = new HashSet<string>(StringComparer.Ordinal);
                var seenDockNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dockEl in docksElement.EnumerateArray())
                {
                    var dock = ValidateDock(dockEl, held, views, seenDockIds, seenDockNames);
                    parsedDocks.Add(dock);
                    docksById[dock.Id] = dock;
                }
            }

            var sidebar = definition.GetProperty("sidebar");
            Exactly(sidebar, "groups");
            var groupsElement = sidebar.GetProperty("groups");
            if (groupsElement.ValueKind != JsonValueKind.Array) throw Invalid();
            var groupCount = groupsElement.GetArrayLength();
            if (groupCount is < 1 or > MaxGroups) throw Invalid($"Include between 1 and {MaxGroups} sidebar groups.");

            var seenGroupLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPages = new HashSet<string>(StringComparer.Ordinal);
            var seenBlotterViews = new HashSet<string>(StringComparer.Ordinal);
            var seenSidebarDocks = new HashSet<string>(StringComparer.Ordinal);
            var parsedGroups = new List<PerspectiveGroup>(groupCount);

            foreach (var groupElement in groupsElement.EnumerateArray())
            {
                Exactly(groupElement, "label", "entries");
                var groupLabel = RequiredText(groupElement.GetProperty("label"), MaxGroupLabelLength, "group label");
                if (!seenGroupLabels.Add(groupLabel))
                    throw Invalid("Sidebar group labels must be distinct.");

                var entriesElement = groupElement.GetProperty("entries");
                if (entriesElement.ValueKind != JsonValueKind.Array) throw Invalid();
                var entryCount = entriesElement.GetArrayLength();
                if (entryCount is < 1 or > MaxEntriesPerGroup)
                    throw Invalid($"Each group must list between 1 and {MaxEntriesPerGroup} entries.");

                var parsedEntries = new List<PerspectiveEntry>(entryCount);
                foreach (var entryElement in entriesElement.EnumerateArray())
                {
                    if (entryElement.ValueKind != JsonValueKind.Object || !entryElement.TryGetProperty("kind", out var kindProp) || kindProp.ValueKind != JsonValueKind.String)
                        throw Invalid();
                    switch (kindProp.GetString())
                    {
                        case "page":
                            Exactly(entryElement, "kind", "id");
                            if (entryElement.GetProperty("id").ValueKind != JsonValueKind.String) throw Invalid();
                            var pageId = entryElement.GetProperty("id").GetString()!;
                            if (!PagesById.TryGetValue(pageId, out var registration))
                                throw Invalid("Every sidebar page must be a registered application page.");
                            if (!registration.Allowed(held))
                                throw Invalid($"Your current permissions do not allow adding {registration.Label}.");
                            if (!seenPages.Add(pageId))
                                throw Invalid("List each page at most once in a perspective.");
                            parsedEntries.Add(new("page", pageId, null));
                            break;

                        case "blotter_view":
                            Exactly(entryElement, "kind", "name");
                            var viewName = RequiredText(entryElement.GetProperty("name"), MaxNameLength, "Blotter view name");
                            if (!canReadBlotter)
                                throw Invalid("Blotter permissions are required to pin a saved Blotter view.");
                            if (!views.Contains(viewName))
                                throw Invalid($"Saved Blotter view \"{viewName}\" was not found.");
                            if (!seenBlotterViews.Add(viewName))
                                throw Invalid("Pin each saved Blotter view at most once in a perspective.");
                            parsedEntries.Add(new("blotter_view", null, viewName));
                            break;

                        case "dock":
                            Exactly(entryElement, "kind", "dockId");
                            if (entryElement.GetProperty("dockId").ValueKind != JsonValueKind.String) throw Invalid();
                            var entryDockId = entryElement.GetProperty("dockId").GetString()!;
                            if (!docksById.ContainsKey(entryDockId))
                                throw Invalid("Every sidebar dock entry must reference a dock defined in this perspective.");
                            if (!seenSidebarDocks.Add(entryDockId))
                                throw Invalid("List each composed dock at most once in the sidebar.");
                            parsedEntries.Add(new("dock", null, null, entryDockId));
                            break;

                        default:
                            throw Invalid();
                    }
                }
                parsedGroups.Add(new(groupLabel, parsedEntries.ToArray()));
            }

            if (seenSidebarDocks.Count != docksById.Count)
                throw Invalid("Every composed dock defined in a perspective must appear in a sidebar group.");

            var landingElement = definition.GetProperty("landing");
            if (landingElement.ValueKind != JsonValueKind.Object || !landingElement.TryGetProperty("kind", out var landingKindProp) || landingKindProp.ValueKind != JsonValueKind.String)
                throw Invalid();

            PerspectiveLanding landing;
            switch (landingKindProp.GetString())
            {
                case "page":
                    Exactly(landingElement, "kind", "target");
                    if (landingElement.GetProperty("target").ValueKind != JsonValueKind.String) throw Invalid();
                    var target = landingElement.GetProperty("target").GetString()!;
                    if (!seenPages.Contains(target))
                        throw Invalid("The landing page must appear in the perspective sidebar.");
                    landing = new("page", target, null);
                    break;

                case "blotter_view":
                    Exactly(landingElement, "kind", "name");
                    var landingView = RequiredText(landingElement.GetProperty("name"), MaxNameLength, "landing Blotter view");
                    if (!seenBlotterViews.Contains(landingView))
                        throw Invalid("The landing Blotter view must appear in the perspective sidebar.");
                    landing = new("blotter_view", null, landingView);
                    break;

                case "dock":
                    Exactly(landingElement, "kind", "dockId");
                    if (landingElement.GetProperty("dockId").ValueKind != JsonValueKind.String) throw Invalid();
                    var landingDockId = landingElement.GetProperty("dockId").GetString()!;
                    if (!seenSidebarDocks.Contains(landingDockId))
                        throw Invalid("The landing composed dock must appear in the perspective sidebar.");
                    landing = new("dock", null, null, landingDockId);
                    break;

                default:
                    throw Invalid();
            }

            return new(name, basePreset, schedulingDesk, landing, parsedGroups.ToArray(), parsedDocks.ToArray());
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw Invalid();
        }
    }

    public static UnavailablePerspectiveEntry[] FindUnavailableEntries(
        JsonElement definition,
        IEnumerable<string> permissions,
        IEnumerable<string> blotterViews)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var views = blotterViews.ToHashSet(StringComparer.Ordinal);
        var canReadBlotter = All(held, "ReadMarketData", "ReadTrades");
        var unavailable = new List<UnavailablePerspectiveEntry>();

        if (definition.TryGetProperty("sidebar", out var sidebar) && sidebar.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                if (!group.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in entries.EnumerateArray())
                {
                    var kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                    if (kind == "page" && entry.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        var id = idProp.GetString()!;
                        if (!PagesById.TryGetValue(id, out var reg))
                            unavailable.Add(new("page", id, null, id, "page_unavailable"));
                        else if (!reg.Allowed(held))
                            unavailable.Add(new("page", id, null, reg.Label, "permission_unavailable"));
                    }
                    else if (kind == "blotter_view" && entry.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    {
                        var name = nameProp.GetString()!;
                        if (!canReadBlotter)
                            unavailable.Add(new("blotter_view", null, name, name, "permission_unavailable"));
                        else if (!views.Contains(name))
                            unavailable.Add(new("blotter_view", null, name, name, "blotter_view_missing"));
                    }
                }
            }
        }

        if (definition.TryGetProperty("docks", out var docks) && docks.ValueKind == JsonValueKind.Array)
        {
            foreach (var dock in docks.EnumerateArray())
            {
                var dockId = dock.TryGetProperty("id", out var dId) && dId.ValueKind == JsonValueKind.String ? dId.GetString()! : "";
                var dockName = dock.TryGetProperty("name", out var dName) && dName.ValueKind == JsonValueKind.String ? dName.GetString()! : dockId;
                if (!dock.TryGetProperty("panels", out var panels) || panels.ValueKind != JsonValueKind.Array) continue;
                foreach (var panel in panels.EnumerateArray())
                {
                    var panelId = panel.TryGetProperty("panelId", out var pId) && pId.ValueKind == JsonValueKind.String ? pId.GetString()! : "";
                    var kind = panel.TryGetProperty("kind", out var pk) && pk.ValueKind == JsonValueKind.String ? pk.GetString()! : "";
                    var customTitle = panel.TryGetProperty("title", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString() : null;
                    var key = $"{dockId}/{panelId}";
                    if (!ComposablePanelsByKind.TryGetValue(kind, out var reg))
                    {
                        unavailable.Add(new("dock_panel", key, dockName, $"{dockName} · {customTitle ?? kind}", "panel_unavailable"));
                    }
                    else if (!reg.Allowed(held))
                    {
                        unavailable.Add(new("dock_panel", key, dockName, $"{dockName} · {customTitle ?? reg.Label}", "permission_unavailable"));
                    }
                    else if (kind == "blotter"
                        && panel.TryGetProperty("config", out var cfg)
                        && cfg.ValueKind == JsonValueKind.Object
                        && cfg.TryGetProperty("blotterView", out var bv)
                        && bv.ValueKind == JsonValueKind.String
                        && bv.GetString() is string viewName
                        && !views.Contains(viewName))
                    {
                        unavailable.Add(new("dock_panel", key, viewName, $"{dockName} · {customTitle ?? reg.Label} ({viewName})", "blotter_view_missing"));
                    }
                }
            }
        }

        return unavailable.ToArray();
    }

    private static string PageLabelForDesk(string pageId, string? schedulingDesk) =>
        pageId == "physical-operations" && schedulingDesk == "lng"
            ? "Cargoes"
            : PagesById.TryGetValue(pageId, out var reg) ? reg.Label : pageId;

    private static string? TryText(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    private static Dictionary<string, string> ReadDockNames(JsonElement defElement)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (defElement.TryGetProperty("docks", out var docks) && docks.ValueKind == JsonValueKind.Array)
        {
            foreach (var dock in docks.EnumerateArray())
            {
                if (dock.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    && dock.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    map[idEl.GetString()!] = nameEl.GetString()!;
                }
            }
        }
        return map;
    }

    public static JsonObject BuildSavePreview(
        JsonNode? body,
        IEnumerable<string> permissions,
        IEnumerable<string> blotterViews,
        string? existingName = null,
        bool? targetFound = null,
        bool? versionMatches = null)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var views = blotterViews.ToHashSet(StringComparer.Ordinal);
        var canReadBlotter = All(held, "ReadMarketData", "ReadTrades");
        var obj = body as JsonObject ?? throw new ToolRefusal("tool_arguments_invalid");
        var defNode = obj["definition"] ?? throw new ToolRefusal("tool_arguments_invalid");
        var defElement = JsonSerializer.Deserialize<JsonElement>(defNode.ToJsonString());

        var idText = TryText(obj["id"]);
        var action = !string.IsNullOrEmpty(idText) ? "update" : "create";
        var activate = obj["activate"] is JsonValue actVal && actVal.TryGetValue<bool>(out var actBool) && actBool;
        var name = defElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
        var deskCode = defElement.TryGetProperty("schedulingDesk", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        var deskLabel = deskCode is not null && DeskLabels.TryGetValue(deskCode, out var dl) ? dl : null;
        var dockNames = ReadDockNames(defElement);

        var includedPageIds = new HashSet<string>(StringComparer.Ordinal);
        var unauthorizedPages = new JsonArray();
        var unauthorizedPanels = new JsonArray();
        var missingBlotterViews = new JsonArray();
        var missingViewSet = new HashSet<string>(StringComparer.Ordinal);
        var groupsArray = new JsonArray();
        var docksArray = new JsonArray();

        if (defElement.TryGetProperty("docks", out var docksEl) && docksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var dock in docksEl.EnumerateArray())
            {
                var dockName = dock.TryGetProperty("name", out var dn) && dn.ValueKind == JsonValueKind.String ? dn.GetString()! : "";
                var panelLabels = new JsonArray();
                if (dock.TryGetProperty("panels", out var panelsEl) && panelsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var panel in panelsEl.EnumerateArray())
                    {
                        var kind = panel.TryGetProperty("kind", out var pk) && pk.ValueKind == JsonValueKind.String ? pk.GetString()! : "";
                        var title = panel.TryGetProperty("title", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString() : null;
                        var ch = panel.TryGetProperty("linkChannel", out var pc) && pc.ValueKind == JsonValueKind.String ? pc.GetString() : null;
                        var reg = ComposablePanelsByKind.TryGetValue(kind, out var found) ? found : null;
                        var displayLabel = title ?? reg?.Label ?? kind;
                        var channelSuffix = ch is not null && LinkChannelLabels.TryGetValue(ch, out var chLabel) ? $" ({chLabel})" : "";
                        panelLabels.Add($"{displayLabel}{channelSuffix}");
                        if (reg is null || !reg.Allowed(held))
                            unauthorizedPanels.Add($"{dockName}: {displayLabel}");
                        if (kind == "blotter"
                            && panel.TryGetProperty("config", out var cfg)
                            && cfg.ValueKind == JsonValueKind.Object
                            && cfg.TryGetProperty("blotterView", out var bv)
                            && bv.ValueKind == JsonValueKind.String
                            && bv.GetString() is string viewName
                            && (!canReadBlotter || !views.Contains(viewName))
                            && missingViewSet.Add(viewName))
                        {
                            missingBlotterViews.Add(viewName);
                        }
                    }
                }
                docksArray.Add(new JsonObject { ["name"] = dockName, ["panels"] = panelLabels });
            }
        }

        if (defElement.TryGetProperty("sidebar", out var sidebar) && sidebar.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                var label = group.TryGetProperty("label", out var gl) && gl.ValueKind == JsonValueKind.String ? gl.GetString()! : "";
                var entryLabels = new JsonArray();
                if (group.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in entries.EnumerateArray())
                    {
                        var kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                        if (kind == "page" && entry.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                        {
                            var pid = idProp.GetString()!;
                            includedPageIds.Add(pid);
                            var pageLabel = PageLabelForDesk(pid, deskCode);
                            entryLabels.Add(pageLabel);
                            if (!PagesById.TryGetValue(pid, out var reg) || !reg.Allowed(held))
                                unauthorizedPages.Add(pageLabel);
                        }
                        else if (kind == "blotter_view" && entry.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                        {
                            var viewName = vn.GetString()!;
                            entryLabels.Add($"Blotter view: {viewName}");
                            if ((!canReadBlotter || !views.Contains(viewName)) && missingViewSet.Add(viewName))
                                missingBlotterViews.Add(viewName);
                        }
                        else if (kind == "dock" && entry.TryGetProperty("dockId", out var di) && di.ValueKind == JsonValueKind.String)
                        {
                            var dockId = di.GetString()!;
                            entryLabels.Add($"Composed dock: {(dockNames.TryGetValue(dockId, out var dn) ? dn : dockId)}");
                        }
                    }
                }
                groupsArray.Add(new JsonObject { ["label"] = label, ["entries"] = entryLabels });
            }
        }

        string landingLabel = "";
        if (defElement.TryGetProperty("landing", out var landing) && landing.ValueKind == JsonValueKind.Object)
        {
            var lk = landing.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (lk == "page" && landing.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String)
                landingLabel = PageLabelForDesk(t.GetString()!, deskCode);
            else if (lk == "blotter_view" && landing.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                landingLabel = $"Blotter view: {vn.GetString()!}";
            else if (lk == "dock" && landing.TryGetProperty("dockId", out var di) && di.ValueKind == JsonValueKind.String)
            {
                var dockId = di.GetString()!;
                landingLabel = $"Composed dock: {(dockNames.TryGetValue(dockId, out var dn) ? dn : dockId)}";
            }
        }

        var hiddenPages = new JsonArray();
        foreach (var page in AvailablePages(held))
        {
            if (!includedPageIds.Contains(page.Id))
                hiddenPages.Add(page.Label);
        }

        var preview = new JsonObject
        {
            ["action"] = action,
            ["name"] = name,
            ["activate"] = activate,
            ["schedulingDesk"] = deskLabel,
            ["landing"] = landingLabel,
            ["groups"] = groupsArray,
            ["docks"] = docksArray,
            ["hiddenPages"] = hiddenPages,
            ["missingBlotterViews"] = missingBlotterViews,
            ["unauthorizedPages"] = unauthorizedPages,
            ["unauthorizedPanels"] = unauthorizedPanels,
            ["note"] = ReviewNote,
        };
        if (existingName is not null) preview["existingName"] = existingName;
        if (targetFound is not null) preview["targetFound"] = targetFound.Value;
        if (versionMatches is not null) preview["versionMatches"] = versionMatches.Value;
        return preview;
    }

    private static async Task<string[]> ReadPermissions(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = ScheduleStore.Command(connection, "SELECT security.current_permissions()");
        return (string[]?)await cmd.ExecuteScalarAsync(ct) ?? [];
    }

    private static async Task RequireIdentity(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM security.perspective_identity()", connection);
        if (await cmd.ExecuteScalarAsync(ct) is null) throw new PreviewDeniedException();
    }

    private static async Task LockIdentity(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var guard = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(tenant_id::text||workspace_id::text||principal_id::text||'perspective',0)) FROM security.perspective_identity()",
            connection);
        await using var reader = await guard.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new PreviewDeniedException();
    }

    private static async Task<string[]> ReadBlotterViewNames(NpgsqlConnection connection, HashSet<string> held, CancellationToken ct)
    {
        if (!All(held, "ReadMarketData", "ReadTrades")) return [];
        await using var cmd = new NpgsqlCommand("SELECT name FROM presentation.table_views WHERE table_key='blotter' ORDER BY name", connection);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await reader.ReadAsync(ct)) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    private sealed record SelectionRow(Guid? Version, string SelectedKind, string? PresetCode, Guid? PerspectiveId);

    private static async Task<SelectionRow> ReadSelection(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT version, selected_kind, preset_code, perspective_id FROM presentation.perspective_selection",
            connection);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(null, "preset", "all", null);
        return new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static JsonElement Serialize<T>(T value) => JsonSerializer.SerializeToElement(value, Web);

    private static object SerializeDock(PerspectiveDock dock) => new
    {
        id = dock.Id,
        name = dock.Name,
        panels = dock.Panels.Select(p => new
        {
            panelId = p.PanelId,
            kind = p.Kind,
            title = p.Title,
            config = p.Config,
            linkChannel = p.LinkChannel,
        }).ToArray(),
        arrangement = dock.Arrangement,
    };

    private static object SerializePreset(PerspectivePreset preset) => new
    {
        code = preset.Code,
        name = preset.Name,
        schedulingDesk = preset.SchedulingDesk,
        landing = preset.Landing is null
            ? null
            : preset.Landing.Kind == "page"
                ? (object)new { kind = "page", target = preset.Landing.Target }
                : preset.Landing.Kind == "dock"
                    ? new { kind = "dock", dockId = preset.Landing.DockId }
                    : new { kind = "blotter_view", name = preset.Landing.Name },
        sidebar = new
        {
            groups = preset.Groups.Select(g => new
            {
                label = g.Label,
                entries = g.Entries.Select(e => e.Kind == "page"
                    ? (object)new { kind = "page", id = e.Id }
                    : e.Kind == "dock"
                        ? new { kind = "dock", dockId = e.DockId }
                        : new { kind = "blotter_view", name = e.Name }).ToArray()
            }).ToArray()
        },
        docks = preset.Docks.Select(SerializeDock).ToArray(),
    };

    public static async Task<JsonElement> Catalog(NpgsqlConnection connection, CancellationToken ct)
    {
        await RequireIdentity(connection, ct);
        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var blotterViews = await ReadBlotterViewNames(connection, held, ct);
        var pages = AvailablePages(held);
        var composablePanels = AvailableComposablePanels(held);
        var presets = BuiltInPresets(held);
        var selection = await ReadSelection(connection, ct);

        var items = new List<object>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT id, version, definition::text FROM presentation.perspectives ORDER BY lower(name), id",
            connection))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var def = Parse(reader.GetString(2));
                items.Add(new
                {
                    id = reader.GetGuid(0),
                    version = reader.GetGuid(1),
                    definition = def,
                    unavailableEntries = FindUnavailableEntries(def, held, blotterViews),
                });
            }
        }

        // Recheck identity at end of read so expiring context/grants cannot return stale or empty catalog data.
        await RequireIdentity(connection, ct);

        string? selectionUnavailable = null;
        if (selection.SelectedKind == "preset" && !presets.Any(p => p.Code == selection.PresetCode))
            selectionUnavailable = "preset_unavailable";

        return Serialize(new
        {
            pages,
            composablePanels,
            blotterViews,
            presets = presets.Select(SerializePreset).ToArray(),
            perspectives = items,
            selection = new
            {
                version = selection.Version,
                selectedKind = selection.SelectedKind,
                presetCode = selection.PresetCode,
                perspectiveId = selection.PerspectiveId,
            },
            selectionUnavailable,
            limits = new
            {
                maxPerspectives = MaxPerspectives,
                maxGroups = MaxGroups,
                maxEntriesPerGroup = MaxEntriesPerGroup,
                maxNameLength = MaxNameLength,
                maxGroupLabelLength = MaxGroupLabelLength,
                maxDocks = MaxDocks,
                maxPanelsPerDock = MaxPanelsPerDock,
                maxPanelTitleLength = MaxPanelTitleLength,
                maxDockDepth = MaxDockDepth,
            }
        });
    }

    private static async Task<JsonElement?> CheckReplay(
        NpgsqlConnection connection,
        Guid requestId,
        string operation,
        string canonicalHashSql,
        Action<NpgsqlParameterCollection> bindHashParams,
        CancellationToken ct)
    {
        await using var prior = new NpgsqlCommand($"""
            WITH body AS (SELECT {canonicalHashSql} AS hash)
            SELECT r.operation = $2 AND r.body_hash = body.hash, r.response::text
            FROM body
            JOIN presentation.perspective_requests r ON r.request_id = $1
            """, connection);
        prior.Parameters.AddWithValue(requestId);
        prior.Parameters.AddWithValue(operation);
        bindHashParams(prior.Parameters);
        string? stored = null;
        await using (var reader = await prior.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            if (!reader.GetBoolean(0)) throw RequestConflict();
            stored = reader.GetString(1);
        }
        await RequireIdentity(connection, ct);
        return Parse(stored);
    }

    private static async Task EnsureStoredJsonbWithinLimit(NpgsqlConnection connection, string rawDefinition, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT octet_length($1::jsonb::text)", connection);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
        if ((int)(await cmd.ExecuteScalarAsync(ct))! > MaxBytes)
            throw Invalid($"A perspective definition may be at most {MaxBytes} bytes.");
    }

    public static async Task<JsonElement> Save(NpgsqlConnection connection, SavePerspectiveRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Invalid("Supply a valid request id.");
        if (request.Id == Guid.Empty || request.ExpectedVersion == Guid.Empty) throw Invalid();
        if ((request.Id is null) != (request.ExpectedVersion is null))
            throw Invalid("Supply both id and expectedVersion when updating an existing perspective, or omit both when creating one.");

        var rawDefinition = request.Definition.GetRawText();
        if (SafeUtf8ByteCount(rawDefinition) > MaxBytes)
            throw Invalid($"A perspective definition may be at most {MaxBytes} bytes.");
        var activate = request.Activate == true;

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);

        // D238: check first-outcome replay BEFORE mutable state (permissions, Blotter views, versions) so
        // retrying an already-committed request after a lost reply still returns its exact original outcome.
        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "save",
            "sha256(convert_to(jsonb_build_array('save', $3::text, $4::text, $5::boolean, $6::jsonb)::text, 'UTF8'))",
            p =>
            {
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Id ?? DBNull.Value });
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.ExpectedVersion ?? DBNull.Value });
                p.AddWithValue(activate);
                p.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            },
            ct);
        if (replay is not null) return replay.Value;

        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var blotterViews = await ReadBlotterViewNames(connection, held, ct);
        var parsed = ValidateDefinition(request.Definition, held, blotterViews);
        await EnsureStoredJsonbWithinLimit(connection, rawDefinition, ct);

        Guid savedId;
        Guid savedVersion = Guid.NewGuid();
        string savedDefText;

        if (request.Id is null)
        {
            await using (var countCmd = new NpgsqlCommand("SELECT count(*) FROM presentation.perspectives", connection))
            {
                if ((long)(await countCmd.ExecuteScalarAsync(ct))! >= MaxPerspectives) throw Limit();
            }
            await using (var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE lower(name) = lower($1)", connection))
            {
                dupCmd.Parameters.AddWithValue(parsed.Name);
                if (await dupCmd.ExecuteScalarAsync(ct) is not null) throw NameConflict();
            }

            savedId = Guid.NewGuid();
            await using var insertCmd = new NpgsqlCommand("""
                INSERT INTO presentation.perspectives(tenant_id, workspace_id, principal_id, id, name, version, definition)
                SELECT tenant_id, workspace_id, principal_id, $1, $2, $3, $4 FROM security.perspective_identity()
                RETURNING definition::text
                """, connection);
            insertCmd.Parameters.AddWithValue(savedId);
            insertCmd.Parameters.AddWithValue(parsed.Name);
            insertCmd.Parameters.AddWithValue(savedVersion);
            insertCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            savedDefText = (string)(await insertCmd.ExecuteScalarAsync(ct) ?? throw new PreviewDeniedException());
        }
        else
        {
            savedId = request.Id.Value;
            await using (var existingCmd = new NpgsqlCommand("SELECT version FROM presentation.perspectives WHERE id = $1", connection))
            {
                existingCmd.Parameters.AddWithValue(savedId);
                var currentVersion = await existingCmd.ExecuteScalarAsync(ct) as Guid?;
                if (currentVersion is null || currentVersion != request.ExpectedVersion) throw Conflict();
            }
            await using (var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id <> $1 AND lower(name) = lower($2)", connection))
            {
                dupCmd.Parameters.AddWithValue(savedId);
                dupCmd.Parameters.AddWithValue(parsed.Name);
                if (await dupCmd.ExecuteScalarAsync(ct) is not null) throw NameConflict();
            }

            await using var updateCmd = new NpgsqlCommand("""
                UPDATE presentation.perspectives
                SET name = $1, version = $2, definition = $3
                WHERE id = $4 AND version = $5
                RETURNING definition::text
                """, connection);
            updateCmd.Parameters.AddWithValue(parsed.Name);
            updateCmd.Parameters.AddWithValue(savedVersion);
            updateCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            updateCmd.Parameters.AddWithValue(savedId);
            updateCmd.Parameters.AddWithValue(request.ExpectedVersion!.Value);
            savedDefText = await updateCmd.ExecuteScalarAsync(ct) as string ?? throw Conflict();
        }

        SelectionRow? selection = null;
        if (activate)
        {
            selection = await UpsertSelection(connection, "personal", null, savedId, ct);
        }

        var responseObj = Serialize(new
        {
            id = savedId,
            version = savedVersion,
            definition = Parse(savedDefText),
            unavailableEntries = Array.Empty<UnavailablePerspectiveEntry>(),
            activated = activate,
            selection = selection is null ? null : new
            {
                version = selection.Version,
                selectedKind = selection.SelectedKind,
                presetCode = selection.PresetCode,
                perspectiveId = selection.PerspectiveId,
            }
        });

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'save',
                   sha256(convert_to(jsonb_build_array('save', $2::text, $3::text, $4::boolean, $5::jsonb)::text, 'UTF8')),
                   $6
            FROM security.perspective_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Id ?? DBNull.Value });
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.ExpectedVersion ?? DBNull.Value });
        receiptCmd.Parameters.AddWithValue(activate);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    private static async Task<SelectionRow> UpsertSelection(
        NpgsqlConnection connection,
        string selectedKind,
        string? presetCode,
        Guid? perspectiveId,
        CancellationToken ct)
    {
        var nextVersion = Guid.NewGuid();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_selection(tenant_id, workspace_id, principal_id, selected_kind, preset_code, perspective_id, version)
            SELECT tenant_id, workspace_id, principal_id, $1, $2, $3, $4 FROM security.perspective_identity()
            ON CONFLICT (tenant_id, workspace_id, principal_id)
            DO UPDATE SET selected_kind = excluded.selected_kind,
                          preset_code = excluded.preset_code,
                          perspective_id = excluded.perspective_id,
                          version = excluded.version
            RETURNING version, selected_kind, preset_code, perspective_id
            """, connection);
        cmd.Parameters.AddWithValue(selectedKind);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)presetCode ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)perspectiveId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(nextVersion);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new PreviewDeniedException();
        return new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    public static async Task<JsonElement> Delete(NpgsqlConnection connection, DeletePerspectiveRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Id == Guid.Empty || request.ExpectedVersion == Guid.Empty)
            throw Invalid();

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);

        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "delete",
            "sha256(convert_to(jsonb_build_array('delete', $3::text, $4::text)::text, 'UTF8'))",
            p =>
            {
                p.AddWithValue(request.Id);
                p.AddWithValue(request.ExpectedVersion);
            },
            ct);
        if (replay is not null) return replay.Value;

        await using (var checkCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id = $1 AND version = $2", connection))
        {
            checkCmd.Parameters.AddWithValue(request.Id);
            checkCmd.Parameters.AddWithValue(request.ExpectedVersion);
            if (await checkCmd.ExecuteScalarAsync(ct) is null) throw Conflict();
        }

        var currentSelection = await ReadSelection(connection, ct);
        if (currentSelection.SelectedKind == "personal" && currentSelection.PerspectiveId == request.Id)
        {
            currentSelection = await UpsertSelection(connection, "preset", "all", null, ct);
        }

        await using (var delCmd = new NpgsqlCommand("DELETE FROM presentation.perspectives WHERE id = $1 AND version = $2", connection))
        {
            delCmd.Parameters.AddWithValue(request.Id);
            delCmd.Parameters.AddWithValue(request.ExpectedVersion);
            if (await delCmd.ExecuteNonQueryAsync(ct) != 1) throw Conflict();
        }

        var responseObj = Serialize(new
        {
            deleted = true,
            id = request.Id,
            selection = new
            {
                version = currentSelection.Version,
                selectedKind = currentSelection.SelectedKind,
                presetCode = currentSelection.PresetCode,
                perspectiveId = currentSelection.PerspectiveId,
            }
        });

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'delete',
                   sha256(convert_to(jsonb_build_array('delete', $2::text, $3::text)::text, 'UTF8')),
                   $4
            FROM security.perspective_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.AddWithValue(request.Id);
        receiptCmd.Parameters.AddWithValue(request.ExpectedVersion);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    public static async Task<JsonElement> Select(NpgsqlConnection connection, SelectPerspectiveRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Invalid("Supply a valid request id.");
        EnsureValidText(request.SelectedKind);
        EnsureValidText(request.PresetCode);

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);

        // D238: replay before checking mutable presets/perspectives so a retry returns its recorded outcome.
        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "select",
            "sha256(convert_to(jsonb_build_array('select', $3::text, $4::text, $5::text)::text, 'UTF8'))",
            p =>
            {
                p.AddWithValue(request.SelectedKind);
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)request.PresetCode ?? DBNull.Value });
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.PerspectiveId ?? DBNull.Value });
            },
            ct);
        if (replay is not null) return replay.Value;

        var permissions = await ReadPermissions(connection, ct);
        var presets = BuiltInPresets(permissions);

        if (request.SelectedKind == "preset")
        {
            if (request.PerspectiveId is not null || string.IsNullOrEmpty(request.PresetCode) || !presets.Any(p => p.Code == request.PresetCode))
                throw Invalid("Choose an available built-in perspective preset.");
        }
        else if (request.SelectedKind == "personal")
        {
            if (request.PresetCode is not null || request.PerspectiveId is null || request.PerspectiveId == Guid.Empty)
                throw Invalid("Choose one of your saved personal perspectives.");
            await using var existsCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id = $1", connection);
            existsCmd.Parameters.AddWithValue(request.PerspectiveId.Value);
            if (await existsCmd.ExecuteScalarAsync(ct) is null)
                throw Invalid("That personal perspective was not found.");
        }
        else
        {
            throw Invalid();
        }

        var saved = await UpsertSelection(connection, request.SelectedKind, request.PresetCode, request.PerspectiveId, ct);
        var responseObj = Serialize(new
        {
            version = saved.Version,
            selectedKind = saved.SelectedKind,
            presetCode = saved.PresetCode,
            perspectiveId = saved.PerspectiveId,
        });

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'select',
                   sha256(convert_to(jsonb_build_array('select', $2::text, $3::text, $4::text)::text, 'UTF8')),
                   $5
            FROM security.perspective_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.AddWithValue(request.SelectedKind);
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)request.PresetCode ?? DBNull.Value });
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.PerspectiveId ?? DBNull.Value });
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    // Semantic validation at assistant proposal time so invalid, stale, or unauthorized perspective drafts are refused immediately.
    public static async Task ValidateProposal(
        NpgsqlConnection connection,
        string operationId,
        JsonNode? body,
        CancellationToken ct)
    {
        await RequireIdentity(connection, ct);
        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        try
        {
            if (operationId == "perspectives.save_v1")
            {
                var req = body?.Deserialize<SavePerspectiveRequest>(Web) ?? throw new ToolRefusal("tool_arguments_invalid");
                if (req.RequestId == Guid.Empty || req.Id == Guid.Empty || req.ExpectedVersion == Guid.Empty)
                    throw new ToolRefusal("tool_arguments_invalid");
                if ((req.Id is null) != (req.ExpectedVersion is null))
                    throw new ToolRefusal("tool_arguments_invalid");
                var blotterViews = await ReadBlotterViewNames(connection, held, ct);
                var parsed = ValidateDefinition(req.Definition, held, blotterViews);
                await EnsureStoredJsonbWithinLimit(connection, req.Definition.GetRawText(), ct);
                if (req.Id is Guid existingId)
                {
                    await using var cmd = new NpgsqlCommand("SELECT version FROM presentation.perspectives WHERE id = $1", connection);
                    cmd.Parameters.AddWithValue(existingId);
                    var currentVersion = await cmd.ExecuteScalarAsync(ct) as Guid?;
                    if (currentVersion is null || currentVersion != req.ExpectedVersion)
                        throw new ToolRefusal("tool_arguments_invalid");
                    await using var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id <> $1 AND lower(name) = lower($2)", connection);
                    dupCmd.Parameters.AddWithValue(existingId);
                    dupCmd.Parameters.AddWithValue(parsed.Name);
                    if (await dupCmd.ExecuteScalarAsync(ct) is not null)
                        throw new ToolRefusal("tool_arguments_invalid");
                }
                else
                {
                    await using var countCmd = new NpgsqlCommand("SELECT count(*) FROM presentation.perspectives", connection);
                    if ((long)(await countCmd.ExecuteScalarAsync(ct))! >= MaxPerspectives)
                        throw new ToolRefusal("tool_arguments_invalid");
                    await using var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE lower(name) = lower($1)", connection);
                    dupCmd.Parameters.AddWithValue(parsed.Name);
                    if (await dupCmd.ExecuteScalarAsync(ct) is not null)
                        throw new ToolRefusal("tool_arguments_invalid");
                }
            }
            else if (operationId == "perspectives.select_v1")
            {
                var req = body?.Deserialize<SelectPerspectiveRequest>(Web) ?? throw new ToolRefusal("tool_arguments_invalid");
                if (req.RequestId == Guid.Empty) throw new ToolRefusal("tool_arguments_invalid");
                EnsureValidText(req.SelectedKind);
                EnsureValidText(req.PresetCode);
                var presets = BuiltInPresets(held);
                if (req.SelectedKind == "preset")
                {
                    if (req.PerspectiveId is not null || string.IsNullOrEmpty(req.PresetCode) || !presets.Any(p => p.Code == req.PresetCode))
                        throw new ToolRefusal("tool_arguments_invalid");
                }
                else if (req.SelectedKind == "personal")
                {
                    if (req.PresetCode is not null || req.PerspectiveId is null || req.PerspectiveId == Guid.Empty)
                        throw new ToolRefusal("tool_arguments_invalid");
                    await using var cmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id = $1", connection);
                    cmd.Parameters.AddWithValue(req.PerspectiveId.Value);
                    if (await cmd.ExecuteScalarAsync(ct) is null) throw new ToolRefusal("tool_arguments_invalid");
                }
                else
                {
                    throw new ToolRefusal("tool_arguments_invalid");
                }
            }
        }
        catch (Exception e) when (e is MarketDataException or JsonException)
        {
            throw new ToolRefusal("tool_arguments_invalid");
        }
    }

    // Attaches a structured, backend-validated plain-language summary for human review of assistant perspective proposals.
    public static async Task<JsonObject> DescribeReview(NpgsqlConnection connection, JsonObject review, CancellationToken ct)
    {
        if (TryText(review["page"]) != Page) return review;
        var operation = TryText(review["operation"]);
        var body = review["body"];
        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);

        if (operation == "perspectives.save_v1" && body is JsonObject saveObj)
        {
            var blotterViews = await ReadBlotterViewNames(connection, held, ct);
            string? existingName = null;
            bool? targetFound = null;
            bool? versionMatches = null;
            if (Guid.TryParse(TryText(saveObj["id"]), out var targetId))
            {
                await using var cmd = new NpgsqlCommand("SELECT name, version FROM presentation.perspectives WHERE id = $1", connection);
                cmd.Parameters.AddWithValue(targetId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    existingName = reader.GetString(0);
                    var currentVersion = reader.GetGuid(1);
                    targetFound = true;
                    versionMatches = Guid.TryParse(TryText(saveObj["expectedVersion"]), out var expected) && expected == currentVersion;
                }
                else
                {
                    targetFound = false;
                }
            }
            review["perspectivePreview"] = BuildSavePreview(body, held, blotterViews, existingName, targetFound, versionMatches);
        }
        else if (operation == "perspectives.select_v1" && body is JsonObject obj)
        {
            var selectedKind = TryText(obj["selectedKind"]);
            if (selectedKind == "preset")
            {
                var code = TryText(obj["presetCode"]);
                var preset = BuiltInPresets(held).FirstOrDefault(p => p.Code == code);
                var displayName = preset?.Name ?? (code is not null && PresetNames.TryGetValue(code, out var knownName) ? knownName : "Unavailable preset");
                var landing = preset?.Landing is null
                    ? "Current page"
                    : preset.Landing.Kind == "page"
                        ? PageLabelForDesk(preset.Landing.Target!, preset.SchedulingDesk)
                        : preset.Landing.Kind == "dock"
                            ? $"Composed dock: {preset.Docks.FirstOrDefault(dk => dk.Id == preset.Landing.DockId)?.Name ?? preset.Landing.DockId}"
                            : $"Blotter view: {preset.Landing.Name}";
                review["perspectivePreview"] = new JsonObject
                {
                    ["action"] = "select",
                    ["kind"] = "Built-in preset",
                    ["name"] = displayName,
                    ["available"] = preset is not null,
                    ["landing"] = landing,
                    ["note"] = ReviewNote,
                };
            }
            else if (selectedKind == "personal" && Guid.TryParse(TryText(obj["perspectiveId"]), out var pid))
            {
                string? name = null;
                string? defText = null;
                await using (var cmd = new NpgsqlCommand("SELECT name, definition::text FROM presentation.perspectives WHERE id = $1", connection))
                {
                    cmd.Parameters.AddWithValue(pid);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        name = reader.GetString(0);
                        defText = reader.GetString(1);
                    }
                }
                string landing = "Current page";
                if (defText is not null)
                {
                    var def = Parse(defText);
                    var deskCode = def.TryGetProperty("schedulingDesk", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    var dockNames = ReadDockNames(def);
                    if (def.TryGetProperty("landing", out var l) && l.ValueKind == JsonValueKind.Object)
                    {
                        var lk = l.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                        if (lk == "page" && l.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String)
                            landing = PageLabelForDesk(t.GetString()!, deskCode);
                        else if (lk == "blotter_view" && l.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                            landing = $"Blotter view: {vn.GetString()!}";
                        else if (lk == "dock" && l.TryGetProperty("dockId", out var di) && di.ValueKind == JsonValueKind.String)
                        {
                            var dockId = di.GetString()!;
                            landing = $"Composed dock: {(dockNames.TryGetValue(dockId, out var dn) ? dn : dockId)}";
                        }
                    }
                }
                review["perspectivePreview"] = new JsonObject
                {
                    ["action"] = "select",
                    ["kind"] = "Personal perspective",
                    ["name"] = name ?? "Unavailable personal perspective",
                    ["available"] = name is not null,
                    ["landing"] = landing,
                    ["note"] = ReviewNote,
                };
            }
        }
        return review;
    }
}
