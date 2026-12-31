using CompreiNoTopo.Application;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Api.Contracts;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

public static class MarketAndIntelligenceEndpoints
{
    public static void MapMarketAndIntelligenceEndpoints(this WebApplication app)
    {
        MapMarketRoutes(app, "/api/v1/market", excludeFromOpenApi: false);
        MapMarketRoutes(app, "/api/market", excludeFromOpenApi: true);

        MapIntelligenceRoutes(app, "/api/v1/intelligence", excludeFromOpenApi: false);
        MapIntelligenceRoutes(app, "/api/market", excludeFromOpenApi: true);
    }

    /// Its own status. The app takes "unavailable" as a source that failed, and offers to try again.
    private static NewsPage NewsTurnedOff(DateOnly? from, DateOnly? to, int? page, int? limit, DateTimeOffset now)
    {
        var (safePage, safeLimit) = MarketFeedPaging.Normalize(page, limit);
        return new([], safePage, safeLimit, 0, false, new
        {
            status = "disabled",
            reason = "disabled_by_admin",
            requestedFrom = from,
            requestedTo = to,
            effectiveFrom = from,
            effectiveTo = to,
            timeZone = "UTC",
            accepted = Array.Empty<string>(),
            ignored = Array.Empty<string>(),
            successful = Array.Empty<string>(),
            unavailable = Array.Empty<string>(),
            limited = false
        }, now.ToString("O"));
    }

    private static void MapMarketRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var group = app.MapGroup(prefix)
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("Mercado");

        if (excludeFromOpenApi) group.ExcludeFromDescription();

        group.MapGet("/quotes", async (string? tickers, QueryMarketQuotes query, CancellationToken ct) =>
        {
            var list = (tickers ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => t.ToUpperInvariant())
                .Where(MarketSymbols.IsSafeSymbol)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (list.Length == 0)
                return Results.BadRequest(new { error = "Informe ao menos um ticker válido." });

            if (list.Length > 105) return Results.BadRequest(new { error = "Máximo de 105 símbolos por requisição." });
            return Results.Ok(await query.ExecuteAsync(list, ct));
        });

        group.MapGet("/candles", async (string? symbol, string? range, string? interval, ILiveQuoteProvider market, CancellationToken ct) =>
        {
            var cleanSymbol = (symbol ?? string.Empty).Trim().ToUpperInvariant();
            var cleanRange = string.IsNullOrWhiteSpace(range) ? "6mo" : range.Trim().ToLowerInvariant();
            var cleanInterval = string.IsNullOrWhiteSpace(interval) ? "1d" : interval.Trim().ToLowerInvariant();

            if (!MarketSymbols.IsSafeSymbol(cleanSymbol))
                return Results.BadRequest(new { error = "Símbolo inválido para consulta de velas." });
            if (!MarketSymbols.AllowedRanges.Contains(cleanRange) || !MarketSymbols.AllowedIntervals.Contains(cleanInterval))
                return Results.BadRequest(new { error = "Período ou intervalo não suportado." });

            var payload = await market.GetCandlesAsync(cleanSymbol, cleanRange, cleanInterval, ct);
            if (payload is null)
                return Results.Json(
                    new { error = $"Não foi possível carregar velas de {cleanSymbol} no Yahoo Finance neste momento." },
                    statusCode: StatusCodes.Status502BadGateway);

            return Results.Ok(payload);
        });

        group.MapGet("/search", async (string? q, string? market, IMarketDiscovery marketService, CancellationToken ct) =>
        {
            var cleaned = Regex.Replace(q ?? string.Empty, @"[^\p{L}\p{N}\s.^=-]", string.Empty).Trim();
            if (cleaned.Length > 40) cleaned = cleaned[..40];

            var marketFilter = (market ?? string.Empty).Trim().ToLowerInvariant();
            if (marketFilter.Length > 20) marketFilter = marketFilter[..20];

            if (cleaned.Length < 1)
            {
                return Results.Ok(new
                {
                    items = Array.Empty<SearchResultItem>(),
                    brapiTokenConfigured = marketService.IsBrapiTokenConfigured
                });
            }

            var items = await marketService.GetUnifiedSearchAsync(cleaned, marketFilter, ct);
            return Results.Ok(new
            {
                items,
                brapiTokenConfigured = marketService.IsBrapiTokenConfigured
            });
        });

