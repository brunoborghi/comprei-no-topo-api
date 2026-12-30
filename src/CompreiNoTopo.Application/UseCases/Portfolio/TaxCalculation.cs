using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record TaxBalance(string Mode, decimal Sales, decimal? Cost, decimal Fees, decimal? Result,
    decimal Exempt, decimal? Prior, decimal? Used, decimal? Remaining, decimal? Base, decimal? Estimate,
    bool AssumedOpening, bool EstimatedFees);
public sealed record TaxPeriod(int Month, TaxBalance[] Balances, string[] Warnings)
{
    public TaxSettlement? Settlement { get; init; }
    // Sales of listed funds that no group of the assessment takes: "fi_infra" is exempt and "review" has no rule.
    // Kept apart from Balances because clients map the three modes there one by one.
    public TaxBalance[] ListedFunds { get; init; } = [];
    public decimal? Result => Total(row => row.Result);
    public decimal? Remaining => Total(row => row.Remaining);
    public decimal? Estimate => Total(row => row.Estimate);
    decimal? Total(Func<TaxBalance, decimal?> value) =>
        Balances.Concat(ListedFunds).Aggregate((decimal?)0, (sum, row) => sum + value(row));
}
public sealed record TaxChoice(string Transaction, string Label, decimal? RecordedFee, bool SameDay);
public sealed record TaxHolding(string Product, string Ticker, decimal? Opening, decimal? Closing, decimal? Units, decimal? Average);
// A fund whose class in the ledger is not the one the catalog gives. The class is never changed here.
public sealed record TaxClassNotice(string Ticker, string AssetClass, string Kind, string Message);
public sealed record TaxAssessment(TaxPeriod[] Periods, TaxChoice[] Choices, TaxInputs Inputs, int? SuggestedRights, TaxHolding[] Holdings)
{
    public string Rules => TaxRules.Edition;
    public TaxClassNotice[] ClassNotices { get; init; } = [];
}

internal sealed class TaxCalculation
{
    sealed class Position
    {
        public decimal Units, Basis;
        public bool Unknown, Estimated;
        public void Buy(decimal quantity, decimal? value, bool estimate)
        {
            Units += quantity;
            if (value == null) Unknown = true;
            else Basis += value.Value;
            Estimated |= estimate;
        }
        public decimal? Sell(decimal quantity)
        {
            if (quantity > Units || quantity <= 0) { Unknown = true; return null; }
            var cost = quantity == Units ? Basis : Basis / Units * quantity;
            Units -= quantity;
            Basis -= cost;
            if (Units == 0) Estimated = false;
            return Unknown ? null : cost;
        }
    }

    sealed class Totals
    {
        public decimal Gross, Cost, Fees, EquitySales, EquityGain;
        public bool Missing, Estimated;
    }

