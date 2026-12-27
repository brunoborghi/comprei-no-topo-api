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
    public async Task<MacroSnapshotPayload> GetMacroAsync(CancellationToken ct)
    {
        var dump = _dumpMacro;
        var macroKey = $"ddm:macro:{Disabled("rates")}:{Disabled("focus")}:{Disabled("curve")}";
        if (_cache.TryGetValue(macroKey, out MacroSnapshotPayload? cached) && cached is not null)
            return cached;

        var bcbFocusTask = Disabled("focus") ? Task.FromResult<List<FocusExpectationRow>?>(null) : FetchBcbPublicFocusAsync(ct);
        var bcbRatesTask = Disabled("rates") ? Task.FromResult<BcbRatesResult?>(null) : FetchBcbPublicRatesAsync(ct);
        await Task.WhenAll(bcbFocusTask, bcbRatesTask);

        var payload = EmptyMacro();
        if ((await bcbRatesTask) is { } liveRates)
        {
            payload = payload with
            {
                Source = "bcb_public",
                ReferenceDate = liveRates.ReferenceDate,
                CurrentRates = liveRates.Rates,
                RateSources = liveRates.Sources
            };
        }
        if ((await bcbFocusTask) is { } bcbFocus)
        {
            payload = payload with { Source = "bcb_public", Focus = bcbFocus };
        }

        if (IsConfigured && !Disabled("curve"))
        {
            var preCurve = await FetchDadosApiAsync<List<JsonElement>>("/macro/yield_curves/ettj_pre", ct);
            var ipcaCurve = await FetchDadosApiAsync<List<JsonElement>>("/macro/yield_curves/ettj_ipca", ct);
            if (preCurve is { Count: > 0 } && !Disabled("curve"))
            {
                var ipcaByMonth = new Dictionary<(int, string?), double>();
                if (ipcaCurve is not null)
                {
                    foreach (var row in ipcaCurve)
                    {
                        var m = PickDouble(row, "months", "maturity_months", "du");
                        var r = PickDouble(row, "rate", "value", "taxa");
                        if (m.HasValue && r.HasValue) ipcaByMonth[((int)Math.Round(m.Value), PickString(row, "date", "reference_date"))] = r.Value;
                    }
                }
                var pts = new List<YieldCurvePoint>();
                foreach (var row in preCurve)
                {
                    var m = PickDouble(row, "months", "maturity_months", "du");
                    var pre = PickDouble(row, "rate", "value", "taxa");
                    if (!m.HasValue || !pre.HasValue) continue;
                    var months = m.Value > 600 ? (int)Math.Round(m.Value / 21d) : (int)Math.Round(m.Value);
                    var day = PickString(row, "date", "reference_date");
                    if (day == null || !ipcaByMonth.TryGetValue(((int)Math.Round(m.Value), day), out var real) || real <= -100) continue;
                    var implied = Math.Round((((1 + pre.Value / 100d) / (1 + real / 100d)) - 1) * 100d, 2);
                    var label = months >= 12 ? $"{(months / 12d).ToString(months % 12 == 0 ? "0" : "0.0", CultureInfo.InvariantCulture)}a" : $"{months}m";
                    pts.Add(new YieldCurvePoint(months, label, Math.Round(pre.Value, 2), Math.Round(real, 2), implied) { Provenance = RateStamp("dadosdemercado_api", "daily", day, DateTimeOffset.UtcNow.ToString("O"), PickString(row, "revision")) });
                }
                if (pts.Count > 0)
                {
                    payload = payload with
                    {
                        Source = "dadosdemercado_api",
                        YieldCurves = pts
                    };
                }
            }
        }

        payload = MergeMacro(payload, dump);
        payload = payload with { UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
        _cache.Store(macroKey, payload, TimeSpan.FromMinutes(15));
        return payload;
    }

    public static FocusExpectationRow ApplyPublishedFocusYears(
        FocusExpectationRow item,
        IReadOnlyDictionary<string, double> map,
        string bcbIndicator)
    {
        return item with
        {
            Y2026 = map.TryGetValue($"{bcbIndicator}:2026", out var v26) ? v26 : null,
            Y2027 = map.TryGetValue($"{bcbIndicator}:2027", out var v27) ? v27 : null,
            Y2028 = map.TryGetValue($"{bcbIndicator}:2028", out var y2028) ? y2028 : null,
            Y2029 = map.TryGetValue($"{bcbIndicator}:2029", out var y2029) ? y2029 : null
        };
    }

    private async Task<List<FocusExpectationRow>?> FetchBcbPublicFocusAsync(CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("DadosDeMercadoUpstream");
            const string url = "https://olinda.bcb.gov.br/olinda/servico/Expectativas/versao/v1/odata/ExpectativasMercadoAnuais?$top=4000&$orderby=Data%20desc&$filter=Indicador%20eq%20'IPCA'%20or%20Indicador%20eq%20'Selic'%20or%20Indicador%20eq%20'PIB%20Total'%20or%20Indicador%20eq%20'C%C3%A2mbio'&$format=json";
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;

            var published = PublishedWeeks(arr, DateTimeOffset.UtcNow.ToString("O"));
            return published.Count > 0 ? published : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed record BcbRatesResult(MacroCurrentRates Rates, string ReferenceDate, Dictionary<string, Observation> Sources);

    private async Task<(double Value, string Date)?> FetchSingleBcbSgsAsync(int seriesCode, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("DadosDeMercadoUpstream");
            var url = $"https://api.bcb.gov.br/dados/serie/bcdata.sgs.{seriesCode}/dados/ultimos/1?formato=json";
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return null;
            var last = doc.RootElement[doc.RootElement.GetArrayLength() - 1];
            var valStr = PickString(last, "valor");
            var dtStr = PickString(last, "data") ?? "";
            if (valStr is null || !double.TryParse(valStr.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                return null;
            return (num, dtStr);
        }
        catch
        {
            return null;
        }
    }

    private async Task<BcbRatesResult?> FetchBcbPublicRatesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("bcb:sgs_rates", out BcbRatesResult? cached) && cached is not null)
            return cached;

        var tSelic = FetchSingleBcbSgsAsync(432, ct);
        var tCdi = FetchSingleBcbSgsAsync(4389, ct);
        var tIpca = FetchSingleBcbSgsAsync(13522, ct);
        var tPtax = FetchSingleBcbSgsAsync(1, ct);
        await Task.WhenAll(tSelic, tCdi, tIpca, tPtax);

        if ((await tSelic) is null && (await tCdi) is null && (await tIpca) is null && (await tPtax) is null)
            return null;

        var now = DateTimeOffset.UtcNow.ToString("O");
        var stamps = new Dictionary<string, Observation>();
        double? Read(string name, int code, (double Value, string Date)? sample, int digits = 2)
        {
            stamps[name] = RateStamp($"sgs:{code}", code == 13522 ? "monthly" : "daily", sample?.Date, now);
            return sample.HasValue ? Math.Round(sample.Value.Value, digits) : null;
        }
        var rates = new MacroCurrentRates(Read("selicPct", 432, (await tSelic)), Read("cdiPct", 4389, (await tCdi)),
            Read("ipca12mPct", 13522, (await tIpca)), Read("usdBrl", 1, (await tPtax), 4));
        var res = new BcbRatesResult(rates, stamps.Values.Max(s => s.ReferenceDate) ?? "", stamps);
        _cache.Store("bcb:sgs_rates", res, TimeSpan.FromMinutes(30));
        return res;
    }
}
