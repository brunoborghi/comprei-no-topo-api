using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class UpdateAssetValuationUseCase(
    IPortfolioReader reader, IPortfolioProjection projection, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<ValuationResult> ExecuteAsync(
        string uid,
        string ticker,
        UpdateAssetValuationRequest req,
        CancellationToken ct, bool preview = false, long? restore = null, long? expected = null, string? maturity = null, PortfolioAttempt? attempt = null)
    {
        if (string.IsNullOrWhiteSpace(ticker))
            return new(false, "Ticker obrigatório.", null);

        if (req.ManualBalanceBrl is < 0)
            return new(false, "Saldo manual não pode ser negativo.", null);

        var cleanTicker = ticker.Trim().ToUpperInvariant();
        var intent = new ValuationIntent(cleanTicker, req, restore, expected, maturity);
        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, preview ? null : attempt,
            "valuation", intent, ct)).RequireCurrent(_releases);
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);

        if (!existingByTicker.TryGetValue(cleanTicker, out var current))
            return new(false, $"Ativo '{cleanTicker}' não encontrado na carteira.", null);

        if (snapshot.Transactions.Where(t => string.Equals(t.Ticker?.Trim(), cleanTicker, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.CustomProductId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Take(2).Count() > 1)
            return new(false, "Código associado a mais de um contrato. Separe os lançamentos.", null);
        if (current.OwnerId != uid || current.AssetClass is not ("Renda Fixa" or "Previdência / Outros" or "Tesouro"))
            return new(false, "A classe não permite ajustes manuais.", null);
        var version = current.Pricing?.Version ?? 0;
        if (expected.HasValue && expected != version) throw new PortfolioConflictException("Avaliação alterada. Recarregue.");
        var history = current.Pricing?.History.ToList() ?? [];
        if (restore is { } wanted)
        {
            var prior = history.SingleOrDefault(x => x.Version == wanted && x.ProductId == current.CustomProductId);
            if (prior == null) return new(false, "Versão inexistente.", null);
            req = new(prior.ManualBrl, prior.Curve, prior.Name, prior.ManualBrl == null);
            maturity = prior.Maturity;
        }
        if (req.ClearManualBalance && req.ManualBalanceBrl.HasValue ||
            req.YieldCurve is { } curve && (!AssetPricing.Valid(curve) || current.AssetClass == "Tesouro") ||
            maturity != null && !DateOnly.TryParseExact(maturity, "yyyy-MM-dd", out _))
            return new(false, "Parâmetros de avaliação inválidos.", null);
        if (history.Count >= 200) return new(false, "Histórico cheio. Preserve as versões antes de continuar.", null);
        history.Add(AssetPricing.Capture(current));
        var time = ConsolidationContextHelper.Capture(clock);
        var date = time.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var basis = new PricingBasis("manual", restore.HasValue ? history.Single(x => x.Version == restore).AsOf :
            req.ManualBalanceBrl.HasValue ? date : current.Pricing?.AsOf ?? date, null, null, null,
            version + 1, restore.HasValue ? maturity : maturity ?? current.Pricing?.Maturity, history);
        existingByTicker[cleanTicker] = current with
        {
            ManualBalanceBrl = req.ClearManualBalance ? null : (req.ManualBalanceBrl ?? current.ManualBalanceBrl),
            Pricing = basis,
            YieldCurve = restore.HasValue ? req.YieldCurve : req.YieldCurve ?? current.YieldCurve,
            Name = string.IsNullOrWhiteSpace(req.Name) ? current.Name : req.Name.Trim()
        };

        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, snapshot.Transactions, ct);
        marketCtx = PlanQuoteBook.Attach(snapshot, snapshot.Transactions, _releases.ForMutation(snapshot.Transactions, marketCtx))!;
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions, existingByTicker, marketCtx);
        var updated = consolidated.FirstOrDefault(a => a.Ticker.Equals(cleanTicker, StringComparison.OrdinalIgnoreCase));
        if (updated == null || updated.CustomProductId != current.CustomProductId) return new(false, "Contrato divergente ou encerrado.", null);
        if (preview) return new(true, null, updated);
        marketCtx = await TwrMarketRefresh.ExtendAtAsync(marketCtx, snapshot.Transactions, liveQuoteProvider, ct, time.Instant);
        consolidated = snapshot.Assets.Select(a => a.Id == current.Id ? updated : a).ToList();
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            snapshot.Transactions, consolidated, marketContext: marketCtx, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };
        var receipt = attempt?.Confirm(cleanTicker, checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await projection.PublishProjectionAsync(snapshot, consolidated, summary, receipt, ct);
        return new(true, null, updated, receipt);
    }
}
