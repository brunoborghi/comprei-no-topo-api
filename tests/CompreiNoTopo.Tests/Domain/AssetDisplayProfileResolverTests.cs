using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class AssetDisplayProfileResolverTests
{
    [Fact]
    public void FixedIncomeAndPrevidencia_HideUnitPriceQuantityAvgPriceAndEquityTabs()
    {
        foreach (var cls in new[] { "Renda Fixa", "Previdência / Outros", "Outros" })
        {
            var profile = AssetDisplayProfileResolver.ForAssetClass(cls);
            Assert.Equal("fixed_income", profile.ProfileKind);
            Assert.False(profile.HasUnitPrice);
            Assert.False(profile.HasQuantity);
            Assert.False(profile.HasAvgPrice);
            Assert.False(profile.HasDailyChange);
            Assert.True(profile.HasGrossAndNetYield);
            Assert.False(profile.HasScore);
            Assert.False(profile.HasValuation);
            Assert.False(profile.HasMultiples);
            Assert.False(profile.HasDividends);
            Assert.False(profile.HasAiAnalysis);
            Assert.False(profile.HasLiveChart);
            Assert.Equal(["statement"], profile.Tabs);
        }
    }

    [Fact]
    public void Treasury_ShowsUnitPriceQuantityAndGrossNetYieldWithoutEquityAnalysis()
    {
        var profile = AssetDisplayProfileResolver.ForAssetClass("Tesouro");
        Assert.Equal("treasury", profile.ProfileKind);
        Assert.True(profile.HasUnitPrice);
        Assert.True(profile.HasQuantity);
        Assert.True(profile.HasAvgPrice);
        Assert.False(profile.HasDailyChange);
        Assert.True(profile.HasGrossAndNetYield);
        Assert.False(profile.HasScore);
        Assert.False(profile.HasValuation);
        Assert.False(profile.HasMultiples);
        Assert.False(profile.HasDividends);
        Assert.False(profile.HasAiAnalysis);
        Assert.Equal(["statement"], profile.Tabs);
    }

    [Fact]
    public void EtfAndCrypto_UseLeanProfilesWithoutFundamentalScoreOrValuation()
    {
        var etf = AssetDisplayProfileResolver.ForAssetClass("ETFs");
        Assert.Equal("etf", etf.ProfileKind);
        Assert.True(etf.HasUnitPrice);
        Assert.True(etf.HasQuantity);
        Assert.True(etf.HasDailyChange);
        Assert.False(etf.HasScore);
        Assert.False(etf.HasValuation);
        Assert.False(etf.HasMultiples);
        Assert.False(etf.HasAiAnalysis);
        Assert.True(etf.HasDividends);
        Assert.Equal(["dividends_statement"], etf.Tabs);

        var crypto = AssetDisplayProfileResolver.ForAssetClass("Cripto");
        Assert.Equal("crypto", crypto.ProfileKind);
        Assert.True(crypto.HasUnitPrice);
        Assert.True(crypto.HasQuantity);
        Assert.True(crypto.HasDailyChange);
        Assert.True(crypto.HasLiveChart);
        Assert.False(crypto.HasScore);
        Assert.False(crypto.HasValuation);
        Assert.False(crypto.HasMultiples);
        Assert.False(crypto.HasDividends);
        Assert.False(crypto.HasAiAnalysis);
        Assert.Equal(["statement"], crypto.Tabs);
    }

    [Fact]
    public void EquitiesBrFiiAndIntl_EnableFullFundamentalTabs()
    {
        var br = AssetDisplayProfileResolver.ForAssetClass("Ações BR");
        Assert.Equal("equities_br", br.ProfileKind);
        Assert.True(br.HasDailyChange);
        Assert.True(br.HasValuation);
        Assert.Equal(["valuation", "multiples", "dividends_statement"], br.Tabs);

        var fii = AssetDisplayProfileResolver.ForAssetClass("FIIs");
        Assert.Equal("fii", fii.ProfileKind);
        Assert.Equal(["valuation", "fii_raiox", "dividends_statement"], fii.Tabs);

        var intl = AssetDisplayProfileResolver.ForAssetClass("Stocks EUA");
        Assert.Equal("equities_intl", intl.ProfileKind);
        Assert.Equal(["valuation", "multiples", "dividends_statement"], intl.Tabs);
    }
}
