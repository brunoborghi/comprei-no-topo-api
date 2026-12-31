using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Api.Endpoints;

public static class OwnershipEndpoints
{
    public static void MapOwnershipEndpoints(this WebApplication app)
    {
        Map(app.MarketReadings("/api/v1/market", "Mercado", alias: false));
        Map(app.MarketReadings("/api/market", "Mercado", alias: true));
    }

    private static void Map(RouteGroupBuilder group) =>
        group.MapGet("/ownership/{ticker}", async (string ticker, IOwnershipReader owners, CancellationToken ct) =>
        {
            var clean = ReadingResults.CleanTicker(ticker);
            if (!MarketSymbols.IsValidB3Ticker(clean)) return Results.BadRequest(new { error = "Ticker B3 inválido." });
            return (await owners.ReadAsync(clean, ct)).ToResult($"Acionistas e administradores de {clean} indisponíveis.", $"{clean} não é ação de empresa da B3.");
        }).Produces<OwnershipReading>().Produces(StatusCodes.Status400BadRequest).Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
}
