using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

/// The weight of the portfolio by company, sector and country, with the funds opened. The account is made here:
/// of the holder, only the code of each fund reaches the reader of compositions.
/// The slices by sector and by country add up to the coverage. What could not be opened is in neither.
public sealed class PortfolioExposure(QueryPortfolioOverview overview, IFundHoldingsReader holdings, IListedSectorReader sectors,
    IListedFundKindReader kinds, TimeProvider? clock = null) : IPortfolioExposure
{
    /// What the composition tells does not add up to the whole of the fund.
    public const string HoldingsPartial = "holdings_partial";
    /// The composition is of more than six months ago, or has no date.
    public const string HoldingsStale = "holdings_stale";
    /// A position without a value is in no weight, nor in the total.
    public const string PositionsUnpriced = "positions_unpriced";

    private const string Brazil = "Brasil", UnitedStates = "Estados Unidos", NoCountry = "Não informado", NoSector = "Sem classificação";
    private const int PageSize = 250, MaxCompanies = 30, StaleDays = 180;
    private const double Tolerance = 1;
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// Four characters of the company and one or two digits of the paper.
    private static bool IsExchangeCode(string code) => code.Length is 5 or 6 && char.IsAsciiLetterUpper(code[0]) &&
        code[1..4].All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) && code[4..].All(char.IsAsciiDigit);

    private enum Nature { Company, Fund, Other }

    private sealed record Position(string Symbol, string Name, string Class, Nature Nature, bool Listed, double Pct);

    public async Task<SourceReading<ExposureReading>> ExecuteAsync(string uid, CancellationToken ct)
    {
        var summary = await overview.SummaryAsync(uid, ct);
        var assets = new List<PortfolioAsset>();
        for (string? after = null; ;)
        {
            var page = await overview.PositionsAsync(uid, summary.Revision, PageSize, after, ct)
                ?? throw new PortfolioConflictException("Página de posições incompatível com a carteira.");
            assets.AddRange(page.Items);
            if ((after = page.NextAfter) is null) break;
        }

        var positions = new List<Position>();
        if (summary.TotalBalanceBrl > 0)
            foreach (var asset in assets.Where(a => a.BalanceBrl > 0))
                positions.Add(await DescribeAsync(asset, asset.BalanceBrl / summary.TotalBalanceBrl * 100, ct));

        var funds = positions.Where(p => p.Nature == Nature.Fund).GroupBy(p => p.Symbol)
            .Select(g => (Symbol: g.Key, g.First().Listed, Pct: g.Sum(p => p.Pct)))
            .OrderByDescending(f => f.Pct).ThenBy(f => f.Symbol, StringComparer.Ordinal).ToArray();
        // The source has only the funds of B3. Another one is not asked for.
        var compositions = await Task.WhenAll(funds.Select(f => f.Listed ? holdings.ReadAsync(f.Symbol, ct) : Task.FromResult<FundComposition?>(null)));

        // The code of an exchange may be of another company in the next one. Where a fund holds both, the country tells them apart.
        var repeated = compositions.SelectMany(c => (c?.Holdings ?? []).Where(h => h is { Symbol: not null, Country: not null } && IsCompany(h))
            .GroupBy(h => h.Symbol!).Where(g => g.Select(h => h.Country).Distinct().Skip(1).Any()).Select(g => g.Key)).ToHashSet(StringComparer.Ordinal);

        var book = new Weights();
        foreach (var position in positions.Where(p => p.Nature != Nature.Fund))
        {
            var company = position.Nature == Nature.Company;
            var foreign = position.Class == "Stocks EUA";
            if (company) book.AddCompany(CompanyKey(position.Symbol, position.Name, foreign, foreign ? UnitedStates : null, repeated), position.Symbol, position.Name, position.Pct, null);
            book.Add(company ? await sectors.ReadSectorAsync(position.Symbol, null, ct) ?? NoSector : position.Class,
                foreign ? UnitedStates : position.Class is "BDRs" or "Cripto" ? NoCountry : Brazil, position.Pct);
        }

        bool unavailable = false, partial = false, stale = false;
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var shown = new List<ExposureFund>();
        foreach (var ((symbol, _, pct), composition) in funds.Zip(compositions))
        {
            var rows = new List<(FundHolding Row, string? Class)>();
            foreach (var row in (composition?.Holdings ?? []).Select(WithCode))
            {
                var own = await ClassInsideAsync(row, ct);
                if (IsCompany(row) || own is not null) rows.Add((row, own));
            }
            // The debts are negative rows, and close the hundred of the fund.
            var opened = rows.Sum(r => r.Row.WeightPct);
            var covered = opened > 0;
            shown.Add(new(symbol, composition?.ReferenceDate, covered));
            if (!covered)
            {
                unavailable = true;
                continue;
            }
            partial |= Math.Abs(opened - 100) > Tolerance;
            stale |= !DateOnly.TryParseExact(composition!.ReferenceDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                day < today.AddDays(-StaleDays);
            // Below the whole, the rest is not covered. Above it, the fund still weighs what it weighs.
            var share = pct / Math.Max(100, opened);
            foreach (var (row, own) in rows)
            {
                var weight = row.WeightPct * share;
                if (own is null) book.AddCompany(CompanyKey(row.Symbol, row.Name, row.AssetClass == "foreign", row.Country, repeated), row.Symbol, row.Name, weight, symbol);
                book.Add(own ?? await sectors.ReadSectorAsync(row.Symbol, row.Sector, ct) ?? NoSector, row.Country ?? NoCountry, weight);
            }
        }

        List<string> reasons = [];
        if (unavailable) reasons.Add(ReadingReasons.HoldingsUnavailable);
        if (partial) reasons.Add(HoldingsPartial);
        if (stale) reasons.Add(HoldingsStale);
        if (assets.Any(a => a.Quantity > 0 && a.BalanceBrl <= 0 && a.Pricing?.ValueBrl is null)) reasons.Add(PositionsUnpriced);

        return new ExposureReading(
            TimeZoneInfo.ConvertTime(summary.PublishedAt, SaoPaulo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            summary.PublishedAt.UtcDateTime.ToString("O"), positions.Count == 0 ? null : Rounded(book.Covered), "brapi", reasons,
            book.Companies(), Weights.Slices(book.Sectors), Weights.Slices(book.Countries), shown);
    }

    /// The catalog of the exchange tells what a code is better than the class typed in the ledger.
    private async Task<Position> DescribeAsync(PortfolioAsset asset, double pct, CancellationToken ct)
    {
        var assetClass = PortfolioConstants.NormalizeAssetClass(asset.AssetClass);
        var symbol = BrapiSymbols.Canonical(asset.Ticker);
        var traded = asset.Currency != "USD" && assetClass is "Ações BR" or "FIIs" or "ETFs" or "BDRs" or PortfolioConstants.ListedFunds;
        // The fractional market trades the same share.
        if (traded && symbol.EndsWith('F') && IsExchangeCode(symbol[..^1])) symbol = symbol[..^1];
        var listed = traded && asset.Currency != "USD" && IsExchangeCode(symbol);
        var (nature, known) = (listed ? await kinds.ReadKindAsync(symbol, ct) : null) switch
        {
            "etf" or "fi-infra" or "fi-agro" or "fip" or "fidc" => (Nature.Fund, assetClass),
            "fii" => (Nature.Other, "FIIs"),
            "stock" or "unit" => (Nature.Company, "Ações BR"),
            "bdr" => (Nature.Company, "BDRs"),
            _ => (assetClass switch
            {
                "ETFs" or PortfolioConstants.ListedFunds => Nature.Fund,
                "Ações BR" or "BDRs" or "Stocks EUA" => Nature.Company,
                _ => Nature.Other
            }, assetClass)
        };
        // B3 gives the number 39 to the receipts of foreign ETFs.
        if (known == "BDRs" && listed && symbol.Length == 6 && symbol.EndsWith("39", StringComparison.Ordinal)) nature = Nature.Fund;
        return new(symbol, asset.Name, known, nature, listed, pct);
    }

    private static bool IsCompany(FundHolding row) => row.AssetClass is "equity" or "bdr" or "foreign";

    /// A fund may file a paper only by a name such as "Ações - ABCD3", or "Recibo - ABCD13" for the receipt of a new quota.
    private static FundHolding WithCode(FundHolding row)
    {
        if (row is not { Symbol: null, AssetClass: "equity", Name: { } name } || name.Split(" - ") is not ["Ações" or "Recibo", var code] || !IsExchangeCode(code)) return row;
        return row with { Symbol = code.Length == 6 && code[4] == '1' && code[5] is >= '2' and <= '5' ? code[..5] + "1" : code, Name = null };
    }

    /// What a row that is not a company is, and a real estate fund filed as a share is not one. Null when it is a company, a fund
    /// the source did not open, or nobody said what it is.
    private async Task<string?> ClassInsideAsync(FundHolding row, CancellationToken ct) => row.AssetClass switch
    {
        "governmentBond" or "repo" or "privateCredit" or "bankSecurity" => "Renda Fixa",
        "cash" or "receivable" or "payable" => "Caixa",
        "derivative" => "Derivativos",
        "commodity" => "Commodities",
        "crypto" => "Cripto",
        "other" => "Outros",
        "fund" or "equity" when row.Symbol is { } symbol && IsExchangeCode(symbol) && await kinds.ReadKindAsync(symbol, ct) == "fii" => "FIIs",
        _ => null
    };

    /// The first four characters of a code of B3 are the company: its shares and units are one. A code of another exchange
    /// may be equal to them and is of someone else. Those made of digits, and those a fund showed twice, are of the company only in its country.
    private static string? CompanyKey(string? symbol, string? name, bool foreign, string? country, HashSet<string> repeated) =>
        string.IsNullOrWhiteSpace(symbol) ? string.IsNullOrWhiteSpace(name) ? null : "name:" + name.Trim().ToUpperInvariant()
        : !foreign && IsExchangeCode(symbol) ? "b3:" + symbol[..4]
        : "code:" + symbol + (char.IsAsciiDigit(symbol[0]) || repeated.Contains(symbol) ? ":" + country : null);

    private static double Rounded(double value) => Math.Round(value, 4);

    private sealed class Weights
    {
        private sealed class Company
        {
            public double Direct, Indirect;
            public (string? Symbol, string? Name, double Weight, bool Held) Shown;
            public readonly Dictionary<string, double> Via = [];
        }

        private readonly Dictionary<string, Company> _companies = [];
        public Dictionary<string, double> Sectors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> Countries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public double Covered { get; private set; }

        public void Add(string sector, string country, double weight)
        {
            Covered += weight;
            Sectors[sector] = Sectors.GetValueOrDefault(sector) + weight;
            Countries[country] = Countries.GetValueOrDefault(country) + weight;
        }

        /// A row without a code or a name is of no company in particular, and is only in the sector and in the country.
        public void AddCompany(string? key, string? symbol, string? name, double weight, string? fund)
        {
            if (key is null) return;
            if (!_companies.TryGetValue(key, out var company)) _companies[key] = company = new();
            if (fund is null) company.Direct += weight;
            else
            {
                company.Indirect += weight;
                company.Via[fund] = company.Via.GetValueOrDefault(fund) + weight;
            }
            // The paper held names the company. Without one, the largest does.
            var held = fund is null;
            if (company.Shown is { Symbol: null, Name: null } || (held, weight).CompareTo((company.Shown.Held, company.Shown.Weight)) > 0)
                company.Shown = (symbol, name, weight, held);
        }

        public IReadOnlyList<ExposureCompany> Companies() =>
            [.. _companies.Values.Where(c => c.Direct + c.Indirect > 0)
                .Select(c => new ExposureCompany(c.Shown.Symbol, c.Shown.Name ?? c.Shown.Symbol!, Rounded(c.Direct + c.Indirect), Rounded(c.Direct),
                    Rounded(c.Indirect), [.. c.Via.OrderByDescending(v => v.Value).ThenBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Key)]))
                .OrderByDescending(c => c.WeightPct).ThenBy(c => c.Name, StringComparer.Ordinal).Take(MaxCompanies)];

        public static IReadOnlyList<ExposureSlice> Slices(Dictionary<string, double> weights) =>
            [.. weights.Select(w => new ExposureSlice(w.Key, Rounded(w.Value))).Where(w => w.WeightPct != 0)
                .OrderByDescending(w => w.WeightPct).ThenBy(w => w.Name, StringComparer.Ordinal)];
    }
}
