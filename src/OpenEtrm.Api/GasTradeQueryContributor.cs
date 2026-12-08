using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Npgsql;

namespace OpenEtrm.Api;

// Gas D570 trade-query contributor (0541_gas_trade_query.sql).
internal sealed class GasTradeQueryContributor : ITradeQueryContributor
{
    public static GasTradeQueryContributor Instance { get; } = new();

    [ModuleInitializer]
    internal static void RegisterModule() => TradeQueryRegistry.Default.Register(Instance);

    public string Module => "gas";

    public ImmutableArray<TradeQueryProductSpec> Products { get; } =
    [
        new("physical_gas", "Physical gas", "gas", []),
        new("gas_storage", "Gas storage", "gas", []),
        new("physical_gas_park_loan", "Gas park and loan", "gas", ["ReadGasOwnedHoldings"], "Excluded because your workspace access does not include gas holdings access."),
        new("physical_gas_park_custody", "Gas park custody", "gas", ["ReadGasOwnedHoldings", "ReadGasOperations"], "Excluded because your workspace access does not include gas holdings and gas operations access."),
        new("physical_gas_transport", "Gas transport financial rights", "gas", []),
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
            "security.gas_trade_query_candidates",
            catalogId,
            bookIds,
            tradeIds,
            active,
            ct);
        return new(candidates, omitted);
    }
}
