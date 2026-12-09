using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Npgsql;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

// Reusable server-side Trade Query contract, canonicalizer, matcher, and D570 modular registry (D580).
// Core never names product-module codes, types, or SQL objects directly: each module registers an
// ITradeQueryContributor at host composition time.

public sealed record TradeQueryProductSpec(
    string Code,
    string Label,
    string Module,
    ImmutableArray<string> ExtraPermissions,
    string? MissingPermissionReason = null);

public sealed record OmittedTradeQueryProduct(
    string Product,
    string Label,
    string Reason);

public sealed record TradeQueryCandidate(
    Guid TradeId,
    int Revision,
    Guid BookId,
    string Product,
    int? TradeReference,
    DateOnly? TradeDate,
    Guid? LegalEntityId,
    Guid? CounterpartyId,
    Guid? TraderId,
    ImmutableArray<string> Commodities,
    ImmutableArray<string> Currencies,
    DateOnly? DeliveryFrom,
    DateOnly? DeliveryTo,
    DateOnly? MaturityDate,
    string LifecycleStatus);

public sealed record TradeQueryContributorResult(
    ImmutableArray<TradeQueryCandidate> Candidates,
    ImmutableArray<OmittedTradeQueryProduct> OmittedProducts);

public interface ITradeQueryContributor
{
    string Module { get; }
    ImmutableArray<TradeQueryProductSpec> Products { get; }
    Task<TradeQueryContributorResult> ReadCandidatesAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        ImmutableArray<Guid> bookIds,
        ImmutableArray<Guid>? tradeIds,
        ImmutableHashSet<string>? requestedProducts,
        HashSet<string> heldPermissions,
        CancellationToken ct);
}

public sealed record TradeQueryScopeSpec(
    ImmutableArray<Guid> PortfolioIds,
    ImmutableArray<Guid> BookIds);

public sealed record TradeQueryCommoditiesFilter(
    string Op,
    ImmutableArray<string> Codes);

public sealed record TradeQueryReferencesFilter(
    string Op,
    ImmutableArray<int> Values,
    int? From,
    int? To);

public sealed record TradeQueryDateRange(
    DateOnly? From,
    DateOnly? To);

public sealed record TradeQueryDeliveryWindow(
    string Op,
    DateOnly From,
    DateOnly To);

public sealed record TradeQueryFiltersSpec(
    ImmutableArray<string>? InstrumentTypes,
    ImmutableArray<Guid>? LegalEntityIds,
    ImmutableArray<Guid>? CounterpartyIds,
    ImmutableArray<Guid>? TraderIds,
    TradeQueryCommoditiesFilter? Commodities,
    ImmutableArray<string>? Currencies,
    TradeQueryReferencesFilter? TradeReferences,
    TradeQueryDateRange? TradeDate,
    TradeQueryDeliveryWindow? DeliveryWindow,
    TradeQueryDateRange? MaturityWindow,
    ImmutableArray<string>? LifecycleStatuses)
{
    public bool IsEmpty =>
        InstrumentTypes is null
        && LegalEntityIds is null
        && CounterpartyIds is null
        && TraderIds is null
        && Commodities is null
        && Currencies is null
        && TradeReferences is null
        && TradeDate is null
        && DeliveryWindow is null
        && MaturityWindow is null
        && LifecycleStatuses is null;
}

public sealed record ParsedTradeQuery(
    int Version,
    string Mode,
    TradeQueryScopeSpec Scope,
    ImmutableArray<Guid>? TradeIds,
    TradeQueryFiltersSpec? Filters,
    string CanonicalJson,
    string PredicateDigest,
    ImmutableHashSet<Guid>? TradeIdSet = null)
{
    public bool IsWholeBookScope => Mode == TradeQuery.ModeQuery && Filters is null;
}

public sealed record ParsedSavedTradeQueryDefinition(
    string Name,
    string? Description,
    ParsedTradeQuery Query,
    string CanonicalJson);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TradeQueryCatalogRequest(
    [property: JsonRequired] FuturesReadRequest Context);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TradeQueryPreviewRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] JsonElement Query,
    [property: JsonRequired] int Offset,
    [property: JsonRequired] int Limit);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveTradeQueryRequest(
    [property: JsonRequired] Guid RequestId,
    Guid? Id,
    Guid? ExpectedVersion,
    [property: JsonRequired] JsonElement Definition);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteTradeQueryRequest(
    [property: JsonRequired] Guid RequestId,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] Guid ExpectedVersion);

public sealed record UnavailableTradeQuerySelector(
    string Kind,
    string Value,
    string Reason);

public sealed record TradeQueryPreviewRow(
    Guid TradeId,
    int Revision,
    string TradeReference,
    Guid BookId,
    string Book,
    string Product,
    string ProductLabel,
    string? TradeDate,
    Guid? LegalEntityId,
    string? LegalEntity,
    Guid? CounterpartyId,
    string? Counterparty,
    Guid? TraderId,
    string? Trader,
    ImmutableArray<string> Commodities,
    ImmutableArray<string> Currencies,
    string? DeliveryFrom,
    string? DeliveryTo,
    string? MaturityDate,
    string LifecycleStatus);

