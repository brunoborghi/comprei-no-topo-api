using System.Net;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class ClosesComparisonHttpTests
{
    private sealed class Reader(SourceReading<ClosesComparison> answer) : IClosesComparisonReader
    {
        public Task<SourceReading<ClosesComparison>> ReadAsync(CancellationToken ct) => Task.FromResult(answer);
    }

    private static async Task<(HttpStatusCode Status, string Body, bool Private)> Get(string? email, SourceReading<ClosesComparison> answer)
    {
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
            builder.UseSetting("Security:AdminEmails", "admin@test.com");
            builder.ConfigureTestServices(services => services.AddSingleton<IAccountStatus, ActiveAccount>().AddSingleton<IClosesComparisonReader>(new Reader(answer)));
        });
        using var client = host.CreateClient();
        if (email != null) client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, email == "admin@test.com"));
        using var response = await client.GetAsync("/api/v1/admin/market/closes/compare");
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.CacheControl is { NoStore: true, Private: true });
    }

    [Fact]
    public async Task OnlyTheAdministratorReadsTheComparison()
    {
        var report = new ClosesComparison(0.5, [new("PETR4", "2026-12-31T09:00:00.0000000Z", 3, "2026-09", "2026-11", [new("2026-10", 10, 9.9, -1)])]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(null, report)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("user@test.com", report)).Status);
        var answer = await Get("admin@test.com", report);
        Assert.Equal((HttpStatusCode.OK, true), (answer.Status, answer.Private));
        Assert.Equal("""{"thresholdPct":0.5,"tickers":[{"ticker":"PETR4","since":"2026-12-31T09:00:00.0000000Z","months":3,"from":"2026-09","through":"2026-11","differences":[{"month":"2026-10","cotahist":10,"brapi":9.9,"diffPct":-1}]}]}""", answer.Body);
    }

    [Fact]
    public async Task BeforeTheFirstCollectionThereIsNone()
    {
        var answer = await Get("admin@test.com", new(ReadingReasons.NotAvailable));
        Assert.Equal(HttpStatusCode.NotFound, answer.Status);
        Assert.Contains("\"not_available\"", answer.Body);
    }
}
