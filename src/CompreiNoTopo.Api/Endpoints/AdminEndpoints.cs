using System.Security.Claims;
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
                (ok, err, result) = ddm.IngestPayload(body.FileName ?? "dump.jsonl", body.DatasetType, bytes, body.Lines);
            }
            else
            {
                if (req.ContentLength is > 50L * 1024 * 1024)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

                using var ms = new MemoryStream();
                await req.Body.CopyToAsync(ms, ct);
                var fileName = req.Headers["X-File-Name"].FirstOrDefault() ?? "dump.jsonl.zip";
                var datasetType = req.Headers["X-Dataset-Type"].FirstOrDefault();
                (ok, err, result) = ddm.IngestPayload(fileName, datasetType, ms.ToArray(), null);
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

                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    "investor_flow",
                    flowTask.Result.Source,
                    new Dictionary<string, object?>
                    {
                        ["foreignMn"] = flowTask.Result.TotalsMn.ForeignMn,
                        ["institutionalMn"] = flowTask.Result.TotalsMn.InstitutionalMn,
                        ["individualMn"] = flowTask.Result.TotalsMn.IndividualMn,
                        ["pointsCount"] = flowTask.Result.Series.Count
                    },
                    flowTask.Result.Series.Count,
                    adminEmail,
                    now), ct);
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
            string ticker,
            IDividendSourceReconciliationService reconciliation,
            CancellationToken ct) =>
        {
            try
            {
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
            CancellationToken ct) =>
        {
            try
            {
                var preview = await reconciliation.PreviewAsync(ticker, body.ChosenSource, ct);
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
            ClaimsPrincipal user,
            IDividendSourceReconciliationService reconciliation,
            CancellationToken ct) =>
        {
            try
            {
                var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
                var result = await reconciliation.ConfirmAsync(
                    ticker,
                    body.ChosenSource,
                    adminEmail,
                    body.AcceptEventCap,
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

            var tickerSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in body?.Tickers ?? [])
            {
                if (!string.IsNullOrWhiteSpace(t))
                {
                    tickerSet.Add(t.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase));
                }
            }

            // Auto-discover ALL historical tickers (including closed/sold positions) from user transactions
            if (includePortfolioTickers && firestoreFactory.IsConfigured)
            {
                try
                {
                    var db = firestoreFactory.GetRequiredDb();
                    var usersSnap = await db.Collection("users").Limit(20).GetSnapshotAsync(ct);
                    foreach (var userDoc in usersSnap.Documents)
                    {
                        var txSnap = await userDoc.Reference.Collection("transactions").Limit(2000).GetSnapshotAsync(ct);
                        foreach (var txDoc in txSnap.Documents)
                        {
                            if (txDoc.TryGetValue<string>("ticker", out var rawTicker) &&
                                !string.IsNullOrWhiteSpace(rawTicker))
                            {
                                var clean = rawTicker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
                                if (MarketProxyService.IsSafeSymbol(clean) && !MarketProxyService.IsNonExchangeTicker(clean))
                                {
                                    tickerSet.Add(clean);
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort discovery
                }
            }

            var tickers = tickerSet.OrderBy(t => t, StringComparer.Ordinal).ToList();
            var filterSet = tickerSet.Count > 0 ? tickerSet : null;

            var ptaxMonthsCount = 0;
            if (syncPtax)
            {
                var ptax = await treasuryProvider.GetHistoricalMonthlyPtaxUsdBrlAsync(ct);
                ptaxMonthsCount = ptax.Count;
            }

            var cotahistTickersSynced = 0;
            if (syncCotahist && sharedRepo.IsConfigured && years.Count > 0)
            {
                var mergedByTicker = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
                foreach (var year in years)
                {
                    var yearCloses = await b3Service.FetchCotahistYearAsync(year, filterSet, ct);
                    foreach (var (ticker, months) in yearCloses)
                    {
                        if (!mergedByTicker.TryGetValue(ticker, out var acc))
                        {
                            acc = new Dictionary<string, double>(StringComparer.Ordinal);
                            mergedByTicker[ticker] = acc;
                        }
                        foreach (var (ym, close) in months)
                        {
                            acc[ym] = close;
                        }
                    }
                }

                foreach (var (ticker, months) in mergedByTicker)
                {
                    var existing = await sharedRepo.GetCachedMonthlyClosesAsync(ticker, TimeSpan.FromDays(3650), ct);
                    var combined = existing is not null
                        ? new Dictionary<string, double>(existing, StringComparer.Ordinal)
                        : new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var (ym, close) in months)
                    {
                        combined[ym] = close;
                    }
                    await sharedRepo.SaveCachedMonthlyClosesAsync(ticker, combined, ct);
                    cotahistTickersSynced++;
                }
            }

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
                    }
                    catch
                    {
                        // Best effort per ticker
                    }
                    finally
                    {
                        sem.Release();
                    }
                });
                await Task.WhenAll(divTasks);
            }

            var cvmFiiTickersSynced = 0;
            if (syncCvmFii && sharedRepo.IsConfigured && years.Count > 0)
            {
                var cvmMergedByTicker = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
                foreach (var year in years)
                {
                    var yearDivs = await cvmFiiService.FetchYearFiiDividendsAsync(year, filterSet, ct);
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
                    if (await dividendSync.HasAdminChoiceAsync(ticker, ct))
                    {
                        continue;
                    }

                    var existing = await sharedRepo.GetCachedCorporateEventsAsync(ticker, TimeSpan.FromDays(3650), ct) ?? [];
                    // Keep non-CVM events intact, and only add CVM dividend for months that do NOT already have a dividend
                    var nonCvm = existing.Where(e => !e.Source.Equals("cvm", StringComparison.OrdinalIgnoreCase)).ToList();
                    var coveredMonths = nonCvm
                        .Where(e => e.Kind is "dividend" or "jcp" && e.ExDate.Length >= 7)
                        .Select(e => e.ExDate[..7])
                        .ToHashSet(StringComparer.Ordinal);

                    var mergedList = new List<ServerCorporateEvent>(nonCvm);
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
                    await sharedRepo.SaveCachedCorporateEventsAsync(ticker, ordered, ct);
                    cvmFiiTickersSynced++;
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
                                await sharedRepo.SaveCachedMonthlyClosesAsync(ticker, monthly, ct);
                                Interlocked.Increment(ref usClosesTickersSynced);
                            }
                        }
                    }
                    catch
                    {
                        // Best effort per US ticker
                    }
                    finally
                    {
                        usSem.Release();
                    }
                });
                await Task.WhenAll(usTasks);
            }

            return Results.Ok(new
            {
                synced = true,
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
