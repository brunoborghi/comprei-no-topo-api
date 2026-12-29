using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

// Quotes are the published values of the plan profiles. Contributions, balances
// and the identifiers in the page header are synthetic.
public class IfmStatementTests
{
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
    static readonly (int Month, string Profile, decimal Quote)[] Path =
    [
        (5,"B3 Agressivo",46.4354m), (6,"B3 Agressivo",46.5766m), (7,"B3 Agressivo",47.1504m),
        (7,"B3 Conservador",48.4770m), (8,"B3 Conservador",49.0050m), (9,"B3 Conservador",49.5930m),
        (10,"B3 Conservador",49.9856m), (11,"B3 Conservador",50.5320m)
    ];

    // A statement that closes with itself: May opens the plan, July switches profile.
    internal static readonly PlanSource Ifm = new IfmStatementSource().Plan;
    internal static StatementSources Sources => new([new IfmStatementSource()]);

    internal static List<StatementBlock> Blocks(decimal contribution = 500)
    {
        var blocks = new List<StatementBlock>();
        decimal balance = 0, quote = 0;
        foreach (var (month, profile, q) in Path)
        {
            var day = new DateOnly(2026, month, 1);
            if (profile == "B3 Conservador" && month == 7)
            {
                // The old profile's block already took the month's yield.
                balance += contribution;
                blocks.Add(new(day, profile, q, 1.20m, new(contribution, 0, balance), new(contribution, 0, balance),
                    new(2 * contribution, 0, 2 * balance)));
                quote = q;
                continue;
            }
            var pct = quote == 0 ? 0 : decimal.Round((q / quote - 1) * 100, 2);
            var yield = quote == 0 ? 0 : decimal.Round(balance * (q / quote - 1), 2);
            if (profile == "B3 Agressivo" && month == 7)
            {
                balance += yield;
                blocks.Add(new(day, profile, q, pct, new(0, yield, 0), new(0, yield, 0), new(0, 2 * yield, 0)));
                continue;
            }
            balance += contribution + yield;
            blocks.Add(new(day, profile, q, pct, new(contribution, yield, balance), new(contribution, yield, balance),
                new(2 * contribution, 2 * yield, 2 * balance)));
            quote = q;
        }
        return blocks;
    }

    // Lays the blocks out like the portal's PDF: newest first, three rows per block,
    // the block header one point above its Total row, money right-aligned.
    internal static List<StatementWord> Words(IEnumerable<StatementBlock> blocks, int perPage = 3)
    {
        var words = new List<StatementWord>();
        void Text(int page, double left, double y, string text) => words.Add(new(page, left, left + 5 * text.Length, y, text));
        void Right(int page, double right, double y, string text) => words.Add(new(page, right - 5 * text.Length, right, y, text));
        Text(1, 46, 685, "Nome"); Text(1, 86, 685, "Participante:"); Text(1, 160, 685, "FULANO");
        Text(1, 343, 685, "CNPJ"); Text(1, 366, 685, "Plano:"); Text(1, 391, 685, "48.306.884/0001-33");
        Text(1, 343, 673, "CNPB:"); Text(1, 373, 673, "019.950.011-47");
        Text(1, 51, 649, "Matricula:"); Text(1, 110, 649, "0000");
        Text(1, 174, 618, "Valor"); Text(1, 196, 618, "Cota"); Text(1, 230, 618, "Rentab.");
        Text(1, 388, 618, "Movimento"); Text(1, 462, 618, "Rentab."); Text(1, 532, 618, "Saldo");
        Text(1, 60, 614, "Data"); Text(1, 122, 614, "Perfil"); Text(1, 307, 614, "Origem");
        var index = 0;
        foreach (var b in blocks.OrderByDescending(b => b.Month).ThenBy(b => b.Total.Balance == 0))
        {
            var page = index / perPage + 1;
            double y = 595 - index % perPage * 68;
            void Row(double at, string label, StatementOrigin o)
            {
                Text(page, 269, at, label);
                Right(page, 443, at, o.Movement.ToString("N2", Br));
                Right(page, 506, at, o.Yield.ToString("N2", Br));
                Right(page, 578, at, o.Balance.ToString("N2", Br));
            }
            Row(y, "Participante", b.Participant);
            Row(y - 14, "Patrocinadora", b.Sponsor);
            Row(y - 28, "Total", b.Total);
            Text(page, 51, y - 27, b.Month.ToString("dd/MM/yyyy"));
            var left = 103d;
            foreach (var part in b.Profile.Split(' ')) { Text(page, left, y - 27, part); left += 5 * part.Length + 3; }
            Right(page, 209, y - 27, b.Quote.ToString("0.0000", Br));
            Right(page, 252, y - 27, b.QuotePct < 0 ? $"({-b.QuotePct:0.00})".Replace('.', ',') : b.QuotePct.ToString("0.00", Br));
            Right(page, 540, 67, page.ToString());
            index++;
        }
        // A PDF library may return the words in any order.
        return words.OrderBy(w => w.Text, StringComparer.Ordinal).ToList();
    }

