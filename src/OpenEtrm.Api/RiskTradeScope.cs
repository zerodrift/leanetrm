using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

public sealed record RiskTradeChoice(Guid TradeId,Guid BookId,string TradeReference,string Product)
{
    public bool Available{get;init;}=true;
    public int Revision{get;init;}=1;
}
public sealed class RiskTradeSelection
{
    internal ImmutableArray<RiskTradeChoice> Trades{get;}
    internal ImmutableHashSet<Guid> Ids{get;}
    internal RiskTradeSelection(ImmutableArray<RiskTradeChoice> trades){Trades=trades;Ids=trades.Select(t=>t.TradeId).ToImmutableHashSet();}
    internal ImmutableArray<Guid> For(string product)=>[..Trades.Where(t=>t.Product==product).Select(t=>t.TradeId)];
}
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record RiskScopeRequest(
    [property: System.Text.Json.Serialization.JsonRequired] FuturesReadRequest Context,
    [property: System.Text.Json.Serialization.JsonRequired] JsonElement Query,
    [property: System.Text.Json.Serialization.JsonRequired] int Offset,
    [property: System.Text.Json.Serialization.JsonRequired] int Limit);

internal sealed record ResolvedRiskScope(
    TradeQueryResolution Resolution,
    ImmutableArray<Guid> BookIds,
    ImmutableArray<JsonElement> Books,
    RiskTradeSelection? Selection);

internal sealed record WorkerJobTradesSnapshot(
    ParsedTradeQuery Query,
    string PredicateDigest,
    string ResolvedSetSha256,
    ImmutableArray<(Guid TradeId,int Revision)> Trades,
    ImmutableArray<OmittedTradeQueryProduct> OmittedProducts=default);

