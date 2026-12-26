using CompreiNoTopo.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using CompreiNoTopo.Application.UseCases.Portfolio;

namespace CompreiNoTopo.Api.Endpoints;

public static partial class PortfolioEndpoints
{
    public sealed record CreatedProductReceipt(OperationReceipt Receipt);

    private static void MapPortfolioCatalog(RouteGroupBuilder group)
    {
        group.MapPost("/custom-products", async (HttpContext context, CreateCustomProduct body,
            [FromHeader(Name = "Idempotency-Key")] string key,
            [FromHeader(Name = "X-Expected-Revision")] long revision,
            CreateProductHandler handler, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            var attempt = Attempt(context, CreateProductHandler.Action, body);
            if (attempt == null || attempt.ExpectedRevision != revision || attempt.Id != key || !body.IsValid())
                return Results.BadRequest(new { code = "invalid_product" });
            return ReceiptResult(await handler.ExecuteAsync(GetUid(context.User), body, attempt, ct));
        })).Produces<CreatedProductReceipt>().Produces(400).Produces(401).Produces(403)
            .Produces(409).Produces(410).Produces(503);
    }
}
