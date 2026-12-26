using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class OfficialSeriesTests
{
    static string Row(string day,int cents)
    {
        var chars = ("01"+day+"02"+"PETR4").PadRight(245).ToCharArray();
        cents.ToString("D13").CopyTo(0,chars,108,13);
        return new string(chars);
    }
    static string FileContents(int year,int last,bool full)
    {
        var lines = new List<string>{"00COTAHIST".PadRight(245)};
        for(int month=1;month<=12;month++)
            if(month!=4 && (full || month!=11)) lines.Add(Row($"{year}{month:00}01",100));
        foreach(var day in new[]{17,22,23}) lines.Add(Row($"{year}04{day}",day==23?last:101));
        lines.Add(("99".PadRight(31)+(lines.Count+1).ToString("D11")).PadRight(245));
        return string.Join("\n",lines);
    }
    static Dictionary<string,Dictionary<string,double>> Archive(int year,int last,bool full)
    {
        using var input = new StringReader(FileContents(year,last,full));
        return B3OfficialMarketDataService.ParseCotahistStream(
            new B3OfficialMarketDataService.VerifiedArchive(input,year,default));
    }

    [Fact]
    public void HolidayCorrectionAndIncompleteYear()
    {
        var original = Archive(2025,123,true)["PETR4"];
        var corrected = Archive(2025,124,true)["PETR4"];
        Assert.Equal(1.23,original["2025-04"]);
        Assert.Equal(1.24,corrected["2025-04"]);
        Assert.Single(original.Keys,k => original[k]!=corrected[k]);
        Assert.Throws<InvalidDataException>(()=>Archive(2025,125,false));
        Assert.Equal("PETR4",OfficialSeries.Symbol(" petr4.sa "));
    }

    sealed class Downloads : HttpMessageHandler
    {
        int count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if (++count == 2) throw new HttpRequestException("Second download failed");
            using var stream = new MemoryStream();
            using (var zip=new System.IO.Compression.ZipArchive(stream,System.IO.Compression.ZipArchiveMode.Create,true))
            using (var writer=new StreamWriter(zip.CreateEntry("COTAHIST_A2025.TXT").Open()))
                writer.Write(FileContents(2025,123,true));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new ByteArrayContent(stream.ToArray())});
        }
    }

    [Fact]
    public async Task SecondDownloadFailureIsNotACompleteYear()
    {
        using var handler = new Downloads();
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var b3 = new B3OfficialMarketDataService(new StubHttpClientFactory(handler),cache);
        var first = await b3.FetchCotahistYearAsync(2025,null,default);
        Assert.Equal(12,first["PETR4"].Count);
        Assert.Empty(await b3.FetchCotahistYearAsync(2024,null,default));
        Assert.Equal(1.23,first["PETR4"]["2025-04"]);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task EmulatorScopeAndRevision()
    {
        Assert.Equal("127.0.0.1:18587",Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db=new FirestoreDbBuilder{ProjectId="demo-series-"+Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection=Google.Api.Gax.EmulatorDetection.EmulatorOnly}.Build();
        var owners=Enumerable.Range(1,21).Select(i=>"user"+i).ToArray();
        var ops=db.Collection("users").Document(owners[^1]).Collection("transactions");
        foreach(var page in Enumerable.Range(1,2001).Chunk(400))
        {
            var batch=db.StartBatch();
            foreach(var i in page)batch.Set(ops.Document(i.ToString("D5")),new{ownerId=owners[^1],ticker=i==2001?"VALE3":"PETR4"});
            await batch.CommitAsync();
        }
        var universe=await OfficialSeries.Discover(db,owners,default);
        Assert.True(universe.SetEquals(["PETR4","VALE3"]));
        await ops.Document("00501").UpdateAsync("ownerId","other");
        await Assert.ThrowsAsync<InvalidDataException>(()=>OfficialSeries.Discover(db,owners,default));
        Task<int> Write(int v)=>OfficialSeries.Publish(db,"PETR4","b3.raw",Archive(2025,v,true)["PETR4"],DateTimeOffset.UtcNow,default);
        Assert.Equal(12,await Write(123));
        Assert.Equal(0,await Write(123));
        Assert.Equal(1,await Write(124));
        Assert.Throws<InvalidDataException>(()=>Archive(2025,125,false));
        var doc=db.Collection("market").Document("shared").Collection("monthlyCloses").Document("PETR4");
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        await repo.SaveCachedMonthlyClosesAsync("PETR4",new Dictionary<string,double>{{"2025-04",99}},default);
        await Assert.ThrowsAsync<InvalidDataException>(()=>OfficialSeries.Publish(db,"PETR4","yahoo.monthly",
            new Dictionary<string,double>{{"2025-04",99}},DateTimeOffset.UtcNow,default));
        Assert.Equal(2,(await doc.Collection("seriesRevisions").GetSnapshotAsync()).Count);
        Assert.Equal(1.24,(await doc.GetSnapshotAsync()).GetValue<Dictionary<string,double>>("closes")["2025-04"]);
    }
}
