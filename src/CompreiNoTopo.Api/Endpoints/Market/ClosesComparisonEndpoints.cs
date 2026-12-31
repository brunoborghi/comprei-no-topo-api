using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

public static class ClosesComparisonEndpoints
{
    public static void MapClosesComparisonEndpoints(this WebApplication app) =>
        app.MapGet("/api/v1/admin/market/closes/compare", async (HttpContext context, IClosesComparisonReader comparison, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            return (await comparison.ReadAsync(ct)).ToResult("Nenhum fechamento comparado até agora.");
        }).RequireAuthorization("AdminInvestor").RequireRateLimiting("api").WithTags("Administração")
            .Produces<ClosesComparison>().Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
}