    static PortfolioTransaction Row(StatementRow r, int i) => new($"t{i}", "owner", r.Transaction.Date, r.Transaction.Group!,
        r.Transaction.Type, r.Transaction.Ticker, r.Transaction.AssetClass, r.Transaction.Quantity, r.Transaction.UnitPrice,
        r.Transaction.TotalBrl, 0, "Confirmado", "", ExternalId: r.Transaction.ExternalId);

    [Fact]
    public void ParserReadsBlocksByPositionAndKeepsNothingFromThePageHeader()
    {
        var blocks = Blocks();
        // A month with a loss: negative percentage in parentheses, negative yield with a sign.
        blocks[1] = blocks[1] with { QuotePct = -0.61m, Participant = blocks[1].Participant with { Yield = -204.45m } };
        var statement = IfmStatementParser.Parse(Words(blocks));

        Assert.Equal(0, statement.Unparsed);
        Assert.Equal("1995001147", statement.PlanId);
        Assert.Equal("48306884000133", statement.PlanCnpj);
        Assert.Equal(blocks.OrderByDescending(b => b.Month).ThenBy(b => b.Total.Balance == 0), statement.Blocks);
    }

    [Fact]
    public void LineOutsideTheKnownFormatBlocksTheWholeStatement()
    {
        var words = Words(Blocks());
        words.Add(new(2, 269, 300, 300, "Resgate"));
        words.Add(new(2, 420, 443, 300, "-100,00"));
        var statement = IfmStatementParser.Parse(words);
        var preview = PlanStatementImport.Build(Ifm, statement);

        Assert.True(statement.Unparsed > 0);
        Assert.False(preview.Writable);
        Assert.Empty(preview.Rows);
        Assert.All(preview.Months, m => Assert.Equal("blocked", m.Status));
        Assert.Contains(preview.Issues, i => i.Code == "unparsed_lines");
    }