        group.MapGet("/catalog", async (HttpContext context, string? market, string? search, string? sector, int? limit, int? page, IMarketDiscovery marketService, CancellationToken ct) =>
        {
            var cleanMarket = string.IsNullOrWhiteSpace(market) ? "todos" : market.Trim().ToLowerInvariant();
            if (cleanMarket.Length > 20) cleanMarket = cleanMarket[..20];

            var cleanSearch = Regex.Replace(search ?? string.Empty, @"[^\p{L}\p{N}\s.^=-]", string.Empty).Trim();
            if (cleanSearch.Length > 40) cleanSearch = cleanSearch[..40];

            var cleanSector = Regex.Replace(sector ?? string.Empty, @"[^\p{L}\p{N}\s&/-]", string.Empty).Trim();
            if (cleanSector.Length > 60) cleanSector = cleanSector[..60];

            var result = await marketService.GetCatalogAsync(
                cleanMarket,
                string.IsNullOrWhiteSpace(cleanSearch) ? null : cleanSearch,
                string.IsNullOrWhiteSpace(cleanSector) ? null : cleanSector,
                limit ?? 40,
                page ?? 1,
                ct, context.Request.Query["cursor"].FirstOrDefault());

            return Results.Ok(result);
        });

        group.MapGet("/fundamentals/{ticker}", async (string ticker, IConsolidatedMarketReader store, IOfficialIndicatorsReader official, TimeProvider clock, CancellationToken ct) =>
        {
            var symbol = ticker.Trim().ToUpperInvariant();
            if (symbol.EndsWith(".SA")) symbol = symbol[..^3];
            var category = symbol switch
            {
                "BTC" => "Cripto",
                _ when Regex.IsMatch(symbol, @"^TESOURO-[A-Z0-9-]{2,32}$") => "Tesouro",
                _ when Regex.IsMatch(symbol, @"^[A-Z]{1,6}(-[A-Z])?$") => "Stocks EUA",
                _ when Regex.IsMatch(symbol, @"^[A-Z0-9]{4}3[245]$") => "BDRs",
                _ => null
            };
            if (category != null)
            {
                var report = await official.Read(symbol, category, ct);
                return report == null ? Results.NotFound() : Results.Ok(new OfficialFundamentalsResponse(symbol, report, clock.GetUtcNow()));
            }
            if (!Regex.IsMatch(symbol, @"^[A-Z0-9]{4}[0-9]{1,2}$")) return Results.BadRequest();
            var result = await store.ReadAsync(symbol, null, ct);
            return result is { } item
                ? Results.Ok(new ConsolidatedFundamentalsResponse(symbol, item, clock.GetUtcNow()))
                : Results.NotFound();
        }).Produces<TickerFundamentalsResponse>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound);

        group.MapGet("/profile/{ticker}", async (string ticker, QueryAssetProfile query, CancellationToken ct) =>
        {
            var cleanTicker = (ticker ?? string.Empty).Trim().ToUpperInvariant();
            if (!MarketSymbols.IsSafeSymbol(cleanTicker))
                return Results.BadRequest(new { error = "Ticker inválido para consulta de perfil." });

            var profile = await query.ExecuteAsync(cleanTicker, ct);
            return profile is null
                ? Results.NotFound(new { error = $"Não foi possível localizar dados de mercado para {cleanTicker}." })
                : Results.Ok(profile);
        });

        group.MapGet("/events", async (string? tickers, string? range, QueryCorporateEvents query, CancellationToken ct) =>
        {
            var cleanRange = !string.IsNullOrWhiteSpace(range) &&
                             MarketSymbols.AllowedEventRanges.Contains(range.Trim().ToLowerInvariant())
                ? range.Trim().ToLowerInvariant()
                : "5y";

            var list = (tickers ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t =>
                {
                    var upper = t.ToUpperInvariant();
                    return upper.EndsWith(".SA", StringComparison.OrdinalIgnoreCase) ? upper[..^3] : upper;
                })
                .Where(t => MarketSymbols.IsSafeSymbol(t) && !MarketSymbols.IsNonExchangeTicker(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(35)
                .ToArray();

            if (list.Length == 0)
                return Results.BadRequest(new { error = "Informe ao menos um ticker de bolsa válido." });

            return Results.Ok(await query.ExecuteAsync(list, cleanRange, ct));
        });

        group.MapGet("/news", async (string? tickers, DateOnly? from, DateOnly? to, int? feedVersion, int? page, int? limit,
            int? minImportance, string? eventTypes, IMarketMedia newsAndLogo, ISettings settings, TimeProvider clock, CancellationToken ct) =>
        {
            var list = (tickers ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (from > to) return Results.BadRequest(new { error = "Intervalo inválido." });
            string[] types = [];
            if (feedVersion == 3)
            {
                if (minImportance is < 1 or > 5) return Results.BadRequest(new NewsRefusal("Importância fora da faixa.", "minImportance", ["1", "2", "3", "4", "5"]));
                types = [.. (eventTypes ?? string.Empty).ToLowerInvariant()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
                if (types.Except(NewsEventTypes.All).Any()) return Results.BadRequest(new NewsRefusal("Tipo de evento fora da lista.", "eventTypes", NewsEventTypes.All));
            }
            if (!settings.Bool("flags.newsEnabled")) return Results.Ok(NewsTurnedOff(from, to, page, limit, clock.GetUtcNow()));
            return Results.Ok(await newsAndLogo.ReadNewsAsync(
                new(list, from, to, feedVersion ?? 1, feedVersion == 3 ? minImportance : null, types, page, limit), ct));
        });

        group.MapGet("/calendar", async (
            string? from,
            string? to,
            string? tickers,
            string? category,
            int? page,
            int? limit,
            int? feedVersion,
            IMarketCalendar calendar,
            CancellationToken ct) =>
        {
            if ((from != null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", out _)) || (to != null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", out _)) ||
                (from != null && to != null && string.CompareOrdinal(from, to) > 0)) return Results.BadRequest(new { error = "Intervalo inválido." });
            var payload = await calendar.GetCalendarAsync(from, to, tickers, category, page, limit, ct, feedVersion == 2);
            return Results.Ok(payload);
        });

        group.MapGet("/logo/{ticker}", async (string ticker, HttpResponse response, IMarketMedia newsAndLogo, CancellationToken ct) =>
        {
            var cleanTicker = (ticker ?? string.Empty).Trim().ToUpperInvariant();
            if (cleanTicker.EndsWith(".SA", StringComparison.OrdinalIgnoreCase))
                cleanTicker = cleanTicker[..^3];

            if (!MarketSymbols.IsValidLogoTicker(cleanTicker))
                return Results.BadRequest(new { error = "Ticker inválido." });

            if (MarketSymbols.IsSkippedLogoTicker(cleanTicker))
                return Results.NotFound();

            var logo = await newsAndLogo.GetLogoAsync(cleanTicker, ct);
            if (logo.Body is null)
            {
                response.Headers.CacheControl = "public, max-age=3600";
                return Results.NotFound();
            }

            response.Headers.CacheControl = "public, max-age=86400";
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            if (logo.ContentType == "image/svg+xml")
                response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";

            return Results.File(logo.Body, logo.ContentType);
        });
    }

    private static void MapIntelligenceRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var group = app.MapGroup(prefix)
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("Inteligência");

        if (excludeFromOpenApi) group.ExcludeFromDescription();

        group.MapGet("/macro", async (IMarketIntelligence ddm, CancellationToken ct) =>
            Results.Ok(await ddm.GetMacroAsync(ct)));

        group.MapGet("/treasury", async (IMarketIntelligence ddm, CancellationToken ct) =>
            Results.Ok(await ddm.GetTreasuryAsync(ct)));

        group.MapGet("/investor-flow", async (string? range, IMarketIntelligence ddm, CancellationToken ct) =>
            Results.Ok(await ddm.GetInvestorFlowAsync(range ?? "12m", ct)));

        group.MapGet("/dumps/status", (IMarketIntelligence ddm) =>
            Results.Ok(ddm.GetDumpStatus()));
    }
}
