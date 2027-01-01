using System.Text.Json;
using CompreiNoTopo.Application.Settings;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class SettingsCatalogTests
{
    private static object Default(string key) => SettingsCatalog.Find(key)!.Default;

    private static (object? Value, SettingError? Error) Check(string key, string json)
    {
        var error = SettingsCatalog.Find(key)!.Check(SettingsCatalog.Raw(JsonSerializer.Deserialize<JsonElement>(json)), out var value);
        return (value, error);
    }

    [Fact]
    public void TheCatalogHasEveryKeyOfTheDesignOnce()
    {
        Assert.Equal(new Dictionary<string, int>
        {
            ["tempos"] = 12,
            ["pregao"] = 7,
            ["recarga"] = 12,
            ["brapi"] = 7,
            ["chaves"] = 10,
            ["ia"] = 9,
            ["listas"] = 4,
            ["limites"] = 4,
            ["financeiros"] = 8
        }, SettingsCatalog.All.GroupBy(s => s.Group).ToDictionary(g => g.Key, g => g.Count()));
        Assert.Equal(SettingsCatalog.All.Count, SettingsCatalog.All.Select(s => s.Key).Distinct().Count());
        Assert.Null(SettingsCatalog.Find("brapi.token"));
        Assert.DoesNotContain(SettingsCatalog.All, s => s.Key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            s.Env is "BRAPI_TOKEN" or "GEMINI_API_KEY" or "OAUTH_JWT_SECRET" or "ALLOWED_EMAILS" or "ADMIN_EMAILS");
    }

    /// Each default is what the code does today. The pace of the prices is the one of the provider.
    [Theory]
    [InlineData("market.quote.openSeconds", 300)]
    [InlineData("market.quote.closedSeconds", 1800)]
    [InlineData("market.candles.intradaySeconds", 300)]
    [InlineData("market.candles.dailyOpenSeconds", 1800)]
    [InlineData("market.yahoo.quoteSeconds", 12)]
    [InlineData("brapi.dailyBudget", 12000)]
    [InlineData("brapi.quoteDailyBudget", 6000)]
    [InlineData("brapi.monthlyQuota", 500000)]
    [InlineData("limits.rate.globalPerMinute", 2400)]
    [InlineData("limits.rate.apiPerMinute", 240)]
    [InlineData("limits.rate.aiPerMinute", 30)]
    [InlineData("ai.dailyPerOwner", 12)]
    [InlineData("ai.dailyTotal", 100)]
    [InlineData("flags.maintenance", false)]
    [InlineData("flags.fundamentalsEnabled", true)]
    [InlineData("flags.bdiEnabled", false)]
    [InlineData("ai.primaryModel", "gemini-4-hydrogen")]
    public void DefaultsAreTheValuesOfToday(string key, object expected) => Assert.Equal(expected, Default(key));

    [Fact]
    public void EveryDefaultIsAcceptedByItsOwnLimits()
    {
        var refused = SettingsCatalog.All.Where(s => s.Check(
            SettingsCatalog.Raw(JsonSerializer.SerializeToElement(s.Default)), out _) is not null).Select(s => s.Key);
        Assert.Empty(refused);
        Assert.Equal(17, ((IReadOnlyList<string>)Default("lists.discovery")).Count);
        Assert.Equal(12.15m, Default("finance.cdiFallbackPct"));
    }

    [Theory]
    [InlineData("market.quote.openSeconds", "10", "below_min")]
    [InlineData("market.quote.openSeconds", "901", "above_max")]
    [InlineData("market.quote.openSeconds", "99999999999999", "above_max")]
    [InlineData("market.quote.openSeconds", "120.5", "wrong_type")]
    [InlineData("market.quote.openSeconds", "\"120\"", "wrong_type")]
    [InlineData("market.quote.openSeconds", "{}", "wrong_type")]
    [InlineData("flags.aiEnabled", "1", "wrong_type")]
    [InlineData("finance.cdiFallbackPct", "40.01", "above_max")]
    [InlineData("finance.cdiFallbackPct", "12.123456", "bad_format")]
    [InlineData("refresh.closedSeconds", "299", "below_min")]
    [InlineData("session.b3.open", "\"24:00\"", "bad_format")]
    [InlineData("session.b3.open", "\"10:00\\n\"", "bad_format")]
    [InlineData("session.b3.extraClosedDates", "[\"2026-02-30\"]", "bad_format")]
    [InlineData("session.b3.extraClosedDates", "[1]", "wrong_type")]
    [InlineData("market.b3Primary", "\"other\"", "bad_format")]
    [InlineData("market.disabledAdapters", "[\"other\"]", "bad_format")]
    [InlineData("ai.primaryModel", "\"gemini-x/../y\"", "bad_format")]
    [InlineData("ai.primaryModel", "\"other-model\"", "bad_format")]
    [InlineData("lists.defaultStrip", "[]", "below_min")]
    [InlineData("lists.defaultStrip", "[\"petr4\"]", "bad_format")]
    [InlineData("lists.defaultStrip", "[\"A\",\"B\",\"C\",\"D\",\"E\",\"F\",\"G\",\"H\",\"I\"]", "too_many")]
    [InlineData("lists.newsQueries", "[\"a&b\"]", "bad_format")]
    [InlineData("lists.newsQueries", "[\"   \"]", "bad_format")]
    public void AValueOutsideTheRuleOfItsKeyIsRefused(string key, string json, string code)
    {
        var (_, error) = Check(key, json);
        Assert.Equal(code, error?.Code);
        Assert.Equal(key, error?.Key);
    }

    [Fact]
    public void AcceptedValuesKeepTheirType()
    {
        Assert.Equal(300, Check("market.quote.openSeconds", "300").Value);
        // The pace before this one can be taken back.
        foreach (var key in new[] { "market.quote.openSeconds", "market.candles.intradaySeconds", "market.candles.dailyOpenSeconds" })
            Assert.Equal((120, null), Check(key, "120"));
        Assert.Equal(300, Check("market.quote.openSeconds", "300.0").Value);
        Assert.Equal(0, Check("refresh.closedSeconds", "0").Value);
        Assert.Equal(300, Check("refresh.closedSeconds", "300").Value);
        Assert.Equal(300, Check("refresh.closedSeconds", "299").Error?.Min);
        Assert.Equal(11.25m, Check("finance.cdiFallbackPct", "11.25").Value);
        Assert.Equal(new[] { "PETR4", "^BVSP" }, Check("lists.defaultStrip", "[\"PETR4\",\"^BVSP\",\"PETR4\"]").Value);
        Assert.Equal(new[] { "ações B3" }, Check("lists.newsQueries", "[\"ações B3\"]").Value);
    }
}