internal static class RiskTradeScope
{
    internal const int MaxSelected=TradeQuery.MaxExplicitTrades;
    internal static RiskTradeSelection? Select(ImmutableArray<RiskTradeChoice> available,ImmutableArray<Guid>? ids)
    {
        if(ids is null)return null; // The existing whole-book contract, also explicitly selectable by new clients.
        var selected=ids.Value;
        if(selected.IsDefaultOrEmpty||selected.Length>MaxSelected||selected.Any(id=>id==Guid.Empty)||
            selected.Distinct().Count()!=selected.Length||available.IsDefault||
            selected.Any(id=>available.Count(t=>t.TradeId==id&&t.Available)!=1))
            throw new MarketDataException("risk_trade_scope",$"Choose one to {MaxSelected} distinct trades available in the selected books and retained context, or explicitly select all trades.");
        return new([..available.Where(t=>selected.Contains(t.TradeId))]);
    }
    internal static RiskTradeSelection SelectionFromResolution(TradeQueryResolution resolution)=>
        new([..resolution.MatchedTrades.Select(t=>new RiskTradeChoice(
            t.TradeId,t.BookId,t.TradeReference is int num?TradingReference.Trade(num):"Trade reference unavailable",t.Product)
            {Available=t.TradeReference is not null,Revision=t.Revision})]);
    internal static async Task<(ImmutableArray<RiskTradeChoice> Trades,bool AllAvailable)> Read(NpgsqlConnection connection,Guid catalog,
        ImmutableArray<Guid> books,CancellationToken ct,ImmutableArray<Guid>? ids=null)
    {
        if(books.IsEmpty||ids is {IsEmpty:true})return ([],true);
        // Select heads before applying book scope: an amendment can move a trade.
        // This directory reads retained booking identity, never PV or market inputs.
        var rows=await PreviewDatabase.Rows(connection,"""
            WITH revisions AS(
             SELECT trade_id,book_id,revision,'future' product FROM trading.trade_revisions WHERE catalog_id=$1
             UNION ALL SELECT r.trade_id,r.book_id,r.revision,
              CASE WHEN si.implementation='factor_scheduled_financial_swap_v1' THEN 'heat_rate' ELSE 'financial_swap' END
              FROM trading.swap_trade_revisions r
              LEFT JOIN trading.swap_instruments si ON(si.catalog_id,si.instrument_id)=(r.catalog_id,r.instrument_id)
              WHERE r.catalog_id=$1
             UNION ALL SELECT trade_id,book_id,revision,'physical_gas' FROM trading.gas_trade_revisions WHERE catalog_id=$1
             UNION ALL SELECT trade_id,book_id,revision,'physical_lng' FROM trading.lng_trade_revisions WHERE catalog_id=$1
             UNION ALL SELECT trade_id,book_id,revision,'physical_crude' FROM trading.crude_trade_revisions WHERE catalog_id=$1
             UNION ALL SELECT trade_id,book_id,revision,'futures_option' FROM trading.futures_option_trade_revisions WHERE catalog_id=$1
            ), heads AS(SELECT DISTINCT ON(product,trade_id) * FROM revisions ORDER BY product,trade_id,revision DESC)
            SELECT row_to_json(r)::text FROM(
             SELECT h.*,t.reference_number trade_reference FROM heads h
             LEFT JOIN trading.trade_references t ON(t.catalog_id,t.trade_id)=($1,h.trade_id)
             WHERE h.book_id=ANY($2::uuid[]) AND($3::uuid[] IS NULL OR h.trade_id=ANY($3::uuid[])) ORDER BY t.reference_number,h.trade_id)r
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        // PPA heads are available to the worker only through a lease-fenced
        // identity projection, not direct access to its retained booking ledger.
        var ppas=await PreviewDatabase.Rows(connection,"""
            SELECT (h.value||jsonb_build_object('product','ppa','trade_reference',t.reference_number))::text
            FROM security.risk_ppa_trade_heads($1,$2::uuid[],$3::uuid[]) h(value)
            LEFT JOIN trading.trade_references t ON(t.catalog_id,t.trade_id)=($1,(h.value->>'trade_id')::uuid)
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var services=await PreviewDatabase.Rows(connection,"""
            SELECT(h.value||jsonb_build_object('product','physical_gas_park_loan','trade_reference',t.reference_number))::text
            FROM security.risk_gas_park_loan_trade_heads($1,$2::uuid[],$3::uuid[]) h(value)
            LEFT JOIN trading.trade_references t ON(t.catalog_id,t.trade_id)=($1,(h.value->>'trade_id')::uuid)
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        rows=rows.AddRange(services);
        var custody=await PreviewDatabase.Rows(connection,"""
            SELECT(h.value||jsonb_build_object('product','physical_gas_park_custody','trade_reference',t.reference_number))::text
            FROM security.risk_gas_park_custody_trade_heads($1,$2::uuid[],$3::uuid[]) h(value)
            LEFT JOIN trading.trade_references t ON(t.catalog_id,t.trade_id)=($1,(h.value->>'trade_id')::uuid)
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        rows=rows.AddRange(custody);
        var transport=await PreviewDatabase.Rows(connection,"""
            SELECT(h.value||jsonb_build_object('product','physical_gas_transport','trade_reference',t.reference_number))::text
            FROM security.risk_gas_transport_financial_trade_heads($1,$2::uuid[],$3::uuid[]) h(value)
            LEFT JOIN trading.trade_references t ON(t.catalog_id,t.trade_id)=($1,(h.value->>'trade_id')::uuid)
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        rows=rows.AddRange(transport);
        var complete=!ppas.Any(r=>r.TryGetProperty("__unavailable_ppa_identity",out _));
        var operating=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','operating_right'))::text FROM jsonb_array_elements(
             security.operating_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var recs=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','rec_forward'))::text FROM jsonb_array_elements(
             security.rec_forward_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var heatRateCalls=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','heat_rate_call'))::text FROM jsonb_array_elements(
             security.heat_rate_call_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var gasStorage=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','gas_storage'))::text FROM jsonb_array_elements(
             security.gas_storage_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var isoFtr=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','iso_ftr_obligation'))::text FROM jsonb_array_elements(
             security.iso_ftr_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var fxTrades=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product',value->>'instrument_kind'))::text FROM jsonb_array_elements(
             security.fx_trade_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var isoFtrOptions=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','iso_ftr_option'))::text FROM jsonb_array_elements(
             security.iso_ftr_option_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var isoArrs=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','iso_arr'))::text FROM jsonb_array_elements(
             security.iso_arr_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        var isoVirtuals=await PreviewDatabase.Rows(connection,"""
            SELECT (value||jsonb_build_object('product','iso_virtual'))::text FROM jsonb_array_elements(
             security.iso_virtual_position_scope($1,$2::uuid[],ARRAY[]::uuid[],$3::uuid[]))
            """,[catalog,books.ToArray(),(object?)ids?.ToArray()??DBNull.Value],ct);
        rows=rows.AddRange(operating).AddRange(recs).AddRange(heatRateCalls).AddRange(gasStorage).AddRange(isoFtr).AddRange(fxTrades).AddRange(isoFtrOptions).AddRange(isoArrs).AddRange(isoVirtuals).AddRange(ppas.Where(r=>r.TryGetProperty("trade_id",out _))).OrderBy(r=>r.GetProperty("trade_reference").ValueKind==JsonValueKind.Null?int.MaxValue:int.Parse(r.Text("trade_reference"),CultureInfo.InvariantCulture))
            .ThenBy(r=>r.Id("trade_id")).ToImmutableArray();
        if(rows.Select(r=>r.Id("trade_id")).Distinct().Count()!=rows.Length)
            throw new MarketDataException("risk_trade_scope","Every available trade requires one exact visible booking identity.");
        ImmutableArray<RiskTradeChoice> choices=[..rows.Select(r=>new RiskTradeChoice(r.Id("trade_id"),r.Id("book_id"),
            r.OptionalText("trade_reference") is null?"Trade reference unavailable":TradingReference.Trade(r),r.Text("product"))
            {Available=r.OptionalText("trade_reference") is not null,Revision=int.Parse(r.Text("revision"),CultureInfo.InvariantCulture)})];
        return (choices,complete&&choices.All(t=>t.Available));
    }
    internal static async Task<RiskTradeSelection?> Resolve(NpgsqlConnection connection,Guid catalog,ImmutableArray<Guid> books,
        ImmutableArray<Guid>? ids,CancellationToken ct)
    {
        if(ids is {} values&&(values.IsDefaultOrEmpty||values.Length>MaxSelected||values.Any(id=>id==Guid.Empty)||values.Distinct().Count()!=values.Length))
            throw new MarketDataException("risk_trade_scope","Choose a nonempty bounded set of distinct trades, or explicitly choose all trades.");
        var available=await Read(connection,catalog,books,ct,ids);
        if(ids is null&&!available.AllAvailable)
            throw new MarketDataException("risk_trade_scope","The whole-book scope has an unreadable trade identity. Restore access or choose available individual trades.");
        return Select(available.Trades,ids);
    }
    internal static async Task<ResolvedRiskScope> ResolveQuery(NpgsqlConnection connection,Guid catalog,JsonElement queryElement,
        CancellationToken ct,bool allowEmptyFiltered=false)
    {
        var parsed=TradeQuery.Parse(queryElement,TradeQueryRegistry.Default.ProductCodes);
        var books=await BookScope.Read(connection,catalog,ct);
        var resolution=await TradeQueryStore.Resolve(connection,catalog,parsed,TradeQueryRegistry.Default,ct);
        var bookIds=resolution.ResolvedBookIds.Order().ToImmutableArray();
        if(bookIds.IsEmpty)throw new MarketDataException("risk_position","Select visible books before running risk.");
        if(parsed.IsWholeBookScope)
        {
            var available=await Read(connection,catalog,bookIds,ct,ids:null);
            if(!available.AllAvailable)
                throw new MarketDataException("risk_trade_scope","The whole-book scope has an unreadable trade identity. Restore access or choose available individual trades.");
            return new(resolution,bookIds,books,null);
        }
        if(!allowEmptyFiltered&&resolution.MatchedTrades.IsEmpty)
            throw new MarketDataException("risk_position","No visible trades match the selected trade query at this context.");
        var visibleRefs=await ReadVisibleTradeReferencesAsync(connection,catalog,resolution.MatchedTrades.Select(t=>t.TradeId),ct);
        if(resolution.MatchedTrades.Any(t=>!visibleRefs.ContainsKey(t.TradeId)))
            throw new MarketDataException("risk_trade_scope","A selected trade has an unreadable trade identity. Restore access or narrow the trade selection.");
        return new(resolution,bookIds,books,SelectionFromResolution(resolution));
    }
    private static async Task<Dictionary<Guid,int>> ReadVisibleTradeReferencesAsync(
        NpgsqlConnection connection,Guid catalog,IEnumerable<Guid> tradeIds,CancellationToken ct)
    {
        var ids=tradeIds.Distinct().ToArray();
        if(ids.Length==0)return [];
        var result=new Dictionary<Guid,int>(ids.Length);
        await using var cmd=new NpgsqlCommand(
            "SELECT trade_id,reference_number FROM trading.trade_references WHERE catalog_id=$1 AND trade_id=ANY($2::uuid[])",
            connection);
        cmd.Parameters.AddWithValue(catalog);
        cmd.Parameters.AddWithValue(ids);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))result[reader.GetGuid(0)]=reader.GetInt32(1);
        return result;
    }
    internal static async Task<WorkerJobTradesSnapshot?> ReadWorkerJobTrades(NpgsqlConnection connection,Guid jobId,Guid leaseToken,CancellationToken ct)
    {
        await using var cmd=ScheduleStore.Command(connection,"SELECT risk.worker_job_trades($1,$2)::text",jobId,leaseToken);
        var raw=await cmd.ExecuteScalarAsync(ct);
        if(raw is null or DBNull)return null;
        using var doc=JsonDocument.Parse((string)raw);
        var root=doc.RootElement;
        var parsed=TradeQuery.Parse(root.GetProperty("query"),TradeQueryRegistry.Default.ProductCodes);
        var predicateDigest=root.GetProperty("predicateDigest").GetString()??throw new MarketDataException("risk_trade_scope","Missing persisted trade query predicate digest.");
        var resolvedSetSha256=root.GetProperty("resolvedSetSha256").GetString()??throw new MarketDataException("risk_trade_scope","Missing persisted trade query resolved-set digest.");
        if(parsed.PredicateDigest!=predicateDigest)
            throw new MarketDataException("risk_trade_scope","The persisted trade query digest does not match its canonical predicate.");
        var builder=ImmutableArray.CreateBuilder<(Guid TradeId,int Revision)>();
        var seen=new HashSet<Guid>();
        foreach(var item in root.GetProperty("trades").EnumerateArray())
        {
            var tid=item.GetProperty("tradeId").GetGuid();
            var rev=item.GetProperty("revision").GetInt32();
            if(tid==Guid.Empty||rev<1||!seen.Add(tid))
                throw new MarketDataException("risk_trade_scope","The persisted trade-revision snapshot contains invalid or duplicate identities.");
            builder.Add((tid,rev));
        }
        var trades=builder.ToImmutable();
        if(TradeQuery.ComputeResolvedSetDigest(trades)!=resolvedSetSha256)
            throw new MarketDataException("risk_trade_scope","The persisted trade-revision snapshot does not match its admitted resolved-set digest.");
        return new(parsed,predicateDigest,resolvedSetSha256,trades);
    }
    internal static async Task<ResolvedRiskScope> ResolveWorkerScope(NpgsqlConnection connection,Guid catalog,
        WorkerJobTradesSnapshot snapshot,ImmutableArray<Guid> admittedBookIds,ImmutableArray<JsonElement> books,CancellationToken ct)
    {
        var selectedBooks=BookScope.Select(books,snapshot.Query.Scope.BookIds,snapshot.Query.Scope.PortfolioIds).Select(b=>b.Id("id")).Order().ToImmutableArray();
        if(selectedBooks.IsEmpty||!selectedBooks.SequenceEqual(admittedBookIds))
            throw new MarketDataException("risk_trade_scope","The worker's authorized books differ from the job's admitted scope.");
        if(snapshot.Query.IsWholeBookScope)
        {
            var available=await Read(connection,catalog,admittedBookIds,ct,ids:null);
            if(!available.AllAvailable)
                throw new MarketDataException("risk_trade_scope","The whole-book scope has an unreadable trade identity. Restore access or choose available individual trades.");
            VerifyWorkerTradesMatch(available.Trades,snapshot);
            var resolution=SyntheticWorkerResolution(snapshot,admittedBookIds,available.Trades);
            return new(resolution,admittedBookIds,books,null);
        }
        if(snapshot.Trades.IsEmpty)
            throw new MarketDataException("risk_position","No visible trades match the selected trade query at this context.");
        ImmutableArray<Guid> expectedIds=[..snapshot.Trades.Select(t=>t.TradeId)];
        var filtered=await Read(connection,catalog,admittedBookIds,ct,ids:expectedIds);
        if(filtered.Trades.Any(t=>!t.Available))
            throw new MarketDataException("risk_trade_scope","A trade in the job's admitted trade query snapshot is no longer readable.");
        VerifyWorkerTradesMatch(filtered.Trades,snapshot);
        var filteredResolution=SyntheticWorkerResolution(snapshot,admittedBookIds,filtered.Trades);
        return new(filteredResolution,admittedBookIds,books,new RiskTradeSelection(filtered.Trades));
    }
    internal static void VerifyWorkerTradesMatch(ImmutableArray<RiskTradeChoice> actual,WorkerJobTradesSnapshot snapshot)
    {
        if(actual.Length!=snapshot.Trades.Length)
            throw new MarketDataException("risk_trade_scope","The worker's visible trade set differs from the job's admitted trade query snapshot.");
        var actualMap=actual.ToDictionary(t=>t.TradeId,t=>t.Revision);
        foreach(var (tradeId,revision) in snapshot.Trades)
            if(!actualMap.TryGetValue(tradeId,out var actualRev)||actualRev!=revision)
                throw new MarketDataException("risk_trade_scope","A trade revision in the worker's view differs from the job's admitted trade query snapshot.");
        if(TradeQuery.ComputeResolvedSetDigest(actual.Select(t=>(t.TradeId,t.Revision)))!=snapshot.ResolvedSetSha256)
            throw new MarketDataException("risk_trade_scope","The worker's visible trade set digest differs from the job's admitted trade query snapshot.");
    }
    private static TradeQueryResolution SyntheticWorkerResolution(WorkerJobTradesSnapshot snapshot,ImmutableArray<Guid> bookIds,ImmutableArray<RiskTradeChoice> trades)
    {
        ImmutableArray<TradeQueryCandidate> matched=[..trades.Select(t=>new TradeQueryCandidate(
            t.TradeId,t.Revision,t.BookId,t.Product,null,null,null,null,null,[],[],null,null,null,"active"))];
        var byProduct=matched.GroupBy(t=>t.Product,StringComparer.Ordinal).ToImmutableDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        return new(snapshot.Query,bookIds,matched,byProduct,snapshot.OmittedProducts.IsDefault?[]:snapshot.OmittedProducts,snapshot.ResolvedSetSha256);
    }
    internal static async Task<object> Directory(NpgsqlConnection connection,Guid catalog,InputFrame frame,RiskScopeRequest body,CancellationToken ct)
    {
        if(body.Offset<0||body.Limit is <1 or >100)
            throw new MarketDataException("risk_trade_scope","Choose a bounded trade page from 1 to 100 rows.");
        var parsed=TradeQuery.Parse(body.Query,TradeQueryRegistry.Default.ProductCodes);
        var books=await BookScope.Read(connection,catalog,ct);
        var resolution=await TradeQueryStore.Resolve(connection,catalog,parsed,TradeQueryRegistry.Default,ct);
        var allAvailable=true;
        if(parsed.IsWholeBookScope&&!resolution.ResolvedBookIds.IsEmpty)
        {
            try
            {
                allAvailable=(await Read(connection,catalog,resolution.ResolvedBookIds,ct)).AllAvailable;
            }
            catch(PostgresException e) when(e.SqlState==PostgresErrorCodes.InsufficientPrivilege
                &&resolution.OmittedProducts.Any(o=>o.Product=="operating_right"))
            {
                allAvailable=false;
            }
        }
        var visibleRefs=await ReadVisibleTradeReferencesAsync(connection,catalog,resolution.MatchedTrades.Select(t=>t.TradeId),ct);
        ImmutableArray<RiskTradeChoice> choices=[..resolution.MatchedTrades.Select(t=>
        {
            var hasRef=visibleRefs.TryGetValue(t.TradeId,out var num);
            return new RiskTradeChoice(
                t.TradeId,t.BookId,hasRef?TradingReference.Trade(num):"Trade reference unavailable",t.Product)
                {Available=hasRef,Revision=t.Revision};
        })];
        allAvailable=allAvailable&&choices.All(t=>t.Available);
        var chosen=parsed.Mode==TradeQuery.ModeExplicitTrades?choices:[];
        return new{books,trades=choices.Skip(body.Offset).Take(body.Limit),selectedTrades=chosen,total=choices.Length,allAvailable,
            nextOffset=body.Offset+body.Limit<choices.Length?(int?)(body.Offset+body.Limit):null,snapshotId=frame.Id,frame.ContextId,frame.At,
            maxSelectedTrades=MaxSelected,queryCoverage=resolution.ToCoverage()};
    }
}
