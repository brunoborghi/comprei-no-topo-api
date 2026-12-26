using CompreiNoTopo.Api.Contracts;
using System.Security.Claims;
using CompreiNoTopo.Api.Extensions;
using System.Security.Cryptography;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.AspNetCore.Authorization;

namespace CompreiNoTopo.Api.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        var adminGroup = app.MapGroup("/api/v1/admin")
            .RequireAuthorization("AdminInvestor")
            .RequireRateLimiting("api")
            .WithTags("Administração");

        // Ingestão administrativa de dumps de mercado (v1 + rota legada também protegida por AdminInvestor)
        Delegate ingestHandler = async (HttpRequest req, ClaimsPrincipal user, DadosDeMercadoService ddm, ISharedMarketRepository sharedRepo, CancellationToken ct) =>
        {
            var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
            var contentType = (req.ContentType ?? string.Empty).ToLowerInvariant();
            bool ok;
            string? err;
            object? result;

            if (contentType.Contains("application/json"))
            {
                var body = await req.ReadFromJsonAsync<DumpIngestJsonRequest>(ct);
                if (body is null)
                    return Results.BadRequest(new { error = "Payload JSON inválido." });

                byte[]? bytes = null;
                if (!string.IsNullOrWhiteSpace(body.ContentBase64))
                {
                    try { bytes = Convert.FromBase64String(body.ContentBase64); }
                    catch { return Results.BadRequest(new { error = "Conteúdo Base64 inválido." }); }
                }
                (ok, err, result) = await ddm.IngestPayloadAsync(body.FileName ?? "dump.jsonl", body.DatasetType, bytes, body.Lines, ct);
            }
            else
            {
                if (req.ContentLength is > 50L * 1024 * 1024)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

                using var ms = new MemoryStream();
                await req.Body.CopyToAsync(ms, ct);
                var fileName = req.Headers["X-File-Name"].FirstOrDefault() ?? "dump.jsonl.zip";
                var datasetType = req.Headers["X-Dataset-Type"].FirstOrDefault();
                (ok, err, result) = await ddm.IngestPayloadAsync(fileName, datasetType, ms.ToArray(), null, ct);
            }

            if (!ok) return Results.BadRequest(new { error = err });

            // Persiste manifesto compartilhado em /market/shared/snapshots/dump_manifest quando ADC disponível
            if (sharedRepo.IsConfigured)
            {
                var status = ddm.GetDumpStatus();
                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    SnapshotKey: "dump_manifest",
                    Source: "dump",
                    Summary: new Dictionary<string, object?>
                    {
                        ["loadedCount"] = status.LoadedCount,
                        ["totalRecordsIndexed"] = status.TotalRecordsIndexed,
                        ["updatedAt"] = status.UpdatedAt
                    },
                    RecordCount: status.TotalRecordsIndexed,
                    UpdatedBy: adminEmail,
                    UpdatedAt: DateTimeOffset.UtcNow.ToString("O")), ct);
            }

            return Results.Ok(result);
        };

        adminGroup.MapPost("/market/dumps/ingest", ingestHandler);
        app.MapPost("/api/market/dumps/ingest", ingestHandler)
            .RequireAuthorization("AdminInvestor")
            .RequireRateLimiting("api")
            .WithTags("Administração")
            .ExcludeFromDescription();

        // Atualizar snapshots globais compartilhados em /market/shared/snapshots/*
        adminGroup.MapPost("/market/snapshots/refresh", async (
            ClaimsPrincipal user,
            DadosDeMercadoService ddm,
            ISharedMarketRepository sharedRepo,
            CancellationToken ct) =>
        {
            var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
            var macroTask = ddm.GetMacroAsync(ct);
            var treasuryTask = ddm.GetTreasuryAsync(ct);
            var flowTask = ddm.GetInvestorFlowAsync("12m", ct);
            await Task.WhenAll(macroTask, treasuryTask, flowTask);

            var persisted = false;
            if (sharedRepo.IsConfigured)
            {
                var now = DateTimeOffset.UtcNow.ToString("O");
                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    "macro",
                    macroTask.Result.Source,
                    new Dictionary<string, object?>
                    {
                        ["selicPct"] = macroTask.Result.CurrentRates.SelicPct,
                        ["cdiPct"] = macroTask.Result.CurrentRates.CdiPct,
                        ["ipca12mPct"] = macroTask.Result.CurrentRates.Ipca12mPct,
                        ["usdBrl"] = macroTask.Result.CurrentRates.UsdBrl,
                        ["referenceDate"] = macroTask.Result.ReferenceDate
                    },
                    macroTask.Result.Focus.Count,
                    adminEmail,
                    now), ct);

                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    "treasury",
                    treasuryTask.Result.Source,
                    new Dictionary<string, object?>
                    {
                        ["bondsCount"] = treasuryTask.Result.Bonds.Count,
                        ["updatedAt"] = treasuryTask.Result.UpdatedAt
                    },
                    treasuryTask.Result.Bonds.Count,
                    adminEmail,
                    now), ct);

                if (flowTask.Result is { Series.Count: > 0 } flow)
                {
                    await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                        "investor_flow",
                        flow.Source,
                        new Dictionary<string, object?>
                        {
                            ["foreignMn"] = flow.TotalsMn.ForeignMn,
                            ["institutionalMn"] = flow.TotalsMn.InstitutionalMn,
                            ["individualMn"] = flow.TotalsMn.IndividualMn,
                            ["othersMn"] = flow.TotalsMn.OthersMn,
                            ["pointsCount"] = flow.Series.Count,
                            ["sessionCount"] = flow.SessionCount,
                            ["referenceDate"] = flow.ReferenceDate,
                            ["retained"] = flow.Retained
                        },
                        flow.Series.Count,
                        adminEmail,
                        flow.UpdatedAt), ct);
                }
                persisted = true;
            }

            return Results.Ok(new
            {
                refreshed = true,
                persistedToFirestore = persisted,
                updatedBy = adminEmail,
                updatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });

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

        adminGroup.MapPost("/market/dividends/{ticker}/preview", async (
            string ticker,
            DividendReconciliationRequest body,
            IDividendSourceReconciliationService reconciliation,
            HttpContext context,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            try
            {
                var author = context.User.FindFirstValue(ClaimTypes.Email) ?? context.User.FindFirstValue("email") ?? "";
                var preview = await reconciliation.PreviewAsync(ticker, body.ChosenSource, author, ct);
                return Results.Ok(preview);
            }
            catch (DividendReconciliationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        });

        adminGroup.MapPost("/market/dividends/{ticker}/confirm", async (
            string ticker,
            DividendReconciliationRequest body,
            ClaimsPrincipal user, HttpContext context, IConfiguration config,
            IDividendSourceReconciliationService reconciliation,
            CancellationToken ct) =>
        {
            try
            {
                var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
                context.Response.Headers.CacheControl = "private, no-store";
                if (config.GetValue<bool>("Market:PauseDividendConfirm"))
                    return Results.Json(new { error = "Confirmação pausada." }, statusCode: 503);
                var result = await reconciliation.ConfirmAsync(
                    ticker,
                    body.ChosenSource,
                    adminEmail ?? "",
                    context.Request.Headers["If-Match"].ToString().Trim('"'),
                    context.Request.Headers["Idempotency-Key"].ToString(),
                    ct);
                return Results.Ok(result);
            }
            catch (DividendReconciliationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
            catch (FirestoreUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapPost("/api/v1/admin/market/sync-investor-flow", async (HttpContext context,
            IAuthorizationService auth, DadosDeMercadoService ddm, IConfiguration config,
            ILogger<DadosDeMercadoService> logger, CancellationToken ct) =>
        {
            if (!await IsAuthorizedForSyncAsync(context, auth)) return Results.Unauthorized();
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
        }).RequireRateLimiting("api").WithTags("Administração");

        app.MapPost("/api/v1/admin/market/sync-fundamentals", async (HttpContext context,
            IAuthorizationService auth, PortfolioFundamentalsWorker worker, CancellationToken ct) =>
        {
            if (!await IsAuthorizedForSyncAsync(context, auth)) return Results.Unauthorized();
            var result = await worker.Sweep(ct);
            return result is { } batch
                ? Results.Ok(new FundamentalsSyncResponse(batch.Total, batch.Missing))
                : Results.Json(new { error = "Verifique Market:OfficialOwners, Firestore e Fundamentals:Enabled." }, statusCode: 503);
        }).RequireRateLimiting("api").WithTags("Administração")
            .Produces<FundamentalsSyncResponse>().Produces(StatusCodes.Status401Unauthorized).Produces(StatusCodes.Status503ServiceUnavailable);

        // Sincronização oficial gratuita (BCB PTAX + B3 COTAHIST + Proventos oficiais B3)
        // Aceita AdminInvestor (JWT) OU header X-Sync-Secret igual a MARKET_SYNC_SECRET (para cron GitHub Actions).
        app.MapPost("/api/v1/admin/market/sync-official", async (
            HttpContext httpContext,
            IAuthorizationService authService,
            ITreasuryPriceProvider treasuryProvider,
            B3OfficialMarketDataService b3Service,
            CvmFiiDividendsService cvmFiiService,
            MarketProxyService marketProxy,
            IOfficialDividendCacheSyncService dividendSync,
            ISharedMarketRepository sharedRepo,
            FirestoreDbFactory firestoreFactory,
            CancellationToken ct) =>
        {
            if (!await IsAuthorizedForSyncAsync(httpContext, authService))
            {
                return Results.Unauthorized();
            }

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
        .RequireRateLimiting("api")
        .WithTags("Administração");
    }

    private static async Task<bool> IsAuthorizedForSyncAsync(HttpContext httpContext, IAuthorizationService authService)
    {
        var expectedSecret = Environment.GetEnvironmentVariable("MARKET_SYNC_SECRET")?.Trim();
        var providedSecret = httpContext.Request.Headers["X-Sync-Secret"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrWhiteSpace(expectedSecret) && !string.IsNullOrWhiteSpace(providedSecret))
        {
            var a = Encoding.UTF8.GetBytes(expectedSecret);
            var b = Encoding.UTF8.GetBytes(providedSecret);
            if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b))
            {
                return true;
            }
        }

        if (httpContext.User.Identity?.IsAuthenticated == true)
        {
            var res = await authService.AuthorizeAsync(httpContext.User, "AdminInvestor");
            return res.Succeeded;
        }

        return false;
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

public sealed record DividendReconciliationRequest(
    string ChosenSource,
    bool AcceptEventCap = false);
