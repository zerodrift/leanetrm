using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Npgsql;

namespace OpenEtrm.Api;

internal static class FxTradeBlotter
{
    internal static async Task<FxRun> Run(
        NpgsqlConnection connection,
        PreviewDatabase database,
        PreviewData data,
        InputFrame frame,
        ImmutableArray<Guid> books,
        ImmutableArray<Guid> portfolios,
        FxValuationSelection? fxValuation,
        CancellationToken ct,
        TradePositionSelection? position = null,
        TradeQueryResolution? query = null)
    {
        var trades = query?.TradeIdsFor(FxTradePositions.ForwardType, FxTradePositions.SwapType);
        if (trades is { IsEmpty: true }) return new(connection, database, data, frame, [], fxValuation);
        return new(connection, database, data, frame, await FxTradePositions.Read(connection, database.Manifest, books, portfolios, ct, position, trades: trades), fxValuation);
    }

    internal sealed class FxRun(
        NpgsqlConnection connection,
        PreviewDatabase database,
        PreviewData data,
        InputFrame frame,
        ImmutableArray<FxTradePosition> positions,
        FxValuationSelection? fxValuation) : IBlotterProductRun
    {
        public int Positions => positions.Length;

        public async IAsyncEnumerable<ImmutableArray<JsonObject>> Units([EnumeratorCancellation] CancellationToken ct)
        {
            if (positions.IsEmpty) yield break;
            var (values, unavailable) = await FxTradePortfolio.EvaluateForBlotter(connection, database, data, frame, positions, fxValuation, ct);
            foreach (var position in positions)
            {
                var row = position.Holding();
                var key = (position.Trade, position.Binding);
                if (values.TryGetValue(key, out var pv))
                    row["presentValue"] = pv.ToExactString();
                else if (unavailable.TryGetValue(key, out var reason))
                    row["unavailableReason"] = reason;
                else
                    row["unavailableReason"] = "fx_table_not_selected";
                yield return [row];
            }
        }
    }
}
