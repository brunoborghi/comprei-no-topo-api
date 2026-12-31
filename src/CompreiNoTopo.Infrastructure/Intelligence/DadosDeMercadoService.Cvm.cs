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
    public Task<CvmFinancialsPayload?> GetCvmFinancialsAsync(string rawTicker, CancellationToken ct)
    {
        var report = ReadFinancials(rawTicker);
        return Task.FromResult(report == null ? null : Publish(report, Environment.GetEnvironmentVariable("DISABLED_FUNDAMENTALS")));
    }

    private CvmFinancialsPayload? ReadFinancials(string rawTicker)
    {
        var ticker = rawTicker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!MarketSymbols.IsValidB3Ticker(ticker)) return null;

        if (_dumpFinancials.TryGetValue(ticker, out var fromDump))
            return fromDump;

        // No verified source: report the statements as missing instead of estimating them.
        return null;
    }

    private static List<InvestorFlowPoint> AggregateFlow(List<InvestorFlowPoint> pts, int prefixLen) =>
        pts.GroupBy(p => p.Date.Length >= prefixLen ? p.Date[..prefixLen] : p.Date)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var totals = SumFlow(g);
                return new InvestorFlowPoint(g.Key, totals.ForeignMn, totals.InstitutionalMn,
                    totals.IndividualMn, totals.OthersMn);
            })
            .ToList();

    // BDI amounts are in thousands of reais, represented here in millions.
    private static InvestorFlowTotals SumFlow(IEnumerable<InvestorFlowPoint> pts) => new(
        Math.Round(pts.Sum(p => p.ForeignMn), 3),
        Math.Round(pts.Sum(p => p.InstitutionalMn), 3),
        Math.Round(pts.Sum(p => p.IndividualMn), 3),
        Math.Round(pts.Sum(p => p.OthersMn), 3));

    private static double? PickDouble(JsonElement el, params string[] keys)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var k in keys)
        {
            if (!el.TryGetProperty(k, out var prop)) continue;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var n)) return n;
            if (prop.ValueKind == JsonValueKind.String &&
                double.TryParse(prop.GetString()?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return null;
    }

    private static string? PickString(JsonElement el, params string[] keys)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var k in keys)
        {
            if (!el.TryGetProperty(k, out var prop) || prop.ValueKind != JsonValueKind.String) continue;
            var s = prop.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return null;
    }

    private static string? NormalizeIsoDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 10) return null;
        var iso = raw[..10];
        return DateOnly.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? iso : null;
    }

    private static MacroSnapshotPayload EmptyMacro() => new(
        "unavailable", DateTimeOffset.UtcNow.ToString("O"), "",
        new MacroCurrentRates(null, null, null, null), [], [], [])
    { RateSources = new() };

    private static readonly FocusExpectationRow[] FocusDefinitions =
    [
        new("ipca", "IPCA", "%", null, null, null, null, null, "N/D"),
        new("selic", "Selic", "%", null, null, null, null, null, "N/D"),
        new("pib", "PIB Total", "%", null, null, null, null, null, "N/D"),
        new("cambio", "Câmbio (USD/BRL)", "R$", null, null, null, null, null, "N/D")
    ];
}
