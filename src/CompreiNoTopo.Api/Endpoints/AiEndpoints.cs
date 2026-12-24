using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Ai;

namespace CompreiNoTopo.Api.Endpoints;

public static class AiEndpoints
{
    public static void MapAiEndpoints(this WebApplication app)
    {
        MapRoutes(app, "/api/v1/ai", excludeFromOpenApi: false);
        MapRoutes(app, "/api/ai", excludeFromOpenApi: true);
    }

    private static void MapRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var group = app.MapGroup(prefix)
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("IA");

        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(context);
        });

        if (excludeFromOpenApi) group.ExcludeFromDescription();

        group.MapGet("/status", (GeminiAiService ai) => Results.Ok(ai.GetStatus()));

        group.MapPost("/analyze-asset", async (AnalyzeAssetRequest body, DadosDeMercadoService ddm, GeminiAiService ai, CancellationToken ct) =>
        {
            try
            {
                var report = body.AssetClass == "Ações BR" && !string.IsNullOrWhiteSpace(body.Ticker)
                    ? await ddm.GetCvmFinancialsAsync(body.Ticker, ct) : null;
                return Results.Ok(await ai.AnalyzeAssetAsync(DadosDeMercadoService.AnalysisContext(body,report), ct));
            }
            catch (GeminiApiException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireRateLimiting("ai");

        group.MapPost("/market-briefing", async (MarketBriefingRequest body, GeminiAiService ai, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await ai.GenerateMarketBriefingAsync(body, ct));
            }
            catch (GeminiApiException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireRateLimiting("ai");

        group.MapPost("/analyze-import", async (AnalyzeImportRequest body, GeminiAiService ai, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await ai.AnalyzeImportAsync(body, ct));
            }
            catch (GeminiApiException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireRateLimiting("ai");
    }
}
