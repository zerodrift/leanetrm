using System.Text.Json;
using System.Text.Json.Nodes;
using OpenEtrm.Api;
using OpenEtrm.MarketData;

static class PerspectiveChecks
{
    static readonly string[] FullTraderPermissions =
    [
        "ReadMarketData", "ReadTrades", "ReadPhysical", "ReadGasOperations",
        "ReadFacilityQuantities", "RunScenario", "ReadTradeParties", "ReadSettlementStatements",
        "ReadJobs", "UseAssistantWorkspace"
    ];

    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    static JsonElement ValidDefinition(string name = "Power & Risk Desk", string? basePreset = "power", string? schedulingDesk = "power") =>
        Json(new
        {
            version = 1,
            name,
            basePreset,
            schedulingDesk,
            landing = new { kind = "page", target = "physical-power" },
            sidebar = new
            {
                groups = new object[]
                {
                    new
                    {
                        label = "Trading",
                        entries = new object[]
                        {
                            new { kind = "page", id = "physical-power" },
                            new { kind = "page", id = "futures" },
                            new { kind = "blotter_view", name = "Power Positions" }
                        }
                    },
                    new
                    {
                        label = "Markets & Risk",
                        entries = new object[]
                        {
                            new { kind = "page", id = "delivery" },
                            new { kind = "page", id = "risk-scenarios" }
                        }
                    }
                }
            }
        });

    static void ExpectInvalid(JsonElement definition, string[] permissions, string[] blotterViews, string reason)
    {
        try
        {
            Perspectives.ValidateDefinition(definition, permissions, blotterViews);
            throw new Exception($"Expected perspective_invalid: {reason}");
        }
        catch (MarketDataException e) when (e.Code == "perspective_invalid") { }
    }

