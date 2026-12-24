using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService
{
    private const string DadosApiBase = "https://api.dadosdemercado.com.br/v1";
    private const long MaxCompressedBytes = 50L * 1024 * 1024;
    private const long MaxUncompressedBytes = 150L * 1024 * 1024;
    private const int MaxZipEntries = 10;

    private static readonly (string Key, string Label, string Description, string Prefix)[] DatasetCatalog =
    [
        ("financial-statements-10y", "Demonstrativos CVM (10 anos)", "DRE, Balanço Patrimonial, DFC e indicadores fundamentalistas oficiais de empresas B3.", "financial-statements-10y"),
        ("dividends-5y", "Dividendos & FIIs B3 (5 anos)", "Proventos, JCP e rendimentos oficiais com data-com e data de pagamento.", "dividends-5y"),
        ("corporate-actions-10y", "Eventos Corporativos (10 anos)", "Desdobramentos (splits), grupamentos e bonificações oficiais da B3.", "corporate-actions-10y"),
        ("macro-indicators-10y", "Indicadores Macro & Focus (10 anos)", "Selic, IPCA, CDI, PTAX e medianas históricas do Boletim Focus BCB.", "macro-indicators-10y"),
        ("yield-curves-10y", "Curvas de Juros ETTJ (10 anos)", "Estrutura a termo das taxas prefixadas (ETTJ Pré) e juro real (ETTJ IPCA+).", "yield-curves-10y"),
        ("investor-flow-5y", "Fluxo de Investidores B3 (5 anos)", "Saldo líquido diário/mensal de Estrangeiros, Institucionais e Pessoa Física na B3.", "investor-flow-5y"),
        ("quotes-5y", "Cotações Históricas B3 (5 anos)", "Fechamentos ajustados e volume histórico de ações, FIIs e BDRs.", "quotes-5y"),
        ("ibov-composition-10y", "Composição Ibovespa (10 anos)", "Pesos históricos teóricos dos papéis na carteira do Ibovespa.", "ibov-composition-10y")
    ];

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly string _dataDir;
    private readonly object _storeLock = new();

    private readonly Dictionary<string, DumpDatasetMeta> _datasets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CvmFinancialsPayload> _dumpFinancials = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ServerCorporateEvent>> _dumpEvents = new(StringComparer.OrdinalIgnoreCase);
    private MacroSnapshotPayload? _dumpMacro;
    private List<InvestorFlowPoint> _dumpFlowSeries = [];
    private string _flowCollectedAt = "";
    private string _manifestUpdatedAt = DateTimeOffset.UtcNow.ToString("O");

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3,7}$", RegexOptions.Compiled)]
    private static partial Regex SafeB3TickerRegex();

    public DadosDeMercadoService(IHttpClientFactory httpClientFactory, IMemoryCache cache)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _dataDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "comprei-no-topo-dadosdemercado"));

        foreach (var (key, label, desc, prefix) in DatasetCatalog)
        {
            _datasets[key] = new DumpDatasetMeta(key, label, desc, prefix, false, null, null, 0, 0, 0);
        }

        HydrateFromDisk();
    }

    public static bool IsValidB3Ticker(string? ticker) =>
        !string.IsNullOrWhiteSpace(ticker) && SafeB3TickerRegex().IsMatch(ticker.Trim().ToUpperInvariant());

    public bool IsConfigured => !string.IsNullOrWhiteSpace(GetApiToken());

    public int LoadedDumpsCount
    {
        get
        {
            lock (_storeLock)
            {
                return _datasets.Values.Count(d => d.Loaded);
            }
        }
    }

    public static string? GetApiToken()
    {
        var token = Environment.GetEnvironmentVariable("DADOSDEMERCADO_API_TOKEN")?.Trim();
        return string.IsNullOrWhiteSpace(token) || token == "MY_DADOSDEMERCADO_API_TOKEN" ? null : token;
    }

    public DumpStatusSummary GetDumpStatus()
    {
        lock (_storeLock)
        {
            var list = DatasetCatalog.Select(c => _datasets[c.Key]).ToList();
            return new DumpStatusSummary(
                IsConfigured,
                list.Count(d => d.Loaded),
                list.Count,
                list.Sum(d => d.RecordCount),
                _manifestUpdatedAt,
                list);
        }
    }

    public List<ServerCorporateEvent> GetCorporateEventsForTicker(string ticker)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        return _dumpEvents.TryGetValue(clean, out var list) ? [.. list] : [];
    }

    public IReadOnlyCollection<string> GetDumpEventTickers() => [.. _dumpEvents.Keys];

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
        if (bcbRatesTask.Result is { } liveRates)
        {
            payload = payload with
            {
                Source = "bcb_public",
                ReferenceDate = liveRates.ReferenceDate,
                CurrentRates = liveRates.Rates,
                RateSources = liveRates.Sources
            };
        }
        if (bcbFocusTask.Result is { } bcbFocus)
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
        _cache.Set(macroKey, payload, TimeSpan.FromMinutes(15));
        return payload;
    }

    public async Task<TreasurySnapshotPayload> GetTreasuryAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("ddm:treasury", out TreasurySnapshotPayload? cached) && cached is not null)
            return cached;

        // Tier 2: Free Official Public Tesouro Transparente CKAN CSV (zero token required)
        var govPublic = Disabled("treasury") ? null : await FetchTesouroTransparentePublicAsync(ct);
        if (govPublic is not null)
        {
            _cache.Set("ddm:treasury:last", govPublic, TimeSpan.FromDays(2)); _cache.Set("ddm:treasury", govPublic, TimeSpan.FromMinutes(20));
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
                    _cache.Set("ddm:treasury:last", apiPayload, TimeSpan.FromDays(2)); _cache.Set("ddm:treasury", apiPayload, TimeSpan.FromMinutes(20));
                    return apiPayload;
                }
            }
        }

        if (_cache.TryGetValue("ddm:treasury:last", out TreasurySnapshotPayload? last) && last != null)
            return last with { Bonds = last.Bonds.Select(b => b with { Provenance = b.Provenance is null ? null : b.Provenance with { State = "retained" } }).ToList() };
        var fallback = BuildReferenceTreasury();
        _cache.Set("ddm:treasury", fallback, TimeSpan.FromMinutes(10));
        return fallback;
    }

    public async Task<InvestorFlowPayload> GetInvestorFlowAsync(string range, CancellationToken ct)
    {
        var cleanRange = range is "30d" or "5y" ? range : "12m";
        if (_dumpFlowSeries.Count > 0)
        {
            return FlowWindow("dump", cleanRange, _flowCollectedAt, _dumpFlowSeries);
        }

        var cacheKey = $"ddm:flow:{cleanRange}";
        if (_cache.TryGetValue(cacheKey, out InvestorFlowPayload? cached) && cached is not null)
            return cached;

        if (IsConfigured && !Disabled("flow"))
        {
            var remote = await FetchDadosApiAsync<List<JsonElement>>("/investors", ct);
            if (remote is { Count: > 0 })
            {
                var parsed = new List<InvestorFlowPoint>();
                foreach (var r in remote)
                {
                    var dt = NormalizeIsoDate(PickString(r, "date", "reference_date"));
                    if (dt is null) continue;
                    if (PickDouble(r, "foreign", "foreign_investors") is not double v0 ||
                    PickDouble(r, "institutional") is not double v1 ||
                    PickDouble(r, "individual") is not double v2 ||
                    PickDouble(r, "others") is not double v3) continue;
                    parsed.Add(new InvestorFlowPoint(dt, Math.Round(v0, 2), Math.Round(v1, 2), Math.Round(v2, 2), Math.Round(v3, 2)));
                }
                parsed.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
                if (parsed.Count > 0)
                {
                    var apiRes = FlowWindow("dadosdemercado_api", cleanRange, DateTimeOffset.UtcNow.ToString("O"), parsed);
                    _cache.Set(cacheKey + ":last", apiRes, TimeSpan.FromDays(2)); _cache.Set(cacheKey, apiRes, TimeSpan.FromMinutes(15));
                    return apiRes;
                }
            }
        }

        if (_cache.TryGetValue(cacheKey + ":last", out InvestorFlowPayload? prior) && prior != null)
            return prior with { Retained = true };
        var refFlow = FlowWindow("unavailable", cleanRange, DateTimeOffset.UtcNow.ToString("O"), []);
        _cache.Set(cacheKey, refFlow, TimeSpan.FromMinutes(10));
        return refFlow;
    }

    public async Task<CvmFinancialsPayload?> GetCvmFinancialsAsync(string rawTicker, CancellationToken ct)
    {
        var report = await ReadFinancials(rawTicker, ct);
        return report == null ? null : Publish(report, Environment.GetEnvironmentVariable("DISABLED_FUNDAMENTALS"));
    }

    private async Task<CvmFinancialsPayload?> ReadFinancials(string rawTicker, CancellationToken ct)
    {
        var ticker = rawTicker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!IsValidB3Ticker(ticker)) return null;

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

                        if (incTask.Result is { Count: > 0 })
                        {
                            var built = BuildCvmFromApi(
                                ticker,
                                PickString(match.Value, "name", "trade_name") ?? ticker,
                                cvmCode.Value,
                                incTask.Result,
                                balTask.Result,
                                cfTask.Result,
                                docsTask.Result);
                            _cache.Set(cacheKey, built, TimeSpan.FromMinutes(30));
                            return built;
                        }
                    }
                }
            }
        }

        var reference = BuildReferenceCvm(ticker);
        if (reference is not null)
            _cache.Set(cacheKey, reference, TimeSpan.FromMinutes(15));
        return reference;
    }

    public (bool Ok, string? Error, object? Result) IngestPayload(
        string fileName,
        string? requestedDatasetType,
        byte[]? rawBytes,
        List<JsonElement>? preParsedLines)
    {
        var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "dump.jsonl" : fileName);
        if (safeFileName.Length > 120) safeFileName = safeFileName[..120];

        var records = new List<JsonElement>();
        try
        {
            if (rawBytes is { Length: > 0 })
            {
                if (rawBytes.Length > MaxCompressedBytes)
                    return (false, "Arquivo excede o limite de 50 MB comprimidos.", null);

                var isZip = rawBytes.Length >= 4 && rawBytes[0] == 0x50 && rawBytes[1] == 0x4B && rawBytes[2] == 0x03 && rawBytes[3] == 0x04;
                IEnumerable<string> lines = isZip
                    ? ExtractLinesFromZip(rawBytes)
                    : Encoding.UTF8.GetString(rawBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

                foreach (var ln in lines)
                {
                    if (records.Count >= 250_000) break;
                    TryParseJsonRecord(ln, records);
                }
            }
            else if (preParsedLines is { Count: > 0 })
            {
                foreach (var item in preParsedLines.Take(200_000))
                {
                    if (item.ValueKind == JsonValueKind.String)
                        TryParseJsonRecord(item.GetString() ?? "", records);
                    else if (item.ValueKind == JsonValueKind.Object)
                        records.Add(item.Clone());
                }
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }

        if (records.Count == 0)
            return (false, "Nenhum registro JSONL/JSON válido encontrado no arquivo.", null);

        var datasetKey = !string.IsNullOrWhiteSpace(requestedDatasetType) && _datasets.ContainsKey(requestedDatasetType)
            ? requestedDatasetType
            : DetectDatasetType(safeFileName, records);

        if (datasetKey is null)
            return (false, "Não foi possível detectar o tipo de dump automaticamente. Selecione o dataset antes de enviar.", null);

        var (tickersIndexed, bytesStored) = ApplyIngestedRecords(datasetKey, safeFileName, records);
        return (true, null, new
        {
            ok = true,
            fileName = safeFileName,
            dataset = datasetKey,
            datasetType = datasetKey,
            recordCount = records.Count,
            tickersIndexed,
            bytesStored,
            status = GetDumpStatus()
        });
    }

    private static List<string> ExtractLinesFromZip(byte[] zipBytes)
    {
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxZipEntries)
            throw new InvalidOperationException($"Quantidade de entradas ZIP não permitida ({archive.Entries.Count}).");

        long totalRead = 0;
        var lines = new List<string>();
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal))
                continue;
            if (entry.Length > MaxUncompressedBytes || totalRead + entry.Length > MaxUncompressedBytes)
                throw new InvalidOperationException("Arquivo excede o limite de segurança de 150 MB descomprimidos.");

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                totalRead += Encoding.UTF8.GetByteCount(line) + 1;
                if (totalRead > MaxUncompressedBytes)
                    throw new InvalidOperationException("Limite máximo descomprimido (150 MB) atingido.");
                var trimmed = line.Trim();
                if (trimmed.Length > 0) lines.Add(trimmed);
            }
        }
        return lines;
    }

    private static void TryParseJsonRecord(string rawLine, List<JsonElement> target)
    {
        var trimmed = rawLine.Trim();
        if (trimmed.Length < 2) return;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                target.Add(doc.RootElement.Clone());
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object) target.Add(el.Clone());
                }
            }
        }
        catch
        {
            // Ignore malformed lines
        }
    }

    private static string? DetectDatasetType(string fileName, List<JsonElement> records)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("financial") || lower.Contains("statement") || lower.Contains("dre") || lower.Contains("cvm"))
            return "financial-statements-10y";
        if (lower.Contains("dividend") || lower.Contains("provento")) return "dividends-5y";
        if (lower.Contains("corporate-action") || lower.Contains("split") || lower.Contains("bonus")) return "corporate-actions-10y";
        if (lower.Contains("macro") || lower.Contains("focus")) return "macro-indicators-10y";
        if (lower.Contains("yield") || lower.Contains("ettj") || lower.Contains("curve")) return "yield-curves-10y";
        if (lower.Contains("investor") || lower.Contains("flow") || lower.Contains("fluxo")) return "investor-flow-5y";
        if (lower.Contains("ibov")) return "ibov-composition-10y";
        if (lower.Contains("quote") || lower.Contains("cotac")) return "quotes-5y";

        if (records.Count == 0) return null;
        var props = records[0].EnumerateObject().Select(p => p.Name.ToLowerInvariant()).ToHashSet();
        if (props.Contains("foreign") || props.Contains("institutional")) return "investor-flow-5y";
        if (props.Contains("pre_rate") || props.Contains("ipca_rate") || props.Contains("maturity_months")) return "yield-curves-10y";
        if (props.Contains("revenue") || props.Contains("net_income") || props.Contains("receita_liquida")) return "financial-statements-10y";
        if (props.Contains("adj_amount") || props.Contains("dividend_type") || props.Contains("payment_date")) return "dividends-5y";
        if (props.Contains("split_ratio") || props.Contains("factor") || props.Contains("action_type")) return "corporate-actions-10y";
        if (props.Contains("selic") || props.Contains("ipca")) return "macro-indicators-10y";
        if (props.Contains("weight") && props.Contains("ticker")) return "ibov-composition-10y";
        if (props.Contains("close") && props.Contains("ticker")) return "quotes-5y";
        return null;
    }

    private (int TickersIndexed, long BytesStored) ApplyIngestedRecords(string datasetKey, string fileName, List<JsonElement> records)
    {
        var nowIso = DateTimeOffset.UtcNow.ToString("O");
        int tickersIndexed = 0;
        long bytesStored = 0;

        if (datasetKey == "financial-statements-10y")
        {
            var grouped = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in records)
            {
                var tk = (PickString(r, "ticker", "symbol", "codigo") ?? "").ToUpperInvariant().Replace(".SA", "");
                if (!IsValidB3Ticker(tk)) continue;
                if (!grouped.TryGetValue(tk, out var list)) grouped[tk] = list = [];
                list.Add(r);
            }
            foreach (var (tk, rows) in grouped)
            {
                var cfs = new Dictionary<int, CvmCashFlowRow>();
                var companyName = tk;
                int? cvmCode = null;

                foreach (var r in rows)
                {
                    companyName = PickString(r, "company_name", "company", "name", "razao_social") ?? companyName;
                    var cvm = PickDouble(r, "cvm_code", "cd_cvm");
                    if (cvm.HasValue) cvmCode = (int)Math.Round(cvm.Value);
                    var dateStr = PickString(r, "reference_date", "period_end", "date") ?? "";
                    var yr = (int)(PickDouble(r, "year", "ano") ?? (dateStr.Length >= 4 && int.TryParse(dateStr[..4], out var parsedYr) ? parsedYr : 0));
                    if (yr < 2005 || yr > 2035) continue;

                    var op = PickDouble(r, "operating_cash_flow", "fco");
                    if (op.HasValue)
                    {
                        var opBn = ToBillions(op);
                        var invBn = ToBillions(PickDouble(r, "investing_cash_flow", "fci"));
                        var finBn = ToBillions(PickDouble(r, "financing_cash_flow", "fcf_fin"));
                        cfs[yr] = new CvmCashFlowRow(yr, opBn, invBn, finBn, Math.Round(opBn + invBn, 3));
                    }
                }
                _dumpFinancials[tk] = Annual(new CvmFinancialsPayload(tk, companyName, cvmCode, "dump", nowIso,
                    MissingRatios, [], [], cfs.Values.OrderBy(x => x.Year).TakeLast(10).ToList(), []), rows, rows);
            }
            tickersIndexed = _dumpFinancials.Count;
            bytesStored = PersistSnapshot("financials.json", _dumpFinancials);
        }
        else if (datasetKey is "dividends-5y" or "corporate-actions-10y")
        {
            foreach (var r in records)
            {
                var tk = (PickString(r, "ticker", "symbol", "codigo") ?? "").ToUpperInvariant().Replace(".SA", "");
                var exDate = NormalizeIsoDate(PickString(r, "ex_date", "record_date", "approval_date", "date", "data_com"));
                if (!IsValidB3Ticker(tk) || exDate is null) continue;
                var list = _dumpEvents.GetOrAdd(tk, _ => []);
                lock (list)
                {
                    if (datasetKey == "dividends-5y")
                    {
                        var amt = PickDouble(r, "adj_amount", "amount", "value", "valor");
                        if (!amt.HasValue || amt.Value <= 0) continue;
                        var rawType = (PickString(r, "type", "dividend_type", "kind") ?? "dividend").ToLowerInvariant();
                        var kind = rawType.Contains("jcp") || rawType.Contains("juros") ? "jcp" : "dividend";
                        var id = $"ddm-{tk}-{kind}-{exDate}-{amt.Value:F4}";
                        if (list.All(e => e.Id != id))
                        {
                            list.Add(new ServerCorporateEvent(id, tk, kind, exDate, NormalizeIsoDate(PickString(r, "payment_date", "pay_date")), Math.Round(amt.Value, 6), null, null, null, "BRL", "dadosdemercado", kind == "jcp" ? "JCP (B3 Oficial)" : "Dividendo / Rendimento (B3 Oficial)"));
                        }
                    }
                    else
                    {
                        var rawType = (PickString(r, "type", "action_type", "kind") ?? "split").ToLowerInvariant();
                        var kind = rawType.Contains("bon") ? "bonus" : "split";
                        var num = PickDouble(r, "numerator", "factor", "ratio") ?? 2;
                        var den = PickDouble(r, "denominator") ?? 1;
                        var ratio = PickString(r, "split_ratio", "ratio_label") ?? $"{num}:{den}";
                        var id = $"ddm-{tk}-{kind}-{exDate}-{ratio}";
                        if (list.All(e => e.Id != id))
                        {
                            list.Add(new ServerCorporateEvent(id, tk, kind, exDate, null, null, num, den, ratio, "BRL", "dadosdemercado", kind == "bonus" ? $"Bonificação {ratio} (B3)" : $"Desdobramento {ratio} (B3)"));
                        }
                    }
                    list.Sort((a, b) => string.CompareOrdinal(b.ExDate, a.ExDate));
                }
            }
            tickersIndexed = _dumpEvents.Count;
            bytesStored = PersistSnapshot("events.json", _dumpEvents);
        }
        else if (datasetKey == "investor-flow-5y")
        {
            var parsed = new List<InvestorFlowPoint>();
            foreach (var r in records)
            {
                var dt = NormalizeIsoDate(PickString(r, "date", "data", "reference_date"));
                if (dt is null) continue;
                if (PickDouble(r, "foreign", "estrangeiro", "foreign_mn") is not double v0 ||
                    PickDouble(r, "institutional", "institucional", "institutional_mn") is not double v1 ||
                    PickDouble(r, "individual", "pessoa_fisica", "pf", "individual_mn") is not double v2 ||
                    PickDouble(r, "others", "outros", "others_mn") is not double v3) continue;
                parsed.Add(new InvestorFlowPoint(dt, Math.Round(v0, 2), Math.Round(v1, 2), Math.Round(v2, 2), Math.Round(v3, 2)));
            }
            parsed.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
            _flowCollectedAt = nowIso; _dumpFlowSeries = parsed.TakeLast(2520).ToList();
            tickersIndexed = _dumpFlowSeries.Count;
            bytesStored = PersistSnapshot("investor-flow.json", _dumpFlowSeries);
        }
        else if (datasetKey is "macro-indicators-10y" or "yield-curves-10y")
        {
            var current = _dumpMacro ?? EmptyMacro();
            var sources = new Dictionary<string, Observation>(current.RateSources ?? []);
            var rates = current.CurrentRates;
            var curves = current.YieldCurves;
            if (datasetKey == "yield-curves-10y")
            {
                var pts = new List<YieldCurvePoint>();
                foreach (var r in records.TakeLast(24))
                {
                    var m = PickDouble(r, "maturity_months", "months", "du");
                    var pre = PickDouble(r, "pre_rate", "ettj_pre", "taxa_pre");
                    var ipca = PickDouble(r, "ipca_rate", "ettj_ipca", "taxa_ipca");
                    if (!m.HasValue || (!pre.HasValue && !ipca.HasValue)) continue;
                    var months = m.Value > 600 ? (int)Math.Round(m.Value / 21d) : (int)Math.Round(m.Value);
                    if (pre == null || ipca == null || ipca <= -100) continue;
                    var pVal = pre.Value;
                    var iVal = ipca.Value;
                    var implied = Math.Round((((1 + pVal / 100d) / (1 + iVal / 100d)) - 1) * 100d, 2);
                    var label = months >= 12 ? $"{(months / 12d).ToString(months % 12 == 0 ? "0" : "0.0", CultureInfo.InvariantCulture)}a" : $"{months}m";
                    pts.Add(new YieldCurvePoint(months, label, Math.Round(pVal, 2), Math.Round(iVal, 2), implied) { Provenance = RateStamp("dump", "daily", PickString(r, "date", "reference_date"), nowIso, PickString(r, "revision")) });
                }
                if (pts.Count > 0) curves = pts.OrderBy(p => p.MaturityMonths).Take(12).ToList();
            }
            else
            {
                foreach (var r in records.TakeLast(120))
                {
                    double? Field(string key, double? value, double? old)
                    {
                        if (!value.HasValue) return old;
                        var stamp = RateStamp("dump", key == "ipca12mPct" ? "monthly" : "daily", PickString(r, "date", "reference_date"), nowIso, PickString(r, "revision"));
                        if (sources.TryGetValue(key, out var prior) && string.CompareOrdinal(prior.ReferenceDate, stamp.ReferenceDate) > 0) return old;
                        sources[key] = stamp;
                        return value;
                    }
                    rates = new(Field("selicPct", PickDouble(r, "selic"), rates.SelicPct), Field("cdiPct", PickDouble(r, "cdi"), rates.CdiPct),
                        Field("ipca12mPct", PickDouble(r, "ipca_12m", "ipca"), rates.Ipca12mPct), Field("usdBrl", PickDouble(r, "usd_brl", "ptax", "cambio"), rates.UsdBrl));
                }
            }
            _dumpMacro = current with { Source = "dump", UpdatedAt = nowIso, CurrentRates = rates, YieldCurves = curves, RateSources = sources };
            _cache.Remove($"ddm:macro:{Disabled("rates")}:{Disabled("focus")}:{Disabled("curve")}");
            tickersIndexed = curves.Count;
            bytesStored = PersistSnapshot("macro.json", _dumpMacro);
        }
        else
        {
            tickersIndexed = records.Count;
        }

        lock (_storeLock)
        {
            var prev = _datasets[datasetKey];
            _datasets[datasetKey] = prev with
            {
                Loaded = true,
                FileName = fileName,
                IngestedAt = nowIso,
                RecordCount = records.Count,
                TickersIndexed = tickersIndexed,
                BytesStored = bytesStored
            };
            _manifestUpdatedAt = nowIso;
            PersistSnapshot("manifest.json", _datasets);
        }

        return (tickersIndexed, bytesStored);
    }

    private long PersistSnapshot(string fileName, object data)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            var safePath = Path.GetFullPath(Path.Combine(_dataDir, Path.GetFileName(fileName)));
            if (!safePath.StartsWith(_dataDir, StringComparison.Ordinal)) return 0;
            var json = JsonSerializer.Serialize(data, JsonOpts);
            File.WriteAllText(safePath, json, Encoding.UTF8);
            return Encoding.UTF8.GetByteCount(json);
        }
        catch
        {
            return 0;
        }
    }

    private void HydrateFromDisk()
    {
        try
        {
            var manifestPath = Path.Combine(_dataDir, "manifest.json");
            if (File.Exists(manifestPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, DumpDatasetMeta>>(File.ReadAllText(manifestPath), JsonOpts);
                if (loaded is not null)
                {
                    foreach (var kv in loaded)
                    {
                        if (_datasets.ContainsKey(kv.Key)) _datasets[kv.Key] = kv.Value;
                    }
                }
            }
            var finPath = Path.Combine(_dataDir, "financials.json");
            if (File.Exists(finPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, CvmFinancialsPayload>>(File.ReadAllText(finPath), JsonOpts);
                if (loaded is not null)
                    foreach (var kv in loaded) _dumpFinancials[kv.Key] = kv.Value;
            }
            var evPath = Path.Combine(_dataDir, "events.json");
            if (File.Exists(evPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<ServerCorporateEvent>>>(File.ReadAllText(evPath), JsonOpts);
                if (loaded is not null)
                    foreach (var kv in loaded) _dumpEvents[kv.Key] = kv.Value;
            }
            var macroPath = Path.Combine(_dataDir, "macro.json");
            if (File.Exists(macroPath))
                _dumpMacro = JsonSerializer.Deserialize<MacroSnapshotPayload>(File.ReadAllText(macroPath), JsonOpts);

            var flowPath = Path.Combine(_dataDir, "investor-flow.json");
            if (File.Exists(flowPath))
                _dumpFlowSeries = JsonSerializer.Deserialize<List<InvestorFlowPoint>>(File.ReadAllText(flowPath), JsonOpts) ?? [];
        }
        catch
        {
            // Ignore cold-start read issues
        }
    }

    private async Task<T?> FetchDadosApiAsync<T>(string path, CancellationToken ct)
    {
        var token = GetApiToken();
        if (string.IsNullOrWhiteSpace(token)) return default;
        try
        {
            var client = _httpClientFactory.CreateClient("DadosDeMercadoUpstream");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{DadosApiBase}{path}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return default;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct);
        }
        catch
        {
            return default;
        }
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

        if (tSelic.Result is null && tCdi.Result is null && tIpca.Result is null && tPtax.Result is null)
            return null;

        var now = DateTimeOffset.UtcNow.ToString("O");
        var stamps = new Dictionary<string, Observation>();
        double? Read(string name, int code, (double Value, string Date)? sample, int digits = 2)
        {
            stamps[name] = RateStamp($"sgs:{code}", code == 13522 ? "monthly" : "daily", sample?.Date, now);
            return sample.HasValue ? Math.Round(sample.Value.Value, digits) : null;
        }
        var rates = new MacroCurrentRates(Read("selicPct", 432, tSelic.Result), Read("cdiPct", 4389, tCdi.Result),
            Read("ipca12mPct", 13522, tIpca.Result), Read("usdBrl", 1, tPtax.Result, 4));
        var res = new BcbRatesResult(rates, stamps.Values.Max(s => s.ReferenceDate) ?? "", stamps);
        _cache.Set("bcb:sgs_rates", res, TimeSpan.FromMinutes(30));
        return res;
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
            _cache.Set("gov:tesouro_transparente", payload, TimeSpan.FromMinutes(30));
            return payload;
        }
        catch
        {
            return null;
        }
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
            .Select(g => new InvestorFlowPoint(
                g.Key,
                Math.Round(g.Sum(x => x.ForeignMn), 1),
                Math.Round(g.Sum(x => x.InstitutionalMn), 1),
                Math.Round(g.Sum(x => x.IndividualMn), 1),
                Math.Round(g.Sum(x => x.OthersMn), 1)))
            .ToList();

    private static InvestorFlowTotals SumFlow(List<InvestorFlowPoint> pts) => new(
        Math.Round(pts.Sum(p => p.ForeignMn), 1),
        Math.Round(pts.Sum(p => p.InstitutionalMn), 1),
        Math.Round(pts.Sum(p => p.IndividualMn), 1),
        Math.Round(pts.Sum(p => p.OthersMn), 1));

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
        new MacroCurrentRates(null, null, null, null), [], [], []) { RateSources = new() };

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

