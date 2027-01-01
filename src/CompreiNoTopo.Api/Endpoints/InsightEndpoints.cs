using CompreiNoTopo.Api.Security;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Insights;

namespace CompreiNoTopo.Api.Endpoints;

/// What the Bússola of the app reads and stores. These routes have no alias. Only the POST ones ask the model, and only when
/// there is no stored answer. The others answer with the AI off and do not count in the limit of the day.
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

        group.MapPost("/letters", (WriteLetterRequest body, HttpContext context, WriteLetter letters, CancellationToken ct) => AskAsync(context, async () =>
        {
            var answer = await letters.ExecuteAsync(Owner(context), body, ct);
            var written = answer is { Letter: not null, Stored: false };
            return (answer.Reason ?? Decision(answer.Stored), Results.Json(answer, statusCode: written ? 201 : 200));
        })).AsksTheModel<LetterResponse>().Produces<LetterResponse>(201);

        group.MapPost("/explanations", (ExplainRequest body, HttpContext context, ExplainAnswer explain, CancellationToken ct) => AskAsync(context, async () =>
        {
            var answer = await explain.ExecuteAsync(Owner(context), body, ct);
            return answer.Outcome switch
            {
                ExplanationOutcome.Answered => (Decision(answer.Explanation!.Stored), Results.Ok(answer.Explanation)),
                ExplanationOutcome.StaleRevision => ("stale_revision", Refused(409, "stale_revision", "A carteira mudou. Recarregue e peça de novo.")),
                ExplanationOutcome.NoFacts => ("no_facts", Refused(422, "no_facts", "Faltam os números desta resposta.")),
                _ => ("unknown_question", Refused(422, "unknown_question", "Pergunta desconhecida."))
            };
        })).AsksTheModel<ExplanationResponse>().Produces<InsightRefusal>(409).Produces<InsightRefusal>(422);

        group.MapPost("/theses/{ticker}/check", (string ticker, CheckThesisRequest? body, HttpContext context, CheckThesis check, CancellationToken ct) => AskAsync(context, async () =>
        {
            var answer = await check.ExecuteAsync(Owner(context), ReadingResults.CleanTicker(ticker), body?.Force == true, ct);
            return answer.Outcome switch
            {
                ThesisCheckOutcome.NoThesis => ("no_thesis", Refused(404, "no_thesis", "Não há tese gravada para este ativo.")),
                ThesisCheckOutcome.NotOwned => ("not_owned", Refused(404, "not_owned", "Este ativo não está na carteira.")),
                ThesisCheckOutcome.Changed => ("stale_version", Refused(409, "stale_version", "A tese mudou durante a conferência. Recarregue e confira de novo.")),
                ThesisCheckOutcome.Unknown => (CheckThesis.Unknown, Results.Ok(answer.Thesis)),
                _ => (Decision(answer.Outcome == ThesisCheckOutcome.Stored), Results.Ok(answer.Thesis))
            };
        })).AsksTheModel<Thesis>().Produces<InsightRefusal>(404).Produces<InsightRefusal>(409);

        group.MapPost("/earnings-notes/{ticker}", (string ticker, HttpContext context, ReadEarningsNote notes, CancellationToken ct) => AskAsync(context, async () =>
        {
            var answer = await notes.ExecuteAsync(Owner(context), ReadingResults.CleanTicker(ticker), ct);
            return (answer.Value is { } note ? Decision(note.Stored) : "unavailable",
                answer.ToResult("Balanço trimestral indisponível.", "Este ativo não publica balanço trimestral."));
        })).AsksTheModel<EarningsNoteResponse>().Produces<ReadingUnavailable>(404);
    }

    private static string Decision(bool stored) => stored ? "stored" : "generated";

    /// Records the decision and answers, or refuses with the reason.
    private static async Task<IResult> AskAsync(HttpContext context, Func<Task<(string Decision, IResult Result)>> ask)
    {
        try
        {
            var (decision, result) = await ask();
            AiEndpoints.Record(context, decision);
            return result;
        }
        catch (AnalysisUnavailableException error)
        {
            return AiEndpoints.Refused(context, error);
        }
        catch (PortfolioConflictException error)
        {
            return Refused(409, "portfolio_conflict", error.Message);
        }
    }

    private static RouteHandlerBuilder AsksTheModel<T>(this RouteHandlerBuilder route) =>
        route.Produces<T>().Produces<InsightRefusal>(429).Produces<InsightRefusal>(502).Produces(503);
}