public sealed record TradeQueryCoverage(
    string PredicateDigest,
    string ResolvedSetSha256,
    bool IsWholeBookScope,
    int TotalMatchedTrades,
    ImmutableDictionary<string, int> ByProduct,
    ImmutableArray<OmittedTradeQueryProduct> OmittedProducts);

public sealed record TradeQueryResolution(
    ParsedTradeQuery Query,
    ImmutableArray<Guid> ResolvedBookIds,
    ImmutableArray<TradeQueryCandidate> MatchedTrades,
    ImmutableDictionary<string, int> ByProduct,
    ImmutableArray<OmittedTradeQueryProduct> OmittedProducts,
    string ResolvedSetSha256)
{
    private ImmutableDictionary<string, ImmutableHashSet<Guid>>? _tradeIdsByProduct;
    private ImmutableHashSet<Guid>? _allTradeIds;

    private ImmutableDictionary<string, ImmutableHashSet<Guid>> TradeIdsByProduct =>
        _tradeIdsByProduct ??= MatchedTrades
            .GroupBy(t => t.Product, StringComparer.Ordinal)
            .ToImmutableDictionary(
                g => g.Key,
                g => g.Select(t => t.TradeId).ToImmutableHashSet(),
                StringComparer.Ordinal);

    public ImmutableHashSet<Guid> AllTradeIds =>
        _allTradeIds ??= MatchedTrades.Select(t => t.TradeId).ToImmutableHashSet();

    public ImmutableHashSet<Guid> TradeIdsFor(string product) =>
        TradeIdsByProduct.TryGetValue(product, out var ids) ? ids : ImmutableHashSet<Guid>.Empty;

    public ImmutableHashSet<Guid> TradeIdsFor(params ReadOnlySpan<string> products)
    {
        ImmutableHashSet<Guid>.Builder? builder = null;
        foreach (var product in products)
        {
            if (!TradeIdsByProduct.TryGetValue(product, out var ids) || ids.IsEmpty)
                continue;
            builder ??= ImmutableHashSet.CreateBuilder<Guid>();
            builder.UnionWith(ids);
        }
        return builder?.ToImmutable() ?? ImmutableHashSet<Guid>.Empty;
    }

    public TradeQueryCoverage ToCoverage() => new(
        Query.PredicateDigest,
        ResolvedSetSha256,
        Query.IsWholeBookScope,
        MatchedTrades.Length,
        ByProduct,
        OmittedProducts);
}

public static partial class TradeQuery
{
    public const int SchemaVersion = 1;
    public const string ModeQuery = "query";
    public const string ModeExplicitTrades = "explicit_trades";
    public const int MaxSavedQueries = 50;
    public const int MaxSavedBytes = 24000;
    public const int MaxNameLength = 60;
    public const int MaxDescriptionLength = 240;
    public const int MaxSelectorItems = 128;
    public const int MaxTradeReferenceValues = 256;
    public const int MaxExplicitTrades = 100_000;
    public const int MaxPreviewLimit = 100;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static readonly JsonElement EmptyQueryElement = JsonSerializer.SerializeToElement(
        new { version = SchemaVersion, mode = ModeQuery, scope = new { portfolioIds = Array.Empty<Guid>(), bookIds = Array.Empty<Guid>() } },
        Web);

    public static JsonElement WholeScope(ImmutableArray<Guid> bookIds, ImmutableArray<Guid> portfolioIds) =>
        JsonSerializer.SerializeToElement(
            new
            {
                version = SchemaVersion,
                mode = ModeQuery,
                scope = new
                {
                    portfolioIds = portfolioIds.IsDefault ? Array.Empty<Guid>() : portfolioIds.ToArray(),
                    bookIds = bookIds.IsDefault ? Array.Empty<Guid>() : bookIds.ToArray(),
                },
            },
            Web);

    public static JsonElement ExplicitTrades(ImmutableArray<Guid> bookIds, ImmutableArray<Guid> portfolioIds, ImmutableArray<Guid> tradeIds) =>
        JsonSerializer.SerializeToElement(
            new
            {
                version = SchemaVersion,
                mode = ModeExplicitTrades,
                scope = new
                {
                    portfolioIds = portfolioIds.IsDefault ? Array.Empty<Guid>() : portfolioIds.ToArray(),
                    bookIds = bookIds.IsDefault ? Array.Empty<Guid>() : bookIds.ToArray(),
                },
                tradeIds = tradeIds.IsDefault ? Array.Empty<Guid>() : tradeIds.Order().ToArray(),
            },
            Web);

    public static JsonElement FromPreCutoverScope(ImmutableArray<Guid> bookIds, ImmutableArray<Guid> portfolioIds, ImmutableArray<Guid>? tradeIds) =>
        tradeIds is { IsDefaultOrEmpty: false } selected
            ? ExplicitTrades(bookIds, portfolioIds, selected)
            : WholeScope(bookIds, portfolioIds);

