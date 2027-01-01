using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class OfficialSeriesTests
{
    static string Row(string day, int cents)
    {
        var chars = ("01" + day + "02" + "PETR4").PadRight(245).ToCharArray();
        cents.ToString("D13").CopyTo(0, chars, 108, 13);
        return new string(chars);
    }
    internal static string FileContents(int year, int last, bool full)
    {
        var stamp = $"COTAHIST.{year}BOVESPA {year}1230";
        var lines = new List<string> { ("00" + stamp).PadRight(245) };
        for (int month = 1; month <= 12; month++)
            if (month != 4 && (full || month != 11)) lines.Add(Row($"{year}{month:00}01", 100));
        foreach (var day in new[] { 17, 22, 23 }) lines.Add(Row($"{year}04{day}", day == 23 ? last : 101));
        lines.Add(("99" + stamp + (lines.Count + 1).ToString("D11")).PadRight(245));
        return string.Join("\n", lines);
    }
    static Dictionary<string, Dictionary<string, double>> Archive(int year, int last, bool full)
    {
        using var input = new StringReader(FileContents(year, last, full));
        return B3OfficialMarketDataService.ParseCotahistStream(
            new B3OfficialMarketDataService.VerifiedArchive(input, year, default));
    }

    [Fact]
    public void HolidayCorrectionAndIncompleteYear()
    {
        var original = Archive(2025, 123, true)["PETR4"];
        var corrected = Archive(2025, 124, true)["PETR4"];
        Assert.Equal(1.23, original["2025-04"]);
        Assert.Equal(1.24, corrected["2025-04"]);
        Assert.Single(original.Keys, k => original[k] != corrected[k]);
        Assert.Throws<InvalidDataException>(() => Archive(2025, 125, false));
        Assert.Equal("PETR4", OfficialSeries.Symbol(" petr4.sa "));
    }

    private static double ReadApril(string content)
    {
        using var input = new StringReader(content);
        var verified = new B3OfficialMarketDataService.VerifiedArchive(input, 2025, default);
        return B3OfficialMarketDataService.ParseCotahistStream(verified)["PETR4"]["2025-04"];
    }

    [Theory]
    [InlineData("FROTA OCEÂNI", true)]
    [InlineData("FROTA OCEÂNI", false)]
    [InlineData("AÇÃO TESTE  ", true)]
    public void AnnualArchivePreservesPriceOffsetsForIssuerName(string name, bool utf8)
    {
        var original = Row("20250423", 12345);
        var bytes = utf8 ? System.Text.Encoding.UTF8 : System.Text.Encoding.Latin1;
        var encoded = System.Text.Encoding.Latin1.GetString(bytes.GetBytes(name));
        var row = original.Remove(27, 12).Insert(27, encoded);
        var archive = FileContents(2025, 12345, true).Replace(original, row);
        Assert.Equal(123.45, ReadApril(archive));
        // Newer B3 annual ZIPs count only the fourteen detail records.
        Assert.Equal(123.45, ReadApril(archive.Replace("00000000016", "00000000014")));
    }

    [Fact]
    public void InvalidWidthsCountsAndEnvelopesInvalidateTheEntireArchive()
    {
        var archive = FileContents(2025, 12345, true);
        var original = Row("20250423", 12345);
        foreach (var invalid in new[]
        {
            archive.Replace(original, original + " "),
            archive.Replace(original, original[..^1]),
            archive.Replace(original, original.Insert(30, "X")),
            archive.Replace(original, original.Remove(28, 1).Insert(28, "\u00c3!")),
            archive.Replace(original, original.Remove(109, 1).Insert(109, "\u00c3\u0082")),
            archive.Replace(original, original.Remove(108, 1).Insert(108, "X")),
            archive.Replace(original, original.Replace("20250423", "20250431")),
            archive.Replace("00000000016", "00000000015"),
            archive.Replace("00000000016", "00000000013"),
            archive.Replace("99COTAHIST.2025", "99COTAHIST.2024"),
            archive.Replace("COTAHIST.2025", "COTAHIST.2024"),
            archive[..archive.LastIndexOf("99COTAHIST", StringComparison.Ordinal)],
            archive + "\n" + original
        })
            Assert.Throws<InvalidDataException>(() => ReadApril(invalid));
    }

    sealed class Downloads : HttpMessageHandler
    {
        int count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (++count == 2) throw new HttpRequestException("Second download failed");
            using var stream = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("COTAHIST_A2025.TXT").Open()))
                writer.Write(FileContents(2025, 123, true));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) });
        }
    }

    [Fact]
    public async Task SecondDownloadFailureIsNotACompleteYear()
    {
        using var handler = new Downloads();
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var b3 = new B3OfficialMarketDataService(new StubHttpClientFactory(handler), cache);
        var first = await b3.FetchCotahistYearAsync(2025, null, default);
        Assert.Equal(12, first["PETR4"].Count);
        Assert.Empty(await b3.FetchCotahistYearAsync(2024, null, default));
        Assert.Equal(1.23, first["PETR4"]["2025-04"]);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task EmulatorScopeAndRevision()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-series-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var owners = Enumerable.Range(1, 21).Select(i => "user" + i).ToArray();
        var ops = db.Collection("users").Document(owners[^1]).Collection("transactions");
        foreach (var page in Enumerable.Range(1, 2001).Chunk(400))
        {
            var batch = db.StartBatch();
            foreach (var i in page) batch.Set(ops.Document(i.ToString("D5")), new { ownerId = owners[^1], ticker = i == 2001 ? "VALE3" : "PETR4", date = "2025-05-01", type = "Compra" });
            await batch.CommitAsync();
        }
        var reader = new FirestorePortfolioRepository(db);
        var universe = await OfficialSeries.Discover(reader, owners, default);
        Assert.True(universe.SetEquals(["PETR4", "VALE3"]));
        await ops.Document("00501").UpdateAsync("ownerId", "other");
        await Assert.ThrowsAsync<CompreiNoTopo.Application.Abstractions.PortfolioConflictException>(
            () => OfficialSeries.Discover(reader, owners, default));
        Task<int> Write(int v) => OfficialSeries.Publish(db, "PETR4", "b3.raw", Archive(2025, v, true)["PETR4"], DateTimeOffset.UtcNow, default);
        Assert.Equal(12, await Write(123));
        Assert.Equal(0, await Write(123));
        Assert.Equal(1, await Write(124));
        Assert.Throws<InvalidDataException>(() => Archive(2025, 125, false));
        var doc = db.Collection("market").Document("shared").Collection("monthlyCloses").Document("PETR4");
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        await repo.SaveCachedMonthlyClosesAsync("PETR4", new Dictionary<string, double> { { "2025-04", 99 } }, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => OfficialSeries.Publish(db, "PETR4", "yahoo.monthly",
            new Dictionary<string, double> { { "2025-04", 99 } }, DateTimeOffset.UtcNow, default));
        Assert.Equal(2, (await doc.Collection("seriesRevisions").GetSnapshotAsync()).Count);
        Assert.Equal(1.24, (await doc.GetSnapshotAsync()).GetValue<Dictionary<string, double>>("closes")["2025-04"]);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task EmulatorClosesOfBrapiStayBesideTheOfficialOnes()
    {
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-closes-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var factory = new FirestoreDbFactory(db);
        var repo = new FirestoreSharedMarketRepository(factory);
        var reader = new ClosesComparisonReader(factory);
        var market = db.Collection("market").Document("shared");
        var document = market.Collection("monthlyCloses").Document("PETR4");
        var months = new Dictionary<string, double> { ["2025-04"] = 10, ["2025-05"] = 20 };

        // Without an official series there is nothing to compare, and none is made up.
        Assert.False(await repo.SaveBrapiMonthlyClosesAsync("PETR4", months, default));
        Assert.False((await document.GetSnapshotAsync()).Exists);
        Assert.Equal("not_available", (await reader.ReadAsync(default)).Reason);

        await OfficialSeries.Publish(db, "PETR4", "b3.raw", months, DateTimeOffset.UtcNow, default);
        await OfficialSeries.Publish(db, "VALE3", "b3.raw", months, DateTimeOffset.UtcNow, default);
        var official = await document.GetSnapshotAsync();
        Assert.True(await repo.SaveBrapiMonthlyClosesAsync("PETR4", new Dictionary<string, double> { ["2025-04"] = 10, ["2025-05"] = 21 }, default));
        var beside = await document.GetSnapshotAsync();
        foreach (var field in new[] { "closes", "origins", "revision", "updatedAt" })
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(official.GetValue<object>(field)), System.Text.Json.JsonSerializer.Serialize(beside.GetValue<object>(field)));
        // The same closes are not written again.
        Assert.True(await repo.SaveBrapiMonthlyClosesAsync("PETR4", new Dictionary<string, double> { ["2025-04"] = 10, ["2025-05"] = 21 }, default));
        Assert.Equal(beside.UpdateTime, (await document.GetSnapshotAsync()).UpdateTime);

        // The next official collection keeps them, and the report has only the ticker that was compared.
        Assert.Equal(1, await OfficialSeries.Publish(db, "PETR4", "b3.raw", new Dictionary<string, double> { ["2025-06"] = 30 }, DateTimeOffset.UtcNow, default));
        var row = Assert.Single((await reader.ReadAsync(default)).Value!.Tickers);
        Assert.Equal(("PETR4", 2), (row.Ticker, row.Months));
        Assert.Equal(new CompreiNoTopo.Application.DTOs.CloseDifference("2025-05", 20, 21, 5), Assert.Single(row.Differences));

        // Ten years of both closes fit in the document and come back.
        var days = Enumerable.Range(0, 2500).ToDictionary(i => new DateOnly(2016, 1, 4).AddDays(i), i => 10 + i / 100d);
        await repo.SaveDailyClosesAsync([new("PETR4", "BRL", "brapi", days) { Adjusted = days }, new("VALE3", "BRL", "brapi", days) { Adjusted = days },
            new("ITUB4", "BRL", "brapi", days) { Adjusted = days }], default);
        var daily = await repo.GetDailyClosesAsync(["PETR4", "ITUB4", "MGLU3"], default);
        Assert.Equal(2, daily.Count);
        Assert.Equal((2500, 2500), (daily["ITUB4"].Closes.Count, daily["ITUB4"].Adjusted!.Count));

        // Only the differences of each document are read.
        await market.Collection("corporateEvents").Document("PETR4").SetAsync(new { eventsCount = 0, events = Array.Empty<object>() });
        await repo.SaveDividendDivergencesAsync("PETR4", [new("2025-05-02", "jcp", "amount", "b3", 1, 2, null, null)], default);
        var differences = await repo.GetDividendDivergencesAsync(["PETR4", "MGLU3"], default);
        Assert.Equal("amount", Assert.Single(Assert.Single(differences).Value).Reason);
        Assert.Equal("amount", Assert.Single((await repo.ReadDividendBaseAsync("PETR4", default))!.Divergences!).Reason);
    }
}
