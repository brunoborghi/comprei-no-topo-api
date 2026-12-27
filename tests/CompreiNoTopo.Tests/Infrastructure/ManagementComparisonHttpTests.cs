using Microsoft.AspNetCore.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Theory]
    [InlineData("0", "0")]
    [InlineData("1", "0")]
    [InlineData("0", "1")]
    [InlineData("1", "1")]
    public async Task ManagementComparisonTracksSelectedRevisionWithoutChangingAccountsOrReports(
        string disableRisk, string disableFire)
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var basis = await repo.ReadCompleteAsync("test", default);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [], []);
        ReturnReport Report(string revision, decimal close)
        {
            var covered = ObservedReturns.Link("instrument", "A", [
                new("2026-01", 100, 100, 100, 100, 0, null, null, "close", "ptax"),
                new("2026-02", close, 100, 0, 0, 0, null, null, "close")]);
            var gap = ObservedReturns.Link("instrument", "B", [
                new("2026-01", 200, 200, 200, 200, null, null, "income_coverage", "close"),
                new("2026-02", 220, 200, 0, 0, null, null, "income_coverage", "close")]);
            return new("returns.v1", revision, "2026-02-28", "modified_dietz_monthly",
                gap with { Scope = "portfolio", Key = "BRL" }, [], [covered, gap, covered with { Key = "RDB-1" }], 1);
        }
        var current = Report("current", 110);
        var prior = Report("prior", 95);
        var saved = ObservedReturns.Project(summary, current) with { PriorReturns = prior };
        await repo.CommitAsync(basis, [], null, [], saved, default);
        var revision = repo.Revision;
        using var parent = Host(repo);
        using var host = parent.WithWebHostBuilder(builder => builder
            .UseSetting("CNT_DISABLE_RISK", disableRisk)
            .UseSetting("CNT_DISABLE_FIRE", disableFire));
        using var client = Client(host);
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Base)).StatusCode);
        foreach (var (query, key, rate) in new[] { ("", "current", 10m), ("?returnsRevision=prior", "prior", -5m) })
        {
            using var response = await client.GetAsync(Base + query);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore && response.Headers.CacheControl.Private);
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(disableRisk != "1", payload.TryGetProperty("risk", out var risk) && risk.ValueKind == JsonValueKind.Object);
            Assert.Equal(disableFire != "1", payload.TryGetProperty("fire", out var fire) && fire.ValueKind == JsonValueKind.Object);
            var comparison = payload.GetProperty("managementComparison");
            Assert.True(comparison.GetProperty("managementOnly").GetBoolean());
            Assert.Equal(key, comparison.GetProperty("revision").GetString());
            var feb = comparison.GetProperty("months")[1];
            Assert.Equal(rate, feb.GetProperty("subsetReturnPct").GetDecimal());
            Assert.Equal(1, feb.GetProperty("included").GetInt32());
            Assert.Equal(1, feb.GetProperty("exclusionReasons").GetProperty("rdb_deferred").GetInt32());
            Assert.Equal(1, feb.GetProperty("estimated").GetInt32());
            Assert.Equal(1, feb.GetProperty("exclusionReasons").GetProperty("income_coverage").GetInt32());
            var canonical = payload.GetProperty("consolidatedSummary");
            Assert.Equal(key, canonical.GetProperty("returns").GetProperty("revision").GetString());
            Assert.False(canonical.TryGetProperty("totalProfitabilityPct", out var pct) && pct.ValueKind != JsonValueKind.Null);
            Assert.False(canonical.TryGetProperty("managementComparison", out _));
        }
        Assert.Equal(revision, repo.Revision);
        Assert.Equal(saved, repo.Summary);
    }
}
