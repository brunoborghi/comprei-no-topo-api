using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.DTOs;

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

        group.MapGet("/status", (IInvestorAnalysis ai) => Results.Ok(ai.GetStatus()));

        group.MapPost("/analyze-asset", async (AnalyzeAssetRequest body, AnalyzeAsset analyze, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await analyze.ExecuteAsync(body, ct));
            }
            catch (AnalysisUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireRateLimiting("ai");

        group.MapPost("/market-briefing", async (MarketBriefingRequest body, IInvestorAnalysis ai, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await ai.GenerateMarketBriefingAsync(body, ct));
            }
            catch (AnalysisUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireRateLimiting("ai");

        group.MapPost("/analyze-import", async (AnalyzeImportRequest body, IInvestorAnalysis ai, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await ai.AnalyzeImportAsync(body, ct));
            }
            catch (AnalysisUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireRateLimiting("ai");
    }
}
