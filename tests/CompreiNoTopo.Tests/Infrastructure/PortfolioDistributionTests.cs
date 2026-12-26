using System.Text.Json;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed partial class PortfolioReadWorkload
{
    private sealed record Distribution(string[] Dates, int RowBytes)
    {
        // The synthetic document with an empty notes field takes 225 storage
        // bytes including path and overhead. No individual lengths are inputs.
        private const int BaseBytes = 225;
        public int Padding(int i) => RowBytes / Dates.Length - BaseBytes + (i < RowBytes % Dates.Length ? 1 : 0);
        public int PhysicalCount(int n) => Dates.Take(n).GroupBy(d => d).Sum(g =>
            (g.Count() + DailyBlocks.Capacity - 1) / DailyBlocks.Capacity);

        public static Distribution Load(string file)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = document.RootElement;
            return Create(root.GetProperty("daysByCount").Deserialize<Dictionary<int, int>>()!,
                root.GetProperty("rows").GetInt32(), root.GetProperty("days").GetInt32(),
                root.GetProperty("blocks").GetInt32(), root.GetProperty("rowBytes").GetInt32());
        }

        public static Distribution Create(Dictionary<int, int> histogram, int rows, int days, int blocks, int bytes)
        {
            if (rows is < 55 or > 20000 || days is < 1 or > 690 || bytes < rows * BaseBytes ||
                bytes > 16 * 1024 * 1024 || bytes > rows * 3000 ||
                histogram.Any(kv => kv.Key <= 0 || kv.Key > rows || kv.Value <= 0 || kv.Value > days) ||
                histogram.Sum(e => (long)e.Value) != days || histogram.Sum(e => (long)e.Key * e.Value) != rows)
                throw new InvalidDataException("Invalid aggregate distribution.");

            var counts = histogram.OrderBy(e => e.Key).SelectMany(e => Enumerable.Repeat(e.Key, e.Value)).ToArray();
            // Synthetic timeline and IDs, independent of the chronology of the source.
            var random = new Random(6);
            random.Shuffle(counts);
            var dates = counts.SelectMany((count, offset) => Enumerable.Repeat(
                new DateOnly(2025, 1, 2).AddDays(offset).ToString("yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture), count)).ToArray();
            random.Shuffle(dates);
            var distribution = new Distribution(dates, bytes);
            if (distribution.PhysicalCount(rows) != blocks) throw new InvalidDataException("Invalid block count.");
            return distribution;
        }
    }

    [Fact]
    public void SyntheticDatesPreserveTheHistogramAndStoredSize()
    {
        var sample = Distribution.Create(new() { [1] = 38, [2] = 5, [17] = 2 }, 82, 45, 47, 41003);
        Assert.Equal(82, sample.Dates.Length);
        Assert.Equal(38, sample.Dates.GroupBy(x => x).Count(g => g.Count() == 1));
        Assert.Equal(5, sample.Dates.GroupBy(x => x).Count(g => g.Count() == 2));
        Assert.Equal(2, sample.Dates.GroupBy(x => x).Count(g => g.Count() == 17));
        Assert.Equal(41003, Enumerable.Range(0, 82).Sum(i => sample.Padding(i) + 225));
        Assert.Equal(47, sample.PhysicalCount(82));
        Assert.Throws<InvalidDataException>(() => Distribution.Create(new() { [2] = 41 }, 82, 41, 40, 41003));
        Assert.Throws<InvalidDataException>(() => Distribution.Create(new() { [2] = 41 }, 83, 41, 41, 41003));
        Assert.Throws<InvalidDataException>(() => Distribution.Create(new() { [2] = 41 }, 82, 41, 41, 4));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Distribution")]
    [IntegrationFact("E06_DISTRIBUTION", null)]
    public async Task CompareDistribution()
    {
        var sample = Distribution.Load(Environment.GetEnvironmentVariable("E06_DISTRIBUTION")!);
        await MeasurePortfolio(combine: false, distribution: sample);
        await MeasurePortfolio(combine: true, projected: true, paged: true, commands: true, distribution: sample);
        await MeasurePortfolio(combine: true, projected: true, paged: true, commands: true, blocks: true, distribution: sample);
        await MeasurePortfolio(combine: true, projected: true, paged: true, commands: true, blocks: true,
            distribution: sample, optimized: true);
    }
}
