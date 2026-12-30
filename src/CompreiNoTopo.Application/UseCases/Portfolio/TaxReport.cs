using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Ledger values are for tracing operations only, never a tax basis or an amount due.
public sealed record TaxSale(string Date, string Status, decimal? RecordedBrl, decimal? FeesBrl);
public sealed record TaxSource(string Product, string? Ticker, string? Contract = null, string? Institution = null,
    int? Month = null, string? Kind = null, string? Date = null, string? Statement = null,
    string? Payer = null, string? Mode = null, List<TaxSale>? Sales = null, decimal? RecordedBrl = null);
public sealed record TaxMonth(int Month, int Sales, decimal? RecordedBrl);
// Metadata and balances for the declaration. Never supply a current market quote
// or the internal contract key as historical cost or as the policy number.
public sealed record TaxProperty(string? Name = null, string? Currency = null, string? Issuer = null,
    decimal? Opening = null, decimal? Closing = null, decimal? Units = null);
public sealed record TaxLine(string Title, string Status, string Detail, string Copy, decimal? AmountBrl = null)
{
    public TaxProperty? Property { get; init; }
    public decimal? RecordedIncome { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaxPayment? Payment { get; init; }
    public string? DocumentUrl { get; init; }
    public TaxSource? Origin { get; init; }
}
public sealed record TaxSection(string Title, string Empty, List<TaxLine> Rows, string Csv);
public sealed record TaxReport(int Year, int Exercise, int[] Years, string Version, string Notice,
    long Revision, TaxSection[] Sections)
{
    public TaxAssessment? Assessment { get; init; }
    public decimal? AnnualSalesBrl { get; init; }

    static decimal? RecordedTotal(IEnumerable<decimal?> source)
    {
        decimal? total = null;
        foreach (var amount in source)
        {
            if (amount == null) return null;
            try { total = (total ?? 0) + amount.Value; }
            catch (OverflowException) { return null; }
        }
        return total;
    }

    public DateOnly AsOf { get; init; }
    public TaxMonth[] Calendar { get; init; } = [];
    public string? ReconciliationTemplate { get; init; }
    internal static string Field(string value)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (text.TrimStart() is [('=' or '+' or '-' or '@'), ..]) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    public static TaxReport Build(PortfolioSnapshot data, string uid, int year, DateOnly today, TaxInputs? inputs = null,
        PortfolioReleases? releases = null, IReadOnlyDictionary<string, string?>? fundKinds = null)
    {
        data.RequireComplete(uid).RequireCurrent(releases);
        if (data.Assets.Any(a => a.OwnerId != uid) || data.CustomProducts.Any(p => p.OwnerId != uid)
            || data.Transactions.Any(t => t.OwnerId != uid))
            throw new PortfolioConflictException("Carteira inconsistente.");
        const string version = "IRPF-08.v1";
        var monthly = new List<TaxLine>();
        var operations = new List<TaxLine>();
        var annual = new List<TaxLine>();
        var income = new List<TaxLine>();
        var earliest = Math.Min(year, today.Year - 5);
        var known = data.Transactions.Select(t => (t.AssetClass, t.Ticker, t.CustomProductId)).ToHashSet();
        var history = new List<(PortfolioTransaction Tx, DateOnly Day)>();
        var contracted = TaxContracts.Resolver(data);
        foreach (var tx in data.Transactions)
        {
            if (!DateOnly.TryParseExact(tx.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new PortfolioConflictException("Data de lançamento inválida. Revise o extrato.");
            if (day > today) continue;
            earliest = Math.Min(earliest, day.Year);
            if (day.Year <= year) history.Add((contracted(tx), day));
        }
        var supported = TaxRules.Supports(year);
        inputs ??= TaxInputs.Empty;
        if (inputs.Executions.Length > 0)
        {
            // Forget corrections orphaned by a deletion, but keep valid fees in other years.
            var ids = data.Transactions.Where(t => TaxInputs.Market(t.AssetClass) && t.Type is "Compra" or "Venda")
                .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            inputs = inputs with { Executions = inputs.Executions.Where(e => ids.Contains(e.Transaction)).ToArray() };
        }
        var cut = year == today.Year ? today : new DateOnly(year, 12, 31);
        var existingRights = history.Where(h => TaxInputs.Market(h.Tx.AssetClass)).Select(h => TaxInputs.Symbol(h.Tx.Ticker)).ToHashSet();
        if (supported)
            foreach (var right in inputs.Supplement(uid))
            {
                var date = DateOnly.ParseExact(right.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (date <= cut && !existingRights.Contains(right.Ticker!)) history.Add((right, date));
            }
        var calc = supported ? new TaxCalculation(history, year, inputs, cut, fundKinds) : null;
        var products = data.CustomProducts.ToLookup(p => p.Id);
        var instruments = data.Assets.ToLookup(a => (a.AssetClass, a.Ticker, a.CustomProductId));
        var unsupported = year != 2025 ? "Exercício sem regra homologada para declaração. " : "";
        foreach (var group in history.GroupBy(x => (x.Tx.AssetClass, x.Tx.Ticker, x.Tx.CustomProductId))
                     .OrderBy(g => g.Key.Ticker, StringComparer.Ordinal).ThenBy(g => g.Key.CustomProductId, StringComparer.Ordinal))
        {
            var (kind, ticker, contract) = group.Key;
            var product = contract == null ? null : products[contract].FirstOrDefault();
            var title = string.Join(" · ", new[] { kind, ticker, product?.Name, product?.Institution, contract }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            var origin = new TaxSource(kind, ticker, contract, product?.Institution);
            var missingContract = kind == "Renda Fixa" && (string.IsNullOrWhiteSpace(contract) || product == null || products[contract].Count() != 1);
            var current = group.Where(x => x.Day.Year == year).ToList();
            var trades = group.Where(x => x.Tx.Type is "Compra" or "Venda").OrderBy(x => x.Day).ToList();
            var fixedIncome = kind is "Renda Fixa" or "Tesouro";
            var paper = kind == "Renda Fixa" && TaxContracts.Paper(data, ticker, contract) is { } terms &&
                FixedIncomeYieldEngine.PaysInterest(terms) ? terms : null;
            var amortizes = FixedIncomeYieldEngine.Amortizes(paper);
            var payments = paper == null ? [] : TaxContracts.Payments(data, paper, group.Select(x => x.Tx), cut);
            var returned = group.Where(x => amortizes && x.Tx.Type == FixedIncomeYieldEngine.Amortization).Sum(x => x.Tx.TotalBrl);
            // A paper that pays on the way is followed in reais. It needs no units while nothing was redeemed.
            var unsold = paper != null && trades.Count > 0 && trades.All(x => x.Tx.Type == "Compra");
            var repaid = unsold && returned > 0 && returned >= trades.Sum(x => x.Tx.TotalBrl) - 0.005;
            var uncertain = missingContract || group.Any(x => x.Tx.Status != "Confirmado" || x.Tx.Type is not
                ("Compra" or "Venda" or "Dividendo" or "JCP" or "Rendimento") &&
                !(amortizes && x.Tx.Type == FixedIncomeYieldEngine.Amortization));
            decimal units = 0;
            foreach (var (tx, _) in unsold ? [] : trades)
            {
                if (tx.Quantity is not > 0 || !double.IsFinite(tx.Quantity.Value) || tx.Quantity >= (double)decimal.MaxValue)
                {
                    uncertain = true;
                    continue;
                }
                if ((decimal)tx.Quantity.Value == 0) { uncertain = true; continue; }
                try { units += (tx.Type == "Compra" ? 1 : -1) * (decimal)tx.Quantity.Value; }
                catch (OverflowException) { uncertain = true; break; }
                if (units < 0) uncertain = true;
            }
            var redeemed = trades.Any(x => x.Tx.Type == "Venda" && x.Day.Year == year);
            var situation = uncertain || trades.Count == 0 ? "Histórico insuficiente"
                : repaid ? "Principal devolvido por inteiro nos lançamentos"
                : unsold ? returned > 0 ? "Principal devolvido em parte nos lançamentos" : "Posição nos lançamentos"
                : units == 0 ? "Posição zerada nos lançamentos"
                : redeemed ? "Saída parcial registrada" : "Posição nos lançamentos";
            var instruction = fixedIncome
                ? "Confira contrato, emissor, CNPJ da instituição, saldos e retenções no informe. Sem saldo declaratório."
                : "Confira modalidade, custódia e custo de aquisição. Sem saldo declaratório.";
            var detail = unsupported + situation + ". " + instruction;
            if (missingContract) detail += " Contrato não identificado de forma unívoca. Não consolide por emissor.";
            if (fixedIncome && (unsold ? repaid : units == 0) && !uncertain && trades.Count > 0)
                detail += " Confirme vencimento ou resgate total no informe. Não equivale a imposto zero.";
            if (kind != "Direitos" && (current.Count > 0 || units != 0 || uncertain || unsold && !repaid) &&
                !(current.Count == 0 && calc?.ClosedBeforeYear(kind, ticker) == true))
            {
                var asset = instruments[(kind, ticker!, contract)].FirstOrDefault();
                annual.Add(new(title, year != 2025 ? "unapproved" : "incomplete", detail, title + " — " + detail)
                {
                    Origin = origin,
                    Property = new(missingContract ? null : product?.Name ?? asset?.Name,
                        group.Select(x => x.Tx.Currency).Distinct().Count() == 1 ? group.First().Tx.Currency : null)
                });
            }

            foreach (var (tx, day) in current.Where(x => x.Tx.Type is "Dividendo" or "JCP" or "Rendimento"
                         || fixedIncome && x.Tx.Type == "Venda" || amortizes && x.Tx.Type == FixedIncomeYieldEngine.Amortization))
            {
                var label = $"{day:dd/MM/yyyy} · {title} · {tx.Type}";
                var payment = tx.Status == "Confirmado" && tx.Currency == "BRL" ? payments.GetValueOrDefault(tx.Id) : null;
                var note = unsupported + "Confira natureza, rendimento e IRRF com a fonte pagadora. Valor da operação não comprova rendimento." +
                    (payment == null ? "" : TaxContracts.Explain(payment));
                income.Add(new(label, "incomplete", note, label + " — " + note)
                {
                    Payment = payment,
                    RecordedIncome = tx.Type == FixedIncomeYieldEngine.Amortization ? payment is { IncomeBrl: > 0 } ? payment.IncomeBrl : null
                        : tx.Type != "Venda" && tx.Currency == "BRL" && tx.Status == "Confirmado" &&
                        tx.TotalBrl is > 0 and <= 1e12 ? decimal.Round((decimal)tx.TotalBrl, 2) : null,
                    Origin = origin with
                    {
                        Month = day.Month,
                        Date = tx.Date,
                        Kind = fixedIncome && tx.Type == "Venda" ? "Resgate a conferir" : tx.Type
                    }
                });
            }
            if (!TaxInputs.Market(kind) && kind != "Direitos") continue;
            trades.RemoveAll(x => calc?.IsTransfer(x.Tx) == true);
            foreach (var (tx, day) in trades.Where(x => x.Day.Year == year))
            {
                var br = CultureInfo.GetCultureInfo("pt-BR");
                string Value(double value) => tx.Status == "Confirmado" && tx.Currency == "BRL" &&
                    double.IsFinite(value) && value >= 0 ? value.ToString("C2", br) : "a conferir";
                var label = $"{day:dd/MM/yyyy} · {title} · {tx.Type}";
                var quantity = tx.Quantity is > 0 && double.IsFinite(tx.Quantity.Value)
                    ? tx.Quantity.Value.ToString("0.########", br) : "a conferir";
                var amount = tx.TotalBrl > 0 ? Value(tx.TotalBrl) : "a conferir";
                var note = $"{tx.Status} · Quantidade {quantity} · Valor registrado {amount} · Despesas {Value(tx.FeesBrl)}.{calc?.Note(tx)} Confira a modalidade e o IRRF na nota.";
                operations.Add(new(label, "incomplete", note, label + " — " + note)
                {
                    Origin = origin with { Month = day.Month, Date = tx.Date, Kind = tx.Type }
                });
            }
            foreach (var month in trades.Where(x => x.Day.Year == year && x.Tx.Type == "Venda").GroupBy(x => x.Day.Month).OrderBy(g => g.Key))
            {
                var label = $"{month.Key:00}/{year} · {title}";
                var note = $"{month.Count()} venda(s) registrada(s). " + unsupported +
                    "Confira a modalidade, os custos e o IRRF na nota. A estimativa mensal é auxiliar.";
                var sales = month.OrderBy(x => x.Day).Select(x =>
                {
                    var tx = x.Tx;
                    decimal? Read(double value) => tx.Status == "Confirmado" && tx.Currency == "BRL"
                        && double.IsFinite(value) && value >= 0 && value < (double)decimal.MaxValue
                        ? Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero) : null;
                    return new TaxSale(tx.Date, tx.Status, tx.TotalBrl > 0 ? Read(tx.TotalBrl) : null, Read(tx.FeesBrl));
                }).ToList();
                monthly.Add(new(label, "unapproved", note, label + " — " + note)
                {
                    Origin = origin with { Month = month.Key, Kind = "Venda", Sales = sales, RecordedBrl = RecordedTotal(sales.Select(s => s.RecordedBrl)) }
                });
            }
        }
        foreach (var asset in data.Assets.Where(a => !known.Contains((a.AssetClass, a.Ticker, a.CustomProductId))))
        {
            var title = asset.AssetClass + " · " + asset.Ticker;
            var note = unsupported + "Posição atual sem histórico anual. Confira o informe.";
            annual.Add(new(title, "incomplete", note, title + " — " + note)
            {
                Origin = new(asset.AssetClass, asset.Ticker, asset.CustomProductId),
                Property = new(asset.Name, asset.Currency)
            });
        }

        var asOf = cut;
        var assessment = calc?.Finish(cut);
        if (calc != null && inputs.Rights.Any(r => existingRights.Contains(TaxInputs.Symbol(r.Ticker))))
            calc.Events.Add(new("Direitos já presentes no extrato", "incomplete",
                "Desconsiderei os direitos importados com código já lançado. Confira as execuções.",
                "Revise as sobreposições em Direitos."));
        var periods = monthly.SelectMany(line => line.Origin!.Sales!.Select(sale =>
            (line.Origin.Month, sale.RecordedBrl))).ToLookup(x => x.Month);
        var calendar = Enumerable.Range(1, asOf.Month).Select(m =>
        {
            var values = periods[m].Select(x => x.RecordedBrl).ToArray();
            return new TaxMonth(m, values.Length, RecordedTotal(values));
        }).ToArray();
        TaxSection Section(string name, string empty, List<TaxLine> lines)
        {
            var csv = "Ano;Exercício;Versão;Seção;Item;Estado;Detalhe;Quantidade;Valor fiscal BRL\r\n" +
                string.Concat(lines.Select(l => $"{year};{year + 1};{version};{Field(name)};{Field(l.Title)};{l.Status};{Field(l.Detail)};;\r\n"));
            return new(name, empty, lines, csv);
        }
        return new(year, year + 1, Enumerable.Range(earliest, today.Year - earliest + 1).Reverse().ToArray(), version,
            unsupported + "Revisão necessária. Estimativas para residentes no Brasil, antes de créditos e IRRF. Sem emissão de DARF. Confira os informes oficiais.",
            data.Coverage!.Revision, [
                Section("Renda variável", "Sem vendas identificadas nas classes monitoradas. Confira o extrato.", monthly),
                Section("Bens e Direitos", "Sem posições identificadas para conferência.", annual),
                Section("Rendimentos", "Sem eventos identificados. Confira os informes.", income),
                Section("Negócios", "Sem compras ou vendas nas classes monitoradas.",
                    operations.OrderByDescending(x => x.Origin!.Date, StringComparer.Ordinal).ToList()),
                .. calc == null ? Array.Empty<TaxSection>() : new[] { Section("Apuração", "Sem vendas ou saldos a transportar.", calc.Results),
                    Section("Eventos", "Sem eventos societários no ano.", calc.Events) }
            ])
        {
            Calendar = calendar,
            AsOf = asOf,
            Assessment = assessment,
            AnnualSalesBrl = RecordedTotal(calendar.Where(m => m.Sales > 0).Select(m => m.RecordedBrl))
        };
    }
}
