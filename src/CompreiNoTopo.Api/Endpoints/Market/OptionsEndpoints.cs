using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Api.Endpoints;

public static class OptionsEndpoints
{
    public static void MapOptionsEndpoints(this WebApplication app)
    {
        Map(app.MarketReadings("/api/v1/market", "Mercado", alias: false));
        Map(app.MarketReadings("/api/market", "Mercado", alias: true));
    }

    private static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/options/{ticker}", async (string ticker, IOptionsReader options, CancellationToken ct) =>
        {
            var clean = ReadingResults.CleanTicker(ticker);
            if (!MarketSymbols.IsValidB3Ticker(clean)) return Results.BadRequest(new { error = "Ticker B3 inválido." });
            return (await options.ReadAsync(clean, ct)).ToResult($"Opções de {clean} indisponíveis.");
        }).Produces<OptionsReading>().Produces(StatusCodes.Status400BadRequest).Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);

        group.MapGet("/options/{ticker}/chain", async (string ticker, string? expiration, string? side, IOptionsReader options, CancellationToken ct) =>
        {
            var clean = ReadingResults.CleanTicker(ticker);
            if (!MarketSymbols.IsValidB3Ticker(clean)) return Results.BadRequest(new { error = "Ticker B3 inválido." });
            if (!DateOnly.TryParseExact(expiration, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return Results.BadRequest(new { error = "Informe o vencimento em expiration, no formato AAAA-MM-DD." });
            var asked = side?.Trim().ToLowerInvariant();
            if (asked is not (null or "" or "call" or "put")) return Results.BadRequest(new { error = "Tipo de opção inválido. Use call ou put." });
            return (await options.ReadChainAsync(clean, day, asked is "" ? null : asked, ct)).ToResult($"Séries de opções de {clean} indisponíveis.");
        }).Produces<OptionChainReading>().Produces(StatusCodes.Status400BadRequest).Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
    }
}