    [Fact]
    public void StatementBecomesContributionsQuotesAndOneConversionPair()
    {
        var blocks = Blocks();
        var preview = PlanStatementImport.Build(Ifm, IfmStatementParser.Parse(Words(blocks)));

        Assert.True(preview.Writable);
        Assert.Empty(preview.Issues);
        Assert.Equal(7, preview.Months.Count);
        Assert.Equal(8, preview.Quotes.Count);
        Assert.Equal(("2026-11", "PREV-IFM-B3-CONS"), (preview.Through, preview.Ticker));
        var contributions = preview.Rows.Where(r => r.Transaction.Type == "Aporte").ToList();
        Assert.Equal(14, contributions.Count);
        Assert.All(contributions, r => Assert.Equal(DateTime.DaysInMonth(2026, int.Parse(r.Transaction.Date[5..7])),
            int.Parse(r.Transaction.Date[8..])));
        Assert.Equal(14, contributions.Select(r => r.Transaction.ExternalId).Distinct().Count());
        // July's contribution already buys the new profile.
        Assert.Equal("PREV-IFM-B3-CONS", contributions.First(r => r.Transaction.Date == "2026-07-31").Transaction.Ticker);
        var sell = preview.Rows.Single(r => r.Transaction.Type == "Venda").Transaction;
        var buy = preview.Rows.Single(r => r.Transaction.Type == "Compra").Transaction;
        Assert.Equal(("2026-08-01", "Conversão", "PREV-IFM-B3-AGR"), (sell.Date, sell.Group, sell.Ticker));
        Assert.Equal(("2026-08-01", "Conversão", "PREV-IFM-B3-CONS"), (buy.Date, buy.Group, buy.Ticker));
        Assert.Equal(sell.TotalBrl, buy.TotalBrl);

        // The rows and quotes value to the statement's own balance.
        var rows = preview.Rows.Select(Row).ToList();
        var stored = preview.Quotes.ToDictionary(q => (q.Ticker, DateOnly.ParseExact(q.Day, "yyyy-MM-dd")), q => q.Quote);
        var end = new DateOnly(2026, 12, 28);
        var context = new ConsolidationMarketContext(AsOfDate: end, PlanQuotes: PlanQuoteBook.Accept(rows, stored));
        var asset = Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: context));
        Assert.Equal("plan_quote", asset.Pricing!.Method);
        Assert.Equal((double)blocks[^1].Total.Balance, asset.BalanceBrl, 1);
    }

    [Fact]
    public void MonthThatDoesNotCloseBlocksItselfAndEveryLaterMonth()
    {
        var blocks = Blocks();
        var september = blocks.FindIndex(b => b.Month.Month == 9);
        blocks[september] = blocks[september] with
        {
            Participant = blocks[september].Participant with { Balance = blocks[september].Participant.Balance + 5 },
            Total = blocks[september].Total with { Balance = blocks[september].Total.Balance + 5 }
        };
        var preview = PlanStatementImport.Build(Ifm, new PlanStatement("1995001147", null, blocks, 0));

        Assert.False(preview.Writable);
        Assert.Contains(preview.Issues, i => i is { Month: "2026-09", Code: "balance_mismatch" });
        Assert.Equal(new[] { "ok", "ok", "ok", "ok", "blocked", "blocked", "blocked" }, preview.Months.Select(m => m.Status));
        Assert.Equal("2026-08", preview.Through);
        Assert.DoesNotContain(preview.Rows, r => string.CompareOrdinal(r.Transaction.Date, "2026-09") > 0);

        var gap = Blocks();
        gap.RemoveAll(b => b.Month.Month == 9);
        Assert.Contains(PlanStatementImport.Build(Ifm, new PlanStatement("1995001147", null, gap, 0)).Issues,
            i => i is { Month: "2026-10", Code: "missing_month" });
    }

    [Fact]
    public void RowsInReaisOfTheSamePlanPreventWritingAndKeepTheOldValuation()
    {
        var preview = PlanStatementImport.Build(Ifm, new PlanStatement("1995001147", null, Blocks(), 0));
        var legacy = new PortfolioTransaction("old", "owner", "2026-06-18", "Negociação", "Compra", "PREV-IFM-B3-CONS",
            Ifm.AssetClass, 1, 1000, 1000, 0, "Confirmado", "", ExternalId: "inv10:1");
        var blocked = PlanStatementImport.Build(Ifm, new PlanStatement("1995001147", null, Blocks(), 0), [legacy]);

        Assert.False(blocked.Writable);
        Assert.Contains(blocked.Issues, i => i.Code == "legacy_rows");
        var stored = preview.Quotes.ToDictionary(q => (q.Ticker, DateOnly.ParseExact(q.Day, "yyyy-MM-dd")), q => q.Quote);
        var accepted = PlanQuoteBook.Accept([legacy], stored)!;
        Assert.DoesNotContain(accepted.Keys, k => k.Symbol == "PREV-IFM-B3-CONS");
        Assert.Contains(accepted.Keys, k => k.Symbol == "PREV-IFM-B3-AGR");
    }

    internal sealed class Reader(IReadOnlyList<StatementWord> words) : IStatementReader
    {
        public IReadOnlyList<StatementWord> Words(Stream pdf) => words;
    }

    [Fact]
    public async Task PreviewComparesWithTheLedgerAndWritesNothing()
    {
        var repository = new PortfolioUseCasesTests.FakePortfolioRepository();
        var handler = new PreviewStatementHandler(repository, new Reader(Words(Blocks())), Sources);

        var first = await handler.ExecuteAsync("owner", Stream.Null, null, default);
        Assert.True(first.Writable);
        Assert.All(first.Rows, r => Assert.Equal("new", r.Status));
        Assert.Empty(repository.Transactions);

        // Already recorded rows are recognised, and a changed one is a conflict.
        repository.Transactions.AddRange(first.Rows.Take(4).Select(Row));
        repository.Transactions[0] = repository.Transactions[0] with { TotalBrl = repository.Transactions[0].TotalBrl + 1 };
        var second = await handler.ExecuteAsync("owner", Stream.Null, null, default);
        Assert.Equal(3, second.Rows.Count(r => r.Status == "existing"));
        Assert.Equal(1, second.Rows.Count(r => r.Status == "conflict"));
        Assert.False(second.Writable);
        Assert.Contains(second.Issues, i => i.Code == "recorded_conflict");
        Assert.Equal(4, repository.Transactions.Count);

        var unreadable = new PreviewStatementHandler(new PortfolioUseCasesTests.FakePortfolioRepository(), new Reader([]), Sources);
        Assert.Contains((await unreadable.ExecuteAsync("owner", Stream.Null, null, default)).Issues, i => i.Code == "unrecognized_layout");
    }
}
