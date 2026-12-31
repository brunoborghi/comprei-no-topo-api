using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// Names without a product in them are published next to the ones that carry "rdb".
public class NeutralNamesTests
{
    static readonly DateOnly Start = new(2026, 1, 5), Today = new(2026, 4, 30);

    static ReturnReport Report()
    {
        var time = new ConsolidationTime(new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero), Today);
        PortfolioTransaction Row(string ticker, double amount) => new(ticker, "u", "2026-01-05", "Negociação", "Compra", ticker,
            "Renda Fixa", null, null, amount, 0, "Confirmado", "", YieldCurve: new("pct_cdi", 100));
        PortfolioTransaction[] rows = [Row("RDB-A", 1000), Row("CDB-B", 500)];
        var market = new ConsolidationMarketContext(AsOfDate: Today,
            HistoricalDailyCdiPct: Enumerable.Range(0, Today.DayNumber - Start.DayNumber + 1).Select(Start.AddDays)
                .Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, _ => 0.05),
            DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("UNRELATED", Today)] = 1 });
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, "u", rows, null, market);
        return PortfolioConsolidationEngine.BuildConsolidatedSummary(time, rows, assets, marketContext: market).Returns!;
    }

    [Fact]
    public void TheRevisionOfTheReturnsIsTheOneFromBeforeTheNeutralNames() =>
        // The neutral names stay out of the revision. It changed with the content: the evidence map, one
        // rdb_gross_cdi for each month and known_payments_only only where a payment is missing; then one contract_curve for each month.
        // It changed a third time with the list of estimated months of each instrument, empty here.
        Assert.StartsWith("F2CCE470918AC7BD800F34C09B3DF2CD74A6C52DA", Report().Revision);

    [Fact]
    public void EachOldNameHasANeutralOneWithTheSameContent()
    {
        var report = Report();
        var json = JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web);
        var daily = json.GetProperty("dailyTwr");
        Assert.Equal("ledger", daily.GetProperty("rdbSource").GetString());
        Assert.Equal("ledger", daily.GetProperty("fixedIncomeSource").GetString());
        Assert.Equal("portfolio_including_rdb", daily.GetProperty("scope").GetString());
        Assert.Equal("portfolio_including_fixed_income", daily.GetProperty("neutralScope").GetString());

        var management = json.GetProperty("managementScope");
        Assert.Equal("portfolio_ex_rdb", management.GetProperty("scope").GetString());
        Assert.Equal("portfolio_ex_deferred_fixed_income", management.GetProperty("neutralScope").GetString());
        Assert.All(management.GetProperty("months").EnumerateArray(), m =>
            Assert.Equal((1, 1), (m.GetProperty("deferredRdb").GetInt32(), m.GetProperty("deferredFixedIncome").GetInt32())));
        var primary = json.GetProperty("primaryManagement");
        Assert.Equal("portfolio_including_rdb", primary.GetProperty("scope").GetString());
        Assert.Equal("portfolio_including_fixed_income", primary.GetProperty("neutralScope").GetString());

        // The counters keep one key for each reason. A second key would be counted twice by whoever adds them up.
        var signals = json.GetProperty("neutralSignals");
        Assert.Equal("contract_curve", signals.GetProperty("rdb_gross_cdi").GetString());
        var estimates = daily.GetProperty("months")[0].GetProperty("estimates");
        Assert.True(estimates.TryGetProperty("rdb_gross_cdi", out _));
        foreach (var name in new[] { "rdb_deferred", "rdb_curve", "rdb_gross_cdi", "rdb_excess_redemption" })
            Assert.DoesNotContain("rdb", signals.GetProperty(name).GetString());
        Assert.Equal(4, signals.EnumerateObject().Count());

        var metric = JsonSerializer.SerializeToElement(new RiskMetric(1, 12, null, "daily_twr_with_rdb"), JsonSerializerOptions.Web);
        Assert.Equal("daily_twr", metric.GetProperty("neutralEstimate").GetString());
        Assert.False(JsonSerializer.SerializeToElement(new RiskMetric(1, 12), JsonSerializerOptions.Web).TryGetProperty("neutralEstimate", out _));
    }

    [Fact]
    public void AReportStoredBeforeOrAfterReadsTheSame()
    {
        var report = Report();
        var read = JsonSerializer.Deserialize<ReturnReport>(JsonSerializer.Serialize(report))!;
        Assert.Equal(JsonSerializer.Serialize(report), JsonSerializer.Serialize(read));
        Assert.Equal(report.Revision, read.Revision);
    }
}
