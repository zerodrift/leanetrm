using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;

// A held value states how its remaining payments were discounted only through the factors its valuation resolved.
internal static class ValuationDiscountTimingChecks
{
    internal static int Run()
    {
        var held=new DiscountTimingFixture();
        var timing=RiskEngine.AccountingDiscountTiming(held.Point);
        void Expect(string holding,AccountingPositionKey position,ValuationDiscountTiming expected)
        {
            if(timing.GetValueOrDefault(position) is var actual&&actual!=expected)
                throw new Exception($"{holding}: expected discount timing {expected}, got {actual}.");
        }
        Expect("An FX forward discounted on each currency's dated curve",held.Dated,ValuationDiscountTiming.UtcDate);
        Expect("Timed cash discounted from the valuation instant",held.Instant,ValuationDiscountTiming.Instant);
        Expect("A forward with one payment on each timing law",held.Mixed,ValuationDiscountTiming.Mixed);
        Expect("A forward discounted by a supplied scalar",held.Scalar,ValuationDiscountTiming.Unstated);
        Expect("A forward whose payments are all due on the valuation date",held.Due,ValuationDiscountTiming.None);
        Expect("A forward booked undiscounted",held.Nominal,ValuationDiscountTiming.Unstated);
        Console.WriteLine("PASS valuation discount timing: dated, exact-instant, mixed, scalar, payment-day and undiscounted holdings each state the timing their own factors carry");

        // A future amount carried at its face value is not a value at the valuation instant, whatever instrument holds it.
        ValuationValueBasis Basis(AccountingPositionKey position)=>held.Point.Positions.Single(p=>p.Position==position).ValueBasis;
        if(Basis(held.Nominal)!=ValuationValueBasis.Unqualified)
            throw new Exception($"An FX forward booked undiscounted must not declare a current present value; got {Basis(held.Nominal)}.");
        if(Basis(held.Dated)!=ValuationValueBasis.CurrentPresentValue)
            throw new Exception("A discounted FX forward declares a current present value.");
        if(held.DiscountedSwapBasis!=ValuationValueBasis.CurrentPresentValue||held.NominalSwapBasis!=ValuationValueBasis.Unqualified)
            throw new Exception("An FX swap declares a current present value only when its remaining exchanges are discounted.");
        Console.WriteLine("PASS FX value basis: an FX forward or swap booked undiscounted declares no current present value");
        return 2;
    }
}
