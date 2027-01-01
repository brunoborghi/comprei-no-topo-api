using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Infrastructure.Market;

/// <summary>
/// Free, official CVM Dados Abertos FII monthly report parser (`inf_mensal_fii_{year}.zip`).
/// Maps CNPJ -> Ticker via Codigo_ISIN (`BR{4-letter-radical}CTF...` -> `{RADICAL}11`) and
/// extracts monthly dividend per share from `Rendimentos_Distribuir / Cotas_Emitidas`
/// (fallback `Valor_Patrimonial_Cotas * Percentual_Dividend_Yield_Mes`).
/// Zero WAF blocking and ~2 MB/year.
/// </summary>
public sealed partial class CvmFiiDividendsService(IHttpClientFactory httpClientFactory)
{
    private const string CvmInfMensalUrl = "https://dados.cvm.gov.br/dados/FII/DOC/INF_MENSAL/DADOS/inf_mensal_fii_{0}.zip";

    [GeneratedRegex(@"^BR([A-Z0-9]{4})CTF", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FiiIsinRegex();

    public Task<Dictionary<string, List<ServerCorporateEvent>>> FetchYearFiiDividendsAsync(
        int year,
        IReadOnlySet<string>? filterTickers,
        CancellationToken ct) =>
        FetchYearFiiDividendsAsync(year, filterTickers, ct, throwOnError: false);

    public async Task<Dictionary<string, List<ServerCorporateEvent>>> FetchYearFiiDividendsAsync(
        int year,
        IReadOnlySet<string>? filterTickers,
        CancellationToken ct,
        bool throwOnError)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cvm_fii_{year}_{Guid.NewGuid():N}.zip");
        try
        {
            var client = httpClientFactory.CreateClient("B3OfficialUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(2));

            var url = string.Format(CultureInfo.InvariantCulture, CvmInfMensalUrl, year);
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if (throwOnError)
                {
                    throw new HttpRequestException($"CVM HTTP {(int)resp.StatusCode} para {year}.", null, resp.StatusCode);
                }

                return new(StringComparer.OrdinalIgnoreCase);
            }

            await using (var fs = File.Create(tmp))
            {
                await resp.Content.CopyToAsync(fs, cts.Token);
            }

            using var zip = ZipFile.OpenRead(tmp);
            var geralEntry = zip.Entries.FirstOrDefault(e => e.Name.Contains("geral", StringComparison.OrdinalIgnoreCase));
            var compEntry = zip.Entries.FirstOrDefault(e => e.Name.Contains("complemento", StringComparison.OrdinalIgnoreCase));
            var apEntry = zip.Entries.FirstOrDefault(e => e.Name.Contains("ativo_passivo", StringComparison.OrdinalIgnoreCase));
            if (geralEntry is null || compEntry is null || apEntry is null)
                throw new InvalidDataException($"Arquivo da CVM de {year} sem as tabelas esperadas.");

            using var geralReader = new StreamReader(geralEntry.Open(), Encoding.Latin1);
            using var compReader = new StreamReader(compEntry.Open(), Encoding.Latin1);
            using var apReader = new StreamReader(apEntry.Open(), Encoding.Latin1);

            return ParseCvmFiiStreams(geralReader, compReader, apReader, filterTickers);
        }
        catch (Exception ex) when (!throwOnError && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
        }
    }

    public async Task<DividendSourceProbeResult> ProbeListedFiiDividendsAsync(
        string ticker,
        CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var clean = ticker.Trim().ToUpperInvariant();
        if (!CorporateDividendCanonicalizer.LooksLikeListedFiiTicker(clean))
        {
            return B3OfficialMarketDataService.BuildProbe(
                "cvm",
                "not_applicable",
                started,
                [],
                null,
                applicable: false,
                note: "CVM só para FII listado.");
        }

        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { clean };
        var events = new List<ServerCorporateEvent>();
        var year = DateTime.UtcNow.Year;
        string? lastError = null;
        var anyYearOk = false;
        for (var y = year - 2; y <= year; y++)
        {
            try
            {
                var yearMap = await FetchYearFiiDividendsAsync(y, filter, ct, throwOnError: true);
                anyYearOk = true;
                if (yearMap.TryGetValue(clean, out var yearEvents))
                {
                    events.AddRange(yearEvents);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return B3OfficialMarketDataService.BuildProbe("cvm", "timeout", started, [], "Timeout ao ler a CVM.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lastError = ex.Message;
            }
        }

        var ordered = events
            .GroupBy(e => e.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(e => e.ExDate, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0)
        {
            var status = anyYearOk ? "empty" : "error";
            return B3OfficialMarketDataService.BuildProbe(
                "cvm",
                status,
                started,
                [],
                lastError ?? "CVM sem rendimentos para o FII.",
                note: "Datas CVM são aproximadas (fim do mês / dia 15).");
        }

        return B3OfficialMarketDataService.BuildProbe(
            "cvm",
            "ok",
            started,
            ordered,
            null,
            note: "Datas CVM são aproximadas (fim do mês / dia 15).");
    }

    public static Dictionary<string, List<ServerCorporateEvent>> ParseCvmFiiStreams(
        TextReader geralReader,
        TextReader complementoReader,
        TextReader ativoPassivoReader,
        IReadOnlySet<string>? filterTickers = null)
    {
        // 1) Map CNPJ -> Ticker from geral CSV via Codigo_ISIN
        var cnpjToTicker = new Dictionary<string, string>(StringComparer.Ordinal);
        var geralHeader = ReadHeaderMap(geralReader);
        if (geralHeader.TryGetValue("CNPJ_Fundo_Classe", out var gCnpjIdx) ||
            geralHeader.TryGetValue("CNPJ_Fundo", out gCnpjIdx))
        {
            if (geralHeader.TryGetValue("Codigo_ISIN", out var gIsinIdx))
            {
                string? line;
                while ((line = geralReader.ReadLine()) is not null)
                {
                    var cols = line.Split(';');
                    if (cols.Length <= Math.Max(gCnpjIdx, gIsinIdx)) continue;
                    var isin = cols[gIsinIdx].Trim();
                    var m = FiiIsinRegex().Match(isin);
                    if (!m.Success) continue;
                    var ticker = $"{m.Groups[1].Value.ToUpperInvariant()}11";
                    if (filterTickers is not null && !filterTickers.Contains(ticker)) continue;
                    var cnpj = cols[gCnpjIdx].Trim();
                    if (!string.IsNullOrEmpty(cnpj))
                    {
                        cnpjToTicker[cnpj] = ticker;
                    }
                }
            }
        }

        if (cnpjToTicker.Count == 0) return new(StringComparer.OrdinalIgnoreCase);

        // 2) Read Cotas_Emitidas, Valor_Patrimonial_Cotas, Percentual_Dividend_Yield_Mes from complemento CSV
        var compByCnpjRef = new Dictionary<(string Cnpj, string RefDate), (double Cotas, double Vp, double DyMes)>();
        var compHeader = ReadHeaderMap(complementoReader);
        if ((compHeader.TryGetValue("CNPJ_Fundo_Classe", out var cCnpjIdx) || compHeader.TryGetValue("CNPJ_Fundo", out cCnpjIdx)) &&
            compHeader.TryGetValue("Data_Referencia", out var cRefIdx))
        {
            compHeader.TryGetValue("Cotas_Emitidas", out var cCotasIdx);
            compHeader.TryGetValue("Valor_Patrimonial_Cotas", out var cVpIdx);
            compHeader.TryGetValue("Percentual_Dividend_Yield_Mes", out var cDyIdx);

            string? line;
            while ((line = complementoReader.ReadLine()) is not null)
            {
                var cols = line.Split(';');
                if (cols.Length <= Math.Max(cCnpjIdx, cRefIdx)) continue;
                var cnpj = cols[cCnpjIdx].Trim();
                if (!cnpjToTicker.ContainsKey(cnpj)) continue;
                var refDate = cols[cRefIdx].Trim();
                var cotas = TryReadDouble(cols, cCotasIdx);
                var vp = TryReadDouble(cols, cVpIdx);
                var dy = TryReadDouble(cols, cDyIdx);
                compByCnpjRef[(cnpj, refDate)] = (cotas, vp, dy);
            }
        }

        // 3) Read Rendimentos_Distribuir from ativo_passivo CSV and emit monthly dividend events
        var rendByCnpjRef = new Dictionary<(string Cnpj, string RefDate), double>();
        var apHeader = ReadHeaderMap(ativoPassivoReader);
        if ((apHeader.TryGetValue("CNPJ_Fundo_Classe", out var aCnpjIdx) || apHeader.TryGetValue("CNPJ_Fundo", out aCnpjIdx)) &&
            apHeader.TryGetValue("Data_Referencia", out var aRefIdx) &&
            apHeader.TryGetValue("Rendimentos_Distribuir", out var aRendIdx))
        {
            string? line;
            while ((line = ativoPassivoReader.ReadLine()) is not null)
            {
                var cols = line.Split(';');
                if (cols.Length <= Math.Max(Math.Max(aCnpjIdx, aRefIdx), aRendIdx)) continue;
                var cnpj = cols[aCnpjIdx].Trim();
                if (!cnpjToTicker.ContainsKey(cnpj)) continue;
                var refDate = cols[aRefIdx].Trim();
                var rend = TryReadDouble(cols, aRendIdx);
                if (rend > 0) rendByCnpjRef[(cnpj, refDate)] = rend;
            }
        }

        var result = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
        var allKeys = compByCnpjRef.Keys.Union(rendByCnpjRef.Keys).ToList();

        foreach (var (cnpj, refDateStr) in allKeys)
        {
            if (!cnpjToTicker.TryGetValue(cnpj, out var ticker)) continue;
            if (!DateOnly.TryParseExact(refDateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var refDate))
                continue;

            var (cotas, vp, dyMes) = compByCnpjRef.GetValueOrDefault((cnpj, refDateStr));
            var rendTotal = rendByCnpjRef.GetValueOrDefault((cnpj, refDateStr));

            double perShare = 0;
            if (rendTotal > 0 && cotas > 0)
            {
                perShare = rendTotal / cotas;
            }
            else if (vp > 0 && dyMes > 0)
            {
                perShare = vp * dyMes;
            }

            if (perShare <= 0.0001 || perShare > 500.0) continue;

            var monthEnd = new DateOnly(refDate.Year, refDate.Month, DateTime.DaysInMonth(refDate.Year, refDate.Month));
            var nextMonth = refDate.AddMonths(1);
            var approxPayDate = new DateOnly(nextMonth.Year, nextMonth.Month, 15);
            var exStr = monthEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var payStr = approxPayDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var rounded = Math.Round(perShare, 4);

            var ev = new ServerCorporateEvent(
                Id: $"{ticker}_cvm_div_{exStr}_{rounded.ToString("F4", CultureInfo.InvariantCulture)}",
                Ticker: ticker,
                Kind: "dividend",
                ExDate: exStr,
                PaymentDate: payStr,
                AmountPerShare: rounded,
                Numerator: null,
                Denominator: null,
                SplitRatio: null,
                Currency: "BRL",
                Source: "cvm",
                Label: "Rendimento FII (CVM)");

            if (!result.TryGetValue(ticker, out var list))
            {
                list = [];
                result[ticker] = list;
            }
            list.Add(ev);
        }

        foreach (var (ticker, list) in result.ToList())
        {
            result[ticker] = list
                .GroupBy(e => e.ExDate, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(x => x.AmountPerShare).First())
                .OrderBy(e => e.ExDate, StringComparer.Ordinal)
                .ToList();
        }

        return result;
    }

    private static Dictionary<string, int> ReadHeaderMap(TextReader reader)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hdr = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(hdr)) return map;
        var cols = hdr.Split(';');
        for (var i = 0; i < cols.Length; i++)
        {
            var key = cols[i].Trim().TrimStart('\uFEFF');
            if (!string.IsNullOrEmpty(key)) map[key] = i;
        }
        return map;
    }

    private static double TryReadDouble(string[] cols, int idx)
    {
        if (idx < 0 || idx >= cols.Length) return 0;
        var raw = cols[idx].Trim();
        if (string.IsNullOrEmpty(raw)) return 0;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
            ? v
            : 0;
    }
}
