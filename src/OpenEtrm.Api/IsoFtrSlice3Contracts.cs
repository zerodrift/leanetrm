using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace OpenEtrm.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IsoOptionPeriodInput(
    string DeliveryFrom,
    string DeliveryTo,
    string PaymentAtUtc,
    string? PathCurveCode = null,
    Guid? PathContractId = null,
    string? SinkCurveCode = null,
    Guid? SinkContractId = null,
    string? SourceCurveCode = null,
    Guid? SourceContractId = null,
    string? PathSpreadNormalVol = null,
    string? SinkNormalVol = null,
    string? SourceNormalVol = null,
    string? NodalCorrelation = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BookIsoFtrOptionRequest(
    Guid RequestId,
    Guid? SnapshotId,
    Guid? TradeId,
    Guid BookId,
    Guid? DefinitionRevisionId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    Guid IsoAccountId,
    Guid SourceNodeId,
    Guid SinkNodeId,
    Guid TouClassId,
    string DeliveryFrom,
    string DeliveryTo,
    string ValuationPolicy,
    string OptionSettlementPolicy,
    string? VolatilityInputMode,
    string? ActualRuleVersion,
    string BillingSchedulePolicy,
    string PriceUnitBasis,
    string AcquisitionPrice,
    string MwQuantity,
    string AcquisitionKind,
    string? EntitlementSettlementBasis,
    Guid? AuctionId,
    string? ExternalAwardId,
    string TradeDate,
    Guid LegalEntityId,
    int LegalEntityRevision,
    Guid CounterpartyId,
    int CounterpartyRevision,
    string? UpfrontPaymentAtUtc = null,
    int? PaymentLagDays = null,
    IsoOptionPeriodInput[]? Periods = null,
    string? Memo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IsoBillingDeterminantInput(
    Guid SourceNodeId,
    Guid SinkNodeId,
    string HourStartUtc,
    string HourEndUtc,
    string DeratingAmountPerMw,
    string HedgeValuePerMw,
    int RevisionNumber = 1);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordIsoBillingDeterminantsRequest(
    Guid RequestId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    string DeterminantKind,
    string ProvenanceKind,
    string DocumentSha256,
    IsoBillingDeterminantInput[] Rows);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AllocateIsoArrRequest(
    Guid RequestId,
    Guid? SnapshotId,
    Guid? TradeId,
    Guid BookId,
    Guid? DefinitionRevisionId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    Guid IsoAccountId,
    Guid SourceNodeId,
    Guid SinkNodeId,
    Guid TouClassId,
    string StageCode,
    Guid LinkedAuctionId,
    string DeliveryFrom,
    string DeliveryTo,
    string AllocatedMw,
    string TradeDate,
    Guid LegalEntityId,
    int LegalEntityRevision,
    Guid CounterpartyId,
    int CounterpartyRevision,
    string? ExternalAllocationId = null,
    int? PaymentLagDays = null,
    string? Memo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConvertIsoArrToFtrRequest(
    Guid RequestId,
    Guid? SnapshotId,
    Guid ArrTradeId,
    string ConvertMw,
    string ValuationPolicy,
    string BillingSchedulePolicy,
    string PriceUnitBasis,
    string TradeDate,
    Guid LegalEntityId,
    int LegalEntityRevision,
    Guid CounterpartyId,
    int CounterpartyRevision,
    string? ActualRuleVersion = null,
    string? UpfrontPaymentAtUtc = null,
    int? PaymentLagDays = null,
    IsoFtrPeriodInput[]? Periods = null,
    string? Memo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IsoAuctionBidBlockInput(
    string BidCode,
    Guid SourceNodeId,
    Guid SinkNodeId,
    Guid TouClassId,
    string RightKind,
    string BidMw,
    string BidPricePerMw,
    string PriceUnitBasis,
    string EstimatedCreditRequired);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveIsoAuctionBidPortfolioRequest(
    Guid RequestId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    Guid IsoAccountId,
    Guid BookId,
    Guid AuctionId,
    string PortfolioCode,
    int RevisionNumber,
    string? CreditLimit,
    IsoAuctionBidBlockInput[] Bids,
    string? Memo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EvaluateIsoFtrCreditRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] string Methodology,
    [property: JsonRequired] System.Text.Json.JsonElement Query,
    string? IsoMarketCode = null,
    Guid? IsoAccountId = null,
    string? ParameterSetVersion = null,
    string? MinimumPerMwhFloor = null,
    string? UndiversifiedAdderPerMwh = null,
    string? ForwardAuctionExposureMultiplier = null,
    string? NegativeObligationBufferMultiplier = null,
    string? PostedCreditLimit = null);
