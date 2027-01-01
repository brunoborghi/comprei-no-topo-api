using System.Text.Json;
using CompreiNoTopo.Api.Security;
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

    /// The group of every route of AI: who enters, no copy of the answer and the switch of the administrator.
    internal static RouteGroupBuilder AiGroup(this WebApplication app, string prefix)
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
        return group;
    }

    /// Counts the call in the day of the investor and asks. A call counts even when the model fails.
    private static async Task<IResult> AskAsync(HttpContext context, Func<Task<object>> ask)
    {
        var services = context.RequestServices;
        var uid = AccessMatrix.Subject(context.User) ?? throw new InvalidOperationException("Titular ausente.");
        try
        {
            await services.GetRequiredService<IAiBudget>().TakeAsync(uid, context.RequestAborted);
            return Results.Ok(await ask());
        }
        catch (AnalysisUnavailableException ex)
        {
            return Refused(context, ex);
        }
    }

    /// Without the text, the ticker, a number or the investor. The route is the pattern of it.
    internal static void Record(HttpContext context, string decision) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CompreiNoTopo.Ai").LogInformation("AI {Route} {Decision} {TraceId}",
            (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText, decision,
            System.Diagnostics.Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier);

    internal static IResult Refused(HttpContext context, AnalysisUnavailableException error)
    {
        switch (error)
        {
            case DailyLimitException limit:
                Record(context, "limit:" + limit.Scope);
                return Results.Json(new InsightRefusal(DailyLimitException.Reason, limit.Message, limit.Scope), statusCode: limit.StatusCode);
            case TextRejectedException rejected:
                Record(context, "rejected:" + rejected.Rule);
                return Results.Json(new InsightRefusal(TextRejectedException.Reason, rejected.Message), statusCode: rejected.StatusCode);
            default:
                return Results.Json(new { error = error.Message }, statusCode: error.StatusCode);
        }
    }

    private static void MapRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var group = app.AiGroup(prefix);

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

        group.MapPost("/analyze-asset", (AnalyzeAssetRequest body, HttpContext context, AnalyzeAsset analyze, CancellationToken ct) =>
            AskAsync(context, () => analyze.ExecuteAsync(body, ct))).AsksTheModel();

        group.MapPost("/market-briefing", (MarketBriefingRequest body, HttpContext context, IInvestorAnalysis ai, CancellationToken ct) =>
            AskAsync(context, () => ai.GenerateMarketBriefingAsync(body, ct))).AsksTheModel();

        group.MapPost("/analyze-import", (AnalyzeImportRequest body, HttpContext context, IInvestorAnalysis ai, CancellationToken ct) =>
            AskAsync(context, () => ai.AnalyzeImportAsync(body, ct))).AsksTheModel();
    }

    private static void AsksTheModel(this RouteHandlerBuilder route) => route.RequireRateLimiting("ai")
        .Produces(StatusCodes.Status200OK).Produces<InsightRefusal>(StatusCodes.Status429TooManyRequests);
}