    public static void Run()
    {
        // 1. Valid definitions pass (page landing and blotter_view landing).
        var valid = ValidDefinition();
        var parsed = Perspectives.ValidateDefinition(valid, FullTraderPermissions, ["Power Positions"]);
        if (parsed.Name != "Power & Risk Desk" || parsed.BasePreset != "power" || parsed.SchedulingDesk != "power")
            throw new Exception("Valid perspective parsed unexpectedly.");

        var blotterLanding = Json(new
        {
            version = 1,
            name = "Blotter Focus",
            basePreset = (string?)null,
            schedulingDesk = (string?)null,
            landing = new { kind = "blotter_view", name = "Power Positions" },
            sidebar = new
            {
                groups = new object[]
                {
                    new
                    {
                        label = "Desk",
                        entries = new object[]
                        {
                            new { kind = "blotter_view", name = "Power Positions" },
                            new { kind = "page", id = "market" }
                        }
                    }
                }
            }
        });
        Perspectives.ValidateDefinition(blotterLanding, ["ReadMarketData", "ReadTrades"], ["Power Positions"]);

        // 2. Reject invalid versions, extra/financial fields, reserved names, bad lengths, duplicates, and unpermitted entries.
        foreach (var (payload, reason) in new (string, string)[]
        {
            ("""{"version":2,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "version 2"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"asOf":"2026-10-30","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "asOf financial field"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"snapshotId":"00000000-0000-0000-0000-000000000001","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "snapshotId financial field"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"knownAt":"2026-10-30T00:00:00Z","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "knownAt financial field"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"defaultFilters":{},"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unimplemented defaultFilters rejected"),
            ("""{"version":1,"name":"All","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "reserved name All"),
            ("""{"version":1,"name":"power & iso","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "reserved name Power & ISO"),
            ("""{"version":1,"name":"risk_settlements","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "reserved preset code"),
            ("""{"version":1,"name":"  Padded ","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "untrimmed name"),
            ("""{"version":1,"name":"Bad\nName","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "control char in name"),
            ("""{"version":1,"name":"Desk","basePreset":"unknown","schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unknown basePreset"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":"coal","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unknown schedulingDesk"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"futures"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "landing not in sidebar"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "dock landing without defined dock"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"unknown","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unknown landing kind"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[]}}""", "empty groups"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]},{"label":"markets","entries":[{"kind":"page","id":"delivery"}]}]}}""", "duplicate group label"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"market"}]},{"label":"B","entries":[{"kind":"page","id":"market"}]}]}}""", "duplicate page id"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"ppa"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"ppa"}]}]}}""", "non-sidebar page ppa"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"interval-curves"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"interval-curves"}]}]}}""", "switched page interval-curves"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"iso-ftr-auctions"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"iso-ftr-auctions"}]}]}}""", "unimplemented page id"),
        })
        {
            ExpectInvalid(JsonDocument.Parse(payload).RootElement, FullTraderPermissions, ["Power Positions"], reason);
        }

        // Permission enforcement on save.
        ExpectInvalid(valid, ["ReadMarketData", "ReadTrades"], ["Power Positions"], "missing ReadPhysical and RunScenario");
        ExpectInvalid(blotterLanding, ["ReadMarketData"], ["Power Positions"], "blotter_view without ReadTrades");
        ExpectInvalid(blotterLanding, ["ReadMarketData", "ReadTrades"], [], "blotter_view not in saved blotter views");

        // Group count and entry count bounds.
        var nineGroups = Json(new
        {
            version = 1,
            name = "Too Many Groups",
            basePreset = (string?)null,
            schedulingDesk = (string?)null,
            landing = new { kind = "page", target = "dashboard" },
            sidebar = new
            {
                groups = new[] { "dashboard", "new-trade", "futures", "options", "lifecycle", "market", "delivery", "interval-series", "exchange-intake" }
                    .Select((p, i) => new { label = $"Group {i + 1}", entries = new[] { new { kind = "page", id = p } } }).ToArray()
            }
        });
        ExpectInvalid(nineGroups, FullTraderPermissions, [], "more than 8 groups");

        var seventeenEntries = Json(new
        {
            version = 1,
            name = "Too Many Entries",
            basePreset = (string?)null,
            schedulingDesk = (string?)null,
            landing = new { kind = "page", target = "dashboard" },
            sidebar = new
            {
                groups = new[]
                {
                    new
                    {
                        label = "Crowded",
                        entries = new[]
                        {
                            "dashboard", "new-trade", "futures", "options", "lifecycle", "physical-power",
                            "market", "delivery", "interval-series", "exchange-intake", "curve-marks",
                            "vol-surfaces", "risk", "risk-pnl", "risk-scenarios", "risk-var", "margin"
                        }.Select(p => new { kind = "page", id = p }).ToArray()
                    }
                }
            }
        });
        ExpectInvalid(seventeenEntries, FullTraderPermissions, [], "more than 16 entries in a group");

        // Newly integrated market pages remain available to personal perspectives.
        foreach (var page in new[] { "fx-markets", "iso-auctions" })
        {
            var definition = Json(new
            {
                version = 1, name = "Market Desk", basePreset = (string?)null,
                schedulingDesk = (string?)null,
                landing = new { kind = "page", target = page },
                sidebar = new { groups = new[] { new { label = "Markets", entries = new[] { new { kind = "page", id = page } } } } }
            });
            Perspectives.ValidateDefinition(definition, ["ReadMarketData"], []);
            ExpectInvalid(definition, ["ReadTrades"], [], "market page without ReadMarketData");
        }

        // 2B. Composed multi-pane docks validation (D579).
        var validDockDef = Json(new
        {
            version = 1,
            name = "Power Composed Desk",
            basePreset = "power",
            schedulingDesk = "power",
            landing = new { kind = "dock", dockId = "power-morning" },
            sidebar = new
            {
                groups = new object[]
                {
                    new
                    {
                        label = "Composed desk",
                        entries = new object[]
                        {
                            new { kind = "dock", dockId = "power-morning" },
                            new { kind = "page", id = "futures" },
                        }
                    }
                }
            },
            docks = new object[]
            {
                new
                {
                    id = "power-morning",
                    name = "Power & ISO Morning",
                    panels = new object[]
                    {
                        new
                        {
                            panelId = "positions",
                            kind = "blotter",
                            title = "Positions",
                            config = new { blotterView = "Power Positions", mode = "trades", bookIds = Array.Empty<Guid>(), portfolioIds = Array.Empty<Guid>() },
                            linkChannel = "a"
                        },
                        new
                        {
                            panelId = "curves",
                            kind = "curves",
                            title = (string?)null,
                            config = new { curve = (string?)null, tab = "prices" },
                            linkChannel = "a"
                        },
                        new
                        {
                            panelId = "iso",
                            kind = "iso_auctions",
                            title = "ISO Auctions",
                            config = new { isoMarket = (string?)null, view = "lmp" },
                            linkChannel = "b"
                        },
                        new
                        {
                            panelId = "risk",
                            kind = "risk_jobs",
                            title = "Risk Runs",
                            config = new { view = "run_history" },
                            linkChannel = "a"
                        }
                    },
                    arrangement = new
                    {
                        layout = new
                        {
                            kind = "split",
                            direction = "row",
                            ratio = 0.55,
                            children = new object[]
                            {
                                new { kind = "group", tabs = new[] { "positions" }, active = "positions" },
                                new
                                {
                                    kind = "split",
                                    direction = "column",
                                    ratio = 0.5,
                                    children = new object[]
                                    {
                                        new { kind = "group", tabs = new[] { "curves", "iso" }, active = "curves" },
                                        new { kind = "group", tabs = new[] { "risk" }, active = "risk" }
                                    }
                                }
                            }
                        },
                        collapsed = Array.Empty<string>()
                    }
                }
            }
        });
        var parsedDock = Perspectives.ValidateDefinition(validDockDef, FullTraderPermissions, ["Power Positions"]);
        if (parsedDock.Docks.Length != 1 || parsedDock.Docks[0].Id != "power-morning" || parsedDock.Docks[0].Panels.Length != 4
            || parsedDock.Landing.Kind != "dock" || parsedDock.Landing.DockId != "power-morning")
            throw new Exception("Valid composed dock perspective parsed unexpectedly.");

        // Empty docks array is allowed when no dock sidebar entries are listed.
        var emptyDocks = JsonDocument.Parse("""{"version":1,"name":"No Docks","basePreset":null,"schedulingDesk":null,"docks":[],"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""").RootElement;
        Perspectives.ValidateDefinition(emptyDocks, FullTraderPermissions, []);

        // Permission & missing blotterView checks on dock panels.
        ExpectInvalid(validDockDef, ["ReadMarketData", "ReadTrades"], ["Power Positions"], "dock risk_jobs panel without RunScenario");
        ExpectInvalid(validDockDef, FullTraderPermissions, [], "dock blotter panel referencing missing blotterView");

        // Invalid dock payloads: null docks, orphan dock, depth > 3, bad ratio, missing panel in arrangement, all collapsed, D79 date field, bad channel, >6 panels, >8 docks.
        foreach (var (payload, reason) in new (string, string)[]
        {
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"page","id":"market"}]}]}}""", "null docks"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"Orphan","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":null}],"arrangement":{"layout":{"kind":"group","tabs":["c1"],"active":"c1"},"collapsed":[]}}],"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"page","id":"market"}]}]}}""", "orphan dock not in sidebar"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"Bad_Id","name":"Bad","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":null}],"arrangement":{"layout":{"kind":"group","tabs":["c1"],"active":"c1"},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"Bad_Id"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"Bad_Id"}]}]}}""", "invalid dock id slug"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"Bad Ratio","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":null},{"panelId":"j1","kind":"jobs","title":null,"config":{},"linkChannel":null}],"arrangement":{"layout":{"kind":"split","direction":"row","ratio":0.99,"children":[{"kind":"group","tabs":["c1"],"active":"c1"},{"kind":"group","tabs":["j1"],"active":"j1"}]},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "split ratio above 0.95"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"All Collapsed","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":null}],"arrangement":{"layout":{"kind":"group","tabs":["c1"],"active":"c1"},"collapsed":["c1"]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "all active groups collapsed"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"Bad Channel","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":"z"}],"arrangement":{"layout":{"kind":"group","tabs":["c1"],"active":"c1"},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "invalid linkChannel z"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"D79 Date","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices","asOf":"2026-10-30"},"linkChannel":null}],"arrangement":{"layout":{"kind":"group","tabs":["c1"],"active":"c1"},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "D79 financial date in panel config"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"Missing Tab","panels":[{"panelId":"c1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":null},{"panelId":"j1","kind":"jobs","title":null,"config":{},"linkChannel":null}],"arrangement":{"layout":{"kind":"group","tabs":["c1"],"active":"c1"},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "panel missing from arrangement"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"Too Deep","panels":[{"panelId":"p1","kind":"curves","title":null,"config":{"curve":null,"tab":"prices"},"linkChannel":null},{"panelId":"p2","kind":"jobs","title":null,"config":{},"linkChannel":null},{"panelId":"p3","kind":"iso_auctions","title":null,"config":{"isoMarket":null,"view":"lmp"},"linkChannel":null},{"panelId":"p4","kind":"parties","title":null,"config":{"kind":"counterparty"},"linkChannel":null},{"panelId":"p5","kind":"risk_jobs","title":null,"config":{"view":"reports"},"linkChannel":null}],"arrangement":{"layout":{"kind":"split","direction":"row","ratio":0.5,"children":[{"kind":"group","tabs":["p1"],"active":"p1"},{"kind":"split","direction":"column","ratio":0.5,"children":[{"kind":"group","tabs":["p2"],"active":"p2"},{"kind":"split","direction":"row","ratio":0.5,"children":[{"kind":"group","tabs":["p3"],"active":"p3"},{"kind":"split","direction":"column","ratio":0.5,"children":[{"kind":"group","tabs":["p4"],"active":"p4"},{"kind":"group","tabs":["p5"],"active":"p5"}]}]}]}]},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "split depth > 3"),
            ("""{"version":1,"name":"D","basePreset":null,"schedulingDesk":null,"docks":[{"id":"d1","name":"Unregistered Kind","panels":[{"panelId":"p1","kind":"facility_quantities","title":null,"config":{},"linkChannel":null}],"arrangement":{"layout":{"kind":"group","tabs":["p1"],"active":"p1"},"collapsed":[]}}],"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"M","entries":[{"kind":"dock","dockId":"d1"}]}]}}""", "unregistered composable panel kind"),
        })
        {
            ExpectInvalid(JsonDocument.Parse(payload).RootElement, FullTraderPermissions, ["Power Positions"], reason);
        }

        // >6 panels per dock refused.
        var sevenPanelsDock = Json(new
        {
            version = 1, name = "Seven Panels", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Desk", entries = new[] { new { kind = "dock", dockId = "d1" } } } } },
            docks = new[]
            {
                new
                {
                    id = "d1", name = "Crowded Dock",
                    panels = Enumerable.Range(1, 7).Select(i => new { panelId = $"p{i}", kind = "jobs", title = (string?)null, config = new { }, linkChannel = (string?)null }).ToArray(),
                    arrangement = new { layout = new { kind = "group", tabs = Enumerable.Range(1, 7).Select(i => $"p{i}").ToArray(), active = "p1" }, collapsed = Array.Empty<string>() }
                }
            }
        });
        ExpectInvalid(sevenPanelsDock, FullTraderPermissions, [], "more than 6 panels in a dock");

        // >8 docks per perspective refused.
        var nineDocks = Json(new
        {
            version = 1, name = "Nine Docks", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Docks", entries = Enumerable.Range(1, 9).Select(i => new { kind = "dock", dockId = $"d{i}" }).ToArray() } } },
            docks = Enumerable.Range(1, 9).Select(i => new
            {
                id = $"d{i}", name = $"Dock {i}",
                panels = new[] { new { panelId = "p1", kind = "jobs", title = (string?)null, config = new { }, linkChannel = (string?)null } },
                arrangement = new { layout = new { kind = "group", tabs = new[] { "p1" }, active = "p1" }, collapsed = Array.Empty<string>() }
            }).ToArray()
        });
        ExpectInvalid(nineDocks, FullTraderPermissions, [], "more than 8 docks");

        // Adversarial review regressions: parties requires ReadMarketData+ReadTradeParties;
        // uppercase UUIDs, invalid curve code, blotter pivot mode, channel on non-channel jobs panel,
        // and >128 total scope UUIDs across dock panels are all refused.
        var partiesOnlyPanels = Perspectives.AvailableComposablePanels(["ReadTradeParties"]).Select(p => p.Kind).ToArray();
        if (partiesOnlyPanels.Contains("parties"))
            throw new Exception("Parties composable panel must require ReadMarketData in addition to ReadTradeParties.");

        var uppercaseUuidDock = Json(new
        {
            version = 1, name = "Upper UUID", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Desk", entries = new[] { new { kind = "dock", dockId = "d1" } } } } },
            docks = new[]
            {
                new
                {
                    id = "d1", name = "Desk",
                    panels = new[] { new { panelId = "b1", kind = "blotter", title = (string?)null, config = new { blotterView = (string?)null, mode = "trades", bookIds = new[] { Guid.NewGuid().ToString("D").ToUpperInvariant() }, portfolioIds = Array.Empty<string>() }, linkChannel = "a" } },
                    arrangement = new { layout = new { kind = "group", tabs = new[] { "b1" }, active = "b1" }, collapsed = Array.Empty<string>() }
                }
            }
        });
        ExpectInvalid(uppercaseUuidDock, FullTraderPermissions, [], "uppercase UUID in blotter bookIds");

        var pivotModeDock = Json(new
        {
            version = 1, name = "Pivot Dock", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Desk", entries = new[] { new { kind = "dock", dockId = "d1" } } } } },
            docks = new[]
            {
                new
                {
                    id = "d1", name = "Desk",
                    panels = new[] { new { panelId = "b1", kind = "blotter", title = (string?)null, config = new { blotterView = (string?)null, mode = "pivot", bookIds = Array.Empty<string>(), portfolioIds = Array.Empty<string>() }, linkChannel = "a" } },
                    arrangement = new { layout = new { kind = "group", tabs = new[] { "b1" }, active = "b1" }, collapsed = Array.Empty<string>() }
                }
            }
        });
        ExpectInvalid(pivotModeDock, FullTraderPermissions, [], "unsupported pivot mode on composed blotter panel");

        var badCurveCodeDock = Json(new
        {
            version = 1, name = "Bad Curve", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Desk", entries = new[] { new { kind = "dock", dockId = "d1" } } } } },
            docks = new[]
            {
                new
                {
                    id = "d1", name = "Desk",
                    panels = new[] { new { panelId = "c1", kind = "curves", title = (string?)null, config = new { curve = "bad curve!", tab = "prices" }, linkChannel = "a" } },
                    arrangement = new { layout = new { kind = "group", tabs = new[] { "c1" }, active = "c1" }, collapsed = Array.Empty<string>() }
                }
            }
        });
        ExpectInvalid(badCurveCodeDock, FullTraderPermissions, [], "invalid curve code characters in curves panel config");

        var linkedJobsDock = Json(new
        {
            version = 1, name = "Linked Jobs", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Desk", entries = new[] { new { kind = "dock", dockId = "d1" } } } } },
            docks = new[]
            {
                new
                {
                    id = "d1", name = "Desk",
                    panels = new[] { new { panelId = "j1", kind = "jobs", title = (string?)null, config = new { }, linkChannel = "a" } },
                    arrangement = new { layout = new { kind = "group", tabs = new[] { "j1" }, active = "j1" }, collapsed = Array.Empty<string>() }
                }
            }
        });
        ExpectInvalid(linkedJobsDock, FullTraderPermissions, [], "linkChannel on SupportsChannels=false panel");

        var bloatedScopeDock = Json(new
        {
            version = 1, name = "Scope Budget", basePreset = (string?)null, schedulingDesk = (string?)null,
            landing = new { kind = "dock", dockId = "d1" },
            sidebar = new { groups = new[] { new { label = "Desk", entries = new[] { new { kind = "dock", dockId = "d1" } } } } },
            docks = new[]
            {
                new
                {
                    id = "d1", name = "Desk",
                    panels = new[]
                    {
                        new { panelId = "b1", kind = "blotter", title = (string?)null, config = new { blotterView = (string?)null, mode = "trades", bookIds = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid().ToString("D")).ToArray(), portfolioIds = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid().ToString("D")).ToArray() }, linkChannel = (string?)null },
                        new { panelId = "b2", kind = "blotter", title = (string?)null, config = new { blotterView = (string?)null, mode = "trades", bookIds = new[] { Guid.NewGuid().ToString("D") }, portfolioIds = Array.Empty<string>() }, linkChannel = (string?)null }
                    },
                    arrangement = new { layout = new { kind = "group", tabs = new[] { "b1", "b2" }, active = "b1" }, collapsed = Array.Empty<string>() }
                }
            }
        });
        ExpectInvalid(bloatedScopeDock, FullTraderPermissions, [], "more than 128 total scope UUIDs in one dock");

        // 3. Permission parity & built-in presets filtering (including composable panels and preset desk docks).
        var viewerPages = Perspectives.AvailablePages(["ReadMarketData"]).Select(p => p.Id).Order().ToArray();
        var expectedViewer = new[] { "curve-marks", "dashboard", "delivery", "exchange-intake", "fx-markets", "interval-series", "iso-auctions", "jobs", "market", "reference" };
        if (!viewerPages.SequenceEqual(expectedViewer))
            throw new Exception($"Viewer available pages mismatch: {string.Join(", ", viewerPages)}");

        var viewerPanels = Perspectives.AvailableComposablePanels(["ReadMarketData"]).Select(p => p.Kind).Order().ToArray();
        if (!viewerPanels.SequenceEqual(["curves", "iso_auctions", "jobs"]))
            throw new Exception($"Viewer composable panels mismatch: {string.Join(", ", viewerPanels)}");
        var fullPanels = Perspectives.AvailableComposablePanels(FullTraderPermissions).Select(p => p.Kind).Order().ToArray();
        if (!fullPanels.SequenceEqual(["blotter", "curves", "iso_auctions", "jobs", "parties", "risk_jobs"]))
            throw new Exception($"Full trader composable panels mismatch: {string.Join(", ", fullPanels)}");

        var adminPages = Perspectives.AvailablePages(["ManageAccess", "ManageIdentities"]).Select(p => p.Id).Order().ToArray();
        if (!adminPages.SequenceEqual(["admin", "jobs"]))
            throw new Exception($"Admin available pages mismatch: {string.Join(", ", adminPages)}");

        var aiPages = Perspectives.AvailablePages(["ManageAgents"]).Select(p => p.Id).Order().ToArray();
        if (!aiPages.SequenceEqual(["ai", "jobs"]))
            throw new Exception($"AI admin available pages mismatch: {string.Join(", ", aiPages)}");

        var adminPresets = Perspectives.BuiltInPresets(["ManageAccess", "ManageIdentities"]).Select(p => p.Code).ToArray();
        if (!adminPresets.SequenceEqual(["all"]))
            throw new Exception($"Admin should only see All preset, saw: {string.Join(", ", adminPresets)}");

        var traderBuiltIns = Perspectives.BuiltInPresets(FullTraderPermissions);
        var traderPresets = traderBuiltIns.Select(p => p.Code).ToArray();
        if (!traderPresets.SequenceEqual(["all", "power", "gas", "crude", "lng", "risk_settlements"]))
            throw new Exception($"Full trader presets mismatch: {string.Join(", ", traderPresets)}");
        var powerPreset = traderBuiltIns.Single(p => p.Code == "power");
        var powerPresetPages = powerPreset.Groups.SelectMany(g => g.Entries).Where(e => e.Kind == "page").Select(e => e.Id).ToArray();
        if (!powerPresetPages.Contains("iso-auctions"))
            throw new Exception("Power & ISO preset must include ISO LMPs & auctions (iso-auctions).");
        if (powerPreset.Docks.Length != 1 || powerPreset.Docks[0].Id != "power-desk"
            || !powerPreset.Docks[0].Panels.Select(p => p.Kind).SequenceEqual(["blotter", "curves", "iso_auctions"]))
            throw new Exception("Power & ISO preset must include its composed desk dock.");
        var riskPreset = traderBuiltIns.Single(p => p.Code == "risk_settlements");
        var riskPresetPages = riskPreset.Groups.SelectMany(g => g.Entries).Where(e => e.Kind == "page").Select(e => e.Id).ToArray();
        if (!riskPresetPages.Contains("fx-markets"))
            throw new Exception("Risk & Settlements preset must include FX markets (fx-markets).");
        if (riskPreset.Docks.Length != 1 || riskPreset.Docks[0].Id != "risk-desk")
            throw new Exception("Risk & Settlements preset must include its composed desk dock.");

        var viewerPowerPreset = Perspectives.BuiltInPresets(["ReadMarketData"]).Single(p => p.Code == "power");
        if (viewerPowerPreset.Docks.Length != 1 || !viewerPowerPreset.Docks[0].Panels.Select(p => p.Kind).SequenceEqual(["curves", "iso_auctions"]))
            throw new Exception("Viewer Power & ISO preset dock must omit blotter when ReadTrades is absent.");

        var tradeOnlyPresets = Perspectives.BuiltInPresets(["ReadMarketData", "ReadTrades"]).Select(p => p.Code).ToArray();
        if (tradeOnlyPresets.Contains("risk_settlements"))
            throw new Exception("Risk & Settlements preset must not appear without RunScenario or ReadSettlementStatements.");

        // 4. Unavailable entry detection when permissions or Blotter views change after save (including dock panels).
        var unavailable = Perspectives.FindUnavailableEntries(valid, ["ReadMarketData", "ReadTrades"], []);
        var reasons = unavailable.Select(u => (u.Kind, u.Id ?? u.Name, u.Reason)).OrderBy(x => x.Item2).ToArray();
        if (reasons.Length != 3
            || !reasons.Contains(("blotter_view", "Power Positions", "blotter_view_missing"))
            || !reasons.Contains(("page", "physical-power", "permission_unavailable"))
            || !reasons.Contains(("page", "risk-scenarios", "permission_unavailable")))
            throw new Exception($"Unavailable entry detection mismatch: {JsonSerializer.Serialize(unavailable)}");

        var dockUnavailable = Perspectives.FindUnavailableEntries(validDockDef, ["ReadMarketData", "ReadTrades"], []);
        var dockReasons = dockUnavailable.Select(u => (u.Kind, u.Id, u.Reason)).OrderBy(x => x.Id).ToArray();
        if (dockReasons.Length != 2
            || !dockReasons.Contains(("dock_panel", "power-morning/positions", "blotter_view_missing"))
            || !dockReasons.Contains(("dock_panel", "power-morning/risk", "permission_unavailable")))
            throw new Exception($"Unavailable dock panel detection mismatch: {JsonSerializer.Serialize(dockUnavailable)}");

        // Lone UTF-16 surrogate and duplicate JSON property keys must be refused cleanly.
        var surrogateJson = "{\"version\":1,\"name\":\"Bad\\uD800Name\",\"basePreset\":null,\"schedulingDesk\":null,\"landing\":{\"kind\":\"page\",\"target\":\"market\"},\"sidebar\":{\"groups\":[{\"label\":\"Markets\",\"entries\":[{\"kind\":\"page\",\"id\":\"market\"}]}]}}";
        ExpectInvalid(JsonDocument.Parse(surrogateJson).RootElement, FullTraderPermissions, [], "lone UTF-16 surrogate in name");
        var duplicateKeyJson = "{\"version\":1,\"name\":\"A\",\"name\":\"B\",\"basePreset\":null,\"schedulingDesk\":null,\"landing\":{\"kind\":\"page\",\"target\":\"market\"},\"sidebar\":{\"groups\":[{\"label\":\"Markets\",\"entries\":[{\"kind\":\"page\",\"id\":\"market\"}]}]}}";
        ExpectInvalid(JsonDocument.Parse(duplicateKeyJson).RootElement, FullTraderPermissions, [], "duplicate JSON property keys");

        // 5. Plain-language assistant proposal preview (create, update/rename, and composed docks).
        var saveBody = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(),
            id = (Guid?)null,
            expectedVersion = (Guid?)null,
            activate = true,
            definition = valid
        }, JsonSerializerOptions.Web))!;
        var preview = Perspectives.BuildSavePreview(saveBody, FullTraderPermissions, ["Power Positions"]);
        if (preview["action"]?.GetValue<string>() != "create"
            || preview["name"]?.GetValue<string>() != "Power & Risk Desk"
            || preview["activate"]?.GetValue<bool>() != true
            || preview["landing"]?.GetValue<string>() != "Operating facilities"
            || preview["schedulingDesk"]?.GetValue<string>() != "Power"
            || preview["hiddenPages"]?.AsArray().Count == 0
            || preview["missingBlotterViews"]?.AsArray().Count != 0
            || preview["unauthorizedPages"]?.AsArray().Count != 0)
            throw new Exception($"Unexpected save preview: {preview.ToJsonString()}");

        var dockSaveBody = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(),
            id = (Guid?)null,
            expectedVersion = (Guid?)null,
            activate = true,
            definition = validDockDef
        }, JsonSerializerOptions.Web))!;
        var dockPreview = Perspectives.BuildSavePreview(dockSaveBody, ["ReadMarketData", "ReadTrades"], []);
        if (dockPreview["landing"]?.GetValue<string>() != "Composed dock: Power & ISO Morning"
            || dockPreview["docks"]?.AsArray().Count != 1
            || dockPreview["unauthorizedPanels"]?.AsArray().Count != 1
            || dockPreview["missingBlotterViews"]?.AsArray().Count != 1)
            throw new Exception($"Unexpected dock save preview: {dockPreview.ToJsonString()}");

        var updateBody = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(),
            id = Guid.NewGuid(),
            expectedVersion = Guid.NewGuid(),
            activate = false,
            definition = valid
        }, JsonSerializerOptions.Web))!;
        var updatePreview = Perspectives.BuildSavePreview(updateBody, FullTraderPermissions, ["Power Positions"], existingName: "Daily Gas Desk", targetFound: true, versionMatches: false);
        if (updatePreview["action"]?.GetValue<string>() != "update"
            || updatePreview["existingName"]?.GetValue<string>() != "Daily Gas Desk"
            || updatePreview["targetFound"]?.GetValue<bool>() != true
            || updatePreview["versionMatches"]?.GetValue<bool>() != false)
            throw new Exception($"Unexpected update preview: {updatePreview.ToJsonString()}");

        // 6. Assistant operation catalog & discovery contract.
        var catalogOp = AssistantOperations.RequireRead("perspectives.catalog_v1");
        if (catalogOp.Page != Perspectives.Page || catalogOp.Method != "GET" || catalogOp.RequiresApproval || !catalogOp.CurrentOnly || catalogOp.NeedsFinancialContext)
            throw new Exception("perspectives.catalog_v1 classification mismatch.");

        foreach (var writeId in new[] { "perspectives.save_v1", "perspectives.select_v1" })
        {
            var writeOp = AssistantOperations.Find(writeId);
            if (writeOp is not { Page: Perspectives.Page, Method: "POST", RequiresApproval: true, CurrentOnly: true, NeedsFinancialContext: false })
                throw new Exception($"{writeId} must require approval in current working context without financial context.");
            try
            {
                AssistantOperations.RequireRead(writeId);
                throw new Exception($"{writeId} must not be callable as a read.");
            }
            catch (ToolRefusal e) when (e.Code == "approval_required") { }
        }

        if (AssistantOperations.Find("perspectives.delete_v1") is not null)
            throw new Exception("Perspective deletion must stay outside the assistant operation catalog.");

        var discover = AgentTools.Parse("discover_page_operations", Json(new { page = Perspectives.Page, panelId = (string?)null, operation = (string?)null }));
        if (discover.Operation.Id != "workspace.discover_v1")
            throw new Exception("discover_page_operations must accept the perspectives page.");

        Console.WriteLine("PASS perspectives: schema validation, composed docks, permission parity, presets, unavailable detection, review preview, and assistant operations");
    }
}
