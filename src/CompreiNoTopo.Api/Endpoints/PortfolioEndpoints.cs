using CompreiNoTopo.Api.Configuration;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Api.Contracts;
using System.Security.Claims;
using CompreiNoTopo.Domain.Services;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;

namespace CompreiNoTopo.Api.Endpoints;

public static partial class PortfolioEndpoints
{
    public static void MapPortfolioEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/portfolio")
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("Carteira");

        MapPortfolioCatalog(group);

        group.MapGet("/fundamentals", async (HttpContext context, GetPortfolioUseCase useCase,
            IPortfolioIndicators official, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var snapshot = await useCase.ExecuteAsync(GetUid(context.User), ct);
            return Results.Ok(await official.Portfolio(snapshot, ct));
        })).ProducesPortfolioFundamentals();

        group.MapGet("/income-evidence", async (HttpContext context, GetPortfolioUseCase useCase,
            ProjectIncomeEvidence evidence, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (evidence.Archive is not { } archive)
                    return Results.NotFound(new { code = "instrument_release_unavailable" });
                var snapshot = await useCase.ExecuteAsync(GetUid(context.User), ct);
                return Results.Ok(await evidence.ExecuteAsync(archive, snapshot, ct));
            })).Produces<IncomeEvidenceResponse>().Produces(StatusCodes.Status404NotFound);

        group.MapGet("/benchmarks", async (IBenchmarkHistory history, CancellationToken ct) =>
            Results.Ok(new BenchmarkResponse(await history.AllAsync(ct)))).Produces<BenchmarkResponse>();

        group.MapGet("/summary", async (HttpContext context, QueryPortfolioOverview query, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                return Results.Ok(await query.SummaryAsync(GetUid(context.User), ct));
            })).Produces<PortfolioSummaryView>().Produces(409).Produces(503);

        group.MapGet("/positions", async (HttpContext context, QueryPortfolioOverview query,
            long revision, int? size, string? after, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var page = await query.PositionsAsync(GetUid(context.User), revision, size ?? 50, after, ct);
                return page == null ? Results.BadRequest(new { code = "invalid_position_page" }) : Results.Ok(page);
            })).Produces<PortfolioPositionPage>().Produces(400).Produces(409).Produces(503);

        group.MapGet("/wealth-daily", async (HttpContext context, QueryPortfolioOverview query,
            string? from, string? to, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var view = await query.WealthDailyAsync(GetUid(context.User), from, to, ct);
                return view == null ? Results.BadRequest(new { code = "invalid_wealth_period" }) : Results.Ok(view);
            })).Produces<WealthDailyView>().Produces(400).Produces(409).Produces(503);

        group.MapGet("/widget", async (HttpContext context, QueryPortfolioWidget query, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                // Of a failure, until there is an answer.
                context.Response.Headers.CacheControl = "private, no-store";
                object answer = await query.ExecuteAsync(GetUid(context.User), ct);
                // Kept only by the device, and always confirmed: another holder on it never gets this answer.
                context.Response.Headers.CacheControl = "private, no-cache";
                context.Response.Headers.Append("Vary", "Authorization");
                // The hour of a locked answer changes each time and says nothing new.
                var content = answer is PortfolioWidgetLock ? nameof(PortfolioWidgetLock) : answer;
                var tag = $"\"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes((GetUid(context.User), content),
                        new System.Text.Json.JsonSerializerOptions { IncludeFields = true })))[..32]}\"";
                context.Response.Headers.ETag = tag;
                return context.Request.Headers.IfNoneMatch.Contains(tag)
                    ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(answer);
            })).Produces<PortfolioWidgetView>().Produces(304).Produces(409).Produces(503);

        group.MapGet("/", async (HttpContext context, GetPortfolioUseCase useCase, IBenchmarkHistory history,
            ProjectIncomeEvidence evidence, PortfolioReportOptions reports, ISettings settings, bool? includeIncomeEvidence, string? returnsRevision, bool? useProjection, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var snapshot = await useCase.ExecuteAsync(GetUid(context.User), ct, includeAlerts: true,
                    useProjection: useProjection == true);
                if (returnsRevision != null && snapshot.ConsolidatedSummary?.Returns?.Revision != returnsRevision)
                {
                    if (snapshot.ConsolidatedSummary?.PriorReturns is not { } prior || prior.Revision != returnsRevision)
                        return Results.Conflict(new { code = "returns_revision_unavailable" });
                    snapshot = snapshot with
                    {
                        ConsolidatedSummary = ObservedReturns.Project(
                            snapshot.ConsolidatedSummary with { PriorReturns = snapshot.ConsolidatedSummary.Returns }, prior)
                    };
                }
                var risk = settings.Bool("flags.riskEnabled");
                var inputs = snapshot.ConsolidatedSummary?.Returns == null || !risk
                    ? null : await history.ForRiskAsync(reports.Inputs, ct);
                var withRisk = PortfolioRisk.Attach(snapshot, inputs, risk);
                var book = ManagementComparison.Attach(FireReference.Attach(withRisk, settings.Bool("flags.fireEnabled")));
                if (includeIncomeEvidence != true) return Results.Ok(book);
                var projection = await evidence.OptionalAsync(book, ct);
                return Results.Ok(PortfolioReadResponse.From(book, projection));
            })).Produces<PortfolioReadResponse>().Produces(StatusCodes.Status409Conflict);

        group.MapGet("/ledger", async (HttpContext context, QueryLedgerHandler handler, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                string? Param(string name) => context.Request.Query[name].FirstOrDefault()?.Trim();
                var filter = new LedgerFilter(Param("view") ?? "transactions", Param("from"), Param("to"),
                    Param("status"), Param("assetClass"), Param("source"), Param("instrument"), Param("q"),
                    int.TryParse(Param("size") ?? "50", out var size) ? size : 0);
                if (!filter.Valid) return Results.BadRequest(new { code = "invalid_ledger_filter" });
                try
                {
                    return Results.Ok(await handler.ExecuteAsync(
                        GetUid(context.User), filter, Param("cursor"), Param("exportQuery"), ct));
                }
                catch (LedgerRestartException) { return Results.Conflict(new { code = "ledger_restart_required" }); }
            }));

        group.MapPost("/tax-report/scenario", (TaxScenario scenario, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Sao_Paulo"));
            return scenario.Calculate(today) is { } result
                ? Results.Ok(result)
                : Results.BadRequest(new { code = "invalid_tax_scenario" });
        });

        static string? TaxSelection() => Environment.GetEnvironmentVariable("TAX_RECONCILIATION_PRODUCTS");

        group.MapPut("/tax-report/inputs", async (TaxUpdate update, HttpContext context,
            TaxPortfolioHandler handler, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            try
            {
                var report = await handler.SaveAsync(GetUid(context.User), update, TaxSelection(), ct);
                return report == null ? Results.BadRequest(new { code = "invalid_tax_inputs" }) : Results.Ok(report);
            }
            catch (InvalidDataException e)
            {
                return Results.BadRequest(new { code = "invalid_tax_inputs", message = e.Message });
            }
        })).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1048576));

        group.MapGet("/tax-report", async (int? year, HttpContext context, TaxPortfolioHandler handler, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var report = await handler.ReadAsync(GetUid(context.User), year, TaxSelection(), ct);
                return report == null ? Results.BadRequest(new { code = "invalid_tax_year" }) : Results.Ok(report);
            }));

        group.MapPost("/tax-report/reconcile", async (HttpContext context, TaxPortfolioHandler handler, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
                try
                {
                    var file = await context.Request.ReadFromJsonAsync<TaxFile15>(ct);
                    if (file == null) return Results.BadRequest();
                    return Results.Ok(await handler.ReconcileAsync(GetUid(context.User), file, TaxSelection(), ct));
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or OverflowException)
                {
                    return Results.BadRequest(new { code = "invalid_tax_document" });
                }
            })).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4194304));

        group.MapGet("/operations/{operationId}", async (string operationId, HttpContext context,
            IOperationReceipts repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!PortfolioAttempt.Valid(operationId)) return Results.BadRequest();
            var result = await repository.FindOperationAsync(GetUid(context.User), operationId, ct);
            return result == null ? Results.NotFound(new { code = "operation_not_found" }) : ReceiptResult(result);
        }));

        group.MapDelete("/operations/{operationId}", async (string operationId, HttpContext context,
            IOperationReceipts repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!PortfolioAttempt.Valid(operationId)) return Results.BadRequest();
            return ReceiptResult(await repository.CancelOperationAsync(GetUid(context.User), operationId, ct));
        }));

        group.MapPost("/transactions", async (HttpContext context, ClaimsPrincipal user, AddTransactionRequest body, AddTransactionUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct, Attempt(context, "add", body));
                return ok ? Results.Created($"/api/v1/portfolio/transactions/{data!.Transaction.Id}", data) : Results.BadRequest(new { error = err });
            }));

        // Corrects one row in place, in one revision. The row, its new content and the revision make the key.
        group.MapPut("/transactions/{id}", async (HttpContext context, string id, ClaimsPrincipal user, EditTransactionRequest body, EditTransactionUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                if (Attempt(context, EditTransactionUseCase.Action, EditTransactionUseCase.Intent(id, body)) is not { ExpectedRevision: not null } attempt)
                    throw new MissingPreconditionException();
                var (found, err, data) = await useCase.ExecuteAsync(GetUid(user), id, body, attempt, ct);
                return !found ? Results.NotFound(new { error = $"Transação '{id}' não encontrada." }) :
                    err != null ? Results.BadRequest(new { error = err }) : Results.Ok(data);
            })).Produces<EditTransactionResponse>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict).Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status428PreconditionRequired).Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapDelete("/transactions/{id}", async (HttpContext context, string id, ClaimsPrincipal user, DeleteTransactionUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (found, data) = await useCase.ExecuteAsync(GetUid(user), id, ct, Attempt(context, "delete", id));
                return found ? Results.Ok(data) : Results.NotFound(new { error = $"Transação '{id}' não encontrada." });
            })).Produces<DeleteTransactionResponse>().Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict).Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPut("/targets", async (HttpContext context, ClaimsPrincipal user, UpdateTargetsRequest body, UpdateClassTargetsUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var token = context.Request.Headers.IfMatch.ToString().Trim();
                if (token.Length < 3 || token[0] != '"' || token[^1] != '"' || !long.TryParse(token[1..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var expected))
                    return Results.Json(new { error = "Atualize a carteira para obter a revisão das metas." }, statusCode: 428);
                var result = await useCase.ExecuteAsync(GetUid(user), body, expected, ct);
                if (result.TargetRevision < 0) return Results.BadRequest(result);
                context.Response.Headers.ETag = $"\"{result.TargetRevision}\"";
                if (!result.Updated) return Results.Conflict(result);
                return Results.Ok(new { result.Updated, result.TargetRevision, result.ClassTargets, updatedAt = DateTimeOffset.UtcNow.ToString("O") });
            }));

        group.MapGet("/imports/{id}", async (HttpContext context, string id, IImportProgress repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (!PortfolioAttempt.Valid(id)) return Results.BadRequest();
                var progress = await repository.ReadImportAsync(GetUid(context.User), id, ct);
                return progress == null ? Results.NotFound(new { code = "import_not_found" }) : Results.Ok(progress);
            }));

        // A plan statement of any supported issuer: the raw PDF body, read in memory and discarded.
        // The issuer is detected from the file, or named in ?source=.
        group.MapPost("/statements/preview", async (HttpContext context, PreviewStatementHandler handler,
            StatementSources sources, CancellationToken ct) => await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var source = context.Request.Query["source"].FirstOrDefault()?.Trim();
                if (source != null && !sources.Knows(source)) return Results.BadRequest(new { code = "unknown_source" });
                if (StatementMode(context) is not { } migrate) return Results.BadRequest(new { code = "unknown_mode" });
                if (await ReadStatement(context, ct) is not { } pdf) return Results.BadRequest(new { code = "invalid_statement" });
                return Results.Ok(await handler.ExecuteAsync(GetUid(context.User), pdf, source, ct, migrate));
            })).Produces<StatementPreview>().Produces(StatusCodes.Status400BadRequest);

        // Records only what the preview shows as new, against the revision of that preview.
        // ?mode=migrate also takes out the rows the statement replaces and keeps a copy of them.
        group.MapPost("/statements/import", async (HttpContext context, ImportStatementUseCase useCase,
            StatementSources sources, CancellationToken ct) => await ExecuteSafeAsync(async () =>
            {
                CheckImportEnabled(context);
                var source = context.Request.Query["source"].FirstOrDefault()?.Trim();
                if (source != null && !sources.Knows(source)) return Results.BadRequest(new { code = "unknown_source" });
                if (StatementMode(context) is not { } migrate) return Results.BadRequest(new { code = "unknown_mode" });
                if (await ReadStatement(context, ct) is not { } pdf) return Results.BadRequest(new { code = "invalid_statement" });
                if (Attempt(context, ImportStatementUseCase.Action, ImportStatementUseCase.Intent(source, pdf, migrate)) is not
                    { ExpectedRevision: not null } attempt)
                    throw new MissingPreconditionException();
                var result = await useCase.ExecuteAsync(GetUid(context.User), pdf, source, attempt, ct, migrate);
                return result.Ok ? Results.Ok(result) : Results.Conflict(result);
            })).Produces<StatementImportResult>().Produces<StatementImportResult>(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status428PreconditionRequired);

        // Undoes a migration by the id of its operation: its rows leave and the copy comes back.
        group.MapPost("/statements/migrations/{id}/revert", async (HttpContext context, string id,
            ImportStatementUseCase useCase, CancellationToken ct) => await ExecuteSafeAsync(async () =>
            {
                CheckImportEnabled(context);
                if (!PortfolioAttempt.Valid(id)) return Results.NotFound();
                if (Attempt(context, ImportStatementUseCase.RevertAction, id) is not { ExpectedRevision: not null } attempt)
                    throw new MissingPreconditionException();
                var result = await useCase.RevertAsync(GetUid(context.User), id, attempt, ct);
                return result.Ok ? Results.Ok(result) : Results.NotFound();
            })).Produces<StatementRevertResult>().Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status428PreconditionRequired);

        group.MapPost("/imports/{id}", async (HttpContext context, string id, ImportBatch body,
            ImportBatchUseCase useCase, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            CheckImportEnabled(context);
            return Results.Ok(await useCase.ExecuteAsync(GetUid(context.User), id, body, ct));
        }));

        group.MapPost("/import", async (HttpContext context, ClaimsPrincipal user, ImportPortfolioRequest body, ImportPortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                CheckImportEnabled(context);
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct, Attempt(context, "import", body));
                return ok ? Results.Ok(data) : Results.BadRequest(new { error = err });
            }));

        group.MapGet("/export", async (string? format, ClaimsPrincipal user, ExportPortfolioUseCase useCase, HttpResponse response, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                response.Headers.CacheControl = "private, no-store";
                var result = await useCase.ExecuteAsync(GetUid(user), format, ct);
                response.Headers.ContentDisposition = $"attachment; filename=\"{result.FileName}\"";
                return Results.File(Encoding.UTF8.GetBytes(result.Content), result.ContentType, result.FileName);
            }));

        group.MapGet("/reset/{id}", async (string id, HttpContext context, IPortfolioRecovery repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (!ValidPreview(id)) return Results.BadRequest();
                var status = await repository.ResetStatusAsync(GetUid(context.User), id, ct);
                return status == null ? Results.NotFound() : Results.Ok(status);
            }));

        group.MapPost("/reset/{id}/restore", async (string id, HttpContext context, ResetPortfolioRequest body,
            IPortfolioRecovery repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!ValidPreview(id) || body.ConfirmPhrase != "RESTAURAR") return Results.BadRequest();
            return Results.Ok(await repository.RestoreAsync(GetUid(context.User), id, ct));
        }));

        group.MapPost("/reset", async (HttpContext context, ClaimsPrincipal user, ResetPortfolioRequest body, ResetPortfolioUseCase useCase, IPortfolioRecovery repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var id = context.Request.Headers["Idempotency-Key"].ToString();
                if (!ValidPreview(id) || !long.TryParse(context.Request.Headers["X-Expected-Revision"], out var revision) || revision < 0)
                    return Results.Conflict(new { error = "Atualize o aplicativo e confira a revisão antes de zerar." });
                if (body.ConfirmPhrase?.Trim() == CompreiNoTopo.Domain.Enums.PortfolioConstants.ResetConfirmPhrase &&
                    await repository.ResumeResetAsync(GetUid(user), id, revision, ct) is { } resumed)
                    return Results.Ok(resumed);
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct, id, revision);
                return ok ? Results.Ok(data) : Results.BadRequest(new { error = err });
            }));

        group.MapPost("/reconcile", async (HttpContext context, ReconcilePortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () => Results.Ok(await useCase.ExecuteAsync(GetUid(context.User), ct,
                Attempt(context, "reconcile", "reconcile")))));

        group.MapPut("/assets/{ticker}/valuation", async (string ticker, HttpContext context, UpdateAssetValuationRequest body, UpdateAssetValuationUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var query = context.Request.Query;
                if (!bool.TryParse(query["preview"].FirstOrDefault() ?? "false", out var preview) ||
                   !long.TryParse(query["restore"].FirstOrDefault() ?? "-1", out var restore) ||
                   !long.TryParse(query["expected"].FirstOrDefault() ?? "-1", out var expected) ||
                   query.ContainsKey("restore") && (restore < 0 || expected < 0) || query.ContainsKey("expected") && expected < 0)
                    return Results.BadRequest(new { error = "Versão inválida." });
                var intent = new ValuationIntent(ticker.Trim().ToUpperInvariant(), body, restore < 0 ? null : restore,
                    expected < 0 ? null : expected, query["maturity"].FirstOrDefault());
                var attempt = preview ? null : Attempt(context, "valuation", intent);
                var (ok, err, asset, receipt) = await useCase.ExecuteAsync(GetUid(context.User), ticker, body, ct,
                    preview, intent.Restore, intent.Expected, intent.Maturity, attempt);
                if (!ok) return Results.BadRequest(new { error = err });
                return receipt == null ? Results.Ok(new { updated = !preview, asset }) : Results.Ok(new { updated = true, asset, receipt });
            }));
    }

    private sealed class InvalidAttemptException : Exception;
    private sealed class MissingPreconditionException : Exception;

    private const int MaxStatementBytes = 5 * 1024 * 1024;

    // Absent or "append" only adds. "migrate" also replaces rows. Anything else is refused.
    private static bool? StatementMode(HttpContext context) => context.Request.Query["mode"].FirstOrDefault()?.Trim() switch
    {
        null or "" or "append" => false,
        "migrate" => true,
        _ => null
    };

    private static async Task<MemoryStream?> ReadStatement(HttpContext context, CancellationToken ct)
    {
        if (context.Request.ContentType?.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase) != true ||
            context.Request.ContentLength > MaxStatementBytes) return null;
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxStatementBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length < 5) return null;
        buffer.Position = 0;
        return buffer;
    }

    private static void CheckImportEnabled(HttpContext context)
    {
        if (context.RequestServices.GetRequiredService<ISettings>().Bool("flags.pauseImports"))
            throw new FirestoreUnavailableException("Importações pausadas. Consulte o progresso.");
    }

    private static bool ValidPreview(string id) => id.Length == 64 && id.All(char.IsAsciiHexDigitUpper);

    private static PortfolioAttempt? Attempt(HttpContext context, string action, object payload)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        if (context.RequestServices.GetRequiredService<ISettings>().Bool("flags.pauseTransactions"))
            throw new FirestoreUnavailableException("Lançamentos temporariamente pausados. Consulte o estado da tentativa.");
        var headers = context.Request.Headers;
        if (config.GetValue<bool>("Portfolio:RequireVersionedCommands") &&
            (!headers.ContainsKey("Idempotency-Key") || !headers.ContainsKey("X-Expected-Revision")))
            throw new MissingPreconditionException();
        if (!headers.TryGetValue("Idempotency-Key", out var id))
        {
            if (headers.ContainsKey("X-Expected-Revision")) throw new InvalidAttemptException();
            return null;
        }
        if (!PortfolioAttempt.Valid(id.ToString())) throw new InvalidAttemptException();
        long? expected = null;
        if (headers.TryGetValue("X-Expected-Revision", out var value))
        {
            if (!long.TryParse(value, out var revision) || revision < 0) throw new InvalidAttemptException();
            expected = revision;
        }
        return PortfolioAttempt.Create(id.ToString(), action, payload, expected);
    }

    private static IResult ReceiptResult(OperationReceipt receipt) => receipt.Expired
        ? Results.Json(new { code = "operation_expired" }, statusCode: 410)
        : Results.Ok(new { receipt });

    private static string GetUid(ClaimsPrincipal user) =>
        Security.AccessMatrix.Subject(user) ?? throw new InvalidOperationException("Titular ausente.");

    private static async Task<IResult> ExecuteSafeAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (MissingPreconditionException)
        {
            return Results.Json(new { code = "operation_precondition_required" }, statusCode: 428);
        }
        catch (InvalidAttemptException)
        {
            return Results.BadRequest(new { code = "invalid_operation" });
        }
        catch (OperationReplayException ex)
        {
            return ReceiptResult(ex.Receipt);
        }
        catch (PortfolioConflictException ex)
        {
            return Results.Conflict(new { code = "portfolio_conflict", error = ex.Message });
        }
        catch (TransactionRefusedException ex)
        {
            return Results.Json(new { code = ex.Code, reason = ex.Reason, error = ex.Message },
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (FirestoreUnavailableException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
