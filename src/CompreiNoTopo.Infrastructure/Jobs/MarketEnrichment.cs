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
    IMemoryCache cache, IConfiguration config, ILogger<MarketEnrichment> logger, OfficialMarketCollector? collector = null) : IConsolidatedMarketReader
{
    Task<ConsolidatedMarket?> IConsolidatedMarketReader.ReadAsync(string ticker, string? category, CancellationToken ct)
        => Find(ticker, category, ct);

    private sealed record Pages(MarketReading[] Readings, string[] Unavailable, DateTimeOffset RetryAt);
    private readonly SemaphoreSlim[] locks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1)).ToArray();

    public async Task<ConsolidatedMarket?> Find(string ticker, string? category, CancellationToken ct,
        JobPublication? publication = null)
    {
        if (!Regex.IsMatch(ticker, @"^[A-Z0-9]{4}[0-9]{1,2}$") ||
            category is not (null or "FIIs" or "Ações BR") || !config.GetValue("Fundamentals:Enabled", true) ||
            !factory.IsConfigured) return null;
        var baseline = await worker.Find(ticker, category, ct);
        category ??= baseline?.AssetClass;
        OfficialIndicators? primary = null;
        if (collector != null)
        {
            try
            {
                primary = await collector.Read(ticker, category ?? "Ações BR", ct);
                if (primary == null && category == null) primary = await collector.Read(ticker, "FIIs", ct);
                category ??= primary?.AssetClass;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Indicators read failed: {Kind}", ex.GetType().Name); }
        }
        if (category == null) return null;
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
            var now = DateTimeOffset.UtcNow;
            if (readings.Count == 0)
            {
                if (primary == null || primary.CollectedAt.AddDays(1) <= now) return null;
                return new ConsolidatedMarket(category, primary.CollectedAt, new(null, null, null, null, null, null, null, null),
                    primary.Name, primary.IssuerId, primary.Name, "single", [], [], pages.Unavailable).Prefer(ticker, primary, now);
            }
            return ConsolidatedMarket.Merge(category, readings.ToArray(), pages.Unavailable, now,
                config["DISABLED_FUNDAMENTALS"]).Prefer(ticker, primary, now);
        }
        finally { gate.Release(); }
    }

    private async Task<Pages> Load(string key, string ticker, bool fund, CancellationToken ct, JobPublication? publication)
    {
        var now = DateTimeOffset.UtcNow;
        var sources = new[] { "investidor10", "statusinvest" };
        if (publication == null && cache.TryGetValue<Pages>(key, out var cached) && cached != null) return cached;
        var pages = new Pages([], sources, now.AddMinutes(10));
        try
        {
            var doc = factory.GetRequiredDb().Collection("marketFundamentals").Document(key);
            var saved = await doc.GetSnapshotAsync(ct);
            if (saved.Exists && saved.TryGetValue<string>("json", out var json))
                pages = JsonSerializer.Deserialize<Pages>(json) ?? throw new InvalidDataException();
            bool Legacy(MarketReading row) => row.Source == "investidor10" && row.Cash == null;
            if (publication is { Completed: false } && (!saved.Exists || pages.RetryAt <= now || pages.Readings.Any(Legacy)))
            {
                async Task<MarketReading?> Fetch(string source)
                {
                    var old = pages.Readings.FirstOrDefault(x => x.Source == source);
                    if (old == null && saved.Exists && pages.RetryAt > now) return null;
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
                pages = new(rows, missing, retry);
                var values = new Dictionary<string, object>
                {
                    ["ticker"] = ticker,
                    ["json"] = JsonSerializer.Serialize(pages),
                    ["updatedAt"] = now.UtcDateTime,
                    ["assetClass"] = fund ? "FIIs" : "Ações BR"
                };
                await JobDocuments.SaveAsync(saved, values, publication, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not JobUnavailableException)
        {
            if (publication != null) throw;
            logger.LogWarning(ex, "Market enrichment storage failed for {Ticker}", ticker);
            pages = pages with { RetryAt = now.AddMinutes(10) };
        }
        if (publication?.Lease.Rehearsal == true) return pages;
        return cache.Store(key, pages, pages.RetryAt <= now ? now.AddMinutes(5) : pages.RetryAt);
    }
}
