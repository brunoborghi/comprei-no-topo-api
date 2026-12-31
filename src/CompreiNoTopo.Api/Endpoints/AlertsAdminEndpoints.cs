using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

public static class AlertsAdminEndpoints
{
    /// Also in the host that runs the jobs: only there can the evaluation be reserved.
    public static void MapAlertsAdminEndpoints(this WebApplication app) =>
        app.MapPost("/api/v1/admin/alerts/evaluate", async (HttpContext context, IAlertsEvaluator alerts, ILogger<IAlertsEvaluator> logger,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            try
            {
                return (await alerts.EvaluateAsync(ct)).ToResult("A avaliação de alertas ainda não está ligada.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Avaliação de alertas indisponível. {Kind}", ex.GetType().Name);
                return Results.Json(new { error = "Avaliação de alertas indisponível." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization("MarketJob").RequireRateLimiting("api").WithTags("Administração")
            .Produces<AlertsEvaluation>().Produces<ReadingUnavailable>(StatusCodes.Status404NotFound).Produces(StatusCodes.Status503ServiceUnavailable);
}
