using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Calculation;
using OpenEtrm.MarketData.Risk;

namespace OpenEtrm.Api;

/// <summary>
/// Persisted JSON receipt for every completed <c>deterministic_binary64_v1</c> portfolio risk run (Proposal P48A).
/// Matches the strict keyset enforced by <c>risk.jobs.binary64_receipt</c> and <c>risk.finish_inline_report</c>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Binary64ReceiptPayload(
    string PolicyId,
    string ReductionPolicy,
    string TranscendentalPolicy,
    double CancellationWarningDigitsThreshold,
    int MaxDegreeOfParallelism,
    int CancellationWarningCount)
{
    public static Binary64ReceiptPayload From(DeterministicBinary64Receipt receipt, int cancellationWarningCount)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var payload = new Binary64ReceiptPayload(
            receipt.NumericalPolicy,
            receipt.ReductionPolicy,
            receipt.TranscendentalPolicy,
            receipt.CancellationWarningThresholdDigits,
            receipt.MaxDegreeOfParallelism,
            cancellationWarningCount);
        Validate(payload);
        return payload;
    }

    public static void Validate(Binary64ReceiptPayload? receipt)
    {
        if (receipt is null
            || receipt.PolicyId != DeterministicBinary64.PolicyId
            || receipt.ReductionPolicy != DeterministicBinary64.ReductionPolicyId
            || receipt.TranscendentalPolicy != DeterministicBinary64.TranscendentalPolicyId
            || !double.IsFinite(receipt.CancellationWarningDigitsThreshold)
            || receipt.CancellationWarningDigitsThreshold <= 0.0
            || receipt.CancellationWarningDigitsThreshold > 16.0
            || receipt.MaxDegreeOfParallelism < 1
            || receipt.CancellationWarningCount < 0)
        {
            throw new MarketDataException("binary64_receipt",
                "A deterministic binary64 run requires a complete valid numerical calculation receipt.");
        }
    }
}

public sealed partial class PortfolioRiskPreview
{
    internal static bool IsBinary64(string? numericalPolicy) =>
        string.Equals(numericalPolicy, DeterministicBinary64.PolicyId, StringComparison.Ordinal);

