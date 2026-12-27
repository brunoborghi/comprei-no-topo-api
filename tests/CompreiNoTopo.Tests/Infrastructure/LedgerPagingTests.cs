using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS", null)]
    public Task StoragePagesMatchTheWholeLedgerAndRestartOnChangedContext() => CheckLedgerAsync(false);

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_OPERATIONS", null)]
    public Task ConvertedLedgerMatchesEveryPageAndExport() => CheckLedgerAsync(true);

    private static async Task CheckLedgerAsync(bool converted)
    {
        Assert.Equal(converted ? "127.0.0.1:18591" : "127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-ledger-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        const string uid = "user@test.com";
        var owner = db.Collection("users").Document(uid);
        var repo = new FirestorePortfolioRepository(db);
        using var host = Host(repo);
        using var client = Client(host);
        using var other = Client(host, "admin@test.com");
        var batch = db.StartBatch();
        string[] dates = ["2024-12-27", "2025-02-01", "2025-02-02", "2025-02-04", "2025-04-09"];
        for (var i = 0; i < 61; i++)
        {
            batch.Create(owner.Collection("transactions").Document($"t{i:D3}"), new
            {
                ownerId = uid,
                date = dates[i % dates.Length],
                type = "Compra",
                ticker = "TEST3",
                assetClass = "Ações BR",
                quantity = 1,
                unitPrice = 1.23,
                totalBrl = 1.23 + i
            });
        }
        await batch.CommitAsync();
        const string route = Base + "ledger?size=";
        var legacy = await client.GetFromJsonAsync<LedgerPage>(route + "3");
        Assert.Equal(61, legacy!.KnownCount);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
        if (converted)
        {
            var old = (await client.GetFromJsonAsync<LedgerPage>(route + "3"))!;
            await repo.ConvertLedgerAsync(uid, 1, true, true, default);
            await Restart(client, "3&cursor=" + Uri.EscapeDataString(old.NextCursor!));
            await Restart(client, "3&exportQuery=" + old.QueryId);
        }
        var state = owner.Collection("consolidated").Document("revision");
        Assert.True((await state.GetSnapshotAsync()).ContainsField("ledgerDaysV1"));
        var whole = await repo.ReadCompleteAsync(uid, default);
        const string from = "2024-11-01", to = "2025-05-31";
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Sao_Paulo"));
        var expected = LedgerQuery.Build(whole, uid, today, new(From: from, To: to, Size: 200));
        foreach (var size in new[] { 1, 5, 7, 16, 50, 61, 200 })
        {
            var url = route + size + "&from=" + from + "&to=" + to;
            var rows = new List<LedgerRow>();
            var page = (await client.GetFromJsonAsync<LedgerPage>(url))!;
            var query = page.QueryId;
            var initial = page;
            Assert.StartsWith("p1.", query);
            while (true)
            {
                Assert.Equal(query, page.QueryId);
                Assert.Equal(expected.KnownAmountBrl, page.KnownAmountBrl);
                Assert.Equal(expected.Months, page.Months);
                Assert.Null(page.Months[0].AmountBrl);
                Assert.Equal(0m, page.Months[2].AmountBrl);
                Assert.Equal(expected.CoverageStart, page.CoverageStart);
                Assert.Equal(expected.TotalCount, page.TotalCount);
                Assert.Equal(61 - page.Rows.Length, page.Omitted);
                Assert.Equal(Math.Min(61 - rows.Count, size), page.Rows.Length);
                rows.AddRange(page.Rows);
                if (page.NextCursor == null) break;
                Assert.True(rows.Count < 61);
                page = (await client.GetFromJsonAsync<LedgerPage>(url + "&cursor=" + Uri.EscapeDataString(page.NextCursor)))!;
            }
            Assert.Equal(expected.Rows, rows);
            var export = (await client.GetFromJsonAsync<LedgerPage>(url + "&exportQuery=" + query))!;
            Assert.Equal(query, export.QueryId);
            Assert.Equal(expected.Rows, export.Rows);
            Assert.Null(export.NextCursor);
            Assert.Equal(0, export.Omitted);
            if (size == 50 && Environment.GetEnvironmentVariable("LEDGER_PAGES_FIXTURE") is { } path)
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(
                    new { initial, last = page, export }, JsonSerializerOptions.Web));
        }
        var onlyFeb = (await client.GetFromJsonAsync<LedgerPage>(route + "50&from=2025-02-02&to=2025-02-02"))!;
        Assert.Equal(12, onlyFeb.KnownCount);
        Assert.All(onlyFeb.Rows, x => Assert.Equal("2025-02-02", x.Date));
        var empty = (await client.GetFromJsonAsync<LedgerPage>(route + "50&to=2024-11-30"))!;
        Assert.Empty(empty.Rows);
        Assert.Equal(0, empty.KnownCount);
        var search = (await client.GetFromJsonAsync<LedgerPage>(route + "3&q=t030"))!;
        Assert.Equal("t030", Assert.Single(search.Rows).Id);
        Assert.DoesNotContain("p1.", search.QueryId);
        var first = (await client.GetFromJsonAsync<LedgerPage>(route + "3"))!;
        using var fallback = Host(new FirestorePortfolioRepository(db, ledgerPaging: false));
        using var fallbackClient = Client(fallback);
        var full = (await fallbackClient.GetFromJsonAsync<LedgerPage>(route + "3"))!;
        Assert.False(LedgerIndex.IsPaged(full.QueryId));
        Assert.Equal(first.Rows, full.Rows);
        Assert.Equal(first.Months, full.Months);
        Assert.Equal(first.KnownAmountBrl, full.KnownAmountBrl);
        var originalPage2 = await client.GetFromJsonAsync<LedgerPage>(route + "3&cursor=" + full.NextCursor);
        Assert.Equal(full.QueryId, originalPage2!.QueryId);
        Assert.Equal(expected.Rows.Skip(3).Take(3), originalPage2.Rows);
        var next = "&cursor=" + Uri.EscapeDataString(first.NextCursor!);
        var csv = "&exportQuery=" + first.QueryId;
        foreach (var suffix in new[] { "4" + next, "3&from=2024-01-01" + next, "3" + next + "X", "3" + next + csv, "3&q=t" + csv })
            await Restart(client, suffix);
        await Restart(fallbackClient, "3" + next);
        await Restart(other, "3" + next);
        await Restart(other, "3" + csv);
        var second = new FirestorePortfolioRepository(db);
        await new DeleteTransactionUseCase(second, second, second).ExecuteAsync(uid, "t004", default);
        await Restart(client, "3" + next);
        await Restart(client, "3" + csv);
        var after = (await client.GetFromJsonAsync<LedgerPage>(route + "3"))!;
        Assert.Equal(60, after.KnownCount);
        Assert.StartsWith("p1.", after.QueryId);
        var transactions = owner.Collection("transactions");
        var edited = after.Rows[0].Id;
        if (converted)
        {
            var block = (await transactions.Limit(61).GetSnapshotAsync()).Documents
                .Single(d => d.ContainsField(new FieldPath("rows", edited)));
            await block.Reference.UpdateAsync(new Dictionary<FieldPath, object> { [new("rows", edited, "totalBrl")] = 999 });
        }
        else await transactions.Document(edited).UpdateAsync("totalBrl", 999);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(route + "3")).StatusCode);

        static async Task Restart(HttpClient client, string suffix)
        {
            var result = await client.GetAsync(route + suffix);
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
            Assert.Equal("ledger_restart_required", (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
    }
}
