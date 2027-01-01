using CompreiNoTopo.Infrastructure.Caching;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market;

/// <summary>
/// Official, free B3 data sources: COTAHIST monthly closes (positional file) and public
/// cash-dividend endpoints for listed companies and FIIs.
/// Network access is best-effort: every public fetch degrades gracefully to an empty result.
/// </summary>
public sealed partial class B3OfficialMarketDataService(
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    ILogger<B3OfficialMarketDataService>? logger = null)
{
    private const string CotahistAnnualUrl = "https://bvmf.bmfbovespa.com.br/InstDados/SerHist/COTAHIST_A{0}.ZIP";
    private const string CompanySupplementUrl =
        "https://sistemaswebb3-listados.b3.com.br/listedCompaniesProxy/CompanyCall/GetListedSupplementCompany/{0}";
    private const string FundSupplementUrl =
        "https://sistemaswebb3-listados.b3.com.br/fundsProxy/fundsCall/GetListedSupplementFunds/{0}";

    // BDI codes accepted: 02 standard lot, 12 FIIs, 14 certificates/ETFs, 78 options excluded, 96 fractional excluded
    private static readonly HashSet<string> AcceptedBdiCodes = new(StringComparer.Ordinal) { "02", "12", "14" };

    [GeneratedRegex(@"^([A-Z][A-Z0-9]{3})([0-9]{1,2})$", RegexOptions.Compiled)]
    private static partial Regex B3TickerRegex();

    public static bool IsFiiTicker(string ticker) =>
        CorporateDividendCanonicalizer.LooksLikeListedFiiTicker(ticker) &&
        B3TickerRegex().IsMatch(ticker.Trim().ToUpperInvariant());

    public static string? ExtractIssuerRadical(string ticker)
    {
        var m = B3TickerRegex().Match(ticker.Trim().ToUpperInvariant());
        return m.Success ? m.Groups[1].Value : null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // StreamReader uses Latin-1 as a byte-preserving view. B3 also emits UTF-8 in
    // NOMRES (columns 28..39). Only that field may explain any excess bytes.
    internal static string NormalizeRecord(string line)
    {
        if (line.Length == 245) return line;
        if (line.Length is < 246 or > 257 || !line.StartsWith("01", StringComparison.Ordinal))
            throw new InvalidDataException("Largura inválida.");

        const int nameStart = 27, suffixLength = 245 - 39;
        var encoded = line[nameStart..^suffixLength];
        string name;
        try
        {
            name = StrictUtf8.GetString(Encoding.Latin1.GetBytes(encoded));
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Codificação do nome inválida.");
        }
        if (name.Length != 12 || name.Any(c => char.IsControl(c) || c > 255))
            throw new InvalidDataException("Nome fora do layout.");
        return string.Concat(line.AsSpan(0, nameStart), name, line.AsSpan(^suffixLength));
    }

    internal sealed class VerifiedArchive(TextReader input, int year, CancellationToken ct) : TextReader
    {
        private long details;
        private bool closed;
        private string? stamp;
        private readonly HashSet<int> months = [];
        private readonly DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);

        public override string? ReadLine()
        {
            ct.ThrowIfCancellationRequested();
            var line = input.ReadLine();
            if (line == null)
            {
                if (!closed) throw new InvalidDataException("Arquivo sem trailer.");
                return null;
            }
            if (closed) throw new InvalidDataException("Registros após o trailer.");
            line = NormalizeRecord(line);
            if (stamp is null)
            {
                if (!line.StartsWith($"00COTAHIST.{year}BOVESPA ", StringComparison.Ordinal) ||
                    !DateOnly.TryParseExact(line.AsSpan(23, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _))
                    throw new InvalidDataException("Cabeçalho inválido.");
                stamp = line[2..31];
                return line;
            }
            if (line.StartsWith("99", StringComparison.Ordinal))
            {
                // B3 layout §3.3 and A2015 include both envelope records.
                // A2025 and A2026 report exactly the number of 01 records instead.
                if (!line.AsSpan(2, 29).SequenceEqual(stamp) || details == 0 ||
                    !long.TryParse(line.AsSpan(31, 11), NumberStyles.None, CultureInfo.InvariantCulture, out var total) ||
                    (total != details && total != details + 2))
                    throw new InvalidDataException("Identificação ou total do trailer inválido.");
                if (Enumerable.Range(1, year < today.Year ? 12 : today.Month - 1).Any(m => !months.Contains(m)))
                    throw new InvalidDataException("Cobertura anual incompleta.");
                closed = true;
                return line;
            }
            if (!line.StartsWith("01", StringComparison.Ordinal) ||
                !DateOnly.TryParseExact(line.AsSpan(2, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                day.Year != year || day > today ||
                !long.TryParse(line.AsSpan(108, 13), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException("Observação inválida.");
            details++;
            months.Add(day.Month);
            return line;
        }
    }

    // ------------------------------------------------------------------ COTAHIST

    /// <summary>
    /// Streams the official COTAHIST positional layout (245 chars/line, TIPREG "01") keeping the close of the
    /// last trading day of each month per ticker. Returns ticker -> ("yyyy-MM" -> close).
    /// </summary>
    public static Dictionary<string, Dictionary<string, double>> ParseCotahistStream(
        TextReader reader,
        IReadOnlySet<string>? filterTickers = null)
    {
        var lastByTickerMonth = new Dictionary<string, Dictionary<string, (string Day, double Close)>>(StringComparer.OrdinalIgnoreCase);

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length < 121 || line[0] != '0' || line[1] != '1') continue;

            var bdi = line.Substring(10, 2);
            // Depositary receipts: require spot market, BRL, unit factor and BDR ISIN.
            if (bdi == "34")
            {
                if (line.Length < 242 || !line.AsSpan(24, 3).SequenceEqual("010") ||
                    !line.AsSpan(52, 4).Trim().SequenceEqual("R$") ||
                    !line.AsSpan(210, 7).SequenceEqual("0000001") ||
                    !line.AsSpan(230, 2).SequenceEqual("BR") ||
                    !line.AsSpan(236, 3).SequenceEqual("BDR")) continue;
            }
            else if (!AcceptedBdiCodes.Contains(bdi)) continue;

            var ticker = line.Substring(12, 12).Trim().ToUpperInvariant();
            if (ticker.Length == 0) continue;
            if (filterTickers is not null && !filterTickers.Contains(ticker)) continue;

            var day = line.Substring(2, 8); // yyyyMMdd
            if (!long.TryParse(line.AsSpan(108, 13), NumberStyles.None, CultureInfo.InvariantCulture, out var rawClose) || rawClose <= 0)
                continue;

            var close = rawClose / 100.0;
            var ym = $"{day[..4]}-{day.Substring(4, 2)}";

            if (!lastByTickerMonth.TryGetValue(ticker, out var months))
            {
                months = new Dictionary<string, (string Day, double Close)>(StringComparer.Ordinal);
                lastByTickerMonth[ticker] = months;
            }

            if (!months.TryGetValue(ym, out var existing) || string.CompareOrdinal(day, existing.Day) >= 0)
            {
                months[ym] = (day, close);
            }
        }

        return lastByTickerMonth.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.ToDictionary(m => m.Key, m => Math.Round(m.Value.Close, 4), StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Downloads `COTAHIST_A{year}.ZIP` to a temp file and streams it (low memory).</summary>
    /// Any failure is an empty year, except the 404 of a file that is not there, which only the caller can judge.
    public async Task<Dictionary<string, Dictionary<string, double>>> FetchCotahistYearAsync(
        int year,
        IReadOnlySet<string>? filterTickers,
        CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cotahist_{year}_{Guid.NewGuid():N}.zip");
        try
        {
            var client = httpClientFactory.CreateClient("B3OfficialUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(5));

            using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(CultureInfo.InvariantCulture, CotahistAnnualUrl, year));
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            resp.EnsureSuccessStatusCode();

            await using (var fs = File.Create(tmp))
            {
                await resp.Content.CopyToAsync(fs, cts.Token);
            }

            using var zip = ZipFile.OpenRead(tmp);
            var entry = zip.Entries.FirstOrDefault(e => e.Name.StartsWith("COTAHIST", StringComparison.OrdinalIgnoreCase));
            if (entry is null) throw new InvalidDataException("Entrada anual ausente.");

            await using var es = entry.Open();
            using var reader = new StreamReader(es, Encoding.Latin1);
            return ParseCotahistStream(new VerifiedArchive(reader, year, cts.Token), filterTickers);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("COTAHIST {Year} rejeitado. {Reason}", year,
                ex is InvalidDataException ? ex.Message : ex.GetType().Name);
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound }) throw;
            return new(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
        }
    }

    // ------------------------------------------------------------------ DIVIDENDS (parsers)

    /// <summary>Parses `cashDividends` of FII supplement payloads (rate, lastDatePrior, paymentDate, label).</summary>
    public static List<ServerCorporateEvent> ParseFundDividendsJson(string ticker, string json) =>
        ParseFundDividends(ticker, EnumerateRoots(json));

    private static List<ServerCorporateEvent> ParseFundDividends(string ticker, IEnumerable<JsonElement> roots)
    {
        var clean = ticker.Trim().ToUpperInvariant();
        var events = new List<ServerCorporateEvent>();
        foreach (var root in roots)
        {
            if (!root.TryGetProperty("cashDividends", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in arr.EnumerateArray())
            {
                // Subscription receipts can share the fund radical and dates but not the holding.
                var isin = ReadString(item, "isinCode") ?? ReadString(item, "assetIssued");
                if (!string.IsNullOrWhiteSpace(isin) && clean.EndsWith("11", StringComparison.Ordinal) &&
                    !isin.StartsWith("BR" + clean[..^2] + "CTF", StringComparison.OrdinalIgnoreCase)) continue;
                var amount = ReadDecimal(item, "rate") ?? ReadDecimal(item, "valueCash");
                var exDate = ReadDate(item, "lastDatePrior") ?? ReadDate(item, "lastDatePriorEx");
                if (amount is not > 0 || exDate is null) continue;

                var payDate = ReadDate(item, "paymentDate");
                var label = ReadString(item, "label") ?? ReadString(item, "relatedTo") ?? "Rendimento";
                if (!label.Contains("AMORT", StringComparison.OrdinalIgnoreCase)) events.Add(BuildEvent(clean, "dividend", exDate, payDate, amount.Value, label));
            }
        }
        return Deduplicate(events);
    }

    /// <summary>
    /// Parses `cashDividends` of listed-company supplement payloads, keeping only share classes compatible with
    /// the requested ticker (e.g. PETR4 -> PN) when the payload exposes `typeStock`.
    /// </summary>
    public static List<ServerCorporateEvent> ParseCompanyDividendsJson(string ticker, string json) =>
        ParseCompanyDividends(ticker, EnumerateRoots(json));

    private static List<ServerCorporateEvent> ParseCompanyDividends(string ticker, IEnumerable<JsonElement> roots)
    {
        var clean = ticker.Trim().ToUpperInvariant();
        var suffix = B3TickerRegex().Match(clean) is { Success: true } m ? m.Groups[2].Value : string.Empty;
        var events = new List<ServerCorporateEvent>();

        foreach (var root in roots)
        {
            if (!root.TryGetProperty("cashDividends", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in arr.EnumerateArray())
            {
                var typeStock = ReadString(item, "typeStock");
                if (!string.IsNullOrWhiteSpace(typeStock))
                {
                    if (!ShareClassMatches(typeStock, suffix)) continue;
                }
                else if (!IsinMatchesShareClass(ReadString(item, "isinCode") ?? ReadString(item, "assetIssued"), suffix))
                {
                    continue;
                }

                var amount = ReadDecimal(item, "valueCash") ?? ReadDecimal(item, "rate");
                var exDate = ReadDate(item, "lastDatePriorEx") ?? ReadDate(item, "lastDatePrior");
                if (amount is not > 0 || exDate is null) continue;

                var action = (ReadString(item, "corporateAction") ?? ReadString(item, "label") ?? "DIVIDENDO").ToUpperInvariant();
                var isJcp = action.Contains("JCP") || action.Contains("JRS") || action.Contains("JUROS");
                var payDate = ReadDate(item, "paymentDate");
                events.Add(BuildEvent(clean, isJcp ? "jcp" : "dividend", exDate, payDate, amount.Value, isJcp ? "JCP" : action == "RENDIMENTO" ? "Rendimento" : "Dividendo"));
            }
        }
        return Deduplicate(events);
    }

    private static bool ShareClassMatches(string typeStock, string numericSuffix)
    {
        var t = typeStock.Trim().ToUpperInvariant();
        return numericSuffix switch
        {
            "3" => t.StartsWith("ON", StringComparison.Ordinal),
            "4" => t == "PN",
            "5" => t == "PNA",
            "6" => t == "PNB",
            "7" => t == "PNC",
            "8" => t == "PND",
            "11" => t.StartsWith("UNT", StringComparison.Ordinal) || t.Contains("UNIT", StringComparison.Ordinal),
            _ => true
        };
    }

    /// <summary>
    /// Live B3 company supplements omit `typeStock` and identify the share class in the ISIN
    /// (`NOR` ordinary, `NPR` preferred). Unknown ISINs stay eligible.
    /// </summary>
    private static bool IsinMatchesShareClass(string? isin, string numericSuffix)
    {
        if (string.IsNullOrWhiteSpace(isin)) return true;
        var token = isin.Trim().ToUpperInvariant();
        // A deposit certificate for a unit (e.g. BRKLBNCDAM18) is not its PN component.
        if (token.Length == 12 && token.AsSpan(6, 4).SequenceEqual("CDAM")) return numericSuffix == "11";
        var hasClassToken = token.Contains("NOR", StringComparison.Ordinal)
            || token.Contains("NPR", StringComparison.Ordinal)
            || token.Contains("NPA", StringComparison.Ordinal)
            || token.Contains("NPB", StringComparison.Ordinal)
            || token.Contains("UNT", StringComparison.Ordinal);
        if (!hasClassToken) return true;

        return numericSuffix switch
        {
            "3" => token.Contains("NOR", StringComparison.Ordinal),
            "4" => token.Contains("NPR", StringComparison.Ordinal),
            "5" => token.Contains("NPA", StringComparison.Ordinal),
            "6" => token.Contains("NPB", StringComparison.Ordinal),
            "11" => token.Contains("UNT", StringComparison.Ordinal),
            _ => true
        };
    }

    private static ServerCorporateEvent BuildEvent(
        string ticker,
        string kind,
        string exDate,
        string? payDate,
        double amount,
        string label) =>
        new(
            Id: $"{ticker}_{kind}_{exDate}_{payDate ?? "na"}_{amount.ToString("R", CultureInfo.InvariantCulture)}",
            Ticker: ticker,
            Kind: kind,
            ExDate: exDate,
            PaymentDate: payDate,
            AmountPerShare: amount,
            Numerator: null,
            Denominator: null,
            SplitRatio: null,
            Currency: "BRL",
            Source: "b3",
            Label: label, RecordDate: DateOnly.ParseExact(exDate, "yyyy-MM-dd", CultureInfo.InvariantCulture));

    private static List<ServerCorporateEvent> Deduplicate(List<ServerCorporateEvent> events) =>
        events
            .GroupBy(e => (e.Kind, e.ExDate, e.PaymentDate, e.AmountPerShare))
            .Select(g => g.First())
            .OrderBy(e => e.ExDate, StringComparer.Ordinal)
            .ToList();

    private static IEnumerable<JsonElement> EnumerateRoots(string json, bool quoted = false)
    {
        if (string.IsNullOrWhiteSpace(json)) yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch { yield break; }

        using (doc)
        {
            var root = doc.RootElement;
            // The public supplement endpoints often return a JSON string whose content is the real payload.
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString();
                if (!quoted && !string.IsNullOrWhiteSpace(inner))
                {
                    foreach (var nested in EnumerateRoots(inner, quoted: true))
                    {
                        yield return nested;
                    }
                }
                yield break;
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                if (root.EnumerateArray().Any(el => el.ValueKind != JsonValueKind.Object)) yield break;
                foreach (var el in root.EnumerateArray()) yield return el.Clone();
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                yield return root.Clone();
            }
        }
    }

    private static string? ReadString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? ReadDecimal(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind != JsonValueKind.String) return null;
        var raw = v.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.Contains(',')) raw = raw.Replace(".", "").Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static string? ReadDate(JsonElement el, string name)
    {
        var raw = ReadString(el, name)?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        if (DateOnly.TryParseExact(raw, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var br))
            return br.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (raw.Length >= 10 && DateOnly.TryParseExact(raw[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
            return iso.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }

    // ------------------------------------------------------------------ DIVIDENDS (fetch)

    public async Task<List<ServerCorporateEvent>> FetchOfficialDividendsAsync(
        string ticker,
        CancellationToken ct,
        TimeSpan? timeout = null) => (await ReadOfficialDividendsAsync(ticker, ct, timeout)).Events;

    /// Answered is null when the events come from an answer already kept: nothing was asked now.
    internal async Task<(List<ServerCorporateEvent> Events, bool? Answered)> ReadOfficialDividendsAsync(
        string ticker,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var clean = ticker.Trim().ToUpperInvariant();
        var cacheKey = $"b3div:{clean}";
        if (cache.TryGetValue(cacheKey, out List<ServerCorporateEvent>? cached) && cached is not null) return (cached, null);

        var probe = await ProbeOfficialDividendsAsync(clean, ct, timeout);
        var events = probe.Events.ToList();
        if (probe.Status == "ok") cache.Store(cacheKey, events, TimeSpan.FromHours(6));
        return (events, probe.Status switch { "ok" or "empty" => true, "not_applicable" => null, _ => false });
    }

    // Only the requested issuer's explicit empty array means no cash in this window.
    // Never convert a parse failure, a class mismatch or a foreign issuer into that result.
    private static bool ValidSupplement(JsonElement root, string radical, out bool empty)
    {
        empty = false;
        if (!root.TryGetProperty("cashDividends", out var cash) || cash.ValueKind != JsonValueKind.Array)
            return false;

        var code = ReadString(root, "code")?.Trim();
        var identified = string.Equals(code, radical, StringComparison.OrdinalIgnoreCase);
        if (!identified && root.TryGetProperty("code", out _)) return false;
        if (cash.GetArrayLength() == 0)
        {
            empty = identified;
            return identified;
        }

        foreach (var item in cash.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            var isin = ReadString(item, "isinCode") ?? ReadString(item, "assetIssued");
            if (string.IsNullOrWhiteSpace(isin))
            {
                if (!identified) return false;
            }
            else if (!isin.Trim().StartsWith("BR" + radical, StringComparison.OrdinalIgnoreCase)) return false;
            var amount = ReadDecimal(item, "rate") ?? ReadDecimal(item, "valueCash");
            if (amount is not > 0 || !double.IsFinite(amount.Value) ||
                (ReadDate(item, "lastDatePrior") ?? ReadDate(item, "lastDatePriorEx")) is null)
                return false;
        }
        return true;
    }

    public async Task<DividendSourceProbeResult> ProbeOfficialDividendsAsync(
        string ticker,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var started = DateTimeOffset.UtcNow;
        var clean = ticker.Trim().ToUpperInvariant();
        var radical = ExtractIssuerRadical(clean);
        if (radical is null)
        {
            return BuildProbe("b3", "not_applicable", started, [], "Ticker sem radical B3.");
        }

        try
        {
            var isFii = IsFiiTicker(clean);
            var payload = isFii
                ? JsonSerializer.Serialize(new { identifierFund = radical, typeFund = 7, cnpj = "" })
                : JsonSerializer.Serialize(new { issuingCompany = radical, language = "pt-br" });
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
            var url = string.Format(CultureInfo.InvariantCulture, isFii ? FundSupplementUrl : CompanySupplementUrl, b64);

            var client = httpClientFactory.CreateClient("B3OfficialUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120 Safari/537.36");
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await client.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return BuildProbe("b3", "http_error", started, [], $"HTTP {(int)resp.StatusCode}");
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            var roots = EnumerateRoots(json).Take(2).ToArray();
            if (roots.Length != 1 || !ValidSupplement(roots[0], radical, out var empty))
                return BuildProbe("b3", "error", started, [], "Suplemento inválido ou emissor divergente.");
            if (empty)
                return BuildProbe("b3", "empty", started, [], null);

            var events = isFii ? ParseFundDividends(clean, roots) : ParseCompanyDividends(clean, roots);
            return events.Count == 0
                ? BuildProbe("b3", "error", started, [], "Nenhum evento compatível no suplemento preenchido.")
                : BuildProbe("b3", "ok", started, events, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return BuildProbe("b3", "timeout", started, [], "Timeout ao ler a B3.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning("Falha na consulta de proventos da B3. {Reason}", ex.GetType().Name);
            return BuildProbe("b3", "error", started, [], "Falha na consulta à B3.");
        }
    }

    public static DividendSourceProbeResult BuildProbe(
        string source,
        string status,
        DateTimeOffset started,
        IReadOnlyList<ServerCorporateEvent> events,
        string? error,
        bool applicable = true,
        string? note = null)
    {
        var cash = events.Where(e =>
            e.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
            e.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase)).ToList();
        var withPay = cash.Count(e => !string.IsNullOrWhiteSpace(e.PaymentDate));
        var coverage = cash.Count == 0 ? 0d : Math.Round(100d * withPay / cash.Count, 1);
        var dates = events.Select(e => e.ExDate).Where(d => d.Length >= 10).OrderBy(d => d, StringComparer.Ordinal).ToList();
        return new DividendSourceProbeResult(
            Source: source,
            Status: status,
            ElapsedMs: (int)Math.Max(0, (DateTimeOffset.UtcNow - started).TotalMilliseconds),
            EventCount: events.Count,
            PaymentDateCoveragePct: coverage,
            FirstExDate: dates.FirstOrDefault(),
            LastExDate: dates.LastOrDefault(),
            Error: error,
            Events: events,
            Applicable: applicable,
            Note: note);
    }
}
