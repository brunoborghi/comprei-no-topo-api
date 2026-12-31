using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using System.Text.RegularExpressions;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class MarketEnrichment(FundamentalsWorker worker, FirestoreDbFactory factory, IHttpClientFactory clients,
    IMemoryCache cache, IConfiguration config, ISettings settings, ILogger<MarketEnrichment> logger, OfficialMarketCollector? collector = null) : IConsolidatedMarketReader
{
    Task<ConsolidatedMarket?> IConsolidatedMarketReader.ReadAsync(string ticker, string? category, CancellationToken ct)
        => Find(ticker, category, ct);

    private sealed record Pages(MarketReading[] Readings, string[] Unavailable, DateTimeOffset RetryAt, string[]? Disabled = null);
    private readonly SemaphoreSlim[] locks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1)).ToArray();

    private bool Reads(string ticker, string? category) => Regex.IsMatch(ticker, @"^[A-Z0-9]{4}[0-9]{1,2}$") &&
        category is (null or "FIIs" or "Ações BR") && settings.Bool("flags.fundamentalsEnabled") && factory.IsConfigured;

    /// What goes out: the provider, then the own calculation. The pages are collected only to be compared.
    public async Task<ConsolidatedMarket?> Find(string ticker, string? category, CancellationToken ct)
    {
        if (!Reads(ticker, category)) return null;
        var provided = await worker.Provided(ticker, category, ct);
        category ??= provided?.AssetClass;
        OfficialIndicators? primary = null;
        if (collector != null)
        {
            try
            {
                primary = await collector.Read(ticker, category ?? "Ações BR", ct);
                if (primary == null && category == null) primary = await collector.Read(ticker, "FIIs", ct);
                if (primary != null) primary = WithoutPages(primary);
                category ??= primary?.AssetClass;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Indicators read failed: {Kind}", ex.GetType().Name); }
        }
        if (category == null) return null;
        return Answer(ticker, category, provided?.Reading, primary, DateTimeOffset.UtcNow, config["DISABLED_FUNDAMENTALS"]);
    }

    /// One order for the ticker, the profile and the portfolio. Null without the provider and without a report of the last day.
    internal static ConsolidatedMarket? Answer(string ticker, string category, MarketReading? provided, OfficialIndicators? primary,
        DateTimeOffset now, string? disabled)
    {
        if (provided != null) return ConsolidatedMarket.Merge(category, [provided], [], now, disabled).Prefer(ticker, primary, now);
        if (primary == null || primary.CollectedAt.AddDays(1) <= now) return null;
        return new ConsolidatedMarket(category, primary.CollectedAt, new(null, null, null, null, null, null, null, null),
            primary.Name, primary.IssuerId, primary.Name, "single", [], [], [ConsolidatedMarket.Provider]).Prefer(ticker, primary, now);
    }

    /// The own report completes some indicators with a page. Those stay in the report and out of this answer.
    internal static OfficialIndicators WithoutPages(OfficialIndicators report) => report with
    {
        Source = report.Source.Replace("+Investidor10", "", StringComparison.Ordinal),
        Metrics = report.Metrics.Where(m => !m.Value.Formula.Contains("Investidor10", StringComparison.Ordinal)).ToDictionary(),
        Issues = [.. report.Issues.Where(i => i is not ("provisional_cash_history" or "external_firm_value"))]
    };

    /// The three pages of one ticker, for the job: the identity of the issuer and the values to compare.
    /// One that is turned off comes in Unavailable as "<page>_disabled".
    public async Task<ConsolidatedMarket?> Collect(string ticker, string category, JobPublication publication, CancellationToken ct)
    {
        if (!Reads(ticker, category)) return null;
        var baseline = await worker.Find(ticker, category, ct);
        var fund = category == "FIIs";
        var key = (fund ? "fii-" : "stock-") + ticker;
        var gate = locks[(uint)key.GetHashCode() % locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            var pages = await Load(key, ticker, fund, ct, publication);
            var readings = new List<MarketReading>();
            if (baseline is { } b) readings.Add(new("fundamentus", b.CollectedAt, b.Data));
            readings.AddRange(pages.Readings);
            return readings.Count == 0 ? null : ConsolidatedMarket.Merge(category, readings.ToArray(),
                [.. pages.Unavailable, .. worker.DisabledPages.Select(p => p + "_disabled")], DateTimeOffset.UtcNow, config["DISABLED_FUNDAMENTALS"]);
        }
        finally { gate.Release(); }
    }

    public Task<IReadOnlySet<string>> Complement(JobReservations jobs, IEnumerable<(string Ticker, string Category)> positions, CancellationToken ct) =>
        worker.Complement(jobs, positions, ct);

    public Task<bool> Compare(JobReservations jobs, IReadOnlyCollection<ComparedPair> pairs, IReadOnlyCollection<IssuerSource> issuers, CancellationToken ct) =>
        worker.Compare(jobs, pairs, ct, issuers);

    private async Task<Pages> Load(string key, string ticker, bool fund, CancellationToken ct, JobPublication publication)
    {
        var now = DateTimeOffset.UtcNow;
        string[] all = ["investidor10", "statusinvest"];
        var off = all.Where(s => FundamentalsWorker.Disabled(settings, s)).ToArray();
        var sources = all.Except(off).ToArray();
        var pages = new Pages([], sources, now.AddMinutes(10));
        var doc = factory.GetRequiredDb().Collection("marketFundamentals").Document(key);
        var saved = await doc.GetSnapshotAsync(ct);
        if (saved.Exists && saved.TryGetValue<string>("json", out var json))
            pages = JsonSerializer.Deserialize<Pages>(json) ?? throw new InvalidDataException();
        bool Legacy(MarketReading row) => row.Source == "investidor10" && row.Cash == null && sources.Contains(row.Source);
        // Off in the last collection and on now: its absence is not a failure, so it does not wait for the retry.
        bool Back(string source) => pages.Disabled?.Contains(source) == true;
        if (sources.Length > 0 && !publication.Completed &&
            (!saved.Exists || pages.RetryAt <= now || pages.Readings.Any(Legacy) || sources.Any(Back)))
        {
            async Task<MarketReading?> Fetch(string source)
            {
                var old = pages.Readings.FirstOrDefault(x => x.Source == source);
                if (old == null && saved.Exists && pages.RetryAt > now && !Back(source)) return null;
                if (old != null && !Legacy(old) && old.CollectedAt.AddDays(1) > now) return old;
                if (cache.TryGetValue("blocked:" + source, out _)) return old;
                var path = source == "investidor10"
                    ? $"https://investidor10.com.br/{(fund ? "fiis" : "acoes")}/{ticker.ToLowerInvariant()}/"
                    : $"https://statusinvest.com.br/{(fund ? "fundos-imobiliarios" : "acoes")}/{ticker.ToLowerInvariant()}";
                try
                {
                    using var client = clients.CreateClient("MarketPages");
                    var html = await client.GetStringAsync(path, ct);
                    return MarketPage.Parse(html, ticker, fund, source, now);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests })
                        cache.Store("blocked:" + source, true, TimeSpan.FromHours(6));
                    logger.LogWarning("Market page {Source} {Ticker} unavailable: {Reason}", source, ticker, ex.Message);
                    return old;
                }
            }
            var results = await Task.WhenAll(sources.Select(Fetch));
            var rows = results.OfType<MarketReading>().ToArray();
            var missing = sources.Except(rows.Where(x => x.CollectedAt.AddDays(1) > now).Select(x => x.Source)).ToArray();
            var retry = rows.Where(x => x.CollectedAt.AddDays(1) > now).Select(x => x.CollectedAt.AddDays(1))
                .Append(now.AddHours(missing.Length > 0 ? 6 : 24)).Min();
            pages = new(rows, missing, retry, off.Length > 0 ? off : null);
            var values = new Dictionary<string, object>
            {
                ["ticker"] = ticker,
                ["json"] = JsonSerializer.Serialize(pages),
                ["updatedAt"] = now.UtcDateTime,
                ["assetClass"] = fund ? "FIIs" : "Ações BR"
            };
            await JobDocuments.SaveAsync(saved, values, publication, ct);
        }
        return pages with
        {
            Readings = [.. pages.Readings.Where(r => sources.Contains(r.Source))],
            Unavailable = [.. pages.Unavailable.Intersect(sources)]
        };
    }
}
