using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed class QueryAssetProfile(IMarketDiscovery marketService, IConsolidatedMarketReader store,
    IOfficialIndicatorsReader official, IRealEstateFundReader funds, TimeProvider clock)
{
    public async Task<DynamicAssetProfilePayload?> ExecuteAsync(string cleanTicker, CancellationToken ct)
    {
        var profile = await marketService.GetDynamicAssetProfileAsync(cleanTicker, ct);
        if (profile != null && profile.AssetClass is "Stocks EUA" or "BDRs" &&
            await official.Read(profile.Ticker, profile.AssetClass, ct) is { } issuer &&
            issuer.CollectedAt.AddDays(1) > clock.GetUtcNow() && !issuer.Issues.Contains("old_fiscal_year") &&
            (!issuer.Issues.Contains("newer_annual_filing_not_structured") || issuer.Issues.Contains("provisional_yahoo_annual")) &&
            issuer.Metrics.TryGetValue("roePct", out var roe))
            profile = profile with
            {
                Fundamentals = profile.Fundamentals with { RoePct = roe.Value },
                Source = profile.Source + "+" + issuer.Source
            };
        if (profile == null) return null;

        var reading = profile.AssetClass == "FIIs" ? funds.ReadAsync(profile.Ticker, ct) : null;
        var item = await store.ReadAsync(profile.Ticker, profile.AssetClass, ct);
        // The book of a fund has a filing of its own, and does not wait for the table of the last day.
        var book = reading is null ? null : (await reading).Value?.Indicators;
        // The yield of a fund is the one of its indicators whatever their age, or the two would differ on one screen.
        var paid = reading is null || item?.Data.DividendYieldPct is null ? null : item;
        if (item != null && item.CollectedAt.AddDays(1) <= clock.GetUtcNow()) item = null;
        return item == null && book == null && paid == null ? profile : Fill(profile, item, book, paid ?? item);
    }

    /// The same order of the indicators of the ticker: brapi, then the own calculation. What neither has stays as the profile had it.
    private static DynamicAssetProfilePayload Fill(DynamicAssetProfilePayload profile, ConsolidatedMarket? item, FiiIndicators? book,
        ConsolidatedMarket? paid)
    {
        var sources = profile.Source.Split('+').ToList();
        double? First(string key, double? served, double? old, double? filed = null, ConsolidatedMarket? from = null)
        {
            from ??= item;
            if (OfficialIndicators.Restricted(profile.Ticker, key) && from?.Official?.VerifiedException(key) != true) return null;
            if (filed != null) sources.Add(ConsolidatedMarket.Provider);
            else if (served != null && from!.Checks.TryGetValue(key, out var check)) sources.AddRange(check.Selected.Split('+'));
            return filed ?? served ?? old;
        }
        var (f, data) = (profile.Fundamentals, item?.Data);
        var fundamentals = f with
        {
            Pl = First("pl", data?.Pl, f.Pl),
            Pvp = First("pvp", data?.Pvp, f.Pvp, book?.Pvp),
            Lpa = First("lpa", data?.Lpa, f.Lpa),
            Vpa = First("vpa", data?.Vpa, f.Vpa, book?.NavPerShare),
            RoePct = First("roePct", data?.RoePct, f.RoePct),
            DividendYieldPct = First("dividendYieldPct", paid?.Data.DividendYieldPct, f.DividendYieldPct ?? profile.Dy12m, from: paid)
        };
        return profile with
        {
            Dy12m = paid?.Data.DividendYieldPct ?? profile.Dy12m,
            DividendYieldOrigin = paid?.DividendYieldOrigin,
            Fundamentals = fundamentals,
            Source = string.Join("+", sources.Distinct())
        };
    }
}