    readonly Dictionary<(int Year, int Month, string Mode), Totals> sums = [];
    readonly Dictionary<(int Year, int Month), HashSet<string>> alerts = [];
    readonly Dictionary<(string Product, string Symbol), Position> positions = [];
    readonly List<TaxChoice> choices = [];
    readonly Dictionary<(string Product, string Symbol), decimal?> openingValues = [];
    readonly HashSet<(string Product, string Symbol)> touched = [];
    void CaptureOpening()
    {
        foreach (var (key, holding) in positions)
            openingValues[key] = holding.Unknown ? null : Round(holding.Basis);
    }
    TaxHolding[] Holdings() => positions.Where(kv => kv.Key.Product != "Direitos" &&
            (touched.Contains(kv.Key) || kv.Value.Units != 0 || openingValues.GetValueOrDefault(kv.Key, 0) != 0))
        .OrderBy(kv => kv.Key.Symbol, StringComparer.Ordinal).Select(kv =>
        {
            var p = kv.Value;
            return new TaxHolding(kv.Key.Product, kv.Key.Symbol, openingValues.GetValueOrDefault(kv.Key, 0),
                p.Unknown ? null : Round(p.Basis), p.Unknown ? null : p.Units,
                p.Unknown || p.Units == 0 ? null : decimal.Round(p.Basis / p.Units, 6));
        }).ToArray();
    int? suggestedRights;
    readonly Dictionary<string, TaxExecution> edits;
    readonly TaxInputs inputs;
    readonly int year;
    readonly HashSet<string> converted = [];
    readonly Dictionary<string, string> notes = [];
    public readonly List<TaxLine> Events = [];
    public readonly List<TaxLine> Results = [];
    public bool IsTransfer(PortfolioTransaction t) => converted.Contains(t.Id) || t.Group == "Conversão";
    public string Note(PortfolioTransaction t) => notes.GetValueOrDefault(t.Id, "");
    public bool ClosedBeforeYear(string product, string? ticker)
    {
        var key = (product, TaxInputs.Symbol(ticker));
        return !touched.Contains(key) && openingValues.GetValueOrDefault(key) == 0 &&
            positions.GetValueOrDefault(key) is { Unknown: false, Units: 0 };
    }
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
    static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    static string Cash(decimal? value) => value?.ToString("C2", Br) ?? "a conferir";
    static decimal? Amount(double value) => value is >= 0 and <= 1e12 ? Round((decimal)value) : null;
    static decimal Units(PortfolioTransaction t) => t.Quantity is > 0 and <= 1e12 && t.Quantity % 1 == 0 ? (decimal)t.Quantity.Value : 0;
    const string Infrastructure = "fi_infra", Review = "review";
    readonly IReadOnlyDictionary<string, string?> fundKinds;
    string Mode(PortfolioTransaction t)
    {
        var symbol = TaxInputs.Symbol(t.Ticker);
        if (t.AssetClass == PortfolioConstants.ListedFunds)
            return fundKinds.GetValueOrDefault(symbol) switch { "fi-infra" => Infrastructure, "fi-agro" => "fii", _ => Review };
        return t.AssetClass == "FIIs" && !TaxInputs.IsRight(symbol) ? "fii" : "common";
    }
    static string Name(string mode) => mode switch
    {
        "common" => "Comuns",
        "fii" => "FIIs",
        Infrastructure => "FI-Infra",
        Review => "Fundos a conferir",
        _ => "Day trade"
    };
    static string KindName(string kind) => kind switch { "fi-infra" => "FI-Infra", "fi-agro" => "Fiagro", _ => kind.ToUpperInvariant() };
    string Unruled(PortfolioTransaction t) => t.Ticker + (fundKinds.GetValueOrDefault(TaxInputs.Symbol(t.Ticker)) switch
    {
        null => " · tipo do fundo não encontrado no catálogo.",
        ("fip" or "fidc") and var kind => $" · {KindName(kind)} sem regra única na venda.",
        var kind => $" · o catálogo indica {KindName(kind)}, sem regra nesta classe."
    }) + " Fora do cálculo, imposto a conferir.";
    Position Holding(PortfolioTransaction tx)
    {
        var symbol = TaxInputs.Symbol(tx.Ticker);
        var key = (TaxInputs.IsRight(symbol) ? "Direitos" : tx.AssetClass, symbol);
        if (!positions.TryGetValue(key, out var p)) positions[key] = p = new();
        return p;
    }
    Totals Bucket(DateOnly d, string mode)
    {
        var key = (d.Year, d.Month, mode);
        if (!sums.TryGetValue(key, out var item)) sums[key] = item = new();
        return item;
    }
    void Warn(DateOnly d, string message)
    {
        var key = (d.Year, d.Month);
        if (!alerts.TryGetValue(key, out var warnings)) alerts[key] = warnings = [];
        warnings.Add(message);
    }
    void Event(PortfolioTransaction tx, DateOnly date, string title, string detail, string? url = null)
    {
        if (date.Year != year) return;
        Events.Add(new(title, "incomplete", detail, title + " — " + detail + (url == null ? "" : " " + url))
        {
            Origin = new(tx.AssetClass, tx.Ticker, Month: date.Month, Date: tx.Date, Kind: tx.Type),
            DocumentUrl = url
        });
    }

