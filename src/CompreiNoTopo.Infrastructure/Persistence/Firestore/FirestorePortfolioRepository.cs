using CompreiNoTopo.Application.UseCases.Portfolio;
using Google.Cloud.Firestore;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository : IPortfolioReader, IPortfolioCommitter, IPortfolioProjection, IPlanLedger,
    IOperationReceipts, IImportProgress, IPortfolioRecovery, IClassTargets, ITaxInputsStore, IPortfolioMaintenance
{
    private readonly Func<FirestoreDb> database;
    private readonly bool reuseCommandReads;
    private readonly PortfolioReleases releases;
    public FirestorePortfolioRepository(FirestoreDbFactory factory, Microsoft.Extensions.Configuration.IConfiguration config,
        PortfolioReleases releases)
    {
        this.releases = releases;
        resetDays = () => config["Portfolio:ResetEnabled"] == "true" &&
            int.TryParse(config["Portfolio:ApprovedRetentionDays"], out var days) ? days : 0;
        useOpeningCache = bool.TryParse(config["Portfolio:RequireVersionedCommands"], out var strict) && strict &&
            !string.Equals(config["Portfolio:DisableOpeningCache"], "true", StringComparison.OrdinalIgnoreCase);
        reuseCommandReads = useOpeningCache &&
            !string.Equals(config["Portfolio:DisableCommandCache"], "true", StringComparison.OrdinalIgnoreCase);
        useLedgerPaging = strict &&
            !string.Equals(config["Portfolio:DisableLedgerPagination"], "true", StringComparison.OrdinalIgnoreCase);
        database = factory.GetRequiredDb;
        IsConfigured = factory.IsConfigured;
    }

    // The marker travels with the revision, never with a process-wide flag.
    // A stale replica cannot choose an individual writer for a packed book.
    private readonly DailyLedger? testLayout;
    private DailyLedger? Layout(DocumentSnapshot state)
    {
        if (!state.Exists || !state.ContainsField("ledgerLayout")) return testLayout;
        if (state.ToDictionary()["ledgerLayout"] is not 1L) throw InvalidView();
        return DailyLedger.Current;
    }

    internal FirestorePortfolioRepository(FirestoreDb emulator, Func<int>? retention = null, bool ledgerPaging = true,
        bool reuseCommandReads = false, DailyLedger? blocks = null, PortfolioReleases? releases = null)
    {
        this.releases = releases ?? PortfolioReleases.Empty;
        if (blocks != null && !emulator.ProjectId.StartsWith("demo-", StringComparison.Ordinal))
            throw new ArgumentException("Blocos restritos ao ensaio local.", nameof(blocks));
        testLayout = blocks;
        resetDays = retention ?? (() => 0);
        useLedgerPaging = ledgerPaging;
        this.reuseCommandReads = reuseCommandReads;
        database = () => emulator;
        IsConfigured = true;
    }

    public bool IsConfigured { get; }

    private static DocumentReference UserDoc(FirestoreDb db, string uid) =>
        db.Collection("users").Document(uid);

    public Task<TargetResult> SaveClassTargetsAsync(string uid, Dictionary<string, double> targets, long expected, CancellationToken ct)
    {
        var db = database();
        var profile = UserDoc(db, uid);
        return db.RunTransactionAsync(async tx =>
        {
            var doc = await tx.GetSnapshotAsync(profile, ct);
            var state = await tx.GetSnapshotAsync(profile.Collection("consolidated").Document("revision"), ct);
            if ((doc.Exists && doc.TryGetValue<string>("ownerId", out var owner) && owner != uid) ||
                state.Exists && (state.ContainsField("transfer") ||
                    !state.TryGetValue<string>("ownerId", out var portfolioOwner) || portfolioOwner != uid))
                throw new PortfolioConflictException("Perfil indisponível. Recarregue a conta.");
            var revision = doc.Exists && doc.TryGetValue<long>("targetRevision", out var v) ? v : 0;
            if (expected != revision)
            {
                var current = new Dictionary<string, double>();
                if (doc.Exists && doc.TryGetValue<Dictionary<string, object>>("classTargets", out var raw))
                    foreach (var (key, value) in raw) if (TryToDouble(value, out var number)) current[key] = number;
                return new TargetResult(false, revision, current, "Metas alteradas em outra sessão. Atualize a carteira antes de editar novamente.");
            }
            var next = checked(revision + 1);
            var fields = new Dictionary<string, object>
            {
                ["ownerId"] = uid,
                ["classTargets"] = targets,
                ["targetRevision"] = next,
                ["updatedAt"] = FieldValue.ServerTimestamp
            };
            tx.Set(profile, fields, SetOptions.MergeFields(fields.Keys.ToArray()));
            return new TargetResult(true, next, targets);
        }, cancellationToken: ct);
    }

    private static Dictionary<string, object> ToFirestoreAsset(PortfolioAsset a, string uid)
    {
        var map = new Dictionary<string, object>
        {
            ["ownerId"] = uid,
            ["ticker"] = a.Ticker,
            ["name"] = a.Name,
            ["assetClass"] = a.AssetClass,
            ["sector"] = a.Sector,
            ["currency"] = a.Currency,
            ["quantity"] = a.Quantity,
            ["avgPrice"] = a.AvgPrice,
            ["currentPrice"] = a.CurrentPrice,
            ["fxRate"] = a.FxRate,
            ["balanceBrl"] = a.BalanceBrl,
            ["investedBrl"] = a.InvestedBrl,
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (a.TargetPct.HasValue) map["targetPct"] = a.TargetPct.Value;
        if (!string.IsNullOrWhiteSpace(a.CustomProductId)) map["customProductId"] = a.CustomProductId;
        map["manualBalanceBrl"] = a.ManualBalanceBrl.HasValue ? a.ManualBalanceBrl.Value : FieldValue.Delete;
        map["dailyChangePct"] = a.DailyChangePct.HasValue ? a.DailyChangePct.Value : FieldValue.Delete;
        if (a.InvestedNative.HasValue) map["investedNative"] = a.InvestedNative.Value;
        if (a.BalanceNative.HasValue) map["balanceNative"] = a.BalanceNative.Value;
        if (a.GrossProfitBrl.HasValue) map["grossProfitBrl"] = a.GrossProfitBrl.Value;
        if (a.GrossProfitPct.HasValue) map["grossProfitPct"] = a.GrossProfitPct.Value;
        if (a.EstimatedIrRatePct.HasValue) map["estimatedIrRatePct"] = a.EstimatedIrRatePct.Value;
        if (a.EstimatedIrBrl.HasValue) map["estimatedIrBrl"] = a.EstimatedIrBrl.Value;
        if (a.NetBalanceBrl.HasValue) map["netBalanceBrl"] = a.NetBalanceBrl.Value;
        if (a.NetProfitBrl.HasValue) map["netProfitBrl"] = a.NetProfitBrl.Value;
        if (a.NetProfitPct.HasValue) map["netProfitPct"] = a.NetProfitPct.Value;
        if (a.VariationPct.HasValue) map["variationPct"] = a.VariationPct.Value;
        if (a.ProfitabilityPct.HasValue) map["profitabilityPct"] = a.ProfitabilityPct.Value;
        if (a.TotalDividendsBrl.HasValue) map["totalDividendsBrl"] = a.TotalDividendsBrl.Value;
        if (!string.IsNullOrWhiteSpace(a.ProfitabilityMethod)) map["profitabilityMethod"] = a.ProfitabilityMethod;
        if (a.FixedIncome != null)
            map["fixedIncomeJson"] = System.Text.Json.JsonSerializer.Serialize(a.FixedIncome, System.Text.Json.JsonSerializerOptions.Web);
        else if (a.Pricing != null)
            map["fixedIncomeJson"] = FieldValue.Delete;
        if (a.Pricing != null)
        {
            map["pricingJson"] = System.Text.Json.JsonSerializer.Serialize(a.Pricing, System.Text.Json.JsonSerializerOptions.Web);
            foreach (var field in new[] { "variationPct", "profitabilityPct", "grossProfitBrl", "grossProfitPct", "estimatedIrBrl", "estimatedIrRatePct", "netBalanceBrl", "netProfitBrl", "netProfitPct", "balanceNative", "yieldCurve" })
                map.TryAdd(field, FieldValue.Delete);
        }
        if (a.YieldCurve is not null)
        {
            var curveMap = new Dictionary<string, object>
            {
                ["curveType"] = a.YieldCurve.CurveType,
                ["rateValue"] = a.YieldCurve.RateValue
            };
            if (!string.IsNullOrWhiteSpace(a.YieldCurve.Benchmark))
                curveMap["benchmark"] = a.YieldCurve.Benchmark;
            map["yieldCurve"] = curveMap;
        }
        return map;
    }

    // A row that comes back from a copy keeps the times it was read with. They order rows of the same day.
    internal static Dictionary<string, object> ToStoredTransaction(PortfolioTransaction t, string uid)
    {
        var map = ToFirestoreTransaction(t, uid);
        if (t.CreatedAt != null) map["createdAt"] = t.CreatedAt;
        if (t.UpdatedAt != null) map["updatedAt"] = t.UpdatedAt;
        return map;
    }

    internal static Dictionary<string, object> ToFirestoreTransaction(PortfolioTransaction t, string uid)
    {
        var map = new Dictionary<string, object>
        {
            ["ownerId"] = uid,
            ["date"] = t.Date,
            ["group"] = t.Group,
            ["type"] = t.Type,
            ["assetClass"] = t.AssetClass,
            ["totalBrl"] = t.TotalBrl,
            ["feesBrl"] = t.FeesBrl,
            ["status"] = t.Status,
            ["notes"] = t.Notes,
            ["currency"] = string.IsNullOrWhiteSpace(t.Currency) ? "BRL" : t.Currency,
            ["createdAt"] = FieldValue.ServerTimestamp,
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (!string.IsNullOrWhiteSpace(t.Ticker)) map["ticker"] = t.Ticker;
        if (t.Quantity.HasValue) map["quantity"] = t.Quantity.Value;
        if (t.UnitPrice.HasValue) map["unitPrice"] = t.UnitPrice.Value;
        if (!string.IsNullOrWhiteSpace(t.CustomProductId)) map["customProductId"] = t.CustomProductId;
        if (!string.IsNullOrWhiteSpace(t.ExternalId)) map["externalId"] = t.ExternalId;
        if (t.EventFactor.HasValue) map["eventFactor"] = t.EventFactor.Value;
        if (t.YieldCurve is not null)
        {
            var curveMap = new Dictionary<string, object>
            {
                ["curveType"] = t.YieldCurve.CurveType,
                ["rateValue"] = t.YieldCurve.RateValue
            };
            if (!string.IsNullOrWhiteSpace(t.YieldCurve.Benchmark))
                curveMap["benchmark"] = t.YieldCurve.Benchmark;
            map["yieldCurve"] = curveMap;
        }
        return map;
    }

    private static Dictionary<string, object> ToFirestoreConsolidatedSummary(PortfolioConsolidatedSummary s, string uid)
    {
        var map = new Dictionary<string, object>
        {
            ["ownerId"] = uid,
            ["totalBalanceBrl"] = s.TotalBalanceBrl,
            ["totalInvestedBrl"] = s.TotalInvestedBrl,
            ["totalProfitBrl"] = s.TotalProfitBrl,
            ["totalProfitPct"] = s.TotalProfitPct,
            ["monthlyHistory"] = s.MonthlyHistory.Select(p => new Dictionary<string, object>
            {
                ["month"] = p.Month,
                ["label"] = p.Label,
                ["wealthBrl"] = p.WealthBrl,
                ["investedBrl"] = p.InvestedBrl
            }).ToList(),
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (!string.IsNullOrWhiteSpace(s.FirstTransactionDate))
            map["firstTransactionDate"] = s.FirstTransactionDate;
        if (s.TotalVariationPct.HasValue) map["totalVariationPct"] = s.TotalVariationPct.Value;
        if (s.TotalProfitabilityPct.HasValue) map["totalProfitabilityPct"] = s.TotalProfitabilityPct.Value;
        if (s.WealthPeak is { } peak)
            map["wealthPeak"] = new Dictionary<string, object>
            {
                ["balanceBrl"] = peak.BalanceBrl,
                ["date"] = peak.Date,
                ["estimated"] = peak.Estimated
            };
        if (s.MaxDrawdown is { } fall)
            map["maxDrawdown"] = new Dictionary<string, object>
            {
                ["pct"] = fall.Pct,
                ["peakDate"] = fall.PeakDate,
                ["troughDate"] = fall.TroughDate,
                ["estimated"] = fall.Estimated,
                ["partial"] = fall.Partial
            };
        if (s.FromPeakPct.HasValue) map["fromPeakPct"] = s.FromPeakPct.Value;
        if (s.ClassSummaries is { Count: > 0 })
        {
            map["classSummaries"] = s.ClassSummaries.Select(c =>
            {
                var item = new Dictionary<string, object>
                {
                    ["assetClass"] = c.AssetClass,
                    ["assetCount"] = c.AssetCount,
                    ["balanceBrl"] = c.BalanceBrl,
                    ["investedBrl"] = c.InvestedBrl,
                    ["weightPct"] = c.WeightPct
                };
                // Absent means unknown. Zero is a result.
                if (c.VariationPct is { } variation) item["variationPct"] = variation;
                if (c.ProfitabilityPct is { } profitability) item["profitabilityPct"] = profitability;
                return item;
            }).ToList();
        }
        if (s.MonthlyProfitability is { Count: > 0 })
        {
            map["monthlyProfitability"] = s.MonthlyProfitability.Select(m => new Dictionary<string, object>
            {
                ["month"] = m.Month,
                ["label"] = m.Label,
                ["portfolioTwrPct"] = m.PortfolioTwrPct,
                ["cdiTwrPct"] = m.CdiTwrPct
            }).ToList();
        }
        if (s.DividendsSummary is not null)
        {
            var ds = s.DividendsSummary;
            map["dividendsSummary"] = new Dictionary<string, object>
            {
                ["totalAllTimeBrl"] = ds.TotalAllTimeBrl,
                ["total12mBrl"] = ds.Total12mBrl,
                ["incomeBookJson"] = System.Text.Json.JsonSerializer.Serialize(ds.IncomeBook),
                ["monthlyAverage12mBrl"] = ds.MonthlyAverage12mBrl,
                ["yoyGrowthPct"] = ds.YoyGrowthPct,
                ["projectedAnnualBrl"] = ds.ProjectedAnnualBrl,
                ["upcomingTotalBrl"] = ds.UpcomingTotalBrl,
                ["monthlySeries"] = ds.MonthlySeries.Select(m => new Dictionary<string, object>
                {
                    ["month"] = m.Month,
                    ["totalBrl"] = m.TotalBrl,
                    ["byClass"] = m.ByClass.ToDictionary(kv => kv.Key, kv => (object)kv.Value)
                }).ToList(),
                ["byTicker"] = ds.ByTicker.Select(t => new Dictionary<string, object>
                {
                    ["ticker"] = t.Ticker,
                    ["assetClass"] = t.AssetClass,
                    ["totalAllTimeBrl"] = t.TotalAllTimeBrl,
                    ["total12mBrl"] = t.Total12mBrl,
                    ["sharePct"] = t.SharePct,
                    ["eventsCount"] = t.EventsCount
                }).ToList(),
                ["entries"] = ds.Entries.Select(e => new Dictionary<string, object>
                {
                    ["id"] = e.Id,
                    ["date"] = e.Date,
                    ["exDate"] = e.ExDate,
                    ["ticker"] = e.Ticker,
                    ["assetClass"] = e.AssetClass,
                    ["type"] = e.Type,
                    ["quantity"] = e.Quantity,
                    ["unitAmountNative"] = e.UnitAmountNative,
                    ["currency"] = e.Currency,
                    ["fxRate"] = e.FxRate,
                    ["netTotalBrl"] = e.NetTotalBrl,
                    ["source"] = e.Source,
                    ["label"] = e.Label,
                    ["status"] = e.Status
                }).ToList()
            };
        }
        return map;
    }

    private static PortfolioAsset? MapAsset(DocumentSnapshot doc, string uid)
    {
        var data = doc.ToDictionary();
        var ticker = GetString(data, "ticker");
        if (string.IsNullOrWhiteSpace(ticker)) return null;

        var assetClass = GetString(data, "assetClass", "Ações BR");
        return new PortfolioAsset(
            Id: doc.Id,
            OwnerId: GetString(data, "ownerId", uid),
            Ticker: ticker,
            Name: GetString(data, "name", ticker),
            AssetClass: assetClass,
            Sector: GetString(data, "sector", "Outros"),
            Currency: GetString(data, "currency", "BRL"),
            Quantity: GetDouble(data, "quantity"),
            AvgPrice: GetDouble(data, "avgPrice"),
            CurrentPrice: GetDouble(data, "currentPrice"),
            FxRate: GetDouble(data, "fxRate", 1.0),
            BalanceBrl: GetDouble(data, "balanceBrl"),
            InvestedBrl: GetDouble(data, "investedBrl"),
            TargetPct: GetNullableDouble(data, "targetPct"),
            CustomProductId: GetNullableString(data, "customProductId"),
            YieldCurve: MapYieldCurve(data),
            UpdatedAt: GetTimestampIso(data, "updatedAt"),
            ManualBalanceBrl: GetNullableDouble(data, "manualBalanceBrl"),
            DisplayProfile: AssetDisplayProfileResolver.ForAssetClass(assetClass),
            DailyChangePct: GetNullableDouble(data, "dailyChangePct"),
            InvestedNative: GetNullableDouble(data, "investedNative"),
            BalanceNative: GetNullableDouble(data, "balanceNative"),
            GrossProfitBrl: GetNullableDouble(data, "grossProfitBrl"),
            GrossProfitPct: GetNullableDouble(data, "grossProfitPct"),
            EstimatedIrRatePct: GetNullableDouble(data, "estimatedIrRatePct"),
            EstimatedIrBrl: GetNullableDouble(data, "estimatedIrBrl"),
            NetBalanceBrl: GetNullableDouble(data, "netBalanceBrl"),
            NetProfitBrl: GetNullableDouble(data, "netProfitBrl"),
            NetProfitPct: GetNullableDouble(data, "netProfitPct"),
            VariationPct: GetNullableDouble(data, "variationPct"),
            ProfitabilityPct: GetNullableDouble(data, "profitabilityPct"),
            TotalDividendsBrl: GetNullableDouble(data, "totalDividendsBrl"),
            ProfitabilityMethod: GetNullableString(data, "profitabilityMethod"),
            FixedIncome: GetNullableString(data, "fixedIncomeJson") is { } ledger ?
                System.Text.Json.JsonSerializer.Deserialize<FixedIncomeLedger>(ledger, System.Text.Json.JsonSerializerOptions.Web) : null,
            Pricing: GetNullableString(data, "pricingJson") is { } json ?
                System.Text.Json.JsonSerializer.Deserialize<PricingBasis>(json, System.Text.Json.JsonSerializerOptions.Web) : null);
    }

    private static PortfolioTransaction? MapTransaction(DocumentSnapshot doc, string uid) =>
        MapTransaction(doc.Id, doc.ToDictionary(), uid);

    internal static PortfolioTransaction? MapTransaction(string id, Dictionary<string, object> data, string uid)
    {
        var date = GetString(data, "date");
        var type = GetString(data, "type");
        if (string.IsNullOrWhiteSpace(date) || string.IsNullOrWhiteSpace(type)) return null;

        return new PortfolioTransaction(
            Id: id,
            OwnerId: GetString(data, "ownerId", uid),
            Date: date,
            Group: GetString(data, "group", "Negociação"),
            Type: type,
            Ticker: GetNullableString(data, "ticker"),
            AssetClass: GetString(data, "assetClass", "Ações BR"),
            Quantity: GetNullableDouble(data, "quantity"),
            UnitPrice: GetNullableDouble(data, "unitPrice"),
            TotalBrl: GetDouble(data, "totalBrl"),
            FeesBrl: GetDouble(data, "feesBrl"),
            Status: GetString(data, "status", "Confirmado"),
            Notes: GetString(data, "notes"),
            CustomProductId: GetNullableString(data, "customProductId"),
            YieldCurve: MapYieldCurve(data),
            CreatedAt: GetTimestampIso(data, "createdAt"),
            UpdatedAt: GetTimestampIso(data, "updatedAt"),
            Currency: GetString(data, "currency", "BRL"),
            ExternalId: GetNullableString(data, "externalId"),
            EventFactor: GetNullableDouble(data, "eventFactor"));
    }

    private static YieldCurveConfig? MapYieldCurve(Dictionary<string, object> data)
    {
        if (!data.TryGetValue("yieldCurve", out var raw) || raw is not Dictionary<string, object> map)
            return null;
        var curveType = GetString(map, "curveType");
        var rateValue = GetDouble(map, "rateValue");
        if (string.IsNullOrWhiteSpace(curveType) || rateValue <= 0) return null;
        return new YieldCurveConfig(curveType, rateValue, GetNullableString(map, "benchmark"));
    }

    internal static string PackReturns(ReturnReport report)
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.BrotliStream(buffer, System.IO.Compression.CompressionLevel.Fastest, true))
            System.Text.Json.JsonSerializer.Serialize(zip, report);
        return Convert.ToBase64String(buffer.ToArray());
    }

    internal static ReturnReport? UnpackReturns(object? data)
    {
        if (data is not string encoded) return null;
        using var buffer = new MemoryStream(Convert.FromBase64String(encoded));
        using var zip = new System.IO.Compression.BrotliStream(buffer, System.IO.Compression.CompressionMode.Decompress);
        // Legacy projections lack provenance. Wait for consolidation before displaying quality.
        var report = System.Text.Json.JsonSerializer.Deserialize<ReturnReport>(zip);
        return report?.QualityVersion == 1 ? report : null;
    }

    private static PortfolioConsolidatedSummary? MapConsolidatedSummary(DocumentSnapshot doc, DocumentSnapshot? separate)
    {
        var data = doc.ToDictionary();
        var history = new List<MonthlyWealthPoint>();
        if (data.TryGetValue("monthlyHistory", out var rawList) && rawList is IEnumerable<object> items)
        {
            foreach (var item in items)
            {
                if (item is Dictionary<string, object> m)
                {
                    var month = GetString(m, "month");
                    var label = GetString(m, "label");
                    if (string.IsNullOrWhiteSpace(month)) continue;
                    history.Add(new MonthlyWealthPoint(
                        Month: month,
                        Label: string.IsNullOrWhiteSpace(label) ? month : label,
                        WealthBrl: GetDouble(m, "wealthBrl"),
                        InvestedBrl: GetDouble(m, "investedBrl")));
                }
            }
        }

        var classSummaries = new List<AssetClassPerformanceSummary>();
        if (data.TryGetValue("classSummaries", out var rawClasses) && rawClasses is IEnumerable<object> clsItems)
        {
            foreach (var item in clsItems)
            {
                if (item is Dictionary<string, object> c)
                {
                    var ac = GetString(c, "assetClass");
                    if (string.IsNullOrWhiteSpace(ac)) continue;
                    classSummaries.Add(new AssetClassPerformanceSummary(
                        AssetClass: ac,
                        AssetCount: (int)Math.Round(GetDouble(c, "assetCount")),
                        BalanceBrl: GetDouble(c, "balanceBrl"),
                        InvestedBrl: GetDouble(c, "investedBrl"),
                        WeightPct: GetDouble(c, "weightPct"),
                        VariationPct: GetNullableDouble(c, "variationPct"),
                        ProfitabilityPct: GetNullableDouble(c, "profitabilityPct")));
                }
            }
        }

        var monthlyProfitability = new List<MonthlyProfitabilityPoint>();
        if (data.TryGetValue("monthlyProfitability", out var rawProf) && rawProf is IEnumerable<object> profItems)
        {
            foreach (var item in profItems)
            {
                if (item is Dictionary<string, object> p)
                {
                    var month = GetString(p, "month");
                    var label = GetString(p, "label");
                    if (string.IsNullOrWhiteSpace(month)) continue;
                    monthlyProfitability.Add(new MonthlyProfitabilityPoint(
                        Month: month,
                        Label: string.IsNullOrWhiteSpace(label) ? month : label,
                        PortfolioTwrPct: GetDouble(p, "portfolioTwrPct"),
                        CdiTwrPct: GetDouble(p, "cdiTwrPct")));
                }
            }
        }

        DividendsConsolidatedSummary? dividendsSummary = null;
        if (data.TryGetValue("dividendsSummary", out var rawDivs) && rawDivs is Dictionary<string, object> dMap)
        {
            var monthlySeries = new List<ConsolidatedMonthlyDividend>();
            if (dMap.TryGetValue("monthlySeries", out var rawMs) && rawMs is IEnumerable<object> msItems)
            {
                foreach (var item in msItems)
                {
                    if (item is Dictionary<string, object> m)
                    {
                        var month = GetString(m, "month");
                        if (string.IsNullOrWhiteSpace(month)) continue;
                        var byClass = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        if (m.TryGetValue("byClass", out var rawBc) && rawBc is Dictionary<string, object> bcMap)
                        {
                            foreach (var (k, v) in bcMap)
                            {
                                if (TryToDouble(v, out var num)) byClass[k] = num;
                            }
                        }
                        monthlySeries.Add(new ConsolidatedMonthlyDividend(month, GetDouble(m, "totalBrl"), byClass));
                    }
                }
            }

            var byTicker = new List<ConsolidatedDividendsByTicker>();
            if (dMap.TryGetValue("byTicker", out var rawBt) && rawBt is IEnumerable<object> btItems)
            {
                foreach (var item in btItems)
                {
                    if (item is Dictionary<string, object> t)
                    {
                        var ticker = GetString(t, "ticker");
                        if (string.IsNullOrWhiteSpace(ticker)) continue;
                        byTicker.Add(new ConsolidatedDividendsByTicker(
                            Ticker: ticker,
                            AssetClass: GetString(t, "assetClass", "Ações BR"),
                            TotalAllTimeBrl: GetDouble(t, "totalAllTimeBrl"),
                            Total12mBrl: GetDouble(t, "total12mBrl"),
                            SharePct: GetDouble(t, "sharePct"),
                            EventsCount: (int)Math.Round(GetDouble(t, "eventsCount"))));
                    }
                }
            }

            var divEntries = new List<ConsolidatedDividendEntry>();
            if (dMap.TryGetValue("entries", out var rawEnt) && rawEnt is IEnumerable<object> entItems)
            {
                foreach (var item in entItems)
                {
                    if (item is Dictionary<string, object> e)
                    {
                        var ticker = GetString(e, "ticker");
                        if (string.IsNullOrWhiteSpace(ticker)) continue;
                        divEntries.Add(new ConsolidatedDividendEntry(
                            Id: GetString(e, "id", $"{ticker}_{GetString(e, "date")}"),
                            Date: GetString(e, "date"),
                            ExDate: GetString(e, "exDate"),
                            Ticker: ticker,
                            AssetClass: GetString(e, "assetClass", "Ações BR"),
                            Type: GetString(e, "type", "Dividendo"),
                            Quantity: GetDouble(e, "quantity"),
                            UnitAmountNative: GetDouble(e, "unitAmountNative"),
                            Currency: GetString(e, "currency", "BRL"),
                            FxRate: GetDouble(e, "fxRate", 1.0),
                            NetTotalBrl: GetDouble(e, "netTotalBrl"),
                            Source: GetString(e, "source", "market"),
                            Label: GetString(e, "label"),
                            Status: GetString(e, "status", "Pago")));
                    }
                }
            }

            dividendsSummary = new DividendsConsolidatedSummary(
                TotalAllTimeBrl: GetDouble(dMap, "totalAllTimeBrl"),
                Total12mBrl: GetDouble(dMap, "total12mBrl"),
                MonthlyAverage12mBrl: GetDouble(dMap, "monthlyAverage12mBrl"),
                YoyGrowthPct: GetDouble(dMap, "yoyGrowthPct"),
                ProjectedAnnualBrl: GetDouble(dMap, "projectedAnnualBrl"),
                MonthlySeries: monthlySeries,
                ByTicker: byTicker,
                Entries: divEntries,
                UpcomingTotalBrl: GetDouble(dMap, "upcomingTotalBrl"),
                IncomeBook: dMap.GetValueOrDefault("incomeBookJson") is string json ? System.Text.Json.JsonSerializer.Deserialize<IncomeBook>(json) : null);
        }

        return new PortfolioConsolidatedSummary(
            TotalBalanceBrl: GetDouble(data, "totalBalanceBrl"),
            TotalInvestedBrl: GetDouble(data, "totalInvestedBrl"),
            TotalProfitBrl: GetDouble(data, "totalProfitBrl"),
            TotalProfitPct: GetDouble(data, "totalProfitPct"),
            FirstTransactionDate: GetNullableString(data, "firstTransactionDate"),
            MonthlyHistory: history,
            UpdatedAt: GetTimestampIso(data, "updatedAt") ?? DateTimeOffset.UtcNow.ToString("O"),
            TotalVariationPct: GetNullableDouble(data, "totalVariationPct"),
            TotalProfitabilityPct: GetNullableDouble(data, "totalProfitabilityPct"),
            ClassSummaries: classSummaries.Count > 0 ? classSummaries : null,
            MonthlyProfitability: monthlyProfitability.Count > 0 ? monthlyProfitability : null,
            DividendsSummary: dividendsSummary,
            Returns: UnpackReturns((separate?.ToDictionary() ?? data).GetValueOrDefault("returnsV1")),
            PriorReturns: UnpackReturns((separate?.ToDictionary() ?? data).GetValueOrDefault("previousReturnsV1")))
        {
            DividendRelease = data.GetValueOrDefault("dividendRelease") is string { Length: > 0 } version ? version : null,
            WealthPeak = data.GetValueOrDefault("wealthPeak") is Dictionary<string, object> peak
                ? new(GetDouble(peak, "balanceBrl"), GetString(peak, "date"), peak.GetValueOrDefault("estimated") is true) : null,
            MaxDrawdown = data.GetValueOrDefault("maxDrawdown") is Dictionary<string, object> fall
                ? new(GetDouble(fall, "pct"), GetString(fall, "peakDate"), GetString(fall, "troughDate"),
                    fall.GetValueOrDefault("estimated") is true, fall.GetValueOrDefault("partial") is true) : null,
            FromPeakPct = GetNullableDouble(data, "fromPeakPct"),
            WealthDailyUnavailable = data.GetValueOrDefault("wealthDailyUnavailable") is true ? true : null
        };
    }

    private static CustomProduct? MapCustomProduct(DocumentSnapshot doc, string uid)
    {
        var data = doc.ToDictionary();
        var code = GetString(data, "code");
        if (string.IsNullOrWhiteSpace(code)) return null;
        return new CustomProduct(
            Id: doc.Id,
            OwnerId: GetString(data, "ownerId", uid),
            Code: code,
            Name: GetString(data, "name", code),
            Category: GetString(data, "category", "Renda Fixa"),
            Institution: GetString(data, "institution", ""),
            CurveType: GetString(data, "curveType", "pct_cdi"),
            RateValue: GetDouble(data, "rateValue"),
            TaxRegime: GetNullableString(data, "taxRegime"),
            Notes: GetNullableString(data, "notes"),
            Iof: data.GetValueOrDefault("iof") as bool?,
            Maturity: GetNullableString(data, "maturity"),
            Liquidity: GetNullableString(data, "liquidity"),
            Payments: GetNullableString(data, "payments"));
    }

    internal static PriceAlert? MapPriceAlert(DocumentSnapshot doc, string uid)
    {
        var data = doc.ToDictionary();
        var ticker = GetString(data, "ticker");
        if (string.IsNullOrWhiteSpace(ticker)) return null;
        return new PriceAlert(
            Id: doc.Id,
            OwnerId: GetString(data, "ownerId", uid),
            Ticker: ticker,
            RuleType: GetString(data, "ruleType", "below_price"),
            TargetValue: GetDouble(data, "targetValue"),
            Note: GetString(data, "note"),
            Active: data.TryGetValue("active", out var act) && act is bool b && b);
    }

    private static CorporateEventOverride? MapOverride(DocumentSnapshot doc, string uid)
    {
        var data = doc.ToDictionary();
        var ticker = GetString(data, "ticker");
        if (string.IsNullOrWhiteSpace(ticker)) return null;
        return new CorporateEventOverride(
            Id: doc.Id,
            OwnerId: GetString(data, "ownerId", uid),
            EventKey: GetString(data, "eventKey"),
            Ticker: ticker,
            Kind: GetString(data, "kind", "dividend"),
            Action: GetString(data, "action", "override"),
            ExDate: GetString(data, "exDate"),
            PaymentDate: GetNullableString(data, "paymentDate"),
            AmountPerShare: GetNullableDouble(data, "amountPerShare"),
            TotalOverrideBrl: GetNullableDouble(data, "totalOverrideBrl"),
            Numerator: GetNullableDouble(data, "numerator"),
            Denominator: GetNullableDouble(data, "denominator"),
            TaxRatePct: GetNullableDouble(data, "taxRatePct"),
            Notes: GetString(data, "notes"));
    }

    private static string GetString(Dictionary<string, object> d, string key, string fallback = "") =>
        d.TryGetValue(key, out var v) && v is not null ? v.ToString() ?? fallback : fallback;

    private static string? GetNullableString(Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is not null && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString() : null;

    private static double GetDouble(Dictionary<string, object> d, string key, double fallback = 0) =>
        d.TryGetValue(key, out var v) && TryToDouble(v, out var num) ? num : fallback;

    private static double? GetNullableDouble(Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && TryToDouble(v, out var num) ? num : null;

    private static bool TryToDouble(object? v, out double result)
    {
        switch (v)
        {
            case double d: result = d; return true;
            case float f: result = f; return true;
            case long l: result = l; return true;
            case int i: result = i; return true;
            case decimal m: result = (double)m; return true;
            default: result = 0; return false;
        }
    }

    private static string? GetTimestampIso(Dictionary<string, object> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v is null) return null;
        if (v is Timestamp ts) return ts.ToDateTimeOffset().ToString("O");
        return v.ToString();
    }
}
