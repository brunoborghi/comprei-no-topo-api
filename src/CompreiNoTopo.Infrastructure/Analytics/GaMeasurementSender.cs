using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Analytics;

/// The Measurement Protocol of GA4, by the stream of the server. The address has the secret, so nothing here or in its client logs it.
/// The service answers 2xx even to a body it discards: what is right is checked against its validation server, after the deploy.
public sealed class GaMeasurementSender(IHttpClientFactory clients, AnalyticsConsent consent, IConfiguration config,
    ILogger<GaMeasurementSender> logger) : IProductEvents
{
    public const string Upstream = "MeasurementUpstream";
    private const string Collect = "https://www.google-analytics.com/mp/collect";
    // The documented form is of two positive numbers joined by a dot. Every routine is the same client.
    private const string Routines = "1.1";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    private readonly string _stream = Read(config, "GA_MEASUREMENT_ID"), _secret = Read(config, "GA_API_SECRET");

    /// Inside the resilience policy, which logs the text of the exception. What gets there has the type alone.
    public sealed class Discreet : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try { return await base.SendAsync(request, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw new HttpRequestException(ex.GetType().Name); }
        }
    }

    private static string Read(IConfiguration config, string key) => (config[key] ?? "").Trim();

    public static bool Configured(IConfiguration config) => Read(config, "GA_MEASUREMENT_ID") != "" && Read(config, "GA_API_SECRET") != "";

    public async Task SendAsync(ProductEvent productEvent, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            // Waited from outside too: what ignores the token does not hold the routine.
            await DeliverAsync(productEvent, limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception ex)
        {
            // Never the exception: its text may have the address.
            logger.LogWarning("Evento de medição não enviado. {Event} {Kind}", productEvent.Name, ex.GetType().Name);
        }
    }

    private async Task DeliverAsync(ProductEvent productEvent, CancellationToken ct)
    {
        if (productEvent.Account is { } account && !await consent.AllowsAsync(account, ct)) return;
        using var client = clients.CreateClient(Upstream);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{Collect}?measurement_id={Uri.EscapeDataString(_stream)}&api_secret={Uri.EscapeDataString(_secret)}")
        { Content = JsonContent.Create(Body(productEvent)) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            logger.LogWarning("Evento de medição recusado. {Event} {Status}", productEvent.Name, (int)response.StatusCode);
    }

    /// Without session and time of engagement: what the server does is not the use of the app.
    private static Dictionary<string, object> Body(ProductEvent productEvent)
    {
        var body = new Dictionary<string, object> { ["client_id"] = Client(productEvent.Account) };
        if (productEvent.Account is { } account) body["user_id"] = account;
        body["events"] = new[] { new { name = productEvent.Name, @params = productEvent.Parameters } };
        return body;
    }

    private static string Client(string? account)
    {
        if (account is null) return Routines;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(account));
        return string.Create(CultureInfo.InvariantCulture,
            $"{1UL + BinaryPrimitives.ReadUInt32BigEndian(digest)}.{1UL + BinaryPrimitives.ReadUInt32BigEndian(digest.AsSpan(4))}");
    }
}
