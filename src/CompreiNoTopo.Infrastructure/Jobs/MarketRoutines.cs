using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.UseCases.Portfolio;
using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class MarketRoutines(JobReservations jobs, IConfiguration config, IPortfolioReader portfolios,
    ITreasuryPriceProvider treasuryProvider, B3OfficialMarketDataService b3Service, CvmFiiDividendsService cvmFiiService,
    MarketProxyService marketProxy, IOfficialDividendCacheSyncService dividendSync, ISharedMarketRepository sharedRepo,
    FirestoreDbFactory firestoreFactory, DadosDeMercadoService ddm, PortfolioMaintenanceWorker maintenance,
    FundamentalsWorker tables, PortfolioFundamentalsWorker positions, ILogger<MarketRoutines> logger,
    PortfolioReleases releases, TimeProvider? clock = null, IProductEvents? events = null) : IMarketRoutines
{
    private static long Period => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 21600;

    private async Task<T> Measured<T>(ServerJob job, Func<JobRound, Task<T>> routine)
    {
        var round = new JobRound(job, jobs, events);
        try { return await round.RunAsync(() => routine(round)); }
        finally { await round.TellAsync(); }
    }

    public Task<RoutineOutcome> Flow(CancellationToken ct) => Measured(ServerJob.SyncInvestorFlow, _ => FlowAsync(ct));

    private Task<RoutineOutcome> FlowAsync(CancellationToken ct)
    {
        if (config.GetValue<bool>("Market:PauseOfficialPublication"))
            return Task.FromResult(RoutineOutcome.Of(new { synced = false, reason = "publication_paused" }, 503));
        return jobs.RunAsync("investor-flow", Period.ToString(), TimeSpan.FromSeconds(220), async (lease, token) =>
        {
            var history = await ddm.SyncInvestorFlowAsync(token, lease.Step("history"));
            var synced = !history.Retained && DateOnly.TryParseExact(history.Latest, "yyyy-MM-dd", out var day)
                && day >= DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-7);
            return RoutineOutcome.Of(new
            {
                synced,
                history.Latest,
                count = history.Sessions.Count,
                source = history.Sessions.LastOrDefault()?.Source,
                history.UpdatedAt,
                history.Retained
            }, synced ? 200 : 503);
        }, result => result.Completed, ct);
    }

    public async Task<FundamentalsSyncResponse?> Fundamentals(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(275));
        var token = deadline.Token;
        await maintenance.Sweep(token);
        // The maintenance and the portfolios have their own events. This one is of the tables of the market.
        var verified = await Measured(ServerJob.SyncFundamentals, async round =>
        {
            var whole = await tables.Collect(jobs, token);
            if (!whole) round.Incomplete();
            return whole;
        });
        var result = await positions.Sweep(token);
        if (!verified) logger.LogWarning("Tabelas de fundamentos pendentes.");
        return verified && result is { } batch ? new FundamentalsSyncResponse(batch.Total, batch.Missing, tables.DisabledPages) : null;
    }

    public Task<RoutineOutcome> Official(SyncOfficialMarketDataRequest? body, CancellationToken ct) =>
        Measured(ServerJob.SyncOfficial, round => OfficialAsync(body, round, ct));

    private async Task<RoutineOutcome> OfficialAsync(SyncOfficialMarketDataRequest? body, JobRound round, CancellationToken ct)
    {
        var syncPtax = body?.SyncPtax ?? true;
        var syncCotahist = body?.SyncCotahist ?? true;
        var syncDividends = body?.SyncDividends ?? true;
        var syncCvmFii = body?.SyncCvmFii ?? true;
        var syncUsCloses = body?.SyncUsCloses ?? true;
        var includePortfolioTickers = body?.IncludePortfolioTickers ?? (body?.Tickers is null or { Count: 0 });

        var today = DateOnly.FromDateTime((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var currentYear = today.Year;
        var requested = body?.Years is { Count: > 0 };
        var years = (requested ? body!.Years! : OfficialYears.Default(today))
            .Where(y => y >= 2015 && y <= currentYear)
            .Distinct()
            .OrderBy(y => y)
            .ToList();
        var cotahistYears = requested ? years : years.Where(y => OfficialYears.ReadsCotahist(y, today)).ToList();

        if (config.GetValue<bool>("Market:PauseOfficialPublication"))
            return RoutineOutcome.Of(new { synced = false, pending = new[] { "publication_paused" } }, 503);
        if (years.Count == 0 || body?.Years?.Any(y => y < 2015 || y > currentYear) == true)
            return RoutineOutcome.Of(new { error = "Ano inválido." }, 400);
        var tickerSet = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var raw in body?.Tickers ?? []) tickerSet.Add(OfficialSeries.Symbol(raw ?? ""));
        }
        catch (InvalidDataException) { return RoutineOutcome.Of(new { error = "Símbolo inválido." }, 400); }
        if (includePortfolioTickers)
        {
            try
            {
                var scope = (config["Market:OfficialOwners"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                tickerSet.UnionWith(await OfficialSeries.Discover(portfolios, scope, ct, releases));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                round.Failed(ex);
                return RoutineOutcome.Of(new { synced = false, pending = new[] { "discovery" } }, 503);
            }
        }
        var tickers = tickerSet.Order(StringComparer.Ordinal).ToList();
        if (tickers.Count > 250 || years.Count > 20) return RoutineOutcome.Of(new { error = "Lote excedido." }, 400);
        if (syncCotahist || syncCvmFii || syncDividends || syncUsCloses)
        {
            if (tickers.Count == 0 || !sharedRepo.IsConfigured)
                return RoutineOutcome.Of(new { synced = false, pending = new[] { "universe_or_storage" } }, 503);
        }

        var version = JsonSerializer.Serialize(new
        {
            period = Period,
            years,
            tickers,
            syncCotahist,
            syncDividends,
            syncPtax,
            syncCvmFii,
            syncUsCloses
        });
        return await jobs.RunAsync("official", version, TimeSpan.FromSeconds(400), Collect, result => result.Completed, ct);

        async Task<RoutineOutcome> Collect(JobLease lease, CancellationToken ct)
        {
            var started = DateTimeOffset.UtcNow;
            var pending = new System.Collections.Concurrent.ConcurrentBag<string>();
            var partitions = new List<object>();
            var filterSet = tickerSet;
            var ptaxMonthsCount = 0;
            if (syncPtax)
            {
                var ptax = await treasuryProvider.GetHistoricalMonthlyPtaxUsdBrlAsync(ct);
                ptaxMonthsCount = ptax.Count;
                foreach (var y in years)
                {
                    var expected = y == currentYear ? today.Month - 1 : 12;
                    var gaps = Enumerable.Range(1, expected).Where(m => !ptax.TryGetValue($"{y:D4}-{m:D2}", out var p) || p <= 0).ToArray();
                    if (ptax.Count == 0 || gaps.Length > 0) pending.Add($"sgs1/{y}");
                    partitions.Add(new { source = "sgs1", year = y, gaps });
                }
            }

            var published = new HashSet<string>();
            if (syncCotahist)
            {
                var domestic = tickerSet.Where(MarketProxyService.IsBrazilianExchangeTicker).ToHashSet();
                foreach (var year in cotahistYears)
                {
                    if (domestic.Count == 0) break;
                    var waiting = domestic.Where(t => !lease.Step($"cotahist/{t}/{year}").Completed).ToHashSet();
                    published.UnionWith(domestic.Except(waiting));
                    var downloadStarted = DateTimeOffset.UtcNow;
                    Dictionary<string, Dictionary<string, double>> rows = [];
                    try
                    {
                        if (waiting.Count > 0) rows = await b3Service.FetchCotahistYearAsync(year, waiting, ct);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        if (OfficialYears.CotahistMayBeMissing(year, today))
                        {
                            partitions.Add(new { source = "cotahist", year, status = "not_published" });
                            continue;
                        }
                    }
                    var changed = 0;
                    var accepted = domestic.Count - waiting.Count;
                    foreach (var (ticker, months) in rows)
                    {
                        try
                        {
                            changed += await OfficialSeries.Publish(firestoreFactory.GetRequiredDb(), ticker, "b3.raw", months, downloadStarted, ct,
                                lease.Step($"cotahist/{ticker}/{year}"));
                            published.Add(ticker);
                            accepted++;
                        }
                        catch when (!ct.IsCancellationRequested) { /* gap counted below */ }
                    }
                    var gaps = domestic.Count - accepted;
                    if (gaps > 0) pending.Add($"cotahist/{year}");
                    partitions.Add(new { source = "cotahist", year, accepted, changed, gaps, partialYear = year == currentYear });
                }
            }
            var cotahistTickersSynced = published.Count;
            // After the official file, whose series the monthly closes are stored beside. A gap is told and does not
            // fail the routine: what depends on these closes still has the older source.
            if (syncCotahist && await marketProxy.CollectDailyClosesAsync(tickers, ct) is { } daily)
            {
                partitions.Add(new { source = "brapi.dailyCloses", tickers = daily.Tickers, updated = daily.Updated, gaps = daily.Gaps, issues = daily.Issues });
                if (daily.Gaps > 0) logger.LogWarning("Fechamentos diários da Brapi incompletos na coleta oficial. {Gaps} {Tickers}", daily.Gaps, daily.Tickers);
            }

            var dividendsTickersSynced = 0;
            if (syncDividends && tickers.Count > 0)
            {
                // B3 comes next whatever came of this, and only what none of them answered is pending.
                if (await marketProxy.CollectBrapiDividendsAsync(tickers, ct) is { } brapi)
                {
                    partitions.Add(new { source = "brapi.dividends", tickers = brapi.Tickers, gaps = brapi.Gaps, notCovered = brapi.NotCovered, empty = brapi.Empty, issues = brapi.Issues });
                    if (brapi.Issues.Count > 0)
                        logger.LogWarning("Proventos da Brapi incompletos na coleta oficial. {Gaps} {NotCovered} {Empty} {Tickers} {Issues}",
                            brapi.Gaps, brapi.NotCovered, brapi.Empty, brapi.Tickers, string.Join(',', brapi.Issues));
                }
                var refusals = new System.Collections.Concurrent.ConcurrentBag<string>();
                using var sem = new SemaphoreSlim(2);
                var divTasks = tickers.Select(async ticker =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var synced = await dividendSync.SyncTickerAsync(ticker, ct, lease.Step("dividends/" + ticker), refusals.Add);
                        if (synced) Interlocked.Increment(ref dividendsTickersSynced);
                        else pending.Add("dividends");
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning("Publicação de proventos falhou. {Kind}", ex.GetType().Name);
                        pending.Add("dividends");
                    }
                    finally
                    {
                        sem.Release();
                    }
                });
                await Task.WhenAll(divTasks);
                // Beside the step of brapi, and not in pending: that is only for what no source answered.
                if (!refusals.IsEmpty)
                    partitions.Add(new
                    {
                        source = "b3.dividends",
                        tickers = tickers.Count(MarketProxyService.IsBrazilianExchangeTicker),
                        refused = refusals.Count,
                        issues = refusals.Distinct().Order(StringComparer.Ordinal).ToArray()
                    });
            }

            var cvmFiiTickersSynced = 0;
            if (syncCvmFii && sharedRepo.IsConfigured && tickers.Any(B3OfficialMarketDataService.IsFiiTicker))
            {
                var cvmMergedByTicker = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
                foreach (var year in years)
                {
                    Dictionary<string, List<ServerCorporateEvent>> yearDivs;
                    try { yearDivs = await cvmFiiService.FetchYearFiiDividendsAsync(year, filterSet, ct, throwOnError: true); }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound && OfficialYears.CvmMayBeMissing(year, today))
                    {
                        partitions.Add(new { source = "cvm", year, status = "not_published" });
                        continue;
                    }
                    catch when (!ct.IsCancellationRequested) { pending.Add($"cvm/{year}"); continue; }
                    if (yearDivs.Count == 0)
                    {
                        if (OfficialYears.CvmMayBeMissing(year, today)) partitions.Add(new { source = "cvm", year, status = "no_reports" });
                        else pending.Add($"cvm/{year}");
                    }
                    foreach (var (ticker, evs) in yearDivs)
                    {
                        if (!cvmMergedByTicker.TryGetValue(ticker, out var acc))
                        {
                            acc = [];
                            cvmMergedByTicker[ticker] = acc;
                        }
                        acc.AddRange(evs);
                    }
                }

                foreach (var (ticker, cvmEvents) in cvmMergedByTicker)
                {
                    try
                    {
                        if (lease.Step("cvm/" + ticker).Completed)
                        {
                            cvmFiiTickersSynced++;
                            continue;
                        }
                        if (await dividendSync.HasAdminChoiceAsync(ticker, ct))
                        {
                            continue;
                        }

                        var baseline = await sharedRepo.ReadDividendBaseAsync(ticker, ct);
                        if (!string.IsNullOrWhiteSpace(baseline?.ChosenSource)) continue;
                        var existing = baseline?.Events ?? [];
                        // Keep non-CVM events intact, and only add CVM dividend for months that do NOT already have a dividend
                        var nonCvm = existing.Where(e => !e.Source.Equals("cvm", StringComparison.OrdinalIgnoreCase)).ToList();
                        var coveredMonths = nonCvm
                            .Where(e => e.Kind is "dividend" or "jcp" && e.ExDate.Length >= 7)
                            .Select(e => e.ExDate[..7])
                            .ToHashSet(StringComparer.Ordinal);

                        var replaced = cvmEvents.Select(e => e.ExDate[..7]).ToHashSet();
                        var mergedList = existing.Where(e => e.Source != "cvm" || !replaced.Contains(e.ExDate[..7])).ToList();
                        foreach (var e in cvmEvents)
                        {
                            var ym = e.ExDate.Length >= 7 ? e.ExDate[..7] : e.ExDate;
                            if (!coveredMonths.Contains(ym))
                            {
                                mergedList.Add(e);
                                coveredMonths.Add(ym);
                            }
                        }

                        var ordered = MarketProxyService.CanonicalizeServerEvents(
                            ticker,
                            mergedList.OrderBy(e => e.ExDate, StringComparer.Ordinal).ToList());
                        if (ordered.Count > OfficialDividendCacheSyncService.HistoryCap) { pending.Add("cvm/event_cap"); continue; }
                        if (!existing.SequenceEqual(ordered))
                        {
                            await sharedRepo.PublishOfficialEventsAsync(ticker, ordered, baseline?.Revision, null, ct, lease.Step("cvm/" + ticker));
                            marketProxy.InvalidateCorporateEventsMemoryCache(ticker);
                        }
                        cvmFiiTickersSynced++;
                    }
                    catch when (!ct.IsCancellationRequested) { pending.Add("cvm/publication"); }
                }
            }

            var usClosesTickersSynced = 0;
            if (syncUsCloses && sharedRepo.IsConfigured && tickers.Count > 0)
            {
                var nonB3Tickers = tickers.Where(t => !MarketProxyService.IsBrazilianExchangeTicker(t)).ToList();
                using var usSem = new SemaphoreSlim(2);
                var usTasks = nonB3Tickers.Select(async ticker =>
                {
                    await usSem.WaitAsync(ct);
                    try
                    {
                        if (lease.Step("yahoo/" + ticker).Completed)
                        {
                            Interlocked.Increment(ref usClosesTickersSynced);
                            return;
                        }
                        var candles = await marketProxy.GetCandlesAsync(ticker, "10y", "1mo", ct);
                        if (candles is { Bars.Count: > 0 })
                        {
                            var monthly = new Dictionary<string, double>(StringComparer.Ordinal);
                            foreach (var bar in candles.Bars)
                            {
                                if (bar.Close <= 0) continue;
                                var dt = DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime;
                                monthly[$"{dt.Year:D4}-{dt.Month:D2}"] = Math.Round(bar.Close, 4);
                            }
                            if (monthly.Count > 0)
                            {
                                await OfficialSeries.Publish(firestoreFactory.GetRequiredDb(), ticker, "yahoo.monthly", monthly, started, ct, lease.Step("yahoo/" + ticker));
                                Interlocked.Increment(ref usClosesTickersSynced);
                            }
                        }
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        // Missing partitions counted after all tasks finish.
                    }
                    finally
                    {
                        usSem.Release();
                    }
                });
                await Task.WhenAll(usTasks);
                if (usClosesTickersSynced != nonB3Tickers.Count) pending.Add("yahoo/monthly");
            }

            ct.ThrowIfCancellationRequested();
            return RoutineOutcome.Of(new
            {
                synced = pending.IsEmpty,
                pending = pending.Distinct().Order().ToArray(),
                partitions,
                discoveredTickersCount = tickers.Count,
                ptaxMonthsCount,
                cotahistYears,
                cotahistTickersSynced,
                dividendsTickersSynced,
                cvmFiiTickersSynced,
                usClosesTickersSynced,
                syncedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        }
    }
}
