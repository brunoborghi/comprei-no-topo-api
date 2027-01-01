using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.Abstractions;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using BrapiUse = CompreiNoTopo.Application.DTOs.BrapiUse;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class FundamentalsWorker(FirestoreDbFactory factory, IHttpClientFactory clients,
    IConfiguration config, ISettings settings, ILogger<FundamentalsWorker> logger, BrapiClient? brapi = null)
{
    private sealed record Snapshot(DateTimeOffset CollectedAt, Dictionary<string, FundamentusRow> Rows);
    private sealed class Table(string page)
    {
        public string Page => page;
        public readonly SemaphoreSlim Gate = new(1);
        public volatile Snapshot? Current;
        public DateTimeOffset NextCheck;
    }

    private sealed record Screened(DateTimeOffset CollectedAt, Dictionary<string, BrapiIndicatorRow> Rows);
    private sealed record Complements(Dictionary<string, BrapiComplement> Rows);
    private sealed class Kept<T>(string name) where T : class
    {
        public string Name => name;
        public readonly SemaphoreSlim Gate = new(1);
        public volatile T? Current;
        public DateTimeOffset NextCheck;
    }

    // Every filing is of a quarter, so the last answer about a ticker is good for days.
    private static readonly TimeSpan ComplementLife = TimeSpan.FromDays(7);
    private const int PageSize = 200, MaxPages = 25;

    private readonly Kept<Screened> brapiStocks = new("brapi-stocks");
    private readonly Kept<Screened> brapiFunds = new("brapi-fiis");
    private readonly Kept<Complements> complements = new("brapi-complements");
    private readonly Table stocks = new("resultado");
    private readonly Table funds = new("fii_resultado");

    private const string ScrapedTable = "fundamentus";

    /// One of the scraped pages turned off in DISABLED_MARKET_ADAPTERS: neither asked for nor read from what is stored.
    internal static bool Disabled(ISettings settings, string page) => settings.List("market.disabledAdapters").Contains(page);

    /// The pages that exist. What another one left in the store is not read.
    internal static readonly string[] ScrapedPages = [ScrapedTable, MarketPage.Source];

    internal string[] DisabledPages => [.. ScrapedPages.Where(p => Disabled(settings, p))];

    public async Task<bool> Collect(JobReservations jobs, CancellationToken ct)
    {
        if (!settings.Bool("flags.fundamentalsEnabled") || !factory.IsConfigured) return false;
        var available = true;
        if (brapi != null)
            foreach (var kept in new[] { brapiStocks, brapiFunds })
                available &= await Provider(jobs, kept, ct);
        // Without a run of the job: turning it on again does not wait for the next window.
        var scraped = !Disabled(settings, ScrapedTable);
        if (DisabledPages is { Length: > 0 } off) logger.LogInformation("Scraped pages disabled: {Pages}", string.Join(',', off));
        foreach (var table in scraped ? new[] { stocks, funds } : [])
        {
            var period = Period(DateTimeOffset.UtcNow);
            available &= await jobs.RunAsync("table/" + table.Page, period.ToString(), TimeSpan.FromSeconds(25),
                (lease, token) => Refresh(table, token, lease.Step(table.Page)), ok => ok, ct);
        }
        var pairs = new List<ComparedPair>();
        foreach (var (table, kept) in new[] { (stocks, brapiStocks), (funds, brapiFunds) })
            if (scraped && table.Current is { } page && kept.Current is { } market)
                foreach (var (ticker, row) in page.Rows)
                    if (Reading(ticker, market) is { } reading)
                        pairs.AddRange(ComparisonDays.Pairs(ticker, reading, new("fundamentus", page.CollectedAt, row)));
        return await Compare(jobs, pairs, ct) && available;
    }

    private static long Period(DateTimeOffset at) => at.ToUnixTimeSeconds() / 21600;

    /// The whole market of one screener. A failure is told by the job and leaves the last collection where it is.
    private async Task<bool> Provider(JobReservations jobs, Kept<Screened> kept, CancellationToken ct)
    {
        try
        {
            return await jobs.RunAsync("table/" + kept.Name, Period(DateTimeOffset.UtcNow).ToString(), TimeSpan.FromSeconds(50),
                async (lease, token) =>
                {
                    await kept.Gate.WaitAsync(token);
                    try
                    {
                        var saved = await Load(kept, token);
                        var now = DateTimeOffset.UtcNow;
                        var (rows, pages) = kept == brapiStocks
                            ? await Pages<BrapiScreenedStock>(brapi!.ScreenStocksAsync, BrapiIndicators.Row, token)
                            : await Pages<BrapiScreenedFund>(brapi!.ScreenFundsAsync, BrapiIndicators.Row, token);
                        if (rows.Count < Math.Max(50, (kept.Current?.Rows.Count ?? 0) * 0.8))
                            throw new InvalidDataException("Incomplete screener");
                        await Save(kept, saved, new(now, rows), rows.Count, lease.Step(kept.Name), token);
                        logger.LogInformation("Brapi {Page} verified {Count} rows in {Requests} requests", kept.Name, rows.Count, pages);
                        return true;
                    }
                    finally { kept.Gate.Release(); }
                }, ok => ok, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Brapi refresh failed for {Page}", kept.Name);
            return false;
        }
    }

    /// By symbol: by any indicator a row could move between two pages.
    private static async Task<(Dictionary<string, BrapiIndicatorRow> Rows, int Pages)> Pages<T>(
        Func<BrapiScreen, CancellationToken, Task<BrapiReply<BrapiScreenPage<T>>>> ask,
        Func<T, (string Ticker, BrapiIndicatorRow Row)?> read, CancellationToken ct)
    {
        var rows = new Dictionary<string, BrapiIndicatorRow>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages; page++)
        {
            var reply = await ask(new(null, null, "symbol", false, page, PageSize, new Dictionary<string, double>()), ct);
            if (reply is not { Answered: true, Value: { } value })
                throw new InvalidDataException($"Screener page {page}: {reply.Outcome} {reply.Status}");
            foreach (var item in value.Results)
                if (read(item) is { } kept) rows[kept.Ticker] = kept.Row;
            if (!value.Pagination.HasNextPage) return (rows, page);
        }
        throw new InvalidDataException("Screener with too many pages");
    }

    /// ROIC and vacancy, in batches, once in each window. Returns the tickers whose batch failed.
    public async Task<IReadOnlySet<string>> Complement(JobReservations jobs, IEnumerable<(string Ticker, string Category)> positions, CancellationToken ct)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        // The table already told that there is no key.
        if (brapi is not { Configured: true } || !settings.Bool("flags.fundamentalsEnabled") || !factory.IsConfigured) return none;
        var wanted = none;
        try
        {
            await Peek(complements, ct);
            await Peek(brapiStocks, ct);
            await Peek(brapiFunds, ct);
            var window = Period(DateTimeOffset.UtcNow);
            // Only what the screener has: one ticker of another route makes the provider refuse the whole batch.
            bool Known(string ticker, string category) => category switch
            {
                "Ações BR" => brapiStocks.Current?.Rows.ContainsKey(ticker) == true,
                "FIIs" => brapiFunds.Current?.Rows.ContainsKey(ticker) == true,
                _ => false
            };
            var missing = positions.Where(p => Known(p.Ticker, p.Category) &&
                (complements.Current?.Rows.GetValueOrDefault(p.Ticker) is not { } known || Period(known.CollectedAt) != window))
                .Distinct().OrderBy(p => p.Ticker, StringComparer.Ordinal).ToList();
            foreach (var (category, use) in new[] { ("Ações BR", BrapiUse.Profile), ("FIIs", BrapiUse.Detail) })
                if (missing.Any(p => p.Category == category) && brapi.Budget.Closed(use))
                {
                    // Held back by the budget, which is not a failure. The last answer still serves for its days.
                    logger.LogWarning("Brapi complement of {Category} held by the budget", category);
                    missing.RemoveAll(p => p.Category == category);
                }
            if (missing.Count == 0) return none;
            wanted = missing.Select(p => p.Ticker).ToHashSet(StringComparer.Ordinal);
            var failed = await jobs.RunAsync("fundamentals/brapi/" + JobLease.Digest(string.Join(',', missing)), window.ToString(),
                TimeSpan.FromSeconds(45), (lease, token) => Complement(missing, lease, token), left => left.Length == 0, ct);
            return failed.ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Brapi complement failed: {Kind}", ex.GetType().Name);
            return wanted;
        }
    }

    private async Task<string[]> Complement(IReadOnlyCollection<(string Ticker, string Category)> missing, JobLease lease, CancellationToken ct)
    {
        await complements.Gate.WaitAsync(ct);
        try
        {
            var saved = await Load(complements, ct);
            var now = DateTimeOffset.UtcNow;
            string[] Of(string category) => [.. missing.Where(p => p.Category == category).Select(p => p.Ticker)];
            var returns = brapi!.FinancialDataAsync(Of("Ações BR"), ct);
            var buildings = brapi.FiiPropertiesAsync(Of("FIIs"), ct);
            var known = complements.Current?.Rows ?? [];
            // The company behind a share does not change: one request for each in the life of the complement.
            string[] due = [.. Of("Ações BR").Where(t => known.GetValueOrDefault(t)?.CnpjAt is not { } at || at.Add(ComplementLife) <= now)];
            var companies = brapi.ProfilesAsync(due, ct);
            await Task.WhenAll(returns, buildings, companies);
            var (shares, funds, issuers) = (await returns, await buildings, await companies);
            // Asked again in the next window. The indicators do not depend on it.
            if (issuers.Failed.Count > 0) logger.LogWarning("Brapi issuer refused for {Count} positions", issuers.Failed.Count);
            var named = issuers.Rows.ToLookup(r => r.RequestedSymbol, r => r.Data?.Cnpj);
            var asked = due.Except(issuers.Failed).ToHashSet(StringComparer.Ordinal);
            string[] failed = [.. shares.Failed, .. funds.Failed];
            if (failed.Length > 0) logger.LogWarning("Brapi complement refused for {Count} positions", failed.Length);
            var roic = shares.Rows.ToLookup(r => r.RequestedSymbol, r => r.Data?.ReturnOnInvestedCapital);
            var vacancy = funds.Rows.ToLookup(r => r.Symbol ?? "", r => r.Summary?.VacancyRate);
            var rows = known.Where(r => r.Value.CollectedAt.Add(ComplementLife) > now).ToDictionary();
            // Asked and not known by the provider is an answer: the indicator is absent.
            foreach (var (ticker, _) in missing.Where(p => !failed.Contains(p.Ticker)))
                rows[ticker] = new(now, BrapiIndicators.Pct(roic[ticker].FirstOrDefault()), BrapiIndicators.Pct(vacancy[ticker].FirstOrDefault()),
                    asked.Contains(ticker) ? BrapiIndicators.Issuer(named[ticker].FirstOrDefault()) : known.GetValueOrDefault(ticker)?.Cnpj,
                    asked.Contains(ticker) ? now : known.GetValueOrDefault(ticker)?.CnpjAt);
            if (failed.Length < missing.Count)
                await Save(complements, saved, new(rows), rows.Count, lease.Step(complements.Name), ct);
            return failed;
        }
        finally { complements.Gate.Release(); }
    }

    /// Never what was scraped. Null when the provider does not have the ticker.
    public async Task<(MarketReading Reading, string AssetClass)?> Provided(string ticker, string? assetClass, CancellationToken ct)
    {
        if (!settings.Bool("flags.fundamentalsEnabled") || !factory.IsConfigured) return null;
        foreach (var kept in new[] { brapiStocks, brapiFunds })
        {
            var category = kept == brapiStocks ? "Ações BR" : "FIIs";
            if (assetClass != null && category != assetClass) continue;
            await Peek(kept, ct);
            if (kept.Current?.Rows.ContainsKey(ticker) != true) continue;
            await Peek(complements, ct);
            if (Reading(ticker, kept.Current) is { } reading) return (reading, category);
        }
        return null;
    }

    /// Why Provided had nothing, from what it has just read: the collection is not there, or it does not have the ticker.
    public string Missing(string assetClass) => (assetClass == "FIIs" ? brapiFunds : brapiStocks).Current == null
        ? ConsolidatedMarket.NotCollected : ConsolidatedMarket.NotListed;

    private MarketReading? Reading(string ticker, Screened market)
    {
        if (!market.Rows.TryGetValue(ticker, out var row)) return null;
        var more = complements.Current?.Rows.GetValueOrDefault(ticker);
        if (more != null && more.CollectedAt.Add(ComplementLife) <= DateTimeOffset.UtcNow) more = null;
        return new(ConsolidatedMarket.Provider, market.CollectedAt,
            (row.Values with { RoicPct = more?.RoicPct, VacancyPct = more?.VacancyPct }).Withhold(ticker), row.Name, row.Cnpj ?? more?.Cnpj);
    }

    /// The report is market data. It is kept by the day the page was read, and never by whose position it is.
    public async Task<bool> Compare(JobReservations jobs, IReadOnlyCollection<ComparedPair> pairs, CancellationToken ct,
        IReadOnlyCollection<IssuerSource>? issuers = null)
    {
        issuers ??= [];
        if (pairs.Count == 0 && issuers.Count == 0) return true;
        try
        {
            var tickers = JobLease.Digest(string.Join(',', pairs.Select(p => $"{p.Source}/{p.Ticker}/{p.Indicator}")
                .Concat(issuers.Select(i => "issuer/" + i.Ticker)).Order(StringComparer.Ordinal)));
            return await jobs.RunAsync("fundamentals/compare/" + tickers, Period(DateTimeOffset.UtcNow).ToString(), TimeSpan.FromSeconds(30),
                async (lease, token) =>
                {
                    await ComparisonDays.Save(factory.GetRequiredDb(), pairs, issuers, lease, token);
                    return true;
                }, ok => ok, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Comparison of the indicators not recorded: {Kind}", ex.GetType().Name);
            return false;
        }
    }

    /// For a reader: every half hour, and what it already has when the store does not answer.
    private async Task Peek<T>(Kept<T> kept, CancellationToken ct) where T : class
    {
        await kept.Gate.WaitAsync(ct);
        try
        {
            if (kept.NextCheck > DateTimeOffset.UtcNow) return;
            kept.NextCheck = DateTimeOffset.UtcNow.AddMinutes(1);
            await Load(kept, ct);
            kept.NextCheck = DateTimeOffset.UtcNow.AddMinutes(30);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Stored indicators unavailable for {Page}: {Kind}", kept.Name, ex.GetType().Name);
        }
        finally { kept.Gate.Release(); }
    }

    private async Task<DocumentSnapshot> Load<T>(Kept<T> kept, CancellationToken ct) where T : class
    {
        var saved = await factory.GetRequiredDb().Collection("marketFundamentals").Document(kept.Name).GetSnapshotAsync(ct);
        if (saved.Exists && saved.TryGetValue<string>("json", out var json)) kept.Current = JsonSerializer.Deserialize<T>(json);
        return saved;
    }

    private static async Task Save<T>(Kept<T> kept, DocumentSnapshot saved, T next, int count, JobPublication publication, CancellationToken ct)
        where T : class
    {
        await JobDocuments.SaveAsync(saved, new()
        {
            ["json"] = JsonSerializer.Serialize(next),
            ["source"] = ConsolidatedMarket.Provider,
            ["collectedAt"] = DateTime.UtcNow,
            ["count"] = count
        }, publication, ct);
        if (publication.Lease.Rehearsal) return;
        kept.Current = next;
        kept.NextCheck = DateTimeOffset.UtcNow.AddMinutes(30);
    }

    public async Task<(FundamentusRow Data, DateTimeOffset CollectedAt, string AssetClass)?> Find(
        string ticker, string? assetClass, CancellationToken ct)
    {
        if (Disabled(settings, ScrapedTable)) return null;
        foreach (var table in new[] { stocks, funds })
        {
            var category = table == stocks ? "Ações BR" : "FIIs";
            if (assetClass != null && category != assetClass) continue;
            await Refresh(table, ct);
            var snapshot = table.Current;
            if (snapshot != null && snapshot.Rows.TryGetValue(ticker, out var row))
                return (row.Filter(config["DISABLED_FUNDAMENTALS"]), snapshot.CollectedAt, category);
        }
        return null;
    }

    private async Task<bool> Refresh(Table table, CancellationToken ct, JobPublication? publication = null)
    {
        if (!settings.Bool("flags.fundamentalsEnabled") || !factory.IsConfigured) return false;
        await table.Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (publication == null && table.NextCheck > now) return true;
            table.NextCheck = now.AddMinutes(30);
            var doc = factory.GetRequiredDb().Collection("marketFundamentals").Document(table.Page);
            var saved = await doc.GetSnapshotAsync(ct);
            if (saved.Exists && saved.TryGetValue<string>("json", out var json))
                table.Current = JsonSerializer.Deserialize<Snapshot>(json);
            if (table.Current is { } previous && previous.CollectedAt.AddDays(1) > now)
            {
                table.NextCheck = previous.CollectedAt.AddDays(1);
                return true;
            }
            if (publication == null || publication.Completed) return true;

            using var client = clients.CreateClient("Fundamentus");
            var bytes = await client.GetByteArrayAsync($"https://www.fundamentus.com.br/{table.Page}.php", ct);
            var html = Encoding.UTF8.GetString(bytes);
            if (html.Contains('\uFFFD')) html = Encoding.Latin1.GetString(bytes);
            var rows = FundamentusTable.Parse(html, table == funds);
            if (rows.Count < Math.Max(50, (table.Current?.Rows.Count ?? 0) * 0.8))
                throw new InvalidDataException("Incomplete Fundamentus table");
            var next = new Snapshot(now, rows);
            var data = new Dictionary<string, object>
            {
                ["json"] = JsonSerializer.Serialize(next),
                ["source"] = "fundamentus",
                ["collectedAt"] = now.UtcDateTime,
                ["count"] = rows.Count
            };
            await JobDocuments.SaveAsync(saved, data, publication, ct);
            if (!publication.Lease.Rehearsal)
            {
                table.Current = next;
                table.NextCheck = now.AddDays(1);
            }
            logger.LogInformation("Fundamentus {Page} verified {Count} rows", table.Page, rows.Count);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not JobUnavailableException)
        {
            logger.LogWarning(ex, "Fundamentus refresh failed for {Page}", table.Page);
            return false;
        }
        finally { table.Gate.Release(); }
    }
}
