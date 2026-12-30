using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

public static class FundamentalsComparisonEndpoints
{
    public static void MapFundamentalsComparisonEndpoints(this WebApplication app) =>
        app.MapGet("/api/v1/admin/market/fundamentals/compare", async (HttpContext context, IFundamentalsComparisonReader comparison, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            return (await comparison.ReadAsync(ct)).ToResult("Nenhuma coleta comparada até agora.");
        }).RequireAuthorization("AdminInvestor").RequireRateLimiting("api").WithTags("Administração")
            .Produces<FundamentalsComparison>().Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
}
