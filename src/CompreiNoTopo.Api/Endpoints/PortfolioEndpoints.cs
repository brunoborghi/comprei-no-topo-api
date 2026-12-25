using System.Security.Claims;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Domain.Services;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;

namespace CompreiNoTopo.Api.Endpoints;

public static class PortfolioEndpoints
{
    private static readonly Lazy<CompreiNoTopo.Domain.Services.RiskInputs?> RiskInputs = new(() =>
    {
        var json = Environment.GetEnvironmentVariable("CNT_RISK_INPUTS");
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<CompreiNoTopo.Domain.Services.RiskInputs>(json, System.Text.Json.JsonSerializerOptions.Web);
        }
        catch (System.Text.Json.JsonException)
        {
            Console.Error.WriteLine("CNT_RISK_INPUTS inválido. Referências de risco desativadas.");
            return null;
        }
    });
    public static void MapPortfolioEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/portfolio")
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("Carteira")
            .AddEndpointFilter((context, next) =>
            {
                var http = context.HttpContext;
                http.RequestServices.GetRequiredService<PortfolioFundamentalsWorker>().Register(GetUid(http.User));
                return next(context);
            });

        group.MapGet("/fundamentals", async (HttpContext context, GetPortfolioUseCase useCase,
            OfficialMarketCollector official, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var snapshot = await useCase.ExecuteAsync(GetUid(context.User),ct);
            return Results.Ok(await official.Portfolio(snapshot,ct));
        }));

        group.MapGet("/income-evidence", async (HttpContext context, GetPortfolioUseCase useCase, CompreiNoTopo.Application.Abstractions.ITreasuryPriceProvider market, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (InstrumentRelease.Active is not { } archive)
                    return Results.NotFound(new { code = "instrument_release_unavailable" });
                var snapshot = await useCase.ExecuteAsync(GetUid(context.User), ct);
                var tickers = snapshot.Transactions.Select(t => t.Ticker).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var evidence = archive.Project(snapshot.Transactions, DateOnly.FromDateTime(DateTime.UtcNow));
                var rates = await market.GetDailyPtaxSalesAsync(ct);
                var instruments = archive.Observations.Where(o => tickers.Contains(o.Symbol)).ToArray();
                var isins = instruments.SelectMany(o => o.Identities).Select(i => i[1]).ToHashSet();
                return Results.Ok(new
                {
                    version = InstrumentRelease.Version,
                    archive.Parent,
                    archive.Through,
                    instruments,
                    transitions = archive.Transitions.Where(t => tickers.Contains(t.Last[1]) || tickers.Contains(t.First[1])),
                    review = archive.Blocked.Where(k => isins.Contains(k.Split('/')[0])),
                    evidence,
                    revision = snapshot.Coverage?.Revision,
                    paymentHistory = TwrPrivateRelease.History(GetUid(context.User), snapshot, evidence),
                    stockPayments = TwrPrivateRelease.StockPayments(GetUid(context.User), snapshot.Transactions)
                        .GroupBy(e => new { e.Ticker, e.Date })
                        .Select(g => new { g.Key.Ticker, g.Key.Date, netBrl = g.Sum(e => e.NetTotalBrl) }).ToArray(),
                    contributions = IncomeContribution.Calculate(evidence, snapshot.ConsolidatedSummary?.Returns, rates),
                    liquidations = evidence.Select(LiquidationBreakdown.From).OfType<LiquidationBreakdown>(),
                    configuredPriceVersion = ReturnPriceRelease.Version,
                    configuredMonthVersion = MonthlyRelease.Version,
                    equityVersion = EquityRelease.Version,
                    estimatedGrossMonths = EquityRelease.Active.Value?.Estimate(evidence, snapshot.ConsolidatedSummary?.Returns, rates),
                    managementOnly = true
                });
            }));
        group.MapGet("/benchmarks", async (BenchmarkHistory history, CancellationToken ct) =>
            Results.Ok(new { indices = await history.AllAsync(ct) }));

        group.MapGet("/", async (HttpContext context, GetPortfolioUseCase useCase, BenchmarkHistory history, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var snapshot = await useCase.ExecuteAsync(GetUid(context.User), ct);
                var revision = context.Request.Query["returnsRevision"].FirstOrDefault();
                var inputs = snapshot.ConsolidatedSummary?.Returns == null || Environment.GetEnvironmentVariable("CNT_DISABLE_RISK") == "1"
                    ? RiskInputs.Value : await history.ForRiskAsync(RiskInputs.Value, ct);
                if (revision == null || snapshot.ConsolidatedSummary?.Returns?.Revision == revision) return Results.Ok(ManagementComparison.Attach(FireReference.Attach(PortfolioRisk.Attach(snapshot, inputs))));
                if (snapshot.ConsolidatedSummary?.PriorReturns is not { } prior || prior.Revision != revision)
                    return Results.Conflict(new { code = "returns_revision_unavailable" });
                return Results.Ok(ManagementComparison.Attach(FireReference.Attach(PortfolioRisk.Attach(snapshot with
                {
                    ConsolidatedSummary = CompreiNoTopo.Domain.Services.ObservedReturns.Project(
                    snapshot.ConsolidatedSummary with { PriorReturns = snapshot.ConsolidatedSummary.Returns }, prior)
                }, inputs))));
            }));

        group.MapGet("/ledger", async (HttpContext context, IPortfolioRepository repository,
            ISharedMarketRepository market, ITreasuryPriceProvider treasury, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                string? Param(string name) => context.Request.Query[name].FirstOrDefault()?.Trim();
                var filter = new LedgerFilter(Param("view") ?? "transactions", Param("from"), Param("to"),
                    Param("status"), Param("assetClass"), Param("source"), Param("instrument"), Param("q"),
                    int.TryParse(Param("size") ?? "50", out var size) ? size : 0);
                if (!filter.Valid) return Results.BadRequest(new { code = "invalid_ledger_filter" });
                var uid = GetUid(context.User);
                var data = (await repository.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent();
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Sao_Paulo"));
                try
                {
                    var sources = filter.View == "transactions" ? null : await LedgerQuery.ReadMarketAsync(data, market, treasury, ct);
                    return Results.Ok(LedgerQuery.Build(data, uid, today, filter, sources, Param("cursor"), Param("exportQuery")));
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

        group.MapPut("/tax-report/inputs", async (TaxUpdate update, HttpContext context,
            IPortfolioRepository repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Sao_Paulo"));
            if (update.Year is not (2025 or 2026) || update.Year > today.Year || update.Inputs == null)
                return Results.BadRequest(new { code = "invalid_tax_inputs" });
            var uid = GetUid(context.User);
            var snapshot = (await repository.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent();
            if (update.Revision != snapshot.Coverage!.Revision)
                throw new PortfolioConflictException("A carteira mudou. Atualize os dados.");
            try { update.Inputs.Validate(snapshot, today); }
            catch (InvalidDataException e)
            {
                return Results.BadRequest(new { code = "invalid_tax_inputs", message = e.Message });
            }
            var report = TaxReport.Build(snapshot, uid, update.Year, today,
                update.Inputs with { Version = checked(update.Inputs.Version + 1) });
            await repository.SaveTaxInputsAsync(uid, snapshot.Coverage, update.Inputs, ct);
            return Results.Ok(WithDocuments(snapshot, report));
        })).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1048576));

        static TaxReport WithDocuments(CompreiNoTopo.Domain.Entities.PortfolioSnapshot snapshot, TaxReport report) =>
            report.Year is 2025 or 2026 && Environment.GetEnvironmentVariable("TAX_RECONCILIATION_PRODUCTS") != "off"
                ? report with { ReconciliationTemplate = TaxReconciliation.Template(snapshot, report.Year, report.AsOf) }
                : report;

        group.MapGet("/tax-report", async (int? year, HttpContext context, IPortfolioRepository repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Sao_Paulo"));
                if (year is < 1900 || year > today.Year) return Results.BadRequest(new { code = "invalid_tax_year" });
                var uid = GetUid(context.User);
                var snapshot = await repository.ReadCompleteAsync(uid, ct);
                var period = year ?? today.Year - 1;
                var inputs = period is 2025 or 2026
                    ? await repository.ReadTaxInputsAsync(uid, snapshot.RequireComplete(uid).Coverage!.ImportEpoch, ct) : null;
                return Results.Ok(WithDocuments(snapshot, TaxReport.Build(snapshot, uid, period, today, inputs)));
            }));

        group.MapPost("/tax-report/reconcile", async (HttpContext context, IPortfolioRepository repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
                try
                {
                    var file = await context.Request.ReadFromJsonAsync<TaxFile15>(ct);
                    if (file == null) return Results.BadRequest();
                    var uid = GetUid(context.User);
                    var snapshot = await repository.ReadCompleteAsync(uid, ct);
                    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Sao_Paulo"));
                    return Results.Ok(TaxReconciliation.Build(snapshot, uid, file, today,
                        Environment.GetEnvironmentVariable("TAX_RECONCILIATION_PRODUCTS"),
                        await repository.ReadTaxInputsAsync(uid, snapshot.RequireComplete(uid).Coverage!.ImportEpoch, ct)));
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or OverflowException)
                {
                    return Results.BadRequest(new { code = "invalid_tax_document" });
                }
            })).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4194304));

        group.MapGet("/operations/{operationId}", async (string operationId, HttpContext context,
            IPortfolioRepository repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!PortfolioAttempt.Valid(operationId)) return Results.BadRequest();
            var result = await repository.FindOperationAsync(GetUid(context.User), operationId, ct);
            return result == null ? Results.NotFound(new { code = "operation_not_found" }) : ReceiptResult(result);
        }));

        group.MapDelete("/operations/{operationId}", async (string operationId, HttpContext context,
            IPortfolioRepository repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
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

        group.MapDelete("/transactions/{id}", async (HttpContext context, string id, ClaimsPrincipal user, DeleteTransactionUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var (found, data) = await useCase.ExecuteAsync(GetUid(user), id, ct, Attempt(context, "delete", id));
                return found ? Results.Ok(data) : Results.NotFound(new { error = $"Transação '{id}' não encontrada." });
            }));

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

        group.MapGet("/imports/{id}", async (HttpContext context, string id, IPortfolioRepository repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (!PortfolioAttempt.Valid(id)) return Results.BadRequest();
                var progress = await repository.ReadImportAsync(GetUid(context.User), id, ct);
                return progress == null ? Results.NotFound(new { code = "import_not_found" }) : Results.Ok(progress);
            }));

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
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct);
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

        group.MapGet("/reset/{id}", async (string id, HttpContext context, IPortfolioRepository repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                if (!ValidPreview(id)) return Results.BadRequest();
                var status = await repository.ResetStatusAsync(GetUid(context.User), id, ct);
                return status == null ? Results.NotFound() : Results.Ok(status);
            }));

        group.MapPost("/reset/{id}/restore", async (string id, HttpContext context, ResetPortfolioRequest body,
            IPortfolioRepository repository, CancellationToken ct) => await ExecuteSafeAsync(async () =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!ValidPreview(id) || body.ConfirmPhrase != "RESTAURAR") return Results.BadRequest();
            return Results.Ok(await repository.RestoreAsync(GetUid(context.User), id, ct));
        }));

        group.MapPost("/reset", async (HttpContext context, ClaimsPrincipal user, ResetPortfolioRequest body, ResetPortfolioUseCase useCase, IPortfolioRepository repository, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var id = context.Request.Headers["Idempotency-Key"].ToString();
                if (!ValidPreview(id) || !long.TryParse(context.Request.Headers["X-Expected-Revision"], out var revision))
                    return Results.Conflict(new { error = "Atualize o aplicativo e confira a revisão antes de zerar." });
                if (body.ConfirmPhrase?.Trim() == CompreiNoTopo.Domain.Enums.PortfolioConstants.ResetConfirmPhrase &&
                    await repository.ResumeResetAsync(GetUid(user), id, revision, ct) is { } resumed)
                    return Results.Ok(resumed);
                var (ok, err, data) = await useCase.ExecuteAsync(GetUid(user), body, ct, id, revision);
                return ok ? Results.Ok(data) : Results.BadRequest(new { error = err });
            }));

        group.MapPost("/reconcile", async (ClaimsPrincipal user, ReconcilePortfolioUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () => Results.Ok(await useCase.ExecuteAsync(GetUid(user), ct))));

        group.MapPut("/assets/{ticker}/valuation", async (string ticker, HttpContext context, UpdateAssetValuationRequest body, UpdateAssetValuationUseCase useCase, CancellationToken ct) =>
            await ExecuteSafeAsync(async () =>
            {
                var query = context.Request.Query;
                if (!bool.TryParse(query["preview"].FirstOrDefault() ?? "false", out var preview) ||
                   !long.TryParse(query["restore"].FirstOrDefault() ?? "-1", out var restore) ||
                   !long.TryParse(query["expected"].FirstOrDefault() ?? "-1", out var expected) ||
                   query.ContainsKey("restore") && (restore < 0 || expected < 0) || query.ContainsKey("expected") && expected < 0)
                    return Results.BadRequest(new { error = "Versão inválida." });
                var (ok, err, asset) = await useCase.ExecuteAsync(GetUid(context.User), ticker, body, ct, preview,
                    restore < 0 ? null : restore, expected < 0 ? null : expected, query["maturity"].FirstOrDefault());
                return ok ? Results.Ok(new { updated = !preview, asset }) : Results.BadRequest(new { error = err });
            }));
    }

    private sealed class InvalidAttemptException : Exception;

    private static void CheckImportEnabled(HttpContext context)
    {
        if (context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("Portfolio:PauseImports"))
            throw new FirestoreUnavailableException("Importações pausadas. Consulte o progresso.");
    }

    private static bool ValidPreview(string id) => id.Length == 64 && id.All(char.IsAsciiHexDigitUpper);

    private static PortfolioAttempt? Attempt(HttpContext context, string action, object payload)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("Portfolio:PauseTransactions"))
            throw new FirestoreUnavailableException("Lançamentos temporariamente pausados. Consulte o estado da tentativa.");
        var headers = context.Request.Headers;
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
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? string.Empty;

    private static async Task<IResult> ExecuteSafeAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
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
        catch (FirestoreUnavailableException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
