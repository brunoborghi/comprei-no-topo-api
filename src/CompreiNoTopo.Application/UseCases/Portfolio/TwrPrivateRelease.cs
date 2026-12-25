using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Never put private balances or the payment reference in the shared price index.
public sealed class TwrPrivateRelease
{
    private sealed record Balance(string Symbol, DateOnly Day, [property: JsonPropertyName("balance")] decimal BalanceAmount);
    private sealed record Payment(string Id, DateOnly Day, string Symbol, decimal NetBrl);
    private sealed record Conversion(string SaleExternalId, string PurchaseExternalId, DateOnly Day, decimal TotalBrl);
    private sealed record Manifest(string Owner, DateOnly From, DateOnly Through, string TransactionDigest,
        Balance[] Balances, Payment[] Payments, Conversion[]? Conversions = null,
        Dictionary<string,string>? InstrumentDigests = null, BankMark[]? BankMarks = null);

    private readonly Dictionary<string,string>? instrumentDigests;
    private readonly BankMark[] marks;

    private static readonly Lazy<TwrPrivateRelease?> Active = new(() =>
        Environment.GetEnvironmentVariable("TWR_PRIVATE_SHA256") is { Length: > 0 } hash
            ? Load(Environment.GetEnvironmentVariable("TWR_PRIVATE_DIR") ?? throw new InvalidDataException("Missing private mount"), hash)
            : null);

    private readonly string digest;
    private readonly TwrPayments reference;
    private readonly Conversion[] conversions;
    private readonly IReadOnlyDictionary<(string, string, DateOnly), decimal> balances;

