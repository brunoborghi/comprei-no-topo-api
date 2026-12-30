using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The amount the provider says was paid against the one today's rule rebuilds, over the recorded answers of a
// share with seven bonuses. What differs here is what the change of source has to keep an alias for.
public sealed class BrapiRecordedDividendsTests
{
    private static JsonElement Recorded(string name, [CallerFilePath] string source = "") => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"))).RootElement;

    private static (string Day, double Rebuilt, double Raw, string Id)[] Compare()
    {
        var data = Recorded("stocks-dividends.ITUB4").GetProperty("results")[0].GetProperty("data");
        var rebuilt = MarketProxyService.ParseBrapiCashDividends("ITUB4", data);
        var paid = data.Deserialize<BrapiDividends>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!.CashDividends!;
        Assert.Equal(paid.Select(p => p.LastDatePrior![..10]), rebuilt.Select(e => e.ExDate));
        // The older route, the one read today, says the same in another order.
        Assert.Equal(rebuilt.Select(e => e.Id).Order(), MarketProxyService.ParseBrapiCashDividends("ITUB4",
            Recorded("quote-dividends.ITUB4").GetProperty("results")[0].GetProperty("dividendsData")).Select(e => e.Id).Order());
        return [.. rebuilt.Zip(paid, (e, p) => (e.ExDate, e.AmountPerShare!.Value, p.RawRate!.Value, e.Id))];
    }

    private static bool SameId(string id, double raw) =>
        id.EndsWith("_" + Math.Round(raw, 4).ToString("F4", CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void FromTheLastOldBonusOnTheAmountPaidIsTheOneRebuilt()
    {
        var recent = Compare().Where(d => string.CompareOrdinal(d.Day, "2008-06-02") > 0).ToArray();
        Assert.True(recent.Length > 250);
        Assert.All(recent, d => Assert.Equal(d.Raw, d.Rebuilt, 1e-6));
        // The identifier has four decimals: an amount halfway between two of them can fall on either side.
        Assert.All(recent.Where(d => !SameId(d.Id, d.Raw)), d => Assert.Equal(0.5, d.Raw * 10_000 % 1, 1e-6));
        Assert.Equal(2, recent.Count(d => !SameId(d.Id, d.Raw)));
    }

    [Fact]
    public void BeforeItTodaysRuleMultipliesByBonusesTheProviderNeverTookOut()
    {
        var old = Compare().Where(d => string.CompareOrdinal(d.Day, "2008-06-02") <= 0).ToArray();
        Assert.All(old, d => Assert.True(Math.Abs(d.Rebuilt / d.Raw - 1.25) < 1e-3 || Math.Abs(d.Rebuilt / d.Raw - 2.5) < 1e-3));
    }
}
