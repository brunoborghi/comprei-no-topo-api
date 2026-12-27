using CompreiNoTopo.Application.UseCases.Portfolio;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class TaxScenarioTests
{
    static readonly DateOnly Today = new(2026, 6, 15);
    static readonly TaxScenario Example = new(2026, 6, "stock", 20000, 18000, 100, 500);

    [Fact]
    public void ExemptGainPreservesPriorLoss()
    {
        Assert.Equal(new TaxIllustration(1900, 1900, 0, 500, 0, 15, 0), Example.Calculate(Today));
        Assert.Equal(new TaxIllustration(1900.01m, 0, 500, 0, 1400.01m, 15, 210),
            (Example with { Sales = 20000.01m }).Calculate(Today));
    }

    [Theory]
    [InlineData("day_trade")]
    [InlineData("fii")]
    public void OtherScenariosDoNotUseStockThreshold(string category)
    {
        Assert.Equal(new TaxIllustration(1900, 0, 500, 0, 1400, 20, 280),
            (Example with { Category = category }).Calculate(Today));
        Assert.Equal(new TaxIllustration(-100, 0, 0, 600, 0, 20, 0),
            (Example with { Category = category, Cost = 20000 }).Calculate(Today));
    }

    [Fact]
    public void RejectIncompleteOrUnsupportedInputs()
    {
        Assert.Null((Example with { Month = 7 }).Calculate(Today));
        Assert.Null((Example with { Category = "BDR" }).Calculate(Today));
        Assert.Null((Example with { PriorLoss = null }).Calculate(Today));
        Assert.Null((Example with { Sales = 1.005m }).Calculate(Today));
        Assert.Null((Example with { SellingFees = -1 }).Calculate(Today));
    }

    [Fact]
    public async Task RequiresInvestorSession()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/api/v1/portfolio/tax-report/scenario", null);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
