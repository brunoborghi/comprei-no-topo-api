using System.Text.Json;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService
{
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

    private static readonly CvmRatios MissingRatios = new(null, null, null, null, null, null, null, null);

    public static CvmFinancialsPayload Publish(CvmFinancialsPayload report, string? disabled)
    {
        var issues = new Dictionary<string, string>(report.Reasons ?? []);
        var r = report.Ratios;
        var blocked = report.Source == "reference" ? "reference" :
            report.Method is "issuer_conflict" or "not_applicable" ? report.Method :
            report.Method != "annual.v1" ? "unverified_revision" : null;
        var off = (disabled ?? "").Split(',', StringSplitOptions.TrimEntries);
        double? Check(string key, double? value)
        {
            if (blocked != null || off.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                issues[key] = blocked ?? "disabled";
                return null;
            }
            if (value is double n && double.IsFinite(n)) return n;
            issues.TryAdd(key, "missing_input");
            return null;
        }
        return report with
        {
            Reasons = issues,
            Ratios = new(Check("roePct", r.RoePct), Check("roicPct", null),
            Check("netMarginPct", r.NetMarginPct), Check("ebitdaMarginPct", r.EbitdaMarginPct),
            Check("netDebtToEbitda", r.NetDebtToEbitda), Check("currentLiquidity", r.CurrentLiquidity),
            Check("cagrRevenue5yPct", r.CagrRevenue5yPct), Check("cagrNetIncome5yPct", r.CagrNetIncome5yPct))
        };
    }

    // Select a single statement per year independently for DRE and balance sheet.
    public static CvmFinancialsPayload Annual(CvmFinancialsPayload report, List<JsonElement> income, List<JsonElement> balance)
    {
        var reasons = new Dictionary<string, string> { { "roicPct", "missing_nopat_or_invested_capital" } };
        var issuers = income.Concat(balance).Select(r => PickDouble(r, "cvm_code", "cd_cvm")).OfType<double>().Distinct().ToArray();
        var incompatible = income.Concat(balance).Any(r => PickString(r, "asset_class", "assetClass") is string type &&
            type.ToLowerInvariant() is not ("ações br" or "stock" or "equity" or "acao" or "ação"));
        if (incompatible || issuers.Length > 1 || (report.CvmCode != null && issuers.Any(n => n != report.CvmCode)))
        {
            return Publish(report with { Method = incompatible ? "not_applicable" : "issuer_conflict", Ratios = MissingRatios, Incomes = [], Balances = [], CashFlows = [] }, null);
        }
        static int Year(JsonElement r)
        {
            var period = PickString(r, "period_type", "period")?.Trim().ToLowerInvariant();
            if (period is not (null or "anual" or "annual" or "yearly" or "fy" or "12m" or "dfp")) return 0;
            var date = PickString(r, "reference_date", "period_end", "date") ?? "";
            var year = (int)(PickDouble(r, "year", "ano") ?? (date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : 0));
            return year >= 1900 && year <= DateTime.UtcNow.Year ? year : 0;
        }
        static double? Value(JsonElement r, params string[] keys)
        {
            if (r.ValueKind != JsonValueKind.Object) return null;
            var n = PickDouble(r, keys);
            return n.HasValue && double.IsFinite(n.Value) ? n : null;
        }
        static double? Revenue(JsonElement r) => Value(r, "revenue", "net_revenue", "receita_liquida");
        static double? Profit(JsonElement r) => Value(r, "net_income", "lucro_liquido");
        static double? Equity(JsonElement r) => Value(r, "equity", "shareholders_equity", "patrimonio_liquido");
        static double? Cash(JsonElement r) => Value(r, "cash", "cash_and_equivalents", "caixa");
        static double? Debt(JsonElement r) => Value(r, "gross_debt", "total_debt", "divida_bruta");
        static double? Version(JsonElement r) => Value(r, "version", "revision", "versao", "VERSAO");
        static double? Scale(JsonElement r) => PickString(r, "scale", "escala_moeda", "unit")?.ToUpperInvariant() switch
        {
            "MIL" or "THOUSANDS" => 1e-6,
            "MILHÕES" or "MILLIONS" => 1e-3,
            "BILLIONS" or "BILHÕES" => 1,
            null or "REAL" or "REAIS" or "BRL" or "UNITS" or "UNIDADE" => 1e-9,
            _ => null
        };
        var conflicts = new HashSet<int>();
        Dictionary<int, JsonElement> Unique(IEnumerable<JsonElement> rows, bool dre)
        {
            var result = new Dictionary<int, JsonElement>();
            foreach (var group in rows.GroupBy(Year).Where(g => g.Key > 0).OrderBy(g => g.Key).TakeLast(10))
            {
                var top = group.OrderByDescending(Version).ToArray();
                if (top.Length > 1 && (top.Any(r => Version(r) == null) || Version(top[0]) == Version(top[1])))
                { if (dre) conflicts.Add(group.Key); continue; }
                var row = top[0];
                if (Scale(row) == null || (PickString(row, "currency", "moeda") ?? "BRL").ToUpperInvariant() != "BRL") continue;
                result[group.Key] = row;
            }
            return result;
        }
        var inc = income.Where(r => Revenue(r) != null || Profit(r) != null || Value(r, "ebitda") != null).ToList();
        var dre = Unique(inc, true);
        var bal = Unique(balance.Where(r => Equity(r) != null || Cash(r) != null || Debt(r) != null || Value(r, "total_assets", "ativo_total") != null), false);
        var end = inc.Select(Year).DefaultIfEmpty().Max();
        var last = dre.GetValueOrDefault(end);
        var b = bal.GetValueOrDefault(end);
        static double? Bn(JsonElement row, double? n) => n.HasValue ? n * Scale(row) : null;
        static double? Pct(double? a, double? b) => b > 0 && a.HasValue ? Math.Round(a.Value / b.Value * 100, 2) : null;
        double? Growth(string key, Func<JsonElement, double?> field)
        {
            double? Fail(string why) { reasons[key] = why; return null; }
            var window = Enumerable.Range(end - 5, 6).ToArray();
            if (window.Any(conflicts.Contains)) return Fail("ambiguous_revision");
            if (window.Any(y => !dre.ContainsKey(y))) return Fail("six_consecutive_years_required");
            var values = window.Select(y => Bn(dre[y], field(dre[y]))).ToArray();
            if (values.Any(v => !v.HasValue)) return Fail("missing_input");
            if (values.Any(v => v <= 0)) return Fail("non_positive_series");
            return Math.Round((Math.Pow(values[5]!.Value / values[0]!.Value, 0.2) - 1) * 100, 2);
        }
        var ebitda = Value(last, "ebitda");
        var eb = Bn(last, ebitda);
        var debt = Bn(b, Debt(b) - Cash(b));
        var ratios = new CvmRatios(Pct(Bn(last, Profit(last)), Bn(b, Equity(b))), null, Pct(Profit(last), Revenue(last)),
            Pct(ebitda, Revenue(last)), eb > 0 && debt.HasValue ? Math.Round(debt.Value / eb.Value, 2) : null, null,
            Growth("cagrRevenue5yPct", Revenue), Growth("cagrNetIncome5yPct", Profit));
        var incomes = dre.Where(p => Revenue(p.Value) != null && Profit(p.Value) != null).Select(p =>
        {
            var r = p.Value;
            return new CvmIncomeRow(p.Key, "Anual", Bn(r, Revenue(r))!.Value, Bn(r, Value(r, "gross_profit", "lucro_bruto")),
              Bn(r, Value(r, "ebitda")), Bn(r, Value(r, "ebit", "operating_income")), Bn(r, Profit(r))!.Value, Pct(Profit(r), Revenue(r)));
        }).ToList();
        var balances = bal.Select(p =>
        {
            var r = p.Value;
            return new CvmBalanceRow(p.Key, Bn(r, Value(r, "total_assets", "ativo_total")), Bn(r, Cash(r)), Bn(r, Debt(r)), Bn(r, Debt(r) - Cash(r)), Bn(r, Equity(r)));
        }).ToList();
        return Publish(report with
        {
            Method = "annual.v1",
            FiscalYear = end == 0 ? null : end,
            Reasons = reasons,
            Ratios = ratios,
            Incomes = incomes,
            Balances = balances,
            Revisions = dre.ToDictionary(p => p.Key, p => Version(p.Value))
        }, null);
    }
}
