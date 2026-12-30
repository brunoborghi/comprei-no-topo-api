using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Documents are request-local. No operational balance or market quote is a fiscal input.
public sealed record Statement15(string Id, string Product, string Ticker, string? Contract,
    string Broker, string Issuer, string PreviousDocument, decimal? PreviousBrl,
    decimal? OpeningBrl, decimal? ClosingBrl, decimal? IncomeBrl, decimal? WithheldBrl,
    decimal? OpeningUnits = null, decimal? ClosingUnits = null);
public sealed record Entry15(string Statement, string? Transaction, string Note, string Execution,
    DateTimeOffset At, string Kind, string Mode, string Market, decimal? CostBrl,
    decimal? FeesBrl, decimal? WithheldBrl, decimal? IncomeBrl, string? Payer = null,
    string? Nature = null, string? FxSource = null, string? Transfer = null, decimal? Units = null, decimal? GrossBrl = null);
public sealed record Adjustment15(string Statement, int Month, string Mode, string Document,
    decimal? PriorLossBrl, decimal? CreditBrl, decimal? OffsetBrl, decimal? PaidBrl);
public sealed record TaxFile15(int Year, [property: System.Text.Json.Serialization.JsonRequired] long Revision, string Residence, Statement15[] Statements,
    Entry15[] Entries, Adjustment15[] Adjustments);

