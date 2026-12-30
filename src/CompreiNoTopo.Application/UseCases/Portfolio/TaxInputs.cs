using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record TaxOpening(int Year, string Mode, [property: JsonRequired] decimal Loss);
public sealed record TaxExecution(string Transaction, decimal? Fees, string? Broker, int? Order);
public sealed record TaxRight(string Reference, string Date, string Ticker, string Kind,
    int Quantity, [property: JsonRequired] decimal Gross, [property: JsonRequired] decimal Fees);
public sealed record TaxInputs([property: JsonRequired] long Version, [property: JsonRequired] bool EstimateFees,
    TaxOpening[] Openings, TaxExecution[] Executions, TaxRight[] Rights)
{
    public TaxReceipt[] Receipts { get; init; } = [];
    public static readonly TaxInputs Empty = new(0, false, [], [], []);
    public static bool Market(string product) => product is "Ações BR" or "FIIs" or "ETFs" or "BDRs" or PortfolioConstants.ListedFunds;
    public static string Symbol(string? ticker)
    {
        var code = ticker?.Trim().ToUpperInvariant() ?? "";
        return code.Length is >= 6 and <= 8 && code.EndsWith('F') && char.IsDigit(code[^2]) ? code[..^1] : code;
    }
    public static bool IsRight(string symbol) =>
        symbol.Length == 5 && symbol[4] is '1' or '2' && symbol[..4].All(char.IsAsciiLetterOrDigit);

    public void Validate(PortfolioSnapshot snapshot, DateOnly today)
    {
        static bool Money(decimal n) => n is >= 0 and <= 999999999999.99m && decimal.Round(n, 2) == n;
        static bool Text(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 80 && s.Trim() == s && !s.Any(char.IsControl);
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }
        Require(Version is >= 0 and < 9007199254740991 && Openings is { Length: <= 6 } && Executions is { Length: <= 4000 } &&
            Rights is { Length: <= 1000 } && JsonSerializer.SerializeToUtf8Bytes(this).Length < 700000,
            "Confira o tamanho e os campos do arquivo.");
        Require(Receipts is { Length: <= 24 } && Receipts.All(r => r != null &&
            TaxRules.Supports(r.Year) && r.Month is >= 1 and <= 12 && new DateOnly(r.Year, r.Month, 1) <= today &&
            new[] { r.Common, r.DayTrade, r.Fii, r.Paid, r.OpeningSmall }.All(n => !n.HasValue || Money(n.Value)) &&
            (r.OpeningSmall == null || r.Month == 1 && r.OpeningSmall < TaxRules.DarfMinimum)) &&
            Receipts.DistinctBy(r => (r.Year, r.Month)).Count() == Receipts.Length,
            "Revise o mês, as retenções, o principal e o saldo inferior ao mínimo.");
        Require(Openings.All(o => o != null && o.Year is 2025 or 2026 && o.Year <= today.Year &&
            o.Mode is "common" or "day_trade" or "fii" && Money(o.Loss)) &&
            Openings.DistinctBy(o => (o.Year, o.Mode)).Count() == Openings.Length,
            "Informe um único prejuízo inicial por ano e modalidade.");
        var ids = snapshot.Transactions.Where(t => Market(t.AssetClass) && t.Type is "Compra" or "Venda")
            .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        Require(Executions.All(e => e != null && Text(e.Transaction) && ids.Contains(e.Transaction)
            && (e.Fees == null || Money(e.Fees.Value))
            && (e.Broker == null && e.Order == null || Text(e.Broker) && e.Order is > 0 and <= 1000000)) &&
            Executions.DistinctBy(e => e.Transaction).Count() == Executions.Length,
            "Confira as operações, taxas e a ordem das execuções da nota.");
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stock = new Dictionary<string, int>();
        var ledger = snapshot.Transactions.Where(t => Market(t.AssetClass) && IsRight(Symbol(t.Ticker)))
            .Select(t => Symbol(t.Ticker)).ToHashSet();
        foreach (var r in Rights)
        {
            Require(r != null && Text(r.Reference) && refs.Add(r.Reference) && Text(r.Ticker)
                && r.Ticker == r.Ticker.ToUpperInvariant() && IsRight(Symbol(r.Ticker))
                && DateOnly.TryParseExact(r.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && date.Year is 2025 or 2026 && date <= today && r.Quantity is > 0 and <= 100000000
                && Money(r.Gross) && Money(r.Fees)
                && (r.Kind is "grant" or "expire" ? r.Gross == 0 && r.Fees == 0 :
                    r.Kind is "buy" or "sell" && r.Gross > 0),
                "Revise o código do direito, data, quantidade, valores e referência única de cada execução.");
        }
        foreach (var r in Rights.OrderBy(r => r.Date, StringComparer.Ordinal).ThenBy(r => r.Kind is "sell" or "expire"))
        {
            var ticker = Symbol(r.Ticker);
            Require(!ledger.Contains(ticker), "Este direito já aparece no extrato. Confira a origem para evitar duplicidade.");
            var quantity = (long)stock.GetValueOrDefault(ticker) + (r.Kind is "grant" or "buy" ? r.Quantity : -r.Quantity);
            Require(quantity is >= 0 and <= int.MaxValue, "Confira o saldo de direitos antes da venda ou vencimento.");
            stock[ticker] = (int)quantity;
        }
    }

    public IEnumerable<PortfolioTransaction> Supplement(string uid)
    {
        foreach (var r in Rights)
            yield return new("right:" + r.Reference, uid, r.Date, "Direitos",
                r.Kind switch { "grant" => "Crédito de direito", "buy" => "Compra", "sell" => "Venda", _ => "Vencimento de direito" },
                Symbol(r.Ticker), "Direitos", r.Quantity, null, (double)r.Gross, (double)r.Fees, "Confirmado", "");
    }
}
public sealed record TaxUpdate(int Year, [property: JsonRequired] long Revision, TaxInputs Inputs);
