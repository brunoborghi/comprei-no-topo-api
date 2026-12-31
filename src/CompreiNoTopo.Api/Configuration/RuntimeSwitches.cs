using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Intelligence;

namespace CompreiNoTopo.Api.Configuration;

/// Where the composition takes the switches and limits that the platform will be able to change.
/// They still come from the deploy and from the code, as before. Only the origin of each one changes here.
internal static class RuntimeSwitches
{
    internal static MarketSourcePolicy MarketSources(IServiceProvider services) =>
        new(() => Environment.GetEnvironmentVariable("MARKET_B3_PRIMARY"));

    /// Null when it is off: who receives it already takes it as optional.
    internal static B3InvestorFlow InvestorFlow(IServiceProvider services) =>
        services.GetRequiredService<IConfiguration>().GetValue<bool>("Market:BdiEnabled")
            ? new B3InvestorFlow(services.GetRequiredService<IHttpClientFactory>()) : null!;

    internal static int PermitsPerMinute(HttpContext context, string policy) => policy switch
    {
        "global" => 2400,
        "api" => 240,
        "ai" => 30,
        "oauth" => 30,
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    /// Waits for the photo of the settings when it is due. Public routes, the probe among them, never read the store.
    internal static async Task RefreshSettingsAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint() is { } endpoint && endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
            await context.RequestServices.GetRequiredService<ISettings>().RefreshAsync(context.RequestAborted);
        await next(context);
    }
}