    public static JsonElement FromCanonicalJson(string canonicalJson)
    {
        using var doc = JsonDocument.Parse(canonicalJson);
        return doc.RootElement.Clone();
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static readonly ImmutableArray<string> ValidLifecycleStatuses =
        ["active", "terminated", "closed", "expired"];

    private static readonly HashSet<string> ValidLifecycleStatusSet =
        new(ValidLifecycleStatuses, StringComparer.Ordinal);

    private static readonly HashSet<string> ValidCommodityOps =
        new(["any_in", "all_in"], StringComparer.Ordinal);

    private static readonly HashSet<string> ValidDeliveryOps =
        new(["overlaps", "contained_within", "starts_between", "ends_between"], StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedRootKeys =
        new(["version", "mode", "scope", "tradeIds", "filters"], StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedSavedKeys =
        new(["version", "name", "description", "query"], StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedScopeKeys =
        new(["portfolioIds", "bookIds"], StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedFilterKeys = new(
        [
            "instrumentTypes",
            "legalEntityIds",
            "counterpartyIds",
            "traderIds",
            "commodities",
            "currencies",
            "tradeReferences",
            "tradeDate",
            "deliveryWindow",
            "maturityWindow",
            "lifecycleStatuses",
        ],
        StringComparer.Ordinal);

    [GeneratedRegex(@"^[a-z][a-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    public static MarketDataException Invalid(string message) => new("trade_query_invalid", message);

    private static string SelectorKindLabel(string kind) => kind switch
    {
        "legal_entity" => "legal entity",
        "counterparty" => "counterparty",
        "book" => "book",
        "portfolio" => "portfolio",
        "trader" => "trader",
        "commodity" => "commodity",
        "currency" => "currency",
        _ => "filter selection"
    };

    public static MarketDataException UnavailableSelector(string kind, string value) =>
        new("trade_query_unavailable_selector", $"A selected {SelectorKindLabel(kind)} is unavailable in this workspace context.");

    public static MarketDataException UnavailableTrade(Guid tradeId) =>
        new("trade_query_unavailable_trade", "A selected trade is unavailable in this scope and context.");

    public static void AssertNoDuplicateObjectKeys(string rawJson)
    {
        try
        {
            var bytes = StrictUtf8.GetBytes(rawJson);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            var stack = new Stack<HashSet<string>?>();
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        stack.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        if (stack.Count > 0) stack.Pop();
                        break;
                    case JsonTokenType.StartArray:
                        stack.Push(null);
                        break;
                    case JsonTokenType.EndArray:
                        if (stack.Count > 0) stack.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                    {
                        var name = reader.GetString() ?? throw Invalid("Property name cannot be null.");
                        if (stack.Count > 0 && stack.Peek() is { } keys && !keys.Add(name))
                            throw Invalid($"Duplicate JSON property '{name}' is not allowed.");
                        break;
                    }
                }
            }
        }
        catch (MarketDataException)
        {
            throw;
        }
        catch
        {
            throw Invalid("Supply valid JSON for the trade query.");
        }
    }

    public static int SafeUtf8ByteCount(string text)
    {
        try
        {
            return StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException)
        {
            throw Invalid("Supply valid UTF-8 JSON for the trade query.");
        }
    }

    public static ParsedTradeQuery Parse(JsonElement element, IReadOnlySet<string> allowedProducts, bool allowUnknownProducts = false)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid("Trade query must be a JSON object.");
        AssertNoDuplicateObjectKeys(element.GetRawText());
        RequireAllowedKeys(element, AllowedRootKeys, "trade query");

        if (!element.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.Number
            || !versionEl.TryGetInt32(out var version) || version != SchemaVersion)
            throw Invalid($"Trade query version must be {SchemaVersion}.");

        if (!element.TryGetProperty("mode", out var modeEl) || modeEl.ValueKind != JsonValueKind.String)
            throw Invalid("Choose an explicit trade query mode ('query' or 'explicit_trades').");
        var mode = modeEl.GetString() ?? "";
        if (mode is not (ModeQuery or ModeExplicitTrades))
            throw Invalid("Trade query mode must be 'query' or 'explicit_trades'.");

        var scope = ParseScope(element);

        ImmutableArray<Guid>? tradeIds = null;
        ImmutableHashSet<Guid>? tradeIdSet = null;
        if (element.TryGetProperty("tradeIds", out var tradeIdsEl) && tradeIdsEl.ValueKind != JsonValueKind.Null)
        {
            if (mode != ModeExplicitTrades)
                throw Invalid("tradeIds may only be supplied when mode is 'explicit_trades'.");
            tradeIds = ParseGuidList(tradeIdsEl, "tradeIds", 1, MaxExplicitTrades);
            tradeIdSet = tradeIds.Value.ToImmutableHashSet();
        }
        else if (mode == ModeExplicitTrades)
        {
            throw Invalid("Explicit trade queries require one to 100,000 distinct trade IDs.");
        }

        TradeQueryFiltersSpec? filters = null;
        if (element.TryGetProperty("filters", out var filtersEl) && filtersEl.ValueKind != JsonValueKind.Null)
        {
            if (mode != ModeQuery)
                throw Invalid("filters may only be supplied when mode is 'query'.");
            var parsedFilters = ParseFilters(filtersEl, allowedProducts, allowUnknownProducts);
            filters = parsedFilters.IsEmpty ? null : parsedFilters;
        }

        var canonical = SerializeCanonicalQuery(version, mode, scope, tradeIds, filters);
        var digest = "trade_query_v1:" + Sha256Hex(canonical);
        return new ParsedTradeQuery(version, mode, scope, tradeIds, filters, canonical, digest, tradeIdSet);
    }

    public static ParsedSavedTradeQueryDefinition ParseSavedDefinition(JsonElement element, IReadOnlySet<string> allowedProducts, bool allowUnknownProducts = false)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid("Saved trade query definition must be a JSON object.");
        var raw = element.GetRawText();
        AssertNoDuplicateObjectKeys(raw);
        if (SafeUtf8ByteCount(raw) > MaxSavedBytes)
            throw Invalid($"Saved trade query definition exceeds {MaxSavedBytes} bytes.");
        RequireAllowedKeys(element, AllowedSavedKeys, "saved trade query definition");

        if (!element.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.Number
            || !versionEl.TryGetInt32(out var version) || version != SchemaVersion)
            throw Invalid($"Saved trade query definition version must be {SchemaVersion}.");

        if (!element.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            throw Invalid("Supply a name for the saved trade query.");
        var name = ValidateCleanText(nameEl.GetString(), "Query name", 1, MaxNameLength);

        string? description = null;
        if (element.TryGetProperty("description", out var descEl) && descEl.ValueKind != JsonValueKind.Null)
        {
            if (descEl.ValueKind != JsonValueKind.String)
                throw Invalid("Query description must be text.");
            var text = descEl.GetString() ?? "";
            if (text.Length > 0)
                description = ValidateCleanText(text, "Query description", 1, MaxDescriptionLength);
        }

        if (!element.TryGetProperty("query", out var queryEl))
            throw Invalid("Saved trade query definition requires a 'query' object.");
        var query = Parse(queryEl, allowedProducts, allowUnknownProducts);

        var canonical = SerializeCanonicalSavedDefinition(name, description, query);
        if (SafeUtf8ByteCount(canonical) > MaxSavedBytes)
            throw Invalid($"Saved trade query definition exceeds {MaxSavedBytes} bytes.");
        return new ParsedSavedTradeQueryDefinition(name, description, query, canonical);
    }

    public static bool Matches(TradeQueryCandidate candidate, ParsedTradeQuery query)
    {
        if (query.Mode == ModeExplicitTrades)
            return query.TradeIdSet is { } idSet
                ? idSet.Contains(candidate.TradeId)
                : query.TradeIds is { } ids && ids.Contains(candidate.TradeId);

        var f = query.Filters;
        if (f is null)
            return true;

        if (f.InstrumentTypes is { } types && !types.Contains(candidate.Product))
            return false;

        if (f.LegalEntityIds is { } les && (candidate.LegalEntityId is null || !les.Contains(candidate.LegalEntityId.Value)))
            return false;

        if (f.CounterpartyIds is { } cps && (candidate.CounterpartyId is null || !cps.Contains(candidate.CounterpartyId.Value)))
            return false;

        if (f.TraderIds is { } traders && (candidate.TraderId is null || !traders.Contains(candidate.TraderId.Value)))
            return false;

        if (f.Commodities is { } comm)
        {
            if (candidate.Commodities.IsDefaultOrEmpty)
                return false;
            if (comm.Op == "any_in")
            {
                if (!candidate.Commodities.Any(c => comm.Codes.Contains(c, StringComparer.Ordinal)))
                    return false;
            }
            else if (comm.Op == "all_in")
            {
                if (!comm.Codes.All(code => candidate.Commodities.Contains(code, StringComparer.Ordinal)))
                    return false;
            }
            else
            {
                return false;
            }
        }

        if (f.Currencies is { } currs)
        {
            if (candidate.Currencies.IsDefaultOrEmpty || !candidate.Currencies.Any(c => currs.Contains(c, StringComparer.Ordinal)))
                return false;
        }

        if (f.TradeReferences is { } refs)
        {
            if (candidate.TradeReference is not int tr)
                return false;
            if (refs.Op == "in")
            {
                if (!refs.Values.Contains(tr))
                    return false;
            }
            else if (refs.Op == "range")
            {
                if (tr < refs.From!.Value || tr > refs.To!.Value)
                    return false;
            }
            else
            {
                return false;
            }
        }

        if (f.TradeDate is { } tdFilter)
        {
            if (candidate.TradeDate is not DateOnly td)
                return false;
            if (tdFilter.From is DateOnly from && td < from)
                return false;
            if (tdFilter.To is DateOnly to && td > to)
                return false;
        }

        if (f.DeliveryWindow is { } dw)
        {
            if (candidate.DeliveryFrom is not DateOnly df || candidate.DeliveryTo is not DateOnly dt)
                return false;
            var matched = dw.Op switch
            {
                "overlaps" => df <= dw.To && dt >= dw.From,
                "contained_within" => df >= dw.From && dt <= dw.To,
                "starts_between" => df >= dw.From && df <= dw.To,
                "ends_between" => dt >= dw.From && dt <= dw.To,
                _ => false,
            };
            if (!matched)
                return false;
        }

        if (f.MaturityWindow is { } mw)
        {
            if (candidate.MaturityDate is not DateOnly md)
                return false;
            if (mw.From is DateOnly from && md < from)
                return false;
            if (mw.To is DateOnly to && md > to)
                return false;
        }

        if (f.LifecycleStatuses is { } statuses && !statuses.Contains(candidate.LifecycleStatus, StringComparer.Ordinal))
            return false;

        return true;
    }

    public static string ComputeResolvedSetDigest(IEnumerable<TradeQueryCandidate> trades) =>
        ComputeResolvedSetDigest(trades.Select(t => (t.TradeId, t.Revision)));

    public static string ComputeResolvedSetDigest(IEnumerable<(Guid TradeId, int Revision)> trades)
    {
        var ordered = trades
            .OrderBy(t => t.TradeId.ToString("D"), StringComparer.Ordinal)
            .ThenBy(t => t.Revision)
            .Select(t => $"{t.TradeId:D}:{t.Revision}");
        return Sha256Hex(string.Join('\n', ordered));
    }

    public static string Sha256Hex(string text)
    {
        var hash = SHA256.HashData(StrictUtf8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static TradeQueryScopeSpec ParseScope(JsonElement root)
    {
        if (!root.TryGetProperty("scope", out var scopeEl) || scopeEl.ValueKind == JsonValueKind.Null)
            return new TradeQueryScopeSpec([], []);
        if (scopeEl.ValueKind != JsonValueKind.Object)
            throw Invalid("scope must be a JSON object.");
        RequireAllowedKeys(scopeEl, AllowedScopeKeys, "scope");

        var portfolioIds = scopeEl.TryGetProperty("portfolioIds", out var pEl) && pEl.ValueKind != JsonValueKind.Null
            ? ParseGuidList(pEl, "scope.portfolioIds", 0, MaxSelectorItems)
            : [];
        var bookIds = scopeEl.TryGetProperty("bookIds", out var bEl) && bEl.ValueKind != JsonValueKind.Null
            ? ParseGuidList(bEl, "scope.bookIds", 0, MaxSelectorItems)
            : [];
        return new TradeQueryScopeSpec(portfolioIds, bookIds);
    }

    private static TradeQueryFiltersSpec ParseFilters(JsonElement el, IReadOnlySet<string> allowedProducts, bool allowUnknownProducts = false)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw Invalid("filters must be a JSON object.");
        RequireAllowedKeys(el, AllowedFilterKeys, "filters");

        ImmutableArray<string>? instrumentTypes = null;
        if (el.TryGetProperty("instrumentTypes", out var itEl) && itEl.ValueKind != JsonValueKind.Null)
        {
            var items = ParseStringList(itEl, "filters.instrumentTypes", 1, MaxSelectorItems);
            foreach (var code in items)
            {
                if (!allowUnknownProducts)
                {
                    if (!allowedProducts.Contains(code))
                        throw Invalid($"Unknown instrument type '{code}'.");
                }
                else if (!CodePattern().IsMatch(code))
                {
                    throw Invalid($"Invalid instrument type '{code}'.");
                }
            }
            instrumentTypes = items;
        }

        ImmutableArray<Guid>? legalEntityIds = el.TryGetProperty("legalEntityIds", out var leEl) && leEl.ValueKind != JsonValueKind.Null
            ? ParseGuidList(leEl, "filters.legalEntityIds", 1, MaxSelectorItems)
            : null;

        ImmutableArray<Guid>? counterpartyIds = el.TryGetProperty("counterpartyIds", out var cpEl) && cpEl.ValueKind != JsonValueKind.Null
            ? ParseGuidList(cpEl, "filters.counterpartyIds", 1, MaxSelectorItems)
            : null;

        ImmutableArray<Guid>? traderIds = el.TryGetProperty("traderIds", out var trEl) && trEl.ValueKind != JsonValueKind.Null
            ? ParseGuidList(trEl, "filters.traderIds", 1, MaxSelectorItems)
            : null;

        TradeQueryCommoditiesFilter? commodities = null;
        if (el.TryGetProperty("commodities", out var cEl) && cEl.ValueKind != JsonValueKind.Null)
        {
            if (cEl.ValueKind != JsonValueKind.Object)
                throw Invalid("filters.commodities must be an object with 'op' and 'codes'.");
            RequireAllowedKeys(cEl, new HashSet<string>(["op", "codes"], StringComparer.Ordinal), "filters.commodities");
            if (!cEl.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String
                || !ValidCommodityOps.Contains(opEl.GetString() ?? ""))
                throw Invalid("filters.commodities.op must be 'any_in' or 'all_in'.");
            if (!cEl.TryGetProperty("codes", out var codesEl))
                throw Invalid("filters.commodities.codes is required.");
            var codes = ParseStringList(codesEl, "filters.commodities.codes", 1, MaxSelectorItems);
            foreach (var code in codes)
            {
                if (!CodePattern().IsMatch(code))
                    throw Invalid($"Invalid commodity code '{code}'.");
            }
            commodities = new TradeQueryCommoditiesFilter(opEl.GetString()!, codes);
        }

        ImmutableArray<string>? currencies = null;
        if (el.TryGetProperty("currencies", out var curEl) && curEl.ValueKind != JsonValueKind.Null)
        {
            var items = ParseStringList(curEl, "filters.currencies", 1, MaxSelectorItems);
            foreach (var code in items)
            {
                if (!CodePattern().IsMatch(code))
                    throw Invalid($"Invalid currency code '{code}'.");
            }
            currencies = items;
        }

        TradeQueryReferencesFilter? tradeRefs = null;
        if (el.TryGetProperty("tradeReferences", out var refsEl) && refsEl.ValueKind != JsonValueKind.Null)
            tradeRefs = ParseTradeReferences(refsEl);

        TradeQueryDateRange? tradeDate = el.TryGetProperty("tradeDate", out var tdEl) && tdEl.ValueKind != JsonValueKind.Null
            ? ParseDateRange(tdEl, "filters.tradeDate")
            : null;

        TradeQueryDeliveryWindow? deliveryWindow = el.TryGetProperty("deliveryWindow", out var dwEl) && dwEl.ValueKind != JsonValueKind.Null
            ? ParseDeliveryWindow(dwEl)
            : null;

        TradeQueryDateRange? maturityWindow = el.TryGetProperty("maturityWindow", out var mwEl) && mwEl.ValueKind != JsonValueKind.Null
            ? ParseDateRange(mwEl, "filters.maturityWindow")
            : null;

        ImmutableArray<string>? lifecycleStatuses = null;
        if (el.TryGetProperty("lifecycleStatuses", out var lsEl) && lsEl.ValueKind != JsonValueKind.Null)
        {
            var items = ParseStringList(lsEl, "filters.lifecycleStatuses", 1, ValidLifecycleStatuses.Length);
            foreach (var status in items)
            {
                if (!ValidLifecycleStatusSet.Contains(status))
                    throw Invalid($"Invalid lifecycle status '{status}'.");
            }
            lifecycleStatuses = items;
        }

        return new TradeQueryFiltersSpec(
            instrumentTypes,
            legalEntityIds,
            counterpartyIds,
            traderIds,
            commodities,
            currencies,
            tradeRefs,
            tradeDate,
            deliveryWindow,
            maturityWindow,
            lifecycleStatuses);
    }

    private static TradeQueryReferencesFilter ParseTradeReferences(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw Invalid("filters.tradeReferences must be an object.");
        if (!el.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String)
            throw Invalid("filters.tradeReferences.op must be 'in' or 'range'.");
        var op = opEl.GetString()!;
        if (op == "in")
        {
            RequireAllowedKeys(el, new HashSet<string>(["op", "values"], StringComparer.Ordinal), "filters.tradeReferences");
            if (!el.TryGetProperty("values", out var valsEl) || valsEl.ValueKind != JsonValueKind.Array)
                throw Invalid("filters.tradeReferences.values must be a non-empty array of positive integers.");
            var seen = new HashSet<int>();
            var list = new List<int>();
            foreach (var item in valsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var n) || n <= 0)
                    throw Invalid("filters.tradeReferences.values must contain positive integers.");
                if (!seen.Add(n))
                    throw Invalid("filters.tradeReferences.values must not contain duplicates.");
                list.Add(n);
            }
            if (list.Count is < 1 or > MaxTradeReferenceValues)
                throw Invalid($"filters.tradeReferences.values must contain 1 to {MaxTradeReferenceValues} values.");
            list.Sort();
            return new TradeQueryReferencesFilter("in", [.. list], null, null);
        }
        if (op == "range")
        {
            RequireAllowedKeys(el, new HashSet<string>(["op", "from", "to"], StringComparer.Ordinal), "filters.tradeReferences");
            if (!el.TryGetProperty("from", out var fromEl) || fromEl.ValueKind != JsonValueKind.Number || !fromEl.TryGetInt32(out var from) || from <= 0
                || !el.TryGetProperty("to", out var toEl) || toEl.ValueKind != JsonValueKind.Number || !toEl.TryGetInt32(out var to) || to <= 0)
                throw Invalid("filters.tradeReferences range requires positive integer 'from' and 'to' bounds.");
            if (from > to)
                throw Invalid("filters.tradeReferences 'from' must be less than or equal to 'to'.");
            return new TradeQueryReferencesFilter("range", [], from, to);
        }
        throw Invalid("filters.tradeReferences.op must be 'in' or 'range'.");
    }

    private static TradeQueryDateRange ParseDateRange(JsonElement el, string fieldName)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw Invalid($"{fieldName} must be an object with 'from' and/or 'to' dates.");
        RequireAllowedKeys(el, new HashSet<string>(["from", "to"], StringComparer.Ordinal), fieldName);
        DateOnly? from = el.TryGetProperty("from", out var fromEl) && fromEl.ValueKind != JsonValueKind.Null
            ? ParseIsoDate(fromEl, $"{fieldName}.from")
            : null;
        DateOnly? to = el.TryGetProperty("to", out var toEl) && toEl.ValueKind != JsonValueKind.Null
            ? ParseIsoDate(toEl, $"{fieldName}.to")
            : null;
        if (from is null && to is null)
            throw Invalid($"{fieldName} requires at least one of 'from' or 'to'.");
        if (from is DateOnly f && to is DateOnly t && f > t)
            throw Invalid($"{fieldName}.from must be on or before {fieldName}.to.");
        return new TradeQueryDateRange(from, to);
    }

    private static TradeQueryDeliveryWindow ParseDeliveryWindow(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw Invalid("filters.deliveryWindow must be an object.");
        RequireAllowedKeys(el, new HashSet<string>(["op", "from", "to"], StringComparer.Ordinal), "filters.deliveryWindow");
        if (!el.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String
            || !ValidDeliveryOps.Contains(opEl.GetString() ?? ""))
            throw Invalid("filters.deliveryWindow.op must be 'overlaps', 'contained_within', 'starts_between', or 'ends_between'.");
        if (!el.TryGetProperty("from", out var fromEl) || !el.TryGetProperty("to", out var toEl))
            throw Invalid("filters.deliveryWindow requires both 'from' and 'to' dates.");
        var from = ParseIsoDate(fromEl, "filters.deliveryWindow.from");
        var to = ParseIsoDate(toEl, "filters.deliveryWindow.to");
        if (from > to)
            throw Invalid("filters.deliveryWindow.from must be on or before filters.deliveryWindow.to.");
        return new TradeQueryDeliveryWindow(opEl.GetString()!, from, to);
    }

    private static DateOnly ParseIsoDate(JsonElement el, string fieldName)
    {
        if (el.ValueKind != JsonValueKind.String)
            throw Invalid($"{fieldName} must be an ISO date (YYYY-MM-DD).");
        var text = el.GetString() ?? "";
        if (text.Length != 10 || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw Invalid($"{fieldName} must be a valid YYYY-MM-DD date.");
        if (date.Year is < 1900 or > 2150)
            throw Invalid($"{fieldName} must be within 1900-01-01 to 2150-12-31.");
        return date;
    }

    private static ImmutableArray<Guid> ParseGuidList(JsonElement el, string fieldName, int min, int max)
    {
        if (el.ValueKind != JsonValueKind.Array)
            throw Invalid($"{fieldName} must be an array of canonical UUIDs.");
        var seen = new HashSet<Guid>();
        var list = new List<Guid>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw Invalid($"{fieldName} entries must be UUID strings.");
            var text = item.GetString() ?? "";
            if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty)
                throw Invalid($"{fieldName} contains an invalid or empty UUID.");
            if (!seen.Add(id))
                throw Invalid($"{fieldName} must not contain duplicate UUIDs.");
            list.Add(id);
            if (list.Count > max)
                throw Invalid($"{fieldName} accepts at most {max} items.");
        }
        if (list.Count < min)
            throw Invalid($"{fieldName} requires at least {min} item(s).");
        list.Sort((a, b) => string.CompareOrdinal(a.ToString("D"), b.ToString("D")));
        return [.. list];
    }

    private static ImmutableArray<string> ParseStringList(JsonElement el, string fieldName, int min, int max)
    {
        if (el.ValueKind != JsonValueKind.Array)
            throw Invalid($"{fieldName} must be an array of strings.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw Invalid($"{fieldName} entries must be strings.");
            var text = item.GetString() ?? "";
            if (text.Length == 0 || text.Trim() != text || text.Any(char.IsControl))
                throw Invalid($"{fieldName} entries must be non-empty trimmed text without control characters.");
            if (!seen.Add(text))
                throw Invalid($"{fieldName} must not contain duplicate values.");
            list.Add(text);
            if (list.Count > max)
                throw Invalid($"{fieldName} accepts at most {max} items.");
        }
        if (list.Count < min)
            throw Invalid($"{fieldName} requires at least {min} item(s).");
        list.Sort(StringComparer.Ordinal);
        return [.. list];
    }

    private static string ValidateCleanText(string? value, string label, int min, int max)
    {
        if (value is null || value.Length < min || value.Length > max || value.Trim() != value || value.Any(char.IsControl))
            throw Invalid($"{label} must be {min}–{max} trimmed characters with no control characters.");
        return value;
    }

    private static void RequireAllowedKeys(JsonElement el, IReadOnlySet<string> allowed, string context)
    {
        foreach (var prop in el.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
                throw Invalid($"Unknown property '{prop.Name}' in {context}.");
        }
    }

    private static string SerializeCanonicalQuery(
        int version,
        string mode,
        TradeQueryScopeSpec scope,
        ImmutableArray<Guid>? tradeIds,
        TradeQueryFiltersSpec? filters)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            WriteCanonicalQuery(w, version, mode, scope, tradeIds, filters);
        }
        return StrictUtf8.GetString(ms.ToArray());
    }

    private static string SerializeCanonicalSavedDefinition(string name, string? description, ParsedTradeQuery query)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", SchemaVersion);
            w.WriteString("name", name);
            if (description is not null)
                w.WriteString("description", description);
            w.WritePropertyName("query");
            WriteCanonicalQuery(w, query.Version, query.Mode, query.Scope, query.TradeIds, query.Filters);
            w.WriteEndObject();
        }
        return StrictUtf8.GetString(ms.ToArray());
    }

    private static void WriteCanonicalQuery(
        Utf8JsonWriter w,
        int version,
        string mode,
        TradeQueryScopeSpec scope,
        ImmutableArray<Guid>? tradeIds,
        TradeQueryFiltersSpec? filters)
    {
        w.WriteStartObject();
        w.WriteNumber("version", version);
        w.WriteString("mode", mode);
        if (!scope.PortfolioIds.IsEmpty || !scope.BookIds.IsEmpty)
        {
            w.WritePropertyName("scope");
            w.WriteStartObject();
            if (!scope.PortfolioIds.IsEmpty)
                WriteGuidArray(w, "portfolioIds", scope.PortfolioIds);
            if (!scope.BookIds.IsEmpty)
                WriteGuidArray(w, "bookIds", scope.BookIds);
            w.WriteEndObject();
        }
        if (tradeIds is { } tids)
            WriteGuidArray(w, "tradeIds", tids);
        if (filters is not null && !filters.IsEmpty)
        {
            w.WritePropertyName("filters");
            w.WriteStartObject();
            if (filters.InstrumentTypes is { } it) WriteStringArray(w, "instrumentTypes", it);
            if (filters.LegalEntityIds is { } le) WriteGuidArray(w, "legalEntityIds", le);
            if (filters.CounterpartyIds is { } cp) WriteGuidArray(w, "counterpartyIds", cp);
            if (filters.TraderIds is { } tr) WriteGuidArray(w, "traderIds", tr);
            if (filters.Commodities is { } comm)
            {
                w.WritePropertyName("commodities");
                w.WriteStartObject();
                w.WriteString("op", comm.Op);
                WriteStringArray(w, "codes", comm.Codes);
                w.WriteEndObject();
            }
            if (filters.Currencies is { } cur) WriteStringArray(w, "currencies", cur);
            if (filters.TradeReferences is { } refs)
            {
                w.WritePropertyName("tradeReferences");
                w.WriteStartObject();
                w.WriteString("op", refs.Op);
                if (refs.Op == "in")
                {
                    w.WritePropertyName("values");
                    w.WriteStartArray();
                    foreach (var v in refs.Values) w.WriteNumberValue(v);
                    w.WriteEndArray();
                }
                else
                {
                    w.WriteNumber("from", refs.From!.Value);
                    w.WriteNumber("to", refs.To!.Value);
                }
                w.WriteEndObject();
            }
            if (filters.TradeDate is { } td)
                WriteDateRange(w, "tradeDate", td);
            if (filters.DeliveryWindow is { } dw)
            {
                w.WritePropertyName("deliveryWindow");
                w.WriteStartObject();
                w.WriteString("op", dw.Op);
                w.WriteString("from", dw.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                w.WriteString("to", dw.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }
            if (filters.MaturityWindow is { } mw)
                WriteDateRange(w, "maturityWindow", mw);
            if (filters.LifecycleStatuses is { } ls) WriteStringArray(w, "lifecycleStatuses", ls);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void WriteGuidArray(Utf8JsonWriter w, string name, ImmutableArray<Guid> values)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (var id in values) w.WriteStringValue(id.ToString("D"));
        w.WriteEndArray();
    }

    private static void WriteStringArray(Utf8JsonWriter w, string name, ImmutableArray<string> values)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (var v in values) w.WriteStringValue(v);
        w.WriteEndArray();
    }

    private static void WriteDateRange(Utf8JsonWriter w, string name, TradeQueryDateRange range)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        if (range.From is DateOnly f) w.WriteString("from", f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (range.To is DateOnly t) w.WriteString("to", t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        w.WriteEndObject();
    }
}

public sealed class TradeQueryRegistry
{
    private readonly object _sync = new();
    private ImmutableArray<ITradeQueryContributor> _contributors = [];
    private ImmutableDictionary<string, TradeQueryProductSpec> _products = ImmutableDictionary<string, TradeQueryProductSpec>.Empty.WithComparers(StringComparer.Ordinal);
    private ImmutableHashSet<string> _productCodes = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    public static TradeQueryRegistry Default { get; } = new();

    public ImmutableArray<ITradeQueryContributor> Contributors { get { lock (_sync) return _contributors; } }
    public ImmutableDictionary<string, TradeQueryProductSpec> Products { get { lock (_sync) return _products; } }
    public ImmutableHashSet<string> ProductCodes { get { lock (_sync) return _productCodes; } }

    public void Register(params ITradeQueryContributor[] contributors)
    {
        lock (_sync)
        {
            var next = _contributors.ToBuilder();
            var prodMap = _products.ToBuilder();
            foreach (var c in contributors)
            {
                if (next.Any(existing => string.Equals(existing.Module, c.Module, StringComparison.Ordinal)))
                    continue;
                foreach (var p in c.Products)
                {
                    if (prodMap.ContainsKey(p.Code))
                        throw new InvalidOperationException($"Duplicate trade query product registration '{p.Code}'.");
                    prodMap[p.Code] = p;
                }
                next.Add(c);
            }
            next.Sort((a, b) =>
            {
                var aCore = string.Equals(a.Module, "core", StringComparison.Ordinal);
                var bCore = string.Equals(b.Module, "core", StringComparison.Ordinal);
                if (aCore != bCore) return aCore ? -1 : 1;
                return StringComparer.Ordinal.Compare(a.Module, b.Module);
            });
            _contributors = next.ToImmutable();
            _products = prodMap.ToImmutable();
            _productCodes = [.. _products.Keys];
        }
    }
}
