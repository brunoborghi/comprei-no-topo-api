using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed record FundamentusRow(double? Pl, double? Pvp, double? RoePct, double? DividendYieldPct,
    double? EvEbitda, double? RoicPct, double? FfoYieldPct, double? VacancyPct, double? Lpa = null, double? Vpa = null)
{
    public FundamentusRow Filter(string? disabled)
    {
        var off = (disabled ?? "").Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        double? Allow(string key, double? value) => off.Contains(key) ? null : value;
        return new(Allow("pl", Pl), Allow("pvp", Pvp), Allow("roePct", RoePct),
            Allow("dy12m", Allow("dividendYieldPct", DividendYieldPct)), Allow("evEbitda", EvEbitda),
            Allow("roicPct", RoicPct), Allow("ffoYieldPct", FfoYieldPct), Allow("vacancyPct", VacancyPct), Allow("lpa", Lpa), Allow("vpa", Vpa));
    }

    /// Without what no source may publish of the ticker.
    public FundamentusRow Withhold(string ticker) => Filter(string.Join(',', new[]
        { "pl", "pvp", "roePct", "dividendYieldPct", "evEbitda", "roicPct", "ffoYieldPct", "vacancyPct", "lpa", "vpa" }
        .Where(key => OfficialIndicators.Restricted(ticker, key))));

    public DynamicAssetProfilePayload Fill(DynamicAssetProfilePayload profile, string source = "fundamentus")
    {
        var f = profile.Fundamentals;
        // The source's yield does not necessarily use the profile's 365-day window.
        var merged = f with { Pl = f.Pl ?? Pl, Pvp = f.Pvp ?? Pvp, RoePct = f.RoePct ?? RoePct, Lpa = f.Lpa ?? Lpa, Vpa = f.Vpa ?? Vpa };
        return merged == f ? profile : profile with { Fundamentals = merged, Source = profile.Source + "+" + source };
    }
}
