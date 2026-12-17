using System.Collections.Immutable;
using OpenEtrm.MarketData.Trading;

namespace OpenEtrm.MarketData.Risk;

public static partial class RiskEngine
{
    public const string CentralRho="central_parallel_rate_difference_v1";
    public static readonly ExactDecimal RateBasisPoint=ExactDecimal.Parse("0.0001");

    // New rate consumers explicitly admit complete payment inputs. Older price/volatility
    // contracts retain their original declarations and retained identities.
    public static PreparedConnectedPortfolioRisk WithParallelRateInputs(PreparedConnectedPortfolioRisk prepared,CancellationToken ct=default)
    {
        if(prepared.ParallelRateInputs)return prepared;
        if(prepared.Scenario.Parent is not null)throw new MarketDataException("risk_rate_inputs","Admit rate inputs before constructing scenario layers.");
        var groups=prepared.Portfolios.Select((portfolio,g)=>portfolio.Scopes.Select((_,n)=>
        {
            ct.ThrowIfCancellationRequested();
            var contract=prepared.Contracts[g][n];var inputs=PaymentInputs(prepared,g,n);
            return inputs==contract.DiscountInputs?contract:contract with{DiscountInputs=inputs};
        }).ToImmutableArray()).ToImmutableArray();
        prepared.Market.RequireInputs(groups.SelectMany(g=>g));
        return new(prepared.Valuation,prepared.Market,prepared.Portfolios,groups,prepared.Factors,prepared.Bindings,
            intervalBasis:prepared.IntervalBasis){ParallelRateInputs=true};
    }

    // The complete payment discount inputs of one valued scope: those its contract declares, or those an older price
    // contract resolves without declaring.
    private static ImmutableArray<DiscountInput> PaymentInputs(PreparedConnectedPortfolioRisk prepared,int g,int n)
    {
        var portfolio=prepared.Portfolios[g];var scope=portfolio.Scopes[n];var contract=prepared.Contracts[g][n];
        if(!contract.DiscountInputs.IsEmpty)return contract.DiscountInputs;
        if(scope.Instrument is FuturesContract or FuturesOptionInstrument or CashPaymentInstrument)return contract.DiscountInputs;
        if(scope.BindingState is {} binding&&portfolio.Setup.BindingStates[binding] is ProjectedSwapValuation)return contract.DiscountInputs;
        if(scope.Instrument is SidedInstrument booked&&scope.BindingState is {} key&&portfolio.Setup.BindingStates[key] is SwapBindingValuation swap)
            return [..swap.Settlement.DiscountKeys(booked,prepared.Market.Snapshot).Select(p=>new DiscountInput(p,swap.Discounting))];
        if(scope.Instrument is not SidedInstrument sided||scope.BindingState is not null||
            sided.GenerateSchedule().Entries.Any(e=>e.Schedule is not SidePaymentSchedule))
            throw new MarketDataException("risk_rate_inputs","This valuation has no complete supported payment declaration for parallel rate risk.");
        var context=new UnitValuationContext(prepared.Market.Snapshot,portfolio.Setup,calculationAt:prepared.Scenario.CalculationAt);
        var provider=context.PaymentDiscounting(scope.Instrument.Id);
        var payments=sided.GenerateSchedule().Rows.Select(r=>r.Row.Key)
            .Where(p=>!p.ReachedValuationBoundary(prepared.Scenario.CalculationAt)&&!p.OnPaymentDay(prepared.Scenario.CalculationAt)).Distinct();
        return [..payments.Select(p=>new DiscountInput(p,provider))];
    }

    // The timing on which one scope's current present value discounted its remaining payments. A payment due on the
    // valuation date carries a factor of one and no timing. A supplied scalar, an undiscounted amount and a dated factor
    // rolled to another clock each leave the timing unstated.
    internal static ValuationDiscountTiming DiscountTiming(PreparedConnectedPortfolioRisk prepared,int g,int n)
    {
        if(prepared.Contracts[g][n].ValueBasis!=ValuationValueBasis.CurrentPresentValue)return ValuationDiscountTiming.Unstated;
        ImmutableArray<DiscountInput> inputs;
        try{inputs=PaymentInputs(prepared,g,n);}
        catch(MarketDataException e)when(e.Code=="risk_rate_inputs"){return ValuationDiscountTiming.Unstated;}
        var(dated,instant)=(false,false);
        foreach(var factor in inputs.Select(prepared.Market.Discount))
        {
            if(factor.Source==DiscountFactorSource.PaymentDay)continue;
            if(factor.Source!=DiscountFactorSource.CurrencyDefault||factor.RateDefinition is not {} rate||rate.Timing is null&&factor.ClockRoll is not null)
                return ValuationDiscountTiming.Unstated;
            if(rate.Timing is null)dated=true;else instant=true;
        }
        return dated&&instant?ValuationDiscountTiming.Mixed:dated?ValuationDiscountTiming.UtcDate:instant?ValuationDiscountTiming.Instant:ValuationDiscountTiming.None;
    }

    public static ImmutableArray<SidePaymentFactor> RateInputs(PreparedConnectedPortfolioRisk prepared)
    {
        if(!prepared.ParallelRateInputs)throw new MarketDataException("risk_rate_inputs","Select the versioned parallel rate input contract.");
        return [..prepared.UnitContracts.SelectMany(c=>c.DiscountInputs).Select(prepared.Market.Discount)
            .Where(f=>f.RateDefinition is not null).Distinct()];
    }

    internal static ImmutableDictionary<(AccountingOwnerKey Owner,Guid BindingId),ImmutableHashSet<CurveKey>> HoldingRateInputs(PreparedConnectedPortfolioRisk prepared)
    {
        var result=ImmutableDictionary.CreateBuilder<(AccountingOwnerKey,Guid),ImmutableHashSet<CurveKey>>();
        for(var g=0;g<prepared.Portfolios.Length;g++)
        {
            var portfolio=prepared.Portfolios[g];
            var curves=prepared.Contracts[g].Select(c=>c.DiscountInputs.Select(prepared.Market.Discount)
                .Where(f=>f.RateDefinition is not null).Select(f=>f.RateDefinition!.Curve).ToImmutableHashSet()).ToArray();
            foreach(var p in portfolio.Positions)result.Add((p.Owner,p.BindingId),curves[portfolio.ScopeIndex(p)]);
        }
        return result.ToImmutable();
    }
}
