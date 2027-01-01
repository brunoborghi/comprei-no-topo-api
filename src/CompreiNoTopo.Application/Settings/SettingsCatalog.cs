using System.Collections.Frozen;
using System.Text.Json;
using CompreiNoTopo.Domain.Services;
using static CompreiNoTopo.Application.Settings.SettingType;

namespace CompreiNoTopo.Application.Settings;

/// Every setting the platform can change. A key outside this list is refused when written and ignored when read.
/// No secret, prompt, tax rule or migration switch belongs here.
public static class SettingsCatalog
{
    // The default is what the code does today. The delivery that starts to use a key changes its default here.
    public static readonly IReadOnlyList<SettingDefinition> All =
    [
        Seconds("market.quote.openSeconds", 300, 60, 900),
        Seconds("market.quote.closedSeconds", 1800, 300, 86400),
        Seconds("market.candles.intradaySeconds", 300, 60, 900),
        Seconds("market.candles.dailyOpenSeconds", 1800, 120, 21600),
        Seconds("market.sparklineSeconds", 3600, 900, 86400),
        Seconds("market.yahoo.quoteSeconds", 12, 5, 300),
        Seconds("market.yahoo.candlesSeconds", 60, 12, 900),
        Seconds("market.profileSeconds", 600, 300, 86400),
        Seconds("market.newsSeconds", 1800, 300, 21600),
        Seconds("market.macroSeconds", 900, 300, 21600),
        Seconds("market.eventsSeconds", 21600, 3600, 86400),
        Seconds("market.screenerSeconds", 900, 300, 86400),

        new("session.b3.open", Time, "10:00", "pregao", true) { Format = SettingDefinition.Clock },
        new("session.b3.close", Time, "18:00", "pregao", true) { Format = SettingDefinition.Clock },
        new("session.b3.graceMinutes", Int, 20, "pregao", true) { Min = 0, Max = 60 },
        Items("session.b3.extraClosedDates", "pregao", true, 0, 40, SettingDefinition.Day),
        new("session.us.open", Time, "09:30", "pregao", true) { Format = SettingDefinition.Clock },
        new("session.us.close", Time, "16:00", "pregao", true) { Format = SettingDefinition.Clock },
        Items("session.us.closedDates", "pregao", true, 0, 40, SettingDefinition.Day),

        Refresh("refresh.b3Seconds", 60, 30, 900),
        Refresh("refresh.usSeconds", 60, 15, 900),
        Refresh("refresh.continuousSeconds", 60, 15, 900),
        Refresh("refresh.cardsSeconds", 300, 60, 1800),
        Refresh("refresh.closedSeconds", 0, 300, 3600) with { ZeroAllowed = true },
        Refresh("refresh.chartMinSeconds", 15, 15, 300),
        Refresh("clientCache.newsSeconds", 300, 60, 3600),
        Refresh("clientCache.macroSeconds", 900, 60, 21600),
        Refresh("clientCache.profileSeconds", 600, 60, 86400),
        Refresh("clientCache.historySeconds", 3600, 300, 86400),
        Refresh("clientCache.eventsSeconds", 3600, 300, 86400),
        Refresh("clientCache.financialsSeconds", 3600, 300, 86400),

        Brapi("brapi.dailyBudget", 12000, 30, 20000, "BRAPI_DAILY_BUDGET") with { Unreadable = 30 },
        Brapi("brapi.quoteDailyBudget", 6000, 5, 20000, "BRAPI_QUOTE_DAILY_BUDGET") with { Unreadable = 5 },
        Brapi("brapi.reconcileBudget", 200, 10, 1000, "BRAPI_RECONCILE_BUDGET") with { Unreadable = 10 },
        Brapi("brapi.monthlyQuota", 500_000, 1000, 5_000_000, "BRAPI_MONTHLY_QUOTA"),
        Brapi("brapi.batchSize", 20, 1, 20, "BRAPI_BATCH_SIZE"),
        Brapi("brapi.maxConcurrency", 8, 1, 16, "BRAPI_MAX_CONCURRENCY"),
        // With no value at all the code still chooses by kind of data, and dividends do not start at brapi.
        // Whoever reads this key must look at the origin before trusting the default.
        new("market.b3Primary", Choice, "brapi", "brapi") { Choices = ["brapi", "yahoo"], Env = "MARKET_B3_PRIMARY" },

        // Portfolio:Maintenance is not here: it chooses what the clean-up job does, and is not a switch.
        Flag("flags.maintenance", false),
        Flag("flags.pauseImports", false) with { Env = "Portfolio:PauseImports" },
        Flag("flags.pauseTransactions", false) with { Env = "Portfolio:PauseTransactions" },
        Flag("flags.aiEnabled", true),
        Flag("flags.newsEnabled", true),
        Flag("flags.riskEnabled", true) with { Env = "CNT_DISABLE_RISK", EnvDisables = true },
        Flag("flags.fireEnabled", true) with { Env = "CNT_DISABLE_FIRE", EnvDisables = true },
        Flag("flags.fundamentalsEnabled", true) with { Env = "Fundamentals:Enabled" },
        Flag("flags.bdiEnabled", false) with { Env = "Market:BdiEnabled", Client = false },
        new("market.disabledAdapters", SettingType.List, Array.Empty<string>(), "chaves")
        {
            // The last two are the scraped pages of the indicators, one for each.
            Min = 0, Max = 7, Choices = ["rates", "focus", "curve", "treasury", "flow", "fundamentus", "investidor10"], Env = "DISABLED_MARKET_ADAPTERS"
        },

        new("ai.primaryModel", Text, "gemini-4-hydrogen", "ia") { Format = SettingDefinition.Model, Env = "GEMINI_PRIMARY_MODEL" },
        new("ai.fallbackModel", Text, "gemini-3.5-flash-lite", "ia") { Format = SettingDefinition.Model, Env = "GEMINI_FALLBACK_MODEL" },
        new("ai.pauseSeconds", Int, 300, "ia") { Min = 60, Max = 3600 },
        new("ai.maxHeadlines", Int, 12, "ia") { Min = 1, Max = 20 },
        new("ai.maxTickers", Int, 20, "ia") { Min = 1, Max = 40 },
        new("ai.maxSheets", Int, 8, "ia") { Min = 1, Max = 12 },
        new("ai.maxColumns", Int, 40, "ia") { Min = 5, Max = 80 },
        // Calls to the model in a day of UTC. The provider publishes no free quota for these models: see the design of jornada-de-ia.
        new("ai.dailyPerOwner", Int, 12, "ia") { Min = 1, Max = 200 },
        new("ai.dailyTotal", Int, 100, "ia") { Min = 10, Max = 5000 },

        Items("lists.defaultStrip", "listas", true, 1, 8, SettingDefinition.Symbol, "^BVSP", "^GSPC", "USDBRL=X", "IFIX.SA", "BTC-USD"),
        Items("lists.highlights", "listas", true, 1, 10, SettingDefinition.Symbol, "^907600-USD-STRD", "^BR20", "WIBRA.FGI", "EWZ"),
        Items("lists.discovery", "listas", false, 1, 40, SettingDefinition.Symbol, "AAPL", "MSFT", "NVDA", "GOOGL", "AMZN", "META",
            "VOO", "SCHD", "QQQ", "O", "KO", "BTC-USD", "ETH-USD", "SOL-USD", "BNB-USD", "XRP-USD", "LINK-USD"),
        // The two searches of the feed. The two symbols asked of Yahoo beside them are not searches and stay in the code.
        Items("lists.newsQueries", "listas", false, 1, 6, SettingDefinition.NewsQuery,
            "Ibovespa OR Selic OR Boletim Focus OR dividendos B3", "Fundos Imobiliarios FII IFIX OR Copom"),

        new("limits.rate.globalPerMinute", Int, 2400, "limites") { Min = 240, Max = 6000 },
        new("limits.rate.apiPerMinute", Int, 240, "limites") { Min = 60, Max = 1200 },
        new("limits.rate.aiPerMinute", Int, 30, "limites") { Min = 1, Max = 120 },
        new("limits.priceAlerts", Int, 100, "limites", true) { Min = 10, Max = 200 },

        Finance("finance.cdiFallbackPct", (decimal)FixedIncomeYieldEngine.DefaultCdiAnnualPct, 0, 40),
        Finance("finance.ipcaFallbackPct", (decimal)FixedIncomeYieldEngine.DefaultIpcaAnnualPct, 0, 40),
        Finance("finance.fire.monthlyIncome", 8000, 500, 40000),
        Finance("finance.fire.withdrawalPct", 4, 3, 7),
        Finance("finance.fire.contribution", 3000, 0, 30000),
        Finance("finance.fire.realReturnPct", 6.5m, 0, 13),
        Finance("finance.valuation.grahamFactor", 22.5m, 10, 40),
        Finance("finance.valuation.desiredDyPct", 6, 1, 20)
    ];