    public TaxCalculation(List<(PortfolioTransaction Tx, DateOnly Day)> history, int year, TaxInputs inputs, DateOnly cut,
        IReadOnlyDictionary<string, string?>? fundKinds = null)
    {
        this.year = year;
        this.inputs = inputs;
        this.fundKinds = fundKinds ?? new Dictionary<string, string?>();
        edits = inputs.Executions.ToDictionary(e => e.Transaction);
        var eligibility = new DateOnly(2026, 3, 10);
        var checkRights = cut > eligibility && year == 2026 && !history.Any(x => TaxInputs.Symbol(x.Tx.Ticker) == "VAMO1");
        var market = history.Where(o => TaxInputs.Market(o.Tx.AssetClass) || o.Tx.AssetClass == "Direitos")
            .Where(o => o.Tx.Type is not ("Dividendo" or "JCP" or "Rendimento")).OrderBy(o => o.Day);
        var captured = false;
        foreach (var daily in market.GroupBy(o => o.Day))
        {
            var day = daily.Key;
            if (checkRights && day > eligibility)
            {
                CheckVamos();
                checkRights = false;
            }
            var trades = daily.Select(o => o.Tx).ToList();
            if (day.Year == year)
            {
                if (!captured) { CaptureOpening(); captured = true; }
                foreach (var tx in trades) touched.Add((tx.AssetClass, TaxInputs.Symbol(tx.Ticker)));
            }
            foreach (var (action, exit, entry) in TaxConversion.Match(trades))
            {
                var source = Holding(exit);
                var estimated = source.Estimated;
                var basis = source.Sell(Units(exit));
                var value = action.NewCost * Units(entry) ?? basis;
                Holding(entry).Buy(Units(entry), value, action.NewCost == null && estimated);
                converted.Add(exit.Id);
                converted.Add(entry.Id);
                var title = $"{action.From} → {action.To}";
                Event(exit, day, title, action.Explain(Units(exit), Units(entry), value), action.Document);
                if (action.NewCost != null || basis == null || source.Units != 0)
                    Warn(day, title + " · confira a liquidação e o saldo no informe.");
            }
            foreach (var tx in trades.Where(t => !converted.Contains(t.Id) && (IsTransfer(t) || t.Type is not ("Compra" or "Venda"))))
                ApplyEvent(tx, day);
            foreach (var group in trades.Where(t => !IsTransfer(t) && t.Type is "Compra" or "Venda")
                .GroupBy(t => (t.AssetClass, Ticker: TaxInputs.Symbol(t.Ticker))))
            {
                var legs = group.ToList();
                var sameDay = legs.Any(t => t.Type == "Compra") && legs.Any(t => t.Type == "Venda");
                if (day.Year <= year)
                    foreach (var t in legs.Where(t => t.AssetClass != "Direitos"))
                        choices.Add(new(t.Id, $"{day:dd/MM/yyyy} · {t.Ticker} · {t.Type} · {Units(t)} un. · {Cash(Amount(t.TotalBrl))}", Amount(t.FeesBrl), sameDay));
                var validTrades = !legs.Any(t => t.Status != "Confirmado" || t.Currency != "BRL" || Units(t) == 0 ||
                        Amount(t.TotalBrl) is not > 0 || Amount(t.FeesBrl) == null || string.IsNullOrWhiteSpace(t.Ticker) ||
                        TaxConversion.Candidate(t) != null);
                if (!validTrades || sameDay && (legs.Any(t => edits.GetValueOrDefault(t.Id)?.Broker == null) ||
                        legs.DistinctBy(t => (edits[t.Id].Broker, edits[t.Id].Order)).Count() != legs.Count))
                {
                    // A verified flat-to-flat day closes custody regardless of broker matching.
                    // Keep the monthly tax buckets pending until the executions are documented.
                    var position = Holding(legs[0]);
                    if (!validTrades || !sameDay || position.Units != 0 ||
                        legs.Sum(t => t.Type == "Compra" ? Units(t) : -Units(t)) != 0)
                        position.Unknown = true;
                    var mode = Mode(legs[0]);
                    if (legs.Any(t => t.Type == "Venda")) Bucket(day, sameDay && mode == Infrastructure ? Review : mode).Missing = true;
                    if (sameDay && mode == "common") Bucket(day, "day_trade").Missing = true;
                    Warn(day, group.Key.Ticker + (sameDay ? " · confirme a corretora e a sequência de cada execução do dia." :
                        " · confira valor, moeda, evento, quantidade e confirmação no extrato."));
                    continue;
                }
                Execute(legs, day, sameDay);
            }
        }
        if (!captured) CaptureOpening();
        if (checkRights) CheckVamos();
    }

