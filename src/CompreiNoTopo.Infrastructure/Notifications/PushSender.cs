using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Notifications;

/// The push to the devices of an owner, by FCM, with the identity the service runs as. Neither a token nor a text goes to the log.
public sealed class PushSender : IPushSender
{
    public const string Upstream = "PushUpstream";
    // After a day the notice is still in the app, and the push would only confuse.
    private const string Life = "86400";

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<PushSender> _logger;
    private readonly Func<CancellationToken, Task<string>> _credential;
    private readonly string _project;

    public PushSender(IHttpClientFactory clients, IConfiguration config, ILogger<PushSender> logger) : this(clients, config, logger, IdentityAsync) { }

    internal PushSender(IHttpClientFactory clients, IConfiguration config, ILogger<PushSender> logger, Func<CancellationToken, Task<string>> credential)
    {
        (_clients, _logger, _credential) = (clients, logger, credential);
        _project = (config["FIREBASE_PROJECT_ID"] ?? config["Firebase:ProjectId"] ?? "").Trim();
    }

    private static async Task<string> IdentityAsync(CancellationToken ct)
    {
        var identity = (await GoogleCredential.GetApplicationDefaultAsync(ct)).CreateScoped("https://www.googleapis.com/auth/firebase.messaging");
        return await ((ITokenAccess)identity).GetAccessTokenForRequestAsync(cancellationToken: ct);
    }

    public async Task<PushResult> SendAsync(PushMessage message, IReadOnlyList<string> tokens, CancellationToken ct)
    {
        string[] targets = [.. tokens.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal)];
        if (targets.Length == 0) return new(0, []);
        if (_project.Length == 0)
        {
            _logger.LogWarning("Push não enviado. {Reason}", "missing_project");
            return new(0, []);
        }
        string credential;
        try { credential = await _credential(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Push não enviado. {Reason} {Kind}", "missing_credential", ex.GetType().Name);
            return new(0, []);
        }
        var sent = 0;
        var invalid = new List<string>();
        using var client = _clients.CreateClient(Upstream);
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (token, stop) =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{Uri.EscapeDataString(_project)}/messages:send");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                request.Content = JsonContent.Create(Payload(message, token));
                using var response = await client.SendAsync(request, stop);
                if (response.IsSuccessStatusCode) { Interlocked.Increment(ref sent); return; }
                var reason = Reason(response.StatusCode, await response.Content.ReadAsStringAsync(stop));
                if (reason is "UNREGISTERED" or "SENDER_ID_MISMATCH" or "INVALID_TOKEN") lock (invalid) invalid.Add(token);
                _logger.LogWarning("Push recusado. {Status} {Reason}", (int)response.StatusCode, reason);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                _logger.LogWarning("Push não entregue. {Kind}", ex.GetType().Name);
            }
        });
        return new(sent, invalid);
    }

    private static object Payload(PushMessage message, string token)
    {
        var data = new Dictionary<string, string> { ["alertId"] = message.AlertId };
        if (message.Ticker is { } ticker) data["ticker"] = ticker;
        if (message.NoticeId is { } notice) data["noticeId"] = notice;
        return new
        {
            message = new
            {
                token,
                notification = new { title = message.Title, body = message.Body },
                data,
                android = new { priority = "HIGH", ttl = Life + "s" },
                webpush = new { headers = new Dictionary<string, string> { ["TTL"] = Life, ["Urgency"] = "high" } }
            }
        };
    }

    /// The code of FCM. An invalid argument is of the token only when the service names that field: any other is our mistake.
    private static string Reason(HttpStatusCode status, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("error", out var error) || !error.TryGetProperty("details", out var details)) return "unknown";
            var rows = details.EnumerateArray().ToArray();
            var code = rows.Select(d => d.TryGetProperty("errorCode", out var value) ? value.GetString() : null).FirstOrDefault(c => c != null) ?? "unknown";
            return code == "INVALID_ARGUMENT" && status == HttpStatusCode.BadRequest && rows.Any(d => d.TryGetProperty("fieldViolations", out var fields) &&
                fields.EnumerateArray().Any(f => f.TryGetProperty("field", out var field) && field.GetString() == "message.token")) ? "INVALID_TOKEN" : code;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "unknown";
        }
    }
}
