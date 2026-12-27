using CompreiNoTopo.Application.DTOs;
using System.Text.Json;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class MarketIdentityTests
{
    static readonly DateOnly Cut = new(2025, 1, 1);
    static readonly Instrument On = new("1", "issuer", "ON", "B3", "BRL");
    static readonly Instrument Pn = On with { Id = "2", ShareClass = "PN" };
    static readonly Instrument Foreign = new("3", "other", "common", "NYSE", "USD");
    static readonly InstrumentDirectory Directory = new([
        new(On,"ANT3",Cut.AddYears(-1),Cut), new(On,"NOV3",Cut),new(Pn,"NOV4",Cut),
        new(Foreign,"NOV3",Cut),new(On,"A-B",Cut),new(Pn,"AB",Cut)
    ]);

    [Fact]
    public void HistoryUsesEffectiveAliasAndVenue()
    {
        var before = Directory.Resolve("ant3", Cut.AddDays(-1), "B3").Match!;
        Assert.Null(Directory.Resolve("ANT3", Cut).Match);
        Assert.Equal(before, Directory.Resolve("NOV3", Cut, "B3").Match);
        Assert.Equal(before.IssuerId, Directory.Resolve("NOV4", Cut).Match!.IssuerId);
        Assert.NotEqual(before, Directory.Resolve("NOV4", Cut).Match);
        Assert.Equal(Foreign, Directory.Resolve("NOV3", Cut, "NYSE").Match);
        var ambiguous = Directory.Resolve("NOV3", Cut);
        Assert.Equal("ambiguous", ambiguous.Status);
        Assert.Null(ambiguous.Match);
        Assert.Equal(2, ambiguous.Candidates.Length);
    }

    [Fact]
    public void LegacyReadAndRollbackKeepCollisionReport()
    {
        var day = new DateOnly(2026, 12, 23);
        var registry = InstrumentDirectory.Catalog;
        Assert.NotEqual(registry.Resolve("PETR3", day).Match, registry.Resolve("PETR4", day).Match);
        Assert.Equal(registry.Resolve("PETR4", day).Match, registry.Resolve("petr4", day, "B3", true).Match);
        Assert.Equal(Pn, Directory.Resolve("AB", Cut, "B3").Match);
        Assert.Null(Directory.Resolve("AB", Cut, "B3", true).Match);
        Assert.Equal(2, Directory.Audit(Cut).Count());
        var a = new PrivateContract("u", "bank", "A", Cut);
        Assert.NotEqual(a, a with { ContractId = "B" });
        var position = new PositionKey("u", "account", On.Id);
        Assert.NotEqual(position, position with { InstrumentId = Pn.Id });
        Assert.NotEqual(new LotKey(position, "a"), new LotKey(position, "b"));
    }

    [Fact]
    public void JsonKeepsStatesAndPrecision()
    {
        var now = DateTimeOffset.Parse("2026-12-23T12:00:00Z");
        var field = new MarketReading(0, "percent", "observed", now.AddMinutes(-5), now.AddHours(1), "complete");
        MarketReading[] fields = [field,field with {Value=null},field with {Value=1.234567,ValidUntil=now},
            field with {Nature="illustrative"}];
        var json = JsonSerializer.Serialize(fields, JsonSerializerOptions.Web);
        var restored = JsonSerializer.Deserialize<MarketReading[]>(json, JsonSerializerOptions.Web)!;
        Assert.Equal(new[] { "observed", "missing", "stale", "illustrative" }, restored.Select(r => r.State(now)));
        Assert.Equal(1.234567, restored[2].Value);
        var row = MarketTrace.Attach(new("PETR4", "PETR4", "A", "B3", "EQUITY", "Ações BR", "BRL", "", 0), "brapi", now);
        Assert.Equal("cnt:br:002", MarketTrace.Key(row));
        Assert.Equal("unverified", row.Trace!.Fields["price"].State(now));
        Assert.NotEqual(MarketTrace.Key(row), MarketTrace.Key(row with { Exchange = "NYSE", Trace = null }));
        Assert.Null(MarketTrace.Attach(row with { Currency = "USD" }, "brapi", now).Trace!.Identity.Match);
    }
}
