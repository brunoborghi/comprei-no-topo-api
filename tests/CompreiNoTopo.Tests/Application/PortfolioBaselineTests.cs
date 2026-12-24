using System.Diagnostics;
using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class PortfolioBaselineTests
{
    [Fact]
    public async Task MeasureSyntheticSnapshot()
    {
        var file = Environment.GetEnvironmentVariable("PORTFOLIO_BASELINE");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var results = new List<object>();
        foreach (var size in new[] { 0, 250, 500, 501, 2000, 5000, 5001, 20000 })
        {
            var all = Enumerable.Range(0, size).Select(i => new PortfolioTransaction(
                $"tx{i:D6}", "fixture", new DateOnly(2025, 1, 1).AddDays(i%365).ToString("yyyy-MM-dd"),
                "Negociação", "Compra", $"SYN{i%10:D2}", "Ações BR", 1, 10, 10, 0, "Confirmado", "")).ToList();
            var assets = PortfolioConsolidationEngine.ConsolidatePositions("fixture", all);
            Assert.Equal(size, assets.Sum(a => a.Quantity));
            foreach (var count in new[] {Math.Min(size, 5000), size}.Distinct())
            foreach (var warm in new[] {false, true})
            {
                var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
                repo.Transactions.AddRange(all.Take(count));
                repo.Assets.AddRange(assets);
                if (warm && size > 0)
                    await repo.SaveConsolidatedSummaryAsync("fixture",
                        PortfolioConsolidationEngine.BuildConsolidatedSummary(all, assets), default);
                var get = new GetPortfolioUseCase(repo);
                var samples = new List<double>();
                int bytes = 0;
                int runs = file == null ? 1 : 33;
                for (int i = 0; i < runs; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    var result = await get.ExecuteAsync("fixture", default);
                    var payload = JsonSerializer.SerializeToUtf8Bytes(result, options);
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Assert.Equal(i + 1, repo.SnapshotCalls);
                    Assert.Equal(count, result.Transactions.Count);
                    Assert.Equal(size > 0, result.ConsolidatedSummary != null);
                    if (file == null)
                    {
                        using var document = JsonDocument.Parse(payload);
                        var root = document.RootElement;
                        Assert.Equal("fixture", root.GetProperty("ownerId").GetString());
                        Assert.Equal(count, root.GetProperty("transactions").GetArrayLength());
                        Assert.Equal(JsonValueKind.Object, root.GetProperty("classTargets").ValueKind);
                        var summary = root.GetProperty("consolidatedSummary");
                        Assert.Equal(size == 0 ? JsonValueKind.Null : JsonValueKind.Object, summary.ValueKind);
                        if (size > 0)
                            Assert.Equal(size * 10d, summary.GetProperty("totalInvestedBrl").GetDouble());
                    }
                    bytes = payload.Length;
                    if (runs == 1 || i >= 3) samples.Add(ms);
                }
                samples.Sort();
                double P(double p) => Math.Round(samples[(int)Math.Ceiling(samples.Count*p)-1], 4);
                results.Add(new {size, count, callsPerRun = repo.SnapshotCalls / runs,
                    returnedRecords = count + assets.Count + (warm && size > 0 ? 1 : 0), assets = assets.Count, warm, bytes, runs = samples.Count,
                    p50 = P(.50), p95 = P(.95), samplesMs = samples.Select(x => Math.Round(x,4))});
            }
        }
        if (file != null)
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(results, new JsonSerializerOptions {WriteIndented=true}) + "\n");
    }
}
