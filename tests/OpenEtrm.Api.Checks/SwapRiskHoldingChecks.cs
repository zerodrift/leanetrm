using System.Collections.Immutable;
using System.Text.Json;
using Npgsql;
using OpenEtrm.Api;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.Rates;
using OpenEtrm.Shared.Temporal;

internal static class SwapRiskHoldingChecks
{
    public static async Task Scope(string path)
    {
        var root=Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_ROOT")??throw new InvalidOperationException("Use the owned preview runner.");
        await using var database=new PreviewDatabase(root);
        using var fixture=JsonDocument.Parse(File.ReadAllText(path));var request=fixture.RootElement;
        var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var context=JsonSerializer.Deserialize<ScheduleContext>(request.GetProperty("currentContext"),json)!;
        var frame=JsonSerializer.Deserialize<InputFrame>(request.GetProperty("frame"),json)! with{ContextId=context.ContextId};
        var supplemental=database.Manifest.InputMarkets??throw new Exception("The scope regression requires a declared supplemental market.");
        if(supplemental.Length==0)throw new Exception("The scope regression requires a declared supplemental market.");
        await using var scoped=new PreviewDatabase(database.Manifest with{InputMarkets=supplemental.Select(m=>m with{Frames=[]}).ToArray()},
            new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_AUTHENTICATOR")!){Timezone="UTC"},
            new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_RUNTIME")!){Timezone="UTC"});
        await scoped.WithIdentity("risk","RunScenario",async(connection,ct)=>
        {
            await MarketContextStore.Bind(connection,database.Manifest.CatalogId,context,ct);
            await using(var bind=ScheduleStore.Command(connection,"SELECT security.use_trading_context($1,$2)",database.Manifest.CatalogId,frame.At))
                await bind.ExecuteNonQueryAsync(ct);
            var data=await scoped.Read(connection,ct,observationIds:frame.ObservationIds);
            var catalog=JsonSerializer.SerializeToElement(await new PortfolioRiskPreview(scoped).Catalog(connection,data,frame,
                new(new(frame.Id,TradingBlotter.Convention,"retained",context.ContextId),TradeQuery.WholeScope([request.Id("bookId")],[])),ct),json);
            if(catalog.GetProperty("factors").GetArrayLength()==0)throw new Exception("The primary-only held book lost its risk factors.");
            Console.WriteLine("PASS portfolio scope: primary-only holdings do not read an unrelated supplemental market without a frame");
            return true;
        },CancellationToken.None);
    }
    public static async Task ReuseRevoked(string path)
    {
        var root=Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_ROOT")??throw new InvalidOperationException("Use the owned preview runner.");
        await using var database=new PreviewDatabase(root);
        using var fixture=JsonDocument.Parse(File.ReadAllText(path));var request=fixture.RootElement;
        var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var context=JsonSerializer.Deserialize<ScheduleContext>(request.GetProperty("currentContext"),json)!;
        var frame=JsonSerializer.Deserialize<InputFrame>(request.GetProperty("frame"),json)! with{ContextId=context.ContextId};
        async Task Bind(NpgsqlConnection connection,CancellationToken ct)
        {
            await MarketContextStore.Bind(connection,database.Manifest.CatalogId,context,ct);
            await using var bind=ScheduleStore.Command(connection,"SELECT security.use_trading_context($1,$2)",database.Manifest.CatalogId,frame.At);
            await bind.ExecuteNonQueryAsync(ct);
        }
        var holdings=await database.WithIdentity("risk","RunScenario",async(connection,ct)=>
        {
            await Bind(connection,ct);
            var data=await database.Read(connection,ct,observationIds:frame.ObservationIds);
            var resolved=await new SwapStore(database).ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],[],ct);
            var reused=await new PortfolioValuation(database).ReuseSwapHoldings(connection,resolved,[request.Id("bookId")],[],context,frame.At,ct);
            if(!reused.SequenceEqual(resolved))throw new Exception("Authorized reuse changed exact resolved inputs, quantities or settlement state.");
            var row=resolved[0].Row;
            var excluded=new ExcludedPosition(row.Id("trade_id"),row.Id("binding_id"),row.Id("book_id"),TradingReference.Trade(row),"financial_swap","missing_observation");
            var survivors=await new PortfolioValuation(database).ReuseSwapHoldings(connection,resolved,[request.Id("bookId")],[excluded],context,frame.At,ct);
            if(!survivors.SequenceEqual(resolved.Skip(1)))throw new Exception("Reuse exclusions changed another binding's exact inputs.");
            async Task Reject(string code,ImmutableArray<Guid> books,ImmutableArray<ExcludedPosition> exclusions,ScheduleContext selected,DateTimeOffset at)
            {
                try{await new PortfolioValuation(database).ReuseSwapHoldings(connection,resolved,books,exclusions,selected,at,ct);}
                catch(MarketDataException error)when(error.Code==code){return;}
                throw new Exception("Expected exact reuse refusal "+code);
            }
            await Reject("risk_contract",[request.Id("bookId")],[excluded,excluded],context,frame.At);
            await Reject("risk_contract",[request.Id("bookId")],[excluded with{BindingId=Guid.NewGuid()}],context,frame.At);
            await Reject("portfolio_context",[request.Id("unsupportedBookId")],[],context,frame.At);
            await Reject("portfolio_context",[request.Id("bookId")],[],context with{ContextId=Guid.NewGuid()},frame.At);
            await Reject("portfolio_context",[request.Id("bookId")],[],context,frame.At.AddHours(1));
            Console.WriteLine("PASS portfolio reuse: exact inputs and binding exclusions retained; changed book/context/instant and duplicate or unknown bindings refused");
            return resolved;
        },CancellationToken.None);
        if(holdings.Length!=3)throw new Exception("Expected the complete synthetic held scope before reuse.");
        // Control-plane revocations serialize behind an active request's epoch
        // fence. Release that first transaction before the owned fixture revokes
        // reference access, then directly challenge the reuse guard with the old
        // resolved inputs under the same certified financial context.
        await File.WriteAllTextAsync(path+".reuse-ready","ready");
        var deadline=DateTimeOffset.UtcNow.AddSeconds(15);
        while(!File.Exists(path+".reuse-release"))
        {
            if(DateTimeOffset.UtcNow>=deadline)throw new Exception("Owned reference revocation was not released.");
            await Task.Delay(20);
        }
        var guardReached=false;
        try
        {
            await database.WithIdentity<bool>("risk","RunScenario",async(connection,ct)=>
            {
                await Bind(connection,ct);
                await using(var rights=ScheduleStore.Command(connection,"SELECT security.has_permission('RunScenario') AND security.trading_access($1,'ReadTrades') AND security.market_access($1,'ReadMarketData')",database.Manifest.CatalogId))
                    if(await rights.ExecuteScalarAsync(ct) is not true)throw new Exception("The reference-only revocation also removed ordinary portfolio authority.");
                guardReached=true;
                await new PortfolioValuation(database).ReuseSwapHoldings(connection,holdings,[request.Id("bookId")],[],context,frame.At,ct);
                throw new Exception("Cached resolved holdings escaped a reference revocation.");
            },CancellationToken.None);
        }
        catch(PostgresException error)when(error.SqlState=="42501"&&guardReached)
        {Console.WriteLine("PASS portfolio reuse: reference revocation refuses previously resolved holdings under the same certified context");}
        await database.WithIdentity("risk","RunScenario",async(connection,ct)=>
        {
            await Bind(connection,ct);
            await using(var visible=ScheduleStore.Command(connection,"SELECT count(*) FROM trading.swap_trade_revisions WHERE catalog_id=$1",database.Manifest.CatalogId))
                if((long)(await visible.ExecuteScalarAsync(ct))!<3)throw new Exception("The missing-reference regression requires visible retained parent revisions.");
            try{await new SwapStore(database).Rows(connection,null,ct,[request.Id("bookId")]);}
            catch(PreviewDeniedException)
            {Console.WriteLine("PASS scoped swap rows: visible parents with hidden exact reference children refuse instead of omitting holdings");return true;}
            throw new Exception("Visible selected swap revisions disappeared through a reference join without refusal.");
        },CancellationToken.None);
    }

    public static async Task Run(string path,bool denied,bool expired=false)
    {
        var root=Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_ROOT")??throw new InvalidOperationException("Use the owned preview runner.");
        await using var database=new PreviewDatabase(root);
        using var fixture=JsonDocument.Parse(File.ReadAllText(path));
        var request=fixture.RootElement;
        var current=JsonSerializer.Deserialize<ScheduleContext>(request.GetProperty("currentContext"),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var frame=JsonSerializer.Deserialize<InputFrame>(request.GetProperty("frame"),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var store=new SwapStore(database);
        var passed=0;
        void Check(string name,bool valid){if(!valid)throw new Exception(name);passed++;Console.WriteLine("PASS stored swap risk: "+name);}
        async Task Read(Func<NpgsqlConnection,PreviewData,CancellationToken,Task> work,ScheduleContext? context=null,string profile="trader",string permission="ReadTrades")
            =>await database.WithIdentity(profile,permission,async(connection,ct)=>
            {
                await MarketContextStore.Bind(connection,database.Manifest.CatalogId,context??current,ct);
                await using(var bind=ScheduleStore.Command(connection,"SELECT security.use_trading_context($1,$2)",database.Manifest.CatalogId,frame.At))await bind.ExecuteNonQueryAsync(ct);
                var data=await database.Read(connection,ct,observationIds:frame.ObservationIds.Add(request.Id("frozenObservationId")));
                await work(connection,data,ct);return true;
            },CancellationToken.None);
        if(expired)
        {
            // This adversarial read must remain blocked past the independent
            // eight-second grant expiry. Keep the normal preview's five-second
            // command budget unchanged and extend only this owned test request.
            using var lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var runtimeConfig=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_RUNTIME")!)
                {CommandTimeout=15,Timeout=5,Timezone="UTC"};
            await using var authenticator=new NpgsqlConnection(Environment.GetEnvironmentVariable("OPENETRM_PREVIEW_AUTHENTICATOR"));
            await authenticator.OpenAsync(lifetime.Token);
            await using var issue=ScheduleStore.Command(authenticator,"SELECT security.issue_context($1,$2,$3,$4,$5,NULL,$6::name,60)",
                database.Manifest.IdentityIssuer,"risk","human_interactive",database.Manifest.TenantId,database.Manifest.WorkspaceId,"preview_runtime");
            var token=(Guid)(await issue.ExecuteScalarAsync(lifetime.Token)??throw new PreviewDeniedException());
            await using var connection=new NpgsqlConnection(runtimeConfig.ConnectionString);
            await connection.OpenAsync(lifetime.Token);
            await using var transaction=await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted,lifetime.Token);
            using var admissions=database.OwnReadTransaction(connection,transaction);
            await using(var bind=ScheduleStore.Command(connection,"SELECT security.use_context($1)",token))await bind.ExecuteNonQueryAsync(lifetime.Token);
            if(!await PreviewDatabase.HasPermission(connection,"RunValuation",lifetime.Token))throw new PreviewDeniedException();
            await MarketContextStore.Bind(connection,database.Manifest.CatalogId,current,lifetime.Token);
            await using(var bind=ScheduleStore.Command(connection,"SELECT security.use_trading_context($1,$2)",database.Manifest.CatalogId,frame.At))await bind.ExecuteNonQueryAsync(lifetime.Token);
            var data=await database.Read(connection,lifetime.Token,observationIds:frame.ObservationIds.Add(request.Id("frozenObservationId")));
            var refused=false;
            try
            {
                var frozen=frame with
                {
                    ContextId=current.ContextId,ObservationIds=frame.ObservationIds.Add(request.Id("frozenObservationId")),
                    FrozenObservationIds=[request.Id("frozenObservationId")]
                };
                var policy=new PortfolioValuationPolicy(CurveModel.NumericalPolicy,RiskEngine.ExactNumericalPolicy,FuturesRisk.Implementation,
                    SwapStore.Convention,ZeroRateCurve.Policy,DiscountInterpolation.Policy,QuoteBump.Convention,"trading_tick",1);
                await new PortfolioValuation(database).Calculate(connection,data,frozen,current,[request.Id("bookId")],policy,lifetime.Token);
            }
            catch(PostgresException error)when(error.SqlState=="42501"){refused=true;}
            await transaction.RollbackAsync(lifetime.Token);
            Check("ReadTrades expiry during a blocked portfolio read refuses all result evidence",refused);
            await database.WithIdentity("risk","RunValuation",async(connection,ct)=>
            {
                await using var command=ScheduleStore.Command(connection,"SELECT security.has_permission('ReadMarketData') AND security.has_permission('RunValuation') AND security.has_permission('RunScenario') AND NOT security.has_permission('ReadTrades')");
                Check("only the independent ReadTrades grant expired",await command.ExecuteScalarAsync(ct) is true);
                return true;
            },CancellationToken.None);
            return;
        }
        if(denied)
        {
            await database.WithIdentity("trader","ReadTrades",async(connection,ct)=>
            {
                await using var access=ScheduleStore.Command(connection,"SELECT security.market_access($1,'ReadMarketData')",database.Manifest.CatalogId);
                Check("the exact market scope is currently revoked",await access.ExecuteScalarAsync(ct) is false);
                return true;
            },CancellationToken.None);
            var materializationEntered=false;var refused=false;
            try{await Read(async(connection,data,ct)=>
            {
                materializationEntered=true;
                await store.ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],excluded:[],ct);
            });}
            catch(PreviewDeniedException){refused=true;}
            catch(PostgresException error)when(error.SqlState=="42501"){refused=true;}
            catch(TemporalException error)when(error.Code=="knowledge_coverage"){refused=true;}
            Check("revoked exact market scope refuses the read before materialization",refused&&!materializationEntered);
            return;
        }
        await Read(async(connection,data,ct)=>
        {
            var snapshot=data.Snapshot(frame);
            var final=data.Snapshot(frame with {ObservationIds=[request.Id("frozenObservationId")]}).Selections.Single();
            var frozen=snapshot with { Selections=snapshot.Selections.Add(final with {Input=final.Input with {Use=InputUse.FrozenFact}}) };
            var pinned=frame with{ContextId=current.ContextId};
            var holdings=await store.ReadRiskHoldings(connection,data,pinned,[request.Id("bookId")],excluded:[],ct,frozen);
            var expected=request.GetProperty("holdings").EnumerateArray().ToArray();
            var scopedRows=await store.Rows(connection,null,ct,[request.Id("bookId")]);
            Check("risk row materialization contains only the three latest visible scoped bindings",scopedRows.Length==3&&
                scopedRows.All(row=>expected.Any(e=>e.Id("tradeId")==row.Id("trade_id")&&e.Text("revision")==row.Text("revision"))));
            var historicalRows=await store.Rows(connection,request.Id("amendedTradeId"),ct);
            Check("trade history still materializes both visible amendment revisions",historicalRows.Length==2&&historicalRows.Select(row=>row.Text("revision")).SequenceEqual(new[]{"1","2"}));
            var outsideRows=await store.Rows(connection,null,ct,[request.Id("unsupportedBookId")]);
            Check("book scope follows latest revision and retains the transferred daily trade only in its destination",outsideRows.Length==1&&outsideRows[0].Id("trade_id")==request.GetProperty("actualCases")[0].Id("tradeId")&&outsideRows[0].Text("revision")=="2");

            Check("actual persisted latest revisions retain their external quantities and exact references",holdings.Length==3&&holdings.All(holding=>
            {
                var row=expected.Single(e=>e.Id("tradeId")==holding.Row.Id("trade_id"));
                return holding.Instrument.Id==row.Id("instrumentId")&&holding.Quantity.Amount.ToString()==row.Text("quantity")&&
                    holding.Instrument.UnitQuantity.Amount.ToString()=="1"&&holding.Row.Text("revision")==row.Text("revision")&&
                    holding.Instrument.Currency.Revision==data.ReferenceRevision&&holding.Instrument is FinancialSwapInstrument primitive&&primitive.Floating.PricingBinding.Projections.All(p=>p.Market.Curve.Revision==data.DefinitionRevision);
            }));
            var shared=holdings.Where(h=>h.Instrument.Id==request.Id("sharedInstrumentId")).ToArray();
            Check("two stored trades reuse the same unit instrument and run-local payment provider",shared.Length==2&&ReferenceEquals(shared[0].Instrument,shared[1].Instrument)&&ReferenceEquals(shared[0].Discounting,shared[1].Discounting));
            var sideGroups=holdings.SelectMany(h=>h.Instrument.Sides.Select(m=>(Instrument:h.Instrument.Id,m.Side)))
                .GroupBy(m=>m.Side.Id).Where(g=>g.Select(m=>m.Instrument).Distinct().Count()>1).ToArray();
            Check("different retained instruments load each shared immutable side schedule once per read",sideGroups.Length==2&&sideGroups.All(g=>
                g.First().Side.RetainedSchedule is not null&&g.All(m=>ReferenceEquals(m.Side.RetainedSchedule,g.First().Side.RetainedSchedule))));
            var anotherRead=await store.ReadRiskHoldings(connection,data,pinned,[request.Id("bookId")],excluded:[],ct,frozen);
            Check("retained side content does not leak into another read on the same connection and context",anotherRead.All(h=>
                h.Instrument.Sides.All(m=>!ReferenceEquals(m.Side.RetainedSchedule,holdings.First(p=>p.Instrument.Id==h.Instrument.Id)
                    .Instrument.Sides.First(p=>p.Side.Id==m.Side.Id).Side.RetainedSchedule))));
            Check("the supplied frozen snapshot reaches every independently dated payment unchanged",holdings.All(h=>h.Discounting is CurrencyDefaultDiscounting provider&&
                ReferenceEquals(provider.Snapshot,frozen)&&provider.Inputs.Values.All(input=>ReferenceEquals(input.Snapshot,frozen))));
            foreach(var holding in holdings)
            {
                var expectedRow=expected.Single(e=>e.Id("tradeId")==holding.Row.Id("trade_id"));
                var market=data.Model.Build(frozen,holding.Instrument.Dependencies);
                var value=holding.Instrument.PV(new SideValuationContext(market,holding.Discounting)).PresentValue.Scale(holding.Quantity.Amount).ToMoney();
                Check("stored projection/payment terms reproduce the separate editor PV for "+expectedRow.Text("label"),value.Amount.ToString()==expectedRow.Text("presentValue"));
                var primitive=holding.Instrument as FinancialSwapInstrument??throw new Exception("This stored fixture requires ordinary swaps.");
                var ids=primitive.Floating.GenerateDatedSchedule().Payments.SelectMany(p=>p.Prices).Select(p=>p.Lookup!.Contract.Key.Id);
                Check("exact dated projections match retained editor evidence for "+expectedRow.Text("label"),ids.SequenceEqual(expectedRow.GetProperty("projectionIds").EnumerateArray().Select(id=>id.GetGuid())));
            }
            var discounted=(CurrencyDefaultDiscounting)shared[0].Discounting;
            Check("independent payment dates retain distinct currency-default factors",discounted.Inputs.Values.Select(p=>p.PaymentDate).Distinct().Count()==2&&discounted.Inputs.Values.Select(p=>p.Factor).Distinct().Count()==2);
            var undiscounted=holdings.Single(h=>h.Instrument is FinancialSwapInstrument{Discounting:false});
            Check("the immutable undiscounted instrument remains separate and consumes no rate factors",undiscounted.Instrument.Id!=shared[0].Instrument.Id&&
                ((CurrencyDefaultDiscounting)undiscounted.Discounting).Inputs.Values.All(p=>!p.Enabled&&p.Factor==ExactDecimal.Parse("1")&&p.Observations.IsEmpty));
            try{await store.ReadRiskHoldings(connection,data,frame,[request.Id("unsupportedBookId")],excluded:[],ct,supplemental:[]);throw new Exception("A supplemental model was silently loaded.");}
            catch(MarketDataException error)when(error.Code=="swap_risk_model"){Check("an explicit empty supplemental frame set cannot recapture a different stored model",true);}
            try{await store.ReadRiskHoldings(connection,data,frame,[Guid.NewGuid()],excluded:[],ct);throw new Exception("An unavailable book was accepted.");}
            catch(MarketDataException error)when(error.Code=="blotter_view"){Check("an unavailable exact book is refused",true);}
        });
        await Read(async(connection,data,ct)=>
        {
            // D220: a portfolio risk run leaves out exactly the positions it lists, each a distinct held position of its
            // scope with a position-specific reason. Anything else it is asked to leave out is refused.
            var holdings=await store.ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],excluded:[],ct);
            var row=holdings[0].Row;
            var leftOut=new ExcludedPosition(row.Id("trade_id"),row.Id("binding_id"),row.Id("book_id"),TradingReference.Trade(row),"financial_swap","missing_observation");
            var kept=await store.ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],[leftOut],ct);
            Check("a risk run leaves out exactly the listed held swap and resolves the others",
                kept.Select(h=>h.Row.Id("trade_id")).SequenceEqual(holdings.Skip(1).Select(h=>h.Row.Id("trade_id"))));
            foreach(var invalid in new ImmutableArray<ExcludedPosition>[]{[leftOut with{TradeReference="TR-999999"}],[leftOut with{BindingId=Guid.NewGuid()}],[leftOut with{BookId=Guid.NewGuid()}],[leftOut,leftOut]})
                try{await store.ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],invalid,ct);throw new Exception("A risk run left out a position that is not a distinct held swap of its scope.");}
                catch(MarketDataException error)when(error.Code=="risk_contract"){}
            Check("a risk run refuses to leave out anything but distinct held swaps of its scope",true);
            var policy=new PortfolioValuationPolicy(CurveModel.NumericalPolicy,RiskEngine.ExactNumericalPolicy,FuturesRisk.Implementation,
                SwapStore.Convention,ZeroRateCurve.Policy,DiscountInterpolation.Policy,QuoteBump.Convention,"trading_tick",1);
            var pinned=frame with{ContextId=current.ContextId};
            var missingFixing=leftOut with{Reason="index_fixing_missing"};
            var prepared=await new PortfolioValuation(database).Prepare(connection,data,pinned,data.Snapshot(pinned),current,
                [request.Id("bookId")],policy,[],[missingFixing],ct);
            Check("a risk run retains the exact missing-published-fixing exclusion and values the remaining held scope",
                prepared.Excluded.SequenceEqual([missingFixing])&&prepared.Positions.Where(position=>position.InstrumentType=="financial_swap")
                    .Select(position=>position.TradeId).Order().SequenceEqual(holdings.Skip(1).Select(holding=>holding.Row.Id("trade_id")).Order()));
            try
            {
                await new PortfolioValuation(database).Prepare(connection,data,pinned,data.Snapshot(pinned),current,[request.Id("bookId")],policy,[],
                    [leftOut with{Reason="index_fixing_definition"}],ct);
                throw new Exception("A risk run left out a position for a malformed fixing definition.");
            }
            catch(MarketDataException error)when(error.Code=="risk_contract"){Check("a risk run refuses to leave out a position for a malformed fixing definition",true);}
        });
        var retained=JsonSerializer.Deserialize<ScheduleContext>(request.GetProperty("earlierContext"),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        await Read(async(connection,data,ct)=>
        {
            var holdings=await store.ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],excluded:[],ct);
            var earlier=holdings.Single(h=>h.Row.Id("trade_id")==request.Id("amendedTradeId"));
            Check("certified knowledge retains the earlier visible trade revision and quantity",earlier.Row.Text("revision")=="1"&&earlier.Quantity.Amount.ToString()==request.Text("earlierQuantity"));
        },retained);
        await Read(async(connection,data,ct)=>
        {
            var frozenFrame=frame with
            {
                ContextId=current.ContextId,ObservationIds=frame.ObservationIds.Add(request.Id("frozenObservationId")),
                FrozenObservationIds=[request.Id("frozenObservationId")]
            };
            var policy=new PortfolioValuationPolicy(CurveModel.NumericalPolicy,RiskEngine.ExactNumericalPolicy,FuturesRisk.Implementation,
                SwapStore.Convention,ZeroRateCurve.Policy,DiscountInterpolation.Policy,QuoteBump.Convention,"trading_tick",1);
            var result=await new PortfolioValuation(database).Calculate(connection,data,frozenFrame,current,[request.Id("bookId")],policy,ct);
            var frozen=data.Snapshot(frozenFrame);
            var expectedSwaps=request.GetProperty("holdings").EnumerateArray().Select(h=>ExactDecimal.Parse(h.Text("presentValue"))).Aggregate((a,b)=>a+b);
            Check("one mixed book retains separate swap PV and futures execution-PnL totals matching independent prices",
                result.Totals.Length==2&&result.Totals.Single(t=>t.Measure==PortfolioValuation.SwapMeasure).Value.ToMoney().Amount==expectedSwaps&&
                result.Totals.Single(t=>t.Measure==PortfolioValuation.FuturesMeasure).Value.ToMoney().Amount.ToString()==request.Text("futureExecutionPnl"));
            Check("mixed scenario preparation shares one unit value for the repeated swap",result.Positions.Length==4&&result.Work.PositionCount==4&&
                result.Work.UniqueValuations==3&&result.Work.RepeatedInstrumentReferences==1&&result.ModelContracts.Length==3&&
                result.Positions.Count(p=>p.InstrumentId==request.Id("sharedInstrumentId"))==2);
            Check("mixed results retain exact trade revisions, selected context and frozen payment evidence",
                result.Positions.Single(p=>p.TradeId==request.Id("amendedTradeId")).Revision==2&&
                result.Positions.Any(p=>p.TradeId==request.Id("futureTradeId")&&p.Measure==PortfolioValuation.FuturesMeasure)&&
                result.SnapshotId==frame.Id&&result.Context.ContextId==current.ContextId&&result.Policy==policy&&
                result.DiscountInputs.Length==4&&result.DiscountInputs.All(d=>
                    d.Input.Snapshot.HasSameInputs(frozen.WithKnowledge(current.ContextId!.Value,SchedulePreview.ParseAt(current.KnownAt)))&&
                    ReferenceEquals(d.Input.Snapshot,result.DiscountInputs[0].Input.Snapshot))&&frozen.Knowledge is null);
            Check("one shared factor set covers both labelled valuation measures",result.Factors.Length>0&&result.Risk.Any(r=>r.Measure==PortfolioValuation.SwapMeasure)&&
                result.Risk.Any(r=>r.Measure==PortfolioValuation.FuturesMeasure)&&result.Work.ScenarioCount==1+2*result.Factors.Length);
            Check("small discounted positions retain exact rational scenario cash and zero linear gamma",result.Risk.All(r=>
                r.Up.Add(r.Down)==result.Totals.Single(t=>t.Measure==r.Measure&&t.BookId==r.BookId).Value.Scale(ExactDecimal.Parse("2"))&&
                r.UpPnl.Add(r.DownPnl).Numerator=="0"&&r.Gamma.Value.Numerator=="0"));
            Check("rational scenario cash cannot silently convert into a rounded decimal amount",result.Risk.Any(r=>
            {
                try{r.Up.ToMoney();return false;}catch(MarketDataException error)when(error.Code=="precision_loss"){return true;}
            }));
            var standalone=await store.ReadRiskHoldings(connection,data,frame,[request.Id("bookId")],excluded:[],ct,frozen);
            var dealRuns=standalone.Select(h=>DealRisk.Calculate(data.Model,frozen,h.Instrument.Dependencies,
                market=>h.Instrument.PV(new SideValuationContext(market,h.Discounting)).PresentValue.Scale(h.Quantity.Amount),
                DealRisk.BumpPolicy,DealRisk.NumericalPolicy,ct)).ToArray();
            Check("grouped swap risk equals the sum of independent standalone deal repricings",result.Risk.Where(r=>r.Measure==PortfolioValuation.SwapMeasure).All(r=>
            {
                var deals=dealRuns.SelectMany(run=>run.Factors).Where(f=>f.Factor.Input==result.Factors.Single(axis=>axis.Axis.Id==r.Factor).Axis.Quote!.Input).ToArray();
                return deals.Length==3&&r.Delta.Value==deals.Select(f=>f.Values.Delta.Value).Aggregate((a,b)=>a.Add(b))&&
                    r.Gamma.Value==deals.Select(f=>f.Values.Gamma.Value).Aggregate((a,b)=>a.Add(b))&&
                    r.UpPnl==deals.Select(f=>f.Values.UpPnl).Aggregate((a,b)=>a.Add(b))&&
                    r.DownPnl==deals.Select(f=>f.Values.DownPnl).Aggregate((a,b)=>a.Add(b));
            }));
        },profile:"risk");
        foreach(var actual in request.GetProperty("actualCases").EnumerateArray())
        {
            var actualContext=JsonSerializer.Deserialize<ScheduleContext>(actual.GetProperty("context"),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var actualFrame=JsonSerializer.Deserialize<InputFrame>(actual.GetProperty("frame"),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            await database.WithIdentity("risk","RunValuation",async(connection,ct)=>
            {
                await MarketContextStore.Bind(connection,database.Manifest.CatalogId,actualContext,ct);
                await using(var bind=ScheduleStore.Command(connection,"SELECT security.use_trading_context($1,$2)",database.Manifest.CatalogId,actualFrame.At))await bind.ExecuteNonQueryAsync(ct);
                var data=await database.Read(connection,ct,selectedRevision:actual.Id("revisionId"),observationIds:actualFrame.ObservationIds);
                var snapshot=data.Snapshot(actualFrame);
                var policy=new PortfolioValuationPolicy(CurveModel.NumericalPolicy,RiskEngine.ExactNumericalPolicy,FuturesRisk.Implementation,
                    SwapStore.Convention,ZeroRateCurve.Policy,DiscountInterpolation.Policy,QuoteBump.Convention,"trading_tick",1);
                var result=await new PortfolioValuation(database).Calculate(connection,data,actualFrame with{ContextId=actualContext.ContextId},actualContext,[request.Id("unsupportedBookId")],policy,ct);
                var count=actual.GetProperty("actualCount").GetInt32();
                Check("stored indexed book values exact actuals and only unresolved daily factors at "+actualFrame.At.ToString("O"),
                    result.Positions.Single().TradeId==actual.Id("tradeId")&&result.Totals.Single().Value.ToMoney().Amount.ToString()==actual.Text("expectedValue")&&
                    result.Factors.Length==31-count&&result.Work.ScenarioCount==1+2*(31-count)&&result.ModelContracts.Single().Dependencies.Length==31-count&&
                    result.Risk.All(r=>r.Delta.Value.Numerator=="100"&&r.Delta.Value.Denominator=="31"&&r.Gamma.Value.Numerator=="0"));
                var actualIds=actual.GetProperty("actualIds").EnumerateArray().Select(id=>id.GetGuid()).ToHashSet();
                Check("actual source pins remain frozen and outside commodity shocks",actualIds.Count==count&&snapshot.Selections.Where(s=>actualIds.Contains(s.Observation.Key.Id)).All(s=>s.Input.Use==InputUse.FrozenFact)&&
                    !result.Factors.Any(f=>f.Axis.Quote is {} quote&&actualIds.Contains(quote.Observation.Id)));
                var missing=actualFrame with{ContextId=actualContext.ContextId,ObservationIds=actualFrame.ObservationIds.Remove(actualIds.First())};
                try
                {
                    await new PortfolioValuation(database).Calculate(connection,data,missing,actualContext,[request.Id("unsupportedBookId")],policy,ct);
                    throw new Exception("A missing due index fixing was silently projected in book risk.");
                }
                catch(MarketDataException error)when(error.Code=="index_fixing_missing"){Check("missing exact published book actual cannot fall back to a forward",true);}
                return true;
            },CancellationToken.None);
            await MarketCloseRegisterChecks.Run(database,actualFrame,actual.Id("revisionId"));
        }
        Console.WriteLine(passed+" stored swap risk checks passed.");
    }
}