    private TwrPrivateRelease(Manifest file)
    {
        if (string.IsNullOrWhiteSpace(file.Owner) || file.From == default || file.From > file.Through ||
            file.TransactionDigest is not { Length: 64 } || !file.TransactionDigest.All(Uri.IsHexDigit) ||
            file.Balances is not { Length: > 0 } || file.Payments is not { Length: > 0 })
            throw new InvalidDataException("Invalid private reference");
        digest = file.TransactionDigest;
        instrumentDigests = file.InstrumentDigests;
        marks = file.BankMarks ?? [];
        if (marks.Any(m=>m.Owner!=file.Owner || !m.Symbol.StartsWith("RDB-NU-",StringComparison.Ordinal)
            || m.Day==default || m.Gross<=0 || m.Net<0 || m.Net>m.Gross || m.Digest.Length!=64) ||
            marks.DistinctBy(m=>(m.Symbol,m.Day)).Count()!=marks.Length)
            throw new InvalidDataException("Invalid bank marks");
        conversions = file.Conversions ?? [];
        var days = new HashSet<DateOnly>();
        var legs = new HashSet<string>(StringComparer.Ordinal);
        bool UniqueLeg(string? id) => id?.StartsWith("inv10:",StringComparison.Ordinal) == true &&
            !string.IsNullOrWhiteSpace(id[6..]) && legs.Add(id);
        foreach (var pair in conversions)
        {
            if (pair == null || pair.Day < file.From || pair.Day > file.Through || !days.Add(pair.Day) ||
                pair.TotalBrl <= 0 || !UniqueLeg(pair.SaleExternalId) || !UniqueLeg(pair.PurchaseExternalId))
                throw new InvalidDataException("Invalid private conversion");
        }
        var index = new Dictionary<(string, string, DateOnly), decimal>();
        foreach (var row in file.Balances)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Symbol) ||
                !(row.Symbol == "RDB" || row.Symbol.StartsWith("RDB-", StringComparison.Ordinal)) ||
                row.Day != file.Through || row.BalanceAmount < 0 ||
                !index.TryAdd((file.Owner,row.Symbol,row.Day),row.BalanceAmount))
                throw new InvalidDataException("Invalid private balance");
        }
        balances = index.AsReadOnly();
        var entries = new List<ConsolidatedDividendEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in file.Payments)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Id) || !ids.Add(row.Id) ||
                string.IsNullOrWhiteSpace(row.Symbol) || row.Day < file.From || row.Day > file.Through || row.NetBrl < 0)
                throw new InvalidDataException("Invalid private payment");
            entries.Add(new("inv10:" + row.Id, row.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "", row.Symbol, "", "Rendimento", 0, 0, "BRL", 1, (double)row.NetBrl, "investidor10", ""));
        }
        reference = new(file.Owner,file.From,file.Through,entries.AsReadOnly());
    }

    public static TwrPrivateRelease Load(string directory, string hash)
    {
        if (!Path.IsPathFullyQualified(directory) || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid private reference location");
        var bytes = File.ReadAllBytes(Path.Combine(directory, hash + ".json"));
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
            throw new InvalidDataException("Invalid private reference hash");
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false
            };
            return new(JsonSerializer.Deserialize<Manifest>(bytes, options) ?? throw new InvalidDataException());
        }
        catch (JsonException) { throw new InvalidDataException("Invalid private reference schema"); }
    }

    // Ignore storage identifiers and insertion order. Include every economic field, including corrections.
    public static string Digest(IEnumerable<PortfolioTransaction> rows)
    {
        var basis = rows.OrderBy(t => t.ExternalId, StringComparer.Ordinal).Select(t => new
        {
            t.ExternalId,t.Date,t.Group,t.Type,t.Ticker,t.AssetClass,t.Quantity,t.UnitPrice,t.TotalBrl,t.FeesBrl,
            t.Status,t.Currency,t.EventFactor,t.YieldCurve,t.CustomProductId
        });
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(basis)));
    }

    public sealed record PaymentDay(string Ticker, string Date, decimal NetBrl, int Count, bool Dated, bool Blocked,
        decimal[] Installments, bool Principal);
    public sealed record PaymentHistory(DateOnly From, DateOnly Through, string[] Symbols, PaymentDay[] Days);

    public static PaymentHistory? History(string owner, PortfolioSnapshot snapshot, IncomeEvidence[] evidence)
        => Active.Value?.VerifiedHistory(owner, snapshot.Transactions, snapshot.CorporateEventOverrides,
            evidence, EquityRelease.Active.Value?.Domestic ?? []);

    // Published nominal and adjusted dividends per share, not personal net amounts.
    // https://www.bbseguridaderi.com.br/servicos-aos-acionistas/dividendos-e-recompras
    private static readonly (string Record, string Pay, decimal Nominal, decimal Updated)[] AdjustedDividends =
    [
        ("2024-02-08","2024-02-22",1.241875561m,1.261288506m),
        ("2025-02-20","2025-03-06",2.272329213m,2.320161259m),
        ("2026-02-12","2026-03-02",2.549965016m,2.606806642m)
    ];

    private static bool MatchesAdjustedDividend(List<PortfolioTransaction> rows,
        IGrouping<(string Ticker, string Date), ConsolidatedDividendEntry> group)
    {
        if (group.Key.Ticker != "BBSE3" || group.Count() != 2) return false;
        var proof = AdjustedDividends.SingleOrDefault(d => d.Pay == group.Key.Date);
        if (proof.Record == null) return false;
        decimal shares = 0;
        foreach (var row in rows.Where(r => r.Ticker == group.Key.Ticker &&
            string.CompareOrdinal(r.Date, proof.Record) <= 0).OrderBy(r => r.Date, StringComparer.Ordinal))
        {
            if (row.Group != "Negociação" || row.Status != "Confirmado" || row.Currency != "BRL" ||
                row.Type is not ("Compra" or "Venda") || row.Quantity is not (> 0 and <= 1e12)) return false;
            shares += (row.Type == "Compra" ? 1 : -1) * (decimal)row.Quantity.Value;
            if (shares < 0) return false;
        }
        var amounts = group.Select(e => (decimal)e.NetTotalBrl).Order().ToArray();
        return shares > 0 && amounts[1] == decimal.Round(shares * proof.Nominal, 2, MidpointRounding.AwayFromZero)
            && amounts[0] <= decimal.Round(shares * (proof.Updated - proof.Nominal), 2, MidpointRounding.AwayFromZero);
    }

    public PaymentHistory? VerifiedHistory(string owner, List<PortfolioTransaction> rows,
        List<CorporateEventOverride> overrides, IncomeEvidence[] evidence, CorroboratedMonth[] domestic)
    {
        if (owner != reference.OwnerId || rows.Count == 0 || rows.Any(t => t.OwnerId != owner) ||
            overrides.Any(o => o.OwnerId != owner) || Apply(rows, new()).InvestorPayments is not { } payments)
            return null;
        var symbols = rows.Where(t => t.Type == "Compra" && t.Status == "Confirmado" && t.Ticker != null &&
            (t.Currency == "USD" && t.AssetClass == "Stocks EUA" ||
             t.Currency == "BRL" && t.AssetClass is "Ações BR" or "FIIs" or "BDRs" or "ETFs") &&
            payments.CoveredSymbols?.Contains(t.Ticker) != false).Select(t => t.Ticker!).ToHashSet();
        var dated = domestic.SelectMany(m => m.Events.Select(e => (m.Symbol, e.Pay))).ToHashSet();
        var proofs = evidence.ToLookup(e => (e.Ticker, e.Pay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        bool IsPrincipal((string,string) key, decimal net)
        {
            var matches = proofs[key].ToArray();
            return matches.Length == 1 && matches[0].Status == "principal_review" &&
                LiquidationBreakdown.From(matches[0]) is { } liquidation &&
                decimal.Round(liquidation.GrossCash, 2, MidpointRounding.AwayFromZero) == net &&
                !overrides.Any(o => o.Ticker.Equals(key.Item1, StringComparison.OrdinalIgnoreCase));
        }
        var blocked = new HashSet<(string, string)>();
        foreach (var e in evidence)
        {
            var key = (e.Ticker, e.Pay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (e.Status == "estimated" && e.EstimatedGross > 0) dated.Add(key);
            // A USD position gap prevents a gross estimate, not recognition of a
            // separately verified net payment. Keep principal and identity holds.
            else if (e.Currency != "USD" || e.Status != "position_review" || e.Kind != "distribution")
                blocked.Add(key);
        }
        var days = payments.Entries.Where(e => symbols.Contains(e.Ticker) && e.NetTotalBrl > 0)
            .GroupBy(e => (e.Ticker, e.Date)).Select(g => new PaymentDay(g.Key.Ticker, g.Key.Date,
                decimal.Round(g.Sum(e => (decimal)e.NetTotalBrl), 2, MidpointRounding.AwayFromZero), g.Count(),
                dated.Contains(g.Key) || MatchesAdjustedDividend(rows, g), blocked.Contains(g.Key) ||
                overrides.Any(o => o.Ticker.Equals(g.Key.Ticker, StringComparison.OrdinalIgnoreCase) &&
                    (o.PaymentDate == g.Key.Date || string.IsNullOrEmpty(o.PaymentDate) &&
                        o.Action is "ignore" or "delete")),
                g.Select(e => (decimal)e.NetTotalBrl).Order().ToArray(),
                g.Count() == 1 && IsPrincipal(g.Key, (decimal)g.First().NetTotalBrl))).ToArray();
        return new(payments.From, payments.Through, symbols.Order().ToArray(), days);
    }

    public static IEnumerable<ConsolidatedDividendEntry> StockPayments(string owner, IEnumerable<PortfolioTransaction> rows)
        => Active.Value?.VerifiedStocks(owner, rows.ToArray()) ?? [];

    public IEnumerable<ConsolidatedDividendEntry> VerifiedStocks(string owner, PortfolioTransaction[] rows)
    {
        if (owner != reference.OwnerId || rows.Length == 0 || rows.Any(t => t.OwnerId != owner)) return [];
        var symbols = rows.Where(t => t.Currency == "USD" && t.AssetClass == "Stocks EUA" &&
            t.Type == "Compra" && t.Status == "Confirmado").Select(t => t.Ticker).ToHashSet();
        if (symbols.Count == 0 || Apply(rows, new()).InvestorPayments is not { } payments) return [];
        return payments.Entries.Where(e => symbols.Contains(e.Ticker) && e.NetTotalBrl > 0);
    }

    public static ConsolidationMarketContext Attach(IEnumerable<PortfolioTransaction> rows, ConsolidationMarketContext context)
        => context.DailyBrlPrices is { Count: > 0 } && Active.Value is {} release ? release.Apply(rows,context) : context;

    public ConsolidationMarketContext Apply(IEnumerable<PortfolioTransaction> rows, ConsolidationMarketContext context)
    {
        var clean = context with { InvestorPayments = null, InvestorRdbBalances = null, InvestorConversions = null, BankMarks=null };
        var all = rows.ToArray();
        if (all.Any(t=>t.OwnerId!=reference.OwnerId)) return clean;
        var validMarks = marks.Where(m=>Digest(all.Where(t=>t.Ticker==m.Symbol &&
            string.CompareOrdinal(t.Date,m.Day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture))<=0))==m.Digest).ToArray();
        foreach (var mark in validMarks)
            ValidateStatement(mark, all);
        if (validMarks.Length>0) clean=clean with { BankMarks=validMarks };
        var through = reference.Through.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var history = new List<PortfolioTransaction>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in all)
        {
            if (row.OwnerId != reference.OwnerId) return clean;
            if (string.CompareOrdinal(row.Date,through) > 0) continue;
            if (instrumentDigests == null && (row.ExternalId?.StartsWith("inv10:",StringComparison.Ordinal) != true || !ids.Add(row.ExternalId)))
                return clean;
            history.Add(row);
        }
        if (instrumentDigests != null)
        {
            var valid=history.GroupBy(t=>t.Ticker).Where(g=>g.Key!=null &&
                instrumentDigests.GetValueOrDefault(g.Key)==Digest(g)).Select(g=>g.Key!).ToHashSet(StringComparer.Ordinal);
            history.RemoveAll(t=>t.Ticker==null || !valid.Contains(t.Ticker));
            var payments=reference.Entries.Where(e=>valid.Contains(e.Ticker)).ToArray();
            clean=clean with {
                InvestorPayments=payments.Length==0 ? null : reference with { Entries=payments, CoveredSymbols=valid },
                InvestorRdbBalances=balances.Where(p=>valid.Contains(p.Key.Item2)).ToDictionary()
            };
            if(history.Any(t=>string.IsNullOrEmpty(t.ExternalId) || !ids.Add(t.ExternalId))) return clean;
        }
        else if (history.Count == 0 || Digest(history) != digest) return clean;
        var symbols = history.Select(t => t.Ticker).ToHashSet(StringComparer.Ordinal);
        if (instrumentDigests==null && (balances.Keys.Any(k => !symbols.Contains(k.Item2)) ||
            reference.Entries.Any(e => !symbols.Contains(e.Ticker)))) return clean;
        var accepted = instrumentDigests==null ? clean with { InvestorPayments = reference, InvestorRdbBalances = balances } : clean;
        if (conversions.Length == 0) return accepted;
        var transactions = history.ToDictionary(t => t.ExternalId!,StringComparer.Ordinal);
        var legs = new List<PortfolioTransaction>();
        foreach (var pair in conversions)
        {
            var day = pair.Day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            if (!transactions.TryGetValue(pair.SaleExternalId,out var sale) ||
                !transactions.TryGetValue(pair.PurchaseExternalId,out var purchase) ||
                !Matches(sale,"Venda",day,pair.TotalBrl) || !Matches(purchase,"Compra",day,pair.TotalBrl) ||
                string.Equals(sale.Ticker!.Trim(),purchase.Ticker!.Trim(),StringComparison.OrdinalIgnoreCase) ||
                Math.Abs((decimal)sale.TotalBrl - (decimal)purchase.TotalBrl) > 0.01m ||
                history.Any(t => t.Date == day && t.Group == "Conversão")) return accepted;
            legs.Add(sale);
            legs.Add(purchase);
        }
        return accepted with { InvestorConversions = new(legs) };
    }

    private static bool Matches(PortfolioTransaction row, string type, string day, decimal amount)
        => row.Group == "Negociação" && row.Type == type && row.Date == day && row.Status == "Confirmado" &&
           !string.IsNullOrWhiteSpace(row.Ticker) && row.Quantity is > 0 && row.FeesBrl == 0 && row.Currency == "BRL" &&
           row.TotalBrl is > 0 and < (double)decimal.MaxValue && Math.Abs((decimal)row.TotalBrl - amount) <= 0.01m;

    private static void ValidateStatement(BankMark mark, PortfolioTransaction[] rows)
    {
        if (mark.Statement is not { } statement) return;
        var history = rows.Where(t => t.Ticker == mark.Symbol &&
            string.CompareOrdinal(t.Date, mark.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) <= 0).ToArray();
        if (statement.Closes == null || statement.Withheld == null ||
            statement.Closes.Any(c => c.Day == default || c.Day >= mark.Day || c.NetBrl < 0 || c.GrossBrl != null) ||
            statement.Closes.DistinctBy(c => c.Day).Count() != statement.Closes.Count ||
            statement.Withheld.DistinctBy(w => w.ExternalId).Count() != statement.Withheld.Count)
            throw new InvalidDataException("Invalid statement history");
        foreach (var w in statement.Withheld)
        {
            var debit = w.Reinvested ? w.GrossBrl - w.NetBrl : w.GrossBrl;
            if (string.IsNullOrEmpty(w.ExternalId) || w.GrossBrl <= 0 || w.NetBrl < 0 || w.IrBrl < 0 || w.IofBrl < 0 ||
                Math.Abs(w.GrossBrl - w.NetBrl - w.IrBrl - w.IofBrl) > 0.0001 ||
                history.Count(t => t.ExternalId == w.ExternalId && t.Type == "Venda" && Math.Abs(t.TotalBrl - debit) < 0.0001) != 1)
                throw new InvalidDataException("Invalid withholding");
        }
        if (statement.Opening is { } opening &&
            (string.IsNullOrEmpty(opening.ExternalId) || opening.PrincipalBrl is <= 0 || opening.GrossBrl is <= 0 ||
             history.Count(t => t.ExternalId == opening.ExternalId && t.Type == "Compra" &&
               (opening.Acquired == null || opening.Acquired <= DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture))) != 1))
            throw new InvalidDataException("Invalid opening lot");
    }
}
