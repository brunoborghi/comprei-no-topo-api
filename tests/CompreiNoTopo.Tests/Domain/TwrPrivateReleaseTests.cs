using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class TwrPrivateReleaseTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    public void Dispose() => dir.Delete(true);

    private static readonly PortfolioTransaction Row = new("doc","A","2024-01-01","Negociação","Compra","RDB-X",
        "Renda Fixa",100,1,100,0,"Confirmado","",YieldCurve:new("pct_cdi",100),ExternalId:"inv10:1");

    private string Write(string day="2024-01-02", bool duplicate=false, string symbol="RDB-X")
    {
        var p = new { id="1",day,symbol,netBrl=1 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            owner="A", from="2024-01-01", through="2024-01-02",
            transactionDigest=TwrPrivateRelease.Digest([Row]),
            balances=new[] {new { symbol="RDB-X", day="2024-01-02", balance=105 }},
            payments=duplicate ? new[]{p,p} : new[]{p}
        });
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        File.WriteAllBytes(Path.Combine(dir.FullName,hash+".json"),bytes);
        return hash;
    }

    [Fact]
    public void DigestPinsHistoricalEconomicsAndOwnerButAllowsFutureRows()
    {
        var release = TwrPrivateRelease.Load(dir.FullName,Write());
        var later = Row with {Id="next", ExternalId=null, Date="2024-01-03"};
        var accepted = release.Apply([later,Row with {Id="reimported"}],new());
        Assert.Equal(105m,accepted.InvestorRdbBalances![("A","RDB-X",new(2024,1,2))]);
        Assert.Equal(1,Assert.Single(accepted.InvestorPayments!.Entries).NetTotalBrl);
        foreach (PortfolioTransaction[] changed in new PortfolioTransaction[][]
        {
            [],[Row with {OwnerId="B"}],[Row, later with {OwnerId="B"}],
            [Row,Row],[Row with {TotalBrl=99}],[Row with {YieldCurve=new("pct_cdi",120)}],
            [Row with {Status="Cancelado"}],[Row with {ExternalId="other"}]
        })
        {
            var rejected = release.Apply(changed,accepted);
            Assert.Null(rejected.InvestorRdbBalances);
            Assert.Null(rejected.InvestorPayments);
        }
    }

    [Fact]
    public void UnrelatedInstrumentCannotReplaceOfficialPayments()
    {
        var release = TwrPrivateRelease.Load(dir.FullName,Write(symbol:"other"));
        var context = release.Apply([Row],new());
        Assert.Null(context.InvestorRdbBalances);
        Assert.Null(context.InvestorPayments);
    }

    [Fact]
    public void HostedManifestDrivesPrimaryButExpiresAtCutoff()
    {
        var release=TwrPrivateRelease.Load(dir.FullName,Write());
        var end=new DateOnly(2024,1,3);
        var context=release.Apply([Row],new(DailyBrlPrices:new Dictionary<(string,DateOnly),decimal>
            { [("A",end)] = 1 }, HistoricalDailyCdiPct:new Dictionary<DateOnly,double>
            { [end.AddDays(-1)]=0, [end]=0 }));
        var covered=new ConsolidatedDividendEntry("1","2024-01-02","","RDB-X","Renda Fixa","Rendimento",0,0,
            "BRL",1,8,"official","");
        var income=new DividendsConsolidatedSummary(10,0,0,0,0,[],[],
            [covered,covered with { Id="2", Date="2024-01-03",NetTotalBrl=2 }]);
        var report=ObservedReturns.Build([Row],[],end,context,income);
        Assert.Equal("daily_twr",report.PrimaryManagement!.Method);
        Assert.Equal((1.06m*107/105-1)*100,report.PrimaryManagement.LinkedPct!.Value,8);
        Assert.Equal(8m,report.PrimaryManagement.ComparisonPct);
        Assert.Equal(10,income.Entries.Sum(e=>e.NetTotalBrl));
    }

    [Fact]
    public void RejectsInvalidManifestOrTampering()
    {
        Assert.Throws<InvalidDataException>(()=>TwrPrivateRelease.Load(dir.FullName,Write("2024-01-03")));
        Assert.Throws<InvalidDataException>(()=>TwrPrivateRelease.Load(dir.FullName,Write(duplicate:true)));
        var hash = Write();
        File.AppendAllText(Path.Combine(dir.FullName,hash+".json")," ");
        Assert.Throws<InvalidDataException>(()=>TwrPrivateRelease.Load(dir.FullName,hash));
        Assert.Throws<InvalidDataException>(()=>TwrPrivateRelease.Load(dir.FullName,"../invalid"));
    }
}
