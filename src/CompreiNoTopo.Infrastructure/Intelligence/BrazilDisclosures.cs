using CompreiNoTopo.Infrastructure.Caching;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed class BrazilDisclosures(IHttpClientFactory clients, IMemoryCache cache)
{
    private readonly SemaphoreSlim download = new(1);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static double? Number(string s) => double.TryParse(s, NumberStyles.Float, Inv, out var value)
        && double.IsFinite(value) ? value : null;

    private async Task<T> Archive<T>(string url, Func<ZipArchive, T> parse, CancellationToken ct) where T : class
    {
        await download.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue<T>(url, out var saved) && saved != null) return saved;
            if (cache.TryGetValue(url + ":failed", out _)) throw new InvalidDataException("Archive unavailable");
            using var client = clients.CreateClient("OfficialDisclosures");
            var bytes = await client.GetByteArrayAsync(url, ct);
            using var zip = new ZipArchive(new MemoryStream(bytes));
            var value = parse(zip);
            return cache.Store(url, value, TimeSpan.FromHours(6));
        }
        catch when (!ct.IsCancellationRequested)
        {
            if (!cache.TryGetValue(url + ":failed", out _)) cache.Store(url + ":failed", true, TimeSpan.FromMinutes(15));
            throw;
        }
        finally { download.Release(); }
    }

    public async Task<(DateOnly Date, Dictionary<string, double> Prices)> Closing(DateOnly today, CancellationToken ct)
    {
        for (var date = today.AddDays(-1); date >= today.AddDays(-8); date = date.AddDays(-1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            try
            {
                var prices = await Archive($"https://bvmf.bmfbovespa.com.br/InstDados/SerHist/COTAHIST_D{date:ddMMyyyy}.ZIP",
                    zip => ReadPrices(zip, date), ct);
                return (date, prices);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        throw new InvalidDataException("B3 daily close unavailable");
    }

    internal static Dictionary<string, double> ReadPrices(ZipArchive zip, DateOnly date)
    {
        using var reader = new StreamReader(zip.Entries.Single().Open(), Encoding.Latin1);
        var day = date.ToString("yyyyMMdd", Inv);
        var header = reader.ReadLine();
        if (header == null || !header.StartsWith("00COTAHIST") || !header.Contains(day))
            throw new InvalidDataException("COTAHIST date");
        var rows = new StringBuilder();
        var count = 1;
        while (reader.ReadLine() is { } line)
        {
            count++;
            if (line.Length != 245) throw new InvalidDataException("COTAHIST layout");
            if (line.StartsWith("99"))
            {
                // The daily archive counts detail records only.
                if (reader.ReadLine() != null || !int.TryParse(line.AsSpan(31, 11), out var total) || total != count - 2 || total <= 0)
                    throw new InvalidDataException("COTAHIST count");
                var map = B3OfficialMarketDataService.ParseCotahistStream(new StringReader(rows.ToString()), null);
                return map.ToDictionary(k => k.Key, k => k.Value.Values.Single());
            }
            if (line.StartsWith("01" + day) && line.AsSpan(24, 3).SequenceEqual("010")
                && line.AsSpan(210, 7).SequenceEqual("0000001")) rows.AppendLine(line);
        }
        throw new InvalidDataException("COTAHIST trailer");
    }

    private static IEnumerable<string[]> Rows(ZipArchiveEntry entry, CancellationToken ct)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
        reader.ReadLine();
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length > 0) yield return line.Split(';');
        }
    }

    public sealed record Fund(string Name, string Id, DateOnly Period, DateOnly Filed, double Book);
    internal static Dictionary<string, Fund> ReadFunds(ZipArchive zip, DateOnly today, CancellationToken ct)
    {
        var result = new Dictionary<string, Fund>();
        var values = new Dictionary<(string, string, string), double>();
        foreach (var r in Rows(zip.Entries.Single(x => x.Name.Contains("_complemento_")), ct))
            if (r.Length >= 24 && Number(r[23]) is > 0 and double book) values[(r[0], r[1], r[2])] = book;
        foreach (var r in Rows(zip.Entries.Single(x => x.Name.Contains("_geral_")), ct))
        {
            if (r.Length < 10 || r[8].Length != 12 || !r[8].StartsWith("BR") || !r[8].AsSpan(6, 3).SequenceEqual("CTF")
                || !DateOnly.TryParse(r[2], Inv, out var period) || !DateOnly.TryParse(r[4], Inv, out var filed)
                || filed > today || !values.TryGetValue((r[1], r[2], r[3]), out var book)) continue;
            var ticker = r[8][2..6] + "11";
            if (!result.TryGetValue(ticker, out var prior) || period > prior.Period ||
                period == prior.Period && filed > prior.Filed)
                result[ticker] = new(r[5], r[1], period, filed, book);
        }
        return result;
    }

    public async Task<Fund?> LatestFund(string ticker, DateOnly today, CancellationToken ct)
    {
        foreach (var year in new[] { today.Year, today.Year - 1 })
        {
            try
            {
                var funds = await Archive($"https://dados.cvm.gov.br/dados/FII/DOC/INF_MENSAL/DADOS/inf_mensal_fii_{year}.zip",
                    z => ReadFunds(z, today, ct), ct);
                if (funds.TryGetValue(ticker, out var fund) && fund.Period.AddMonths(3) > today) return fund;
                // PMLL11 retains the historic BRMALLCTF007 identifier in the CVM monthly series.
                if (ticker == "PMLL11" && funds.TryGetValue("MALL11", out var legacy) &&
                    legacy.Id == "26.499.833/0001-32" && legacy.Period.AddMonths(3) > today) return legacy;
            }
            catch (Exception) when (!ct.IsCancellationRequested && year == today.Year) { }
        }
        return null;
    }

    internal sealed class Statements
    {
        public Dictionary<(string Id, DateOnly End), (string Name, DateOnly Filed, string Doc)> Filings { get; } = [];
        public Dictionary<(string Id, DateOnly End, string Code), double> Values { get; } = [];
        public double? Get(string id, DateOnly end, string code) =>
            Values.TryGetValue((id, end, code), out var value) ? value : null;
    }

    internal static Statements ReadStatements(ZipArchive zip, int year, CancellationToken ct)
    {
        var data = new Statements();
        var codes = new HashSet<string>{"1.01.01","1.01.02","2.01.04","2.02.01","2.03","2.03.09",
            "2.07.01","3.01","3.05","3.11","3.11.01","3.11.02","7.04.01"};
        foreach (var entry in zip.Entries)
        {
            var name = entry.Name;
            var index = name.EndsWith($"aberta_{year}.csv");
            var shares = name.Contains("_composicao_capital_");
            var balance = name.Contains("_BPA_con_") || name.Contains("_BPP_con_");
            var individual = name.Contains("_DRE_ind_");
            var changes = name.Contains("_DMPL_con_");
            if (!index && !shares && !balance && !individual && !changes &&
                !name.Contains("_DRE_con_") && !name.Contains("_DVA_con_")) continue;
            foreach (var r in Rows(entry, ct))
            {
                if (r.Length < 9 || !DateOnly.TryParse(r[1], Inv, out var end) || end.Year != year) continue;
                var id = r[0];
                if (index)
                {
                    if (DateOnly.TryParse(r[7], Inv, out var filed)) data.Filings[(id, end)] = (r[3], filed, r[6]);
                    continue;
                }
                if (shares)
                {
                    if (r.Length == 10 && Number(r[4]) is double on && Number(r[5]) is double pn && Number(r[6]) == on + pn)
                    {
                        data.Values[(id, end, "on")] = on;
                        data.Values[(id, end, "pn")] = pn;
                    }
                    continue;
                }
                int col = balance ? 10 : changes ? 12 : 11;
                if (r.Length != col + 4 || r[6] != "REAL" ||
                    !DateOnly.TryParse(r[balance ? 9 : 10], Inv, out var period) || Number(r[col + 2]) is not double n) continue;
                if (changes ? r[11] != "Patrimônio Líquido" || r[col] != "5.05.01" :
                    individual ? r[col] != "3.11" : !codes.Contains(r[col])) continue;
                if (balance && period != end || !balance && r[9] != $"{period.Year}-01-01") continue;
                // Comparative flows belong to this revision, not to the earlier filing.
                var code = (end == period ? "" : "prior.") + (individual ? "individual." : "") + r[col];
                if (r[7] == "MIL") n *= 1000;
                else if (r[7] != "UNIDADE") continue;
                data.Values[(id, end, code)] = n;
            }
        }
        if (data.Filings.Count == 0 || data.Values.Count == 0) throw new InvalidDataException("Empty CVM archive");
        return data;
    }

    private Task<Statements> Load(string type, int year, CancellationToken ct) =>
        Archive($"https://dados.cvm.gov.br/dados/CIA_ABERTA/DOC/{type}/DADOS/{type.ToLowerInvariant()}_cia_aberta_{year}.zip",
            z => ReadStatements(z, year, ct), ct);

    public async Task<Accounts?> Latest(string id, DateOnly today, CancellationToken ct)
    {
        var year = today.Year;
        // Choose the latest published filing, including Q3 while the annual filing is pending.
        foreach (var (kind, y) in new[] { ("ITR", year), ("DFP", year - 1), ("ITR", year - 1) })
        {
            if (kind == "ITR" && y == year && today.Month < 4) continue;
            Statements current;
            try { current = await Load(kind, y, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { continue; }
            var end = current.Filings.Where(x => x.Key.Id == id && x.Value.Filed <= today &&
                x.Key.End <= today && x.Key.End.AddMonths(7) > today).Select(x => x.Key.End).DefaultIfEmpty().Max();
            if (end == default) continue;
            var annual = kind == "DFP" ? current : await Load("DFP", y - 1, ct);
            var opening = await Load(kind, y - 1, ct);
            return Calculate(current, annual, opening, id, end);
        }
        return null;
    }

    internal static Accounts Calculate(Statements data, Statements annual, Statements opening, string id, DateOnly end)
    {
        var filing = data.Filings[(id, end)];
        double? Current(string k) => data.Get(id, end, k);
        double? Flow(string k) => end.Month == 12 ? Current(k) :
            annual.Get(id, new DateOnly(end.Year - 1, 12, 31), k) + Current(k) - Current("prior." + k);
        double? Balance(Statements s, DateOnly date, string k) => s.Get(id, date, k);
        double? Equity(Statements s, DateOnly date) => s.Get(id, date, "2.07.01") ??
            (s.Get(id, date, "2.03") - s.Get(id, date, "2.03.09"));
        double? Debt(Statements s, DateOnly date) => Balance(s, date, "2.01.04") + Balance(s, date, "2.02.01")
            - Balance(s, date, "1.01.01") - Balance(s, date, "1.01.02");
        var past = end.AddYears(-1);
        bool reconciled = false;
        double? Parent(Statements s, DateOnly date, string prefix = "")
        {
            double? Get(string code) => s.Get(id, date, prefix + code);
            var reported = Get("3.11.01");
            var splitMissing = reported == 0 && (Get("3.11.02") ?? 0) == 0 && Get("3.11") != 0;
            if (reported != null && !splitMissing) return reported;
            // DMPL parent column excludes non-controlling interests.
            var separate = Get("individual.3.11");
            if (separate == null || separate != Get("5.05.01")) return null;
            reconciled = true;
            return separate;
        }
        var income = Parent(data, end);
        if (end.Month != 12)
            income += Parent(annual, new DateOnly(end.Year - 1, 12, 31)) - Parent(data, end, "prior.");
        var da = Flow("7.04.01");
        return new(filing.Name, id, end, filing.Filed, filing.Doc, income, Equity(data, end), Equity(opening, past),
            Current("on") + Current("pn"), Flow("3.01"), Flow("3.05"), da.HasValue ? Math.Abs(da.Value) : null,
            Current("2.03") + Debt(data, end), opening.Get(id, past, "2.03") + Debt(opening, past),
            Debt(data, end), Current("2.03.09"), Current("on"), Current("pn"))
        { ReconciledIncome = reconciled && income.HasValue };
    }
}
