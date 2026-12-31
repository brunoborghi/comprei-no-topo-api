using System.Text.Json;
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

    private static bool Enabled(ISettings settings) => settings.Bool("flags.aiEnabled");

    private static void MapRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var group = app.MapGroup(prefix)
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("IA");

        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            // Every POST of the group asks the model.
            if (HttpMethods.IsPost(context.HttpContext.Request.Method) && !Enabled(context.HttpContext.RequestServices.GetRequiredService<ISettings>()))
                return Results.Json(new { error = "IA desligada pelo administrador." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            return await next(context);
        });

        if (excludeFromOpenApi) group.ExcludeFromDescription();

        group.MapGet("/status", (IInvestorAnalysis ai, ISettings settings) =>
        {
            if (Enabled(settings)) return Results.Ok(ai.GetStatus());
            // The same fields. To who reads only "configured", it is off as it is without a key.
            var status = JsonSerializer.SerializeToNode(ai.GetStatus(), JsonSerializerOptions.Web)!.AsObject();
            status["configured"] = false;
            status["reason"] = "disabled_by_admin";
            return Results.Ok(status);
        });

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
