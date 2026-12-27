using CompreiNoTopo.Application.UseCases.Market;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using Xunit;
using static CompreiNoTopo.Infrastructure.Intelligence.DadosDeMercadoService;

namespace CompreiNoTopo.Tests.Infrastructure;

public class FundamentalsTests
{
    static JsonElement Row(int year, double? revenue = 100, double? profit = 10, int version = 1) =>
        JsonSerializer.SerializeToElement(new { year, version, revenue, net_income = profit, ebitda = 20, equity = 50, scale = "BILLIONS" });
    static List<JsonElement> Series() => Enumerable.Range(2020, 6).Select(y => Row(y)).ToList();
    static CvmFinancialsPayload Report(List<JsonElement> rows, string ticker = "PETR3") =>
        Annual(new(ticker, "Emissor", 9512, "dump", "2026-01-01", new(null, null, null, null, null, null, null, null), [], [], [], []), rows, rows);
    [Theory]
    [InlineData("FIIs", "not_applicable")]
    [InlineData("ETFs", "not_applicable")]
    [InlineData("stock", "issuer_conflict")]
    public void RejectWrongClassOrIssuer(string assetClass, string reason)
    {
        var data = Report([JsonSerializer.SerializeToElement(new { year = 2025, cvm_code = 9999, assetClass, revenue = 100, net_income = 20, equity = 40 })]);
        Assert.Null(data.Ratios.RoePct);
        Assert.Equal(reason, data.Reasons!["roePct"]);
        Assert.Empty(data.Incomes);
    }
    [Fact]
    public void SixYearsAndRestatement()
    {
        var rows = Series();
        rows.Insert(0, Row(2025, 200, 0, 2));
        var a = Report(rows);
        var b = Report(rows.AsEnumerable().Reverse().ToList(), "PETR4");
        Assert.Equal(a.Ratios, b.Ratios);
        Assert.NotEqual(a.Ticker, b.Ticker);
        Assert.Equal(6, a.Incomes.Count);
        Assert.Equal(14.87, a.Ratios.CagrRevenue5yPct);
        Assert.Equal(0, a.Ratios.RoePct);
        Assert.Equal(0, a.Ratios.NetMarginPct);
        Assert.Null(a.Ratios.CagrNetIncome5yPct);
        Assert.Null(a.Ratios.NetDebtToEbitda);
        Assert.Null(a.Ratios.RoicPct);
        Assert.Equal(2, a.Revisions![2025]);
        Assert.Equal("non_positive_series", a.Reasons!["cagrNetIncome5yPct"]);
    }
    [Theory]
    [InlineData("five", "six_consecutive_years_required")]
    [InlineData("gap", "six_consecutive_years_required")]
    [InlineData("duplicate", "ambiguous_revision")]
    [InlineData("zero", "non_positive_series")]
    [InlineData("negative", "non_positive_series")]
    [InlineData("absent", "missing_input")]
    public void NoInventedGrowth(string test, string reason)
    {
        var rows = Series();
        switch (test)
        {
            case "five": rows.RemoveAt(0); break;
            case "gap": rows[2] = Row(2019); break;
            case "duplicate": rows.Add(Row(2022, 900)); break;
            case "zero": rows[0] = Row(2020, 0); break;
            case "negative": rows[1] = Row(2021, -10); break;
            case "absent": rows[2] = Row(2022, null); break;
        }
        var r = Report(rows);
        Assert.Null(r.Ratios.CagrRevenue5yPct);
        Assert.Equal(reason, r.Reasons!["cagrRevenue5yPct"]);
        Assert.Equal(20, r.Ratios.RoePct);
        Assert.Null(r.Ratios.RoicPct);
    }
    [Fact]
    public void IndependentSwitchAndReference()
    {
        var a = Report(Series());
        var b = Publish(a, "roePct,cagrRevenue5yPct");
        Assert.Null(b.Ratios.RoePct);
        Assert.Equal("disabled", b.Reasons!["roePct"]);
        Assert.Equal(0, b.Ratios.CagrNetIncome5yPct);
        Assert.Equal(20, Publish(a, null).Ratios.RoePct);
        Assert.Equal(a.UpdatedAt, b.UpdatedAt);
        Assert.Null(Publish(a with { Source = "reference" }, null).Ratios.RoePct);
        Assert.Null(Publish(a with { Method = null }, null).Ratios.RoePct);
    }
    [Theory]
    [InlineData("FIIs", "TEST11")]
    [InlineData("ETFs", "BOVA11")]
    [InlineData("Ações BR", "PETR4")]
    [InlineData("Ações BR", "PETR3")]
    public void NoClientEstimatesInAi(string assetClass, string ticker)
    {
        var fake = JsonSerializer.SerializeToElement(new { roicPct = 78 });
        var request = new AnalyzeAssetRequest(ticker, "nome", assetClass, null, 22, "BRL", fake, fake, 98, fake, false);
        var effective = AnalyzeAsset.AnalysisContext(request, Report(Series()));
        Assert.Null(effective.Valuation);
        Assert.Null(effective.Score);
        Assert.Equal(ticker == "PETR3", effective.DreSummary.HasValue);
        Assert.Equal(ticker == "PETR3", effective.Fundamentals.HasValue);
        if (effective.Fundamentals is { } context) Assert.Equal(JsonValueKind.Null, context.GetProperty("ratios").GetProperty("roicPct").ValueKind);
    }
}