    private static readonly FrozenDictionary<string, SettingDefinition> ByKey = All.ToFrozenDictionary(s => s.Key, StringComparer.Ordinal);

    public static SettingDefinition? Find(string key) => ByKey.GetValueOrDefault(key);

    /// The keys that only make sense together. Checked over the result of a change, and only for the keys it names.
    public static IEnumerable<SettingError> CrossCheck(SettingsView result, IReadOnlyCollection<string> changed)
    {
        var (daily, quotes) = (result.Int("brapi.dailyBudget"), result.Int("brapi.quoteDailyBudget"));
        if (quotes > daily)
        {
            if (changed.Contains("brapi.dailyBudget")) yield return new("brapi.dailyBudget", "cross_check", quotes, Find("brapi.dailyBudget")!.Max);
            if (changed.Contains("brapi.quoteDailyBudget")) yield return new("brapi.quoteDailyBudget", "cross_check", Find("brapi.quoteDailyBudget")!.Min, daily);
        }
        foreach (var market in new[] { "session.b3", "session.us" })
            if (string.CompareOrdinal(result.Text(market + ".close"), result.Text(market + ".open")) <= 0)
                foreach (var key in new[] { market + ".open", market + ".close" })
                    if (changed.Contains(key)) yield return new(key, "cross_check");
    }

