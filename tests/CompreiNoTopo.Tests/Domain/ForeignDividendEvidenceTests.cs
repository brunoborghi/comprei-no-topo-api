using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ForeignDividendEvidenceTests
{
    static readonly DateOnly Day = new(2025, 5, 8);
    static readonly ForeignDistribution Event = new("US-test", "notice", "1", Day.AddDays(-9),
        Day.AddDays(-8), Day, "USD", 2m, "issuer");
    static readonly CustodyCredit Row = new("US-test", "notice", "1", "credit", Day.AddDays(1),
        "USD", 2.5m, 5m, 1m, .25m, 5.2m, Day.AddDays(1), "contract", 19.50m, "statement");
    static ForeignCheck Check(params CustodyCredit[] rows) =>
        ForeignDividendEvidence.Check(Event, 2.5m, "position", rows);

    [Fact]
    public void IndependentlyDocumentedConversion()
    {
        Assert.Equal(new ForeignCheck("consistent", 5m, 3.75m, 19.50m), Check(Row));
        Assert.Equal("consistent", Check(Row with { Tax = 0, Fees = 0, NetBrl = 26 }).Status);
        Assert.Equal("review_brl", Check(Row with { NetBrl = 19.511m }).Status);
    }

    [Fact]
    public void NoInferredRateTaxFeesOrPosition()
    {
        Assert.Equal("missing_custody", Check().Status);
        Assert.Equal("missing_fx", Check(Row with { BrlPerUnit = null }).Status);
        Assert.Equal("missing_fx", Check(Row with { FxSource = "" }).Status);
        Assert.Equal("review_deductions", Check(Row with { Tax = null }).Status);
        Assert.Equal("review_deductions", Check(Row with { Fees = null }).Status);
        Assert.Equal("review_deductions", Check(Row with { Tax = 5 }).Status);
        Assert.Equal("review_position", Check(Row with { Units = 2.49m }).Status);
        Assert.Equal("review_gross", Check(Row with { Gross = 4.99m }).Status);
        Assert.Equal("review_custody", Check(Row with { Currency = "BRL" }).Status);
    }

    [Fact]
    public void IdentityPrecedesAmounts()
    {
        Assert.Equal("ambiguous", Check(Row, Row).Status);
        Assert.Equal("ambiguous", Check(Row, Row with { Part = "2" }).Status);
        Assert.Equal("missing_custody", Check(Row with { Instrument = "other" }).Status);
        Assert.Equal("review_event", ForeignDividendEvidence.Check(Event with { ExDate = null },
            2.5m, "position", [Row]).Status);
    }
}
