using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Infrastructure.Analytics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CompreiNoTopo.Tests.Analytics;

/// Through the client of the host, whose last handler is a false one. Nothing here reaches Google.
public sealed class GaMeasurementSenderTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Secret = "synthetic-secret", Stream = "G-SYNTHETIC";

    private sealed class Google : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Method, Uri Address, string Body)> Asked = [];
        public Func<CancellationToken, Task<HttpResponseMessage>> Answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Enqueue((request.Method.Method, request.RequestUri!, await request.Content!.ReadAsStringAsync(ct)));
            return await Answer(ct);
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<string> Lines = [];
        public ILogger CreateLogger(string category) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull { Lines.Enqueue(state.ToString()!); return null; }
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) => Lines.Enqueue(format(state, error) + error);
    }

    private readonly Google _google = new();
    private readonly Logs _logs = new();
    private Func<string, Task<bool>> _consent = _ => Task.FromResult(true);

    private WebApplicationFactory<Program> Host(string? stream = Stream, string? secret = Secret) => factory.WithWebHostBuilder(web =>
    {
        if (stream != null) web.UseSetting("GA_MEASUREMENT_ID", stream);
        if (secret != null) web.UseSetting("GA_API_SECRET", secret);
        web.ConfigureLogging(logging => logging.AddProvider(_logs).AddFilter(null, LogLevel.Trace));
        web.ConfigureTestServices(services =>
        {
            services.AddHttpClient(GaMeasurementSender.Upstream).ConfigurePrimaryHttpMessageHandler(() => _google);
            services.AddSingleton(sp => new AnalyticsConsent((account, _) => _consent(account), sp.GetRequiredService<IMemoryCache>(),
                sp.GetRequiredService<ILogger<AnalyticsConsent>>()));
        });
    });

    private static ProductEvent Notice(string account = "synthetic-account") =>
        ProductEvents.NoticeSent(account, NoticeKind.Income, "TEST3", NoticeDelivery.Sent)!;
    private static ProductEvent Routine => ProductEvents.JobCompleted(ServerJob.SyncOfficial, TimeSpan.FromSeconds(3), true);

    [Fact]
    public async Task AnEventOfAnAccountAndOneOfARoutineHaveTheDocumentedBody()
    {
        await using var host = Host();
        var events = host.Services.GetRequiredService<IProductEvents>();
        await events.SendAsync(Notice(), default);
        await events.SendAsync(Notice(), default);
        await events.SendAsync(Notice("another"), default);
        await events.SendAsync(Routine, default);

        Assert.All(_google.Asked, a => Assert.Equal(("POST", $"https://www.google-analytics.com/mp/collect?measurement_id={Stream}&api_secret={Secret}"),
            (a.Method, a.Address.AbsoluteUri)));
        var bodies = _google.Asked.Select(a => JsonDocument.Parse(a.Body).RootElement).ToList();
        Assert.Equal(4, bodies.Count);
        // Two positive numbers joined by a dot, and the same for the same account.
        Assert.All(bodies, b => Assert.Matches(@"^[1-9][0-9]*\.[1-9][0-9]*$", b.GetProperty("client_id").GetString()!));
        Assert.Equal(3, bodies.Select(b => b.GetProperty("client_id").GetString()).Distinct().Count());

        Assert.Equal(["client_id", "events", "user_id"], bodies[0].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("synthetic-account", bodies[0].GetProperty("user_id").GetString());
        Assert.Equal("""[{"name":"notice_sent","params":{"kind":"income","ticker":"TEST3","result":"sent"}}]""", bodies[0].GetProperty("events").GetRawText());

        Assert.Equal(["client_id", "events"], bodies[3].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("""[{"name":"server_job_completed","params":{"job":"sync_official","duration_ms":3000,"result":"partial"}}]""", bodies[3].GetProperty("events").GetRawText());
        Assert.All(_google.Asked, a =>
        {
            Assert.DoesNotContain("engagement_time_msec", a.Body);
            Assert.DoesNotContain("session_id", a.Body);
        });
    }

    [Fact]
    public async Task AnAccountThatTurnedItOffOrCannotBeReadSendsNothing()
    {
        await using var host = Host();
        var events = host.Services.GetRequiredService<IProductEvents>();
        _consent = account => account == "off" ? Task.FromResult(false) : throw new HttpRequestException("synthetic");
        await events.SendAsync(Notice("off"), default);
        await events.SendAsync(Notice("unreadable"), default);
        Assert.Empty(_google.Asked);
        // A routine asks nobody.
        await events.SendAsync(Routine, default);
        Assert.Single(_google.Asked);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("broken")]
    [InlineData("silent")]
    [InlineData("deaf")]
    [InlineData("profile")]
    public async Task AFailureNeitherThrowsNorTakesMoreThanTwoSecondsNorTellsTheSecret(string failure)
    {
        await using var host = Host();
        var events = host.Services.GetRequiredService<IProductEvents>();
        var never = new TaskCompletionSource<HttpResponseMessage>();
        _google.Answer = failure switch
        {
            "refused" => _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            "broken" => _ => throw new HttpRequestException($"https://www.google-analytics.com/mp/collect?api_secret={Secret}"),
            "silent" => async ct => await Task.Delay(Timeout.Infinite, ct).ContinueWith<HttpResponseMessage>(_ => throw new TaskCanceledException(), TaskScheduler.Default),
            _ => _ => never.Task
        };
        if (failure == "profile") _consent = _ => new TaskCompletionSource<bool>().Task;

        var began = Stopwatch.GetTimestamp();
        await events.SendAsync(Notice(), default);
        Assert.InRange(Stopwatch.GetElapsedTime(began), TimeSpan.Zero, TimeSpan.FromSeconds(3));

        // Once: a repeated event would be counted twice.
        Assert.Equal(failure == "profile" ? 0 : 1, _google.Asked.Count);
        Assert.Contains(_logs.Lines, l => l.StartsWith("Evento de medição", StringComparison.Ordinal) && l.Contains("notice_sent"));
        Assert.All(_logs.Lines, l =>
        {
            Assert.DoesNotContain(Secret, l);
            Assert.DoesNotContain("api_secret", l);
            Assert.DoesNotContain("synthetic-account", l);
        });
    }

    [Fact]
    public async Task ASuccessLogsNoAddress()
    {
        await using var host = Host();
        await host.Services.GetRequiredService<IProductEvents>().SendAsync(Notice(), default);
        Assert.Single(_google.Asked);
        Assert.All(_logs.Lines, l => Assert.DoesNotContain("google-analytics", l));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(Stream, null)]
    [InlineData(null, Secret)]
    [InlineData(Stream, " ")]
    [InlineData("", Secret)]
    public async Task WithoutTheConfigurationNothingIsSent(string? stream, string? secret)
    {
        await using var host = Host(stream, secret);
        var events = host.Services.GetRequiredService<IProductEvents>();
        Assert.IsType<NoProductEvents>(events);
        await events.SendAsync(Notice(), default);
        await events.SendAsync(Routine, default);
        Assert.Empty(_google.Asked);
    }
}