    /// The plain form of what came in a request: decimal, bool, string or a list. Anything else is null.
    public static object? Raw(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => json.GetBoolean(),
        JsonValueKind.Number => json.TryGetDecimal(out var number) ? number : null,
        JsonValueKind.String => json.GetString(),
        JsonValueKind.Array => json.EnumerateArray().Select(i => Raw(i) ?? new object()).ToArray(),
        _ => null
    };

    private static SettingDefinition Seconds(string key, int value, int min, int max) =>
        new(key, Int, value, "tempos") { Min = min, Max = max };

    private static SettingDefinition Refresh(string key, int value, int min, int max) =>
        new(key, Int, value, "recarga", true) { Min = min, Max = max };

    private static SettingDefinition Brapi(string key, int value, int min, int max, string env) =>
        new(key, Int, value, "brapi") { Min = min, Max = max, Env = env };

    private static SettingDefinition Flag(string key, bool value) => new(key, Bool, value, "chaves", true);

    private static SettingDefinition Finance(string key, decimal value, decimal min, decimal max) =>
        new(key, SettingType.Decimal, value, "financeiros", true) { Min = min, Max = max };

    private static SettingDefinition Items(string key, string group, bool client, int min, int max, Func<string, bool> format, params string[] value) =>
        new(key, SettingType.List, value, group, client) { Min = min, Max = max, Format = format };
}
