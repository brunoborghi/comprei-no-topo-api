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
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Settings;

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
        var curveTask = ReadCurveAsync(ct);
        await Task.WhenAll(bcbFocusTask, bcbRatesTask, curveTask);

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

        payload = MergeMacro(payload, dump);
        // Whole and after the merge, which joins by term: the term of a contract shrinks, and yesterday's point would stay beside today's.
        if ((await curveTask) is { Count: > 0 } curve)
            payload = payload with { YieldCurves = curve, Source = payload.Source == "unavailable" ? "mixed" : payload.Source };
        payload = payload with { UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
        _cache.Store(macroKey, payload, (_settings ?? DefaultSettings.Instance).Seconds("market.macroSeconds"));
        return payload;
    }

    private const string CurveKey = "ddm:curve";
    private static readonly TimeSpan CurveLife = TimeSpan.FromHours(6), CurveRetry = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _curveGate = new(1, 1);

    private sealed record KeptCurve(List<YieldCurvePoint> Points, DateTimeOffset AskAfter);

    /// Two requests each six hours. Without an answer the last curve stays, marked as retained.
    private async Task<List<YieldCurvePoint>> ReadCurveAsync(CancellationToken ct)
    {
        if (_brapi is null || Disabled("curve")) return [];
        KeptCurve? Kept() => _cache.TryGetValue(CurveKey, out KeptCurve? kept) ? kept : null;
        if (Kept() is { } known && DateTimeOffset.UtcNow < known.AskAfter) return known.Points;
        await _curveGate.WaitAsync(ct);
        try
        {
            var before = Kept();
            if (before is not null && DateTimeOffset.UtcNow < before.AskAfter) return before.Points;
            var nominal = _brapi.TermStructureAsync("DI1", ct);
            var real = _brapi.TermStructureAsync("DAP", ct);
            await Task.WhenAll(nominal, real);
            var now = DateTimeOffset.UtcNow;
            var points = CurveOf((await nominal).Value?.Contracts ?? [], (await real).Value?.Contracts ?? [], now.ToString("O"));
            var whole = points.Count > 0 && (await real).Answered;
            if (points.Count == 0) points = [.. (before?.Points ?? []).Select(p => p with { Provenance = p.Provenance! with { State = "retained" } })];
            _cache.Store(CurveKey, new KeptCurve(points, now + (whole ? CurveLife : CurveRetry)), TimeSpan.FromDays(2));
            return points;
        }
        finally { _curveGate.Release(); }
    }

    /// One point for each contract of DI of the last session. The real rate, and the inflation the two imply, only where a contract of DAP
    /// of the same session expires within three months of it.
    internal static List<YieldCurvePoint> CurveOf(IReadOnlyList<BrapiFuture> nominal, IReadOnlyList<BrapiFuture> real, string collected)
    {
        static List<(string Symbol, DateOnly Session, DateOnly Expiration, double Rate)> Rates(IReadOnlyList<BrapiFuture> contracts) =>
            [.. contracts.Where(c => !string.IsNullOrWhiteSpace(c?.Symbol) && c.Date is > 0 and < 100_000_000_000 && c.SettlementRate is not null &&
                    BrapiDay.Of(c.ExpirationDate) is not null)
                .Select(c => (c.Symbol, DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(c.Date!.Value).UtcDateTime), BrapiDay.Of(c.ExpirationDate)!.Value, c.SettlementRate!.Value))];

        var rates = Rates(nominal).Where(c => c.Rate > 0 && c.Expiration > c.Session).ToList();
        if (rates.Count == 0) return [];
        var session = rates.Max(c => c.Session);
        var linked = Rates(real).Where(c => c.Session == session && c.Rate > -100).ToList();
        var stamp = RateStamp("b3_di1", "daily", session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), collected);
        return [.. rates.Where(c => c.Session == session).OrderBy(c => c.Expiration)
            .DistinctBy(c => (c.Expiration.Year - session.Year) * 12 + c.Expiration.Month - session.Month)
            .Select(c =>
            {
                double? ipca = linked.Where(r => r.Expiration >= c.Expiration.AddMonths(-3) && r.Expiration <= c.Expiration.AddMonths(3))
                    .OrderBy(r => Math.Abs(r.Expiration.DayNumber - c.Expiration.DayNumber)).Select(r => (double?)r.Rate).FirstOrDefault();
                return new YieldCurvePoint((c.Expiration.Year - session.Year) * 12 + c.Expiration.Month - session.Month, c.Symbol, c.Rate, ipca,
                    ipca is { } i ? Math.Round(((1 + c.Rate / 100) / (1 + i / 100) - 1) * 100, 6) : null) { Provenance = stamp };
            })];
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
