using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Intelligence;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class FundamentusTests
{
    [Fact]
    public void ParsesByHeaderAndRespectsDisabledFields()
    {
        var rows = FundamentusTable.Parse("""
            <tr><th>Papel</th><th>ROE</th><th>P/VP</th><th>Div.Yield</th><th>P/L</th>
            <th>EV/EBITDA</th><th>ROIC</th><th>Cotação</th></tr>
            <tr><td><a>PETR4</a></td><td>27,82%</td><td>1,05</td><td>9,53%</td><td>-3,77</td>
            <td>-</td><td>21,41%</td><td>41,04</td></tr>
            """, false);
        var row = rows["PETR4"];
        Assert.Equal(-3.77, row.Pl);
        Assert.Equal(27.82, row.RoePct);
        Assert.Null(row.EvEbitda);
        Assert.Null(row.Filter("roePct, dy12m").DividendYieldPct);
        Assert.Empty(FundamentusTable.Parse("<html>blocked</html>", false));
    }

    [Fact]
    public void FundUsesSeparateColumns()
    {
        var row = FundamentusTable.Parse("""
            <tr><th>Papel</th><th>Cotação</th><th>FFO Yield</th><th>Dividend Yield</th>
            <th>P/VP</th><th>Vacância Média</th></tr>
            <tr><td>HGLG11</td><td>148,72</td><td>7,70%</td><td>9,04%</td>
            <td>0,90</td><td>0,00%</td></tr>
            """, true)["HGLG11"];
        Assert.Null(row.Pl);
        Assert.Equal(9.04, row.DividendYieldPct);
        Assert.Equal(0d, row.VacancyPct);
    }
}
