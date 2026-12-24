using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class TwrPaymentsTests
{
    private static ConsolidatedDividendEntry Paid(string id, string date, double amount) =>
        new(id, date, date, "A", "FIIs", "Rendimento", 1, amount, "BRL", 1, amount, "test", "payment");

    private static DividendsConsolidatedSummary Book => new(60, 60, 5, 0, 0, [], [],
        [Paid("1", "2024-01-31", 10), Paid("2", "2024-02-01", 15), Paid("3", "2024-02-29", 15),
         Paid("investidor10:1", "2024-03-01", 20), Paid("5", "2024-02-01", 40) with { Status = "Previsto" }]);

    private static TwrPayments Reference => new("owner", new(2024, 2, 1), new(2024, 2, 29),
        [Paid("1", "2024-02-01", 1), Paid("2", "2024-02-01", 1), Paid("3", "2024-02-29", 4)]);

    [Fact]
    public void ReplacesPaidWindowWithoutMutatingBookOrCollapsingDistinctInstallments()
    {
        var book = Book;
        var selected = Reference.Select("owner", book);
        var paid = selected.Entries.Where(e => e.Status == "Pago").ToArray();
        Assert.Equal(5, paid.Length);
        Assert.Equal(5, paid.Select(e => e.Id).Distinct().Count());
        Assert.Equal(36, paid.Sum(e => e.NetTotalBrl));
        Assert.Contains(book.Entries.Last(), selected.Entries);
        Assert.Equal(60, book.Entries.Where(e => e.Status == "Pago").Sum(e => e.NetTotalBrl));
        Assert.Equal("1", book.Entries[0].Id);
        Assert.Equal(book.TotalAllTimeBrl, selected.TotalAllTimeBrl);
    }

    [Fact]
    public void DoesNotCrossOwnerBoundaries()
    {
        var book = Book;
        Assert.Same(book, Reference.Select("Owner", book));
        Assert.Same(book, (Reference with { OwnerId = "" }).Select("", book));
    }

    [Fact]
    public void RejectsPartialOrAmbiguousReferenceBeforeReplacingAnyPayment()
    {
        var reference = Reference;
        var p = reference.Entries[0];
        var invalid = new TwrPayments[]
        {
            reference with { Entries = [] }, reference with { Through = reference.From.AddDays(-1) },
            reference with { Entries = [p, p] }, reference with { Entries = [p, p with { NetTotalBrl = 2 }] },
            reference with { Entries = [p with { NetTotalBrl = double.NaN }] },
            reference with { Entries = [p with { NetTotalBrl = -1 }] },
            reference with { Entries = [p with { Date = "2024-03-01" }] },
            reference with { Entries = [p with { Date = "2024-02-30" }] },
            reference with { Entries = [p with { Status = "Previsto" }] }
        };
        foreach (var bad in invalid)
            Assert.Throws<InvalidDataException>(() => bad.Select("owner", Book));
    }
}
