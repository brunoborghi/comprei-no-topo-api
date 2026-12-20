using System.Security.Claims;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Intelligence;

namespace CompreiNoTopo.Api.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        var adminGroup = app.MapGroup("/api/v1/admin")
            .RequireAuthorization("AdminInvestor")
            .RequireRateLimiting("api")
            .WithTags("Administração");

        // Ingestão administrativa de dumps de mercado (v1 + rota legada também protegida por AdminInvestor)
        Delegate ingestHandler = async (HttpRequest req, ClaimsPrincipal user, DadosDeMercadoService ddm, ISharedMarketRepository sharedRepo, CancellationToken ct) =>
        {
            var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
            var contentType = (req.ContentType ?? string.Empty).ToLowerInvariant();
            bool ok;
            string? err;
            object? result;

            if (contentType.Contains("application/json"))
            {
                var body = await req.ReadFromJsonAsync<DumpIngestJsonRequest>(ct);
                if (body is null)
                    return Results.BadRequest(new { error = "Payload JSON inválido." });

                byte[]? bytes = null;
                if (!string.IsNullOrWhiteSpace(body.ContentBase64))
                {
                    try { bytes = Convert.FromBase64String(body.ContentBase64); }
                    catch { return Results.BadRequest(new { error = "Conteúdo Base64 inválido." }); }
                }
                (ok, err, result) = ddm.IngestPayload(body.FileName ?? "dump.jsonl", body.DatasetType, bytes, body.Lines);
            }
            else
            {
                if (req.ContentLength is > 50L * 1024 * 1024)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

                using var ms = new MemoryStream();
                await req.Body.CopyToAsync(ms, ct);
                var fileName = req.Headers["X-File-Name"].FirstOrDefault() ?? "dump.jsonl.zip";
                var datasetType = req.Headers["X-Dataset-Type"].FirstOrDefault();
                (ok, err, result) = ddm.IngestPayload(fileName, datasetType, ms.ToArray(), null);
            }

            if (!ok) return Results.BadRequest(new { error = err });

            // Persiste manifesto compartilhado em /market/shared/snapshots/dump_manifest quando ADC disponível
            if (sharedRepo.IsConfigured)
            {
                var status = ddm.GetDumpStatus();
                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    SnapshotKey: "dump_manifest",
                    Source: "dump",
                    Summary: new Dictionary<string, object?>
                    {
                        ["loadedCount"] = status.LoadedCount,
                        ["totalRecordsIndexed"] = status.TotalRecordsIndexed,
                        ["updatedAt"] = status.UpdatedAt
                    },
                    RecordCount: status.TotalRecordsIndexed,
                    UpdatedBy: adminEmail,
                    UpdatedAt: DateTimeOffset.UtcNow.ToString("O")), ct);
            }

            return Results.Ok(result);
        };

        adminGroup.MapPost("/market/dumps/ingest", ingestHandler);
        app.MapPost("/api/market/dumps/ingest", ingestHandler)
            .RequireAuthorization("AdminInvestor")
            .RequireRateLimiting("api")
            .WithTags("Administração")
            .ExcludeFromDescription();

        // Atualizar snapshots globais compartilhados em /market/shared/snapshots/*
        adminGroup.MapPost("/market/snapshots/refresh", async (
            ClaimsPrincipal user,
            DadosDeMercadoService ddm,
            ISharedMarketRepository sharedRepo,
            CancellationToken ct) =>
        {
            var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
            var macroTask = ddm.GetMacroAsync(ct);
            var treasuryTask = ddm.GetTreasuryAsync(ct);
            var flowTask = ddm.GetInvestorFlowAsync("12m", ct);
            await Task.WhenAll(macroTask, treasuryTask, flowTask);

            var persisted = false;
            if (sharedRepo.IsConfigured)
            {
                var now = DateTimeOffset.UtcNow.ToString("O");
                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    "macro",
                    macroTask.Result.Source,
                    new Dictionary<string, object?>
                    {
                        ["selicPct"] = macroTask.Result.CurrentRates.SelicPct,
                        ["cdiPct"] = macroTask.Result.CurrentRates.CdiPct,
                        ["ipca12mPct"] = macroTask.Result.CurrentRates.Ipca12mPct,
                        ["usdBrl"] = macroTask.Result.CurrentRates.UsdBrl,
                        ["referenceDate"] = macroTask.Result.ReferenceDate
                    },
                    macroTask.Result.Focus.Count,
                    adminEmail,
                    now), ct);

                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    "treasury",
                    treasuryTask.Result.Source,
                    new Dictionary<string, object?>
                    {
                        ["bondsCount"] = treasuryTask.Result.Bonds.Count,
                        ["updatedAt"] = treasuryTask.Result.UpdatedAt
                    },
                    treasuryTask.Result.Bonds.Count,
                    adminEmail,
                    now), ct);

                await sharedRepo.SaveSnapshotAsync(new SharedMarketSnapshot(
                    "investor_flow",
                    flowTask.Result.Source,
                    new Dictionary<string, object?>
                    {
                        ["foreignMn"] = flowTask.Result.TotalsMn.ForeignMn,
                        ["institutionalMn"] = flowTask.Result.TotalsMn.InstitutionalMn,
                        ["individualMn"] = flowTask.Result.TotalsMn.IndividualMn,
                        ["pointsCount"] = flowTask.Result.Series.Count
                    },
                    flowTask.Result.Series.Count,
                    adminEmail,
                    now), ct);
                persisted = true;
            }

            return Results.Ok(new
            {
                refreshed = true,
                persistedToFirestore = persisted,
                updatedBy = adminEmail,
                updatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });

        // Curadoria manual de ativo no catálogo compartilhado
        adminGroup.MapPut("/market/catalog/{ticker}", async (
            string ticker,
            UpsertCatalogEntryRequest body,
            ClaimsPrincipal user,
            ISharedMarketRepository sharedRepo,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(ticker) || string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(new { error = "Ticker e nome são obrigatórios." });

            try
            {
                var adminEmail = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email");
                var entry = new SharedCatalogEntry(
                    Ticker: ticker.Trim().ToUpperInvariant(),
                    Name: body.Name.Trim(),
                    AssetClass: body.AssetClass.Trim(),
                    Sector: body.Sector.Trim(),
                    Currency: body.Currency.Trim().ToUpperInvariant(),
                    UpdatedBy: adminEmail,
                    UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
                await sharedRepo.UpsertCatalogEntryAsync(entry, ct);
                return Results.Ok(entry);
            }
            catch (FirestoreUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // Diagnóstico completo do sistema (admin)
        adminGroup.MapGet("/system/status", async (
            DadosDeMercadoService ddm,
            GeminiAiService ai,
            IPortfolioRepository portfolioRepo,
            ISharedMarketRepository sharedRepo,
            CancellationToken ct) =>
        {
            IReadOnlyList<SharedMarketSnapshot> snapshots = [];
            if (sharedRepo.IsConfigured)
            {
                try { snapshots = await sharedRepo.ListSnapshotsAsync(ct); } catch { /* ignore */ }
            }

            return Results.Ok(new
            {
                service = "comprei-no-topo-api-dotnet10",
                version = "3.0.0",
                firestoreConfigured = portfolioRepo.IsConfigured,
                sharedSnapshotsCount = snapshots.Count,
                sharedSnapshots = snapshots,
                dumps = ddm.GetDumpStatus(),
                ai = ai.GetStatus(),
                checkedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });
    }
}
