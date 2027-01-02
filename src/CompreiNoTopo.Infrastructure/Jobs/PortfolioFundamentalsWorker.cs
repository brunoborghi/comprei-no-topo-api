using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;



[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CompreiNoTopo.Api")]

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class PortfolioFundamentalsWorker(IPortfolioReader portfolios, MarketEnrichment market,
    IConfiguration config, ISettings settings, ILogger<PortfolioFundamentalsWorker> logger, OfficialMarketCollector official,
    JobReservations jobs, WealthHistoryBackfill? history = null, PortfolioReleases? releases = null,
    IProductEvents? events = null)
{
    public async Task<(int Total, int Missing)?> Sweep(CancellationToken ct)
    {
        var round = new JobRound(ServerJob.PortfolioFundamentals, jobs, events);
        // The history goes by portfolio. It is one round for all of them, and its event names none.
        var wealth = new JobRound(ServerJob.WealthBackfill, jobs, events);
        try { return await round.RunAsync(() => SweepAsync(round, wealth, ct)); }
        finally { await Task.WhenAll(round.TellAsync(), wealth.TellAsync()); }
    }

    private async Task<(int Total, int Missing)?> SweepAsync(JobRound round, JobRound wealth, CancellationToken ct)
    {
        var ids = (config["Market:OfficialOwners"] ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (!settings.Bool("flags.fundamentalsEnabled") || !portfolios.IsConfigured ||
            ids.Length is 0 or > 100 || ids.Any(id => id.Contains('/'))) return null;
        var positions = new HashSet<(string Owner, string Ticker, string Category)>();
        var period = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 21600;
        var missing = 0;
        var pairs = new List<ComparedPair>();
        var issuers = new List<IssuerSource>();
        foreach (var uid in ids)
        {
            var book = (await portfolios.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(releases);
            var held = await market.Complement(jobs, book.Assets.Select(a => Position(uid, a)).OfType<(string Ticker, string Category)>()
                .Where(p => !positions.Contains(("", p.Ticker, p.Category))).Take(500), ct);
            foreach (var asset in book.Assets)
            {
                if (Position(uid, asset) is not { } symbol) continue;
                var personal = symbol.Category is "Renda Fixa" or "Previdência / Outros";
                if (!positions.Add((personal ? uid : "", symbol.Ticker, symbol.Category))) continue;
                if (positions.Count > 500) throw new InvalidDataException("Lote de posições excedido.");
                var identity = $"fundamentals/{symbol.Category}/{symbol.Ticker}/" + (personal ? uid : "");
                var version = personal ? $"{period}/{book.Coverage!.Revision}/{book.Coverage.ReadToken}" : period.ToString();
                try
                {
                    var refreshed = await jobs.RunAsync(identity, version, TimeSpan.FromSeconds(90),
                        (lease, token) => Refresh(personal ? book : null, symbol.Ticker, symbol.Category, lease, pairs, issuers, token),
                        ok => ok, ct);
                    if (!refreshed || held.Contains(symbol.Ticker)) missing++;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    missing++;
                    logger.LogWarning("Portfolio sweep failed for {Category}: {Kind}", symbol.Category, ex.GetType().Name);
                }
            }
            if (history != null) await wealth.RunAsync(() => history.Recover(book, ct));
        }
        await market.Compare(jobs, pairs, issuers, ct);
        if (missing > 0) round.Incomplete();
        logger.LogInformation("Fundamentals sweep: positions={Total}, missing={Missing}", positions.Count, missing);
        return (positions.Count, missing);
    }

    /// A position is up to date by what goes out: the provider or the own calculation. The pages alone do not count.
    private async Task<bool> Refresh(PortfolioSnapshot? book, string ticker, string category, JobLease lease,
        List<ComparedPair> pairs, List<IssuerSource> issuers, CancellationToken ct)
    {
        var brazilian = category is "Ações BR" or "FIIs";
        var pages = brazilian ? await market.Collect(ticker, category, lease.Step("pages"), ct) : null;
        var served = brazilian ? await market.Find(ticker, category, ct) : null;
        var provided = served?.Sources.FirstOrDefault(x => x.Source == ConsolidatedMarket.Provider);
        if (provided != null)
            foreach (var page in pages?.Sources ?? []) pairs.AddRange(ComparisonDays.Pairs(ticker, provided, page));
        var now = DateTimeOffset.UtcNow;
        var current = served != null && served.CollectedAt.AddDays(1) > now;
        var cnpj = pages?.Cnpj ?? served?.Cnpj;
        if (category == "Ações BR")
        {
            var issuer = await official.Identify(ticker, provided?.Cnpj, pages?.Cnpj, ct);
            cnpj = issuer.Cnpj;
            issuers.Add(new(ticker, issuer.Origin, provided?.Cnpj is { } known && pages?.Sources.Any(x => x.Cnpj != null && x.Cnpj != known) == true));
        }
        // Two companies under one ticker and nothing better than the pages: the own calculation cannot tell which filing to read.
        if (pages?.IdentityStatus == "conflict" && (category == "FIIs" || cnpj == null)) return current;
        var reference = pages?.Sources.FirstOrDefault(x => x.Source == "investidor10" && x.CollectedAt.AddDays(1) > now);
        var result = await official.Sync(book, ticker, category, cnpj, lease.Step("indicators"), ct, reference);
        return current || result != null && result.CollectedAt.AddDays(1) > DateTimeOffset.UtcNow &&
            (result.Metrics.Count > 0 || result.IssuerId != null);
    }

    internal static (string Ticker, string Category)? Position(string uid, PortfolioAsset asset) =>
        Position(uid, new Dictionary<string, object>
        {
            ["ticker"] = asset.Ticker,
            ["assetClass"] = asset.AssetClass,
            ["quantity"] = asset.Quantity,
            ["ownerId"] = asset.OwnerId
        });

    internal static (string Ticker, string Category)? Position(string uid, IReadOnlyDictionary<string, object> data)
    {
        if (data.GetValueOrDefault("ownerId") as string != uid ||
            data.GetValueOrDefault("assetClass") is not string category ||
            data.GetValueOrDefault("quantity") is not (double and > 0 or long and > 0) ||
            data.GetValueOrDefault("ticker") is not string raw) return null;
        var ticker = raw.Trim().ToUpperInvariant();
        if (ticker.EndsWith(".SA", StringComparison.Ordinal)) ticker = ticker[..^3];
        var pattern = category switch
        {
            "Ações BR" or "FIIs" or "BDRs" => @"^[A-Z0-9]{4}[0-9]{1,2}$",
            "Stocks EUA" => @"^[A-Z]{1,6}(-[A-Z])?$",
            "Cripto" => "^BTC$",
            "Renda Fixa" or "Tesouro" or "Previdência / Outros" => @"^[A-Z0-9][A-Z0-9_-]{0,79}$",
            _ => null
        };
        if (pattern == null || !System.Text.RegularExpressions.Regex.IsMatch(ticker, pattern)) return null;
        return (ticker, category);
    }
}
