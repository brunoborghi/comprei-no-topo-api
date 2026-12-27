using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.Abstractions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService
{
    public async Task<TreasurySnapshotPayload> GetTreasuryAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("ddm:treasury", out TreasurySnapshotPayload? cached) && cached is not null)
            return cached;

        // Tier 2: Free Official Public Tesouro Transparente CKAN CSV (zero token required)
        var govPublic = Disabled("treasury") ? null : await FetchTesouroTransparentePublicAsync(ct);
        if (govPublic is not null)
        {
            _cache.Store("ddm:treasury:last", govPublic, TimeSpan.FromDays(2)); _cache.Store("ddm:treasury", govPublic, TimeSpan.FromMinutes(20));
            return govPublic;
        }

        // Tier 3: Optional Dados de Mercado API (when token is configured)
        if (IsConfigured && !Disabled("treasury"))
        {
            var remote = await FetchDadosApiAsync<List<JsonElement>>("/treasury", ct);
            if (remote is { Count: > 0 })
            {
                var bonds = new List<TreasuryBondItem>();
                for (var i = 0; i < remote.Count; i++)
                {
                    var row = remote[i];
                    var name = PickString(row, "name", "title", "bond_name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var maturity = NormalizeIsoDate(PickString(row, "maturity_date", "maturity"));
                    if (maturity == null || PickDouble(row, "buy_rate", "annual_rate", "rate") is not double rate) continue;
                    if (PickDouble(row, "buy_price", "price", "unit_price") is not double pu || pu <= 0) continue;
                    var lower = name.ToLowerInvariant();
                    var cat = lower.Contains("selic") ? "Selic"
                        : lower.Contains("renda") ? "Renda+"
                        : lower.Contains("educa") ? "Educa+"
                        : lower.Contains("ipca") ? "IPCA+"
                        : "Prefixado";
                    var rateStr = rate.ToString("F2", new CultureInfo("pt-BR"));
                    var rateLabel = cat == "Selic" ? $"SELIC + {rateStr}%"
                        : cat == "Prefixado" ? $"{rateStr}% a.a."
                        : $"IPCA + {rateStr}%";
                    bonds.Add(new TreasuryBondItem(
                        $"ddm-td-{i}",
                        name,
                        cat,
                        maturity,
                        rateLabel,
                        Math.Round(rate, 2),
                        Math.Round(pu, 2),
                        Math.Round(Math.Max(30, pu * 0.01), 2),
                        cat == "Selic" ? "D+0" : "D+1",
                        cat == "Selic" ? "SELIC" : cat == "Prefixado" ? "PRE" : "IPCA")
                    { PriceKind = PickDouble(row, "buy_price") != null ? "buy" : "unspecified", Provenance = RateStamp("dadosdemercado_api", "daily", PickString(row, "date", "reference_date"), DateTimeOffset.UtcNow.ToString("O")) });
                }
                if (bonds.Count > 0)
                {
                    var apiPayload = new TreasurySnapshotPayload("dadosdemercado_api", DateTimeOffset.UtcNow.ToString("O"), bonds);
                    _cache.Store("ddm:treasury:last", apiPayload, TimeSpan.FromDays(2)); _cache.Store("ddm:treasury", apiPayload, TimeSpan.FromMinutes(20));
                    return apiPayload;
                }
            }
        }

        if (_cache.TryGetValue("ddm:treasury:last", out TreasurySnapshotPayload? last) && last != null)
            return last with { Bonds = last.Bonds.Select(b => b with { Provenance = b.Provenance is null ? null : b.Provenance with { State = "retained" } }).ToList() };
        var fallback = BuildReferenceTreasury();
        _cache.Store("ddm:treasury", fallback, TimeSpan.FromMinutes(10));
        return fallback;
    }

    private const string TesouroFallbackCsvUrl =
        "https://www.tesourotransparente.gov.br/ckan/dataset/df56aa42-484a-4a59-8184-7676580c81e3/resource/796d2059-14e9-44e3-80c9-2d9e30b405c1/download/precotaxatesourodireto.csv";

    private static string? TryParseBrDateToIso(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateOnly.TryParseExact(raw.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    private static double? TryParseBrDecimal(string raw)
    {
        var cleaned = raw.Trim().Replace(".", "").Replace(',', '.');
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private async Task<TreasurySnapshotPayload?> FetchTesouroTransparentePublicAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("gov:tesouro_transparente", out TreasurySnapshotPayload? cached) && cached is not null)
            return cached;

        try
        {
            var client = _httpClientFactory.CreateClient("DadosDeMercadoUpstream");
            var csvUrl = TesouroFallbackCsvUrl;
            try
            {
                using var metaResp = await client.GetAsync(
                    "https://www.tesourotransparente.gov.br/ckan/api/3/action/package_show?id=taxas-dos-titulos-ofertados-pelo-tesouro-direto",
                    ct);
                if (metaResp.IsSuccessStatusCode)
                {
                    using var metaDoc = await JsonDocument.ParseAsync(await metaResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    if (metaDoc.RootElement.TryGetProperty("result", out var resEl) &&
                        resEl.TryGetProperty("resources", out var resources) &&
                        resources.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in resources.EnumerateArray())
                        {
                            var fmt = PickString(r, "format") ?? "";
                            var u = PickString(r, "url") ?? "";
                            if ((fmt.Equals("CSV", StringComparison.OrdinalIgnoreCase) || u.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) &&
                                Uri.TryCreate(u, UriKind.Absolute, out var parsed) &&
                                parsed.Scheme == Uri.UriSchemeHttps &&
                                parsed.Host.Equals("www.tesourotransparente.gov.br", StringComparison.OrdinalIgnoreCase))
                            {
                                csvUrl = parsed.ToString();
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Keep verified official Tesouro Transparente CSV URL
            }

            using var csvReq = new HttpRequestMessage(HttpMethod.Get, csvUrl);
            csvReq.Headers.Range = new RangeHeaderValue(0, 98304);
            using var csvResp = await client.SendAsync(csvReq, ct);
            if (!csvResp.IsSuccessStatusCode && csvResp.StatusCode != System.Net.HttpStatusCode.PartialContent)
                return null;

            var text = await csvResp.Content.ReadAsStringAsync(ct);
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) return null;

            var rows = new List<(string Tipo, string MaturityIso, string BaseIso, double BuyRate, double BuyPu)>();
            var latestBaseIso = "";
            for (var i = 1; i < lines.Length; i++)
            {
                var cols = lines[i].Split(';');
                if (cols.Length < 7) continue;
                var tipo = cols[0].Trim();
                var maturityIso = TryParseBrDateToIso(cols[1]);
                var baseIso = TryParseBrDateToIso(cols[2]);
                var buyRate = TryParseBrDecimal(cols[3]);
                var buyPu = TryParseBrDecimal(cols[5]);
                if (string.IsNullOrEmpty(tipo) || maturityIso is null || baseIso is null || string.CompareOrdinal(maturityIso, baseIso) <= 0 || !buyRate.HasValue || !buyPu.HasValue || buyPu <= 0)
                    continue;
                if (string.IsNullOrEmpty(latestBaseIso) || string.CompareOrdinal(baseIso, latestBaseIso) > 0)
                    latestBaseIso = baseIso;
                rows.Add((tipo, maturityIso, baseIso, buyRate.Value, buyPu.Value));
            }

            if (string.IsNullOrEmpty(latestBaseIso)) return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bonds = new List<TreasuryBondItem>();
            var ptBr = new CultureInfo("pt-BR");

            foreach (var row in rows.Where(r => r.BaseIso == latestBaseIso))
            {
                var key = $"{row.Tipo}|{row.MaturityIso}";
                if (!seen.Add(key)) continue;

                var lower = row.Tipo.ToLowerInvariant();
                var cat = lower.Contains("selic") ? "Selic"
                    : lower.Contains("renda") ? "Renda+"
                    : lower.Contains("educa") ? "Educa+"
                    : lower.Contains("ipca") ? "IPCA+"
                    : "Prefixado";
                var rateStr = row.BuyRate.ToString("F2", ptBr);
                var rateLabel = cat == "Selic" ? $"SELIC + {rateStr}%"
                    : cat == "Prefixado" ? $"{rateStr}% a.a."
                    : $"IPCA + {rateStr}%";
                var slug = Regex.Replace(key.ToLowerInvariant(), @"[^a-z0-9]+", "-");
                bonds.Add(new TreasuryBondItem(
                    $"gov-td-{slug}",
                    $"{row.Tipo} {row.MaturityIso[..4]}",
                    cat,
                    row.MaturityIso,
                    rateLabel,
                    Math.Round(row.BuyRate, 2),
                    Math.Round(row.BuyPu, 2),
                    Math.Round(Math.Max(30, row.BuyPu * 0.01), 2),
                    cat == "Selic" ? "D+0" : "D+1",
                    cat == "Selic" ? "SELIC" : cat == "Prefixado" ? "PRE" : "IPCA")
                { PriceKind = "buy", Provenance = RateStamp("tesouro_transparente", "daily", latestBaseIso, DateTimeOffset.UtcNow.ToString("O")) });
            }

            if (bonds.Count == 0) return null;
            bonds.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.Category, b.Category);
                return c != 0 ? c : string.CompareOrdinal(a.MaturityDate, b.MaturityDate);
            });

            var payload = new TreasurySnapshotPayload("tesouro_transparente", DateTimeOffset.UtcNow.ToString("O"), bonds);
            _cache.Store("gov:tesouro_transparente", payload, TimeSpan.FromMinutes(30));
            return payload;
        }
        catch
        {
            return null;
        }
    }
}