    void CheckVamos()
    {
        // Notice of 2026-03-10, section on preferential rights. No sale inferred.
        if (positions.GetValueOrDefault(("Ações BR", "VAMO3")) is not { Unknown: false, Units: > 0 } p) return;
        var amount = decimal.Floor(p.Units * 0.1461976396m);
        if (amount is <= 0 or > 100000000) return;
        suggestedRights = (int)amount;
        var text = $"A posição de {p.Units} ações em 10/03 indica {amount} direitos VAMO1. Confira o crédito e as vendas na nota.";
        Warn(new(2026, 3, 11), text);
        Events.Add(new("VAMO1 · direito a conferir", "incomplete", text, text)
        {
            Origin = new("Direitos", "VAMO1", Month: 3, Kind: "Subscrição"),
            DocumentUrl = "https://investidor10.com.br/acoes/link_comunicado/vamo3/33555/#page=11"
        });
    }

    void ApplyEvent(PortfolioTransaction t, DateOnly day)
    {
        var holding = Holding(t);
        var units = Units(t);
        var amount = Amount(t.TotalBrl);
        var valid = t.Status == "Confirmado" && t.Currency == "BRL" && amount != null;
        var info = "";
        if (valid && !IsTransfer(t))
        {
            switch (t.Type)
            {
                case "Crédito de direito" when units > 0:
                case "Bonificação" when units > 0 && amount > 0:
                    holding.Buy(units, amount, false);
                    info = $"{units} unidades · custo atribuído {Cash(amount)}.";
                    break;
                case "Vencimento de direito" when units > 0:
                    var expired = holding.Sell(units);
                    if (expired != 0) Warn(day, $"{t.Ticker} · verifique a baixa de direitos com custo.");
                    info = $"{units} direitos baixados · custo {Cash(expired)}. Sem compensação automática.";
                    break;
                case "Desdobramento" or "Grupamento" when holding.Units > 0:
                    var factor = t.EventFactor is > 0 and <= 1e6 ? (decimal)t.EventFactor.Value : 0;
                    var next = factor == 0 ? holding.Units + (t.Type == "Grupamento" ? -units : units) :
                        t.Type == "Grupamento" && factor > 1 ? holding.Units / factor : holding.Units * factor;
                    if (next <= 0 || next > 1e12m || next % 1 != 0 ||
                        (t.Type == "Grupamento" ? next >= holding.Units : next <= holding.Units)) break;
                    info = $"{holding.Units} → {next} unidades · custo total mantido.";
                    holding.Units = next;
                    break;
                case "Amortização" when holding.Units > 0 && amount > 0 && amount <= holding.Basis:
                    holding.Basis -= amount!.Value;
                    info = $"Redução no custo de aquisição de {Cash(amount)}.";
                    break;
            }
        }
        if (info == "")
        {
            holding.Unknown = true;
            info = "Confirme a quantidade e o custo do evento com o administrador.";
            Warn(day, $"{t.Ticker} · {info}");
        }
        Event(t, day, $"{t.Ticker} · {t.Type}", info);
    }

