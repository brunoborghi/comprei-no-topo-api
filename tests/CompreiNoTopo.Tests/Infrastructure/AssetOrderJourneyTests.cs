using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    // The same synthetic entries and HTTP responses are replayed through the Flutter client.
    [Fact]
    public async Task AssetOrdersPreserveGrossAmountsIdentitiesAndRevisions()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        var trace = new List<object>();
        var ids = new HashSet<string>();
        async Task Read(long revision)
        {
            var book = await client.GetFromJsonAsync<JsonElement>(Base + "?includeIncomeEvidence=true");
            var coverage = book.GetProperty("coverage");
            Assert.Equal(revision, coverage.GetProperty("revision").GetInt64());
            Assert.Equal(revision, coverage.GetProperty("projectionRevision").GetInt64());
            Assert.True(coverage.GetProperty("complete").GetBoolean());
            Assert.True(ids.SetEquals(book.GetProperty("transactions").EnumerateArray()
                .Select(t => t.GetProperty("id").GetString()!)));
            // Keep this fixture limited to ledger and positions. No token or headers.
            trace.Add(new
            {
                method = "GET",
                response = new
                {
                    ownerId = book.GetProperty("ownerId"),
                    coverage,
                    assets = book.GetProperty("assets"),
                    transactions = book.GetProperty("transactions")
                }
            });
        }

        async Task<string> Write(string key, long revision, AddTransactionRequest? request, string? delete = null)
        {
            using var response = await Send(client, key, revision, request, delete);
            var receipt = await Receipt(response);
            var id = receipt.GetProperty("transactionId").GetString()!;
            Assert.Equal(revision + 1, receipt.GetProperty("revision").GetInt64());
            Assert.Equal(key, receipt.GetProperty("operationId").GetString());
            if (request is not null)
            {
                Assert.True(ids.Add(id));
                var tx = Assert.Single(repo.Transactions, row => row.Id == id);
                Assert.Equal(request.Quantity, tx.Quantity);
                Assert.Equal(request.UnitPrice, tx.UnitPrice);
                Assert.Equal(request.TotalBrl, tx.TotalBrl);
                Assert.Equal(request.FeesBrl, tx.FeesBrl);
                Assert.Equal(request.Currency, tx.Currency);
            }
            else
            {
                Assert.Equal(delete, id);
                Assert.True(ids.Remove(id));
            }
            using var replay = await Send(client, key, revision, request, delete);
            Assert.Equal(receipt.GetRawText(), (await Receipt(replay)).GetRawText());
            Assert.Equal(revision + 1, repo.Revision);
            Assert.Equal(ids.Count, repo.Transactions.Count);
            trace.Add(new
            {
                method = delete == null ? "POST" : "DELETE",
                revision,
                request,
                delete,
                response = await response.Content.ReadFromJsonAsync<JsonElement>()
            });
            await Read(revision + 1);
            return id;
        }

        var buy = new AddTransactionRequest("2026-01-02", "Negociação", "Compra", "SYN3", "Ações BR",
            10, 10.125, 101.25, 0.75);
        var sale = buy with
        {
            Date = "2026-01-05",
            Type = "Venda",
            Quantity = 2.5,
            UnitPrice = 12.346,
            TotalBrl = 30.86,
            FeesBrl = 0.12
        };
        var deposit = new AddTransactionRequest("2026-01-03", "Fluxo externo", "Aporte", "RDB-SYN",
            "Renda Fixa", null, null, 200);
        var withdrawal = deposit with { Type = "Retirada", TotalBrl = 120, FeesBrl = 2.5 };
        await Read(17);
        var purchaseId = await Write("buy-1", 17, buy);
        Assert.Equal(102, repo.Assets.Single().InvestedBrl);
        // Another client confirms a deposit after the sale preview.
        var depositId = await Write("deposit-2", 18, deposit);
        using var stale = await Send(client, "stale-sale", 18, sale);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var error = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("portfolio_conflict", error.GetProperty("code").GetString());
        Assert.Equal(19, repo.Revision);
        Assert.Equal(2, repo.Transactions.Count);
        trace.Add(new { method = "POST", revision = 18, request = sale, response = error, status = 409 });
        await Read(19);
        var sold = await Write("sale-1", 19, sale);
        var stock = repo.Assets.Single(a => a.Ticker == "SYN3");
        Assert.Equal(7.5, stock.Quantity);
        Assert.Equal(76.5, stock.InvestedBrl);
        await Write("undo-sale", 20, null, sold);
        Assert.Equal(102, repo.Assets.Single(a => a.Ticker == "SYN3").InvestedBrl);
        var secondSale = await Write("sale-2", 21, sale);
        Assert.NotEqual(sold, secondSale);
        var redemption = await Write("withdraw-1", 22, withdrawal);
        Assert.Equal(80, repo.Assets.Single(a => a.Ticker == "RDB-SYN").InvestedBrl);
        await Write("undo-withdraw", 23, null, redemption);
        Assert.Equal(200, repo.Assets.Single(a => a.Ticker == "RDB-SYN").InvestedBrl);
        Assert.Equal(7.5, repo.Assets.Single(a => a.Ticker == "SYN3").Quantity);
        Assert.True(ids.SetEquals([purchaseId, depositId, secondSale]));
        if (Environment.GetEnvironmentVariable("CNT_ASSET_ORDER_CAPTURE") is { Length: > 0 } path)
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(trace, JsonSerializerOptions.Web));
    }
}
