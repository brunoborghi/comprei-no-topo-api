using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class GetPortfolioUseCase(IPortfolioRepository repository)
{
    public async Task<PortfolioSnapshot> ExecuteAsync(string uid, CancellationToken ct)
    {
        var snapshot = await repository.GetSnapshotAsync(uid, ct);
        if (snapshot.ConsolidatedSummary is null && snapshot.Transactions.Count > 0)
        {
            var computed = PortfolioConsolidationEngine.BuildConsolidatedSummary(
                snapshot.Transactions,
                snapshot.Assets);
            return snapshot with { ConsolidatedSummary = computed };
        }
        return snapshot;
    }
}

internal static class ConsolidationContextHelper
{
    public static async Task<ConsolidationMarketContext> BuildAsync(
        ITreasuryPriceProvider? provider,
        CancellationToken ct)
    {
        if (provider is null)
        {
            return new ConsolidationMarketContext();
        }

        var ratesTask = provider.GetReferenceRatesAsync(ct);
        var treasuryTask = provider.GetSecondaryMarketUnitPricesAsync(ct);
        var treasuryHistoryTask = provider.GetHistoricalMonthlyTreasuryPuAsync(ct);
        var dailyCdiTask = provider.GetHistoricalDailyCdiPctAsync(ct);
        var monthlyIpcaTask = provider.GetHistoricalMonthlyIpcaPctAsync(ct);
        var monthlyPtaxTask = provider.GetHistoricalMonthlyPtaxUsdBrlAsync(ct);
        await Task.WhenAll(ratesTask, treasuryTask, treasuryHistoryTask, dailyCdiTask, monthlyIpcaTask, monthlyPtaxTask);
        var (cdi, ipca) = ratesTask.Result;
        return new ConsolidationMarketContext(
            CdiAnnualPct: cdi,
            IpcaAnnualPct: ipca,
            TreasuryUnitPrices: treasuryTask.Result,
            HistoricalDailyCdiPct: dailyCdiTask.Result,
            HistoricalMonthlyIpcaPct: monthlyIpcaTask.Result,
            HistoricalMonthlyTreasuryPu: treasuryHistoryTask.Result,
            MonthlyUsdBrl: monthlyPtaxTask.Result is { Count: > 0 } ? monthlyPtaxTask.Result : null);
    }
}

public sealed class AddTransactionUseCase(
    IPortfolioRepository repository,
    ITreasuryPriceProvider? treasuryProvider = null)
{
    public async Task<(bool Ok, string? Error, AddTransactionResponse? Data)> ExecuteAsync(
        string uid,
        AddTransactionRequest req,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Date) || req.Date.Trim().Length != 10)
            return (false, "Data da transação deve estar no formato YYYY-MM-DD.", null);

        if (string.IsNullOrWhiteSpace(req.Type) || !PortfolioConstants.ValidTransactionTypes.Contains(req.Type.Trim()))
            return (false, $"Tipo de transação inválido: {req.Type}.", null);

        if (string.IsNullOrWhiteSpace(req.AssetClass))
            return (false, "Classe de ativo obrigatória.", null);

        var normalizedAssetClass = PortfolioConstants.NormalizeAssetClass(req.AssetClass);
        var normalizedCurrency = PortfolioConstants.NormalizeCurrency(req.Currency, req.AssetClass);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var txId = PortfolioConsolidationEngine.SanitizeDocId($"tx_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}");
        var cleanTicker = string.IsNullOrWhiteSpace(req.Ticker) ? null : req.Ticker.Trim().ToUpperInvariant();
        var group = string.IsNullOrWhiteSpace(req.Group) ? InferGroup(req.Type.Trim()) : req.Group.Trim();

        var transaction = new PortfolioTransaction(
            Id: txId,
            OwnerId: uid,
            Date: req.Date.Trim(),
            Group: group,
            Type: req.Type.Trim(),
            Ticker: cleanTicker,
            AssetClass: normalizedAssetClass,
            Quantity: req.Quantity,
            UnitPrice: req.UnitPrice,
            TotalBrl: Math.Round(req.TotalBrl, 2),
            FeesBrl: Math.Round(req.FeesBrl ?? 0, 2),
            Status: string.IsNullOrWhiteSpace(req.Status) ? "Confirmado" : req.Status.Trim(),
            Notes: (req.Notes ?? string.Empty).Trim(),
            CustomProductId: req.CustomProductId,
            YieldCurve: req.YieldCurve,
            CreatedAt: now,
            UpdatedAt: now,
            Currency: normalizedCurrency,
            ExternalId: string.IsNullOrWhiteSpace(req.ExternalId) ? null : req.ExternalId.Trim(),
            EventFactor: req.EventFactor);

        var snapshot = await repository.GetSnapshotAsync(uid, ct);
        var allTransactions = snapshot.Transactions.Concat([transaction]).ToList();
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(uid, allTransactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(allTransactions, consolidated, marketContext: marketCtx);

        await repository.SaveTransactionAndAssetsAsync(uid, transaction, consolidated, ct);
        await repository.SaveConsolidatedSummaryAsync(uid, summary, ct);
        return (true, null, new AddTransactionResponse(transaction, consolidated.Count, now));
    }

    internal static string InferGroup(string type) => type switch
    {
        "Compra" or "Venda" => "Negociação",
        "Aporte" or "Retirada" => "Fluxo externo",
        "Dividendo" or "Rendimento" or "JCP" => "Renda",
        "Desdobramento" or "Grupamento" or "Bonificação" => "Evento corporativo",
        _ => "Custo"
    };
}

