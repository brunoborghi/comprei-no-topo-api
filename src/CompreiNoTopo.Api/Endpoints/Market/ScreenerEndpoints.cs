using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

public static class ScreenerEndpoints
{
    public static void MapScreenerEndpoints(this WebApplication app)
    {
        Map(app.MarketReadings("/api/v1/market", "Mercado", alias: false));
        Map(app.MarketReadings("/api/market", "Mercado", alias: true));
    }

    private static void Map(RouteGroupBuilder group) =>
        group.MapGet("/screener", async (HttpContext context, string? market, string? search, string? sector, string? sortBy, string? sortOrder,
            int? page, int? limit, IScreenerReader screener, CancellationToken ct) =>
        {
            ScreenerMarket? asked = market?.Trim().ToLowerInvariant() switch
            {
                "acoes" => ScreenerMarket.Stocks,
                "fiis" => ScreenerMarket.RealEstateFunds,
                "fundos-listados" => ScreenerMarket.ListedFunds,
                _ => null
            };
            if (asked is not { } known) return Refuse("Informe o mercado do buscador.", "market", ["acoes", "fiis", "fundos-listados"]);

            var keys = ScreenerIndicators.Of(known);
            string[] orders = [.. keys, .. ScreenerIndicators.Columns];
            var order = string.IsNullOrWhiteSpace(sortBy) ? ScreenerIndicators.DefaultSort(known) : Published(orders, sortBy.Trim());
            if (order is null) return Refuse("Ordenação fora da lista.", "sortBy", orders);
            bool? descending = sortOrder?.Trim().ToLowerInvariant() switch { null or "" or "desc" => true, "asc" => false, _ => null };
            if (descending is not { } down) return Refuse("Sentido da ordenação inválido.", "sortOrder", ["asc", "desc"]);

            var ranges = new Dictionary<string, ScreenerRange>(StringComparer.Ordinal);
            foreach (var (name, values) in context.Request.Query)
            {
                var min = name.EndsWith("Min", StringComparison.OrdinalIgnoreCase);
                if (!min && !name.EndsWith("Max", StringComparison.OrdinalIgnoreCase)) continue;
                if (Published(keys, name[..^3]) is not { } key) return Refuse("Indicador fora da lista.", name, keys);
                if (!double.TryParse(values.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                    return Refuse("Limite inválido.", name, []);
                var range = ranges.GetValueOrDefault(key) ?? new(null, null);
                ranges[key] = range = min ? range with { Min = value } : range with { Max = value };
                if (range.Min > range.Max) return Refuse("O mínimo passa do máximo.", name, []);
            }

            var query = new ScreenerQuery(known, Clean(search, @"[^\p{L}\p{N}\s.^=-]", 40), Clean(sector, @"[^\p{L}\p{N}\s.,&/-]", 60), order, down,
                Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limit ?? ScreenerIndicators.DefaultLimit, 1, ScreenerIndicators.MaxLimit), ranges);
            return (await screener.ReadAsync(query, ct)).ToResult("Buscador indisponível no momento.");
        }).Produces<ScreenerReading>().Produces<ScreenerRefusal>(StatusCodes.Status400BadRequest).Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);

    private static IResult Refuse(string error, string parameter, IReadOnlyList<string> accepted) =>
        Results.BadRequest(new ScreenerRefusal(error, parameter, accepted));

    /// The key as it is published, whatever the case it came in.
    private static string? Published(IEnumerable<string> keys, string name) =>
        keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    private static string? Clean(string? text, string refused, int size)
    {
        var clean = Regex.Replace(text ?? string.Empty, refused, string.Empty).Trim();
        return clean.Length == 0 ? null : clean.Length > size ? clean[..size] : clean;
    }
}
