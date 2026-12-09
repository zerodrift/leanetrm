using System.Collections.Immutable;
using Npgsql;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

public sealed partial class PortfolioRiskPreview
{
    public async Task<object> Setup(NpgsqlConnection connection,InputFrame frame,PortfolioRiskCatalogRequest body,CancellationToken ct)
    {
        if(frame.ContextId is null)
            throw new MarketDataException("risk_context","Select the certified Risk context and explicit trade query.");
        var resolved=await RiskTradeScope.ResolveQuery(connection,database.Manifest.CatalogId,body.Query,ct,allowEmptyFiltered:true);
        var wholeBooks=resolved.Resolution.Query.IsWholeBookScope;
        var canReadGas=wholeBooks&&await FuturesOptionPhysicalPermissionAdmission.TryCapture(connection,database,ct);
        var selected=RiskPricingPolicies.Resolve(body.PricingPolicy,canReadGas,wholeBooks);
        var choices=RiskPricingPolicies.Choices(canReadGas,wholeBooks);
        return new RiskPricingSetup(choices,choices.Single(choice=>RiskPricingPolicies.Same(choice.PricingPolicy,selected)).Id,resolved.Resolution.ToCoverage());
    }

    private async Task<PortfolioValuationPolicy> SelectedPricingPolicy(NpgsqlConnection connection,PortfolioRiskCatalogRequest body,CancellationToken ct)
    {
        var parsed=TradeQuery.Parse(body.Query,TradeQueryRegistry.Default.ProductCodes);
        var selected=RiskPricingPolicies.Resolve(body.PricingPolicy,true,parsed.IsWholeBookScope);
        if(selected.GasOwned is not null)await FuturesOptionPhysicalPermissionAdmission.Capture(connection,database,ct);
        return selected;
    }
}
