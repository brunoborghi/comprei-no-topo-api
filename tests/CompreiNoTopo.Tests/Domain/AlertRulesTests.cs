using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class AlertRulesTests
{
    [Theory]
    [InlineData("above_price", 40, 40.12, null, null, 40.12)]
    [InlineData("above_price", 40, 40, null, null, 40.0)]
    [InlineData("above_price", 40, 39.99, null, null, null)]
    [InlineData("below_price", 40, 39.99, null, null, 39.99)]
    [InlineData("below_price", 40, 40.01, null, null, null)]
    [InlineData("below_bazin", 35, 34.9, null, null, 34.9)]
    [InlineData("below_graham", 35, 35.1, null, null, null)]
    [InlineData("day_up_pct", 5, 40, 5.12, null, 5.12)]
    [InlineData("day_up_pct", 5, 40, -6.0, null, null)]
    [InlineData("day_down_pct", 5, 40, -5.0, null, -5.0)]
    [InlineData("day_down_pct", 5, 40, 6.0, null, null)]
    [InlineData("pvp_below", 0.95, 9.4, null, 10.0, 0.94)]
    [InlineData("pvp_below", 0.95, 9.6, null, 10.0, null)]
    // What is absent never fires, and neither does a target that says nothing or a rule nobody knows.
    [InlineData("day_up_pct", 5, 40, null, null, null)]
    [InlineData("pvp_below", 0.95, 9.4, null, null, null)]
    [InlineData("pvp_below", 0.95, 9.4, null, -10.0, null)]
    [InlineData("above_price", 0, 40, null, null, null)]
    [InlineData("day_down_pct", 0, 40, 0.0, null, null)]
    [InlineData("below_price", 40, 0, null, null, null)]
    [InlineData("dividend_announced", 1, 40, 5.0, 10.0, null)]
    [InlineData("other", 1, 40, 5.0, 10.0, null)]
    public void ARuleFiresWithTheValueItCompared(string rule, double target, double price, double? change, double? book, double? expected) =>
        Assert.Equal(expected, AlertRules.Fired(rule, target, price, change, book));

    [Fact]
    public void ThePriceTextsSayTheTargetThePriceAndItsHour()
    {
        var traded = new DateTimeOffset(2027, 1, 5, 17, 35, 0, TimeSpan.Zero);
        Assert.Equal("PETR4 acima de R$ 40,00", AlertRules.Title("above_price", "PETR4", 40, "BRL"));
        Assert.Equal("R$ 40,12 às 14:35. Cotação com 15 min de atraso.", AlertRules.Body("above_price", 40.12, 40.12, "BRL", traded, true));
        Assert.Equal("AAPL abaixo de US$ 1.250,50", AlertRules.Title("below_price", "AAPL", 1250.5, "USD"));
        Assert.Equal("US$ 1.250,00 às 14:35.", AlertRules.Body("below_price", 1250, 1250, "USD", traded, false));
        Assert.Equal("PETR4 abaixo do preço-teto de Bazin, R$ 35,00", AlertRules.Title("below_bazin", "PETR4", 35, "BRL"));
        Assert.Equal("PETR4 abaixo do valor de Graham, R$ 35,00", AlertRules.Title("below_graham", "PETR4", 35, "BRL"));
        Assert.Equal("PETR4 em alta de mais de 5% no dia", AlertRules.Title("day_up_pct", "PETR4", 5, "BRL"));
        Assert.Equal("PETR4 em queda de mais de 5,5% no dia", AlertRules.Title("day_down_pct", "PETR4", 5.5, "BRL"));
        Assert.Equal("-5,72% no dia, R$ 40,12 às 14:35. Cotação com 15 min de atraso.", AlertRules.Body("day_down_pct", -5.72, 40.12, "BRL", traded, true));
        Assert.Equal("MXRF11 com P/VP abaixo de 0,95", AlertRules.Title("pvp_below", "MXRF11", 0.95, "BRL"));
        Assert.Equal("P/VP de 0,94, com R$ 9,40 às 14:35. Cotação com 15 min de atraso.", AlertRules.Body("pvp_below", 0.94, 9.4, "BRL", traded, true));
    }

    [Fact]
    public void TheIncomeTextSaysTheKindTheAmountAndThePayment()
    {
        var announced = new DateOnly(2027, 3, 2);
        Assert.Equal("PETR4 anunciou JCP", AlertRules.IncomeTitle("PETR4", "jcp", false));
        Assert.Equal("PETR4 anunciou JCP de R$ 0,52 por ação, pagamento em 20/03.",
            AlertRules.IncomeBody("PETR4", "jcp", false, 0.52, "BRL", announced, new(2027, 3, 20), false));
        Assert.Equal("MXRF11 anunciou rendimento de R$ 0,0937 por cota, pagamento até 14/01/2028.",
            AlertRules.IncomeBody("MXRF11", "dividend", true, 0.0937, "BRL", announced, new(2028, 1, 14), true));
        Assert.Equal("PETR4 anunciou dividendo de R$ 1,10 por ação. A data de pagamento ainda não foi informada.",
            AlertRules.IncomeBody("PETR4", "dividend", false, 1.1, "BRL", announced, null, false));
        Assert.Equal("MXRF11 anunciou amortização", AlertRules.IncomeTitle("MXRF11", "amortization", true));
    }

    [Theory]
    [InlineData("above_price", "Um alerta seu disparou")]
    [InlineData("day_down_pct", "Um alerta seu disparou")]
    [InlineData("pvp_below", "Um alerta seu disparou")]
    [InlineData("dividend_announced", "Há provento novo")]
    public void TheDiscreetTextSaysOnlyThatThereIsSomething(string rule, string title) =>
        Assert.Equal((title, "Abra o app para ver."), AlertRules.Discreet(rule));

    [Fact]
    public void TheSameIncomeIsRecognizedWhenAnotherSourceWritesIt()
    {
        var day = new DateOnly(2027, 3, 10);
        string[] known = [AlertRules.IncomeKey("jcp", day, 0.52)];
        Assert.True(AlertRules.Known(known, "jcp", day, 0.52));
        Assert.True(AlertRules.Known(known, "jcp", day.AddDays(1), 0.5205));
        Assert.False(AlertRules.Known(known, "dividend", day, 0.52));
        Assert.False(AlertRules.Known(known, "jcp", day, 0.60));
        Assert.False(AlertRules.Known(known, "jcp", day.AddDays(30), 0.52));
        Assert.False(AlertRules.Known(["", "jcp|x|y"], "jcp", day, 0.52));
    }
}
