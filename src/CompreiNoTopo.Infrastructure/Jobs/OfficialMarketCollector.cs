using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class OfficialMarketCollector(FirestoreDbFactory factory, BrazilDisclosures brazil,
    EdgarDisclosures sec, B3OfficialMarketDataService b3, ITreasuryIndicatorReader treasury,
    ILiveQuoteProvider quotes, IHttpClientFactory clients,
    IMemoryCache cache, IConfiguration config, ISettings settings, ILogger<OfficialMarketCollector> logger,
    PortfolioReleases releases, FundamentalsWorker? tables = null) : IOfficialIndicatorsReader, IPortfolioIndicators
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private readonly SemaphoreSlim gate = new(1);
    // Public issuer identities verified against CVM. The quote symbol alone is not an issuer ID.
    private static readonly Dictionary<string, string> Issuers = new()
    {
        ["AURE3"] = "28.594.234/0001-23",
        ["B3SA3"] = "09.346.601/0001-25",
        ["BBAS3"] = "00.000.000/0001-91",
        ["BBSE3"] = "17.344.597/0001-94",
        ["ITSA4"] = "61.532.644/0001-15",
        ["KLBN11"] = "89.637.490/0001-45",
        ["KLBN4"] = "89.637.490/0001-45",
        ["PETR4"] = "33.000.167/0001-01",
        ["UNIP6"] = "33.958.695/0001-78",
        ["VALE3"] = "33.592.510/0001-54",
        ["VAMO3"] = "23.373.000/0001-32"
    };
    private static bool Private(string category) => category is "Renda Fixa" or "Previdência / Outros";
    private static string Key(string ticker, string category) => category switch
    {
        "Stocks EUA" => "us-" + ticker,
        "BDRs" => "bdr-" + ticker,
        "Cripto" => "crypto-" + ticker,
        "Tesouro" => "bond-" + ticker,
        "FIIs" => "fund-" + ticker,
        "Ações BR" => "equity-" + ticker,
        _ => throw new InvalidOperationException("Private instrument")
    };

    private OfficialIndicators Filter(OfficialIndicators report) => report.Filter(config["DISABLED_FUNDAMENTALS"]);

    private string? Pinned(string ticker) => config["Fundamentals:Cnpj:" + ticker] ?? Issuers.GetValueOrDefault(ticker);

    /// Whose filing to read for a share. The page only answers for what nothing else knows.
    internal async Task<IssuerIdentity> Identify(string ticker, string? provider, string? page, CancellationToken ct) =>
        IssuerIdentity.Of(Pinned(ticker), (await Read(ticker, "Ações BR", ct))?.IssuerId, provider, page);

    public async Task<OfficialIndicators?> Read(string ticker, string category, CancellationToken ct)
    {
        if (Private(category) || !factory.IsConfigured || !settings.Bool("flags.fundamentalsEnabled")) return null;
        var key = Key(ticker, category);
        if (cache.TryGetValue<OfficialIndicators>("official:" + key, out var cached) && cached != null) return Filter(cached);
        var doc = await factory.GetRequiredDb().Collection("officialIndicators").Document(key).GetSnapshotAsync(ct);
        if (!doc.Exists || !doc.TryGetValue<string>("json", out var json)) return null;
        var saved = JsonSerializer.Deserialize<OfficialIndicators>(json);
        if (saved == null || saved.Method != OfficialIndicators.CurrentMethod ||
            saved.Ticker != ticker || saved.AssetClass != category) return null;
        cache.Store("official:" + key, saved, TimeSpan.FromMinutes(15));
        return Filter(saved);
    }

    public async Task<OfficialIndicators?> Sync(PortfolioSnapshot? book, string ticker, string category,
        string? cnpj, JobPublication publication, CancellationToken ct, MarketReading? reference = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Zone).DateTime);
            if (Private(category))
            {
                if (book == null) return null;
                return (await PersonalBatch(book, today, ct)).GetValueOrDefault((ticker, category));
            }
            var key = Key(ticker, category);
            var previous = await Read(ticker, category, ct);
            if (publication.Completed || previous != null && previous.CollectedAt.AddHours(6) > now) return previous;
            if (cache.TryGetValue("retry:" + key, out _)) return previous;
            var doc = factory.GetRequiredDb().Collection("officialIndicators").Document(key);
            var report = new OfficialIndicators(ticker, category, category switch
            {
                "Ações BR" or "FIIs" => "CVM+B3",
                "Stocks EUA" => "SEC",
                "BDRs" => "SEC+B3",
                "Tesouro" => "Tesouro Transparente",
                "Cripto" => "Mercado Bitcoin",
                _ => "unknown"
            }, now);
            switch (category)
            {
                case "Ações BR":
                case "FIIs":
                    await Brazilian(report, cnpj, today, reference, ct);
                    if (report.Issues.Contains("provisional_cash_history") || report.Issues.Contains("external_firm_value"))
                        report = report with { Source = report.Source + "+Investidor10" };
                    break;
                case "Stocks EUA":
                case "BDRs":
                    await sec.Collect(report, ct);
                    if (report.Issues.Contains("provisional_yahoo_annual"))
                        report = report with { Source = report.Source + "+Yahoo Finance" };
                    if (category == "BDRs") await Price(report, today, ct);
                    else
                    {
                        try
                        {
                            var q = (await quotes.GetQuotesAsync([ticker], ct)).GetValueOrDefault(ticker);
                            if (q is { Price: > 0, Currency: "USD" } && DateTimeOffset.TryParse(q.UpdatedAt, out var timestamp))
                            {
                                report.PriceDate = DateOnly.FromDateTime(timestamp.UtcDateTime);
                                report.Add("price", q.Price, "USD", q.Source, "market");
                            }
                        }
                        catch when (!ct.IsCancellationRequested) { report.Issues.Add("quote_unavailable"); }
                    }
                    break;
                case "Tesouro":
                    var prices = await treasury.ReadRedemptionPricesAsync(ct);
                    if (prices.TryGetValue(ticker, out var pu) && pu > 0)
                    {
                        report.Add("redemptionPrice", pu, "BRL", "Treasury redemption PU", "reported");
                        if (ticker == "TESOURO-IPCA45") report.Name = "Tesouro IPCA+ 15/05/2045 sem juros semestrais";
                    }
                    break;
                case "Cripto" when ticker == "BTC":
                    using (var client = clients.CreateClient("OfficialDisclosures"))
                    using (var response = JsonDocument.Parse(await client.GetByteArrayAsync(
                        "https://api.mercadobitcoin.net/api/v4/tickers?symbols=BTC-BRL", ct)))
                    {
                        var pair = response.RootElement.EnumerateArray().Single(x => x.GetProperty("pair").GetString() == "BTC-BRL");
                        if (double.TryParse(pair.GetProperty("last").ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var last) && last > 0)
                        {
                            report.Name = "Bitcoin";
                            report.PriceDate = today;
                            report.Add("price", last, "BRL", "Mercado Bitcoin BTC-BRL last", "market");
                        }
                    }
                    break;
            }
            if (report.Metrics.Count == 0 && report.IssuerId == null ||
                previous?.Period is { } prior && (report.Period == null || report.Period < prior))
            {
                cache.Store("retry:" + key, true, TimeSpan.FromMinutes(20));
                return previous;
            }
            await factory.GetRequiredDb().RunContendedAsync(async tx =>
            {
                var saved = await tx.GetSnapshotAsync(doc, ct);
                if (saved.Exists && saved.GetValue<Timestamp>("collectedAt").ToDateTimeOffset() >= now) return;
                if (!await JobReservations.StageAsync(tx, doc.Database, publication, ct)) return;
                tx.Set(doc, new Dictionary<string, object>
                {
                    ["ticker"] = ticker,
                    ["assetClass"] = category,
                    ["collectedAt"] = now.UtcDateTime,
                    ["json"] = JsonSerializer.Serialize(report)
                });
            }, cancellationToken: ct);
            if (!publication.Lease.Rehearsal) cache.Store("official:" + key, report, TimeSpan.FromMinutes(15));
            return Filter(report);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not JobUnavailableException)
        {
            logger.LogWarning("Official indicators failed for {Category}: {Kind}", category, ex.GetType().Name);
            return null;
        }
        finally { gate.Release(); }
    }

    private async Task<Dictionary<string, double>> Price(OfficialIndicators report, DateOnly today, CancellationToken ct)
    {
        try
        {
            var close = await brazil.Closing(today, ct);
            if (close.Prices.TryGetValue(report.Ticker, out var price))
            {
                report.PriceDate = close.Date;
                report.Add("price", price, "BRL", "B3 COTAHIST close", "reported");
            }
            else report.Issues.Add("missing_close");
            return close.Prices;
        }
        catch when (!ct.IsCancellationRequested) { report.Issues.Add("b3_unavailable"); return []; }
    }

    private async Task Brazilian(OfficialIndicators report, string? id, DateOnly today, MarketReading? reference, CancellationToken ct)
    {
        var ticker = report.Ticker;
        var prices = await Price(report, today, ct);
        if (report.AssetClass == "FIIs")
        {
            var fund = await brazil.LatestFund(ticker, today, ct);
            if (fund == null || id != null && fund.Id != id) throw new InvalidDataException("FII identity");
            report.IssuerId = fund.Id;
            report.Name = fund.Name;
            report.Period = fund.Period;
            report.Published = fund.Filed;
            report.Add("vpa", fund.Book, "BRL", "CVM monthly book per unit", "reported");
            if (prices.TryGetValue(ticker, out var price))
                report.Add("pvp", price / fund.Book, "x", "B3 close / CVM monthly book per unit");
            var manager = config.GetSection("Fundamentals:ManagerReports:" + ticker);
            if (manager["Cnpj"] == fund.Id && manager["Month"] == fund.Period.ToString("yyyy-MM") &&
                manager["Document"] is { Length: > 0 } url && manager.GetValue<double?>("VacancyPct") is >= 0 and <= 100 and double vacancy)
                report.Add("vacancyPct", vacancy, "%", "Manager report " + url, "reviewed");
            else if (ticker == "BTLG11") report.Issues.Add("manager_vacancy_required");
        }
        else
        {
            id = Pinned(ticker) ?? id;
            if (id == null || await brazil.Latest(id, today, ct) is not { } accounts)
                throw new InvalidDataException("No recent filing");
            accounts.Apply(report, prices);
            if (reference?.Cnpj == id && reference?.FirmValue is > 0 and double firm &&
                !report.Metrics.ContainsKey("evEbitda") && report.Metrics.GetValueOrDefault("ebitda")?.Value is > 0 and double ebitda)
            {
                report.Add("evEbitda", firm / ebitda, "x", "Investidor10 firm value / CVM TTM EBITDA", "provisional");
                report.Issues.Add("external_firm_value");
            }
        }
        if (report.PriceDate is { } date)
        {
            var cash = reference?.Source == "investidor10" && reference.Cnpj == report.IssuerId &&
                reference.CollectedAt.AddDays(1) > report.CollectedAt ? reference.Cash : null;
            try
            {
                // Company-level events cannot be treated as payments per unit.
                if (report.AssetClass == "Ações BR" && ticker.EndsWith("11"))
                    report.Distributions([], date, prices[ticker], cash);
                else report.Distributions(await b3.FetchOfficialDividendsAsync(ticker, ct, TimeSpan.FromSeconds(8)), date, prices[ticker], cash);
            }
            catch when (!ct.IsCancellationRequested)
            {
                report.Issues.Add("dividends_unavailable");
                report.Distributions([], date, prices[ticker], cash);
            }
        }
    }

    // Do not replicate balances or plan identifiers into the shared market collection.
    private async Task<Dictionary<(string, string), OfficialIndicators>> PersonalBatch(PortfolioSnapshot snapshot,
        DateOnly today, CancellationToken ct)
    {
        var uid = snapshot.OwnerId;
        var revision = (snapshot.Coverage!.Revision, JobLease.Digest(snapshot.Coverage.ReadToken ?? ""));
        var output = new Dictionary<(string, string), OfficialIndicators>();
        var bankMarks = releases.Attach(snapshot.Transactions, new ConsolidationMarketContext()).BankMarks;
        IReadOnlyDictionary<DateOnly, double>? rates = null;
        foreach (var asset in snapshot.Assets.Where(a => a.OwnerId == uid && a.Quantity > 0 && Private(a.AssetClass)))
        {
            var ticker = asset.Ticker.Trim().ToUpperInvariant();
            var key = (uid, revision, ticker, asset.AssetClass);
            if (!cache.TryGetValue<OfficialIndicators>(key, out var value) || value == null)
            {
                if (asset.AssetClass == "Renda Fixa" && rates == null)
                    rates = await treasury.GetHistoricalDailyCdiPctAsync(ct);
                var rows = snapshot.Transactions.Where(t => t.OwnerId == uid && t.Ticker?.Trim().ToUpperInvariant() == ticker &&
                    t.Status == "Confirmado").OrderBy(t => t.Date).ThenBy(t => t.CreatedAt).ToArray();
                value = PrivateMetrics(ticker, asset.AssetClass, rows, rates ?? new Dictionary<DateOnly, double>(), today, bankMarks);
                if (asset.Pricing is { Method: "bank_statement" } mark &&
                    DateOnly.TryParse(mark.AsOf, out var markDate) && markDate <= today)
                {
                    value.Metrics.Remove("estimatedGrossBalance");
                    value.Period = markDate;
                    var bank = StatementSource(uid, ticker, asset.CustomProductId, snapshot.CustomProducts);
                    value = value with { Source = bank };
                    value.Add("statementGrossBalance", asset.BalanceBrl, "BRL", $"{bank} statement", "reported");
                    value.Add("statementNetBalance", asset.NetBalanceBrl, "BRL", $"{bank} statement", "reported");
                }
                if (asset.ManualBalanceBrl is >= 0 and double manual &&
                    DateOnly.TryParse(asset.Pricing?.AsOf, out var asOf) && asOf <= today)
                {
                    value.Add("manualBalance", manual, "BRL", $"User balance as of {asOf:yyyy-MM-dd}", "reported");
                    value.Issues.Remove("participant_statement_required");
                    if (asOf < today) value.Issues.Add("historical_manual_balance");
                }
                cache.Store(key, value, TimeSpan.FromMinutes(30));
            }
            output[(ticker, asset.AssetClass)] = value;
        }
        return output;
    }

    public async Task<IReadOnlyList<OfficialIndicators>> Portfolio(PortfolioSnapshot snapshot, CancellationToken ct)
    {
        if (!settings.Bool("flags.fundamentalsEnabled")) return [];
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);
        var personal = await PersonalBatch(snapshot, today, ct);
        var result = new List<OfficialIndicators>();
        foreach (var asset in snapshot.Assets.Where(a => a.OwnerId == snapshot.OwnerId && a.Quantity > 0))
        {
            var position = PortfolioFundamentalsWorker.Position(snapshot.OwnerId, asset);
            if (position is not { } symbol) continue;
            var report = Private(symbol.Category) ? personal.GetValueOrDefault(symbol) :
                await Read(symbol.Ticker, symbol.Category, ct);
            if (symbol.Category is "Ações BR" or "FIIs")
            {
                var own = report == null ? null : MarketEnrichment.WithoutPages(report);
                var provided = tables == null ? null : await tables.Provided(symbol.Ticker, symbol.Category, ct);
                var item = MarketEnrichment.Answer(symbol.Ticker, symbol.Category, provided?.Reading, own, DateTimeOffset.UtcNow,
                    config["DISABLED_FUNDAMENTALS"]);
                report = item?.Position(symbol.Ticker, own) ?? (own == null ? null : ConsolidatedMarket.Explained(own));
            }
            if (report == null)
                result.Add(new OfficialIndicators(symbol.Ticker, symbol.Category, "pending", DateTimeOffset.UtcNow)
                { Issues = ["pending_collection"] });
            else if (report.CollectedAt.AddDays(1) <= DateTimeOffset.UtcNow)
                result.Add(report with { Issues = [.. report.Issues, "stale"] });
            else result.Add(report);
        }
        return [.. result.Select(r => r.Checks == null ? r with { Checks = [] } : r)];
    }

    // The issuer named in the contract. A ticker of the first supported statement keeps the name it always had.
    internal static string StatementSource(string owner, string ticker, string? product, IEnumerable<CustomProduct>? products) =>
        FixedIncomeYieldEngine.Contract(products, owner, product, ticker)?.Institution.Trim() is { Length: > 0 } issuer ? issuer
        : ticker.StartsWith("RDB-NU-", StringComparison.Ordinal) ? "Nubank" : "bank";

    internal static OfficialIndicators PrivateMetrics(string ticker, string category, PortfolioTransaction[] rows,
        IReadOnlyDictionary<DateOnly, double> rates, DateOnly today, IReadOnlyList<BankMark>? bankMarks = null)
    {
        var pension = category == "Previdência / Outros";
        var result = new OfficialIndicators(ticker, category, pension ? "ledger" : "ledger+BCB/SGS12", DateTimeOffset.UtcNow);
        if (pension)
        {
            if (rows.Length > 0) result.Add("contributions", rows.Where(r => r.Type is "Compra" or "Aporte").Sum(r => r.TotalBrl),
                "BRL", "recorded deposits only", "reported");
            result.Issues.Add("participant_statement_required");
            return result;
        }
        var curves = rows.Where(t => t.Type is "Compra" or "Aporte").Select(t => t.YieldCurve).Distinct().ToArray();
        if (curves.Length != 1 || curves[0] is not { CurveType: "pct_cdi", RateValue: > 0 } curve)
        { result.Issues.Add("contract_required"); return result; }
        result.Add("cdiPct", curve.RateValue, "%", "contract / CDI", "reported");
        if (curve.RateValue > 100) result.Issues.Add("verify_promotional_terms");
        var last = rates.Keys.Where(d => d <= today).DefaultIfEmpty().Max();
        if (last < today.AddDays(-7) || !DateOnly.TryParse(rows[0].Date, out var first) ||
            first < rates.Keys.Min() || rows.Any(t => !DateOnly.TryParse(t.Date, out var d) || d > last) ||
            rates.Keys.Where(d => d >= first && d <= last).Order().Zip(rates.Keys.Where(d => d >= first && d <= last).Order().Skip(1))
                .Any(pair => pair.Second.DayNumber - pair.First.DayNumber > 7))
        { result.Issues.Add("cdi_coverage_incomplete"); return result; }
        DateOnly? firstGap = null;
        var estimate = FixedIncomeYieldEngine.ComputeDetailedAccrual(rows, curve, last, historicalDailyCdiPct: rates, ticker: ticker,
            onWithdrawal: w => { if (w.Unmatched > 0.01) firstGap ??= w.Date; }, bankMarks: bankMarks);
        result.Period = last;
        if (estimate.UnmatchedWithdrawalBrl > 0.01)
        {
            result.Issues.Add("unmatched_withdrawal");
            result.Add("unmatchedWithdrawal", estimate.UnmatchedWithdrawalBrl, "BRL",
                $"Unmatched portion of withdrawals, FIFO. First gap {firstGap:yyyy-MM-dd}", "diagnostic");
        }
        else result.Add("estimatedGrossBalance", estimate.GrossBalanceBrl, "BRL", "FIFO lots, daily CDI", "estimate");
        return result;
    }
}
