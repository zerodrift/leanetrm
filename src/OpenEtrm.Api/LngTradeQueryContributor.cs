using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Npgsql;

namespace OpenEtrm.Api;

// LNG D570 trade-query contributor (0543_lng_trade_query.sql).
internal sealed class LngTradeQueryContributor : ITradeQueryContributor
{
    public static LngTradeQueryContributor Instance { get; } = new();

    [ModuleInitializer]
    internal static void RegisterModule() => TradeQueryRegistry.Default.Register(Instance);

    public string Module => "lng";

    public ImmutableArray<TradeQueryProductSpec> Products { get; } =
    [
        new("physical_lng", "Physical LNG", "lng", []),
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
            "security.lng_trade_query_candidates",
            catalogId,
            bookIds,
            tradeIds,
            active,
            ct);
        return new(candidates, omitted);
    }
}
