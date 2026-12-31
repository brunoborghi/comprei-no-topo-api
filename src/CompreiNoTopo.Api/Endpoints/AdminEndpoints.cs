using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Api.Contracts;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Application.UseCases.Settings;
using CompreiNoTopo.Domain.Entities;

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
            IMarketIntelligence ddm,
            IInvestorAnalysis ai,
            IPortfolioReader portfolioRepo,
            ISharedMarketRepository sharedRepo,
            IBrapiUsageReader brapi,
            ITickerRenameReader renames,
            CancellationToken ct) =>
        {
            IReadOnlyList<SharedMarketSnapshot> snapshots = [];
            if (sharedRepo.IsConfigured)
            {
                try { snapshots = await sharedRepo.ListSnapshotsAsync(ct); } catch { /* ignore */ }
            }

            return Results.Ok(new SystemStatusResponse(
                "comprei-no-topo-api-dotnet10", "3.0.0", portfolioRepo.IsConfigured, snapshots.Count, snapshots,
                ddm.GetDumpStatus(), ai.GetStatus(), await brapi.ReadUsageAsync(ct), await renames.ReadRenamesAsync(ct),
                DateTimeOffset.UtcNow.ToString("O")));
        }).Produces<SystemStatusResponse>();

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

        MapSettingsAdmin(adminGroup);
        app.MapMarketJobs();
    }

    private static void MapSettingsAdmin(RouteGroupBuilder group)
    {
        group.MapGet("/config", async (HttpContext context, ManageSettings settings, CancellationToken ct) =>
        {
            NoStore(context);
            return Results.Ok(await settings.ReadAsync(ct));
        }).Produces<AdminSettingsResponse>().Produces(503);

        group.MapPut("/config", async (SaveSettingsRequest body, HttpContext context, ManageSettings settings,
            ILogger<ManageSettings> logger, CancellationToken ct) =>
        {
            NoStore(context);
            if (body.BaseRevision is not { } revision || body.Changes is not { } changes)
                return Results.BadRequest(new { code = "invalid_body" });
            switch (await settings.SaveAsync(revision, changes, Email(context.User), ct))
            {
                case SettingsSaved.Conflict conflict:
                    return Results.Conflict(conflict.Reason);
                case SettingsSaved.Refused refused:
                    return Results.UnprocessableEntity(new SettingsRefusedResponse(refused.Errors));
                case SettingsSaved.Done done:
                    logger.LogInformation("Configuração na revisão {Revision}", done.Settings.Revision);
                    return Results.Ok(done.Settings);
                default:
                    throw new InvalidOperationException("Resultado sem tradução.");
            }
        }).Produces<AdminSettingsResponse>().Produces(400).Produces<SettingsConflictResponse>(409)
            .Produces<SettingsRefusedResponse>(422).Produces(503);

        group.MapGet("/config/history", async (int? limit, HttpContext context, ManageSettings settings, CancellationToken ct) =>
        {
            NoStore(context);
            return limit is < 1 or > 100 ? Results.BadRequest(new { code = "invalid_limit" })
                : Results.Ok(await settings.HistoryAsync(limit ?? 20, ct));
        }).Produces<SettingsHistoryResponse>().Produces(400).Produces(503);

        group.MapGet("/usage/brapi", async (int? days, HttpContext context, QueryBrapiUsage usage, CancellationToken ct) =>
        {
            NoStore(context);
            return days is < 1 or > 90 ? Results.BadRequest(new { code = "invalid_days" })
                : Results.Ok(await usage.ExecuteAsync(days ?? 30, ct));
        }).Produces<BrapiUsageResponse>().Produces(400);

        group.MapGet("/usage/ai", async (int? days, HttpContext context, QueryAiUsage usage, CancellationToken ct) =>
        {
            NoStore(context);
            return days is < 1 or > 90 ? Results.BadRequest(new { code = "invalid_days" })
                : Results.Ok(await usage.ExecuteAsync(days ?? 30, ct));
        }).Produces<AiUsageResponse>().Produces(400).Produces(503);

        group.MapGet("/access", async (HttpContext context, IAccessDirectory access, CancellationToken ct) =>
        {
            NoStore(context);
            return Results.Ok(await access.ReadAsync(ct));
        }).Produces<AccessListsResponse>().Produces(503);

        group.MapPut("/access", async (SaveAccessRequest body, HttpContext context, IAccessDirectory access,
            ILogger<IAccessDirectory> logger, CancellationToken ct) =>
        {
            NoStore(context);
            if (body.BaseRevision is not { } revision || body.Allowed is not { } allowed || body.Admins is not { } admins)
                return Results.BadRequest(new { code = "invalid_body" });
            switch (await access.SaveAsync(revision, allowed, admins, Email(context.User) ?? "", ct))
            {
                case AccessSaved.Conflict conflict:
                    return Results.Conflict(conflict.Reason);
                case AccessSaved.Refused refused:
                    return Results.UnprocessableEntity(new SettingsRefusedResponse(refused.Errors));
                case AccessSaved.Revoked:
                    return Results.Json(new { code = "ACCESS_REVOKED" }, statusCode: StatusCodes.Status403Forbidden);
                case AccessSaved.Done done:
                    // Who changed is in the document. No e-mail goes to the log.
                    logger.LogInformation("Listas de acesso na revisão {Revision}", done.Lists.Revision);
                    return Results.Ok(done.Lists);
                default:
                    throw new InvalidOperationException("Resultado sem tradução.");
            }
        }).Produces<AccessListsResponse>().Produces(400).Produces<SettingsConflictResponse>(409)
            .Produces<SettingsRefusedResponse>(422).Produces(503);
    }

    /// What the app itself uses. Any investor who has access reads it.
    public static void MapSettingsEndpoints(this WebApplication app) =>
        app.MapGet("/api/v1/config", async (HttpContext context, ManageSettings settings, CancellationToken ct) =>
        {
            var body = await settings.ForAppAsync(ct);
            // The time of the server is left out, so the tag changes only with a value or with the state of a market.
            var tag = $"\"{Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { body.Revision, body.Values, body.Sessions })))[..32]}\"";
            context.Response.Headers.CacheControl = "private, max-age=60";
            context.Response.Headers.Append("Vary", "Authorization");
            context.Response.Headers.ETag = "W/" + tag;
            return context.Request.Headers.IfNoneMatch.ToString().Contains(tag, StringComparison.Ordinal)
                ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(body);
        }).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("api").WithTags("Sistema")
            .Produces<ClientSettingsResponse>().Produces(304);

    private static void NoStore(HttpContext context) => context.Response.Headers.CacheControl = "private, no-store";

    private static string? Email(ClaimsPrincipal user) =>
        (user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email"))?.ToLowerInvariant();

    public static void MapMarketJobs(this WebApplication app)
    {
        app.MapPost("/api/v1/admin/market/sync-investor-flow", async (IMarketRoutines routines,
            ILogger<IMarketRoutines> logger, CancellationToken ct) =>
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

        app.MapPost("/api/v1/admin/market/sync-fundamentals", async (IMarketRoutines routines,
            ILogger<IMarketRoutines> logger, CancellationToken ct) =>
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

        app.MapPost("/api/v1/admin/market/sync-official", async (HttpContext httpContext, IMarketRoutines routines,
            ILogger<IMarketRoutines> logger, CancellationToken ct) =>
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
