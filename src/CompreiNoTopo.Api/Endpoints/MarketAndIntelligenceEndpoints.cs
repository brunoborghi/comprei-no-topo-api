using System.Text.RegularExpressions;
using CompreiNoTopo.Application;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;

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

    private static void MapMarketRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var group = app.MapGroup(prefix)
            .RequireAuthorization("AllowlistedInvestor")
            .RequireRateLimiting("api")
            .WithTags("Mercado");

        if (excludeFromOpenApi) group.ExcludeFromDescription();

        group.MapGet("/quotes", async (string? tickers, MarketProxyService market, CancellationToken ct) =>
        {
            var list = (tickers ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => t.ToUpperInvariant())
                .Where(MarketProxyService.IsSafeSymbol)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (list.Length == 0)
                return Results.BadRequest(new { error = "Informe ao menos um ticker válido." });

            if (list.Length > 105) return Results.BadRequest(new { error = "Máximo de 105 símbolos por requisição." });
            var quotes = new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var batch in list.Chunk(35))
                foreach (var quote in await market.GetQuotesAsync(batch, ct)) quotes[quote.Key] = quote.Value;
            return Results.Ok(new
            {
                quotes,
                liveCount = quotes.Count,
                requestedCount = list.Length,
                fetchedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });

        group.MapGet("/candles", async (string? symbol, string? range, string? interval, MarketProxyService market, CancellationToken ct) =>
        {
            var cleanSymbol = (symbol ?? string.Empty).Trim().ToUpperInvariant();
            var cleanRange = string.IsNullOrWhiteSpace(range) ? "6mo" : range.Trim().ToLowerInvariant();
            var cleanInterval = string.IsNullOrWhiteSpace(interval) ? "1d" : interval.Trim().ToLowerInvariant();

            if (!MarketProxyService.IsSafeSymbol(cleanSymbol))
                return Results.BadRequest(new { error = "Símbolo inválido para consulta de velas." });
            if (!MarketProxyService.AllowedRanges.Contains(cleanRange) || !MarketProxyService.AllowedIntervals.Contains(cleanInterval))
                return Results.BadRequest(new { error = "Período ou intervalo não suportado." });

            var payload = await market.GetCandlesAsync(cleanSymbol, cleanRange, cleanInterval, ct);
            if (payload is null)
                return Results.Json(
                    new { error = $"Não foi possível carregar velas de {cleanSymbol} no Yahoo Finance neste momento." },
                    statusCode: StatusCodes.Status502BadGateway);

            return Results.Ok(payload);
        });

        group.MapGet("/search", async (string? q, string? market, MarketProxyService marketService, CancellationToken ct) =>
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

        group.MapGet("/catalog", async (HttpContext context, string? market, string? search, string? sector, int? limit, int? page, MarketProxyService marketService, CancellationToken ct) =>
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

        group.MapGet("/fundamentals/{ticker}", async (string ticker, MarketEnrichment store, OfficialMarketCollector official, CancellationToken ct) =>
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
                var report = await official.Read(symbol,category,ct);
                return report == null ? Results.NotFound() : Results.Ok(new { ticker=symbol,report.Source,
                    report.AssetClass,report.Name,report.CollectedAt,stale=report.CollectedAt.AddDays(1)<=DateTimeOffset.UtcNow,
                    official=report, fundamentals=report.Metrics.ToDictionary(x=>x.Key,x=>x.Value.Value) });
            }
            if (!Regex.IsMatch(symbol, @"^[A-Z0-9]{4}[0-9]{1,2}$")) return Results.BadRequest();
            var result = await store.Find(symbol, null, ct);
            return result is { } item
                ? Results.Ok(new { ticker = symbol, source = item.Official?.Source ?? string.Join("+", item.Sources.Select(x => x.Source)), item.AssetClass,
                    item.Official,
                    item.Name, item.LegalName, item.Cnpj, item.IdentityStatus, item.Checks,
                    item.Sources, item.Unavailable, item.CollectedAt,
                    stale = item.CollectedAt.AddDays(1) <= DateTimeOffset.UtcNow, fundamentals = item.Data })
                : Results.NotFound();
        });

        group.MapGet("/profile/{ticker}", async (string ticker, MarketProxyService marketService, MarketEnrichment store,
            OfficialMarketCollector official, CancellationToken ct) =>
        {
            var cleanTicker = (ticker ?? string.Empty).Trim().ToUpperInvariant();
            if (!MarketProxyService.IsSafeSymbol(cleanTicker))
                return Results.BadRequest(new { error = "Ticker inválido para consulta de perfil." });

            var profile = await marketService.GetDynamicAssetProfileAsync(cleanTicker, ct);
            if (profile != null && profile.AssetClass is "Stocks EUA" or "BDRs" &&
                await official.Read(profile.Ticker,profile.AssetClass,ct) is { } issuer &&
                issuer.CollectedAt.AddDays(1)>DateTimeOffset.UtcNow && !issuer.Issues.Contains("old_fiscal_year") &&
                (!issuer.Issues.Contains("newer_annual_filing_not_structured") || issuer.Issues.Contains("provisional_yahoo_annual")) &&
                issuer.Metrics.TryGetValue("roePct",out var roe))
                profile = profile with { Fundamentals=profile.Fundamentals with { RoePct=roe.Value },
                    Source=profile.Source+"+"+issuer.Source };
            if (profile != null && await store.Find(profile.Ticker, profile.AssetClass, ct) is { } item &&
                item.CollectedAt.AddDays(1) > DateTimeOffset.UtcNow)
            {
                profile = item.Data.Fill(profile, string.Join("+", item.Sources.Select(x => x.Source)));
                var f = profile.Fundamentals;
                double? Resolve(string key,double? old) => OfficialIndicators.Restricted(profile.Ticker,key) &&
                    item.Official?.VerifiedException(key)!=true ? null :
                    item.Official?.Metrics.GetValueOrDefault(key)?.Value ?? old;
                var dy = Resolve("dividendYieldPct",profile.Dy12m);
                profile = profile with { Dy12m=dy, Fundamentals=f with
                {
                    Pl=Resolve("pl",f.Pl),Pvp=Resolve("pvp",f.Pvp),Lpa=Resolve("lpa",f.Lpa),
                    Vpa=Resolve("vpa",f.Vpa),RoePct=Resolve("roePct",f.RoePct),DividendYieldPct=dy
                }, Source=item.Official == null ? profile.Source : profile.Source+"+"+item.Official.Source };
            }
            return profile is null
                ? Results.NotFound(new { error = $"Não foi possível localizar dados de mercado para {cleanTicker}." })
                : Results.Ok(profile);
        });

        group.MapGet("/events", async (string? tickers, string? range, MarketProxyService marketService, DadosDeMercadoService ddm, CancellationToken ct) =>
        {
            var cleanRange = !string.IsNullOrWhiteSpace(range) &&
                             MarketProxyService.AllowedEventRanges.Contains(range.Trim().ToLowerInvariant())
                ? range.Trim().ToLowerInvariant()
                : "5y";

            var list = (tickers ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t =>
                {
                    var upper = t.ToUpperInvariant();
                    return upper.EndsWith(".SA", StringComparison.OrdinalIgnoreCase) ? upper[..^3] : upper;
                })
                .Where(t => MarketProxyService.IsSafeSymbol(t) && !MarketProxyService.IsNonExchangeTicker(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(35)
                .ToArray();

            if (list.Length == 0)
                return Results.BadRequest(new { error = "Informe ao menos um ticker de bolsa válido." });

            using var gate = new SemaphoreSlim(6);
            var tasks = list.Select(async t =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var remote = await marketService.GetCorporateEventsAsync(t, cleanRange, ct);
                    var dumpEvs = ddm.GetCorporateEventsForTicker(t);
                    if (dumpEvs.Count == 0) return (Ticker: t, Events: remote);
                    var merged = new Dictionary<string, ServerCorporateEvent>(StringComparer.OrdinalIgnoreCase);
                    foreach (var ev in remote) merged[$"{ev.Kind}:{ev.ExDate}"] = ev;
                    foreach (var dev in dumpEvs) merged[$"{dev.Kind}:{dev.ExDate}"] = dev;
                    return (Ticker: t, Events: merged.Values.OrderByDescending(e => e.ExDate, StringComparer.Ordinal).ToList());
                }
                finally
                {
                    gate.Release();
                }
            });
            var settled = await Task.WhenAll(tasks);

            var eventsByTicker = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
            var totalEvents = 0;
            foreach (var item in settled)
            {
                eventsByTicker[item.Ticker] = item.Events;
                totalEvents += item.Events.Count;
            }

            return Results.Ok(new
            {
                eventsByTicker,
                tickersCount = list.Length,
                totalEvents,
                range = cleanRange,
                brapiTokenConfigured = marketService.IsBrapiTokenConfigured,
                dadosDeMercadoConfigured = ddm.IsConfigured,
                loadedDumpsCount = ddm.LoadedDumpsCount,
                fetchedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });

        group.MapGet("/news", async (string? tickers, DateOnly? from, DateOnly? to, int? feedVersion, int? page, int? limit, NewsAndLogoService newsAndLogo, CancellationToken ct) =>
        {
            var list = (tickers ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (from > to) return Results.BadRequest(new { error = "Intervalo inválido." });
            var window = new FeedWindow(list, from, to);
            var (items, cached) = await newsAndLogo.GetNewsAsync(window, ct);
            if (feedVersion != 2) items = items.Where(n => n.Link != null).ToList();
            var dates = items.Select(n => DateTimeOffset.TryParse(n.PublishedAt, out var d) ? DateOnly.FromDateTime(d.UtcDateTime) : (DateOnly?)null).ToList();
            var (safePage, safeLimit) = MarketFeedPaging.Normalize(page, limit);
            var slice = MarketFeedPaging.Slice(items, safePage, safeLimit);
            return Results.Ok(new
            {
                items = slice,
                page = safePage,
                limit = safeLimit,
                total = items.Count,
                cached,
                coverage = window.Coverage(true, dates.Min(), dates.Max()),
                fetchedAt = DateTimeOffset.UtcNow.ToString("O")
            });
        });

        group.MapGet("/calendar", async (
            string? from,
            string? to,
            string? tickers,
            string? category,
            int? page,
            int? limit,
            int? feedVersion,
            MarketCalendarService calendar,
            CancellationToken ct) =>
        {
            if ((from != null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", out _)) || (to != null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", out _)) ||
                (from != null && to != null && string.CompareOrdinal(from, to) > 0)) return Results.BadRequest(new { error = "Intervalo inválido." });
            var payload = await calendar.GetCalendarAsync(from, to, tickers, category, page, limit, ct, feedVersion == 2);
            return Results.Ok(payload);
        });

        group.MapGet("/logo/{ticker}", async (string ticker, HttpResponse response, NewsAndLogoService newsAndLogo, CancellationToken ct) =>
        {
            var cleanTicker = (ticker ?? string.Empty).Trim().ToUpperInvariant();
            if (cleanTicker.EndsWith(".SA", StringComparison.OrdinalIgnoreCase))
                cleanTicker = cleanTicker[..^3];

            if (!NewsAndLogoService.IsValidLogoTicker(cleanTicker))
                return Results.BadRequest(new { error = "Ticker inválido." });

            if (NewsAndLogoService.IsSkippedLogoTicker(cleanTicker))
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
                response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";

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

        group.MapGet("/macro", async (DadosDeMercadoService ddm, CancellationToken ct) =>
            Results.Ok(await ddm.GetMacroAsync(ct)));

        group.MapGet("/treasury", async (DadosDeMercadoService ddm, CancellationToken ct) =>
            Results.Ok(await ddm.GetTreasuryAsync(ct)));

        group.MapGet("/investor-flow", async (string? range, DadosDeMercadoService ddm, CancellationToken ct) =>
            Results.Ok(await ddm.GetInvestorFlowAsync(range ?? "12m", ct)));

        group.MapGet("/financials/{ticker}", async (string ticker, DadosDeMercadoService ddm, CancellationToken ct) =>
        {
            var clean = (ticker ?? string.Empty).Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
            if (!DadosDeMercadoService.IsValidB3Ticker(clean))
                return Results.BadRequest(new { error = "Ticker B3 inválido para consulta CVM." });

            var payload = await ddm.GetCvmFinancialsAsync(clean, ct);
            return payload is null
                ? Results.NotFound(new { error = $"Demonstrativos CVM de 10 anos ainda não ingeridos para {clean}." })
                : Results.Ok(payload);
        });

        group.MapGet("/dumps/status", (DadosDeMercadoService ddm) =>
            Results.Ok(ddm.GetDumpStatus()));
    }
}