public static class TaxReconciliation
{
    const string Version = "IRPF-15.v1";
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
    static readonly string[] Products = ["Ações BR","FIIs","ETFs","BDRs","Previdência / Outros",
        "Renda Fixa","Tesouro","Stocks EUA","REITs","ETFs Internacionais","Cripto"];
    static bool Missing(params string?[] values) => values.Any(string.IsNullOrWhiteSpace);
    static bool InvalidText(params string?[] values) => values.Any(v => v != null && (v.Length > 96 || v.Trim() != v || v.Any(char.IsControl)));
    static string Money(decimal? value) => value?.ToString("N2", Br) ?? "pendente";
    static bool CustodyUnits(string product) => product is not ("Renda Fixa" or "Tesouro" or "Previdência / Outros");
    static bool Market(string product) => product is "Ações BR" or "FIIs" or "ETFs" or "BDRs";
    static bool Enabled(int year, string product, string? selection) => year is 2025 or 2026 && Products.Contains(product)
        && (selection == null || selection.Split(';').Contains($"{year}/{product}"));
    static bool Identifier(string? s) => s is { Length: 14 } && s.All(char.IsAsciiDigit);
    static string Day(Entry15 e) => TimeZoneInfo.ConvertTimeBySystemTimeZoneId(e.At, "America/Sao_Paulo")
        .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string Template(PortfolioSnapshot data, int year, DateOnly? through = null)
    {
        var rows = data.Transactions.Where(t => t.Date.StartsWith($"{year}-", StringComparison.Ordinal)
                && (through == null || string.CompareOrdinal(t.Date, through.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) <= 0))
            .Select(TaxContracts.Resolver(data)).Select(t => new
            {
                transaction = t.Id,
                ticker = t.Ticker,
                product = t.AssetClass,
                contract = t.CustomProductId,
                day = t.Date,
                kind = t.Type,
                statement = "",
                note = "",
                execution = "",
                at = "",
                mode = "",
                market = "",
                grossBrl = (decimal?)null,
                costBrl = (decimal?)null,
                feesBrl = (decimal?)null,
                withheldBrl = (decimal?)null,
                incomeBrl = (decimal?)null,
                payer = "",
                nature = "",
                fxSource = "",
                units = (decimal?)null,
                transfer = ""
            });
        return JsonSerializer.Serialize(new
        {
            year,
            revision = data.Coverage!.Revision,
            residence = "",
            statements = new[]{new {id="", product="", ticker="", contract="", broker="", issuer="",
                previousDocument="",previousBrl=(decimal?)null,openingBrl=(decimal?)null,closingBrl=(decimal?)null,
                incomeBrl=(decimal?)null,withheldBrl=(decimal?)null,openingUnits=(decimal?)null,closingUnits=(decimal?)null}},
            entries = rows,
            adjustments = Array.Empty<Adjustment15>()
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static TaxReport Build(PortfolioSnapshot snapshot, string uid, TaxFile15 file, DateOnly today, string? selection = null, TaxInputs? inputs = null,
        PortfolioReleases? releases = null, IReadOnlyDictionary<string, string?>? fundKinds = null)
    {
        var year = file.Year;
        if (year < 1900 || year > today.Year || year == today.Year && year != 2026 || file.Statements is not { Length: > 0 and <= 2000 } ||
            file.Entries is not { Length: <= 20000 } || file.Adjustments is not { Length: <= 20000 } ||
            file.Statements.Any(s => s == null || Missing(s.Id, s.Product, s.Ticker) || InvalidText(s.Id, s.Broker, s.Issuer, s.Ticker, s.Product, s.Contract, s.PreviousDocument)) ||
            file.Entries.Any(e => e == null || Missing(e.Statement) || InvalidText(e.Note, e.Execution, e.Mode, e.Market, e.Nature, e.Payer, e.Transfer, e.FxSource) || e.At == default || string.CompareOrdinal(Day(e), today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) > 0 || !Day(e).StartsWith($"{year}-", StringComparison.Ordinal)) ||
            file.Adjustments.Any(a => a == null || a.Month is < 1 or > 12 || year == today.Year && a.Month > today.Month || Missing(a.Statement, a.Mode, a.Document) || InvalidText(a.Mode, a.Document)))
            throw new InvalidDataException();
        var legacy = TaxReport.Build(snapshot, uid, year, today, inputs, releases, fundKinds);
        var period = year == today.Year ? "Parcial até " + today.ToString("dd/MM", Br) : "31/12";
        if (file.Revision != legacy.Revision) throw new PortfolioConflictException("A carteira mudou. Atualize a conferência.");
        if (selection == "off") return legacy;
        var statements = file.Statements;
        if (file.Entries.Any(e => e.At.Offset != TimeSpan.FromHours(-3))) throw new InvalidDataException();
        if (statements.DistinctBy(s => s.Id).Count() != statements.Length ||
           statements.DistinctBy(s => (s.Product, s.Ticker, s.Contract, s.Broker, s.Issuer)).Count() != statements.Length)
            throw new InvalidDataException();
        var ids = statements.Select(s => s.Id).ToHashSet();
        if (file.Entries.Any(e => !ids.Contains(e.Statement)) || file.Adjustments.Any(a => !ids.Contains(a.Statement)))
            throw new InvalidDataException();
        var contracted = TaxContracts.Resolver(snapshot);
        var ledger = snapshot.Transactions.Where(t => t.Date.StartsWith($"{year}-", StringComparison.Ordinal)
            && string.CompareOrdinal(t.Date, legacy.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) <= 0)
            .Select(contracted).ToDictionary(t => t.Id);
        var entries = file.Entries.ToLookup(e => e.Statement);
        var linked = file.Entries.Where(e => !Missing(e.Transaction)).ToLookup(e => e.Transaction!);
        var missingKeys = ledger.Values.Where(t => !linked.Contains(t.Id)).Select(t => (t.AssetClass, t.Ticker, t.CustomProductId ?? "")).ToHashSet();
        var transfers = file.Entries.Where(e => !Missing(e.Transfer)).ToLookup(e => e.Transfer!);
        var brokers = statements.ToDictionary(s => s.Id);
        var notes = file.Entries.ToLookup(e => (brokers[e.Statement].Broker, e.Note, e.Execution));
        var controls = file.Adjustments.ToLookup(a => a.Statement);
        List<TaxLine> monthly = [], balances = [], memory = [], income = [], credits = [], pending = [];
        static void Add(List<TaxLine> target, string name, string text, TaxSource origin, string state = "unapproved") =>
            target.Add(new(name, state, text, name + " — " + text) { Origin = origin });
        var declared = statements.Select(s => (s.Product, s.Ticker, s.Contract ?? "")).ToHashSet();
        foreach (var prior in snapshot.Transactions.Select(contracted)
            .Where(t => string.CompareOrdinal(t.Date, $"{year}-01-01") < 0 && t.Type is "Compra" or "Venda")
            .DistinctBy(t => (t.AssetClass, t.Ticker, t.CustomProductId ?? "")))
        {
            if (!declared.Contains((prior.AssetClass, prior.Ticker ?? "", prior.CustomProductId ?? "")))
                Add(pending, $"{prior.AssetClass} · {prior.Ticker} · {prior.CustomProductId}",
                    "Histórico anterior sem informe. Confira a abertura ou documente o encerramento anterior.",
                    new(prior.AssetClass, prior.Ticker, prior.CustomProductId), "incomplete");
        }
        foreach (var tx in ledger.Values.Where(t => !linked.Contains(t.Id)))
            Add(pending, $"{tx.AssetClass} · {tx.Ticker} · {tx.Date}", "Lançamento sem vínculo documental.",
                new(tx.AssetClass, tx.Ticker, tx.CustomProductId, Month: int.Parse(tx.Date.AsSpan(5, 2), CultureInfo.InvariantCulture),
                    Kind: tx.Type, Date: tx.Date), "incomplete");
        foreach (var s in statements.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            var label = $"{s.Product} · {s.Ticker}{(Missing(s.Contract) ? "" : " · " + s.Contract)} · {s.Broker} · emissor {s.Issuer} · informe {s.Id}";
            var origin = new TaxSource(s.Product, s.Ticker, s.Contract, s.Broker, Statement: s.Id);
            var errors = new SortedSet<string>(StringComparer.Ordinal);
            if (!Enabled(year, s.Product, selection) || file.Residence != "BR")
            {
                Add(pending, label, "Exercício, residência ou produto sem regra de conferência habilitada.", origin, "unapproved");
                continue;
            }
            var foreign = s.Product is "Stocks EUA" or "REITs" or "ETFs Internacionais";
            var fixedIncome = s.Product is "Renda Fixa" or "Tesouro";
            if (Missing(s.Broker, s.Issuer, s.PreviousDocument) || s.PreviousDocument == s.Id ||
                !foreign && s.Product != "Cripto" && (!Identifier(s.Broker) || !Identifier(s.Issuer)))
                errors.Add("Identificação da instituição, emissor ou documento anterior insuficiente");
            if (!CustodyUnits(s.Product) && Missing(s.Contract)) errors.Add("Contrato ausente");
            if (s.PreviousBrl is not >= 0 || s.OpeningBrl is not >= 0 || s.ClosingBrl is not >= 0 ||
                s.IncomeBrl is not >= 0 || s.WithheldBrl is not >= 0) errors.Add("Informe incompleto");
            if (CustodyUnits(s.Product) && s.OpeningUnits == 0 && s.OpeningBrl > 0) errors.Add("Abertura sem unidades para o custo informado");
            if (s.PreviousBrl != s.OpeningBrl) errors.Add($"Abertura informada R$ {Money(s.OpeningBrl)} divergente do documento anterior");
            var units = s.OpeningUnits;
            if (CustodyUnits(s.Product) && (units is not >= 0 || s.ClosingUnits is not >= 0)) errors.Add("Custódia incompleta");
            decimal? basis = s.PreviousBrl, earned = 0, withheld = 0;
            var rows = entries[s.Id].OrderBy(Day).ThenBy(e => e.At).ThenBy(e => e.Execution, StringComparer.Ordinal).ToArray();
            if (missingKeys.Contains((s.Product, s.Ticker, s.Contract ?? ""))) errors.Add("Movimento sem nota");
            foreach (var e in rows)
            {
                var day = Day(e);
                var movement = origin with { Month = e.At.Month, Kind = e.Kind, Date = day, Payer = e.Payer, Mode = e.Mode };
                var reference = $"{label} · {day} · {e.Note}/{e.Execution}";
                var transfer = e.Kind is "transfer_in" or "transfer_out";
                var trade = e.Kind is "Compra" or "Venda";
                var proceeds = e.Kind is "Dividendo" or "JCP" or "Rendimento";
                var corporate = e.Kind is "Desdobramento" or "Grupamento" or "Bonificação" or "Amortização";
                var ok = !Missing(e.Note, e.Execution, e.Kind, e.Mode, e.Market) &&
                    notes[(s.Broker, e.Note, e.Execution)].Count() == 1 &&
                    e.FeesBrl is >= 0 && e.WithheldBrl is >= 0 && e.IncomeBrl is >= 0 && e.CostBrl is >= 0 &&
                    (!foreign || (!Missing(e.FxSource) && e.FxSource!.StartsWith("document:", StringComparison.Ordinal) && e.FxSource.Length > 9));
                if (trade && !Market(s.Product) && e.Mode != "investment" || proceeds && e.Mode != "income" ||
                   corporate && e.Mode != "corporate" || transfer && e.Mode != "transfer") ok = false;
                if (trade && Market(s.Product) && e.Mode is not ("common" or "day_trade")) ok = false;
                if (e.Mode == "day_trade" && (!trade || !Market(s.Product))) ok = false;
                decimal? delta = 0, qty = 0;
                if (transfer)
                {
                    var pair = transfers[e.Transfer ?? ""].Take(3).ToArray();
                    ok &= e.IncomeBrl == 0 && e.FeesBrl == 0 && e.WithheldBrl == 0 && e.CostBrl > 0;
                    ok &= Missing(e.Transaction) && pair.Length == 2 && pair.Any(x => x.Kind != e.Kind && x.Kind is "transfer_in" or "transfer_out" &&
                        x.Mode == "transfer" && x.FeesBrl == 0 && x.WithheldBrl == 0 && x.IncomeBrl == 0 &&
                        !Missing(x.Note, x.Execution, x.Market) && notes[(brokers[x.Statement].Broker, x.Note, x.Execution)].Count() == 1 &&
                        x.CostBrl == e.CostBrl && x.Units == e.Units && Day(x) == day && Missing(x.Transaction) &&
                        brokers[x.Statement].Broker != s.Broker && brokers[x.Statement].Product == s.Product &&
                        brokers[x.Statement].Ticker == s.Ticker && brokers[x.Statement].Issuer == s.Issuer &&
                        brokers[x.Statement].Contract == s.Contract);
                    var sign = e.Kind == "transfer_in" ? 1 : -1;
                    delta = sign * e.CostBrl;
                    qty = sign * e.Units;
                    if (CustodyUnits(s.Product) && e.Units is not > 0) ok = false;
                }
                else if ((trade || proceeds || corporate) && ledger.TryGetValue(e.Transaction ?? "", out var t))
                {
                    // No foreign-exchange reconciliation rule for domestic fixed income.
                    if (fixedIncome && t.Currency != "BRL") ok = false;
                    ok &= linked[t.Id].Count() == 1 && t.Status == "Confirmado" && t.Date == day && t.Type == e.Kind &&
                        t.Ticker == s.Ticker && t.AssetClass == s.Product && (t.CustomProductId ?? "") == (s.Contract ?? "") &&
                        t.Group != "Conversão" && Missing(e.Transfer) && (decimal)t.FeesBrl == e.FeesBrl;
                    if (trade)
                    {
                        if (e.CostBrl is not > 0 || e.GrossBrl is not > 0 || t.Currency == "BRL" && (decimal)t.TotalBrl != e.GrossBrl) ok = false;
                        if (Market(s.Product) && (e.IncomeBrl != 0 || t.Currency != "BRL")) ok = false;
                        var sign = e.Kind == "Compra" ? 1 : -1;
                        delta = sign * e.CostBrl;
                        if (CustodyUnits(s.Product)) qty = sign * (decimal?)t.Quantity;
                        if (CustodyUnits(s.Product) && t.Quantity is not > 0) ok = false;
                        if (e.Kind == "Compra" && t.Currency == "BRL" && Market(s.Product) &&
                           e.CostBrl != (decimal)t.TotalBrl + e.FeesBrl) ok = false;
                    }
                    // The balance of a contract that pays on the way takes the amount recorded as gross. Accept it next to the net one.
                    var paper = s.Product == "Renda Fixa" ? TaxContracts.Paper(snapshot, t.Ticker, t.CustomProductId) : null;
                    bool Recorded(decimal? gross) => (decimal)t.TotalBrl == gross - e.WithheldBrl - e.FeesBrl ||
                        FixedIncomeYieldEngine.PaysInterest(paper) && (decimal)t.TotalBrl == gross;
                    if (proceeds && (e.CostBrl != 0 || e.IncomeBrl is not > 0 || t.Currency == "BRL" && !Recorded(e.IncomeBrl))) ok = false;
                    if (corporate)
                    {
                        delta = e.Kind == "Amortização" ? -e.CostBrl : e.CostBrl;
                        qty = e.Units;
                        if (e.Kind is "Desdobramento" or "Grupamento" && e.CostBrl != 0) ok = false;
                        if (e.Kind == "Desdobramento" && qty is not > 0 || e.Kind == "Grupamento" && qty is not < 0 || e.Kind == "Amortização" && qty != 0) ok = false;
                        if (e.Kind is "Desdobramento" or "Grupamento" or "Bonificação")
                        {
                            decimal? documented = (decimal?)t.Quantity;
                            if (e.Kind == "Grupamento") documented = -documented;
                            if (t.EventFactor is > 0 && e.Kind != "Bonificação")
                            {
                                var factor = (decimal)t.EventFactor.Value;
                                documented = e.Kind == "Grupamento" && factor > 1
                                    ? units / factor - units : units * factor - units;
                            }
                            if (units is not > 0 || documented != qty || qty is null or 0) ok = false;
                        }
                        if (e.Kind == "Amortização" && e.CostBrl != (decimal)t.TotalBrl &&
                            !(FixedIncomeYieldEngine.Amortizes(paper) && e.IncomeBrl > 0 && Recorded(e.CostBrl + e.IncomeBrl))) ok = false;
                        if (CustodyUnits(s.Product) && qty == null) ok = false;
                    }
                }
                else ok = false;
                if ((e.IncomeBrl > 0 || proceeds) && Missing(e.Payer, e.Nature)) ok = false;
                if (!ok)
                {
                    errors.Add("Vínculo, modalidade, valores ou documentos inconsistentes");
                    Add(pending, reference, "Movimento não conciliado.", movement, "incomplete");
                    basis = null;
                    continue;
                }
                basis += delta;
                if (CustodyUnits(s.Product)) units += qty;
                earned += e.IncomeBrl;
                withheld += e.WithheldBrl;
                if (CustodyUnits(s.Product) && units == 0 && basis > 0 && e.Mode != "day_trade") errors.Add("Posição encerrada com custo residual");
                if (e.Mode != "day_trade" && (basis < 0 || CustodyUnits(s.Product) && units < 0)) errors.Add("Saldo intermediário negativo");
                var text = $"{e.At:O} · {e.Kind} · {e.Mode} · {e.Market} · origem {e.Transaction ?? e.Transfer} · base R$ {Money(delta)} · taxas R$ {Money(e.FeesBrl)} · IRRF R$ {Money(e.WithheldBrl)}";
                if (trade) text += $" · bruto R$ {Money(e.GrossBrl)}";
                if (CustodyUnits(s.Product)) text += $" · variação {qty}";
                if (foreign) text += $" · câmbio {e.FxSource}";
                Add(memory, reference, text, movement);
                if (proceeds || e.IncomeBrl > 0) Add(income, reference, $"{e.Nature} · fonte {e.Payer} · bruto R$ {Money(e.IncomeBrl)} · IRRF R$ {Money(e.WithheldBrl)}", movement with { Kind = e.Nature ?? e.Kind });
            }
            foreach (var day in rows.Where(x => x.Mode == "day_trade").GroupBy(x => (Day(x), x.Market)))
            {
                decimal volume(string kind) => day.Where(x => x.Kind == kind && ledger.ContainsKey(x.Transaction ?? ""))
                    .Sum(x => (decimal)(ledger[x.Transaction!].Quantity ?? 0));
                if (day.Sum(e => e.Kind == "Compra" ? e.CostBrl : -e.CostBrl) != 0) errors.Add("Day trade com custo residual");
                if (volume("Compra") <= 0 || volume("Compra") != volume("Venda")) errors.Add("Day trade sem par integral documentado");
            }
            if (Market(s.Product) && rows.Where(x => x.Mode == "common" && x.Kind is "Compra" or "Venda")
                .GroupBy(x => (Day(x), x.Market)).Any(g => g.Select(x => x.Kind).Distinct().Count() > 1))
                errors.Add("Revisar execuções comuns opostas no mesmo dia");
            if (CustodyUnits(s.Product) && units == 0 && basis != 0) errors.Add("Posição encerrada com custo residual");
            if (basis != s.ClosingBrl || (CustodyUnits(s.Product) && units != s.ClosingUnits)) errors.Add("Fechamento divergente");
            if (earned != s.IncomeBrl || withheld != s.WithheldBrl) errors.Add($"Informe com rendimento R$ {Money(s.IncomeBrl)} e IRRF R$ {Money(s.WithheldBrl)} divergente");
            var annual = $"Documento anterior {s.PreviousDocument} · abertura R$ {Money(s.PreviousBrl)} · {period} R$ {Money(basis)} · informe R$ {Money(s.ClosingBrl)} · renda R$ {Money(earned)} · IRRF R$ {Money(withheld)}";
            if (CustodyUnits(s.Product)) annual += $" · unidades {s.OpeningUnits} → {units} (informe {s.ClosingUnits})";
            if (errors.Count > 0)
            {
                Add(balances, label, annual + " · " + string.Join(". ", errors), origin, "incomplete");
                Add(pending, label, string.Join(". ", errors), origin, "incomplete");
            }
            else
            {
                Add(balances, label, annual + " · Conferência documental sem diferença.", origin, "matched");
                balances[^1] = balances[^1] with
                {
                    Property = new(Issuer: s.Issuer, Opening: s.OpeningBrl, Closing: s.ClosingBrl,
                        Units: CustodyUnits(s.Product) ? s.ClosingUnits : null)
                };
            }
            if (errors.Count == 0)
            {
                foreach (var g in rows.GroupBy(e => (e.At.Month, e.Mode, e.Market)))
                {
                    var purchases = g.Where(e => e.Kind == "Compra").Sum(e => e.GrossBrl);
                    var sales = g.Where(e => e.Kind == "Venda").Sum(e => e.GrossBrl);
                    var scope = fixedIncome ? "Conferência do informe, sem apuração de imposto mensal. " : "";
                    Add(monthly, $"{label} · {g.Key.Month:00}/{year} · {g.Key.Mode} · {g.Key.Market}", scope +
                        $"Compras R$ {Money(purchases)} · vendas R$ {Money(sales)} · taxas R$ {Money(g.Sum(e => e.FeesBrl))} · IRRF R$ {Money(g.Sum(e => e.WithheldBrl))} · renda R$ {Money(g.Sum(e => e.IncomeBrl))} · {g.Count()} registros.",
                        origin with { Month = g.Key.Month, Mode = g.Key.Mode });
                }
            }
            foreach (var group in controls[s.Id].GroupBy(a => (a.Month, a.Mode, a.Document)))
            {
                var a = group.First();
                if (group.Count() != 1 || a.PriorLossBrl is not >= 0 || a.CreditBrl is not >= 0 ||
                    a.OffsetBrl is not >= 0 || a.PaidBrl is not >= 0 ||
                    (Market(s.Product) ? a.Mode is not ("common" or "day_trade") : a.Mode != "investment"))
                {
                    Add(pending, label + " · " + a.Document, "Controle mensal ausente, negativo, duplicado ou incompatível.",
                        origin with { Month = a.Month, Mode = a.Mode }, "incomplete");
                    continue;
                }
                Add(credits, label + $" · {a.Month:00}/{year} · {a.Mode} · {a.Document}",
                    $"Prejuízo anterior R$ {Money(a.PriorLossBrl)} · crédito R$ {Money(a.CreditBrl)} · compensação R$ {Money(a.OffsetBrl)} · pago R$ {Money(a.PaidBrl)} · sem abatimento automático.",
                    origin with { Month = a.Month, Mode = a.Mode });
            }
        }
        TaxSection Section(string title, List<TaxLine> lines)
        {
            var csv = "Ano;Exercício;Versão;Seção;Item;Estado;Detalhe;Valor fiscal BRL\r\n" +
                string.Concat(lines.Select(l => $"{year};{year + 1};{Version};{TaxReport.Field(title)};{TaxReport.Field(l.Title)};{l.Status};{TaxReport.Field(l.Detail)};\r\n"));
            return new(title, "Sem documentos nesta seção.", lines, csv);
        }
        return legacy with
        {
            ReconciliationTemplate = Template(snapshot, year, legacy.AsOf),
            Version = Version,
            Years = legacy.Years.Append(year).Distinct().OrderDescending().ToArray(),
            Notice = (year == today.Year ? "Conferência parcial do ano em curso. " : "") + "Conferência documental. CSV auxiliar, sem formato oficial. Regras fiscais não homologadas. Sem imposto, mínimo, vencimento, compensação ou DARF liberados.",
            Sections = [Section("Saldos",balances),Section("Operações",memory),Section("Rendimentos",income),
                Section("Créditos",credits),Section("Pendências",pending),Section("Resumo mensal",monthly)]
        };
    }
}
