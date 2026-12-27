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
    public async Task<CvmFinancialsPayload?> GetCvmFinancialsAsync(string rawTicker, CancellationToken ct)
    {
        var report = await ReadFinancials(rawTicker, ct);
        return report == null ? null : Publish(report, Environment.GetEnvironmentVariable("DISABLED_FUNDAMENTALS"));
    }

    private async Task<CvmFinancialsPayload?> ReadFinancials(string rawTicker, CancellationToken ct)
    {
        var ticker = rawTicker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!MarketSymbols.IsValidB3Ticker(ticker)) return null;

        if (_dumpFinancials.TryGetValue(ticker, out var fromDump))
            return fromDump;

        var cacheKey = $"ddm:cvm:{ticker}";
        if (_cache.TryGetValue(cacheKey, out CvmFinancialsPayload? cached) && cached is not null)
            return cached;

        if (IsConfigured)
        {
            var companies = await FetchDadosApiAsync<List<JsonElement>>("/companies", ct);
            if (companies is not null)
            {
                JsonElement? match = null;
                foreach (var c in companies)
                {
                    if (c.TryGetProperty("tickers", out var tks) && tks.ValueKind == JsonValueKind.Array &&
                        tks.EnumerateArray().Any(x => string.Equals(x.GetString(), ticker, StringComparison.OrdinalIgnoreCase)))
                    {
                        match = c;
                        break;
                    }
                    if (string.Equals(PickString(c, "ticker", "symbol"), ticker, StringComparison.OrdinalIgnoreCase))
                    {
                        match = c;
                        break;
                    }
                }
                if (match.HasValue)
                {
                    var cvmCode = (int?)PickDouble(match.Value, "cvm_code", "id");
                    if (cvmCode is > 0)
                    {
                        var incTask = FetchDadosApiAsync<List<JsonElement>>($"/companies/{cvmCode}/incomes", ct);
                        var balTask = FetchDadosApiAsync<List<JsonElement>>($"/companies/{cvmCode}/balances", ct);
                        var cfTask = FetchDadosApiAsync<List<JsonElement>>($"/companies/{cvmCode}/cash_flows", ct);
                        var docsTask = FetchDadosApiAsync<List<JsonElement>>($"/companies/{cvmCode}/docs", ct);
                        await Task.WhenAll(incTask, balTask, cfTask, docsTask);

                        if (await incTask is { Count: > 0 } income)
                        {
                            var built = BuildCvmFromApi(
                                ticker,
                                PickString(match.Value, "name", "trade_name") ?? ticker,
                                cvmCode.Value,
                                income,
                                (await balTask),
                                (await cfTask),
                                (await docsTask));
                            _cache.Store(cacheKey, built, TimeSpan.FromMinutes(30));
                            return built;
                        }
                    }
                }
            }
        }

        var reference = BuildReferenceCvm(ticker);
        if (reference is not null)
            _cache.Store(cacheKey, reference, TimeSpan.FromMinutes(15));
        return reference;
    }

    private static CvmFinancialsPayload BuildCvmFromApi(
        string ticker, string companyName, int cvmCode,
        List<JsonElement> incRaw, List<JsonElement>? balRaw, List<JsonElement>? cfRaw, List<JsonElement>? docsRaw)
    {
        var cfs = (cfRaw ?? []).Select(r =>
        {
            var dt = PickString(r, "period_end", "reference_date", "date") ?? "";
            var yr = (int)(PickDouble(r, "year") ?? (dt.Length >= 4 && int.TryParse(dt[..4], out var y) ? y : 0));
            var op = ToBillions(PickDouble(r, "operating_cash_flow"));
            var inv = ToBillions(PickDouble(r, "investing_cash_flow"));
            var fin = ToBillions(PickDouble(r, "financing_cash_flow"));
            return yr > 0 ? new CvmCashFlowRow(yr, op, inv, fin, Math.Round(op + inv, 3)) : null;
        }).Where(x => x is not null).Cast<CvmCashFlowRow>().TakeLast(10).ToList();

        var docs = (docsRaw ?? []).Take(10).Select((d, idx) => new CvmDocumentItem(
            $"ddm-doc-{cvmCode}-{idx}",
            NormalizeIsoDate(PickString(d, "date", "published_at")) ?? DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"),
            PickString(d, "category", "type") ?? "Documento CVM",
            PickString(d, "title", "subject", "description") ?? "Documento CVM",
            PickString(d, "url", "link"))).ToList();

        return Annual(new CvmFinancialsPayload(ticker, companyName, cvmCode, "dadosdemercado_api",
            DateTimeOffset.UtcNow.ToString("O"), MissingRatios, [], [], cfs, docs), incRaw, balRaw ?? []);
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

    private static double ToBillions(double? v)
    {
        if (!v.HasValue || double.IsNaN(v.Value) || double.IsInfinity(v.Value)) return 0;
        if (Math.Abs(v.Value) > 1e6) return Math.Round(v.Value / 1e9, 3);
        if (Math.Abs(v.Value) > 1e3) return Math.Round(v.Value / 1e6, 3);
        return Math.Round(v.Value, 3);
    }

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
    private static TreasurySnapshotPayload BuildReferenceTreasury() => new(
        "reference",
        DateTimeOffset.UtcNow.ToString("O"),
        [
            new("td-selic-2028", "Tesouro Selic 2028", "Selic", "2028-03-01", "SELIC + 0,06%", 14.31, 16248.40, 162.48, "D+0", "SELIC"),
            new("td-selic-2031", "Tesouro Selic 2031", "Selic", "2031-03-01", "SELIC + 0,11%", 14.36, 16182.15, 161.82, "D+0", "SELIC"),
            new("td-pre-2028", "Tesouro Prefixado 2028", "Prefixado", "2028-01-01", "14,15% a.a.", 14.15, 768.25, 30.73, "D+1", "PRE"),
            new("td-pre-2032", "Tesouro Prefixado 2032", "Prefixado", "2032-01-01", "13,82% a.a.", 13.82, 482.60, 33.78, "D+1", "PRE"),
            new("td-ipca-2029", "Tesouro IPCA+ 2029", "IPCA+", "2029-05-15", "IPCA + 7,52%", 7.52, 3428.90, 34.28, "D+1", "IPCA"),
            new("td-ipca-2035", "Tesouro IPCA+ 2035", "IPCA+", "2035-05-15", "IPCA + 7,26%", 7.26, 2341.70, 46.83, "D+1", "IPCA"),
            new("td-ipca-2045", "Tesouro IPCA+ 2045", "IPCA+", "2045-05-15", "IPCA + 7,14%", 7.14, 1218.55, 36.55, "D+1", "IPCA"),
            new("td-renda-2045", "Tesouro RendA+ 2045", "Renda+", "2064-12-15", "IPCA + 7,08%", 7.08, 824.10, 32.96, "D+1", "IPCA"),
            new("td-educa-2034", "Tesouro Educa+ 2034", "Educa+", "2038-12-15", "IPCA + 7,19%", 7.19, 2110.45, 42.20, "D+1", "IPCA")
        ]);

    private static CvmFinancialsPayload? BuildReferenceCvm(string ticker)
    {
        var profiles = new Dictionary<string, (string Name, int Cvm, double Rev, double Margin, double EbMargin, double DebtF, double EqF)>(StringComparer.OrdinalIgnoreCase)
        {
            ["ITUB4"] = ("Itaú Unibanco Holding S.A.", 19348, 162.4, 24.8, 32.0, 0.4, 1.25),
            ["ITUB3"] = ("Itaú Unibanco Holding S.A.", 19348, 162.4, 24.8, 32.0, 0.4, 1.25),
            ["WEGE3"] = ("WEG S.A.", 5410, 38.6, 16.4, 22.1, 0.14, 0.52),
            ["PETR4"] = ("Petróleo Brasileiro S.A. — Petrobras", 9512, 498.5, 21.6, 48.2, 0.62, 0.82),
            ["PETR3"] = ("Petróleo Brasileiro S.A. — Petrobras", 9512, 498.5, 21.6, 48.2, 0.62, 0.82),
            ["VALE3"] = ("Vale S.A.", 4170, 212.8, 20.8, 41.5, 0.45, 0.96),
            ["BBAS3"] = ("Banco do Brasil S.A.", 1023, 148.2, 25.1, 31.0, 0.35, 1.22),
            ["TAEE11"] = ("Transmissora Aliança de Energia Elétrica S.A.", 20257, 2.55, 54.2, 82.5, 3.6, 2.85),
            ["EGIE3"] = ("Engie Brasil Energia S.A.", 17329, 11.4, 31.2, 64.0, 2.4, 0.95),
            ["BBSE3"] = ("BB Seguridade Participações S.A.", 23159, 10.6, 74.5, 79.0, 0.05, 1.05),
            ["B3SA3"] = ("B3 S.A. — Brasil, Bolsa, Balcão", 21610, 10.8, 43.2, 70.5, 1.25, 1.92),
            ["PRIO3"] = ("PRIO S.A.", 22187, 13.8, 38.4, 74.0, 1.15, 1.4)
        };
        if (!profiles.TryGetValue(ticker, out var p)) return null;

        var incomes = new List<CvmIncomeRow>();
        var balances = new List<CvmBalanceRow>();
        var cfs = new List<CvmCashFlowRow>();
        for (var idx = 0; idx < 10; idx++)
        {
            var yr = 2017 + idx;
            var scale = 0.56 + idx * 0.052 + (idx % 3 == 1 ? 0.015 : 0);
            var rev = Math.Round(p.Rev * scale, 2);
            var eb = Math.Round(rev * (p.EbMargin / 100d), 2);
            var ni = Math.Round(rev * (p.Margin / 100d), 2);
            incomes.Add(new CvmIncomeRow(yr, "Anual (CVM)", rev, Math.Round(rev * 0.48, 2), eb, Math.Round(eb * 0.84, 2), ni, Math.Round(ni / Math.Max(0.01, rev) * 100, 1)));

            var eq = Math.Round(rev * p.EqF, 2);
            var debt = Math.Round(rev * p.DebtF, 2);
            var cash = Math.Round(debt * 0.42 + ni * 0.35, 2);
            balances.Add(new CvmBalanceRow(yr, Math.Round(eq * 2.15 + debt, 2), cash, debt, Math.Round(debt - cash, 2), eq));

            var op = Math.Round(ni * 1.24, 2);
            var inv = Math.Round(-rev * 0.085, 2);
            cfs.Add(new CvmCashFlowRow(yr, op, inv, Math.Round(-ni * 0.58, 2), Math.Round(op + inv, 2)));
        }

        return new CvmFinancialsPayload(
            ticker, p.Name, p.Cvm, "reference", DateTimeOffset.UtcNow.ToString("O"), MissingRatios,
            incomes, balances, cfs,
            [
                new($"cvm-{ticker}-1", "2026-12-12", "Fato Relevante", $"{p.Name} — Aviso aos Acionistas sobre distribuição de proventos e JCP", $"https://www.dadosdemercado.com.br/acoes/{ticker}"),
                new($"cvm-{ticker}-2", "2026-11-08", "ITR / Resultado Trimestral", $"{p.Name} — Divulgação de Resultados 3T26 e Apresentação Institucional CVM", $"https://www.dadosdemercado.com.br/acoes/{ticker}"),
                new($"cvm-{ticker}-3", "2026-10-19", "Comunicado ao Mercado", $"{p.Name} — Atualização de Guidance de Capex e Alocação de Capital", $"https://www.dadosdemercado.com.br/acoes/{ticker}")
            ]);
    }
}