public sealed class DeleteTransactionUseCase(IPortfolioRepository repository)
{
    public async Task<(bool Found, DeleteTransactionResponse? Data)> ExecuteAsync(
        string uid,
        string transactionId,
        CancellationToken ct)
    {
        var remainingAssets = 0;
        var deleted = await repository.DeleteTransactionAndReconcileAsync(
            uid,
            transactionId,
            (remainingTxs, existingAssets) =>
            {
                var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(uid, remainingTxs, existingAssets);
                remainingAssets = consolidated.Count;
                return consolidated;
            },
            ct);

        if (!deleted)
            return (false, null);

        return (true, new DeleteTransactionResponse(transactionId, remainingAssets, DateTimeOffset.UtcNow.ToString("O")));
    }
}

public sealed class UpdateClassTargetsUseCase(IPortfolioRepository repository)
{
    public async Task<(bool Ok, string? Error)> ExecuteAsync(
        string uid,
        UpdateTargetsRequest req,
        CancellationToken ct)
    {
        if (req.ClassTargets is null || req.ClassTargets.Count == 0)
            return (false, "Informe ao menos uma meta por classe de ativo.");

        var sanitized = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, value) in req.ClassTargets)
        {
            if (value < 0 || value > 100 || double.IsNaN(value) || double.IsInfinity(value))
                return (false, $"Percentual inválido para {key}: deve estar entre 0 e 100.");
            sanitized[key.Trim()] = Math.Round(value, 2);
        }

        await repository.SaveClassTargetsAsync(uid, sanitized, ct);
        return (true, null);
    }
}

