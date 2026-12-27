using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed class QueryAssetProfile(IMarketDiscovery marketService, IConsolidatedMarketReader store,
    IOfficialIndicatorsReader official, TimeProvider clock)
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
        if (profile != null && await store.ReadAsync(profile.Ticker, profile.AssetClass, ct) is { } item &&
            item.CollectedAt.AddDays(1) > clock.GetUtcNow())
        {
            profile = item.Data.Fill(profile, string.Join("+", item.Sources.Select(x => x.Source)));
            var f = profile.Fundamentals;
            double? Resolve(string key, double? old) => OfficialIndicators.Restricted(profile.Ticker, key) &&
                item.Official?.VerifiedException(key) != true ? null :
                item.Official?.Metrics.GetValueOrDefault(key)?.Value ?? old;
            var dy = Resolve("dividendYieldPct", profile.Dy12m);
            profile = profile with
            {
                Dy12m = dy,
                Fundamentals = f with
                {
                    Pl = Resolve("pl", f.Pl),
                    Pvp = Resolve("pvp", f.Pvp),
                    Lpa = Resolve("lpa", f.Lpa),
                    Vpa = Resolve("vpa", f.Vpa),
                    RoePct = Resolve("roePct", f.RoePct),
                    DividendYieldPct = dy
                },
                Source = item.Official == null ? profile.Source : profile.Source + "+" + item.Official.Source
            };
        }
        return profile;
    }
}
