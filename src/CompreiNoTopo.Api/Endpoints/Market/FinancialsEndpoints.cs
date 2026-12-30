using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Api.Endpoints;

public static class FinancialsEndpoints
{
    public static void MapFinancialsEndpoints(this WebApplication app)
    {
        Map(app.MarketReadings("/api/v1/market", "Mercado", alias: false));
        Map(app.MarketReadings("/api/market", "Mercado", alias: true));
        // The older address. It answers the same.
        Map(app.MarketReadings("/api/v1/intelligence", "Inteligência", alias: false));
    }

    private static void Map(RouteGroupBuilder group) =>
        group.MapGet("/financials/{ticker}", async (string ticker, string? period, IFinancialStatementsReader statements, CancellationToken ct) =>
        {
            var clean = ReadingResults.CleanTicker(ticker);
            if (!MarketSymbols.IsValidB3Ticker(clean))
                return Results.BadRequest(new { error = "Ticker B3 inválido para consulta CVM." });
            StatementPeriod? asked = period?.Trim().ToLowerInvariant() switch
            {
                null or "" or "annual" => StatementPeriod.Annual,
                "quarterly" => StatementPeriod.Quarterly,
                _ => null
            };
            if (asked is not { } known) return Results.BadRequest(new { error = "Período inválido. Use annual ou quarterly." });
            return (await statements.ReadAsync(clean, known, ct)).ToResult(
                $"Demonstrativos CVM de 10 anos ainda não ingeridos para {clean}.", $"{clean} não publica demonstrações de empresa.");
        }).Produces<CvmFinancialsPayload>().Produces(StatusCodes.Status400BadRequest).Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
}
