using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using System.Text.Json;
using CompreiNoTopo.Api.Contracts;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class FinancialContractTests
{
    [Fact]
    public void V1KeepsNullsEstimatesAndPercentageUnits()
    {
        var book = new CompreiNoTopo.Domain.Entities.PortfolioSnapshot(
            "synthetic", [], [], [], [], [], new(), "", Coverage: new(19, 19, 0, 0, 0, true, "current"));
        var cutoff = new DateOnly(2026, 3, 12);
        var payload = new
        {
            tax = TaxReport.Build(book, "synthetic", 2026, cutoff) with
            {
                ReconciliationTemplate = TaxReconciliation.Template(book, 2026, cutoff)
            },
            benchmarks = new BenchmarkResponse([
                new("^BVSP", "Ibovespa", "BRL", new Dictionary<string,decimal> { ["2025-01"] = -1.25m, ["2025-02"] = 0 }),
                new("IFIX", "IFIX", "BRL", new Dictionary<string,decimal>())]),
            insufficient = new RiskMetric(null, 11, "insufficient_overlap"),
            estimated = new RiskMetric(1.25, 12, null, "daily_twr_with_rdb"),
            evidence = new IncomeEvidenceResponse(null, "synthetic", new(2025, 12, 31), [], [], [], [],
                19, null, [], [], [], null, null, null, null)
        };
        var json = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
        var tax = json.GetProperty("tax");
        Assert.Equal(3, tax.GetProperty("calendar").GetArrayLength());
        Assert.Equal(3, tax.GetProperty("assessment").GetProperty("periods").GetArrayLength());
        Assert.Equal(19, tax.GetProperty("revision").GetInt64());
        var indices = json.GetProperty("benchmarks").GetProperty("indices");
        Assert.Equal(-1.25m, indices[0].GetProperty("returnsPct").GetProperty("2025-01").GetDecimal());
        Assert.Empty(indices[1].GetProperty("returnsPct").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("insufficient").GetProperty("value").ValueKind);
        Assert.Equal("daily_twr_with_rdb", json.GetProperty("estimated").GetProperty("estimate").GetString());
        Assert.True(json.GetProperty("evidence").GetProperty("managementOnly").GetBoolean());
        if (Environment.GetEnvironmentVariable("FINANCIAL_FIXTURE") is { } path)
            File.WriteAllText(path, json.GetRawText());
    }

    [Fact]
    public void NationalAndOfficialRepresentationsKeepTheirOriginalKeys()
    {
        var now = DateTimeOffset.Parse("2026-12-26T12:00:00Z");
        var report = new OfficialIndicators("TEST", "Stocks EUA", "fixture", now);
        report.Add("pl", 10, "x", "fixture");
        TickerFundamentalsResponse[] rows = [
            new OfficialFundamentalsResponse("TEST",report,now),
            new ConsolidatedFundamentalsResponse("TEST3",new("Ações BR",now.AddDays(-2),
                new(0,null,null,null,null,null,null,null),null,null,null,"unknown",[],[],["dy"]),now)];
        var data = JsonSerializer.SerializeToElement(rows, JsonSerializerOptions.Web);
        Assert.False(data[0].TryGetProperty("$type", out _));
        Assert.False(data[0].TryGetProperty("cnpj", out _));
        Assert.False(data[0].GetProperty("stale").GetBoolean());
        Assert.Equal(10, data[0].GetProperty("fundamentals").GetProperty("pl").GetDouble());
        Assert.True(data[1].GetProperty("stale").GetBoolean());
        Assert.Equal(JsonValueKind.Null, data[1].GetProperty("official").ValueKind);
        Assert.Equal(0, data[1].GetProperty("fundamentals").GetProperty("pl").GetDouble());
        Assert.Equal(JsonValueKind.Null, data[1].GetProperty("fundamentals").GetProperty("pvp").ValueKind);
        Assert.Equal("dy", data[1].GetProperty("unavailable")[0].GetString());
    }
}
