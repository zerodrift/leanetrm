using System.Collections.Immutable;
using System.Text.Json;
using OpenEtrm.Api;
using OpenEtrm.MarketData;

static class TradeQueryChecks
{
    private static JsonElement Json(object value) =>
        JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonElement RawJson(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static void ExpectError(Action action, string expectedCode, string label)
    {
        try
        {
            action();
        }
        catch (MarketDataException ex) when (ex.Code == expectedCode)
        {
            return;
        }
        throw new Exception($"Expected MarketDataException('{expectedCode}') for: {label}");
    }

    public static void Run()
    {
        // 1. D570 modular registry registers all 21 product families across all 5 modules with zero duplicates.
        var registry = new TradeQueryRegistry();
        registry.Register(
            CoreTradeQueryContributor.Instance,
            PowerTradeQueryContributor.Instance,
            GasTradeQueryContributor.Instance,
            CrudeTradeQueryContributor.Instance,
            LngTradeQueryContributor.Instance);

        string[] expectedProducts =
        [
            "future", "financial_swap", "heat_rate", "futures_option", "fx_forward", "fx_swap",
            "ppa", "operating_right", "rec_forward", "heat_rate_call", "iso_ftr_obligation", "iso_ftr_option", "iso_arr", "iso_virtual",
            "physical_gas", "gas_storage", "physical_gas_park_loan", "physical_gas_park_custody", "physical_gas_transport",
            "physical_crude", "physical_lng"
        ];
        if (registry.Contributors.Length != 5 || registry.Products.Count != expectedProducts.Length)
            throw new Exception($"Expected 5 contributors and {expectedProducts.Length} registered products, found {registry.Contributors.Length} / {registry.Products.Count}.");
        var allowed = registry.ProductCodes;
        foreach (var code in expectedProducts)
        {
            if (!allowed.Contains(code))
                throw new Exception($"Missing registered product '{code}'.");
        }

        // 2. Canonicalization, whole-book scope detection, and deterministic predicateDigest.
        var bookA = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var bookB = Guid.Parse("20000000-0000-0000-0000-000000000002");
        var le1 = Guid.Parse("30000000-0000-0000-0000-000000000001");
        var cp1 = Guid.Parse("40000000-0000-0000-0000-000000000001");
        var tr1 = Guid.Parse("50000000-0000-0000-0000-000000000001");

        var whole1 = TradeQuery.Parse(Json(new { version = 1, mode = "query" }), allowed);
        var whole2 = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { } }), allowed);
        if (!whole1.IsWholeBookScope || !whole2.IsWholeBookScope)
            throw new Exception("Unfiltered query mode must be IsWholeBookScope.");
        if (whole1.PredicateDigest != whole2.PredicateDigest || whole1.CanonicalJson != whole2.CanonicalJson)
            throw new Exception("Omitted filters and empty filters {} must produce identical canonical digest.");

        var qA = TradeQuery.Parse(Json(new
        {
            version = 1,
            mode = "query",
            scope = new { bookIds = new[] { bookB, bookA } },
            filters = new
            {
                instrumentTypes = new[] { "heat_rate", "financial_swap" },
                commodities = new { op = "all_in", codes = new[] { "power", "natural_gas" } },
                currencies = new[] { "usd", "eur" },
                tradeReferences = new { op = "in", values = new[] { 25, 10 } },
                lifecycleStatuses = new[] { "terminated", "active" },
            }
        }), allowed);
        var qB = TradeQuery.Parse(Json(new
        {
            version = 1,
            mode = "query",
            scope = new { bookIds = new[] { bookA, bookB } },
            filters = new
            {
                instrumentTypes = new[] { "financial_swap", "heat_rate" },
                commodities = new { op = "all_in", codes = new[] { "natural_gas", "power" } },
                currencies = new[] { "eur", "usd" },
                tradeReferences = new { op = "in", values = new[] { 10, 25 } },
                lifecycleStatuses = new[] { "active", "terminated" },
            }
        }), allowed);
        if (qA.IsWholeBookScope)
            throw new Exception("Filtered query must NOT be IsWholeBookScope.");
        if (qA.PredicateDigest != qB.PredicateDigest || qA.CanonicalJson != qB.CanonicalJson)
            throw new Exception("Semantically identical queries with reordered arrays must produce identical predicateDigest.");

        var explicitQ = TradeQuery.Parse(Json(new
        {
            version = 1,
            mode = "explicit_trades",
            tradeIds = new[] { bookB, bookA },
        }), allowed);
        if (explicitQ.IsWholeBookScope)
            throw new Exception("explicit_trades mode must NOT be IsWholeBookScope.");

        // 3. Strict validation refusals (unknown fields, duplicate keys, D79 temporal fields, bad bounds).
        ExpectError(() => TradeQuery.Parse(Json(new { version = 2, mode = "query" }), allowed), "trade_query_invalid", "wrong version");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "all" }), allowed), "trade_query_invalid", "unknown mode");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", asOf = "2026-01-01" }), allowed), "trade_query_invalid", "D79 extra field asOf");
        ExpectError(() => TradeQuery.Parse(RawJson("""{"version":1,"mode":"query","mode":"query"}"""), allowed), "trade_query_invalid", "duplicate JSON key");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", tradeIds = new[] { bookA } }), allowed), "trade_query_invalid", "tradeIds in query mode");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "explicit_trades" }), allowed), "trade_query_invalid", "missing tradeIds in explicit mode");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "explicit_trades", tradeIds = new[] { bookA }, filters = new { currencies = new[] { "usd" } } }), allowed), "trade_query_invalid", "filters in explicit mode");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "explicit_trades", tradeIds = new[] { Guid.Empty } }), allowed), "trade_query_invalid", "empty Guid");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "explicit_trades", tradeIds = new[] { bookA, bookA } }), allowed), "trade_query_invalid", "duplicate tradeIds");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { instrumentTypes = new[] { "nonexistent_product" } } }), allowed), "trade_query_invalid", "unknown instrumentType");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { currencies = new[] { "USD" } } }), allowed), "trade_query_invalid", "uppercase currency code");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { commodities = new { op = "xor", codes = new[] { "power" } } } }), allowed), "trade_query_invalid", "unknown commodity op");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { tradeDate = new { from = "2026-06-01", to = "2026-05-01" } } }), allowed), "trade_query_invalid", "reversed tradeDate");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { tradeDate = new { } } }), allowed), "trade_query_invalid", "empty tradeDate");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { deliveryWindow = new { op = "near", from = "2026-01-01", to = "2026-03-01" } } }), allowed), "trade_query_invalid", "unknown delivery op");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { tradeReferences = new { op = "range", from = 20, to = 10 } } }), allowed), "trade_query_invalid", "reversed ref range");
        ExpectError(() => TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { lifecycleStatuses = new[] { "draft" } } }), allowed), "trade_query_invalid", "unofficial draft status");
        ExpectError(() => TradeQuery.ParseSavedDefinition(Json(new { version = 1, name = "Bad\nName", query = new { version = 1, mode = "query" } }), allowed), "trade_query_invalid", "control char in saved name");
        ExpectError(() => TradeQuery.ParseSavedDefinition(Json(new { version = 1, name = "Valid", extra = 1, query = new { version = 1, mode = "query" } }), allowed), "trade_query_invalid", "extra saved field");

        // 4. Predicate evaluation: multi-commodity any_in vs all_in, all 4 deliveryWindow ops, FX currencies, lifecycle, refs.
        var hrTrade = new TradeQueryCandidate(
            TradeId: Guid.Parse("a0000000-0000-0000-0000-000000000001"),
            Revision: 2,
            BookId: bookA,
            Product: "heat_rate",
            TradeReference: 105,
            TradeDate: new DateOnly(2026, 2, 10),
            LegalEntityId: le1,
            CounterpartyId: cp1,
            TraderId: tr1,
            Commodities: ["natural_gas", "power"],
            Currencies: ["usd"],
            DeliveryFrom: new DateOnly(2026, 7, 1),
            DeliveryTo: new DateOnly(2026, 9, 30),
            MaturityDate: new DateOnly(2026, 10, 15),
            LifecycleStatus: "active");
        var powerOnly = hrTrade with
        {
            TradeId = Guid.Parse("a0000000-0000-0000-0000-000000000002"),
            Product = "future",
            TradeReference = 106,
            Commodities = ["power"],
            DeliveryFrom = new DateOnly(2026, 8, 1),
            DeliveryTo = new DateOnly(2026, 8, 31),
            MaturityDate = new DateOnly(2026, 8, 31),
        };
        var terminatedPpa = hrTrade with
        {
            TradeId = Guid.Parse("a0000000-0000-0000-0000-000000000003"),
            Product = "ppa",
            TradeReference = 107,
            Commodities = ["power"],
            DeliveryFrom = null,
            DeliveryTo = null,
            MaturityDate = null,
            LifecycleStatus = "terminated",
        };
        var fxSwap = hrTrade with
        {
            TradeId = Guid.Parse("a0000000-0000-0000-0000-000000000004"),
            Product = "fx_swap",
            TradeReference = 108,
            Commodities = [],
            Currencies = ["eur", "usd"],
            DeliveryFrom = new DateOnly(2026, 3, 1),
            DeliveryTo = new DateOnly(2026, 6, 1),
            MaturityDate = new DateOnly(2026, 6, 1),
        };

        var allInQuery = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { commodities = new { op = "all_in", codes = new[] { "power", "natural_gas" } } } }), allowed);
        if (!TradeQuery.Matches(hrTrade, allInQuery) || TradeQuery.Matches(powerOnly, allInQuery) || TradeQuery.Matches(fxSwap, allInQuery))
            throw new Exception("commodities.all_in failed multi-commodity check.");

        var anyInQuery = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { commodities = new { op = "any_in", codes = new[] { "power", "crude" } } } }), allowed);
        if (!TradeQuery.Matches(hrTrade, anyInQuery) || !TradeQuery.Matches(powerOnly, anyInQuery) || TradeQuery.Matches(fxSwap, anyInQuery))
            throw new Exception("commodities.any_in failed check.");

        var overlapsQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { deliveryWindow = new { op = "overlaps", from = "2026-09-15", to = "2026-10-15" } } }), allowed);
        if (!TradeQuery.Matches(hrTrade, overlapsQ) || TradeQuery.Matches(powerOnly, overlapsQ) || TradeQuery.Matches(terminatedPpa, overlapsQ))
            throw new Exception("deliveryWindow.overlaps failed check.");

        var containedQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { deliveryWindow = new { op = "contained_within", from = "2026-07-15", to = "2026-09-15" } } }), allowed);
        if (TradeQuery.Matches(hrTrade, containedQ) || !TradeQuery.Matches(powerOnly, containedQ))
            throw new Exception("deliveryWindow.contained_within failed check.");

        var startsQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { deliveryWindow = new { op = "starts_between", from = "2026-07-01", to = "2026-07-15" } } }), allowed);
        if (!TradeQuery.Matches(hrTrade, startsQ) || TradeQuery.Matches(powerOnly, startsQ))
            throw new Exception("deliveryWindow.starts_between failed check.");

        var endsQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { deliveryWindow = new { op = "ends_between", from = "2026-08-15", to = "2026-09-01" } } }), allowed);
        if (TradeQuery.Matches(hrTrade, endsQ) || !TradeQuery.Matches(powerOnly, endsQ))
            throw new Exception("deliveryWindow.ends_between failed check.");

        var fxCurrQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { currencies = new[] { "eur" } } }), allowed);
        if (!TradeQuery.Matches(fxSwap, fxCurrQ) || TradeQuery.Matches(hrTrade, fxCurrQ))
            throw new Exception("currencies filter failed on multi-currency FX swap.");

        var termQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { lifecycleStatuses = new[] { "terminated" } } }), allowed);
        if (!TradeQuery.Matches(terminatedPpa, termQ) || TradeQuery.Matches(hrTrade, termQ))
            throw new Exception("lifecycleStatuses filter failed.");

        var refRangeQ = TradeQuery.Parse(Json(new { version = 1, mode = "query", filters = new { tradeReferences = new { op = "range", from = 105, to = 106 } } }), allowed);
        if (!TradeQuery.Matches(hrTrade, refRangeQ) || !TradeQuery.Matches(powerOnly, refRangeQ) || TradeQuery.Matches(terminatedPpa, refRangeQ))
            throw new Exception("tradeReferences.range filter failed.");

        // 5. Resolved set digest is order-independent and sensitive to revision bumps.
        var digest1 = TradeQuery.ComputeResolvedSetDigest([hrTrade, powerOnly]);
        var digest2 = TradeQuery.ComputeResolvedSetDigest([powerOnly, hrTrade]);
        var digestBumped = TradeQuery.ComputeResolvedSetDigest([hrTrade with { Revision = 3 }, powerOnly]);
        if (digest1 != digest2 || digest1 == digestBumped)
            throw new Exception("ComputeResolvedSetDigest order independence or revision sensitivity failed.");

        // 6. Owner Decision #6: cross-product omission vs explicit product denial.
        var basePerms = new HashSet<string>(["ReadTrades", "ReadMarketData"], StringComparer.Ordinal);
        var (gasActive, gasOmitted) = TradeQueryCandidateReader.ResolveModuleAuthorization(
            GasTradeQueryContributor.Instance.Products, null, basePerms);
        if (gasActive is null || !gasActive.Contains("physical_gas") || gasActive.Contains("physical_gas_park_loan") || gasActive.Contains("physical_gas_park_custody"))
            throw new Exception("Gas cross-product resolution must keep physical_gas and omit unauthorized park_loan / park_custody.");
        if (gasOmitted.Length != 2)
            throw new Exception($"Expected 2 omitted gas service products, got {gasOmitted.Length}.");

        ExpectError(
            () => TradeQueryCandidateReader.ResolveModuleAuthorization(
                GasTradeQueryContributor.Instance.Products,
                ImmutableHashSet.Create(StringComparer.Ordinal, "physical_gas_park_loan"),
                basePerms),
            "trade_query_product_denied",
            "explicitly requesting unauthorized physical_gas_park_loan");

        ExpectError(
            () => TradeQueryCandidateReader.ResolveModuleAuthorization(
                PowerTradeQueryContributor.Instance.Products,
                ImmutableHashSet.Create(StringComparer.Ordinal, "operating_right"),
                basePerms),
            "trade_query_product_denied",
            "explicitly requesting unauthorized operating_right without ReadPhysical");

        // 7. Adversarial regressions: allowUnknownProducts preserves predicateDigest for saved-query inspection,
        // and explicit_trades builds an O(1) TradeIdSet.
        var inactiveModuleDef = TradeQuery.ParseSavedDefinition(
            Json(new
            {
                version = 1,
                name = "Future Module Saved Query",
                query = new
                {
                    version = 1,
                    mode = "query",
                    filters = new { instrumentTypes = new[] { "physical_ngl" } },
                },
            }),
            allowed,
            allowUnknownProducts: true);
        if (string.IsNullOrEmpty(inactiveModuleDef.Query.PredicateDigest)
            || inactiveModuleDef.Query.Filters?.InstrumentTypes is not { Length: 1 } inactiveTypes
            || inactiveTypes[0] != "physical_ngl")
            throw new Exception("allowUnknownProducts must preserve predicateDigest and code list for SavedCatalog inspection.");

        if (explicitQ.TradeIdSet is null || !explicitQ.TradeIdSet.Contains(bookA) || !explicitQ.TradeIdSet.Contains(bookB))
            throw new Exception("explicit_trades parsed query must populate O(1) TradeIdSet.");

        // Phase 2: WholeScope helper, per-product TradeIdsFor lookup, and TradeQueryCoverage projection.
        var wholeEl = TradeQuery.WholeScope([bookB, bookA], [bookA]);
        var parsedWhole = TradeQuery.Parse(wholeEl, allowed);
        if (!parsedWhole.IsWholeBookScope
            || !parsedWhole.Scope.BookIds.SequenceEqual(new[] { bookA, bookB }.OrderBy(x => x))
            || !parsedWhole.Scope.PortfolioIds.SequenceEqual([bookA]))
            throw new Exception("TradeQuery.WholeScope must emit a canonical whole-book trade_query_v1 element.");

        var emptyEl = TradeQuery.EmptyQueryElement;
        var parsedEmpty = TradeQuery.Parse(emptyEl, allowed);
        if (!parsedEmpty.IsWholeBookScope || !parsedEmpty.Scope.BookIds.IsEmpty || !parsedEmpty.Scope.PortfolioIds.IsEmpty)
            throw new Exception("TradeQuery.EmptyQueryElement must represent an unconstrained whole-book query.");

        var syntheticResolution = new TradeQueryResolution(
            parsedWhole,
            [bookA, bookB],
            [
                new(bookA, 1, bookA, "future", 101, new(2026, 1, 5), null, null, null, ["natural_gas"], ["usd"], new(2026, 2, 1), new(2026, 2, 28), new(2026, 2, 28), "active"),
                new(bookB, 2, bookB, "financial_swap", 102, new(2026, 1, 6), null, null, null, ["power"], ["usd"], new(2026, 3, 1), new(2026, 3, 31), new(2026, 3, 31), "active"),
            ],
            new Dictionary<string, int>(StringComparer.Ordinal) { ["future"] = 1, ["financial_swap"] = 1 }.ToImmutableDictionary(StringComparer.Ordinal),
            [new("operating_right", "Operating right", "Requires physical read access.")],
            "abc123");
        if (!syntheticResolution.TradeIdsFor("future").SetEquals([bookA])
            || !syntheticResolution.TradeIdsFor("financial_swap", "heat_rate").SetEquals([bookB])
            || !syntheticResolution.TradeIdsFor("ppa").IsEmpty
            || !syntheticResolution.AllTradeIds.SetEquals([bookA, bookB]))
            throw new Exception("TradeQueryResolution.TradeIdsFor must partition matched trade IDs per product cleanly.");

        var coverage = syntheticResolution.ToCoverage();
        if (coverage.PredicateDigest != parsedWhole.PredicateDigest
            || coverage.ResolvedSetSha256 != "abc123"
            || !coverage.IsWholeBookScope
            || coverage.TotalMatchedTrades != 2
            || coverage.OmittedProducts.Length != 1)
            throw new Exception("TradeQueryResolution.ToCoverage must retain digest, resolved set hash, scope flag, counts and omitted products.");

        // Phase 3: ExplicitTrades / FromPreCutoverScope helpers, tuple digest parity, and Risk scope compatibility.
        var explicitEl = TradeQuery.ExplicitTrades([bookB, bookA], [], [hrTrade.TradeId, powerOnly.TradeId]);
        var parsedExplicit = TradeQuery.Parse(explicitEl, allowed);
        if (parsedExplicit.Mode != TradeQuery.ModeExplicitTrades
            || parsedExplicit.IsWholeBookScope
            || !parsedExplicit.TradeIdSet!.SetEquals([hrTrade.TradeId, powerOnly.TradeId]))
            throw new Exception("TradeQuery.ExplicitTrades must emit a canonical explicit_trades query.");

        var fromLegacyNull = TradeQuery.Parse(TradeQuery.FromPreCutoverScope([bookA], [], null), allowed);
        var fromLegacyIds = TradeQuery.Parse(TradeQuery.FromPreCutoverScope([bookA], [], [hrTrade.TradeId]), allowed);
        if (!fromLegacyNull.IsWholeBookScope || fromLegacyIds.Mode != TradeQuery.ModeExplicitTrades)
            throw new Exception("TradeQuery.FromPreCutoverScope must preserve whole-book vs explicit_trades semantics.");

        var tupleDigest = TradeQuery.ComputeResolvedSetDigest([(powerOnly.TradeId, powerOnly.Revision), (hrTrade.TradeId, hrTrade.Revision)]);
        if (tupleDigest != digest1)
            throw new Exception("Tuple ComputeResolvedSetDigest overload must match candidate overload identically.");

        var sameA = TradeQuery.WholeScope([bookA, bookB], []);
        var sameB = TradeQuery.WholeScope([bookB, bookA], []);
        var parsedSameA = TradeQuery.Parse(sameA, allowed);
        var parsedSameB = TradeQuery.Parse(sameB, allowed);
        if (!PortfolioRiskPreview.SameRiskQueryScope(parsedSameA, parsedSameB, [])
            || !PortfolioRiskPreview.CompatibleRiskQueryScope(sameA, sameB)
            || PortfolioRiskPreview.SameRiskQueryScope(parsedSameA, parsedExplicit, [])
            || PortfolioRiskPreview.CompatibleRiskQueryScope(sameA, explicitEl))
            throw new Exception("PortfolioRiskPreview query scope comparison must compare canonical predicate digests.");

        Console.WriteLine("PASS trade-queries: D570 21-product modular registry, trade_query_v1 strict validation, canonical digest, multi-commodity & delivery matching, Decision #6 permission guards, and Phase 2/3 helpers");
    }
}
