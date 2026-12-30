using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Api.Endpoints;

public static class FiiEndpoints
{
    public static void MapFiiEndpoints(this WebApplication app)
    {
        Map(app.MarketReadings("/api/v1/market", "Mercado", alias: false));
        Map(app.MarketReadings("/api/market", "Mercado", alias: true));
    }

    private static void Map(RouteGroupBuilder group) =>
        group.MapGet("/fii/{ticker}", async (string ticker, IRealEstateFundReader funds, CancellationToken ct) =>
        {
            var clean = ReadingResults.CleanTicker(ticker);
            if (!MarketSymbols.IsValidB3Ticker(clean)) return Results.BadRequest(new { error = "Ticker B3 inválido." });
            return (await funds.ReadAsync(clean, ct)).ToResult($"Dados do fundo {clean} indisponíveis.", $"{clean} não é um fundo imobiliário.");
        }).Produces<FiiReading>().Produces(StatusCodes.Status400BadRequest).Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
}
