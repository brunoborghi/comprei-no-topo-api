using CompreiNoTopo.Api.Security;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

public static class PortfolioExposureEndpoints
{
    public static void MapPortfolioExposureEndpoints(this WebApplication app) =>
        app.MapGet("/api/v1/portfolio/exposure", async (HttpContext context, IPortfolioExposure exposure, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var uid = AccessMatrix.Subject(context.User) ?? throw new InvalidOperationException("Titular ausente.");
            try
            {
                return (await exposure.ExecuteAsync(uid, ct)).ToResult("Exposição da carteira indisponível no momento.");
            }
            catch (PortfolioConflictException ex)
            {
                return Results.Conflict(new { code = "portfolio_conflict", error = ex.Message });
            }
            catch (FirestoreUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("api").WithTags("Carteira")
            .Produces<ExposureReading>().Produces<ReadingUnavailable>(StatusCodes.Status404NotFound).Produces(409).Produces(503);
}