    void Execute(List<PortfolioTransaction> legs, DateOnly day, bool sameDay)
    {
        // Day trades are matched in execution order within the same broker. Only the
        // remainder changes the long-term position. Allocate a partial fill's fees once.
        foreach (var broker in legs.GroupBy(t => sameDay ? edits[t.Id].Broker : null))
        {
            var ordered = broker.OrderBy(t => sameDay ? edits[t.Id].Order : 0).ToList();
            var matched = Math.Min(ordered.Where(t => t.Type == "Compra").Sum(Units),
                ordered.Where(t => t.Type == "Venda").Sum(Units));
            decimal buys = matched, sells = matched;
            foreach (var t in ordered)
            {
                var buy = t.Type == "Compra";
                var mode = Mode(t);
                var units = Units(t);
                var gross = Amount(t.TotalBrl)!.Value;
                var edit = edits.GetValueOrDefault(t.Id);
                var fee = edit?.Fees ?? Amount(t.FeesBrl)!.Value;
                var dt = Math.Min(units, buy ? buys : sells);
                var estimate = inputs.EstimateFees && day.Year is 2025 or 2026 && fee == 0 &&
                    edit?.Fees == null && t.AssetClass != "Direitos" && dt == 0;
                if (estimate) fee = Round(gross * .0003m);
                var label = edit?.Fees != null ? "da nota" : estimate ? "estimada" : "registrada";
                notes[t.Id] = $" Despesa fiscal {label} {Cash(fee)}.";
                if (dt > 0)
                {
                    var part = Round(gross * dt / units);
                    var cost = Round(fee * dt / units);
                    var bucket = Bucket(day, mode switch { "fii" => "fii", Infrastructure or Review => Review, _ => "day_trade" });
                    if (t.AssetClass is "ETFs" or "Direitos")
                    {
                        bucket.Missing = true;
                        Bucket(day, mode).Missing = true;
                        Warn(day, $"{t.Ticker} · modalidade intradiária especial. Confira a nota.");
                    }
                    else if (mode is Infrastructure or Review)
                    {
                        bucket.Missing = true;
                        Warn(day, $"{t.Ticker} · day trade sem regra para este fundo. Imposto a conferir.");
                    }
                    if (buy) { buys -= dt; bucket.Cost += part + cost; }
                    else { sells -= dt; bucket.Gross += part; bucket.Fees += cost; }
                    notes[t.Id] += $" Day trade · {dt} unidades.";
                    gross -= part;
                    fee -= cost;
                    units -= dt;
                    if (units == 0) continue;
                }
                var position = Holding(t);
                if (buy)
                {
                    position.Buy(units, gross + fee, estimate);
                    continue;
                }
                var total = Bucket(day, mode);
                total.Estimated |= estimate || position.Estimated;
                total.Gross += gross;
                total.Fees += fee;
                var basis = position.Sell(units);
                notes[t.Id] += $" Custo vendido {Cash(basis)} · resultado {Cash(gross - basis - fee)}.";
                if (mode == Review)
                {
                    total.Missing = true;
                    Warn(day, Unruled(t));
                    continue;
                }
                if (basis == null || t.AssetClass == "ETFs")
                {
                    total.Missing = true;
                    Warn(day, t.Ticker + (basis == null ? " · falta custo ou saldo anterior." :
                        " · confirme o regime do ETF antes de compensar."));
                    continue;
                }
                total.Cost += basis.Value;
                var code = TaxInputs.Symbol(t.Ticker);
                if (t.AssetClass == "Ações BR" && code.EndsWith("11", StringComparison.Ordinal))
                    Warn(day, $"{code} · unit considerada em operações comuns, fora da faixa de isenção de ações. Confira no ReVar.");
                if (t.AssetClass == "Ações BR" && code.Length == 5 && code[^1] is '3' or '4' or '5' or '6' or '7' or '8')
                {
                    total.EquitySales += gross;
                    total.EquityGain += gross - basis.Value - fee;
                }
            }
        }
    }

