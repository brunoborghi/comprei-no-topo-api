using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Intelligence;

namespace CompreiNoTopo.Api.Configuration;

/// Where the composition takes the switches and limits that the platform will be able to change.
/// Each one is read when it is used, so that a change is in force without a restart.
internal static class RuntimeSwitches
{
    /// Null while nobody chose: the policy has an order for each kind of data, and the default of the catalog is not it.
    internal static MarketSourcePolicy MarketSources(IServiceProvider services)
    {
        var settings = services.GetRequiredService<ISettings>();
        return new(() => settings.Find("market.b3Primary") is { Origin: not SettingOrigin.Default } chosen ? (string)chosen.Value : null);
    }

    internal static B3InvestorFlow InvestorFlow(IServiceProvider services)
    {
        var settings = services.GetRequiredService<ISettings>();
        return new(services.GetRequiredService<IHttpClientFactory>(), () => settings.Bool("flags.bdiEnabled"));
    }

    internal static int PermitsPerMinute(HttpContext context, string policy) => policy switch
    {
        "global" => Limit(context, "limits.rate.globalPerMinute"),
        "api" => Limit(context, "limits.rate.apiPerMinute"),
        "ai" => Limit(context, "limits.rate.aiPerMinute"),
        "oauth" => 30,
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    // It runs before the authorization, in the probe too. The photo is renewed further on, by the routes that may read the store.
    private static int Limit(HttpContext context, string key) =>
        context.RequestServices.GetRequiredService<ISettings>().Known.Int(key);

    /// Waits for the photo of the settings when it is due. Public routes, the probe among them, never read the store.
    internal static async Task RefreshSettingsAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint() is { } endpoint && endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
            await context.RequestServices.GetRequiredService<ISettings>().RefreshAsync(context.RequestAborted);
        await next(context);
    }
}
