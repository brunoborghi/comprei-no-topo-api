using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed class AnalyzeAsset(IMarketIntelligence intelligence, IInvestorAnalysis analysis)
{
    public async Task<object> ExecuteAsync(AnalyzeAssetRequest body, CancellationToken ct)
    {
        var report = body.AssetClass == "Ações BR" && !string.IsNullOrWhiteSpace(body.Ticker)
            ? await intelligence.GetCvmFinancialsAsync(body.Ticker, ct) : null;
        return await analysis.AnalyzeAssetAsync(AnalysisContext(body, report), ct);
    }

    public static AnalyzeAssetRequest AnalysisContext(AnalyzeAssetRequest request, CvmFinancialsPayload? report)
    {
        bool trusted = request.AssetClass == "Ações BR" && report is { Method: "annual.v1", Source: "dump" or "dadosdemercado_api" } &&
            string.Equals(report.Ticker, request.Ticker?.Trim(), StringComparison.OrdinalIgnoreCase);
        return request with
        {
            Score = null,
            Valuation = null,
            DreSummary = trusted ? JsonSerializer.SerializeToElement(report!.Incomes.TakeLast(6), JsonSerializerOptions.Web) : null,
            Fundamentals = trusted ? JsonSerializer.SerializeToElement(new { report!.Ticker, report.Source, report.Method, report.FiscalYear, report.UpdatedAt, report.Ratios, report.Reasons }, JsonSerializerOptions.Web) : null
        };
    }
}
