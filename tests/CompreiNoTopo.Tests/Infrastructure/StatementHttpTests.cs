using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Who may preview, record and undo a plan statement over HTTP, and that a refusal writes nothing.
public partial class PortfolioOperationTests
{
    internal const string Preview = Base + "statements/preview", Import = Base + "statements/import";
    internal static string Revert(string id) => Base + $"statements/migrations/{id}/revert";
    private static readonly string[] StatementRoutes = [Preview, Import, Revert("op-M")];

    private static WebApplicationFactory<Program> StatementHost(PortfolioUseCasesTests.FakePortfolioRepository repo,
        IAccountStatus? accounts = null) =>
        Host(services =>
        {
            if (accounts != null) services.AddSingleton(accounts);
            services.AddSingleton<ISharedMarketRepository>(new InMemorySharedMarketRepository());
            services.AddSingleton<IPortfolioReader>(repo);
            services.AddSingleton<IPortfolioCommitter>(repo);
            services.AddSingleton<IPortfolioProjection>(repo);
            services.AddSingleton<IOperationReceipts>(repo);
            services.AddSingleton<IPlanLedger>(repo);
            services.AddSingleton<IStatementReader>(new IfmStatementTests.Reader(IfmStatementTests.Words(IfmStatementTests.Blocks())));
        });

