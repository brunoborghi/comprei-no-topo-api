using System.Security.Claims;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;

namespace CompreiNoTopo.Api.Endpoints;

public static class PortfolioEndpoints
{
    public static void MapPortfolioEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/portfolio")
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("Carteira");

        group.MapGet("/", async (ClaimsPrincipal user, GetPortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () => Results.Ok(await useCase.ExecuteAsync(GetUid(user), ct))));

        group.MapPost("/transactions", async (ClaimsPrincipal user, AddTransactionRequest body, AddTransactionUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct);
                return ok ? Results.Created($"/api/v1/portfolio/transactions/{data!.Transaction.Id}", data) : Results.BadRequest(new { error = err });
            }));

        group.MapDelete("/transactions/{id}", async (string id, ClaimsPrincipal user, DeleteTransactionUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (found, data) = await useCase.ExecuteAsync(GetUid(user), id, ct);
                return found ? Results.Ok(data) : Results.NotFound(new { error = $"Transação '{id}' não encontrada." });
            }));

        group.MapPut("/targets", async (ClaimsPrincipal user, UpdateTargetsRequest body, UpdateClassTargetsUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (ok, err) = await useCase.ExecuteAsync(GetUid(user), body, ct);
                return ok ? Results.Ok(new { updated = true, updatedAt = DateTimeOffset.UtcNow.ToString("O") }) : Results.BadRequest(new { error = err });
            }));

        group.MapPost("/import", async (ClaimsPrincipal user, ImportPortfolioRequest body, ImportPortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct);
                return ok ? Results.Ok(data) : Results.BadRequest(new { error = err });
            }));

        group.MapGet("/export", async (string? format, ClaimsPrincipal user, ExportPortfolioUseCase useCase, HttpResponse response, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var result = await useCase.ExecuteAsync(GetUid(user), format, ct);
                response.Headers.ContentDisposition = $"attachment; filename=\"{result.FileName}\"";
                return Results.File(Encoding.UTF8.GetBytes(result.Content), result.ContentType, result.FileName);
            }));

        group.MapPost("/reset", async (ClaimsPrincipal user, ResetPortfolioRequest body, ResetPortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct);
                return ok ? Results.Ok(data) : Results.BadRequest(new { error = err });
            }));

        group.MapPost("/reconcile", async (ClaimsPrincipal user, ReconcilePortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () => Results.Ok(await useCase.ExecuteAsync(GetUid(user), ct))));

        group.MapPut("/assets/{ticker}/valuation", async (string ticker, ClaimsPrincipal user, UpdateAssetValuationRequest body, UpdateAssetValuationUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (ok, err, asset) = await useCase.ExecuteAsync(GetUid(user), ticker, body, ct);
                return ok ? Results.Ok(new { updated = true, asset }) : Results.BadRequest(new { error = err });
            }));
    }

    private static string GetUid(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? string.Empty;

    private static async Task<IResult> ExecuteSafeAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (FirestoreUnavailableException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
