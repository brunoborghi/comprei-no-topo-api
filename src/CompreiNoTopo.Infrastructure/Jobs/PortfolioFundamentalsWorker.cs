using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;



[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CompreiNoTopo.Api")]

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class PortfolioFundamentalsWorker(IPortfolioReader portfolios, MarketEnrichment market,
    IConfiguration config, ILogger<PortfolioFundamentalsWorker> logger, OfficialMarketCollector official,
    JobReservations jobs, WealthHistoryBackfill? history = null, PortfolioReleases? releases = null)
{
    public async Task<(int Total, int Missing)?> Sweep(CancellationToken ct)
    {
        var ids = (config["Market:OfficialOwners"] ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (!config.GetValue("Fundamentals:Enabled", true) || !portfolios.IsConfigured ||
            ids.Length is 0 or > 100 || ids.Any(id => id.Contains('/'))) return null;
        var positions = new HashSet<(string Owner, string Ticker, string Category)>();
        var period = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 21600;
        var missing = 0;
        foreach (var uid in ids)
        {
            var book = (await portfolios.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(releases);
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
                        (lease, token) => Refresh(personal ? book : null, symbol.Ticker, symbol.Category, lease, token),
                        ok => ok, ct);
                    if (!refreshed) missing++;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    missing++;
                    logger.LogWarning("Portfolio sweep failed for {Category}: {Kind}", symbol.Category, ex.GetType().Name);
                }
            }
            if (history != null) await history.Recover(book, ct);
        }
        logger.LogInformation("Fundamentals sweep: positions={Total}, missing={Missing}", positions.Count, missing);
        return (positions.Count, missing);
    }

    private async Task<bool> Refresh(PortfolioSnapshot? book, string ticker, string category, JobLease lease, CancellationToken ct)
    {
        var pages = category is "Ações BR" or "FIIs" ? await market.Find(ticker, category, ct, lease.Step("pages")) : null;
        if (pages?.IdentityStatus == "conflict") return false;
        var reference = pages?.Sources.FirstOrDefault(x => x.Source == "investidor10" &&
            x.CollectedAt.AddDays(1) > DateTimeOffset.UtcNow);
        var result = await official.Sync(book, ticker, category, pages?.Cnpj, lease.Step("indicators"), ct, reference);
        return result != null && result.CollectedAt.AddDays(1) > DateTimeOffset.UtcNow &&
            (result.Metrics.Count > 0 || result.IssuerId != null) ||
            pages != null && pages.CollectedAt.AddDays(1) > DateTimeOffset.UtcNow;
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
