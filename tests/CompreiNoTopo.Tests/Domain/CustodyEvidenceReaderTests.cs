using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Services;
using System.Text.Json;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class CustodyEvidenceReaderTests
{
    static readonly DateOnly Day = new(2025, 2, 13);
    static readonly CustodyCredit Row = new("isin", "notice", "1", "credit", Day, "USD",
        3m, 6m, 1m, 0m, 5m, Day, "fx-slip", 25m, "statement");
    static MemoryStream FileOf(params CustodyCredit[] rows) =>
        new(JsonSerializer.SerializeToUtf8Bytes(new { Schema = "custody.v1", Account = "test", Credits = rows }));

    [Fact]
    public void SeparateDocumentsAndExplicitNulls()
    {
        var ev = new ForeignDistribution("isin", "notice", "1", Day.AddDays(-2), Day.AddDays(-1),
            Day, "USD", 2m, "issuer");
        foreach (var (row, status) in new[] { (Row, "consistent"), (Row with { Tax = null }, "review_deductions"),
                     (Row with { BrlPerUnit = null }, "missing_fx") })
        {
            using var file = FileOf(row);
            var credits = CustodyEvidenceReader.Read(file, "test");
            Assert.Equal(status, ForeignDividendEvidence.Check(ev, 3m, "position", credits).Status);
        }
    }

    [Fact]
    public void RejectAccountMixAndDuplicateOrIncompleteEvidence()
    {
        Assert.Throws<InvalidDataException>(() => CustodyEvidenceReader.Read(FileOf(Row), "other"));
        Assert.Throws<InvalidDataException>(() => CustodyEvidenceReader.Read(FileOf(Row, Row), "test"));
        Assert.Throws<InvalidDataException>(() => CustodyEvidenceReader.Read(
            FileOf(Row, Row with { CreditId = "another" }), "test"));
        Assert.Equal(2, CustodyEvidenceReader.Read(
            FileOf(Row, Row with { CreditId = "another", Part = "2" }), "test").Count);
        Assert.Throws<JsonException>(() => CustodyEvidenceReader.Read(new MemoryStream("{}"u8.ToArray()), "test"));
    }
}
