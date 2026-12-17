using OpenEtrm.Api;
using OpenEtrm.MarketData.Fx;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Rates;

// Under a scheduled bundle each endpoint value converts on the timing its own discount factors carry. An observed
// table states one rate for a date, so only the declared value basis decides there.
internal static class FxReportingValueBasisChecks
{
    internal static void Run()
    {
        var held=new DiscountTimingFixture();
        var leg=new FxReportingLegSelection(Guid.NewGuid(),"eur_usd","synthetic_fx",1,false);
        var bundle=new FxReportingSelection(held.Usd,FxReportingNumerics.Policy,FxReportingSelection.CurrentPv,[new(held.Eur,[leg])]);
        var table=new FxReportingSelection(held.Usd,FxReportingNumerics.Policy,FxReportingSelection.CurrentPv,[],
            new FxTableSelection(Guid.NewGuid(),1,[new(held.Eur,[new("eur","usd",false)])]));
        void Expect(FxReportingSelection selection,string source,params (string Holding,AccountingPositionKey Position,FxPnlValueBasis Basis)[] expected)
        {
            var bases=FxReportingStore.Point(held.Point,selection).ValueBases;
            foreach(var(holding,position,basis) in expected)
                if(bases[position]!=basis)throw new Exception($"{holding} under {source}: expected {basis}, got {bases[position]}.");
        }
        Expect(bundle,"a scheduled bundle",
            ("A forward discounted by UTC date",held.Dated,FxPnlValueBasis.DatedPresentValue),
            ("Cash discounted from the valuation instant",held.Instant,FxPnlValueBasis.CurrentPresentValue),
            ("A forward whose payments are all due on the valuation date",held.Due,FxPnlValueBasis.CurrentPresentValue),
            ("A forward with one payment on each timing law",held.Mixed,FxPnlValueBasis.UnstatedTiming),
            ("A forward discounted by a supplied scalar",held.Scalar,FxPnlValueBasis.UnstatedTiming),
            ("A forward booked undiscounted",held.Nominal,FxPnlValueBasis.Unsupported));
        Expect(table,"an observed table",
            ("A forward discounted by UTC date",held.Dated,FxPnlValueBasis.CurrentPresentValue),
            ("Cash discounted from the valuation instant",held.Instant,FxPnlValueBasis.CurrentPresentValue),
            ("A forward with one payment on each timing law",held.Mixed,FxPnlValueBasis.CurrentPresentValue),
            ("A forward discounted by a supplied scalar",held.Scalar,FxPnlValueBasis.CurrentPresentValue),
            ("A forward booked undiscounted",held.Nominal,FxPnlValueBasis.Unsupported));
        Console.WriteLine("PASS translated P&L value basis: a scheduled bundle converts each endpoint value on its own discount timing and withholds a mixed or unstated one; a table reads the declared basis alone.");
    }
}
