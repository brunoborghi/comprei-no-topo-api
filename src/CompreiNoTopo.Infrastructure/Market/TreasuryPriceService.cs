using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Intelligence;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class TreasuryPriceService(
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    DadosDeMercadoService dadosDeMercadoService) : ITreasuryPriceProvider
{
    private const string TreasuryApiUrl =
        "https://www.tesourodireto.com.br/json/br/com/b3/tesourodireto/service/api/treasurybondsinfo.json";
    private const string CacheKey = "treasury_secondary_pu_v1";

    [GeneratedRegex(@"20(\d{2})")]
    private static partial Regex YearRegex();

    public async Task<IReadOnlyDictionary<string, double>> GetSecondaryMarketUnitPricesAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CacheKey, out Dictionary<string, double>? cached) && cached is not null)
        {
            return cached;
        }

        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var client = httpClientFactory.CreateClient("DadosDeMercadoUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await client.GetAsync(TreasuryApiUrl, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (doc.RootElement.TryGetProperty("response", out var responseEl) &&
                    responseEl.TryGetProperty("TrsrBdTradgList", out var listEl) &&
                    listEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in listEl.EnumerateArray())
                    {
                        if (!item.TryGetProperty("TrsrBd", out var bd)) continue;
                        var name = bd.TryGetProperty("nm", out var nmEl) ? nmEl.GetString() ?? string.Empty : string.Empty;
                        var redVal = bd.TryGetProperty("untrRedVal", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetDouble() : 0.0;
                        var invVal = bd.TryGetProperty("untrInvVal", out var iv) && iv.ValueKind == JsonValueKind.Number ? iv.GetDouble() : 0.0;
                        var pu = redVal > 0 ? redVal : invVal;
                        if (string.IsNullOrWhiteSpace(name) || pu <= 0) continue;

                        foreach (var alias in BuildTickerAliases(name))
                        {
                            map[alias] = Math.Round(pu, 2);
                        }
                    }
                }
            }
        }
        catch
        {
            // Graceful fallback when Tesouro Direto endpoint is unreachable
        }

        cache.Set(CacheKey, map, map.Count > 0 ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(15));
        return map;
    }

    public async Task<(double CdiAnnualPct, double IpcaAnnualPct)> GetReferenceRatesAsync(CancellationToken ct)
    {
        try
        {
            var macro = await dadosDeMercadoService.GetMacroSnapshotAsync(ct);
            var cdi = macro.CurrentRates.CdiPct > 0 ? macro.CurrentRates.CdiPct : FixedIncomeYieldEngine.DefaultCdiAnnualPct;
            var ipca = macro.CurrentRates.Ipca12mPct > 0 ? macro.CurrentRates.Ipca12mPct : FixedIncomeYieldEngine.DefaultIpcaAnnualPct;
            return (cdi, ipca);
        }
        catch
        {
            return (FixedIncomeYieldEngine.DefaultCdiAnnualPct, FixedIncomeYieldEngine.DefaultIpcaAnnualPct);
        }
    }

    private static IEnumerable<string> BuildTickerAliases(string bondName)
    {
        var lower = bondName.Trim().ToLowerInvariant();
        var yearMatch = YearRegex().Match(lower);
        if (!yearMatch.Success) yield break;

        var yy = yearMatch.Groups[1].Value;
        var yyyy = $"20{yy}";
        var hasJuros = lower.Contains("juros semestrais");

        if (lower.Contains("ipca") && !hasJuros)
        {
            yield return $"TESOURO-IPCA{yy}";
            yield return $"TESOURO-IPCA{yyyy}";
        }
        else if (lower.Contains("ipca") && hasJuros)
        {
            yield return $"TESOURO-IPCAJS{yy}";
            yield return $"TESOURO-IPCA-JS{yy}";
        }
        else if (lower.Contains("selic"))
        {
            yield return $"TESOURO-SELIC{yy}";
            yield return $"TESOURO-SELIC{yyyy}";
        }
        else if (lower.Contains("prefixado") && !hasJuros)
        {
            yield return $"TESOURO-PRE{yy}";
            yield return $"TESOURO-PRE{yyyy}";
        }
        else if (lower.Contains("prefixado") && hasJuros)
        {
            yield return $"TESOURO-PREJS{yy}";
        }
        else if (lower.Contains("renda+"))
        {
            yield return $"TESOURO-RENDA{yy}";
        }
        else if (lower.Contains("educa+"))
        {
            yield return $"TESOURO-EDUCA{yy}";
        }
    }
}
