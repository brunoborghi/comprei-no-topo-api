using CompreiNoTopo.Api.Security;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Insights;

namespace CompreiNoTopo.Api.Endpoints;

/// What the Bússola of the app reads and stores. These routes have no alias. None of the ones here asks the model,
/// so they answer with the AI off and do not count in the limit of the day.
public static class InsightEndpoints
{
    private static string Owner(HttpContext context) =>
        AccessMatrix.Subject(context.User) ?? throw new InvalidOperationException("Titular ausente.");

    private static IResult Refused(int status, string reason, string error) => Results.Json(new InsightRefusal(reason, error), statusCode: status);

    public static void MapInsightEndpoints(this WebApplication app)
    {
        var group = app.AiGroup("/api/v1/ai").RequireRateLimiting("ai");

        group.MapGet("/budget", async (HttpContext context, QueryAiBudget budget, CancellationToken ct) =>
            Results.Ok(await budget.ExecuteAsync(Owner(context), ct)))
            .Produces<AiBudgetResponse>().Produces(503);

        group.MapGet("/letters", async (int? limit, HttpContext context, ReadLetters letters, CancellationToken ct) =>
            limit is < 1 or > ReadLetters.Kept
                ? Refused(400, "invalid_limit", $"Peça de 1 a {ReadLetters.Kept} cartas.")
                : Results.Ok(await letters.ExecuteAsync(Owner(context), limit ?? ReadLetters.Kept, ct)))
            .Produces<LettersResponse>().Produces<InsightRefusal>(400).Produces(503);

        group.MapGet("/findings/seen", async (HttpContext context, TrackSeenFindings seen, CancellationToken ct) =>
            Results.Ok(await seen.ReadAsync(Owner(context), ct)))
            .Produces<SeenFindingsResponse>().Produces(503);

        group.MapPut("/findings/seen", async (SeenFindingsRequest body, HttpContext context, TrackSeenFindings seen, CancellationToken ct) =>
            Results.Ok(await seen.MarkAsync(Owner(context), body, ct)))
            .Produces<SeenFindingsResponse>().Produces(503);

        group.MapGet("/theses", async (HttpContext context, ManageTheses theses, CancellationToken ct) =>
            Results.Ok(await theses.ListAsync(Owner(context), ct)))
            .Produces<ThesesResponse>().Produces(503);

        group.MapPut("/theses/{ticker}", async (string ticker, SaveThesisRequest body, HttpContext context, ManageTheses theses, CancellationToken ct) =>
        {
            var saved = await theses.SaveAsync(Owner(context), ReadingResults.CleanTicker(ticker), body, ct);
            return saved.Outcome switch
            {
                ThesisOutcome.Saved => Results.Ok(saved.Thesis),
                ThesisOutcome.Conflict => Refused(409, "stale_version", "A tese mudou em outro aparelho. Recarregue e edite de novo."),
                ThesisOutcome.TooMany => Refused(422, "too_many", $"O limite é de {ManageTheses.Kept} teses. Apague uma para gravar outra."),
                ThesisOutcome.InvalidTicker => Refused(422, "invalid_ticker", "Código de ativo inválido."),
                _ => Refused(422, "invalid_text", $"Escreva de 1 a {ManageTheses.MaxText} caracteres, em uma linha só.")
            };
        }).Produces<Thesis>().Produces<InsightRefusal>(409).Produces<InsightRefusal>(422).Produces(503);

        group.MapDelete("/theses/{ticker}", async (string ticker, HttpContext context, ManageTheses theses, CancellationToken ct) =>
        {
            await theses.DeleteAsync(Owner(context), ReadingResults.CleanTicker(ticker), ct);
            return Results.NoContent();
        }).Produces(204).Produces(503);
    }
}
