using System.Net;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PushSenderTests
{
    private static string Fcm(string body) => body.Replace("FCM", "type.googleapis.com/google.firebase.fcm.v1.FcmError", StringComparison.Ordinal);

    private sealed class Service(Func<string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<(string Url, string? Credential, JsonElement Message)> Requests = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var message = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("message");
            lock (Requests) Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), message));
            var (status, body) = answer(message.GetProperty("token").GetString()!);
            return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Lines : ILogger<PushSender>
    {
        public readonly List<string> Text = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        { lock (Text) Text.Add(format(state, error) + error); }
    }

    private static PushSender Sender(Service service, Lines? log = null, string? project = "demo-push", Func<CancellationToken, Task<string>>? credential = null) =>
        new(service, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FIREBASE_PROJECT_ID"] = project }).Build(),
            log ?? new Lines(), credential ?? (_ => Task.FromResult("synthetic-credential")));

    private static readonly PushMessage Message = new("TEST3 acima de R$ 40,00", "R$ 40,12 às 14:35.", "alert-1", "TEST3", "notice-1");

    [Fact]
    public async Task EachDeviceGetsTheTextAndWhereTheTouchLeads()
    {
        var service = new Service(_ => (HttpStatusCode.OK, "{}"));
        var result = await Sender(service).SendAsync(Message, ["one", "two", "one", " "], default);
        Assert.Equal((2, 0), (result.Sent, result.InvalidTokens.Count));
        Assert.Equal(["one", "two"], service.Requests.Select(r => r.Message.GetProperty("token").GetString()).Order());
        var (url, credential, message) = service.Requests[0];
        Assert.Equal("https://fcm.googleapis.com/v1/projects/demo-push/messages:send", url);
        Assert.Equal("Bearer synthetic-credential", credential);
        Assert.Equal(Message.Title, message.GetProperty("notification").GetProperty("title").GetString());
        Assert.Equal(Message.Body, message.GetProperty("notification").GetProperty("body").GetString());
        Assert.Equal(["alertId", "noticeId", "ticker"], message.GetProperty("data").EnumerateObject().Select(p => p.Name).Order());
        Assert.False(message.TryGetProperty("apns", out _));
    }

    [Fact]
    public async Task WithoutATickerTheDataDoesNotNameIt()
    {
        var service = new Service(_ => (HttpStatusCode.OK, "{}"));
        await Sender(service).SendAsync(Message with { Ticker = null }, ["one"], default);
        Assert.Equal(["alertId", "noticeId"], Assert.Single(service.Requests).Message.GetProperty("data").EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task OnlyATokenTheServiceSaysIsGoneIsInvalid()
    {
        var service = new Service(token => token switch
        {
            "gone" => (HttpStatusCode.NotFound, Fcm("""{"error":{"code":404,"status":"NOT_FOUND","details":[{"@type":"FCM","errorCode":"UNREGISTERED"}]}}""")),
            "malformed" => (HttpStatusCode.BadRequest, Fcm("""{"error":{"code":400,"status":"INVALID_ARGUMENT","details":[{"@type":"FCM","errorCode":"INVALID_ARGUMENT"},{"@type":"type.googleapis.com/google.rpc.BadRequest","fieldViolations":[{"field":"message.token"}]}]}}""")),
            "foreign" => (HttpStatusCode.Forbidden, Fcm("""{"error":{"code":403,"status":"PERMISSION_DENIED","details":[{"@type":"FCM","errorCode":"SENDER_ID_MISMATCH"}]}}""")),
            // Our own mistakes and the ones of the service keep the device.
            "text" => (HttpStatusCode.BadRequest, Fcm("""{"error":{"code":400,"status":"INVALID_ARGUMENT","details":[{"@type":"FCM","errorCode":"INVALID_ARGUMENT"},{"@type":"type.googleapis.com/google.rpc.BadRequest","fieldViolations":[{"field":"message.notification"}]}]}}""")),
            "project" => (HttpStatusCode.NotFound, """{"error":{"code":404,"status":"NOT_FOUND"}}"""),
            "denied" => (HttpStatusCode.Forbidden, """{"error":{"code":403,"status":"PERMISSION_DENIED"}}"""),
            "busy" => (HttpStatusCode.ServiceUnavailable, "not json"),
            "broken" => throw new HttpRequestException("synthetic"),
            _ => (HttpStatusCode.OK, "{}")
        });
        var log = new Lines();
        var result = await Sender(service, log).SendAsync(Message, ["gone", "malformed", "foreign", "text", "project", "denied", "busy", "broken", "good"], default);
        Assert.Equal(1, result.Sent);
        Assert.Equal(["foreign", "gone", "malformed"], result.InvalidTokens.Order());
        Assert.NotEmpty(log.Text);
        // The token is a secret of the device, and the text is of its owner.
        Assert.All(log.Text, line => Assert.DoesNotContain(new[] { "gone", "malformed", "busy", "TEST3", "synthetic" }, line.Contains));
    }

    [Fact]
    public async Task WithoutAProjectOrACredentialNothingIsSentAndNothingIsThrown()
    {
        var service = new Service(_ => (HttpStatusCode.OK, "{}"));
        Assert.Equal(0, (await Sender(service, project: null).SendAsync(Message, ["one"], default)).Sent);
        Assert.Equal(0, (await Sender(service, credential: _ => throw new InvalidOperationException("synthetic")).SendAsync(Message, ["one"], default)).Sent);
        Assert.Equal(0, (await Sender(service).SendAsync(Message, [], default)).Sent);
        Assert.Empty(service.Requests);
    }
}