    public TaxAssessment Finish(DateOnly cut)
    {
        var periods = new List<TaxPeriod>();
        string[] modes = ["common", "day_trade", "fii"];
        var losses = modes.ToDictionary(mode => mode, _ => (decimal?)0);
        var assumed = modes.ToHashSet();
        var estimates = new HashSet<string>();
        var collections = new TaxCollections();
        for (var d = new DateOnly(2025, 1, 1); d <= cut; d = d.AddMonths(1))
        {
            var balances = new List<TaxBalance>();
            foreach (var mode in modes)
            {
                if (d.Month == 1 && inputs.Openings.FirstOrDefault(o => o.Year == d.Year && o.Mode == mode) is { } opening)
                {
                    losses[mode] = opening.Loss;
                    assumed.Remove(mode);
                    estimates.Remove(mode);
                }
                var item = sums.GetValueOrDefault((d.Year, d.Month, mode)) ?? new Totals();
                var prior = losses[mode];
                decimal? result = item.Missing ? null : item.Gross - Round(item.Cost) - item.Fees;
                var exempt = item.Missing ? 0 : TaxRules.EquityExemption(item.EquitySales, Round(item.EquityGain));
                if (item.Estimated) estimates.Add(mode);
                decimal? used = null, basis = null, remain = null, estimate = null;
                if (result.HasValue && prior.HasValue)
                {
                    var net = result.Value - exempt;
                    used = Math.Min(Math.Max(net, 0), prior.Value);
                    basis = Math.Max(net, 0) - used.Value;
                    remain = prior.Value - used + Math.Max(0, -net);
                    estimate = TaxRules.Tax(basis.Value, mode);
                }
                losses[mode] = remain;
                if (prior == null) Warn(d, $"{Name(mode)} · revise a pendência anterior ou informe a perda de abertura documentada.");
                var b = new TaxBalance(mode, item.Gross, item.Missing ? null : Round(item.Cost), item.Fees,
                    result, exempt, prior, used, remain, basis, estimate, assumed.Contains(mode), estimates.Contains(mode));
                balances.Add(b);
                if (d.Year != year || item.Gross == 0 && !item.Missing && prior == 0) continue;
                var title = $"{d.Month:00}/{year} · {Name(mode)}";
                var detail = $"Vendas {Cash(b.Sales)} · custo vendido {Cash(b.Cost)} · despesas de venda {Cash(b.Fees)} · resultado {Cash(b.Result)} · ganho isento {Cash(b.Exempt)} · perda anterior {Cash(b.Prior)} · usada {Cash(b.Used)} · restante {Cash(b.Remaining)} · base {Cash(b.Base)} · IR estimado antes de créditos {Cash(b.Estimate)}.";
                if (b.AssumedOpening) detail += " Abertura não informada. Projeção a partir de zero.";
                if (b.EstimatedFees) detail += " Inclui despesas estimadas.";
                Results.Add(new(title, "incomplete", detail, title + " — " + detail)
                {
                    Origin = new(Name(mode), null, Month: d.Month, Mode: mode)
                });
            }
            var listed = ListedFunds(d);
            var receipt = inputs.Receipts.FirstOrDefault(r => r.Year == d.Year && r.Month == d.Month);
            var settlement = collections.Apply(d, [.. balances], receipt, listed.Any(b => b.Mode == Review));
            if (d.Year == year)
            {
                if (settlement.Withheld == null) Warn(d, "Confira o IRRF de cada modalidade nas notas do mês. Informe zero se não houve retenção.");
                if (settlement.Outstanding < 0) Warn(d, "O principal informado supera o cálculo. Confira o comprovante.");
                periods.Add(new(d.Month, [.. balances], alerts.TryGetValue((year, d.Month), out var issues) ? [.. issues] : [])
                { Settlement = settlement, ListedFunds = listed });
            }
        }
        var holdings = Holdings();
        return new([.. periods], [.. choices.OrderByDescending(c => c.SameDay).ThenByDescending(c => c.Label)], inputs, suggestedRights, holdings)
        {
            ClassNotices = [.. holdings.Where(h => h.Product == "FIIs").SelectMany(h =>
                fundKinds.GetValueOrDefault(h.Ticker) is { } kind and not "fii" ? new[] { new TaxClassNotice(h.Ticker, h.Product, kind,
                    $"{h.Ticker} está em FIIs, mas o catálogo indica {KindName(kind)}. O cálculo segue a regra dos FIIs até você mudar a classe do ativo.") } : [])]
        };
    }

    // Nothing here carries over to another month nor meets the losses of the other groups.
    TaxBalance[] ListedFunds(DateOnly d)
    {
        var rows = new List<TaxBalance>();
        foreach (var mode in new[] { Infrastructure, Review })
        {
            if (sums.GetValueOrDefault((d.Year, d.Month, mode)) is not { } item) continue;
            decimal? cost = item.Missing ? null : Round(item.Cost);
            var result = item.Gross - cost - item.Fees;
            // The rate of FI-Infra is zero for any result, so an unknown cost leaves only the result to check.
            decimal? zero = mode == Infrastructure ? 0 : null;
            var row = new TaxBalance(mode, item.Gross, cost, item.Fees, result, Math.Max(0, result ?? 0), zero, zero, zero, zero, zero, false, item.Estimated);
            rows.Add(row);
            if (d.Year != year) continue;
            var title = $"{d.Month:00}/{year} · {Name(mode)}";
            var detail = $"Vendas {Cash(row.Sales)} · " + (mode == Review
                ? "custo, resultado e imposto a conferir. Fora do cálculo e do total do mês."
                : $"custo vendido {Cash(cost)} · despesas de venda {Cash(row.Fees)} · resultado {Cash(result)} · ganho isento {Cash(result == null ? null : row.Exempt)}. Sem imposto. O prejuízo não compensa outros ganhos.");
            if (row.EstimatedFees) detail += " Inclui despesas estimadas.";
            Results.Add(new(title, "incomplete", detail, title + " — " + detail) { Origin = new(Name(mode), null, Month: d.Month) });
        }
        return [.. rows];
    }
}
