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
        // What is kept with the source off does not hide it when it comes back.
        var off = Disabled("treasury");
        var key = off ? "ddm:treasury:off" : "ddm:treasury";
        if (_cache.TryGetValue(key, out TreasurySnapshotPayload? cached) && cached is not null)
            return cached;

        // Official Tesouro Transparente CKAN CSV (no token required)
        var govPublic = off ? null : await FetchTesouroTransparentePublicAsync(ct);
        if (govPublic is not null)
        {
            _cache.Store("ddm:treasury:last", govPublic, TimeSpan.FromDays(2)); _cache.Store(key, govPublic, TimeSpan.FromMinutes(20));
            return govPublic;
        }

        if (_cache.TryGetValue("ddm:treasury:last", out TreasurySnapshotPayload? last) && last != null)
            return last with { Bonds = last.Bonds.Select(b => b with { Provenance = b.Provenance is null ? null : b.Provenance with { State = "retained" } }).ToList() };
        // Never a price nobody published: without a source the list is empty and says why.
        var reserve = (off ? null : await BrapiTreasuryAsync(ct)) ?? new TreasurySnapshotPayload("unavailable", DateTimeOffset.UtcNow.ToString("O"), [])
        { Reason = off ? "source_disabled" : "source_unavailable" };
        _cache.Store(key, reserve, TimeSpan.FromMinutes(10));
        return reserve;
    }

    /// The bonds on sale as brapi has them, which are of the same public file, once a day. Null when it did not answer.
    private async Task<TreasurySnapshotPayload?> BrapiTreasuryAsync(CancellationToken ct)
    {
        if (_brapi is null || !_sources.BrapiFirst(MarketData.Quote)) return null;
        const string key = "brapi:treasury";
        if (_cache.TryGetValue(key, out TreasurySnapshotPayload? kept) && kept is not null) return kept;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var listed = await _brapi.TreasuryListAsync(limit.Token);
            if (listed.Value is not { Count: > 0 } names) return null;
            var answer = await _brapi.TreasuryAsync(names.Select(n => n.Symbol).Where(n => !string.IsNullOrWhiteSpace(n)), limit.Token);
            // Half of the bonds would pass for all the ones on sale.
            if (answer.Failed.Count > 0) return null;
            var rows = answer.Rows.Where(b => b is { BondType: { Length: > 0 }, BuyRate: { } rate, BuyPrice: > 0 } && double.IsFinite(rate) && double.IsFinite(b.BuyPrice.Value) &&
                b.Indexer?.ToLowerInvariant() is "selic" or "prefixado" or "ipca" &&
                NormalizeIsoDate(b.BaseDate) is { } day && NormalizeIsoDate(b.MaturityDate) is { } end && string.CompareOrdinal(end, day) > 0).ToList();
            if (rows.Count == 0) return null;
            var latest = rows.Max(b => NormalizeIsoDate(b.BaseDate)!)!;
            var collected = DateTimeOffset.UtcNow.ToString("O");
            var stamp = RateStamp("brapi", "daily", latest, collected);
            var bonds = Ordered(rows.Where(b => NormalizeIsoDate(b.BaseDate) == latest).DistinctBy(b => b.Symbol)
                .Select(b => Bond(b.BondType!.Trim(), NormalizeIsoDate(b.MaturityDate)!, b.BuyRate!.Value, b.BuyPrice!.Value, stamp)));
            var payload = new TreasurySnapshotPayload("brapi", collected, bonds);
            _cache.Store(key, payload, TimeSpan.FromHours(6));
            return payload;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static List<TreasuryBondItem> Ordered(IEnumerable<TreasuryBondItem> bonds) =>
        [.. bonds.OrderBy(b => b.Category, StringComparer.Ordinal).ThenBy(b => b.MaturityDate, StringComparer.Ordinal)];

    private static TreasuryBondItem Bond(string type, string maturityIso, double buyRate, double buyPu, Observation stamp)
    {
        var lower = type.ToLowerInvariant();
        var cat = lower.Contains("selic") ? "Selic"
            : lower.Contains("renda") ? "Renda+"
            : lower.Contains("educa") ? "Educa+"
            : lower.Contains("ipca") ? "IPCA+"
            : "Prefixado";
        var rateStr = buyRate.ToString("F2", new CultureInfo("pt-BR"));
        var rateLabel = cat == "Selic" ? $"SELIC + {rateStr}%"
            : cat == "Prefixado" ? $"{rateStr}% a.a."
            : $"IPCA + {rateStr}%";
        var slug = Regex.Replace($"{type}|{maturityIso}".ToLowerInvariant(), @"[^a-z0-9]+", "-");
        return new TreasuryBondItem(
            $"gov-td-{slug}",
            $"{type} {maturityIso[..4]}",
            cat,
            maturityIso,
            rateLabel,
            Math.Round(buyRate, 2),
            Math.Round(buyPu, 2),
            Math.Round(Math.Max(30, buyPu * 0.01), 2),
            cat == "Selic" ? "D+0" : "D+1",
            cat == "Selic" ? "SELIC" : cat == "Prefixado" ? "PRE" : "IPCA")
        { PriceKind = "buy", Provenance = stamp };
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
            var stamp = RateStamp("tesouro_transparente", "daily", latestBaseIso, DateTimeOffset.UtcNow.ToString("O"));
            var bonds = Ordered(rows.Where(r => r.BaseIso == latestBaseIso && seen.Add($"{r.Tipo}|{r.MaturityIso}"))
                .Select(r => Bond(r.Tipo, r.MaturityIso, r.BuyRate, r.BuyPu, stamp)));
            if (bonds.Count == 0) return null;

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
