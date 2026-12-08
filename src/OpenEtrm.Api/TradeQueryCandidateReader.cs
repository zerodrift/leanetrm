using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

// Shared helper used by Core and product-module ITradeQueryContributor implementations (D570, D580).
internal static class TradeQueryCandidateReader
{
    internal static (ImmutableHashSet<string>? ActiveProducts, ImmutableArray<OmittedTradeQueryProduct> Omitted) ResolveModuleAuthorization(
        ImmutableArray<TradeQueryProductSpec> moduleProducts,
        ImmutableHashSet<string>? requestedProducts,
        HashSet<string> heldPermissions)
    {
        var omitted = ImmutableArray.CreateBuilder<OmittedTradeQueryProduct>();
        var active = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var spec in moduleProducts)
        {
            if (requestedProducts is not null && !requestedProducts.Contains(spec.Code))
                continue;
            var missing = spec.ExtraPermissions.Where(p => !heldPermissions.Contains(p)).ToArray();
            if (missing.Length > 0)
            {
                if (requestedProducts is not null)
                {
                    throw new MarketDataException(
                        "trade_query_product_denied",
                        $"Your workspace access does not permit querying {spec.Label} trades.");
                }
                omitted.Add(new OmittedTradeQueryProduct(
                    spec.Code,
                    spec.Label,
                    spec.MissingPermissionReason ?? "Excluded because your workspace access does not include the required product permission."));
                continue;
            }
            active.Add(spec.Code);
        }
        return (active.Count == 0 ? null : active.ToImmutable(), omitted.ToImmutable());
    }

    internal static async Task<ImmutableArray<TradeQueryCandidate>> ReadFromFunctionAsync(
        NpgsqlConnection connection,
        string qualifiedFunctionName,
        Guid catalogId,
        ImmutableArray<Guid> bookIds,
        ImmutableArray<Guid>? tradeIds,
        ImmutableHashSet<string> activeProducts,
        CancellationToken ct)
    {
        if (bookIds.IsEmpty || activeProducts.IsEmpty)
            return [];
        var builder = ImmutableArray.CreateBuilder<TradeQueryCandidate>();
        var tradeArray = tradeIds?.ToArray();
        const int maxBooksPerCall = 128;
        for (var offset = 0; offset < bookIds.Length; offset += maxBooksPerCall)
        {
            var count = Math.Min(maxBooksPerCall, bookIds.Length - offset);
            var chunk = new Guid[count];
            for (var i = 0; i < count; i++)
                chunk[i] = bookIds[offset + i];

            await using var cmd = ScheduleStore.Command(
                connection,
                $"SELECT {qualifiedFunctionName}($1, $2::uuid[], $3::uuid[])::text",
                catalogId,
                chunk,
                (object?)tradeArray ?? DBNull.Value);
            var raw = await cmd.ExecuteScalarAsync(ct) as string;
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new MarketDataException("trade_query_invalid", "Trade query candidate projection returned an unexpected payload.");

            foreach (var row in doc.RootElement.EnumerateArray())
            {
                var product = row.Text("product");
                if (!activeProducts.Contains(product))
                    continue;

                builder.Add(new TradeQueryCandidate(
                    TradeId: row.Id("trade_id"),
                    Revision: row.GetProperty("revision").GetInt32(),
                    BookId: row.Id("book_id"),
                    Product: product,
                    TradeReference: row.TryGetProperty("trade_reference", out var trEl) && trEl.ValueKind == JsonValueKind.Number
                        ? trEl.GetInt32()
                        : null,
                    TradeDate: OptionalDate(row, "trade_date"),
                    LegalEntityId: OptionalGuid(row, "legal_entity_id"),
                    CounterpartyId: OptionalGuid(row, "counterparty_id"),
                    TraderId: OptionalGuid(row, "trader_id"),
                    Commodities: StringArray(row, "commodities"),
                    Currencies: StringArray(row, "currencies"),
                    DeliveryFrom: OptionalDate(row, "delivery_from"),
                    DeliveryTo: OptionalDate(row, "delivery_to"),
                    MaturityDate: OptionalDate(row, "maturity_date"),
                    LifecycleStatus: row.OptionalText("lifecycle_status") ?? "active"));
            }
        }
        return builder.ToImmutable();
    }

    private static DateOnly? OptionalDate(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        var text = el.GetString();
        return text is not null && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;
    }

    private static Guid? OptionalGuid(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        var text = el.GetString();
        return text is not null && Guid.TryParse(text, out var id) && id != Guid.Empty ? id : null;
    }

    private static ImmutableArray<string> StringArray(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = ImmutableArray.CreateBuilder<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                list.Add(s);
        }
        return list.ToImmutable();
    }
}
