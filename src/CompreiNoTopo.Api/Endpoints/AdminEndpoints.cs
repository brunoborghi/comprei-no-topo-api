using CompreiNoTopo.Api.Contracts;
using System.Security.Claims;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Intelligence;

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
            IPortfolioReader portfolioRepo,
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

        app.MapMarketJobs();
    }

    public static void MapMarketJobs(this WebApplication app)
    {
        app.MapPost("/api/v1/admin/market/sync-investor-flow", async (MarketRoutines routines,
            ILogger<MarketRoutines> logger, CancellationToken ct) =>
        {
            try
            {
                var result = await routines.Flow(ct);
                return Results.Json(result.Body, statusCode: result.Status);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Fluxo B3 indisponível. {Kind}", ex.GetType().Name);
                return Results.Json(new { synced = false, reason = "flow_unavailable" }, statusCode: 503);
            }
        }).RequireAuthorization("MarketJob").RequireRateLimiting("api").WithTags("Administração");

        app.MapPost("/api/v1/admin/market/sync-fundamentals", async (MarketRoutines routines,
            ILogger<MarketRoutines> logger, CancellationToken ct) =>
        {
            try
            {
                if (await routines.Fundamentals(ct) is { } result) return Results.Ok(result);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Fundamentos indisponíveis. {Kind}", ex.GetType().Name);
            }
            return Results.Json(new { error = "Verifique Market:OfficialOwners, Firestore e Fundamentals:Enabled." }, statusCode: 503);
        }).RequireAuthorization("MarketJob").RequireRateLimiting("api").WithTags("Administração")
            .Produces<FundamentalsSyncResponse>().Produces(StatusCodes.Status401Unauthorized).Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/v1/admin/market/sync-official", async (HttpContext httpContext, MarketRoutines routines,
            ILogger<MarketRoutines> logger, CancellationToken ct) =>
        {
            SyncOfficialMarketDataRequest? body = null;
            if (httpContext.Request.ContentLength is > 0)
            {
                try { body = await httpContext.Request.ReadFromJsonAsync<SyncOfficialMarketDataRequest>(ct); }
                catch when (!ct.IsCancellationRequested) { return Results.BadRequest(new { error = "Payload JSON inválido." }); }
            }
            try
            {
                var result = await routines.Official(body, ct);
                return Results.Json(result.Body, statusCode: result.Status);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Coleta oficial indisponível. {Kind}", ex.GetType().Name);
                return Results.Json(new { synced = false, pending = new[] { "unavailable" } }, statusCode: 503);
            }
        }).RequireAuthorization("MarketJob").RequireRateLimiting("api").WithTags("Administração");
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