    internal static void RequireSupportedNumericalPolicy(string? numericalPolicy)
    {
        if (numericalPolicy is not (RiskEngine.ExactNumericalPolicy or DeterministicBinary64.PolicyId))
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Select an explicit supported numerical policy ('{RiskEngine.ExactNumericalPolicy}' or '{DeterministicBinary64.PolicyId}').");
        }
    }

    internal static void RequireBinary64RequestMode(
        PortfolioRiskRequest body,
        ImmutableArray<VolSurfaceBumpRequest> rawVolBumps,
        ImmutableArray<VolSurfaceShiftRequest> rawVolStress)
    {
        if (body.Detail != "books")
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' requires explicit detail 'books'; holdings detail requires '{RiskEngine.ExactNumericalPolicy}'.");
        }
        if (body.Joint is not null
            || body.Parametric is not null
            || body.Historical is not null
            || body.MonteCarlo is not null
            || body.Economic is not null)
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' supports static curve-bump sensitivity repricing only; joint, statistical, and economic risk modes require '{RiskEngine.ExactNumericalPolicy}'.");
        }
        if (!rawVolBumps.IsEmpty || !rawVolStress.IsEmpty || body.VolatilityDynamics is not null)
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' does not support volatility surface bumps, volatility shifts, or volatility dynamics; use '{RiskEngine.ExactNumericalPolicy}'.");
        }
        if (body.ReportingFx is not null || body.FxBumps is { IsDefaultOrEmpty: false })
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' does not support reporting-currency FX translation or FX bumps; use '{RiskEngine.ExactNumericalPolicy}'.");
        }
    }

    internal static void ValidateBinary64Portfolio(PortfolioValuation.Prepared portfolio, CancellationToken ct)
    {
        // Refuse surface-bound volatility dynamics portfolios before RequireVolatilityDynamics runs
        // so callers never hit a Catch-22 between vol_dynamics and unsupported_numerical_policy.
        if (VolatilityDynamicsApply(portfolio))
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' does not support surface-bound option volatility dynamics; use '{RiskEngine.ExactNumericalPolicy}'.");
        }
        // Compile-only validation through RiskEngine.ValidateBinary64 refuses unsupported instruments
        // (e.g., futures, American lattice options, gas, PPAs, or settled swap bindings) deterministically
        // at admission time without evaluating scenarios or mutating GraphSession state.
        foreach (var market in portfolio.Markets)
        {
            ct.ThrowIfCancellationRequested();
            RiskEngine.ValidateBinary64(market.Connected, ct);
        }
    }

    private sealed record Binary64MarketExecution(
        PortfolioValuation.MarketPartition Market,
        Binary64GroupedRiskRun Run,
        ImmutableArray<PortfolioCurveBump> SelectedBumps,
        ImmutableDictionary<string, PortfolioRiskAxis> Axes,
        PortfolioConnectedScenario Connected);

    private static object CalculateBinary64(Prepared prepared, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (prepared.Detail != RiskDetail.Books)
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' requires detail 'books'.");
        }
        if (!prepared.VolatilityBumps.IsEmpty || !prepared.VolatilityStress.IsEmpty || prepared.ReportingFx is not null)
        {
            throw new MarketDataException("unsupported_numerical_policy",
                $"Policy '{DeterministicBinary64.PolicyId}' supports static curve-bump sensitivities only.");
        }

        var maxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount);
        var executions = ImmutableArray.CreateBuilder<Binary64MarketExecution>(prepared.Portfolio.Markets.Length);

        foreach (var market in prepared.Portfolio.Markets)
        {
            ct.ThrowIfCancellationRequested();
            var connected = market.Connected;
            foreach (var shift in prepared.Stress)
            {
                if (CurveRiskAxes.InMarket(shift.Axis, market, ct) is { } axis)
                    connected = RiskEngine.WithShifts(connected, [new(axis.Coordinate, axis.Target, axis.Unit, shift.Size, CurveShift.ParentAdditive)], ct);
            }

            var selected = prepared.Bumps
                .Select(b => CurveRiskAxes.InMarket(b.Axis, market, ct) is { } axis ? b with { Axis = axis } : null)
                .OfType<PortfolioCurveBump>()
                .ToImmutableArray();
            var scenario = connected.Scenario;
            var axes = selected.ToImmutableDictionary(
                b => b.Axis.Id,
                b => b.Axis.Quote is { } quote
                    ? b.Axis with
                    {
                        Quote = quote with
                        {
                            BaseValue = scenario.Price(
                                b.Axis.Points.First(p => scenario.Plan.Points[p].Expression is ConnectedSource source && source.Input == quote.Input),
                                ct).ToUnitPriceExact().Value
                        }
                    }
                    : b.Axis);

            var connectedBumps = selected
                .Select(b => new ConnectedRiskBump(b.Axis.Coordinate, b.Axis.Target, b.Axis.Unit, b.Size, ConnectedRiskBump.Convention))
                .ToImmutableArray();
            var run = RiskEngine.CalculateBinary64(connected, connectedBumps, DeterministicBinary64.PolicyId, ct, maxDegreeOfParallelism);
            var connectedScenario = new PortfolioConnectedScenario(
                market.Snapshot.Definitions,
                scenario.Plan.ManifestId,
                scenario.Id,
                scenario.ParentId,
                scenario.Depth,
                run.GraphWork,
                market.Preparation);
            executions.Add(new(market, run, selected, axes, connectedScenario));
        }

        var executed = executions.ToImmutable();
        var groups = executed
            .SelectMany(exec => exec.Run.Groups.Select((group, idx) =>
                (Exec: exec, Measure: exec.Market.Measures[idx], Group: group)))
            .ToImmutableArray();

        // Canonical base book PVs grouped by (Measure, BookId, Currency).
        var baseBuckets = new Dictionary<(string Measure, Guid BookId, ReferenceKey Currency), List<double>>();
        foreach (var (_, measure, group) in groups)
        {
            foreach (var v in group.BaseValues)
            {
                var key = (measure, v.BookId, v.Currency);
                if (!baseBuckets.TryGetValue(key, out var list))
                    baseBuckets[key] = list = [];
                list.Add(v.Value);
            }
        }
        var baseTotals = baseBuckets
            .OrderBy(kv => kv.Key.Measure, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.BookId)
            .ThenBy(kv => kv.Key.Currency.Code, StringComparer.Ordinal)
            .Select(kv => (kv.Key.Measure, kv.Key.BookId, kv.Key.Currency,
                Value: kv.Value.Count == 1 ? kv.Value[0] : DeterministicBinary64.CanonicalSum(kv.Value.ToArray())))
            .ToImmutableArray();

        var markets = prepared.Portfolio.Markets.Select(m => m.Data).ToImmutableArray();
        var bookNames = prepared.Books.ToDictionary(b => b.Id("id"), b => b.Text("name"));
        var axesById = executed
            .SelectMany(e => e.Axes)
            .GroupBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        var contractsByKey = prepared.Bumps.IsEmpty
            ? new Dictionary<ContractKey, MarketContract>()
            : markets.SelectMany(m => m.Contracts).ToDictionary(c => c.Key);
        var currencyCache = new Dictionary<ReferenceKey, string>();
        var unitCache = new Dictionary<PriceUnit, string>();
        string Book(Guid id) => bookNames[id];
        string CachedCurrency(ReferenceKey key) => currencyCache.TryGetValue(key, out var code) ? code : currencyCache[key] = Currency(markets, key);
        string CachedUnit(PriceUnit unit) => unitCache.TryGetValue(unit, out var label) ? label : unitCache[unit] = Unit(markets, unit);

        var totalCancellationWarnings = 0;
        var factorRows = ImmutableArray.CreateBuilder<object>(prepared.Bumps.Length);

        foreach (var bump in prepared.Bumps)
        {
            ct.ThrowIfCancellationRequested();
            var bumpSizeDouble = DeterministicBinary64.FromExact(bump.Size);
            var perKeyContributions = new Dictionary<(string Measure, Guid BookId, ReferenceKey Currency), List<(FiniteDifferenceDiagnostic Diag, bool Changed)>>();

            foreach (var (exec, measure, group) in groups)
            {
                var factorIndex = -1;
                for (var i = 0; i < exec.SelectedBumps.Length; i++)
                {
                    if (exec.SelectedBumps[i].Axis.Id == bump.Axis.Id)
                    {
                        factorIndex = i;
                        break;
                    }
                }

                if (factorIndex < 0)
                {
                    foreach (var v in group.BaseValues)
                    {
                        var key = (measure, v.BookId, v.Currency);
                        if (!perKeyContributions.TryGetValue(key, out var list))
                            perKeyContributions[key] = list = [];
                        var unchanged = DeterministicBinary64.FiniteDifferenceCheck(v.Value, v.Value, v.Value, bumpSizeDouble, inputsChanged: false);
                        list.Add((unchanged, false));
                    }
                }
                else
                {
                    var factor = group.Factors[factorIndex];
                    foreach (var t in factor.Totals)
                    {
                        var key = (measure, t.BookId, t.Currency);
                        if (!perKeyContributions.TryGetValue(key, out var list))
                            perKeyContributions[key] = list = [];
                        var changed = t.Diagnostic.Up != t.Diagnostic.Base || t.Diagnostic.Down != t.Diagnostic.Base || t.Diagnostic.CancellationWarning;
                        list.Add((t.Diagnostic, changed));
                    }
                }
            }

            var factorHasWarning = false;
            var factorTotals = ImmutableArray.CreateBuilder<object>(baseTotals.Length);
            foreach (var (measure, bookId, currency, _) in baseTotals)
            {
                var contribs = perKeyContributions[(measure, bookId, currency)];
                FiniteDifferenceDiagnostic diag;
                if (contribs.Count == 1)
                {
                    diag = contribs[0].Diag;
                }
                else
                {
                    var bases = new double[contribs.Count];
                    var ups = new double[contribs.Count];
                    var downs = new double[contribs.Count];
                    var anyChanged = false;
                    for (var i = 0; i < contribs.Count; i++)
                    {
                        bases[i] = contribs[i].Diag.Base;
                        ups[i] = contribs[i].Diag.Up;
                        downs[i] = contribs[i].Diag.Down;
                        if (contribs[i].Changed) anyChanged = true;
                    }
                    diag = DeterministicBinary64.FiniteDifferenceCheck(
                        DeterministicBinary64.CanonicalSum(bases),
                        DeterministicBinary64.CanonicalSum(ups),
                        DeterministicBinary64.CanonicalSum(downs),
                        bumpSizeDouble,
                        inputsChanged: anyChanged);
                }

                if (diag.CancellationWarning)
                {
                    factorHasWarning = true;
                    totalCancellationWarnings++;
                }

                var ccy = CachedCurrency(currency);
                factorTotals.Add(new
                {
                    unassessedDays = 0,
                    incomplete = false,
                    measure,
                    measureLabel = MeasureLabel(measure),
                    bookId,
                    book = Book(bookId),
                    currency = ccy,
                    currencyReference = currency,
                    values = new
                    {
                        @base = diag.Base,
                        up = diag.Up,
                        down = diag.Down,
                        upPnl = diag.UpPnl,
                        downPnl = diag.DownPnl,
                        bumpSize = diag.BumpSize,
                        delta = diag.Delta,
                        gamma = diag.Gamma,
                        currency = ccy,
                        currencyReference = currency,
                        deltaUnit = $"{ccy} / ({CachedUnit(bump.Axis.Unit)})",
                        gammaUnit = $"{ccy} / ({CachedUnit(bump.Axis.Unit)})²",
                        diagnostics = new
                        {
                            deltaDigitsLost = diag.DeltaDigitsLost,
                            gammaDigitsLost = diag.GammaDigitsLost,
                            relativeStepDigitsLost = diag.RelativeStepDigitsLost,
                            cancellationWarning = diag.CancellationWarning,
                            warningReason = diag.WarningReason
                        }
                    }
                });
            }

            var axisInfo = axesById.TryGetValue(bump.Axis.Id, out var resolvedAxis) ? resolvedAxis : bump.Axis;
            factorRows.Add(new
            {
                factor = Factor(axisInfo, contractsByKey, CachedUnit),
                bump = bump.Size.ToString(),
                bumpConvention = ConnectedRiskBump.Convention,
                hasCancellationWarning = factorHasWarning,
                totals = factorTotals.ToImmutable(),
                positions = Array.Empty<object>()
            });
        }

        var coreReceipt = executed.Length > 0
            ? executed[0].Run.Receipt
            : new DeterministicBinary64Receipt(
                DeterministicBinary64.PolicyId,
                DeterministicBinary64.ReductionPolicyId,
                DeterministicBinary64.TranscendentalPolicyId,
                DeterministicBinary64.CancellationWarningDigitsThreshold,
                maxDegreeOfParallelism);
        var receiptPayload = Binary64ReceiptPayload.From(coreReceipt, totalCancellationWarnings);
        var combinedWork = PortfolioValuation.CombineWork(
            prepared.Portfolio,
            executed.Select(e => PortfolioValuation.Work(e.Run.Work, e.Run.GraphWork)),
            1 + 2 * prepared.Bumps.Length);
        var modelContracts = PortfolioValuation.ModelContracts(groups.SelectMany(g => g.Group.Contracts));

        return new
        {
            unassessedDays = 0,
            incomplete = false,
            detail = RiskDetail.Books.ToString(),
            tradeIds = ResolvedTradeIds(prepared.QueryResolution),
            queryCoverage = prepared.PreCutoverReplay ? null : prepared.QueryResolution?.ToCoverage(),
            convention = Convention,
            numericalPolicy = DeterministicBinary64.PolicyId,
            binary64Receipt = receiptPayload,
            engineVersion = RiskJobs.EngineVersion,
            work = combinedWork,
            snapshotId = prepared.Portfolio.SnapshotId,
            connectedScenarios = executed.Select(e => e.Connected).ToImmutableArray(),
            scenario = Scenario(prepared),
            heldInstruments = prepared.Portfolio.Positions.Select(p => (p.DefinitionRevisionId, p.InstrumentId)).Distinct().Count(),
            excludedPositions = prepared.Portfolio.Excluded,
            scenarioPolicy = prepared.Portfolio.Options is null ? null : prepared.Portfolio.Policy.FuturesOptions!.ScenarioPolicy,
            volatilityDynamics = (string?)null,
            deltaMeasure = (string?)null,
            gammaMeasure = (string?)null,
            optionCalibrations = prepared.Portfolio.OptionCalibrations,
            optionWork = prepared.Portfolio.OptionWork,
            fallbackPositions = prepared.Portfolio.OptionModes.Values.Count(OpenEtrm.MarketData.Options.ImpliedVolatility.IsFallback),
            projectionPolicies = ProjectionPolicyReceipts.For(modelContracts),
            ppaMeasures = Array.Empty<object>(),
            inputs = new
            {
                pricingPolicy = prepared.Portfolio.Policy,
                ppaReceipts = Array.Empty<object>(),
                markets = prepared.Portfolio.Markets.Select(m => new
                {
                    definitions = m.Snapshot.Definitions,
                    snapshotId = m.Snapshot.Id,
                    m.Snapshot.ValuationAt,
                    m.Snapshot.MarketCutoff,
                    curveNumericalPolicy = CurveModel.NumericalPolicy,
                    selectionPolicy = m.Snapshot.SelectionPolicy.ToString(),
                    observations = m.Snapshot.Selections.Select(s => new
                    {
                        s.Input,
                        s.Observation.Key,
                        s.Observation.Series,
                        s.Observation.Source,
                        role = s.Observation.Role.ToString(),
                        state = s.Observation.State.ToString(),
                        s.Observation.ObservedAt,
                        value = s.Observation.Value.ToString()
                    })
                }),
                positions = prepared.Portfolio.Positions,
                discountInputs = DiscountEvidenceProjection.Create(prepared.Portfolio.DiscountInputs, "risk_discount_evidence"),
                instantDiscountInputs = DiscountEvidenceProjection.CreateInstant(prepared.Portfolio.InstantDiscountInputs, "risk_discount_evidence"),
                connectedMarkets = prepared.Portfolio.ConnectedMarkets
            },
            modelContracts = modelContracts.Select(c => new
            {
                c.Id,
                c.ModelVersion,
                c.Dependencies,
                c.Quantity,
                c.Currency,
                c.ScheduleIdentity,
                c.SettlementProjections
            }),
            reportingCurrencyRisk = (object?)null,
            books = baseTotals.Select(t =>
            {
                var ccy = CachedCurrency(t.Currency);
                return new
                {
                    measure = t.Measure,
                    measureLabel = MeasureLabel(t.Measure),
                    bookId = t.BookId,
                    book = Book(t.BookId),
                    currency = ccy,
                    currencyReference = t.Currency,
                    @base = t.Value
                };
            }).ToArray(),
            factors = factorRows.ToImmutable(),
            volatilityFactors = Array.Empty<object>()
        };
    }
}
