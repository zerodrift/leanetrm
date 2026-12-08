using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Npgsql;

namespace OpenEtrm.Api;

// Core D570 trade-query contributor: financial instruments and FX trades (0539_core_trade_queries.sql).
internal sealed class CoreTradeQueryContributor : ITradeQueryContributor
{
    public static CoreTradeQueryContributor Instance { get; } = new();

    [ModuleInitializer]
    internal static void RegisterModule() => TradeQueryRegistry.Default.Register(Instance);

    public string Module => "core";

    public ImmutableArray<TradeQueryProductSpec> Products { get; } =
    [
        new("future", "Futures", "core", []),
        new("financial_swap", "Financial swaps", "core", []),
        new("heat_rate", "Heat-rate swaps", "core", []),
        new("futures_option", "Futures options", "core", []),
        new("fx_forward", "FX forwards", "core", []),
        new("fx_swap", "FX swaps", "core", []),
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
            "security.core_trade_query_candidates",
            catalogId,
            bookIds,
            tradeIds,
            active,
            ct);
        return new(candidates, omitted);
    }
}
