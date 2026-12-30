using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public static class AssetDisplayProfileResolver
{
    public static AssetDisplayProfile ForAssetClass(string? rawAssetClass)
    {
        var normalized = PortfolioConstants.NormalizeAssetClass(rawAssetClass);

        return normalized switch
        {
            "Ações BR" => new AssetDisplayProfile(
                ProfileKind: "equities_br",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: true,
                HasGrossAndNetYield: false,
                HasScore: true,
                HasValuation: true,
                HasMultiples: true,
                HasDividends: true,
                HasAiAnalysis: true,
                HasLiveChart: true,
                Tabs: ["valuation", "multiples", "dividends_statement"]),

            "FIIs" => new AssetDisplayProfile(
                ProfileKind: "fii",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: true,
                HasGrossAndNetYield: false,
                HasScore: true,
                HasValuation: true,
                HasMultiples: true,
                HasDividends: true,
                HasAiAnalysis: true,
                HasLiveChart: true,
                Tabs: ["valuation", "fii_raiox", "dividends_statement"]),

            "Stocks EUA" or "BDRs" => new AssetDisplayProfile(
                ProfileKind: "equities_intl",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: true,
                HasGrossAndNetYield: false,
                HasScore: true,
                HasValuation: true,
                HasMultiples: true,
                HasDividends: true,
                HasAiAnalysis: true,
                HasLiveChart: true,
                Tabs: ["valuation", "multiples", "dividends_statement"]),

            "ETFs" or PortfolioConstants.ListedFunds => new AssetDisplayProfile(
                ProfileKind: "etf",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: true,
                HasGrossAndNetYield: false,
                HasScore: false,
                HasValuation: false,
                HasMultiples: false,
                HasDividends: true,
                HasAiAnalysis: false,
                HasLiveChart: true,
                Tabs: ["dividends_statement"]),

            "Renda Fixa" or "Previdência / Outros" => new AssetDisplayProfile(
                ProfileKind: "fixed_income",
                HasUnitPrice: false,
                HasQuantity: false,
                HasAvgPrice: false,
                HasDailyChange: false,
                HasGrossAndNetYield: true,
                HasScore: false,
                HasValuation: false,
                HasMultiples: false,
                HasDividends: false,
                HasAiAnalysis: false,
                HasLiveChart: false,
                Tabs: ["statement"]),

            "Tesouro" => new AssetDisplayProfile(
                ProfileKind: "treasury",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: false,
                HasGrossAndNetYield: true,
                HasScore: false,
                HasValuation: false,
                HasMultiples: false,
                HasDividends: false,
                HasAiAnalysis: false,
                HasLiveChart: false,
                Tabs: ["statement"]),

            "Cripto" => new AssetDisplayProfile(
                ProfileKind: "crypto",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: true,
                HasGrossAndNetYield: false,
                HasScore: false,
                HasValuation: false,
                HasMultiples: false,
                HasDividends: false,
                HasAiAnalysis: false,
                HasLiveChart: true,
                Tabs: ["statement"]),

            _ => new AssetDisplayProfile(
                ProfileKind: "equities_br",
                HasUnitPrice: true,
                HasQuantity: true,
                HasAvgPrice: true,
                HasDailyChange: true,
                HasGrossAndNetYield: false,
                HasScore: true,
                HasValuation: true,
                HasMultiples: true,
                HasDividends: true,
                HasAiAnalysis: true,
                HasLiveChart: true,
                Tabs: ["valuation", "multiples", "dividends_statement"])
        };
    }
}
