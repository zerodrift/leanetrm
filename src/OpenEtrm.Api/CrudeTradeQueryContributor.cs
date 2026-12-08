using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Npgsql;

namespace OpenEtrm.Api;

// Crude D570 trade-query contributor (0542_crude_trade_query.sql).
internal sealed class CrudeTradeQueryContributor : ITradeQueryContributor
{
    public static CrudeTradeQueryContributor Instance { get; } = new();

    [ModuleInitializer]
    internal static void RegisterModule() => TradeQueryRegistry.Default.Register(Instance);

    public string Module => "crude";

    public ImmutableArray<TradeQueryProductSpec> Products { get; } =
    [
        new("physical_crude", "Physical crude", "crude", []),
    ];

    public async Task<TradeQueryContributorResult> ReadCandidatesAsync(
        NpgsqlConnection connection,
        Guid catalogId,
        ImmutableArray<Guid> bookIds,
        ImmutableArray<Guid>? tradeIds,
        ImmutableHashSet<string>? requestedProducts,
        HashSet<string> heldPermissions,
        CancellationToken ct)
    {
        var (active, omitted) = TradeQueryCandidateReader.ResolveModuleAuthorization(Products, requestedProducts, heldPermissions);
        if (active is null)
            return new([], omitted);
        var candidates = await TradeQueryCandidateReader.ReadFromFunctionAsync(
            connection,
            "security.crude_trade_query_candidates",
            catalogId,
            bookIds,
            tradeIds,
            active,
            ct);
        return new(candidates, omitted);
    }
}