public sealed class ImportPortfolioUseCase(
    IPortfolioRepository repository,
    ITreasuryPriceProvider? treasuryProvider = null)
{
    public async Task<(bool Ok, string? Error, ImportPortfolioResult? Data)> ExecuteAsync(
        string uid,
        ImportPortfolioRequest req,
        CancellationToken ct)
    {
        if (req.Transactions is null || req.Transactions.Count == 0)
            return (false, "Informe ao menos uma transação para importar.", null);

        if (req.Transactions.Count > 1000)
            return (false, "Limite máximo de 1000 transações por lote de importação.", null);

        var now = DateTimeOffset.UtcNow.ToString("O");
        var incoming = new List<PortfolioTransaction>(req.Transactions.Count);
        var idx = 0;
        foreach (var item in req.Transactions)
        {
            if (string.IsNullOrWhiteSpace(item.Date) || item.Date.Trim().Length != 10)
                return (false, $"Transação #{idx + 1} com data inválida (esperado YYYY-MM-DD).", null);
            if (string.IsNullOrWhiteSpace(item.Type) || !PortfolioConstants.ValidTransactionTypes.Contains(item.Type.Trim()))
                return (false, $"Transação #{idx + 1} com tipo inválido: {item.Type}.", null);

            var normalizedClass = PortfolioConstants.NormalizeAssetClass(item.AssetClass);
            var normalizedCurrency = PortfolioConstants.NormalizeCurrency(item.Currency, item.AssetClass);
            var txId = PortfolioConsolidationEngine.SanitizeDocId($"imp_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{idx}_{Guid.NewGuid().ToString("N")[..4]}");
            incoming.Add(new PortfolioTransaction(
                Id: txId,
                OwnerId: uid,
                Date: item.Date.Trim(),
                Group: string.IsNullOrWhiteSpace(item.Group) ? AddTransactionUseCase.InferGroup(item.Type.Trim()) : item.Group.Trim(),
                Type: item.Type.Trim(),
                Ticker: string.IsNullOrWhiteSpace(item.Ticker) ? null : item.Ticker.Trim().ToUpperInvariant(),
                AssetClass: normalizedClass,
                Quantity: item.Quantity,
                UnitPrice: item.UnitPrice,
                TotalBrl: Math.Round(item.TotalBrl, 2),
                FeesBrl: Math.Round(item.FeesBrl ?? 0, 2),
                Status: string.IsNullOrWhiteSpace(item.Status) ? "Confirmado" : item.Status.Trim(),
                Notes: (item.Notes ?? string.Empty).Trim(),
                CustomProductId: item.CustomProductId,
                YieldCurve: item.YieldCurve,
                CreatedAt: now,
                UpdatedAt: now,
                Currency: normalizedCurrency,
                ExternalId: string.IsNullOrWhiteSpace(item.ExternalId) ? null : item.ExternalId.Trim(),
                EventFactor: item.EventFactor));
            idx++;
        }

        var snapshot = await repository.GetSnapshotAsync(uid, ct);
        var (newItems, skipped) = PortfolioConsolidationEngine.DeduplicateTransactions(snapshot.Transactions, incoming);

        var allTransactions = snapshot.Transactions.Concat(newItems).ToList();
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(uid, allTransactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(allTransactions, consolidated, marketContext: marketCtx);

        if (newItems.Count > 0)
        {
            await repository.SaveImportedTransactionsAndAssetsAsync(uid, newItems, consolidated, ct);
            await repository.SaveConsolidatedSummaryAsync(uid, summary, ct);
        }

        return (true, null, new ImportPortfolioResult(newItems.Count, skipped, consolidated.Count, now));
    }
}

public sealed class ExportPortfolioUseCase(IPortfolioRepository repository)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task<PortfolioExportResult> ExecuteAsync(string uid, string? format, CancellationToken ct)
    {
        var snapshot = await repository.GetSnapshotAsync(uid, ct);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var cleanFormat = string.Equals(format?.Trim(), "csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "json";

        if (cleanFormat == "csv")
        {
            var sb = new StringBuilder();
            sb.AppendLine("date,group,type,ticker,assetClass,quantity,unitPrice,totalBrl,feesBrl,status,notes");
            foreach (var tx in snapshot.Transactions.OrderBy(t => t.Date, StringComparer.Ordinal))
            {
                sb.Append(EscapeCsv(tx.Date)).Append(',')
                  .Append(EscapeCsv(tx.Group)).Append(',')
                  .Append(EscapeCsv(tx.Type)).Append(',')
                  .Append(EscapeCsv(tx.Ticker ?? string.Empty)).Append(',')
                  .Append(EscapeCsv(tx.AssetClass)).Append(',')
                  .Append(tx.Quantity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(tx.UnitPrice?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(tx.TotalBrl.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                  .Append(tx.FeesBrl.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                  .Append(EscapeCsv(tx.Status)).Append(',')
                  .AppendLine(EscapeCsv(tx.Notes));
            }

            return new PortfolioExportResult(
                Format: "csv",
                ContentType: "text/csv; charset=utf-8",
                FileName: $"comprei-no-topo-transactions-{stamp}.csv",
                Content: sb.ToString());
        }

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        return new PortfolioExportResult(
            Format: "json",
            ContentType: "application/json; charset=utf-8",
            FileName: $"comprei-no-topo-backup-{stamp}.json",
            Content: json);
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}

public sealed class ResetPortfolioUseCase(IPortfolioRepository repository)
{
    public async Task<(bool Ok, string? Error, ResetPortfolioResult? Data)> ExecuteAsync(
        string uid,
        ResetPortfolioRequest req,
        CancellationToken ct)
    {
        if (!string.Equals(req.ConfirmPhrase?.Trim(), PortfolioConstants.ResetConfirmPhrase, StringComparison.Ordinal))
        {
            return (false, $"Confirmação inválida. Envie confirmPhrase exatamente igual a \"{PortfolioConstants.ResetConfirmPhrase}\".", null);
        }

        // Captura snapshot completo de backup ANTES de apagar qualquer coleção
        var backup = await repository.GetSnapshotAsync(uid, ct);
        var deletedCounts = await repository.ResetPortfolioCollectionsAsync(uid, ct);

        return (true, null, new ResetPortfolioResult(
            Cleared: true,
            DeletedCounts: deletedCounts,
            Backup: backup,
            ResetAt: DateTimeOffset.UtcNow.ToString("O")));
    }
}

public sealed class ReconcilePortfolioUseCase(
    IPortfolioRepository repository,
    ITreasuryPriceProvider? treasuryProvider = null,
    ILiveQuoteProvider? liveQuoteProvider = null)
{
    private static readonly HashSet<string> NonListedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Renda Fixa",
        "Tesouro",
        "Previdência / Outros"
    };

    public async Task<ReconcilePortfolioResult> ExecuteAsync(string uid, CancellationToken ct)
    {
        var snapshot = await repository.GetSnapshotAsync(uid, ct);
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);

        if (liveQuoteProvider is not null)
        {
            var listedTickers = snapshot.Transactions
                .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) &&
                            !NonListedClasses.Contains(PortfolioConstants.NormalizeAssetClass(t.AssetClass)))
                .Select(t => t.Ticker!.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (listedTickers.Count > 0)
            {
                try
                {
                    using var enrichCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    enrichCts.CancelAfter(TimeSpan.FromSeconds(15));

                    var hasPtax = marketCtx.MonthlyUsdBrl is { Count: > 0 };
                    var eventsTask = liveQuoteProvider.GetCorporateEventsBatchAsync(listedTickers, enrichCts.Token);
                    var closesRequest = hasPtax
                        ? listedTickers
                        : listedTickers.Append("USDBRL=X").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var closesTask = liveQuoteProvider.GetMonthlyClosesBatchAsync(closesRequest, enrichCts.Token);
                    await Task.WhenAll(eventsTask, closesTask);

                    var divByTicker = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase);
                    var splitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (ticker, evList) in eventsTask.Result)
                    {
                        var divs = new List<HistoricalDividendEvent>();
                        var splits = new List<HistoricalSplitEvent>();
                        foreach (var ev in evList)
                        {
                            if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
                                continue;

                            var isDiv = ev.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase);
                            var isJcp = ev.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);
                            if ((isDiv || isJcp) && ev.AmountPerShare is > 0)
                            {
                                DateOnly? payDate = null;
                                if (!string.IsNullOrWhiteSpace(ev.PaymentDate) &&
                                    DateOnly.TryParseExact(ev.PaymentDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd))
                                {
                                    payDate = pd;
                                }
                                divs.Add(new HistoricalDividendEvent(
                                    exDate,
                                    ev.AmountPerShare.Value,
                                    ev.Currency,
                                    isJcp,
                                    payDate,
                                    ev.Source,
                                    ev.Label));
                            }
                            else if ((ev.Kind.Equals("split", StringComparison.OrdinalIgnoreCase) ||
                                      ev.Kind.Equals("bonus", StringComparison.OrdinalIgnoreCase)) &&
                                     ev.Numerator is > 0 && ev.Denominator is > 0)
                            {
                                var factor = ev.Numerator.Value / ev.Denominator.Value;
                                if (factor > 0 && Math.Abs(factor - 1.0) > 0.005)
                                {
                                    splits.Add(new HistoricalSplitEvent(exDate, factor));
                                }
                            }
                        }
                        if (divs.Count > 0)
                        {
                            divByTicker[ticker] = CorporateDividendCanonicalizer.Canonicalize(divs, ticker: ticker);
                        }
                        if (splits.Count > 0) splitsByTicker[ticker] = splits;
                    }

                    IReadOnlyDictionary<string, double>? resolvedUsdBrl = hasPtax
                        ? marketCtx.MonthlyUsdBrl
                        : (closesTask.Result.TryGetValue("USDBRL=X", out var yahooUsdBrl) ? yahooUsdBrl : null);
                    marketCtx = marketCtx with
                    {
                        CorporateDividendsByTicker = divByTicker,
                        CorporateSplitsByTicker = splitsByTicker,
                        MonthlyClosesByTicker = closesTask.Result,
                        MonthlyUsdBrl = resolvedUsdBrl
                    };
                }
                catch
                {
                    // Never fail reconciliation if upstream historical batch times out
                }
            }
        }

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(uid, snapshot.Transactions, existingByTicker, marketCtx);

        if (liveQuoteProvider is not null && consolidated.Count > 0)
        {
            consolidated = await EnrichWithLiveQuotesAsync(consolidated, snapshot.Transactions, marketCtx, liveQuoteProvider, ct);
        }

        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(snapshot.Transactions, consolidated, marketContext: marketCtx);

        await repository.SaveConsolidatedPortfolioAsync(uid, consolidated, summary, CancellationToken.None);

        return new ReconcilePortfolioResult(
            ConsolidatedAssetsCount: consolidated.Count,
            MonthlyHistoryPoints: summary.MonthlyHistory.Count,
            TotalBalanceBrl: summary.TotalBalanceBrl,
            TotalInvestedBrl: summary.TotalInvestedBrl,
            ReconciledAt: summary.UpdatedAt);
    }

    private static async Task<List<PortfolioAsset>> EnrichWithLiveQuotesAsync(
        List<PortfolioAsset> assets,
        IReadOnlyList<PortfolioTransaction> allTransactions,
        ConsolidationMarketContext marketCtx,
        ILiveQuoteProvider provider,
        CancellationToken ct)
    {
        var listedTickers = assets
            .Where(a => !NonListedClasses.Contains(a.AssetClass))
            .Select(a => a.Ticker.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (listedTickers.Count == 0) return assets;

        var quotes = new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var requestList = listedTickers.Append("USDBRL=X").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var chunk in requestList.Chunk(25))
            {
                var batch = await provider.GetQuotesAsync(chunk, ct);
                foreach (var kv in batch)
                {
                    quotes[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            return assets;
        }

        var usdBrl = quotes.TryGetValue("USDBRL=X", out var fxQuote) && fxQuote.Price > 0
            ? fxQuote.Price
            : 5.72;

        var txsByTicker = allTransactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .GroupBy(t => t.Ticker!.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var asOfDate = marketCtx.AsOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);

        var enriched = new List<PortfolioAsset>(assets.Count);
        foreach (var asset in assets)
        {
            if (NonListedClasses.Contains(asset.AssetClass) ||
                !quotes.TryGetValue(asset.Ticker, out var q) ||
                q.Price <= 0)
            {
                enriched.Add(asset);
                continue;
            }

            var isCryptoInBrl = asset.AssetClass.Equals("Cripto", StringComparison.OrdinalIgnoreCase) &&
                                asset.Currency.Equals("BRL", StringComparison.OrdinalIgnoreCase) &&
                                q.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

            var unitPrice = isCryptoInBrl ? q.Price * usdBrl : q.Price;
            var isUsdAsset = asset.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
            var fxRate = isUsdAsset ? usdBrl : 1.0;
            var balanceNative = Math.Round(asset.Quantity * unitPrice, 2);
            var balanceBrl = Math.Round(balanceNative * fxRate, 2);
            var investedBrl = asset.InvestedBrl;
            if (isUsdAsset && asset.InvestedNative is > 0 && asset.FxRate > 1.0 && Math.Abs(asset.FxRate - usdBrl) > 0.001)
            {
                if (Math.Abs(asset.InvestedBrl - asset.InvestedNative.Value * asset.FxRate) < 1.0)
                {
                    investedBrl = Math.Round(asset.InvestedNative.Value * usdBrl, 2);
                }
            }

            var assetTxs = txsByTicker.GetValueOrDefault(asset.Ticker) ?? [];
            List<HistoricalDividendEvent>? corpDivs = null;
            marketCtx.CorporateDividendsByTicker?.TryGetValue(asset.Ticker, out corpDivs);
            IReadOnlyDictionary<string, double>? monthlyCloses = null;
            marketCtx.MonthlyClosesByTicker?.TryGetValue(asset.Ticker, out monthlyCloses);

            var prof = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(
                assetTxs,
                balanceBrl,
                investedBrl,
                fxRate,
                isUsdAsset,
                asOfDate,
                currentPriceNative: unitPrice,
                corporateDividends: corpDivs,
                monthlyClosesNative: monthlyCloses,
                monthlyUsdBrl: marketCtx.MonthlyUsdBrl,
                assetClass: asset.AssetClass,
                ticker: asset.Ticker);

            enriched.Add(asset with
            {
                CurrentPrice = Math.Round(unitPrice, 4),
                FxRate = fxRate,
                BalanceNative = balanceNative,
                BalanceBrl = balanceBrl,
                InvestedBrl = investedBrl,
                DailyChangePct = q.ChangePct.HasValue ? Math.Round(q.ChangePct.Value, 2) : asset.DailyChangePct,
                VariationPct = prof.VariationPct,
                ProfitabilityPct = prof.ProfitabilityPct,
                TotalDividendsBrl = prof.TotalDividendsBrl,
                ProfitabilityMethod = prof.ProfitabilityMethod
            });
        }

        return enriched.OrderByDescending(a => a.BalanceBrl).ToList();
    }
}

public sealed class UpdateAssetValuationUseCase(
    IPortfolioRepository repository,
    ITreasuryPriceProvider? treasuryProvider = null)
{
    public async Task<(bool Ok, string? Error, PortfolioAsset? Asset)> ExecuteAsync(
        string uid,
        string ticker,
        UpdateAssetValuationRequest req,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ticker))
            return (false, "Ticker obrigatório.", null);

        if (req.ManualBalanceBrl is < 0)
            return (false, "Saldo manual não pode ser negativo.", null);

        var cleanTicker = ticker.Trim().ToUpperInvariant();
        var snapshot = await repository.GetSnapshotAsync(uid, ct);
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);

        if (!existingByTicker.TryGetValue(cleanTicker, out var current))
            return (false, $"Ativo '{cleanTicker}' não encontrado na carteira.", null);

        existingByTicker[cleanTicker] = current with
        {
            ManualBalanceBrl = req.ClearManualBalance ? null : (req.ManualBalanceBrl ?? current.ManualBalanceBrl),
            YieldCurve = req.YieldCurve ?? current.YieldCurve,
            Name = string.IsNullOrWhiteSpace(req.Name) ? current.Name : req.Name.Trim()
        };

        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, ct);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(uid, snapshot.Transactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(snapshot.Transactions, consolidated, marketContext: marketCtx);

        await repository.SaveConsolidatedPortfolioAsync(uid, consolidated, summary, CancellationToken.None);
        var updated = consolidated.FirstOrDefault(a => a.Ticker.Equals(cleanTicker, StringComparison.OrdinalIgnoreCase));
        return (true, null, updated);
    }
}
