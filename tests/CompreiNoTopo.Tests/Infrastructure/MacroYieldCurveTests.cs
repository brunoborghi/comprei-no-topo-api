using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The curve of interest from the futures: synthetic contracts, and those of DI1 and DAP recorded with the key.
public sealed class MacroYieldCurveTests : IDisposable
{
    private const string Collected = "2026-12-30T12:00:00.0000000Z";
    // 29 and 28 December 2026.
    private const long Day = 1798502400, Before = Day - 86400;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 1000 });
    private readonly Net _net = new();
    public void Dispose() => _cache.Dispose();

    private static BrapiFuture Contract(string symbol, string? expiration, double? rate, long? date = Day) => new(symbol, "rate", expiration, date, 1, rate);

    private static List<YieldCurvePoint> Curve(BrapiFuture[] nominal, params BrapiFuture[] real) =>
        DadosDeMercadoService.CurveOf(nominal, real, Collected);

    [Fact]
    public void ThePointsAreOrderedByTermAndNamedByTheContract()
    {
        var points = Curve([Contract("DI1F29", "2029-01-02", 13.1), Contract("DI1F27", "2027-01-04", 14.9), Contract("DI1F28", "2028-01-03", 13.5)]);
        Assert.Equal([(1, "DI1F27", 14.9), (13, "DI1F28", 13.5), (25, "DI1F29", 13.1)], points.Select(p => (p.MaturityMonths, p.Label, p.PreRatePct)));
        Assert.All(points, p => Assert.True(p.Provenance is { Source: "b3_di1", Frequency: "daily", ReferenceDate: "2026-12-29", CollectedAt: Collected, State: "observed" }));
    }

    [Fact]
    public void TheRealRateIsOnlyWhereThereIsAContractWithinThreeMonths()
    {
        var points = Curve([Contract("DI1F28", "2028-01-03", 13.5), Contract("DI1F30", "2030-01-02", 13)],
            Contract("DAPQ28", "2028-08-15", 7), Contract("DAPX27", "2027-11-16", 7.5), Contract("DAPG28", "2028-02-15", 8));
        Assert.Equal(8, points[0].IpcaRealRatePct);
        Assert.Equal(5.092593, points[0].ImpliedInflationPct!.Value, 6);
        Assert.Equal((null, null), (points[1].IpcaRealRatePct, points[1].ImpliedInflationPct));
    }

    [Theory]
    [InlineData("2028-04-03", true)]
    [InlineData("2028-04-04", false)]
    [InlineData("2027-10-03", true)]
    [InlineData("2027-10-02", false)]
    public void ThreeMonthsCountOnBothSides(string expiration, bool near) =>
        Assert.Equal(near, Curve([Contract("DI1F28", "2028-01-03", 13.5)], Contract("DAP", expiration, 8))[0].IpcaRealRatePct is not null);

    [Fact]
    public void WhatCannotBeReadOrIsOfAnotherSessionIsLeftOut()
    {
        var points = Curve([Contract("DI1F28", "2028-01-03", 13.5), Contract("DI1N28", "2028-07-03", null), Contract("DI1F29", null, 13),
            Contract("DI1N29", "not a day", 13), Contract("DI1F31", "2031-01-02", 0), Contract("DI1F32", "2032-01-02", 12, Before),
            Contract("DI1F33", "2033-01-03", 12, null), Contract("DI1F20", "2020-01-02", 12), Contract("DI1F34", "2034-01-02", 12, long.MaxValue), Contract(null!, "2035-01-02", 12)],
            Contract("DAPG28", "2028-02-15", 8, Before));
        var point = Assert.Single(points);
        Assert.Equal(("DI1F28", null), (point.Label, point.IpcaRealRatePct));
    }

    [Fact]
    public void AContractOfPriceHasNoRateAndMakesNoCurve() =>
        Assert.Empty(Curve([new("WING27", "price", "2027-02-17", Day, 170514, null)]));

    // The macro reading

    private sealed class Net : HttpMessageHandler, IHttpClientFactory
    {
        private readonly List<string> _asked = [];
        public string? Nominal { get; set; }
        public string? Real { get; set; }
        public string[] Asked { get { lock (_asked) return [.. _asked]; } }
        public HttpClient CreateClient(string name) => new(this, false);

        /// Only the futures answer: the central bank is out.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "brapi.dev") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            lock (_asked) _asked.Add(request.RequestUri.Query);
            var body = request.RequestUri.Query.Contains("DI1", StringComparison.Ordinal) ? Nominal : Real;
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static string Contracts(string symbol, string expiration, double rate) => FormattableString.Invariant(
        $$"""{"asset":"X","contracts":[{"symbol":"{{symbol}}","quotationType":"rate","expirationDate":"{{expiration}}","date":{{Day}},"settlementRate":{{rate}}}]}""");

    private DadosDeMercadoService Service(IMemoryCache? cache = null) =>
        new(_net, cache ?? _cache, brapi: new(_net, new(_cache), () => "test-key"));

    [Fact]
    public async Task TheMacroReadingHasTheCurveEvenWithoutTheOtherSources()
    {
        _net.Nominal = Contracts("DI1F28", "2028-01-03", 13.5);
        _net.Real = Contracts("DAPG28", "2028-02-15", 8);
        var macro = await Service().GetMacroAsync(default);
        Assert.Equal("mixed", macro.Source);
        Assert.True(Assert.Single(macro.YieldCurves) is { Label: "DI1F28", PreRatePct: 13.5, IpcaRealRatePct: 8 });
        Assert.Equal(["?asset=DAP", "?asset=DI1"], _net.Asked.Order(StringComparer.Ordinal));
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    [Fact]
    public async Task TheRecordedContractsMakeTheCurveOfOneSession()
    {
        _net.Nominal = Recorded("futures-term-structure.DI1");
        _net.Real = Recorded("futures-term-structure.DAP");
        var curve = (await Service().GetMacroAsync(default)).YieldCurves;

        Assert.Equal(42, curve.Count);
        Assert.Equal(curve.Select(p => p.MaturityMonths).Distinct().Order(), curve.Select(p => p.MaturityMonths));
        // The day of the session is in seconds, at midnight UTC.
        Assert.All(curve, p => Assert.True(p.Provenance is { Source: "b3_di1", ReferenceDate: "2026-12-30", State: "observed" }));
        Assert.Equal((1, "DI1F27", 13.655), (curve[0].MaturityMonths, curve[0].Label, curve[0].PreRatePct));
        Assert.Equal((169, "DI1F41", 13.676), (curve[^1].MaturityMonths, curve[^1].Label, curve[^1].PreRatePct));
        // Percentages a year. Both assets are of the same session, so the real rate is there.
        Assert.All(curve, p => Assert.InRange(p.PreRatePct, 13, 14));
        Assert.True(curve.Single(p => p.Label == "DI1F28") is { IpcaRealRatePct: 6, ImpliedInflationPct: > 6.940 and < 6.941 });
        // Nobody traded this one in the session, and it has the settlement all the same.
        Assert.Equal(13.204, curve.Single(p => p.Label == "DI1X28").PreRatePct);
        // The nearest real contract is seven months away.
        Assert.True(curve[^1] is { IpcaRealRatePct: null, ImpliedInflationPct: null });
        Assert.Equal(22, curve.Count(p => p.IpcaRealRatePct is not null));
    }

    [Fact]
    public async Task TheCurveIsKeptForLongerThanTheReadingAndCollectedOnce()
    {
        _net.Nominal = Contracts("DI1F28", "2028-01-03", 13.5);
        _net.Real = """{"asset":"DAP","contracts":[]}""";
        var service = Service();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => service.GetMacroAsync(default)));
        _cache.Remove("ddm:macro:False:False:False");
        Assert.Single((await service.GetMacroAsync(default)).YieldCurves);
        Assert.Equal(2, _net.Asked.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"asset":"DI1","contracts":null}""")]
    [InlineData("""{"asset":"DI1","contracts":[null]}""")]
    [InlineData("""{"asset":"DI1","contracts":{}}""")]
    public async Task WithoutTheNominalContractsTheReadingGoesOnWithoutACurve(string? body)
    {
        _net.Nominal = body;
        _net.Real = Contracts("DAPG28", "2028-02-15", 8);
        var macro = await Service().GetMacroAsync(default);
        Assert.Empty(macro.YieldCurves);
        Assert.Equal("unavailable", macro.Source);
    }

    [Fact]
    public async Task WithoutTheRealContractsTheNominalCurveStays()
    {
        _net.Nominal = Contracts("DI1F28", "2028-01-03", 13.5);
        Assert.True(Assert.Single((await Service().GetMacroAsync(default)).YieldCurves) is { PreRatePct: 13.5, IpcaRealRatePct: null, ImpliedInflationPct: null });
    }
}
