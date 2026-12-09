using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenEtrm.Api;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Risk;

internal static class P48AbApiChecks
{
    public static void Run()
    {
        var count = 0;
        void Check(string name, Action test)
        {
            test();
            count++;
            Console.WriteLine("PASS p48ab api checks: " + name);
        }

        Check("SealedCurveModelCache enforces positive capacity and LRU eviction order", CheckCacheLruEviction);
        Check("SealedCurveModelCache never caches or serves draft, invalid, or non-sealed revisions", CheckCacheRefusesDrafts);
        Check("SealedCurveModelCache isolates catalogs, revisions, generations, and mandatory reference revisions", CheckCacheIsolation);
        Check("SealedCurveModelCache is thread-safe under concurrent GetOrAdd and LRU evictions", CheckCacheConcurrency);
        Check("PreviewData reuses sealed CurveModel across identical complete revision keys", CheckPreviewDataWiring);
        Check("Binary64ReceiptPayload validates exact required keys, (0, 16] threshold, and refuses invalid receipts", CheckBinary64ReceiptValidation);
        Check("UnderStatedPricingPolicy and RiskPricingPolicies.StatedId exclude deterministic_binary64_v1 reports", CheckBinary64StatedPolicyExclusion);
        Check("PortfolioRiskPreview.PrepareParts refuses deterministic_binary64_v1 multipart batches", CheckBinary64BatchRefusal);
        Check("CurveGridSlabRoutes bounded slice, digest, pre-alloc base64, POST-only body limits, and plain-language errors", CheckCurveGridSlabRouteValidation);

        Console.WriteLine($"{count} p48ab api checks passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static MarketDataException Reject(string expectedCode, Action action)
    {
        try
        {
            action();
        }
        catch (MarketDataException ex) when (ex.Code == expectedCode)
        {
            return ex;
        }
        throw new Exception($"Expected MarketDataException('{expectedCode}').");
    }

    private static (PreviewData Data, PreviewManifest Manifest, Dictionary<string, ImmutableArray<JsonElement>> Definitions,
        Dictionary<string, ImmutableArray<JsonElement>> References, ImmutableArray<JsonElement> Observations)
        BuildSealedFixture(long generation, string state = "sealed")
    {
        var f = PreviewDataChecks.Fixture(3);
        var rev = f.Definitions["revisions"].Single();
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rev.GetRawText())!;
        fields["generation"] = JsonSerializer.SerializeToElement(generation.ToString(CultureInfo.InvariantCulture));
        fields["state"] = JsonSerializer.SerializeToElement(state);
        f.Definitions["revisions"] = [JsonSerializer.SerializeToElement(fields)];
        PreviewData? data = state == "sealed"
            ? new PreviewData(f.Manifest, f.Definitions, f.References, f.Observations)
            : null;
        return (data!, f.Manifest, f.Definitions, f.References, f.Observations);
    }

    private static SealedCurveModelKey KeyFor(PreviewManifest m, long generation) =>
        new(m.CatalogId, m.RevisionId, generation, m.ReferenceCatalogId, m.ReferenceRevisionId);

    private static void CheckCacheLruEviction()
    {
        bool threw = false;
        try { _ = new SealedCurveModelCache(0); } catch (ArgumentOutOfRangeException) { threw = true; }
        Require(threw, "Capacity 0 must throw ArgumentOutOfRangeException.");

        var cache = new SealedCurveModelCache(capacity: 2);
        Require(cache.Capacity == 2 && cache.Count == 0 && cache.Hits == 0 && cache.Misses == 0,
            "Fresh cache must report empty diagnostics.");

        var f1 = BuildSealedFixture(1);
        var f2 = BuildSealedFixture(2);
        var f3 = BuildSealedFixture(3);

        var k1 = KeyFor(f1.Manifest, 1);
        var k2 = KeyFor(f2.Manifest, 2);
        var k3 = KeyFor(f3.Manifest, 3);

        var factoryCalls = 0;
        var m1 = cache.GetOrAdd(k1, "sealed", () => { factoryCalls++; return f1.Data.Model; });
        var m2 = cache.GetOrAdd(k2, "sealed", () => { factoryCalls++; return f2.Data.Model; });
        Require(factoryCalls == 2 && cache.Count == 2 && cache.Misses == 2 && cache.Hits == 0,
            "Two distinct sealed keys must populate cache with 2 misses.");

        // Touch k1 so k2 becomes least-recently used.
        var m1Again = cache.GetOrAdd(k1, "sealed", () => { factoryCalls++; return f1.Data.Model; });
        Require(ReferenceEquals(m1, m1Again) && factoryCalls == 2 && cache.Hits == 1 && cache.Misses == 2,
            "Touching k1 must hit cache without calling factory.");

        // Insert k3: k2 must be evicted (not k1!).
        var m3 = cache.GetOrAdd(k3, "sealed", () => { factoryCalls++; return f3.Data.Model; });
        Require(ReferenceEquals(m3, f3.Data.Model) && cache.Count == 2 && cache.Misses == 3,
            "Inserting k3 must keep cache bounded at capacity 2.");

        Require(cache.TryGet(k1, "sealed", out var hit1) && ReferenceEquals(hit1, m1),
            "Recently accessed k1 must remain in cache after k3 insertion.");
        Require(!cache.TryGet(k2, "sealed", out _),
            "Least-recently-used k2 must have been evicted.");
        Require(cache.TryGet(k3, "sealed", out var hit3) && ReferenceEquals(hit3, m3),
            "Most-recently-inserted k3 must remain in cache.");
    }

    private static void CheckCacheRefusesDrafts()
    {
        var cache = new SealedCurveModelCache(capacity: 8);
        var f = BuildSealedFixture(5);
        var key = KeyFor(f.Manifest, 5);

        // Draft must never be inserted via TryAdd or GetOrAdd.
        Require(!cache.TryAdd(key, "draft", f.Data.Model),
            "TryAdd must return false for draft state.");
        Require(!cache.TryAdd(key, "", f.Data.Model),
            "TryAdd must return false for empty state.");
        Require(!cache.TryAdd(key, "SEALED", f.Data.Model),
            "TryAdd must enforce exact lowercase 'sealed' state.");
        Require(cache.Count == 0, "Cache count must remain 0 after non-sealed attempts.");

        var draftCalls = 0;
        _ = cache.GetOrAdd(key, "draft", () => { draftCalls++; return f.Data.Model; });
        _ = cache.GetOrAdd(key, "draft", () => { draftCalls++; return f.Data.Model; });
        Require(draftCalls == 2 && cache.Count == 0 && cache.Hits == 0,
            "Draft revisions must invoke factory every time and never be cached.");

        // Even if a sealed entry exists for the same tuple, a caller passing 'draft' must NEVER be served from cache!
        Require(cache.TryAdd(key, "sealed", f.Data.Model) && cache.Count == 1,
            "Sealed revision must be admitted.");
        Require(!cache.TryGet(key, "draft", out _),
            "TryGet with draft state must never return a cached entry.");
        var hitsBefore = cache.Hits;
        _ = cache.GetOrAdd(key, "draft", () => { draftCalls++; return f.Data.Model; });
        Require(draftCalls == 3 && cache.Hits == hitsBefore,
            "GetOrAdd with draft state must bypass cache completely.");

        // Invalid keys (empty GUID on any coordinate or negative generation) must never be cached.
        Require(!cache.TryAdd(key with { CatalogId = Guid.Empty }, "sealed", f.Data.Model),
            "Empty catalogId must not be cached.");
        Require(!cache.TryAdd(key with { DefinitionRevisionId = Guid.Empty }, "sealed", f.Data.Model),
            "Empty definitionRevisionId must not be cached.");
        Require(!cache.TryAdd(key with { Generation = -1 }, "sealed", f.Data.Model),
            "Negative generation must not be cached.");
        Require(!cache.TryAdd(key with { ReferenceCatalogId = Guid.Empty }, "sealed", f.Data.Model),
            "Empty referenceCatalogId must not be cached.");
        Require(!cache.TryAdd(key with { ReferenceRevisionId = Guid.Empty }, "sealed", f.Data.Model),
            "Empty referenceRevisionId must not be cached.");
    }

    private static void CheckCacheIsolation()
    {
        var cache = new SealedCurveModelCache(capacity: 16);
        var f1 = BuildSealedFixture(10);
        var f2 = BuildSealedFixture(11);

        var k1 = KeyFor(f1.Manifest, 10);
        var kDiffGen = k1 with { Generation = 11 };
        var kDiffCatalog = k1 with { CatalogId = Guid.NewGuid() };
        var kDiffRev = k1 with { DefinitionRevisionId = Guid.NewGuid() };
        var kDiffRefCatalog = k1 with { ReferenceCatalogId = Guid.NewGuid() };
        var kDiffRefRev = k1 with { ReferenceRevisionId = Guid.NewGuid() };

        Require(cache.TryAdd(k1, "sealed", f1.Data.Model), "Base sealed key must cache.");
        Require(!cache.TryGet(kDiffGen, "sealed", out _), "Different generation must miss.");
        Require(!cache.TryGet(kDiffCatalog, "sealed", out _), "Different catalog must miss.");
        Require(!cache.TryGet(kDiffRev, "sealed", out _), "Different revision must miss.");
        Require(!cache.TryGet(kDiffRefCatalog, "sealed", out _), "Different reference catalog must miss.");
        Require(!cache.TryGet(kDiffRefRev, "sealed", out _), "Different reference revision must miss.");

        // Distinct reference revision for the same (catalog, defRevision, generation) must coexist without overwriting k1!
        Require(cache.TryAdd(kDiffRefRev, "sealed", f2.Data.Model), "Distinct reference pin must cache independently.");
        Require(cache.TryGet(k1, "sealed", out var m1) && ReferenceEquals(m1, f1.Data.Model),
            "First reference pin must retain exact model instance without overwrite.");
        Require(cache.TryGet(kDiffRefRev, "sealed", out var m2) && ReferenceEquals(m2, f2.Data.Model),
            "Second reference pin must retain its own exact model instance.");
    }

    private static void CheckCacheConcurrency()
    {
        var cache = new SealedCurveModelCache(capacity: 8);
        var fixtures = Enumerable.Range(0, 16).Select(i => BuildSealedFixture(i + 1)).ToArray();
        var keys = fixtures.Select((f, i) => KeyFor(f.Manifest, i + 1)).ToArray();

        // Contend on a hot key plus rolling evictions across 8 threads.
        var hotKey = keys[0];
        var observedHot = new CurveModel[16];
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            observedHot[i] = cache.GetOrAdd(hotKey, "sealed", () => BuildSealedFixture(1).Data.Model);
        });
        for (var i = 1; i < observedHot.Length; i++)
            Require(ReferenceEquals(observedHot[0], observedHot[i]),
                "Concurrent GetOrAdd on the same sealed key must return one canonical CurveModel instance.");

        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var idx = i % fixtures.Length;
            var model = cache.GetOrAdd(keys[idx], "sealed", () => fixtures[idx].Data.Model);
            Require(model is not null, "Concurrent GetOrAdd returned null.");
            Require(cache.Count <= cache.Capacity, "Cache count exceeded bounded capacity under concurrency.");
        });
        Require(cache.Count <= cache.Capacity && cache.Hits > 0, "Cache remained bounded with hits under concurrency.");
    }

    private static void CheckPreviewDataWiring()
    {
        var cache = new SealedCurveModelCache(capacity: 8);
        var f = BuildSealedFixture(7);
        var d1 = new PreviewData(f.Manifest, f.Definitions, f.References, f.Observations, sealedCurveModels: cache);
        var d2 = new PreviewData(f.Manifest, f.Definitions, f.References, f.Observations, sealedCurveModels: cache);

        Require(ReferenceEquals(d1.Model, d2.Model),
            "PreviewData must reuse cached sealed CurveModel across identical complete revision keys.");
        Require(cache.Misses == 1 && cache.Hits == 1 && cache.Count == 1,
            $"Expected 1 miss, 1 hit, 1 entry; got misses={cache.Misses}, hits={cache.Hits}, count={cache.Count}.");

        // Bumping generation must miss and build a separate CurveModel.
        var revNext = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(f.Definitions["revisions"].Single().GetRawText())!;
        revNext["generation"] = JsonSerializer.SerializeToElement("8");
        var defsGen8 = new Dictionary<string, ImmutableArray<JsonElement>>(f.Definitions)
        {
            ["revisions"] = [JsonSerializer.SerializeToElement(revNext)]
        };
        var d3 = new PreviewData(f.Manifest, defsGen8, f.References, f.Observations, sealedCurveModels: cache);
        Require(!ReferenceEquals(d1.Model, d3.Model) && cache.Misses == 2 && cache.Count == 2,
            "A different revision generation must miss and populate a separate cache entry.");
    }

    private static void CheckBinary64ReceiptValidation()
    {
        var coreReceipt = new DeterministicBinary64Receipt(
            DeterministicBinary64.PolicyId,
            DeterministicBinary64.ReductionPolicyId,
            DeterministicBinary64.TranscendentalPolicyId,
            DeterministicBinary64.CancellationWarningDigitsThreshold,
            2);
        var valid = Binary64ReceiptPayload.From(coreReceipt, cancellationWarningCount: 1);
        Binary64ReceiptPayload.Validate(valid);

        // Verify exact serialized JSON keys match migration 0524 CHECK constraint.
        var json = JsonSerializer.SerializeToElement(valid, RiskJobs.Json);
        var actualKeys = json.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var expectedKeys = new[]
        {
            "cancellationWarningCount",
            "cancellationWarningDigitsThreshold",
            "maxDegreeOfParallelism",
            "policyId",
            "reductionPolicy",
            "transcendentalPolicy"
        };
        Require(actualKeys.SequenceEqual(expectedKeys),
            $"Binary64ReceiptPayload wire keys mismatch: [{string.Join(", ", actualKeys)}].");
        Require(json.GetProperty("policyId").GetString() == DeterministicBinary64.PolicyId, "policyId wire mismatch.");
        Require(json.GetProperty("cancellationWarningCount").GetInt32() == 1, "cancellationWarningCount wire mismatch.");

        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(null));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { PolicyId = "exact_rational_portfolio_repricing_v1" }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { ReductionPolicy = "naive_sum" }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { TranscendentalPolicy = "libm" }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { CancellationWarningDigitsThreshold = 0.0 }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { CancellationWarningDigitsThreshold = 16.5 }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { CancellationWarningDigitsThreshold = double.NaN }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { MaxDegreeOfParallelism = 0 }));
        Reject("binary64_receipt", () => Binary64ReceiptPayload.Validate(valid with { CancellationWarningCount = -1 }));
    }

    private static void CheckBinary64StatedPolicyExclusion()
    {
        var basePolicyNode = JsonSerializer.SerializeToNode(PortfolioRiskPreview.AccountingPricingPolicy, RiskJobs.Json)!;

        // Exact rational report (explicit policy) and legacy pre-0524 summary (no numericalPolicy key) match stated base policy.
        var exactReport = new JsonObject
        {
            ["numericalPolicy"] = RiskEngine.ExactNumericalPolicy,
            ["inputs"] = new JsonObject { ["pricingPolicy"] = basePolicyNode.DeepClone() }
        };
        var legacySummary = new JsonObject
        {
            ["inputs"] = new JsonObject { ["pricingPolicy"] = basePolicyNode.DeepClone() }
        };
        Require(PortfolioRiskPreview.UnderStatedPricingPolicy(exactReport), "Exact rational report must satisfy UnderStatedPricingPolicy.");
        Require(RiskPricingPolicies.StatedId(exactReport) == "base", "Exact rational report must resolve StatedId 'base'.");
        Require(PortfolioRiskPreview.UnderStatedPricingPolicy(legacySummary), "Pre-0524 exact summary must satisfy UnderStatedPricingPolicy.");
        Require(RiskPricingPolicies.StatedId(legacySummary) == "base", "Pre-0524 exact summary must resolve StatedId 'base'.");

        // deterministic_binary64_v1 report (inline or chunked summary) MUST return false / null!
        var binary64Report = new JsonObject
        {
            ["numericalPolicy"] = DeterministicBinary64.PolicyId,
            ["binary64Receipt"] = new JsonObject { ["policyId"] = DeterministicBinary64.PolicyId },
            ["inputs"] = new JsonObject { ["pricingPolicy"] = basePolicyNode.DeepClone() }
        };
        Require(!PortfolioRiskPreview.UnderStatedPricingPolicy(binary64Report),
            "deterministic_binary64_v1 report must NEVER satisfy UnderStatedPricingPolicy.");
        Require(RiskPricingPolicies.StatedId(binary64Report) is null,
            "deterministic_binary64_v1 report must NEVER resolve a stated exact-rational pricing policy ID.");

        // Even without numericalPolicy, a non-null binary64Receipt must return false / null!
        var receiptOnly = new JsonObject
        {
            ["binary64Receipt"] = new JsonObject { ["policyId"] = DeterministicBinary64.PolicyId },
            ["inputs"] = new JsonObject { ["pricingPolicy"] = basePolicyNode.DeepClone() }
        };
        Require(!PortfolioRiskPreview.UnderStatedPricingPolicy(receiptOnly),
            "Report carrying binary64Receipt must never satisfy UnderStatedPricingPolicy.");
        Require(RiskPricingPolicies.StatedId(receiptOnly) is null,
            "Report carrying binary64Receipt must return null from StatedId.");
    }

    private static void CheckBinary64BatchRefusal()
    {
        var req = new PortfolioRiskRequest(
            new FuturesReadRequest(Guid.NewGuid(), TradingBlotter.Convention, "retained", Guid.NewGuid()),
            TradeQuery.WholeScope([Guid.NewGuid()], []),
            [],
            PortfolioRiskPreview.Convention,
            DeterministicBinary64.PolicyId,
            PortfolioRiskPreview.AccountingPricingPolicy,
            "books");
        var preview = new PortfolioRiskPreview(null!);
        var ex = Reject("unsupported_numerical_policy", () =>
            preview.PrepareParts(null!, null!, null!, req, CancellationToken.None).GetAwaiter().GetResult());
        Require(ex.Message.Contains(DeterministicBinary64.PolicyId, StringComparison.Ordinal),
            "Batch refusal must name deterministic_binary64_v1.");
    }

    private static void CheckCurveGridSlabRouteValidation()
    {
        // POST-only per-route large body limits must match deploy/nginx.conf.template (6 MiB / 12 MiB).
        Require(CurveGridSlabRoutes.TryGetLargeBodyLimit("POST", "/api/market-data/curve-grids", out var gridLim)
            && gridLim == 6 * 1024 * 1024, "POST /curve-grids must use 6 MiB limit.");
        Require(CurveGridSlabRoutes.TryGetLargeBodyLimit("POST", "/api/market-data/curve-grid-slabs", out var slabLim)
            && slabLim == 12 * 1024 * 1024, "POST /curve-grid-slabs must use 12 MiB limit.");
        Require(CurveGridSlabRoutes.TryGetLargeBodyLimit("POST", "/examples/exchange/api/market-data/curve-grid-slabs", out var exLim)
            && exLim == 12 * 1024 * 1024, "POST exchange /curve-grid-slabs must use 12 MiB limit.");
        Require(!CurveGridSlabRoutes.TryGetLargeBodyLimit("GET", "/api/market-data/curve-grids", out _),
            "GET /curve-grids must NOT receive large body limit.");
        Require(!CurveGridSlabRoutes.TryGetLargeBodyLimit("GET", "/api/market-data/curve-grid-slabs", out _),
            "GET /curve-grid-slabs must NOT receive large body limit.");

        // Pre-allocation Base64 guard must reject oversized encoded text immediately.
        var tooLargeB64 = new string('A', 20); // decodes to 15 bytes > maxBytes=8
        Reject("curve_grid_topology", () => CurveGridSlabRoutes.DecodeBase64(tooLargeB64, maxBytes: 8, "curve_grid_topology", "Too large."));
        var okB64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
        Require(CurveGridSlabRoutes.DecodeBase64(okB64, maxBytes: 8, "curve_grid_topology", "Invalid.").Length == 4,
            "Valid base64 within maxBytes must decode.");

        var topology = Encoding.UTF8.GetBytes("ftr_topology_v1:unit_slice_3x2");
        var layoutHash = CurveGridSlabCodec.ComputeGridLayoutHash(topology);
        var layoutHex = Convert.ToHexStringLower(layoutHash);

        // Digest validation: exact match passes; wrong digest or bad hex refuses.
        var parsedHash = CurveGridSlabRoutes.ParseRequiredSha256(layoutHex, "curve_grid_topology");
        Require(parsedHash.SequenceEqual(layoutHash), "Valid SHA-256 hex must decode accurately.");
        Reject("curve_grid_topology", () => CurveGridSlabRoutes.ParseRequiredSha256("not_hex", "curve_grid_topology"));
        Reject("curve_grid_topology", () => CurveGridSlabRoutes.ParseRequiredSha256("abcd", "curve_grid_topology"));
        Reject("curve_grid_topology", () => CurveGridSlabRoutes.RequireMatchingDigest(layoutHash, new byte[32], "curve_grid_topology", "Mismatch."));

        // Bounded slab slice projection: quoted points preserve exact decimal text, absent points remain null (never 0).
        var values = new ExactDecimal?[]
        {
            ExactDecimal.Parse("35.25"), null,
            ExactDecimal.Parse("-1.5"), ExactDecimal.Parse("42.125"),
            ExactDecimal.Parse("0"), ExactDecimal.Parse("100.000001")
        };
        var encoded = CurveGridSlabCodec.EncodeWithDigest(3, 2, layoutHash, values);
        var slab = CurveGridSlabCodec.Decode(encoded.Payload.AsSpan(), 3, 2, layoutHash, encoded.PayloadSha256.AsSpan());

        var slice = CurveGridSlabRoutes.BuildPointSlice(slab, nodeStart: 0, nodeCount: 2);
        Require(slice.NodeStart == 0 && slice.RequestedNodeCount == 2 && slice.ReturnedNodeCount == 2 && slice.TenorCount == 2 && slice.HasMoreNodes,
            "Slice header metadata mismatch.");
        Require(slice.Nodes.Length == 2, "Expected 2 sliced nodes.");
        Require(slice.Nodes[0].NodeIndex == 0 && slice.Nodes[0].Values[0] == "35.25" && slice.Nodes[0].Values[1] is null,
            "Node 0 absent value must serialize as null, never silently default to 0.");
        Require(slice.Nodes[1].NodeIndex == 1 && slice.Nodes[1].Values[0] == "-1.5" && slice.Nodes[1].Values[1] == "42.125",
            "Node 1 quoted values mismatch.");

        // Trailing page clamps returnedNodeCount to remaining nodes cleanly and marks HasMoreNodes = false.
        var tail = CurveGridSlabRoutes.BuildPointSlice(slab, nodeStart: 2, nodeCount: 10);
        Require(tail.ReturnedNodeCount == 1 && !tail.HasMoreNodes && tail.Nodes[0].Values[0] == "0" && tail.Nodes[0].Values[1] == "100.000001",
            "Tail slice mismatch.");

        // Refusals for out-of-range / oversized slice requests (never dump 480k points) use plain domain language (no camelCase wire names).
        var exNeg = Reject("curve_grid_read_input", () => CurveGridSlabRoutes.BuildPointSlice(slab, -1, 1));
        var exOob = Reject("curve_grid_read_input", () => CurveGridSlabRoutes.BuildPointSlice(slab, 3, 1));
        var exZero = Reject("curve_grid_read_input", () => CurveGridSlabRoutes.BuildPointSlice(slab, 0, 0));
        var exOver = Reject("curve_grid_read_input", () => CurveGridSlabRoutes.BuildPointSlice(slab, 0, CurveGridSlabRoutes.MaxSliceNodes + 1));
        var exPartial = Reject("curve_grid_read_input", () => CurveGridSlabRoutes.ParseOptionalSliceRange("0", null));
        Reject("curve_grid_read_input", () => CurveGridSlabRoutes.ParseOptionalSliceRange(null, "10"));
        foreach (var ex in new[] { exNeg, exOob, exZero, exOver, exPartial })
        {
            Require(!ex.Message.Contains("nodeStart", StringComparison.Ordinal) && !ex.Message.Contains("nodeCount", StringComparison.Ordinal),
                $"User-facing error must use plain domain language, got: {ex.Message}");
        }
        Require(CurveGridSlabRoutes.ParseOptionalSliceRange(null, null) is null,
            "Omitted slice range must return null (summary-only read).");

        // Role validator must refuse missing/unknown roles (no silent default).
        Require(CurveGridSlabRoutes.ParseRequiredRole("daily_settlement") == "daily_settlement", "Valid role failed.");
        Reject("curve_grid_read_input", () => CurveGridSlabRoutes.ParseRequiredRole(null));
        Reject("curve_grid_read_input", () => CurveGridSlabRoutes.ParseRequiredRole("unknown_role"));
    }

    public static async Task RunLiveCache(string fixturePath)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var root = doc.RootElement;
        var manifestPath = root.GetProperty("manifestPath").GetString()!;
        var connStr = root.GetProperty("runtimeConnectionString").GetString()!;
        var token1 = Guid.Parse(root.GetProperty("readToken1").GetString()!);
        var token2 = Guid.Parse(root.GetProperty("readToken2").GetString()!);
        var token3 = Guid.Parse(root.GetProperty("readToken3").GetString()!);
        var draftRevisionId = root.GetProperty("draftRevisionId").GetGuid();

        var manifest = JsonSerializer.Deserialize<PreviewManifest>(
            await File.ReadAllTextAsync(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        await using var dataSource = Npgsql.NpgsqlDataSource.Create(connStr);
        var sharedCache = new SealedCurveModelCache();
        await using var db1 = new PreviewDatabase(manifest, dataSource, sharedCache);

        PreviewData first;
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var bind = ScheduleStore.Command(conn, "SELECT security.use_context($1)", token1))
                await bind.ExecuteNonQueryAsync();
            first = await db1.Read(conn, CancellationToken.None, observationIds: []);
            await tx.CommitAsync();
        }
        Require(sharedCache.Misses == 1 && sharedCache.Hits == 0 && sharedCache.Count == 1,
            $"First sealed read expected Misses=1, Hits=0, Count=1; got Misses={sharedCache.Misses}, Hits={sharedCache.Hits}, Count={sharedCache.Count}.");

        // Second PreviewDatabase instance sharing the same SealedCurveModelCache (matching RiskWorker cross-job reuse).
        await using var db2 = new PreviewDatabase(manifest, dataSource, sharedCache);
        PreviewData second;
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var bind = ScheduleStore.Command(conn, "SELECT security.use_context($1)", token2))
                await bind.ExecuteNonQueryAsync();
            second = await db2.Read(conn, CancellationToken.None, observationIds: []);
            await tx.CommitAsync();
        }
        Require(ReferenceEquals(first.Model, second.Model),
            "Second PreviewDatabase.Read sharing SealedCurveModelCache must reuse the exact cached CurveModel instance.");
        Require(sharedCache.Misses == 1 && sharedCache.Hits == 1 && sharedCache.Count == 1,
            $"Second sealed read expected Misses=1, Hits=1, Count=1; got Misses={sharedCache.Misses}, Hits={sharedCache.Hits}, Count={sharedCache.Count}.");

        var draftDenied = false;
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var bind = ScheduleStore.Command(conn, "SELECT security.use_context($1)", token3))
                await bind.ExecuteNonQueryAsync();
            try
            {
                _ = await db2.Read(conn, CancellationToken.None, selectedRevision: draftRevisionId, observationIds: []);
            }
            catch (PreviewDeniedException)
            {
                draftDenied = true;
            }
            await tx.RollbackAsync();
        }
        Require(draftDenied, "Reading a draft revision through PreviewDatabase.Read must be denied.");
        Require(sharedCache.Count == 1 && sharedCache.Hits == 1 && sharedCache.Misses == 1,
            "Denied draft revision read must never insert into or perturb SealedCurveModelCache.");

        Console.WriteLine("PASS p48ab live cache: shared SealedCurveModelCache reuses sealed CurveModel across PreviewDatabase instances and refuses/never caches draft revisions");
    }
}
