using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Npgsql;

namespace OpenEtrm.Api;

// Power D570 trade-query contributor (0540_power_trade_query.sql).
internal sealed class PowerTradeQueryContributor : ITradeQueryContributor
{
    public static PowerTradeQueryContributor Instance { get; } = new();

    [ModuleInitializer]
    internal static void RegisterModule() => TradeQueryRegistry.Default.Register(Instance);

    public string Module => "power";

    public ImmutableArray<TradeQueryProductSpec> Products { get; } =
    [
        new("ppa", "Power purchase agreements", "power", []),
        new("operating_right", "Operating rights", "power", ["ReadPhysical"], "Excluded because your workspace access does not include physical operations access."),
        new("rec_forward", "REC forwards", "power", []),
        new("heat_rate_call", "Heat-rate call options", "power", []),
        new("iso_ftr_obligation", "ISO FTR/CRR obligations", "power", []),
        new("iso_ftr_option", "ISO FTR/CRR options", "power", []),
        new("iso_arr", "ISO ARR allocations", "power", []),
        new("iso_virtual", "ISO virtuals & UTC", "power", []),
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
            "security.power_trade_query_candidates",
            catalogId,
            bookIds,
            tradeIds,
            active,
            ct);
        return new(candidates, omitted);
    }
}
