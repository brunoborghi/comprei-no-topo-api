using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Application;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.Abstractions;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class NewsAndLogoService : IMarketMedia
{
    public async Task<NewsPage> ReadNewsAsync(NewsQuery query, CancellationToken ct)
    {
        var window = new FeedWindow(query.Tickers, query.From, query.To);
        // The main source of the third version. Both are read together: each has the time the app waits for all of them.
        var main = query.FeedVersion == 3 && _brapi is not null ? _brapi.ReadAsync(window.Accepted, query.From, query.To, ct) : null;
        var feed = GetNewsAsync(window, ct);
        await Task.WhenAll(feed, main ?? Task.CompletedTask);
        var (items, cached) = await feed;
        if (query.FeedVersion == 3)
        {
            var reading = main is null ? null : await main;
            if (reading is { Answered: true }) window.Success.Add("brapi");
            if (reading is not { Complete: true }) window.Failed.Add("brapi");
            if (reading is not null)
            {
                items = Merge(reading.Items.Where(n => InWindow(n, window)).ToList(), items);
                cached = cached && reading.Cached;
            }
            if (query.MinImportance is { } least) items = items.Where(n => n.Importance >= least).ToList();
            if (query.EventTypes.Count > 0) items = items.Where(n => n.EventType is { } type && query.EventTypes.Contains(type)).ToList();
        }
        else if (query.FeedVersion != 2) items = items.Where(n => n.Link != null).ToList();
        var dates = items.Select(n => DateTimeOffset.TryParse(n.PublishedAt, out var d)
            ? DateOnly.FromDateTime(d.UtcDateTime) : (DateOnly?)null).ToList();
        var (safePage, safeLimit) = MarketFeedPaging.Normalize(query.Page, query.Limit);
        return new(MarketFeedPaging.Slice(items, safePage, safeLimit), safePage, safeLimit, items.Count,
            cached, window.Coverage(true, dates.Min(), dates.Max()), DateTimeOffset.UtcNow.ToString("O"));
    }

    /// The feed completes the main source: what one of its stories already cites is not repeated.
    private static List<NewsItemDto> Merge(List<NewsItemDto> main, List<NewsItemDto> feed)
    {
        var cited = main.SelectMany(n => n.Sources ?? []).Select(s => s.Url).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. main.Concat(feed.Where(n => n.Link is null || !cited.Contains(n.Link)))
            .OrderByDescending(n => n.PublishedAt, StringComparer.Ordinal).ThenBy(n => n.Source != "brapi").ThenBy(n => n.Id, StringComparer.Ordinal)];
    }

    /// An item without a date is in every window.
    private static bool InWindow(NewsItemDto item, FeedWindow window) => !DateTimeOffset.TryParse(item.PublishedAt, out var at) ||
        (!(DateOnly.FromDateTime(at.UtcDateTime) < window.From) && !(DateOnly.FromDateTime(at.UtcDateTime) > window.To));

    private static readonly string[] YahooHosts =
    [
        "https://query1.finance.yahoo.com",
        "https://query2.finance.yahoo.com"
    ];

    private static readonly TimeSpan NewsCacheTtl = TimeSpan.FromMinutes(5);

    // Prazo de todas as fontes juntas. No navegador, o app desiste se a resposta não começar em 8 s,
    // e uma fonte presa tiraria também as notícias das outras.
    internal TimeSpan FeedBudget { get; init; } = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LogoHitTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan LogoMissTtl = TimeSpan.FromHours(1);

    private static readonly HashSet<string> CryptoIconTickers = new(StringComparer.OrdinalIgnoreCase)
    {
        "BTC", "ETH", "SOL", "ADA", "XRP", "BNB", "LTC", "LINK", "MATIC", "AVAX"
    };

    private static readonly Dictionary<string, string> CuratedLogoDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ITUB"] = "itau.com.br",
        ["ITSA"] = "itausa.com.br",
        ["WEGE"] = "weg.net",
        ["PETR"] = "petrobras.com.br",
        ["VALE"] = "vale.com",
        ["BBAS"] = "bb.com.br",
        ["BBDC"] = "bradesco.com.br",
        ["BBSE"] = "bbseguridade.com.br",
        ["SANB"] = "santander.com.br",
        ["BPAC"] = "btgpactual.com",
        ["BTLG"] = "btgpactual.com",
        ["HGLG"] = "patria.com",
        ["HGRU"] = "patria.com",
        ["XPML"] = "xp.com.br",
        ["MXRF"] = "xp.com.br",
        ["XPLG"] = "xp.com.br",
        ["KNCR"] = "kinea.com.br",
        ["KNRI"] = "kinea.com.br",
        ["KNIP"] = "kinea.com.br",
        ["VISC"] = "vincipartners.com",
        ["VILG"] = "vincipartners.com",
        ["TAEE"] = "taesa.com.br",
        ["EGIE"] = "engie.com.br",
        ["SAPR"] = "sanepar.com.br",
        ["ELET"] = "eletrobras.com",
        ["SBSP"] = "sabesp.com.br",
        ["ABEV"] = "ambev.com.br",
        ["SUZB"] = "suzano.com.br",
        ["PRIO"] = "prio3.com.br",
        ["RADL"] = "rd.com.br",
        ["LREN"] = "lojasrenner.com.br",
        ["RENT"] = "localiza.com",
        ["KLBN"] = "klabin.com.br",
        ["CPLE"] = "copel.com",
        ["CMIG"] = "cemig.com.br",
        ["B3SA"] = "b3.com.br",
        ["ROXO"] = "nubank.com.br",
        ["NU"] = "nubank.com.br",
        ["XP"] = "xp.com.br",
        ["INBR"] = "inter.co",
        ["IVVB"] = "blackrock.com",
        ["BOVA"] = "blackrock.com",
        ["HASH"] = "hashdex.com",
        ["NVDA"] = "nvidia.com",
        ["AAPL"] = "apple.com",
        ["MSFT"] = "microsoft.com",
        ["GOOGL"] = "google.com",
        ["GOOG"] = "google.com",
        ["AMZN"] = "amazon.com",
        ["META"] = "meta.com",
        ["TSLA"] = "tesla.com",
        ["NFLX"] = "netflix.com",
        ["VOO"] = "vanguard.com",
        ["VNQ"] = "vanguard.com",
        ["VTI"] = "vanguard.com",
        ["SCHD"] = "schwab.com",
        ["QQQ"] = "invesco.com",
        ["IVV"] = "blackrock.com",
        ["SPY"] = "ssga.com",
        ["KO"] = "coca-colacompany.com",
        ["JNJ"] = "jnj.com",
        ["PG"] = "pg.com",
        ["O"] = "realtyincome.com",
        ["V"] = "visa.com",
        ["MA"] = "mastercard.com"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;

    private readonly BrapiCatalog? _tickers;
    private readonly BrapiNewsReader? _brapi;
    private readonly ISettings _settings;

    public NewsAndLogoService(IHttpClientFactory httpClientFactory, IMemoryCache cache, BrapiCatalog? tickers = null, BrapiNewsReader? brapi = null, ISettings? settings = null)
    {
        _brapi = brapi;
        _settings = settings ?? DefaultSettings.Instance;
        _tickers = tickers;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
    }

    [GeneratedRegex(@"^[A-Z]{4}\d{1,2}$", RegexOptions.Compiled)]
    private static partial Regex B3LogoRegex();

    [GeneratedRegex(@"^[A-Z]{1,6}$", RegexOptions.Compiled)]
    private static partial Regex UsLogoRegex();

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}(3|4|5|6|7|8|11|12|13|31|32|33|34|35|39)$", RegexOptions.Compiled)]
    private static partial Regex B3ExchangeTickerRegex();

    [GeneratedRegex(@"FII|IFIX|FUNDOS? IMOBILI|DIVIDENDO DE FII|CRI\b|HGLG|MXRF|KNCR|XPML", RegexOptions.Compiled)]
    private static partial Regex FiiNewsRegex();

    [GeneratedRegex(@"SELIC|COPOM|IPCA|FOCUS|BANCO CENTRAL|FED\b|FOMC|JUROS|INFLAÇ|DÓLAR|CÂMBIO|PIB", RegexOptions.Compiled)]
    private static partial Regex MacroNewsRegex();

    [GeneratedRegex(@"S&P|NASDAQ|WALL STREET|APPLE|NVIDIA|MICROSOFT|TESLA|EUA|FED\b|TREASURY", RegexOptions.Compiled)]
    private static partial Regex GlobalNewsRegex();

    [GeneratedRegex(@"\s+-\s+[^-]+$", RegexOptions.Compiled)]
    private static partial Regex TrailingPublisherRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    public static string? Canonical(string? link)
    {
        if (string.IsNullOrWhiteSpace(link) || !IsSafeHttpUrl(link)) return null;
        var uri = new UriBuilder(link);
        if (uri.UserName.Length > 0 || uri.Password.Length > 0) return null;
        uri.Fragment = "";
        uri.Query = string.Join("&", uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => !Regex.IsMatch(pair, "^(utm_[^=]+|gclid|fbclid)=", RegexOptions.IgnoreCase)));
        return uri.Uri.AbsoluteUri;
    }

    public static NewsItemDto Identify(NewsItemDto item)
    {
        var link = Canonical(item.Link);
        var key = link ?? (item.Publisher + "\n" + item.Title + "\n" + item.PublishedAt);
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return item with { Id = Convert.ToHexString(hash), Link = link };
    }

    public async Task<(List<NewsItemDto> Items, bool Cached)> GetNewsAsync(FeedWindow window, CancellationToken ct)
    {
        var queries = _settings.List("lists.newsQueries").Select(q => (Provider: "rss", Query: q)).ToList();
        queries.AddRange([("yahoo", "^BVSP"), ("yahoo", "AAPL")]);
        queries.AddRange(window.Accepted.Select(t => ("yahoo", B3ExchangeTickerRegex().IsMatch(t) ? t + ".SA" : t)));
        var requests = queries.Distinct().ToArray();
        var results = new List<NewsItemDto>[requests.Length];
        int misses = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(FeedBudget);
        await Parallel.ForEachAsync(Enumerable.Range(0, requests.Length), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (i, token) =>
        {
            var (provider, query) = requests[i];
            var key = $"feed19:{provider}:{query}";
            results[i] = await window.Read(provider + ":" + query, async () =>
            {
                if (_cache.TryGetValue<List<NewsItemDto>>(key, out var hit) && hit != null) return hit;
                Interlocked.Increment(ref misses);
                var raw = provider == "rss" ? await FetchGoogleNewsBrRssAsync(query, [], budget.Token) : await FetchYahooNewsForQueryAsync(query, [], budget.Token);
                var rows = raw.Select(Identify).ToList();
                _cache.Store(key, rows, NewsCacheTtl);
                return rows;
            }, token);
        });
        var portfolio = window.Accepted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = results.SelectMany(x => x).GroupBy(i => i.Id).Select(group =>
        {
            var item = group.OrderByDescending(n => n.PublishedAt != null).First();
            var related = group.SelectMany(n => n.RelatedTickers).Concat(portfolio.Where(t => t.Length >= 4 && item.Title.Contains(t, StringComparison.OrdinalIgnoreCase))).Distinct().Order().ToList();
            return item with { RelatedTickers = related, Category = ClassifyNewsCategory(item.Title, related, portfolio) };
        }).Where(n => InWindow(n, window))
          .OrderByDescending(n => n.PublishedAt).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
        return (merged, misses == 0);
    }

    public async Task<LogoProxyResult> GetLogoAsync(string rawTicker, CancellationToken ct)
    {
        var ticker = rawTicker.Trim().ToUpperInvariant();
        if (ticker.EndsWith(".SA", StringComparison.OrdinalIgnoreCase))
        {
            ticker = ticker[..^3];
        }

        var cacheKey = $"logo:{ticker}";
        if (_cache.TryGetValue<LogoProxyResult>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        // The address the catalog gives goes first, and through the same checks as the others.
        var listed = _tickers is null ? null : (await _tickers.PeekAsync(ct))?.Find(ticker)?.LogoUrl;
        var candidates = BuildAllowlistedLogoCandidates(ticker).Prepend(listed).OfType<string>().Distinct(StringComparer.Ordinal);
        using var client = _httpClientFactory.CreateClient("LogoUpstream");

        foreach (var url in candidates)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || !LogoPolicy.Allowed(target)) continue;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, target);
                req.Headers.TryAddWithoutValidation("Accept", "image/svg+xml,image/png,image/webp,image/jpeg,*/*;q=0.5");

                // The named client enforces the byte limit and timeout through the last body byte.
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                if (!res.IsSuccessStatusCode) continue;

                var contentType = res.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant() ?? string.Empty;
                var payload = LogoPolicy.Validate(contentType, await res.Content.ReadAsByteArrayAsync(ct));
                if (payload is null) continue;

                var hit = new LogoProxyResult(payload, contentType);
                _cache.Store(cacheKey, hit, LogoHitTtl);
                return hit;
            }
            catch when (!ct.IsCancellationRequested)
            {
                // Try next allowlisted source
            }
        }

        var miss = new LogoProxyResult(null, "application/octet-stream");
        _cache.Store(cacheKey, miss, LogoMissTtl);
        return miss;
    }

    private async Task<List<NewsItemDto>> FetchYahooNewsForQueryAsync(
        string query,
        HashSet<string> portfolioSet,
        CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("MarketUpstream");
        foreach (var host in YahooHosts)
        {
            try
            {
                var url = $"{host}/v1/finance/search?q={Uri.EscapeDataString(query)}&quotesCount=0&newsCount=8&listsCount=0";
                using var res = await client.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode) continue;

                await using var stream = await res.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (!doc.RootElement.TryGetProperty("news", out var newsArr) || newsArr.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var items = new List<NewsItemDto>();
                var idx = 0;
                foreach (var n in newsArr.EnumerateArray())
                {
                    var title = n.TryGetProperty("title", out var tEl) ? tEl.GetString()?.Trim() : null;
                    var link = n.TryGetProperty("link", out var lEl) ? lEl.GetString()?.Trim() : null;
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        idx++;
                        continue;
                    }

                    var rel = new List<string>();
                    if (n.TryGetProperty("relatedTickers", out var relEl) && relEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in relEl.EnumerateArray())
                        {
                            var raw = r.GetString()?.Trim().ToUpperInvariant();
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            if (raw.EndsWith(".SA", StringComparison.OrdinalIgnoreCase)) raw = raw[..^3];
                            if (MarketProxyService.IsSafeSymbol(raw) && !rel.Contains(raw, StringComparer.OrdinalIgnoreCase))
                            {
                                rel.Add(raw);
                                if (rel.Count >= 4) break;
                            }
                        }
                    }

                    var publisher = n.TryGetProperty("publisher", out var pEl) && !string.IsNullOrWhiteSpace(pEl.GetString())
                        ? pEl.GetString()!.Trim()
                        : "Yahoo Finance";

                    string? publishedAt = null;
                    if (n.TryGetProperty("providerPublishTime", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number && tsEl.TryGetInt64(out var unix) && unix is > 0 and < 253402300800)
                    {
                        publishedAt = DateTimeOffset.FromUnixTimeSeconds(unix).ToString("O");
                    }

                    var id = n.TryGetProperty("uuid", out var uEl) && !string.IsNullOrWhiteSpace(uEl.GetString())
                        ? uEl.GetString()!
                        : $"yf-{query}-{idx}";

                    items.Add(new NewsItemDto(
                        id,
                        title,
                        publisher,
                        link,
                        publishedAt,
                        ClassifyNewsCategory(title, rel, portfolioSet),
                        rel,
                        "yahoo")
                    { Language = n.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null });
                    idx++;
                }

                return items;
            }
            catch
            {
                // Try next host
            }
        }

        throw new HttpRequestException("Feed indisponível");
    }

    private async Task<List<NewsItemDto>> FetchGoogleNewsBrRssAsync(
        string queryStr,
        HashSet<string> portfolioSet,
        CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("MarketUpstream");
            var url = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(queryStr)}&hl=pt-BR&gl=BR&ceid=BR:pt-419";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/rss+xml, application/xml, text/xml");

            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException("Feed indisponível");

            var xmlText = await res.Content.ReadAsStringAsync(ct);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var reader = XmlReader.Create(new StringReader(xmlText), settings);
            var doc = XDocument.Load(reader);
            if (doc.Root?.Element("channel") == null) throw new InvalidDataException();

            var items = new List<NewsItemDto>();
            var count = 0;
            foreach (var itemEl in doc.Descendants("item"))
            {
                if (count >= 10) break;
                var rawTitle = CleanText(itemEl.Element("title")?.Value);
                var link = CleanText(itemEl.Element("link")?.Value);
                if (string.IsNullOrWhiteSpace(rawTitle))
                {
                    continue;
                }

                var publisher = CleanText(itemEl.Element("source")?.Value);
                if (string.IsNullOrWhiteSpace(publisher)) publisher = "Mercado Financeiro";

                var cleanTitle = TrailingPublisherRegex().Replace(rawTitle, string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = rawTitle;

                var pubRaw = itemEl.Element("pubDate")?.Value;
                var publishedAt = DateTimeOffset.TryParse(pubRaw, out var parsedDate)
                    ? parsedDate.ToUniversalTime().ToString("O")
                    : null;

                var matchedTickers = new List<string>();
                var upperTitle = cleanTitle.ToUpperInvariant();
                foreach (var t in portfolioSet)
                {
                    if (t.Length >= 4 && upperTitle.Contains(t, StringComparison.Ordinal))
                    {
                        matchedTickers.Add(t);
                    }
                }

                var prefix = cleanTitle.Length > 24 ? cleanTitle[..24] : cleanTitle;
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(prefix))
                    .Replace("+", string.Empty)
                    .Replace("/", string.Empty)
                    .Replace("=", string.Empty);

                items.Add(new NewsItemDto(
                    $"rss-{count}-{b64}",
                    cleanTitle,
                    publisher,
                    link,
                    publishedAt,
                    ClassifyNewsCategory(cleanTitle, matchedTickers, portfolioSet),
                    matchedTickers,
                    "rss")
                { Language = doc.Descendants("language").FirstOrDefault()?.Value });

                count++;
            }

            return items;
        }
        catch
        {
            throw new HttpRequestException("Feed indisponível");
        }
    }

    private static string ClassifyNewsCategory(string title, List<string> tickers, HashSet<string> portfolioSet)
    {
        var upper = title.ToUpperInvariant();
        foreach (var t in tickers)
        {
            if (portfolioSet.Contains(t)) return "Carteira";
        }
        foreach (var p in portfolioSet)
        {
            if (p.Length >= 4 && upper.Contains(p, StringComparison.Ordinal)) return "Carteira";
        }
        if (FiiNewsRegex().IsMatch(upper)) return "FIIs";
        if (MacroNewsRegex().IsMatch(upper)) return "Macro";
        if (GlobalNewsRegex().IsMatch(upper)) return "Global / EUA";
        return "Brasil / B3";
    }

    private static bool IsSafeHttpUrl(string raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase));

    private static string CleanText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decoded = WebUtility.HtmlDecode(value);
        return HtmlTagRegex().Replace(decoded, string.Empty).Trim();
    }

    private static List<string> BuildAllowlistedLogoCandidates(string ticker)
    {
        var urls = new List<string>();
        var baseCrypto = ticker.EndsWith("-USD", StringComparison.OrdinalIgnoreCase) ||
                         ticker.EndsWith("-BRL", StringComparison.OrdinalIgnoreCase)
            ? ticker[..^4]
            : ticker;

        if (CryptoIconTickers.Contains(baseCrypto))
        {
            urls.Add($"https://assets.coincap.io/assets/icons/{baseCrypto.ToLowerInvariant()}@2x.png");
        }

        var isB3 = B3LogoRegex().IsMatch(ticker);
        var root4 = ticker.Length >= 4 ? ticker[..4] : ticker;

        if (isB3)
        {
            urls.Add($"https://icons.brapi.dev/icons/{Uri.EscapeDataString(ticker)}.svg");
            urls.Add($"https://icons.brapi.dev/icons/{Uri.EscapeDataString(root4)}.svg");
        }
        else if (UsLogoRegex().IsMatch(ticker))
        {
            if (ticker.Length is >= 3 and <= 5)
            {
                urls.Add($"https://icons.brapi.dev/icons/{Uri.EscapeDataString(ticker)}.svg");
            }
            urls.Add($"https://images.financialmodelingprep.com/symbol/{Uri.EscapeDataString(ticker)}.png");
        }

        if (CuratedLogoDomains.TryGetValue(ticker, out var domain) ||
            CuratedLogoDomains.TryGetValue(root4, out domain))
        {
            urls.Add($"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=128");
        }

        return urls;
    }
}
