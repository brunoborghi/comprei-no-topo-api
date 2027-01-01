using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

public class LedgerQueryTests
{
    static readonly DateOnly Today = new(2025, 2, 28);
    static PortfolioSnapshot Data(int count, string uid = "a", long revision = 1, int assets = 1) =>
        new(uid, [], Enumerable.Range(0, count).Select(i => new PortfolioTransaction(i.ToString("D5"), uid,
            "2025-01-02", "Renda", "Dividendo", "ABC" + (i % assets), "Ações BR", 1, 1.23, 1.23, 0, "Pago", "")).ToList(),
            [], [], [], new(), "", Coverage: new(revision, revision, count, 0, 0, true, "current"));

    sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2025, 3, 1, 1, 15, 0, TimeSpan.Zero);
    }

    sealed class Reader(PortfolioSnapshot snapshot, string expectedOwner = "a") : ILedgerReader, IMarketEvidenceReader
    {
        public int PortfolioReads { get; private set; }
        public int MarketReads { get; private set; }
        public ConsolidationMarketContext Market { get; } = new(CorporateDividendsByTicker:
            new Dictionary<string, List<HistoricalDividendEvent>> { ["ABC0"] = [] });

        public Task<PortfolioSnapshot> ReadPortfolioAsync(string ownerId, CancellationToken ct)
        {
            Assert.Equal(expectedOwner, ownerId);
            ct.ThrowIfCancellationRequested();
            PortfolioReads++;
            return Task.FromResult(snapshot);
        }

        public Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data, CancellationToken ct, DateOnly? since = null, bool prices = false)
        {
            Assert.Same(snapshot, data);
            ct.ThrowIfCancellationRequested();
            MarketReads++;
            return Task.FromResult(Market);
        }
    }

    [Fact]
    public async Task EndpointKeepsPrivateContractAndRejectsExpiredCursors()
    {
        const string owner = "user@test.com";
        const string path = "/api/v1/portfolio/ledger";
        var reader = new Reader(Data(3, owner), owner);
        using var root = new WebApplicationFactory<Program>();
        using var host = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", owner);
            builder.UseSetting("Firebase:ProjectId", "demo-ledger");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton<ILedgerReader>(reader);
                services.AddSingleton<IMarketEvidenceReader>(reader);
            });
        });
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(owner, false, "portfolio:read"));
        using var invalid = await client.GetAsync(path + "?from=2025-03-02&to=2025-02-01");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_ledger_filter", (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(0, reader.PortfolioReads);

        using var initial = await client.GetAsync(path + "?size=2&uid=foreign");
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.True(initial.Headers.CacheControl!.Private && initial.Headers.CacheControl.NoStore);
        var first = (await initial.Content.ReadFromJsonAsync<LedgerPage>())!;
        Assert.Equal(2, first.Rows.Length);
        Assert.Equal(3, first.KnownCount);
        var export = await client.GetFromJsonAsync<LedgerPage>(path + "?size=2&exportQuery=" + first.QueryId);
        Assert.Equal(3, export!.Rows.Length);
        Assert.Equal(first.QueryId, export.QueryId);
        Assert.Null(export.NextCursor);
        using var stale = await client.GetAsync(path + "?size=1&cursor=" + first.NextCursor);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("ledger_restart_required", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(0, reader.MarketReads);
    }

    [Theory]
    [InlineData("transactions", 0)]
    [InlineData("income", 1)]
    [InlineData("rights", 1)]
    public async Task HandlerUsesBrazilianDateAndPreservesTheWholePage(string view, int marketReads)
    {
        var snapshot = Data(3);
        var reader = new Reader(snapshot);
        var handler = new QueryLedgerHandler(reader, reader, new FixedClock());
        var filter = new LedgerFilter(view, From: "2025-01-01", Size: 2);
        var expected = LedgerQuery.Build(snapshot, "a", Today, filter, marketReads == 0 ? null : reader.Market);
        var actual = await handler.ExecuteAsync("a", filter, null, null, default);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));
        Assert.Equal(1, reader.PortfolioReads);
        Assert.Equal(marketReads, reader.MarketReads);
        Assert.Equal("2025-02", actual.Months.Last().Month);
    }

    [Fact]
    public async Task HandlerRejectsForeignAndStaleBooksBeforeLookingUpTickers()
    {
        var snapshot = Data(1);
        var foreignRow = Data(1);
        foreignRow.Transactions[0] = foreignRow.Transactions[0] with { OwnerId = "b" };
        foreach (var invalid in new[]
        {
            Data(1, uid: "b"),
            foreignRow,
            snapshot with { Coverage = null },
            snapshot with { Coverage = snapshot.Coverage! with { Complete = false } },
            snapshot with { Coverage = snapshot.Coverage! with { ProjectionRevision = 0 } }
        })
        {
            var reader = new Reader(invalid);
            var handler = new QueryLedgerHandler(reader, reader, new FixedClock());
            await Assert.ThrowsAsync<PortfolioConflictException>(() =>
                handler.ExecuteAsync("a", new("rights"), null, null, default));
            Assert.Equal(0, reader.MarketReads);
        }
    }

    [Fact]
    public async Task HandlerForwardsCursorAndExportWithoutMixingGenerations()
    {
        var reader = new Reader(Data(3));
        var handler = new QueryLedgerHandler(reader, reader, new FixedClock());
        var filter = new LedgerFilter(Size: 2);
        var page = await handler.ExecuteAsync("a", filter, null, null, default);
        var next = await handler.ExecuteAsync("a", filter, page.NextCursor, null, default);
        var export = await handler.ExecuteAsync("a", filter, null, page.QueryId, default);
        Assert.Equal(page.Rows.Concat(next.Rows), export.Rows);
        Assert.Equal(page.QueryId, next.QueryId);
        Assert.Equal(page.Revision, next.Revision);
        await Assert.ThrowsAsync<LedgerRestartException>(() =>
            handler.ExecuteAsync("a", filter, "invalid", null, default));
        await Assert.ThrowsAsync<LedgerRestartException>(() =>
            handler.ExecuteAsync("a", filter with { Q = "other" }, null, page.QueryId, default));
        var empty = await handler.ExecuteAsync("a", filter with { Q = "other" }, null, null, default);
        Assert.Empty(empty.Rows);
        Assert.Equal(0, empty.TotalCount);
        Assert.False(new LedgerFilter(From: "2025-02-01", To: "2025-01-31").Valid);
    }

    [Theory]
    [InlineData(499, 60)]
    [InlineData(500, 61)]
    [InlineData(501, 61)]
    [InlineData(2000, 61)]
    [InlineData(20000, 61)]
    public void Boundaries(int count, int assets)
    {
        var data = Data(count, assets: assets);
        var filter = new LedgerFilter("income", To: "2025-02-28");
        var market = new ConsolidationMarketContext(CorporateDividendsByTicker:
            data.Transactions.Select(t => t.Ticker!).Distinct().ToDictionary(k => k, _ => new List<HistoricalDividendEvent>()));
        var legacy = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(data.Transactions, [], Today, market);
        Assert.Equal(Math.Min(count, 500), legacy.Entries.Count);
        var first = LedgerQuery.Build(data, "a", Today, filter, market);
        Assert.Equal(count, first.TotalCount);
        Assert.Equal(count - 50, first.Omitted);
        Assert.Equal(1.23m * count, first.KnownAmountBrl);
        Assert.Equal(0m, first.Months.Last().AmountBrl);
        var export = LedgerQuery.Build(data, "a", Today, filter, market, exportQuery: first.QueryId);
        Assert.Equal(assets, export.Rows.Select(r => r.Instrument).Distinct().Count());
        Assert.Equal(first.KnownAmountBrl, export.Rows.Sum(r => r.AmountBrl));
        Assert.Equal(first.KnownAmountBrl, first.Months.Sum(m => m.AmountBrl));
        if (count != 501) return;
        List<LedgerRow> rows = [];
        for (LedgerPage? page = first; page != null; page = page.NextCursor is { } c ? LedgerQuery.Build(data, "a", Today, filter, market, c) : null)
            rows.AddRange(page.Rows);
        Assert.Equal(export.Rows, rows.ToArray());
        Assert.Equal(616.23m, rows.Sum(r => r.AmountBrl));
        Assert.Equal("00500", rows.Last().Id);
    }

    [Fact]
    public void SoleOlderMatchAndUnknownMonth()
    {
        var data = Data(501);
        data.Transactions[500] = data.Transactions[500] with { Date = "2024-12-31" };
        var filter = new LedgerFilter(Q: "00500", To: "2025-02-28");
        var only = LedgerQuery.Build(data, "a", Today, filter);
        Assert.Equal("2024-12", only.Months.First().Month);
        Assert.Equal(1.23m, Assert.Single(LedgerQuery.Build(data, "a", Today, filter, exportQuery: only.QueryId).Rows).AmountBrl);
        var gap = LedgerQuery.Build(data, "a", Today, filter with { View = "income" });
        Assert.Null(gap.TotalCount);
        Assert.Null(gap.Months.Last().AmountBrl);
        Assert.Throws<LedgerRestartException>(() => LedgerQuery.Build(data, "a", Today, filter with { View = "income" }, exportQuery: gap.QueryId));
    }

    [Fact]
    public void LinkedRightAndManualPaymentAreNotAddedTogether()
    {
        var data = Data(2);
        data.Transactions[0] = data.Transactions[0] with { Date = "2024-12-01", Type = "Compra", Quantity = 10 };
        data.Transactions[1] = data.Transactions[1] with { ExternalId = "abc#1", TotalBrl = 17 };
        var market = new ConsolidationMarketContext(CorporateDividendsByTicker:
            new Dictionary<string, List<HistoricalDividendEvent>>
            {
                ["ABC0"] = [new(new(2024,12,20),2,"BRL",PaymentDate:new(2025,1,2),EventId:"abc",
                    WithholdingNative:3,RecordDate:new(2024,12,20))]
            });
        var paid = LedgerQuery.Build(data, "a", Today, new("income", From: "2025-01-01", Status: "Pago",
            AssetClass: "Ações BR", Source: "manual", Instrument: "abc0"), market);
        Assert.Equal(17m, Assert.Single(paid.Rows).AmountBrl);
        var right = LedgerQuery.Build(data, "a", Today, new("rights", To: "2024-12-31"), market);
        Assert.Equal("linked", Assert.Single(right.Rows).Status);
        Assert.Equal(17m, right.KnownAmountBrl);
        Assert.False(new LedgerFilter(From: "2025-02-29").Valid);
        Assert.False(new LedgerFilter(Size: 201).Valid);
    }

    [Fact]
    public void SerializedExample()
    {
        var data = Data(2);
        var result = LedgerQuery.Build(data, "a", Today, new(Size: 1));
        var json = System.Text.Json.JsonSerializer.Serialize(result, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Contains("\"nextCursor\"", json);
        Assert.DoesNotContain("ownerId", json);
        Assert.DoesNotContain("readToken", json);
        if (Environment.GetEnvironmentVariable("LEDGER_EXAMPLE") is { } path) File.WriteAllText(path, json);
    }

    [Fact]
    public void BoundedStorageRangesPreserveTotalsForMixedDaysAndNegativeMovements()
    {
        var data = Data(413, assets: 5);
        var random = new Random(1725);
        for (int n = 0; n < data.Transactions.Count; n++)
            data.Transactions[n] = data.Transactions[n] with
            {
                Date = Today.AddDays(random.Next(-160, 70)).ToString("yyyy-MM-dd"),
                TotalBrl = (random.Next(20001) - 10000) / 100d
            };
        var index = LedgerIndex.Create("a", 1, data.Transactions)!;
        var view = new PortfolioSummaryView("a", 1, 4, 413, 0, 0, 0, 0, 0, DateTimeOffset.UnixEpoch);
        var records = data.Transactions.Select(LedgerQuery.TransactionRow)
            .OrderBy(r => r.Date, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
        foreach (var filter in new LedgerFilter[] { new(Size: 2), new(Size: 50),
            new(From: "2024-07-01", To: "2025-01-10", Size: 11), new(To: "2024-10-28", Size: 200),
            new(From: "2025-04-03", Size: 12), new(From: "2026-01-01") })
        {
            var full = LedgerQuery.Build(data, "a", Today, filter);
            var export = LedgerQuery.Build(data, "a", Today, filter, exportQuery: full.QueryId);
            string? cursor = null;
            var rows = new List<LedgerRow>();
            do
            {
                var plan = LedgerWindow.TryCreate(index, view, filter, Today, cursor)!;
                var ranges = plan.Ranges().ToArray();
                Assert.InRange(ranges.Length, 0, 3);
                Assert.InRange(ranges.Sum(r => r.Take), 0, filter.Size);
                var page = plan.Complete(ranges.SelectMany(r => records.Where(t =>
                    string.CompareOrdinal(t.Date, r.From) >= 0 && string.CompareOrdinal(t.Date, r.To) <= 0 &&
                    (r.After == null || string.CompareOrdinal(t.Id, r.After) > 0)).Take(r.Take)).ToList());
                Assert.Equal(full.Months, page.Months);
                Assert.Equal(full.TotalCount, page.TotalCount);
                Assert.Equal(full.KnownAmountBrl, page.KnownAmountBrl);
                Assert.Equal(full.CoverageStart, page.CoverageStart);
                Assert.Equal(page.TotalCount - page.Rows.Length, page.Omitted);
                rows.AddRange(page.Rows);
                Assert.True(rows.Count <= export.Rows.Length);
                cursor = page.NextCursor;
            } while (cursor != null);
            Assert.Equal(export.Rows, rows);
        }
    }

    [Fact]
    public void CursorCannotChangeOwnerRevisionEpochPublicationPeriodOrCivilDay()
    {
        var data = Data(4);
        var index = LedgerIndex.Create("a", 1, data.Transactions)!;
        var view = new PortfolioSummaryView("a", 1, 4, 4, 0, 0, 0, 0, 0, DateTimeOffset.UnixEpoch);
        var filter = new LedgerFilter(Size: 2);
        var window = LedgerWindow.TryCreate(index, view, filter, Today, null)!;
        var first = data.Transactions.Take(2).Select(LedgerQuery.TransactionRow).ToArray();
        var token = window.Complete(first).NextCursor!;
        Assert.Throws<PortfolioConflictException>(() => window.Complete(first.Take(1).ToArray()));
        Assert.Throws<PortfolioConflictException>(() => window.Complete([first[0], first[0]]));
        foreach (var other in new[] {view with { OwnerId = "b" }, view with { Revision = 2 },
            view with { ImportEpoch = 8 }, view with { PublishedAt = DateTimeOffset.UnixEpoch.AddSeconds(1) }})
        {
            var matchingIndex = LedgerIndex.Create(other.OwnerId, other.Revision, Data(4, other.OwnerId).Transactions)!;
            Assert.Throws<LedgerRestartException>(() => LedgerWindow.TryCreate(matchingIndex, other, filter, Today, token));
        }
        Assert.Throws<LedgerRestartException>(() => LedgerWindow.TryCreate(index, view, filter, Today.AddDays(1), token));
        Assert.Throws<LedgerRestartException>(() => LedgerWindow.TryCreate(index, view, filter with { From = "2025-01-01" }, Today, token));
        foreach (var bad in new[] { token + "X", "p1.2.A.x", "p1.2.2F.x", new string('x', 601) })
            Assert.Throws<LedgerRestartException>(() => LedgerWindow.TryCreate(index, view, filter, Today, bad));
    }

    [Fact]
    public void SameCountCannotMakeAnIndexValidForAnotherOwnerOrRevision()
    {
        var index = LedgerIndex.Create("a", 1, Data(4).Transactions)!;
        var view = new PortfolioSummaryView("a", 1, 0, 4, 0, 0, 0, 0, 0, DateTimeOffset.UnixEpoch);
        Assert.NotNull(LedgerWindow.TryCreate(index, view, new(), Today, null));
        Assert.Null(LedgerWindow.TryCreate(index, view with { OwnerId = "b" }, new(), Today, null));
        Assert.Null(LedgerWindow.TryCreate(index, view with { Revision = 2 }, new(), Today, null));
    }

    [Fact]
    public void UnknownCoverageUnsupportedFiltersAndUnsafeKeysCannotUseTheProjection()
    {
        var data = Data(2);
        var tx = data.Transactions[0];
        foreach (var invalid in new[] {tx with { Id = "💰" }, tx with { Date = "2025-02-29" },
            tx with { TotalBrl = double.NaN }, tx with { TotalBrl = 1e-12 }, tx with { Id = "../bad" }})
            Assert.Null(LedgerIndex.Create("a", 1, [invalid]));
        var index = LedgerIndex.Create("a", 1, data.Transactions)!;
        Assert.False(index.Covers("a", 1, 1));
        Assert.False((index with { Days = [new("2025-01-02", 2, 0)] }).Covers("a", 1, 2));
        foreach (var filter in new LedgerFilter[] {new("income"), new("rights"), new(Q: "007"),
            new(Status: "Pago"), new(Instrument: "A"), new(AssetClass: "Ações BR"), new(Source: "manual")})
            Assert.False(LedgerIndex.Supports(filter));
    }

    [Fact]
    public async Task FullQueriesAreMeasuredWithoutAccountOrFilterValues()
    {
        var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "CompreiNoTopo.Ledger" && instrument.Name == "ledger.reads")
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            foreach (var tag in tags) paths.Add(tag.Key + "=" + tag.Value);
        });
        listener.Start();
        var reader = new Reader(Data(2));
        var handler = new QueryLedgerHandler(reader, reader, new FixedClock());
        var first = await handler.ExecuteAsync("a", new(), null, null, default);
        await handler.ExecuteAsync("a", new(), null, first.QueryId, default);
        foreach (var filter in new LedgerFilter[] { new("income"), new("rights"), new(Q: "PRIVATE"), new(Status: "Pago") })
            await handler.ExecuteAsync("a", filter, null, null, default);
        foreach (var reason in new[] { "income", "rights", "search", "filter", "export", "unavailable" })
            Assert.Contains("path=full." + reason, paths);
        Assert.All(paths, value => Assert.True(value.StartsWith("path=full.") || value == "path=page"));
        Assert.DoesNotContain(paths, value => value.Contains("PRIVATE"));
    }

    [Fact]
    public void Restart()
    {
        var filter = new LedgerFilter();
        var page = LedgerQuery.Build(Data(501), "a", Today, filter);
        foreach (var (uid, rev, q) in new[] { ("b", 1, filter), ("a", 2, filter), ("a", 1, filter with { Q = "ABC" }) })
        {
            var data = Data(501, uid, rev);
            Assert.Throws<LedgerRestartException>(() => LedgerQuery.Build(data, uid, Today, q, cursor: page.NextCursor));
            Assert.Throws<LedgerRestartException>(() => LedgerQuery.Build(data, uid, Today, q, exportQuery: page.QueryId));
        }
    }
}
