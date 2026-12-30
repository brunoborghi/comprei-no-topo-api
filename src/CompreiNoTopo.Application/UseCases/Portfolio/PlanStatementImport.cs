using System.Globalization;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record StatementIssue(string Month, string Code, string Detail);
public sealed record StatementMonth(string Month, string Profile, string? Ticker, decimal Quote, decimal BalanceBrl,
    decimal Units, string Status);
// Status: new, existing (already recorded with the same values) or conflict.
public sealed record StatementRow(AddTransactionRequest Transaction, string Status);
public sealed record StatementQuote(string Ticker, string Day, decimal Quote);
public sealed record StatementPreview(string Source, string? PlanId, string? PlanCnpj, string? Through, string? Ticker, decimal Units,
    decimal BalanceBrl, bool Writable, List<StatementMonth> Months, List<StatementRow> Rows, List<StatementQuote> Quotes,
    List<StatementIssue> Issues)
{
    // Rows of the ledger this statement takes the place of. Null when it only adds.
    public StatementSwap? Swap { get; init; }
}

// Removed: ids of the rows that leave. Pending: contributions later than the last published
// month, kept at face value. The two sums are the contributions before and after, for the months replaced.
public sealed record StatementSwap(List<string> Removed, List<AddTransactionRequest> Pending, decimal RemovedBrl, decimal ContributedBrl);

