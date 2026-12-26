using CompreiNoTopo.Api.Contracts;
using System.Security.Claims;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Api.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        var adminGroup = app.MapGroup("/api/v1/admin")
            .RequireAuthorization("AdminInvestor")
            .RequireRateLimiting("api")
            .WithTags("Administração");

        // Older clients still send these URLs. Authorize them first, without binding a body
        // or resolving any service that can probe, stage or publish market data.
        adminGroup.MapPost("/market/dividends/{ticker}/preview", (string ticker, HttpContext context) => Retired(context)).Produces(StatusCodes.Status410Gone);
        adminGroup.MapPost("/market/dividends/{ticker}/confirm", (string ticker, HttpContext context) => Retired(context)).Produces(StatusCodes.Status410Gone);
        adminGroup.MapPost("/market/dumps/ingest", Retired).Produces(StatusCodes.Status410Gone);
        adminGroup.MapPost("/market/snapshots/refresh", Retired).Produces(StatusCodes.Status410Gone);
        app.MapPost("/api/market/dumps/ingest", Retired)
            .RequireAuthorization("AdminInvestor")
            .RequireRateLimiting("api")
            .WithTags("Administração")
            .Produces(StatusCodes.Status410Gone)
            .ExcludeFromDescription();

        // Curadoria manual de ativo no catálogo compartilhado
        adminGroup.MapPut("/market/catalog/{ticker}", async (
            string ticker,
            UpsertCatalogEntryRequest body,
            ClaimsPrincipal user,
            ISharedMarketRepository sharedRepo,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(ticker) || string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(new { error = "Ticker e nome são obrigatórios." });

            try
            {
                var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
                var entry = new SharedCatalogEntry(
                    Ticker: ticker.Trim().ToUpperInvariant(),
                    Name: body.Name.Trim(),
                    AssetClass: body.AssetClass.Trim(),
                    Sector: body.Sector.Trim(),
                    Currency: body.Currency.Trim().ToUpperInvariant(),
                    UpdatedBy: adminEmail,
                    UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
                await sharedRepo.UpsertCatalogEntryAsync(entry, ct);
                return Results.Ok(entry);
            }
            catch (FirestoreUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // Diagnóstico completo do sistema (admin)
        adminGroup.MapGet("/system/status", async (
            DadosDeMercadoService ddm,
            GeminiAiService ai,
            IPortfolioRepository portfolioRepo,
            ISharedMarketRepository sharedRepo,
            CancellationToken ct) =>
        {
            IReadOnlyList<SharedMarketSnapshot> snapshots = [];
            if (sharedRepo.IsConfigured)
            {
                try { snapshots = await sharedRepo.ListSnapshotsAsync(ct); } catch { /* ignore */ }
            }

            return Results.Ok(new
            {
                service = "comprei-no-topo-api-dotnet10",
                version = "3.0.0",
                firestoreConfigured = portfolioRepo.IsConfigured,
                sharedSnapshotsCount = snapshots.Count,
                sharedSnapshots = snapshots,
                dumps = ddm.GetDumpStatus(),
                ai = ai.GetStatus(),
                checkedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });

        adminGroup.MapGet("/market/dividends/{ticker}/sources", async (
            string ticker, HttpContext context,
            IDividendSourceReconciliationService reconciliation,
            CancellationToken ct) =>
        {
            try
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var payload = await reconciliation.DiagnoseAsync(ticker, ct);
                return Results.Ok(payload);
            }
            catch (DividendReconciliationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        });

        app.MapPost("/api/v1/admin/market/sync-investor-flow", async (DadosDeMercadoService ddm, IConfiguration config,
            ILogger<DadosDeMercadoService> logger, CancellationToken ct) =>
        {
            if (config.GetValue<bool>("Market:PauseOfficialPublication"))
                return Results.Json(new { synced = false, reason = "publication_paused" }, statusCode: 503);
            try
            {
                var history = await ddm.SyncInvestorFlowAsync(ct);
                var synced = !history.Retained && DateOnly.TryParseExact(history.Latest, "yyyy-MM-dd", out var day)
                    && day >= DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-7);
                return Results.Json(new { synced, history.Latest, count = history.Sessions.Count,
                    source = history.Sessions.LastOrDefault()?.Source, history.UpdatedAt, history.Retained },
                    statusCode: synced ? 200 : 503);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Sincronização de fluxo B3 indisponível.");
                return Results.Json(new { synced = false, reason = "flow_unavailable" }, statusCode: 503);
            }
        }).RequireAuthorization("MarketJob").RequireRateLimiting("api").WithTags("Administração");

        app.MapPost("/api/v1/admin/market/sync-fundamentals", async (PortfolioFundamentalsWorker worker, CancellationToken ct) =>
        {
            var result = await worker.Sweep(ct);
            return result is { } batch
                ? Results.Ok(new FundamentalsSyncResponse(batch.Total, batch.Missing))
                : Results.Json(new { error = "Verifique Market:OfficialOwners, Firestore e Fundamentals:Enabled." }, statusCode: 503);
        }).RequireAuthorization("MarketJob").RequireRateLimiting("api").WithTags("Administração")
            .Produces<FundamentalsSyncResponse>().Produces(StatusCodes.Status401Unauthorized).Produces(StatusCodes.Status503ServiceUnavailable);

        // Sincronização oficial gratuita (BCB PTAX + B3 COTAHIST + Proventos oficiais B3)
        app.MapPost("/api/v1/admin/market/sync-official", async (
            HttpContext httpContext,
            ITreasuryPriceProvider treasuryProvider,
            B3OfficialMarketDataService b3Service,
            CvmFiiDividendsService cvmFiiService,
            MarketProxyService marketProxy,
            IOfficialDividendCacheSyncService dividendSync,
            ISharedMarketRepository sharedRepo,
            FirestoreDbFactory firestoreFactory,
            CancellationToken ct) =>
        {

            SyncOfficialMarketDataRequest? body = null;
            if (httpContext.Request.ContentLength is > 0)
            {
                try { body = await httpContext.Request.ReadFromJsonAsync<SyncOfficialMarketDataRequest>(ct); }
                catch { return Results.BadRequest(new { error = "Payload JSON inválido." }); }
            }

            var syncPtax = body?.SyncPtax ?? true;
            var syncCotahist = body?.SyncCotahist ?? true;
            var syncDividends = body?.SyncDividends ?? true;
            var syncCvmFii = body?.SyncCvmFii ?? true;
            var syncUsCloses = body?.SyncUsCloses ?? true;
            var includePortfolioTickers = body?.IncludePortfolioTickers ?? (body?.Tickers is null or { Count: 0 });

            var currentYear = DateTime.UtcNow.Year;
            var years = (body?.Years is { Count: > 0 } reqYears ? reqYears : [currentYear])
                .Where(y => y >= 2015 && y <= currentYear)
                .Distinct()
                .OrderBy(y => y)
                .ToList();

            var config = httpContext.RequestServices.GetRequiredService<IConfiguration>();
            if (config.GetValue<bool>("Market:PauseOfficialPublication"))
                return Results.Json(new { synced = false, pending = new[] { "publication_paused" } }, statusCode:503);
            if (years.Count == 0 || body?.Years?.Any(y => y < 2015 || y > currentYear) == true)
                return Results.BadRequest(new { error = "Ano inválido." });
            var started = DateTimeOffset.UtcNow;
            var pending = new System.Collections.Concurrent.ConcurrentBag<string>();
            var partitions = new List<object>();
            var tickerSet = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var raw in body?.Tickers ?? []) tickerSet.Add(OfficialSeries.Symbol(raw ?? ""));
            }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "Símbolo inválido." }); }
            if (includePortfolioTickers)
            {
                try
                {
                    var scope = (config["Market:OfficialOwners"] ?? "").Split(',',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    tickerSet.UnionWith(await OfficialSeries.Discover(firestoreFactory.GetRequiredDb(),scope,ct));
                }
                catch when (!ct.IsCancellationRequested)
                {
                    return Results.Json(new { synced = false, pending = new[] { "discovery" } },statusCode:503);
                }
            }
            var tickers = tickerSet.Order(StringComparer.Ordinal).ToList();
            var filterSet = tickerSet;
            if (syncCotahist || syncCvmFii || syncDividends || syncUsCloses)
            {
                if (tickers.Count == 0 || !sharedRepo.IsConfigured)
                    return Results.Json(new { synced = false, pending = new[] { "universe_or_storage" } },statusCode:503);
            }
            var ptaxMonthsCount = 0;
            if (syncPtax)
            {
                var ptax = await treasuryProvider.GetHistoricalMonthlyPtaxUsdBrlAsync(ct);
                ptaxMonthsCount = ptax.Count;
                foreach (var y in years)
                {
                    var expected = y == currentYear ? DateTime.UtcNow.Month - 1 : 12;
                    var gaps = Enumerable.Range(1,expected).Where(m => !ptax.TryGetValue($"{y:D4}-{m:D2}",out var p) || p <= 0).ToArray();
                    if (ptax.Count == 0 || gaps.Length > 0) pending.Add($"sgs1/{y}");
                    partitions.Add(new { source = "sgs1", year = y, gaps });
                }
            }

            var published = new HashSet<string>();
            if (syncCotahist)
            {
                var domestic = tickerSet.Where(MarketProxyService.IsBrazilianExchangeTicker).ToHashSet();
                foreach (var year in years)
                {
                    if (domestic.Count == 0) break;
                    var downloadStarted = DateTimeOffset.UtcNow;
                    var rows = await b3Service.FetchCotahistYearAsync(year, domestic, ct);
                    var changed = 0;
                    var accepted = 0;
                    foreach (var (ticker, months) in rows)
                    {
                        try
                        {
                            changed += await OfficialSeries.Publish(firestoreFactory.GetRequiredDb(),ticker,"b3.raw",months,downloadStarted,ct);
                            published.Add(ticker);
                            accepted++;
                        }
                        catch when (!ct.IsCancellationRequested) { /* gap counted below */ }
                    }
                    var gaps = domestic.Count - accepted;
                    if (gaps > 0) pending.Add($"cotahist/{year}");
                    partitions.Add(new { source = "cotahist",year,accepted,changed,gaps, partialYear = year == currentYear });
                }
            }
            var cotahistTickersSynced = published.Count;

            var dividendsTickersSynced = 0;
            if (syncDividends && tickers.Count > 0)
            {
                using var sem = new SemaphoreSlim(4);
                var divTasks = tickers.Select(async ticker =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var synced = await dividendSync.SyncTickerAsync(ticker, ct);
                        if (synced) Interlocked.Increment(ref dividendsTickersSynced);
                        else pending.Add("dividends");
                    }
                    catch
                    {
                        pending.Add("dividends");
                    }
                    finally
                    {
                        sem.Release();
                    }
                });
                await Task.WhenAll(divTasks);
            }

            var cvmFiiTickersSynced = 0;
            if (syncCvmFii && sharedRepo.IsConfigured && tickers.Any(B3OfficialMarketDataService.IsFiiTicker))
            {
                var cvmMergedByTicker = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
                foreach (var year in years)
                {
                    Dictionary<string,List<ServerCorporateEvent>> yearDivs;
                    try { yearDivs = await cvmFiiService.FetchYearFiiDividendsAsync(year, filterSet, ct, throwOnError:true); }
                    catch when (!ct.IsCancellationRequested) { pending.Add($"cvm/{year}"); continue; }
                    if (yearDivs.Count == 0) pending.Add($"cvm/{year}");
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
                    if (await dividendSync.HasAdminChoiceAsync(ticker, ct))
                    {
                        continue;
                    }

                    var baseline = await sharedRepo.ReadDividendBaseAsync(ticker,ct);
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
                    if (ordered.Count > 250) { pending.Add("cvm/event_cap"); continue; }
                    if (!existing.SequenceEqual(ordered))
                    {
                        await FirestoreSharedMarketRepository.PublishEventsAsync(firestoreFactory.GetRequiredDb(),ticker,ordered,baseline?.Revision,ct);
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
                using var usSem = new SemaphoreSlim(6);
                var usTasks = nonB3Tickers.Select(async ticker =>
                {
                    await usSem.WaitAsync(ct);
                    try
                    {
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
                                await OfficialSeries.Publish(firestoreFactory.GetRequiredDb(),ticker,"yahoo.monthly",monthly,started,ct);
                                Interlocked.Increment(ref usClosesTickersSynced);
                            }
                        }
                    }
                    catch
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
            return Results.Ok(new
            {
                synced = pending.IsEmpty,
                pending = pending.Distinct().Order().ToArray(),
                partitions,
                discoveredTickersCount = tickers.Count,
                ptaxMonthsCount,
                cotahistYears = years,
                cotahistTickersSynced,
                dividendsTickersSynced,
                cvmFiiTickersSynced,
                usClosesTickersSynced,
                syncedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        })
        .RequireAuthorization("MarketJob").RequireRateLimiting("api")
        .WithTags("Administração");
    }

    private static IResult Retired(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.StatusCode(StatusCodes.Status410Gone);
    }
}

public sealed record SyncOfficialMarketDataRequest(
    List<string>? Tickers = null,
    List<int>? Years = null,
    bool SyncCotahist = true,
    bool SyncDividends = true,
    bool SyncPtax = true,
    bool? IncludePortfolioTickers = null,
    bool SyncCvmFii = true,
    bool SyncUsCloses = true);
