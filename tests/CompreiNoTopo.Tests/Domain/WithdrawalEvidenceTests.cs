using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class WithdrawalEvidenceTests
{
    [Fact]
    public void PrincipalMustBeDocumentedAndContinuous()
    {
        var first = new WithdrawalEvidence("account", "rdb", "lot", "one", new(2024, 1, 2),
            100, 40, 5, 1, 0, 44, 60, "statement");
        var second = first with { Movement = "two", OpeningPrincipal = 60, ClosingPrincipal = 20 };
        static string Check(params WithdrawalEvidence[] rows) =>
            WithdrawalEvidence.Check("account", "rdb", "lot", 100, rows);
        Assert.Equal("consistent", Check(first, second));
        Assert.Equal("missing_lot", Check());
        Assert.Equal("review_identity", Check(first, first));
        Assert.Equal("review_identity", Check(first, second with { Lot = "different" }));
        Assert.Equal("review_principal", Check(first with { RedeemedPrincipal = null }));
        Assert.Equal("review_principal", Check(first, second with { OpeningPrincipal = 61 }));
        Assert.Equal("review_credit", Check(first with { Tax = null }));
        Assert.Equal("review_credit", Check(first with { NetCredit = 45 }));
    }
}