    internal static HttpClient Bearer(WebApplicationFactory<Program> host, string email, string? scopes = null, int minutes = 60)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, false, scopes, minutes));
        return client;
    }

    internal static async Task<HttpResponseMessage> Statement(HttpClient client, string path, string? key = null,
        long? revision = null, string type = "application/pdf")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        if (revision != null) request.Headers.Add("X-Expected-Revision", revision.ToString());
        if (!path.EndsWith("/revert", StringComparison.Ordinal))
        {
            request.Content = new ByteArrayContent([37, 80, 68, 70, 45, 1]);
            request.Content.Headers.ContentType = new(type);
        }
        return await client.SendAsync(request);
    }

    internal static async Task<HttpStatusCode> Status(HttpClient client, string path, string? key = null, long? revision = null) =>
        (await Statement(client, path, key, revision)).StatusCode;

    [Fact]
    public async Task StatementRoutesRefuseTheWrongCallerBeforeAnythingIsReadOrWritten()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = StatementHost(repo);
        using var anonymous = host.CreateClient();
        using var expired = Bearer(host, "user@test.com", minutes: -1);
        using var stranger = Bearer(host, "stranger@test.com");
        using var market = Bearer(host, "user@test.com", "market:read");
        using var reader = Bearer(host, "user@test.com", "portfolio:read");
        foreach (var path in StatementRoutes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(anonymous, path, "k", 17));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(expired, path, "k", 17));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(stranger, path, "k", 17));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(market, path, "k", 17));
        }
        // Reading the statement against the book is a read. Recording and undoing are writes.
        Assert.Equal(HttpStatusCode.Forbidden, await Status(reader, Import, "k", 17));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(reader, Revert("op-M"), "k", 17));
        Assert.Equal(0, repo.SnapshotCalls);

        using var preview = await Statement(reader, Preview);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.True(preview.Headers.CacheControl!.NoStore);
        Assert.True((await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("writable").GetBoolean());
        Assert.Equal((17, 0, 0), (repo.Revision, repo.Transactions.Count, repo.PlanQuotes.Count));
    }

    private sealed class Account : IAccountStatus
    {
        public Func<bool> Answer = () => true;
        public readonly List<string> Asked = [];
        public Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken ct)
        {
            Asked.Add(uid);
            return Task.FromResult(Answer());
        }
    }

    // The token is still valid in both cases. Only the routes that take rows out of the book ask for the account.
    [Theory]
    [InlineData(false, HttpStatusCode.Forbidden, "ACCESS_REVOKED")]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "IDENTITY_UNAVAILABLE")]
    public async Task ARevokedOrUnverifiableAccountCannotRecordOrUndoAStatement(bool offline, HttpStatusCode status, string code)
    {
        const string user = "user@test.com";
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var account = new Account { Answer = () => offline ? throw new HttpRequestException("offline") : false };
        using var host = StatementHost(repo, account);
        using var expired = Bearer(host, user, minutes: -1);
        using var market = Bearer(host, user, "market:read");
        using var reader = Bearer(host, user, "portfolio:read");
        using var client = Bearer(host, user);

        // A bad credential or scope is refused by itself, without a lookup.
        foreach (var path in StatementRoutes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(expired, path, "k", 17));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(market, path, "k", 17));
        }
        Assert.Equal(HttpStatusCode.Forbidden, await Status(reader, Import, "k", 17));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(reader, Revert("op-M"), "k", 17));
        Assert.Empty(account.Asked);

        foreach (var path in new[] { Import, Import + "?mode=migrate", Revert("op-M") })
        {
            using var refused = await Statement(client, path, "k", 17);
            Assert.Equal(status, refused.StatusCode);
            Assert.Equal(code, (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        Assert.Equal([user, user, user], account.Asked);
        Assert.Equal(0, repo.SnapshotCalls);

        // The preview records nothing and follows the token until it expires.
        Assert.Equal(HttpStatusCode.OK, await Status(client, Preview));
        Assert.Equal(3, account.Asked.Count);
        Assert.Equal((17, 0, 0), (repo.Revision, repo.Transactions.Count, repo.PlanQuotes.Count));

        // The refusal left no receipt behind: the same key records once the account answers.
        account.Answer = () => true;
        Assert.Equal(HttpStatusCode.OK, await Status(client, Import, "k", 17));
        Assert.Equal(18, repo.Revision);
    }

    [Fact]
    public async Task StatementRoutesRequireAKnownRequestAndTheRevisionOfThePreview()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = StatementHost(repo);
        using var client = Bearer(host, "user@test.com");
        async Task<string> Code(string path, string type = "application/pdf")
        {
            using var response = await Statement(client, path, "k", 17, type);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;
        }
        foreach (var path in new[] { Preview, Import })
        {
            Assert.Equal("unknown_mode", await Code(path + "?mode=replace"));
            Assert.Equal("unknown_source", await Code(path + "?source=nobody"));
            Assert.Equal("invalid_statement", await Code(path, "application/json"));
        }
        // No key, a key without a revision, and a revision that is not the book's.
        Assert.Equal(HttpStatusCode.PreconditionRequired, await Status(client, Import));
        Assert.Equal(HttpStatusCode.PreconditionRequired, await Status(client, Import, "k"));
        Assert.Equal(HttpStatusCode.PreconditionRequired, await Status(client, Revert("op-M")));
        Assert.Equal(HttpStatusCode.PreconditionRequired, await Status(client, Revert("op-M"), "k"));
        Assert.Equal(HttpStatusCode.Conflict, await Status(client, Import, "stale", 16));
        Assert.Equal(HttpStatusCode.NotFound, await Status(client, Revert("not.an.id"), "k", 17));
        Assert.Equal(HttpStatusCode.NotFound, await Status(client, Revert("op-M"), "k", 17));
        Assert.Equal((17, 0, 0), (repo.Revision, repo.Transactions.Count, repo.PlanQuotes.Count));

        using var paused = host.WithWebHostBuilder(builder => builder.UseSetting("Portfolio:PauseImports", "true"));
        using var held = Bearer(paused, "user@test.com");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Status(held, Import, "k", 17));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Status(held, Revert("op-M"), "k", 17));
        Assert.Equal(HttpStatusCode.OK, await Status(held, Preview));
        Assert.Equal((17, 0, 0), (repo.Revision, repo.Transactions.Count, repo.PlanQuotes.Count));

        // The owner comes from the token. The answer is private and carries no signature.
        using var recorded = await Statement(client, Import + "?ownerId=someone-else", "op-A", 17);
        var text = await recorded.Content.ReadAsStringAsync();
        Assert.True(recorded.StatusCode is HttpStatusCode.Forbidden, recorded.StatusCode + " " + text);
        using var own = await Statement(client, Import, "op-A", 17);
        text = await own.Content.ReadAsStringAsync();
        Assert.True(own.StatusCode == HttpStatusCode.OK, own.StatusCode + " " + text);
        Assert.True(own.Headers.CacheControl!.NoStore);
        Assert.DoesNotContain("signature", text);
        Assert.Equal(18, repo.Revision);
        Assert.NotEmpty(repo.Transactions);
        Assert.All(repo.Transactions, t => Assert.Equal("user@test.com", t.OwnerId));
        Assert.All(repo.PlanQuotes, q => Assert.Equal("user@test.com", q.OwnerId));
    }
}