// Turns the statement into ledger rows and plan quotes, after checking that the
// statement closes with itself. A month that does not close blocks itself and
// every later month: units accumulate, so nothing after it can be trusted.
public static class PlanStatementImport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public const string PendingSuffix = ":pendente";

    private sealed class Position
    {
        public readonly decimal[] Units = new decimal[2], Balance = new decimal[2];
        public decimal Quote;
    }

    private static decimal Units(decimal value, decimal quote) => decimal.Round(value / quote, 4, MidpointRounding.AwayFromZero);
    // Quotes are printed with four places and balances grow, so scale the allowance.
    private static decimal Allowance(decimal basis) => Math.Max(0.10m, Math.Abs(basis) * 0.000005m);

    public static StatementPreview Build(PlanSource plan, PlanStatement statement, IReadOnlyList<PortfolioTransaction>? existing = null,
        bool migrate = false)
    {
        var issues = new List<StatementIssue>();
        var months = new List<StatementMonth>();
        var rows = new List<AddTransactionRequest>();
        var quotes = new List<StatementQuote>();
        var blocked = false;
        if (statement.Blocks.Count == 0) { issues.Add(new("", "unrecognized_layout", "Nenhuma competência encontrada.")); blocked = true; }
        if (statement.Unparsed > 0) { issues.Add(new("", "unparsed_lines", $"{statement.Unparsed} linha(s) fora do formato esperado.")); blocked = true; }
        if (statement.PlanId == null) { issues.Add(new("", "missing_plan", "Identificador do plano não encontrado.")); blocked = true; }

        var positions = new Dictionary<string, Position>();
        string? current = null;
        DateOnly? previous = null;
        foreach (var group in statement.Blocks.GroupBy(b => b.Month).OrderBy(g => g.Key))
        {
            var ym = group.Key.ToString("yyyy-MM", Inv);
            var close = group.Key.AddMonths(1).AddDays(-1);
            var day = close.ToString("yyyy-MM-dd", Inv);
            var found = new List<StatementIssue>();
            void Fail(string code, string detail) => found.Add(new(ym, code, detail));
            var blocks = group.ToList();
            var fresh = blocks.Count == 1 ? blocks[0] : blocks.FirstOrDefault(b => b.Profile != current);
            var old = blocks.Count == 2 ? blocks.FirstOrDefault(b => b.Profile == current) : null;
            var added = new List<AddTransactionRequest>();
            var staged = new Dictionary<string, Position>();
            (string Day, decimal Quote)? switched = null;

            if (blocked) { }
            else if (previous is { } p && p.AddMonths(1) != group.Key)
                Fail("missing_month", "Competência anterior ausente no extrato.");
            else if (blocks.Count > 2 || fresh == null || blocks.Count == 2 && old == null ||
                     blocks.Count == 1 && current != null && fresh.Profile != current)
                Fail("unsupported_movement", "Blocos da competência não formam um mês simples nem uma troca de perfil.");
            else
            {
                foreach (var b in blocks)
                {
                    if (plan.Ticker(b.Profile) == null) Fail("unknown_profile", b.Profile);
                    if (b.Quote <= 0) Fail("unsupported_movement", "Cota inválida.");
                    if (Math.Abs(b.Participant.Movement + b.Sponsor.Movement - b.Total.Movement) > 0.01m ||
                        Math.Abs(b.Participant.Yield + b.Sponsor.Yield - b.Total.Yield) > 0.01m ||
                        Math.Abs(b.Participant.Balance + b.Sponsor.Balance - b.Total.Balance) > 0.01m)
                        Fail("total_mismatch", $"{b.Profile}: participante + patrocinadora difere do total.");
                    if (b.Participant.Movement < 0 || b.Sponsor.Movement < 0)
                        Fail("unsupported_movement", $"{b.Profile}: movimento negativo.");
                }
            }
            if (!blocked && found.Count == 0)
            {
                var source = old == null ? null : positions[old.Profile];
                var target = positions.TryGetValue(fresh!.Profile, out var held) && old == null ? held : new Position();
                var next = new Position { Quote = fresh.Quote };
                var transferred = new decimal[2];
                var owner = old ?? fresh;
                var before = source ?? target;
                // Both profiles in one ticker: the switch is a change in the number of units, not a sale and a purchase.
                var merged = old != null && string.Equals(plan.Ticker(old.Profile), plan.Ticker(fresh.Profile), StringComparison.OrdinalIgnoreCase);
                // The ticker still carries the old profile's quote on the closing day, so the month's
                // contribution enters at it. The switch, a day later, leaves the units the statement shows.
                var entry = merged ? old!.Quote : fresh.Quote;
                decimal bought = 0;
                if (before.Quote > 0 && Math.Abs((owner.Quote / before.Quote - 1) * 100 - owner.QuotePct) > 0.011m)
                    Fail("quote_mismatch", $"{owner.Profile}: rentabilidade da cota difere da variação entre cotas.");
                for (var o = 0; o < 2; o++)
                {
                    var name = o == 0 ? "participante" : "patrocinadora";
                    var row = o == 0 ? fresh.Participant : fresh.Sponsor;
                    // In a switch the month's yield belongs to the profile being left.
                    var earning = old == null ? row : o == 0 ? old.Participant : old.Sponsor;
                    var prior = before.Balance[o];
                    var expected = before.Quote > 0 ? prior * (owner.Quote / before.Quote - 1) : 0;
                    if (Math.Abs(expected - earning.Yield) > Allowance(prior))
                        Fail("yield_mismatch", $"{name}: rendimento difere de saldo anterior × variação da cota.");
                    if (old != null)
                    {
                        if (earning.Movement != 0 || earning.Balance != 0 || row.Yield != 0)
                            Fail("unsupported_movement", $"{name}: troca de perfil fora do formato conhecido.");
                        transferred[o] = prior + earning.Yield;
                    }
                    var opening = old == null ? prior : transferred[o];
                    if (Math.Abs(opening + row.Movement + (old == null ? row.Yield : 0) - row.Balance) > 0.01m)
                        Fail("balance_mismatch", $"{name}: saldo anterior + movimento + rendimento difere do saldo.");
                    next.Units[o] = (old == null ? target.Units[o] : Units(transferred[o], fresh.Quote)) + Units(row.Movement, fresh.Quote);
                    next.Balance[o] = row.Balance;
                    if (Math.Abs(next.Units[o] * fresh.Quote - row.Balance) > Allowance(row.Balance))
                        Fail("units_mismatch", $"{name}: cotas acumuladas × cota difere do saldo.");
                    if (row.Movement > 0) bought += Units(row.Movement, entry);
                    if (row.Movement > 0)
                        added.Add(new(day, "Fluxo externo", "Aporte", plan.Ticker(fresh.Profile), plan.AssetClass,
                            (double)Units(row.Movement, entry), (double)entry, (double)row.Movement,
                            Notes: $"Contribuição {name}, competência {ym}",
                            ExternalId: $"{plan.Key}:{statement.PlanId}:{ym}:{plan.Ticker(fresh.Profile)}:{name}"));
                }
                if (merged && found.Count == 0)
                {
                    var after = close.AddDays(1).ToString("yyyy-MM-dd", Inv);
                    var change = next.Units.Sum() - (source!.Units.Sum() + bought);
                    if (change != 0)
                        added.Add(new(after, "Evento corporativo", change < 0 ? "Grupamento" : "Desdobramento", plan.Ticker(fresh.Profile),
                            plan.AssetClass, (double)Math.Abs(change), null, 0,
                            Notes: $"Troca de perfil de {old!.Profile} para {fresh.Profile}, competência {ym}",
                            ExternalId: $"{plan.Key}:{statement.PlanId}:{ym}:troca"));
                    staged[old!.Profile] = new Position { Quote = old.Quote };
                    switched = (after, fresh.Quote);
                }
                else if (old != null && found.Count == 0)
                {
                    // Dated the next day: a conversion cannot share a day with another
                    // row of the same ticker, and this month's contribution is one.
                    var after = close.AddDays(1).ToString("yyyy-MM-dd", Inv);
                    var value = transferred.Sum();
                    added.Add(new(after, "Conversão", "Venda", plan.Ticker(old.Profile), plan.AssetClass,
                        (double)source!.Units.Sum(), (double)old.Quote, (double)value,
                        Notes: $"Troca de perfil, competência {ym}", ExternalId: $"{plan.Key}:{statement.PlanId}:{ym}:troca:saida"));
                    added.Add(new(after, "Conversão", "Compra", plan.Ticker(fresh.Profile), plan.AssetClass,
                        (double)transferred.Sum(v => Units(v, fresh.Quote)), (double)fresh.Quote, (double)value,
                        Notes: $"Troca de perfil, competência {ym}", ExternalId: $"{plan.Key}:{statement.PlanId}:{ym}:troca:entrada"));
                    staged[old.Profile] = new Position { Quote = old.Quote };
                }
                staged[fresh.Profile] = next;
            }
            if (found.Count > 0) { issues.AddRange(found); blocked = true; }
            if (!blocked)
            {
                foreach (var (profile, position) in staged) positions[profile] = position;
                current = fresh!.Profile;
                previous = group.Key;
                rows.AddRange(added.OrderBy(r => r.Date, StringComparer.Ordinal));
                // After a switch inside one ticker the new profile's quote starts with the new units.
                quotes.AddRange(switched is { } start
                    ? [new(plan.Ticker(old!.Profile)!, day, old.Quote), new(plan.Ticker(fresh.Profile)!, start.Day, start.Quote)]
                    : blocks.Select(b => new StatementQuote(plan.Ticker(b.Profile)!, day, b.Quote)));
            }
            var shown = fresh ?? blocks[0];
            months.Add(new(ym, shown.Profile, plan.Ticker(shown.Profile), shown.Quote, shown.Total.Balance,
                blocked ? 0 : positions[shown.Profile].Units.Sum(), blocked ? "blocked" : "ok"));
        }

        // Rows of the same plan that did not come from a statement use another unit
        // (reais, not quotas). Writing next to them would count the position twice.
        // Every profile of the plan counts, including one this statement does not reach.
        var tickers = plan.Tickers.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recorded = (existing ?? []).Where(t => t.Status is not ("Cancelado" or "Cancelada")).ToList();
        var own = $"{plan.Key}:{statement.PlanId}:";
        var legacy = recorded.Where(t => t.Ticker != null && tickers.Contains(t.Ticker.Trim()) &&
            t.ExternalId?.StartsWith(plan.Key + ":", StringComparison.OrdinalIgnoreCase) != true).ToList();
        var closed = months.LastOrDefault(m => m.Status == "ok");
        // A contribution recorded at face value while its month had no quote gives way to the official rows.
        var removed = closed == null ? [] : recorded.Where(t => t.ExternalId is { } id &&
            id.StartsWith(own, StringComparison.OrdinalIgnoreCase) && id.EndsWith(PendingSuffix, StringComparison.Ordinal) &&
            id.Length == own.Length + 7 + PendingSuffix.Length &&
            string.CompareOrdinal(id.Substring(own.Length, 7), closed.Month) <= 0).ToList();
        var pending = new List<AddTransactionRequest>();
        decimal removedBrl = 0, contributedBrl = 0;
        if (legacy.Count > 0 && !migrate)
            issues.Add(new("", "legacy_rows", $"{legacy.Count} lançamento(s) do plano fora do extrato. Migre antes de gravar."));
        else if (legacy.Count > 0 && closed != null && statement.PlanId != null)
        {
            // Only plain contributions can be told apart from what the statement brings.
            var odd = legacy.Count(t => t.Type is not ("Compra" or "Aporte") || t.Group == "Conversão");
            if (odd > 0) issues.Add(new("", "legacy_unsupported", $"{odd} lançamento(s) do plano que não são aporte."));
            var through = DateOnly.ParseExact(closed.Month + "-01", "yyyy-MM-dd", Inv).AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd", Inv);
            var replaced = legacy.Where(t => string.CompareOrdinal(t.Date, through) <= 0).ToList();
            // What the ledger held and what the statement says must be the same money, year by year.
            var after = rows.Where(r => r.Type == "Aporte").GroupBy(r => r.Date[..4])
                .ToDictionary(g => g.Key, g => g.Sum(r => (decimal)r.TotalBrl));
            // A contribution entered after its month had closed: one row of the following month whose value
            // is exactly what the last year lacks belongs to the statement, not to the month still waiting.
            // Left as pending it would be counted twice. The earliest such row is taken, and only one.
            var lacking = after.GetValueOrDefault(through[..4]) -
                replaced.Where(t => t.Date.StartsWith(through[..4], StringComparison.Ordinal)).Sum(t => (decimal)t.TotalBrl);
            var following = DateOnly.ParseExact(closed.Month + "-01", "yyyy-MM-dd", Inv).AddMonths(1).ToString("yyyy-MM", Inv);
            if (lacking > 0.05m && legacy.Except(replaced).Where(t => t.Date.StartsWith(following, StringComparison.Ordinal))
                    .OrderBy(t => t.Date, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal)
                    .FirstOrDefault(t => Math.Abs((decimal)t.TotalBrl - lacking) <= 0.05m) is { } late)
                replaced.Add(late);
            var before = replaced.GroupBy(t => string.CompareOrdinal(t.Date, through) <= 0 ? t.Date[..4] : through[..4])
                .ToDictionary(g => g.Key, g => g.Sum(t => (decimal)t.TotalBrl));
            foreach (var year in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
                if (Math.Abs(before.GetValueOrDefault(year) - after.GetValueOrDefault(year)) > 0.05m)
                    issues.Add(new(year, "migration_mismatch", "Aportes do livro e do extrato não somam o mesmo no ano."));
            removedBrl = before.Values.Sum();
            contributedBrl = after.Values.Sum();
            // Later than the last published month: kept at face value on the current profile until its quote exists.
            pending.AddRange(legacy.Except(replaced).GroupBy(t => t.Date[..7]).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new AddTransactionRequest(g.Max(t => t.Date)!, "Fluxo externo", "Aporte", closed.Ticker, plan.AssetClass,
                    null, null, g.Sum(t => t.TotalBrl), Notes: "Contribuição aguardando a cota da competência",
                    ExternalId: $"{own}{g.Key}{PendingSuffix}")));
            removed.AddRange(legacy);
        }
        // Rows of this plan that this statement would not write again were written under another
        // layout, such as one asset per profile. Next to the new rows they would count the plan twice.
        var written = rows.Select(r => r.ExternalId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = closed == null ? 0 : recorded.Count(t => t.ExternalId is { } id &&
            id.StartsWith(own, StringComparison.OrdinalIgnoreCase) && !id.EndsWith(PendingSuffix, StringComparison.Ordinal) &&
            id.Length >= own.Length + 7 && string.CompareOrdinal(id.Substring(own.Length, 7), closed.Month) <= 0 && !written.Contains(id));
        if (stale > 0)
            issues.Add(new("", "stale_rows", $"{stale} lançamento(s) do plano gravados em outro formato. Desfaça a migração antes de gravar."));
        var byId = recorded.Where(t => t.ExternalId != null).ToLookup(t => t.ExternalId!, StringComparer.OrdinalIgnoreCase);
        var decided = rows.Select(r =>
        {
            var match = byId[r.ExternalId!].FirstOrDefault();
            var same = match != null && match.Date == r.Date && match.Type == r.Type &&
                string.Equals(match.Ticker, r.Ticker, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(match.TotalBrl - r.TotalBrl) < 0.005 && Math.Abs((match.Quantity ?? 0) - r.Quantity!.Value) < 0.00005;
            return new StatementRow(r, match == null ? "new" : same ? "existing" : "conflict");
        }).ToList();
        foreach (var row in decided.Where(r => r.Status == "conflict"))
            issues.Add(new(row.Transaction.Date[..7], "recorded_conflict", $"{row.Transaction.ExternalId} já gravado com outros valores."));

        var last = months.LastOrDefault(m => m.Status == "ok");
        return new(plan.Key, statement.PlanId, statement.PlanCnpj, last?.Month, last?.Ticker, last?.Units ?? 0, last?.BalanceBrl ?? 0,
            issues.Count == 0, months, decided, quotes, issues)
        {
            Swap = removed.Count == 0 ? null : new(removed.Select(t => t.Id).ToList(), pending, removedBrl, contributedBrl)
        };
    }
}
