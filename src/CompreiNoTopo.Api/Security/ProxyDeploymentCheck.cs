using System.Net;
using Microsoft.Extensions.Options;

namespace CompreiNoTopo.Api.Security;

internal static class ProxyDeploymentCheck
{
    // A probe receives only a success bit. No client address or infrastructure details are exposed.
    internal static Task VerifyAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) ||
            request.Path.Value is not ("/api/health" or "/api/v1/health") ||
            request.Headers["X-Cnt-Proxy-Probe"].ToString() != "1" ||
            context.Connection.RemoteIpAddress is not { } peer || request.IsHttps)
            return next(context);

        var options = context.RequestServices.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        var original = Normalize(peer);
        if (!options.KnownProxies.Contains(original)) return next(context);
        var last = request.Headers.GetCommaSeparatedValues("X-Forwarded-For").LastOrDefault();
        if (last is null || !IPEndPoint.TryParse(last, out var hop)) return next(context);

        var expected = Normalize(hop.Address);
        var host = request.Host;
        context.Response.OnStarting(() =>
        {
            if (context.Response.StatusCode == StatusCodes.Status200OK && request.IsHttps &&
                request.Host == host && context.Connection.RemoteIpAddress is { } actual &&
                !expected.Equals(original) && expected.Equals(Normalize(actual)))
            {
                context.Response.Headers["X-Cnt-Proxy-Verified"] = "1";
                context.Response.Headers.CacheControl = "no-store";
            }
            return Task.CompletedTask;
        });
        return next(context);
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
