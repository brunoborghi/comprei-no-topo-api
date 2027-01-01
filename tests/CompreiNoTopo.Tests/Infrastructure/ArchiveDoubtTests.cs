using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

/// Being in the dividend archive is not a gap. Only what the archive could not confirm is one, and in its own month.
public sealed class ArchiveDoubtTests
{
    static readonly PortfolioTransaction Buy = new("AAAA3", "u", "2024-01-02", "Negociação", "Compra", "AAAA3", "Ações BR",
        10, 10, 100, 0, "Confirmado", "");

    static ServerCorporateEvent Event(string? pay = "2024-02-20", double? amount = 1, string ex = "2024-02-06", int record = 5) =>
        new("e" + ex, "AAAA3", "dividend", ex, pay, amount, null, null, null, "BRL", "b3", "Dividendo", RecordDate: new(2024, 2, record));

    static Disclosure Paper(string record = "2024-02-05", string pay = "2024-02-20", double rate = 1) =>
        new("AAAA3", DateOnly.Parse(record), DateOnly.Parse(pay), rate, false, "cvm-ipe", record + pay, 1, new string('a', 64));

    static async Task<(ConsolidationMarketContext Market, ReturnReport Report)> Read(ServerCorporateEvent[] events, params Disclosure[] archive)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(archive);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, hash + ".json"), bytes);
            var releases = archive.Length == 0 ? PortfolioReleases.Empty : new(TestReleaseFiles.Source(new()
            { ["DIVIDEND_ARCHIVE_DIR"] = dir.FullName, ["DIVIDEND_ARCHIVE_SHA256"] = hash }));
            var store = new InMemorySharedMarketRepository();
            if (events.Length > 0) await store.SaveCachedCorporateEventsAsync("AAAA3", [.. events], default);
            var market = await new MarketEvidenceReader(store, null!, releases)
                .ReadMarketAsync(new("u", [], [Buy], [], [], [], [], ""), default);
            var prices = new Dictionary<(string, DateOnly), decimal>();
            for (var day = new DateOnly(2024, 1, 2); day <= new DateOnly(2024, 4, 30); day = day.AddDays(1))
                if (FixedIncomeYieldEngine.IsBusinessDay(day)) prices[("AAAA3", day)] = 10;
            market = market with { DailyBrlPrices = prices };
            return (market, PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [],
                new(2024, 4, 30), market).Returns!);
        }
        finally { dir.Delete(true); }
    }

    static string[] Warned(ReturnReport report) =>
        [.. report.DailyTwr!.Months.Where(m => m.Estimates.ContainsKey("known_payments_only")).Select(m => m.Month)];

    [Fact]
    public async Task AnArchiveThatAgreesWithTheSourceLeavesNoWarning()
    {
        var (_, plain) = await Read([Event()]);
        var (_, agreed) = await Read([Event()], Paper());
        Assert.Empty(Warned(plain));
        Assert.Empty(Warned(agreed));
        Assert.All(agreed.DailyTwr!.Months, m => Assert.Equal("verified", m.Quality));
        Assert.Equal(plain.DailyTwr!.Months.Select(m => m.ReturnPct), agreed.DailyTwr.Months.Select(m => m.ReturnPct));
        // The archive only told when the source's own event was paid.
        Assert.Empty(Warned((await Read([Event(pay: null)], Paper())).Report));
    }

    [Fact]
    public async Task WhatTheArchiveAddsOrContestsWarnsOnlyItsMonth()
    {
        Assert.Equal(["2024-03"], Warned((await Read([Event()], Paper(), Paper("2024-03-05", "2024-03-20"))).Report));
        Assert.Equal(["2024-02"], Warned((await Read([Event()], Paper(rate: 2))).Report));
        // Before the purchase nobody had the right to it.
        Assert.Empty(Warned((await Read([Event()], Paper(), Paper("2023-12-28", "2024-03-20"))).Report));
        // Announced to be paid after the report.
        Assert.Empty(Warned((await Read([Event()], Paper(), Paper("2024-04-10", "2024-05-20"))).Report));
    }

    [Fact]
    public async Task WithoutAnAnswerFromTheSourceEveryMonthIsStillWarned()
    {
        string[] all = ["2024-01", "2024-02", "2024-03", "2024-04"];
        Assert.Equal(all, Warned((await Read([], Paper())).Report));
        // An event the reader had to drop is a gap of the source, whatever the archive says.
        Assert.Equal(all, Warned((await Read([Event(), Event(amount: 0, ex: "2024-02-16", record: 15)], Paper())).Report));
    }

    [Fact]
    public async Task TheMonthlySeriesKeepsItsOwnRule()
    {
        var (market, _) = await Read([Event()], Paper());
        Assert.Equal(["AAAA3"], market.IncomeUnavailable!);
    }

    static string[] Gaps(ConsolidationMarketContext market)
    {
        var book = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [], new(2024, 4, 30), market)
            .DividendsSummary!.IncomeBook!;
        Assert.Equal(book.Complete, book.Gaps!.Count == 0);
        return [.. book.Gaps.SelectMany(g => g.Reasons)];
    }

    [Fact]
    public async Task TheIncomeBookIsIncompleteOnlyForWhatTheArchiveCouldNotConfirm()
    {
        Assert.Empty(Gaps((await Read([Event()])).Market));
        Assert.Empty(Gaps((await Read([Event()], Paper())).Market));
        Assert.Equal(["unconfirmed_distribution"], Gaps((await Read([Event()], Paper(), Paper("2024-03-05", "2024-03-20"))).Market));
        Assert.Equal(["unconfirmed_distribution"], Gaps((await Read([Event()], Paper(rate: 2))).Market));
        Assert.Empty(Gaps((await Read([Event()], Paper(), Paper("2023-12-28", "2024-03-20"))).Market));
        Assert.Equal(["source_unavailable"], Gaps((await Read([], Paper())).Market));
        Assert.Equal(["source_unavailable"], Gaps((await Read([])).Market));
        Assert.Equal(["invalid_event"], Gaps((await Read([Event(), Event(amount: 0, ex: "2024-02-16", record: 15)], Paper())).Market));
    }
}
