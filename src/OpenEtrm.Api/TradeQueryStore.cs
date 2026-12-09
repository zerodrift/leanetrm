using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

// Server-side Trade Query resolution, authorized filter catalog, and account-owned saved query store (D580).
// Runs inside the caller's bound TradingView (D375) or human identity transaction (forced RLS, D238).
public static class TradeQueryStore
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
    };

    private sealed record NamedItem(Guid Id, string Code, string Name);
    private sealed record CodeItem(string Code, string Name);
    private sealed record CurrencyItem(string Code, string DisplayCode, string Name);

    private sealed record AuthorizedQueryContext(
        HashSet<string> HeldPermissions,
        bool CanReadTradeParties,
        ImmutableArray<JsonElement> Books,
        ImmutableDictionary<Guid, string> BooksById,
        ImmutableDictionary<Guid, string> PortfoliosById,
        ImmutableArray<NamedItem> LegalEntities,
        ImmutableDictionary<Guid, string> LegalEntitiesById,
        ImmutableArray<NamedItem> Counterparties,
        ImmutableDictionary<Guid, string> CounterpartiesById,
        ImmutableArray<NamedItem> Traders,
        ImmutableDictionary<Guid, string> TradersById,
        ImmutableArray<CodeItem> Commodities,
        ImmutableDictionary<string, string> CommoditiesByCode,
        ImmutableArray<CurrencyItem> Currencies,
        ImmutableDictionary<string, CurrencyItem> CurrenciesByCode);

    private static MarketDataException Conflict() =>
        new("trade_query_conflict", "This saved trade query changed. Reload saved queries before saving or deleting it.");

    private static MarketDataException NameConflict() =>
        new("trade_query_name_conflict", "Another saved trade query already uses this name. Choose a distinct name.");

    private static MarketDataException RequestConflict() =>
        new("trade_query_request_conflict", "This request id already carried a different trade query change. Reload before trying again.");

    private static MarketDataException Limit() =>
        new("trade_query_limit", $"Keep at most {TradeQuery.MaxSavedQueries} saved trade queries per account.");

    private static MarketDataException HistoricalReadOnly() =>
        new("historical_read_only", "Return to working data to save or delete saved trade queries.");

    public static async Task<object> Catalog(
        NpgsqlConnection connection,
        Guid catalogId,
        TradingView view,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        var ctx = await ReadAuthorizedContextAsync(connection, catalogId, registry, ct);
        var instrumentTypes = registry.Products.Values
            .OrderBy(p => p.Module, StringComparer.Ordinal)
            .ThenBy(p => p.Label, StringComparer.Ordinal)
            .Select(p =>
            {
                var missing = p.ExtraPermissions.Where(perm => !ctx.HeldPermissions.Contains(perm)).ToArray();
                return new
                {
                    code = p.Code,
                    label = p.Label,
                    module = p.Module,
                    available = missing.Length == 0,
                    unavailableReason = missing.Length == 0
                        ? null
                        : p.MissingPermissionReason ?? "Unavailable under current workspace access.",
                };
            })
            .ToArray();

        if (ctx.CanReadTradeParties && !await PreviewDatabase.HasPermission(connection, "ReadTradeParties", ct))
            throw new PreviewDeniedException();

        return new
        {
            books = ctx.Books.Select(b => new
            {
                id = b.Id("id"),
                name = b.Text("name"),
                portfolioId = b.Id("portfolio_id"),
                portfolio = b.Text("portfolio"),
            }).ToArray(),
            portfolios = ctx.PortfoliosById
                .OrderBy(kv => kv.Value, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key)
                .Select(kv => new { id = kv.Key, name = kv.Value })
                .ToArray(),
            legalEntities = ctx.LegalEntities.Select(x => new { id = x.Id, code = x.Code, name = x.Name }).ToArray(),
            counterparties = ctx.Counterparties.Select(x => new { id = x.Id, code = x.Code, name = x.Name }).ToArray(),
            traders = ctx.Traders.Select(x => new { id = x.Id, code = x.Code, name = x.Name }).ToArray(),
            commodities = ctx.Commodities.Select(x => new { code = x.Code, name = x.Name }).ToArray(),
            currencies = ctx.Currencies.Select(x => new { code = x.Code, displayCode = x.DisplayCode, name = x.Name }).ToArray(),
            instrumentTypes,
            lifecycleStatuses = TradeQuery.ValidLifecycleStatuses.Select(s => new
            {
                code = s,
                label = LifecycleLabel(s),
            }).ToArray(),
            limits = new
            {
                maxSavedQueries = TradeQuery.MaxSavedQueries,
                maxSavedBytes = TradeQuery.MaxSavedBytes,
                maxSelectorItems = TradeQuery.MaxSelectorItems,
                maxTradeReferenceValues = TradeQuery.MaxTradeReferenceValues,
                maxExplicitTrades = TradeQuery.MaxExplicitTrades,
                maxPreviewLimit = TradeQuery.MaxPreviewLimit,
            },
            snapshotId = view.Frame.Id,
            contextId = view.Frame.ContextId,
            at = view.Frame.At,
        };
    }

    public static Task<TradeQueryResolution> Resolve(
        NpgsqlConnection connection,
        Guid catalogId,
        TradingView view,
        ParsedTradeQuery query,
        TradeQueryRegistry registry,
        CancellationToken ct) =>
        Resolve(connection, catalogId, query, registry, ct);

    public static async Task<TradeQueryResolution> Resolve(
        NpgsqlConnection connection,
        Guid catalogId,
        ParsedTradeQuery query,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        var ctx = await ReadAuthorizedContextAsync(connection, catalogId, registry, ct);
        var resolution = await ResolveWithContextAsync(connection, catalogId, query, registry, ctx, ct);
        if (ctx.CanReadTradeParties && !await PreviewDatabase.HasPermission(connection, "ReadTradeParties", ct))
            throw new PreviewDeniedException();
        return resolution;
    }

    public static async Task CheckSavedQueryProductPermissions(
        NpgsqlConnection connection,
        ParsedTradeQuery query,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        if (query.Filters?.InstrumentTypes is not { } types)
            return;
        var held = await ReadPermissions(connection, registry, ct);
        foreach (var code in types)
        {
            if (registry.Products.TryGetValue(code, out var spec) && spec.ExtraPermissions.Any(perm => !held.Contains(perm)))
            {
                throw new MarketDataException(
                    "trade_query_product_denied",
                    $"Your workspace access does not permit saving a query targeting {spec.Label} trades.");
            }
        }
    }

    public static async Task<object> Preview(
        NpgsqlConnection connection,
        Guid catalogId,
        TradingView view,
        TradeQueryPreviewRequest request,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        if (request.Offset < 0 || request.Limit is < 1 or > TradeQuery.MaxPreviewLimit)
            throw TradeQuery.Invalid($"Choose a non-negative offset and a page size from 1 to {TradeQuery.MaxPreviewLimit}.");

        var parsed = TradeQuery.Parse(request.Query, registry.ProductCodes);
        var ctx = await ReadAuthorizedContextAsync(connection, catalogId, registry, ct);
        var resolution = await ResolveWithContextAsync(connection, catalogId, parsed, registry, ctx, ct);

        var productsByCode = registry.Products;
        var canParties = ctx.CanReadTradeParties;
        var page = resolution.MatchedTrades
            .Skip(request.Offset)
            .Take(request.Limit)
            .Select(t => new TradeQueryPreviewRow(
                TradeId: t.TradeId,
                Revision: t.Revision,
                TradeReference: t.TradeReference is int num ? TradingReference.Trade(num) : "Trade reference unavailable",
                BookId: t.BookId,
                Book: ctx.BooksById.TryGetValue(t.BookId, out var bookName) ? bookName : "Unavailable book",
                Product: t.Product,
                ProductLabel: productsByCode.TryGetValue(t.Product, out var prod) ? prod.Label : t.Product,
                TradeDate: FormatDate(t.TradeDate),
                LegalEntityId: canParties ? t.LegalEntityId : null,
                LegalEntity: canParties && t.LegalEntityId is Guid leId && ctx.LegalEntitiesById.TryGetValue(leId, out var leName) ? leName : null,
                CounterpartyId: canParties ? t.CounterpartyId : null,
                Counterparty: canParties && t.CounterpartyId is Guid cpId && ctx.CounterpartiesById.TryGetValue(cpId, out var cpName) ? cpName : null,
                TraderId: t.TraderId,
                Trader: t.TraderId is Guid trId && ctx.TradersById.TryGetValue(trId, out var trName) ? trName : null,
                Commodities: t.Commodities,
                Currencies: t.Currencies,
                DeliveryFrom: FormatDate(t.DeliveryFrom),
                DeliveryTo: FormatDate(t.DeliveryTo),
                MaturityDate: FormatDate(t.MaturityDate),
                LifecycleStatus: t.LifecycleStatus))
            .ToArray();

        if (canParties && !await PreviewDatabase.HasPermission(connection, "ReadTradeParties", ct))
            throw new PreviewDeniedException();

        int? nextOffset = request.Offset + page.Length < resolution.MatchedTrades.Length
            ? request.Offset + page.Length
            : null;

        return new
        {
            predicateDigest = resolution.Query.PredicateDigest,
            resolvedSetSha256 = resolution.ResolvedSetSha256,
            isWholeBookScope = resolution.Query.IsWholeBookScope,
            totalTrades = resolution.MatchedTrades.Length,
            byProduct = resolution.ByProduct,
            omittedProducts = resolution.OmittedProducts,
            trades = page,
            nextOffset,
            snapshotId = view.Frame.Id,
            contextId = view.Frame.ContextId,
            at = view.Frame.At,
        };
    }

    public static async Task<object> SavedCatalog(
        NpgsqlConnection connection,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        await RequireIdentity(connection, ct);
        var held = await ReadPermissions(connection, registry, ct);
        var products = registry.Products;

        var items = new List<object>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT id, name, version, definition::text FROM presentation.trade_queries ORDER BY lower(name), id",
            connection))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                var name = reader.GetString(1);
                var version = reader.GetGuid(2);
                var defJson = reader.GetString(3);
                using var doc = JsonDocument.Parse(defJson);
                var defEl = doc.RootElement.Clone();

                string? digest = null;
                var unavailable = new List<UnavailableTradeQuerySelector>();
                try
                {
                    var parsed = TradeQuery.ParseSavedDefinition(defEl, registry.ProductCodes, allowUnknownProducts: true);
                    digest = parsed.Query.PredicateDigest;
                    if (parsed.Query.Filters?.InstrumentTypes is { } types)
                    {
                        foreach (var code in types)
                        {
                            if (!products.TryGetValue(code, out var spec))
                            {
                                unavailable.Add(new("instrument_type", code, "This product family is not active in this installation."));
                            }
                            else if (spec.ExtraPermissions.Any(p => !held.Contains(p)))
                            {
                                unavailable.Add(new("instrument_type", code, spec.MissingPermissionReason ?? "Unavailable under current workspace access."));
                            }
                        }
                    }
                }
                catch (MarketDataException ex)
                {
                    unavailable.Add(new("query", id.ToString("D"), ex.Message));
                }

                items.Add(new
                {
                    id,
                    name,
                    version,
                    definition = defEl,
                    predicateDigest = digest,
                    unavailableSelectors = unavailable.ToArray(),
                });
            }
        }

        await RequireIdentity(connection, ct);

        return new
        {
            queries = items.ToArray(),
            limits = new
            {
                maxSavedQueries = TradeQuery.MaxSavedQueries,
                maxSavedBytes = TradeQuery.MaxSavedBytes,
                maxNameLength = TradeQuery.MaxNameLength,
                maxDescriptionLength = TradeQuery.MaxDescriptionLength,
            },
        };
    }

    public static async Task<JsonElement> Save(
        NpgsqlConnection connection,
        SaveTradeQueryRequest request,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw TradeQuery.Invalid("Supply a valid request id.");
        if (request.Id == Guid.Empty || request.ExpectedVersion == Guid.Empty) throw TradeQuery.Invalid("Supply valid query and version identifiers.");
        if ((request.Id is null) != (request.ExpectedVersion is null))
            throw TradeQuery.Invalid("Supply both id and expectedVersion when updating an existing query, or omit both when creating one.");

        var rawDefinition = request.Definition.GetRawText();
        if (TradeQuery.SafeUtf8ByteCount(rawDefinition) > TradeQuery.MaxSavedBytes)
            throw TradeQuery.Invalid($"Saved trade query definition exceeds {TradeQuery.MaxSavedBytes} bytes.");

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);
        await RequireCurrentWriteContext(connection, ct);

        // D238: check first-outcome replay BEFORE mutable state checks so retries return the exact original outcome.
        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "save",
            "sha256(convert_to(jsonb_build_array('save', $3::text, $4::text, $5::jsonb)::text, 'UTF8'))",
            p =>
            {
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Id ?? DBNull.Value });
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.ExpectedVersion ?? DBNull.Value });
                p.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            },
            ct);
        if (replay is not null) return replay.Value;

        var parsed = TradeQuery.ParseSavedDefinition(request.Definition, registry.ProductCodes);
        await EnsureStoredJsonbWithinLimit(connection, parsed.CanonicalJson, ct);

        var held = await ReadPermissions(connection, registry, ct);
        if (parsed.Query.Filters?.InstrumentTypes is { } types)
        {
            foreach (var code in types)
            {
                if (registry.Products.TryGetValue(code, out var spec) && spec.ExtraPermissions.Any(perm => !held.Contains(perm)))
                {
                    throw new MarketDataException(
                        "trade_query_product_denied",
                        $"Your workspace access does not permit saving a query targeting {spec.Label} trades.");
                }
            }
        }

        Guid savedId;
        var savedVersion = Guid.NewGuid();
        string savedDefText;

        if (request.Id is null)
        {
            await using (var countCmd = new NpgsqlCommand("SELECT count(*) FROM presentation.trade_queries", connection))
            {
                if ((long)(await countCmd.ExecuteScalarAsync(ct))! >= TradeQuery.MaxSavedQueries)
                    throw Limit();
            }
            await using (var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.trade_queries WHERE lower(name) = lower($1)", connection))
            {
                dupCmd.Parameters.AddWithValue(parsed.Name);
                if (await dupCmd.ExecuteScalarAsync(ct) is not null) throw NameConflict();
            }

            savedId = Guid.NewGuid();
            await using var insertCmd = new NpgsqlCommand("""
                INSERT INTO presentation.trade_queries(tenant_id, workspace_id, principal_id, id, name, version, definition)
                SELECT tenant_id, workspace_id, principal_id, $1, $2, $3, $4 FROM security.trade_query_identity()
                RETURNING definition::text
                """, connection);
            insertCmd.Parameters.AddWithValue(savedId);
            insertCmd.Parameters.AddWithValue(parsed.Name);
            insertCmd.Parameters.AddWithValue(savedVersion);
            insertCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, parsed.CanonicalJson);
            savedDefText = (string)(await insertCmd.ExecuteScalarAsync(ct) ?? throw new PreviewDeniedException());
        }
        else
        {
            savedId = request.Id.Value;
            await using (var existingCmd = new NpgsqlCommand("SELECT version FROM presentation.trade_queries WHERE id = $1", connection))
            {
                existingCmd.Parameters.AddWithValue(savedId);
                var currentVersion = await existingCmd.ExecuteScalarAsync(ct) as Guid?;
                if (currentVersion is null)
                {
                    await RequireIdentity(connection, ct);
                    throw Conflict();
                }
                if (currentVersion != request.ExpectedVersion) throw Conflict();
            }
            await using (var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.trade_queries WHERE id <> $1 AND lower(name) = lower($2)", connection))
            {
                dupCmd.Parameters.AddWithValue(savedId);
                dupCmd.Parameters.AddWithValue(parsed.Name);
                if (await dupCmd.ExecuteScalarAsync(ct) is not null) throw NameConflict();
            }

            await using var updateCmd = new NpgsqlCommand("""
                UPDATE presentation.trade_queries
                SET name = $1, version = $2, definition = $3
                WHERE id = $4 AND version = $5
                RETURNING definition::text
                """, connection);
            updateCmd.Parameters.AddWithValue(parsed.Name);
            updateCmd.Parameters.AddWithValue(savedVersion);
            updateCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, parsed.CanonicalJson);
            updateCmd.Parameters.AddWithValue(savedId);
            updateCmd.Parameters.AddWithValue(request.ExpectedVersion!.Value);
            var updated = await updateCmd.ExecuteScalarAsync(ct) as string;
            if (updated is null)
            {
                await RequireIdentity(connection, ct);
                throw Conflict();
            }
            savedDefText = updated;
        }

        var responseObj = JsonSerializer.SerializeToElement(new
        {
            id = savedId,
            name = parsed.Name,
            version = savedVersion,
            predicateDigest = parsed.Query.PredicateDigest,
            definition = JsonSerializer.Deserialize<JsonElement>(savedDefText),
        }, Web);

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.trade_query_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'save',
                   sha256(convert_to(jsonb_build_array('save', $2::text, $3::text, $4::jsonb)::text, 'UTF8')),
                   $5
            FROM security.trade_query_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Id ?? DBNull.Value });
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.ExpectedVersion ?? DBNull.Value });
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    public static async Task<JsonElement> Delete(
        NpgsqlConnection connection,
        DeleteTradeQueryRequest request,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Id == Guid.Empty || request.ExpectedVersion == Guid.Empty)
            throw TradeQuery.Invalid("Supply valid request, query, and version identifiers.");

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);
        await RequireCurrentWriteContext(connection, ct);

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

        await using (var delCmd = new NpgsqlCommand(
            "DELETE FROM presentation.trade_queries WHERE id = $1 AND version = $2",
            connection))
        {
            delCmd.Parameters.AddWithValue(request.Id);
            delCmd.Parameters.AddWithValue(request.ExpectedVersion);
            if (await delCmd.ExecuteNonQueryAsync(ct) != 1)
            {
                await RequireIdentity(connection, ct);
                throw Conflict();
            }
        }

        var responseObj = JsonSerializer.SerializeToElement(new
        {
            deletedId = request.Id,
        }, Web);

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.trade_query_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'delete',
                   sha256(convert_to(jsonb_build_array('delete', $2::text, $3::text)::text, 'UTF8')),
                   $4
            FROM security.trade_query_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.AddWithValue(request.Id);
        receiptCmd.Parameters.AddWithValue(request.ExpectedVersion);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    private static async Task<TradeQueryResolution> ResolveWithContextAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        ParsedTradeQuery query,
        TradeQueryRegistry registry,
        AuthorizedQueryContext ctx,
        CancellationToken ct)
    {
        ValidateSelectors(query, ctx);

        var selectedBookIds = BookScope.Select(ctx.Books, query.Scope.BookIds, query.Scope.PortfolioIds)
            .Select(b => b.Id("id"))
            .ToImmutableArray();

        ImmutableHashSet<string>? requestedProducts = query.Filters?.InstrumentTypes is { } types
            ? [.. types]
            : null;

        var candidates = ImmutableArray.CreateBuilder<TradeQueryCandidate>();
        var omitted = ImmutableArray.CreateBuilder<OmittedTradeQueryProduct>();

        foreach (var contributor in registry.Contributors)
        {
            if (requestedProducts is not null && !contributor.Products.Any(p => requestedProducts.Contains(p.Code)))
                continue;

            var contributorResult = await contributor.ReadCandidatesAsync(
                connection,
                catalogId,
                selectedBookIds,
                query.TradeIds,
                requestedProducts,
                ctx.HeldPermissions,
                ct);
            candidates.AddRange(contributorResult.Candidates);
            omitted.AddRange(contributorResult.OmittedProducts);
        }

        if (selectedBookIds.IsEmpty && query.Mode == TradeQuery.ModeExplicitTrades && query.TradeIds is { Length: > 0 } emptyScopeIds)
            throw TradeQuery.UnavailableTrade(emptyScopeIds[0]);

        var distinctCheck = new HashSet<Guid>();
        foreach (var c in candidates)
        {
            if (!distinctCheck.Add(c.TradeId))
                throw new MarketDataException("trade_query_invalid", "Duplicate trade identity encountered while resolving trade query.");
        }

        var matched = candidates
            .Where(c => TradeQuery.Matches(c, query))
            .OrderBy(c => c.TradeReference ?? int.MaxValue)
            .ThenBy(c => c.TradeId.ToString("D"), StringComparer.Ordinal)
            .ToImmutableArray();

        if (query.Mode == TradeQuery.ModeExplicitTrades && query.TradeIds is { } expectedIds)
        {
            var matchedSet = matched.Select(t => t.TradeId).ToHashSet();
            foreach (var requiredId in expectedIds)
            {
                if (!matchedSet.Contains(requiredId))
                    throw TradeQuery.UnavailableTrade(requiredId);
            }
        }

        var byProduct = matched
            .GroupBy(t => t.Product, StringComparer.Ordinal)
            .ToImmutableDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var resolvedSetSha256 = TradeQuery.ComputeResolvedSetDigest(matched);
        return new TradeQueryResolution(
            query,
            selectedBookIds,
            matched,
            byProduct,
            omitted.ToImmutable(),
            resolvedSetSha256);
    }

    private static void ValidateSelectors(ParsedTradeQuery query, AuthorizedQueryContext ctx)
    {
        foreach (var portfolioId in query.Scope.PortfolioIds)
        {
            if (!ctx.PortfoliosById.ContainsKey(portfolioId))
                throw TradeQuery.UnavailableSelector("portfolio", portfolioId.ToString("D"));
        }
        foreach (var bookId in query.Scope.BookIds)
        {
            if (!ctx.BooksById.ContainsKey(bookId))
                throw TradeQuery.UnavailableSelector("book", bookId.ToString("D"));
        }

        var f = query.Filters;
        if (f is null) return;

        if (f.LegalEntityIds is { } les)
        {
            foreach (var id in les)
            {
                if (!ctx.LegalEntitiesById.ContainsKey(id))
                    throw TradeQuery.UnavailableSelector("legal_entity", id.ToString("D"));
            }
        }
        if (f.CounterpartyIds is { } cps)
        {
            foreach (var id in cps)
            {
                if (!ctx.CounterpartiesById.ContainsKey(id))
                    throw TradeQuery.UnavailableSelector("counterparty", id.ToString("D"));
            }
        }
        if (f.TraderIds is { } trs)
        {
            foreach (var id in trs)
            {
                if (!ctx.TradersById.ContainsKey(id))
                    throw TradeQuery.UnavailableSelector("trader", id.ToString("D"));
            }
        }
        if (f.Commodities is { } comm)
        {
            foreach (var code in comm.Codes)
            {
                if (!ctx.CommoditiesByCode.ContainsKey(code))
                    throw TradeQuery.UnavailableSelector("commodity", code);
            }
        }
        if (f.Currencies is { } currs)
        {
            foreach (var code in currs)
            {
                if (!ctx.CurrenciesByCode.ContainsKey(code))
                    throw TradeQuery.UnavailableSelector("currency", code);
            }
        }
    }

    private static async Task<AuthorizedQueryContext> ReadAuthorizedContextAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        var held = await ReadPermissions(connection, registry, ct);
        var canParties = held.Contains("ReadTradeParties");
        var books = await BookScope.Read(connection, catalogId, ct);
        var booksById = books.ToImmutableDictionary(b => b.Id("id"), b => b.Text("name"));
        var portfoliosById = books
            .GroupBy(b => b.Id("portfolio_id"))
            .ToImmutableDictionary(g => g.Key, g => g.First().Text("portfolio"));

        var legalEntities = canParties
            ? [.. (await TradeParties.Catalog(connection, catalogId, entities: true, ct))
                .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id)
                .Select(x => new NamedItem(x.Id, x.Code, x.Name))]
            : ImmutableArray<NamedItem>.Empty;
        var counterparties = canParties
            ? [.. (await TradeParties.Catalog(connection, catalogId, entities: false, ct))
                .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id)
                .Select(x => new NamedItem(x.Id, x.Code, x.Name))]
            : ImmutableArray<NamedItem>.Empty;
        if (canParties && !await PreviewDatabase.HasPermission(connection, "ReadTradeParties", ct))
            throw new PreviewDeniedException();

        var traders = await ReadTradersAsync(connection, catalogId, ct);
        var commodities = await ReadCommoditiesAsync(connection, catalogId, ct);
        var currencies = await ReadCurrenciesAsync(connection, catalogId, ct);

        return new AuthorizedQueryContext(
            HeldPermissions: held,
            CanReadTradeParties: canParties,
            Books: books,
            BooksById: booksById,
            PortfoliosById: portfoliosById,
            LegalEntities: legalEntities,
            LegalEntitiesById: legalEntities.ToImmutableDictionary(x => x.Id, x => x.Name),
            Counterparties: counterparties,
            CounterpartiesById: counterparties.ToImmutableDictionary(x => x.Id, x => x.Name),
            Traders: traders,
            TradersById: traders.ToImmutableDictionary(x => x.Id, x => x.Name),
            Commodities: commodities,
            CommoditiesByCode: commodities.ToImmutableDictionary(x => x.Code, x => x.Name, StringComparer.Ordinal),
            Currencies: currencies,
            CurrenciesByCode: currencies.ToImmutableDictionary(x => x.Code, x => x, StringComparer.Ordinal));
    }

    private static async Task<ImmutableArray<NamedItem>> ReadTradersAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        CancellationToken ct)
    {
        var rows = await PreviewDatabase.Rows(
            connection,
            """
            WITH heads AS (
             SELECT DISTINCT ON (id) id, code, name
             FROM trading.traders
             WHERE catalog_id = $1
             ORDER BY id, revision DESC
            )
            SELECT row_to_json(r)::text FROM (
             SELECT id, code, name FROM heads ORDER BY name, id
            ) r
            """,
            [catalogId],
            ct);
        return [.. rows.Select(r => new NamedItem(r.Id("id"), r.Text("code"), r.Text("name")))];
    }

    private static async Task<ImmutableArray<CodeItem>> ReadCommoditiesAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        CancellationToken ct)
    {
        var rows = await PreviewDatabase.Rows(
            connection,
            """
            WITH rev_rank AS (
             SELECT mr.reference_catalog_id, mr.reference_revision_id, max(ke.event_order) AS ord
             FROM market_data.revisions mr
             JOIN market_data.knowledge_events ke
              ON ke.catalog_id = mr.catalog_id AND ke.revision_id = mr.id AND ke.observation_id IS NULL
             WHERE mr.catalog_id = $1
             GROUP BY mr.reference_catalog_id, mr.reference_revision_id
            ),
            latest AS (
             SELECT DISTINCT ON (c.code) c.code::text AS code, c.name::text AS name
             FROM ref_data.commodities c
             LEFT JOIN rev_rank rr ON (rr.reference_catalog_id, rr.reference_revision_id) = (c.catalog_id, c.revision_id)
             ORDER BY c.code, coalesce(rr.ord, 0) DESC, c.catalog_id, c.revision_id
            )
            SELECT row_to_json(x)::text FROM (
             SELECT code, name FROM latest ORDER BY name, code
            ) x
            """,
            [catalogId],
            ct);
        return [.. rows.Select(r => new CodeItem(r.Text("code"), r.Text("name")))];
    }

    private static async Task<ImmutableArray<CurrencyItem>> ReadCurrenciesAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        CancellationToken ct)
    {
        var rows = await PreviewDatabase.Rows(
            connection,
            """
            WITH rev_rank AS (
             SELECT mr.reference_catalog_id, mr.reference_revision_id, max(ke.event_order) AS ord
             FROM market_data.revisions mr
             JOIN market_data.knowledge_events ke
              ON ke.catalog_id = mr.catalog_id AND ke.revision_id = mr.id AND ke.observation_id IS NULL
             WHERE mr.catalog_id = $1
             GROUP BY mr.reference_catalog_id, mr.reference_revision_id
            ),
            latest AS (
             SELECT DISTINCT ON (c.code)
              c.code::text AS code,
              c.display_code::text AS display_code,
              c.name::text AS name
             FROM ref_data.currencies c
             LEFT JOIN rev_rank rr ON (rr.reference_catalog_id, rr.reference_revision_id) = (c.catalog_id, c.revision_id)
             ORDER BY c.code, coalesce(rr.ord, 0) DESC, c.catalog_id, c.revision_id
            )
            SELECT row_to_json(x)::text FROM (
             SELECT code, display_code, name FROM latest ORDER BY display_code, code
            ) x
            """,
            [catalogId],
            ct);
        return [.. rows.Select(r => new CurrencyItem(r.Text("code"), r.Text("display_code"), r.Text("name")))];
    }

    private static async Task<HashSet<string>> ReadPermissions(
        NpgsqlConnection connection,
        TradeQueryRegistry registry,
        CancellationToken ct)
    {
        var needed = registry.Products.Values
            .SelectMany(p => p.ExtraPermissions)
            .Append("ReadTradeParties")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        await using var cmd = new NpgsqlCommand(
            "SELECT coalesce(array_agg(p ORDER BY p), ARRAY[]::text[]) FROM unnest($1::text[]) p WHERE security.has_permission(p)",
            connection);
        cmd.Parameters.AddWithValue(needed);
        var granted = (string[]?)await cmd.ExecuteScalarAsync(ct) ?? [];
        return granted.ToHashSet(StringComparer.Ordinal);
    }

    private static async Task RequireIdentity(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM security.trade_query_identity()", connection);
        if (await cmd.ExecuteScalarAsync(ct) is null) throw new PreviewDeniedException();
    }

    private static async Task RequireCurrentWriteContext(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT security.current_write_context()", connection);
        if (!Equals(await cmd.ExecuteScalarAsync(ct), true)) throw HistoricalReadOnly();
    }

    private static async Task EnsureStoredJsonbWithinLimit(NpgsqlConnection connection, string canonicalJson, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT octet_length($1::jsonb::text)", connection);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, canonicalJson);
        if ((int)(await cmd.ExecuteScalarAsync(ct))! > TradeQuery.MaxSavedBytes)
            throw TradeQuery.Invalid($"Saved trade query definition exceeds {TradeQuery.MaxSavedBytes} bytes.");
    }

    private static async Task LockIdentity(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var guard = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(tenant_id::text||workspace_id::text||principal_id::text||'trade_query',0)) FROM security.trade_query_identity()",
            connection);
        await using var reader = await guard.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new PreviewDeniedException();
    }

    private static async Task<JsonElement?> CheckReplay(
        NpgsqlConnection connection,
        Guid requestId,
        string operation,
        string hashExpr,
        Action<NpgsqlParameterCollection> bind,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT operation, body_hash = ({hashExpr}), response::text FROM presentation.trade_query_requests WHERE request_id = $1 AND $2 IS NOT NULL",
            connection);
        cmd.Parameters.AddWithValue(requestId);
        cmd.Parameters.AddWithValue(operation);
        bind(cmd.Parameters);
        string storedOp;
        bool hashMatches;
        string responseJson;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            storedOp = reader.GetString(0);
            hashMatches = reader.GetBoolean(1);
            responseJson = reader.GetString(2);
        }
        await RequireIdentity(connection, ct);
        if (storedOp != operation || !hashMatches) throw RequestConflict();
        return JsonSerializer.Deserialize<JsonElement>(responseJson);
    }

    private static string? FormatDate(DateOnly? d) =>
        d is DateOnly val ? val.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    private static string LifecycleLabel(string code) => code switch
    {
        "active" => "Active",
        "terminated" => "Terminated",
        "closed" => "Closed",
        "expired" => "Expired",
        _ => code,
    };
}
