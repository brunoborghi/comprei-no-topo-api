using CompreiNoTopo.Api.Endpoints;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Scalar.AspNetCore;

// Fail before opening the Cloud Run port if the runtime lacks tzdata or ICU.
_ = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
_ = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

var builder = WebApplication.CreateBuilder(args);

// Use only our explicit, single-hop proxy policy, even if the host enables the permissive startup filter.
builder.Configuration["FORWARDEDHEADERS_ENABLED"] = "false";
builder.Services.AddCompreiNoTopoCore(builder.Configuration);
var app = builder.Build();
// Said once, without the value: the source stays off until the secret is saved again.
if (CompreiNoTopo.Infrastructure.Market.MarketProxyService.BrapiTokenRejected)
    app.Logger.LogWarning("BRAPI_TOKEN tem caractere que não pode ir em cabeçalho. A fonte brapi está desligada.");
if (args is ["jobs-switch", var from, var to])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await app.Services.GetRequiredService<JobReservations>().SwitchAsync(from, to, timeout.Token);
    return;
}
var role = app.Configuration["Jobs:Role"] ?? "compatibility";
if (role is not ("worker" or "rehearsal" or "compatibility" or "http"))
    throw new InvalidOperationException("Jobs:Role inválido.");

var auth = app.Services.GetRequiredService<OAuthPkceService>();
if (role is not ("worker" or "rehearsal") && !app.Environment.IsDevelopment() && (!auth.Enabled || !auth.HasInvestors ||
    string.IsNullOrWhiteSpace(auth.FirebaseProjectId) || !Uri.TryCreate(auth.PublicOrigin, UriKind.Absolute, out var origin) ||
    origin.Scheme != "https" || origin.UserInfo.Length != 0 || origin.GetLeftPart(UriPartial.Authority) != auth.PublicOrigin))
    throw new InvalidOperationException("Configure identidade, lista de acesso, chave OAuth e PUBLIC_API_ORIGIN HTTPS.");

// Capture the socket before the middleware rewrites the remote address.
app.Use(CompreiNoTopo.Api.Security.ProxyDeploymentCheck.VerifyAsync);
app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseCors("StrictInvestorCors");
app.UseAuthentication();
app.UseRateLimiter();
app.Use(CompreiNoTopo.Api.Configuration.RuntimeSwitches.RefreshSettingsAsync);
app.UseAuthorization();

// During a frozen reconciliation, reject authenticated traffic before entering any writer or reader.
// Health, OpenAPI and anonymous denials keep their original behavior.
if (app.Configuration.GetValue<bool>("Portfolio:FreezeForMigration"))
{
    app.Use(async (context, next) =>
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>() != null)
        {
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { code = "portfolio_migration" }, context.RequestAborted);
            return;
        }
        await next(context);
    });
}

if (role is "worker" or "rehearsal")
{
    app.MapGet("/api/health", async (Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService health, CancellationToken ct) =>
        (await health.CheckHealthAsync(ct)).Status == Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy
            ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503)).AllowAnonymous();
    app.MapMarketJobs();
    app.MapAlertsAdminEndpoints();
}
else
{
    // OpenAPI 3.1 JSON + Scalar Interactive Sandbox (/scalar)
    app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
    if (app.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("Security:ScalarEnabled"))
    {
        app.MapScalarApiReference("/scalar", options =>
        {
            options
                .WithTitle("Comprei no Topo — .NET 10 API Sandbox")
                .WithTheme(ScalarTheme.Kepler)
                .WithDarkMode(true)
                .WithOpenApiRoutePattern("/openapi/{documentName}.json")
                .AddPreferredSecuritySchemes("oauth2Pkce")
                .AddAuthorizationCodeFlow("oauth2Pkce", flow =>
                {
                    flow.ClientId = "scalar-sandbox";
                    flow.Pkce = Pkce.Sha256;
                    flow.SelectedScopes = ["market:read", "portfolio:read", "ai:analyze"];
                });
        }).AllowAnonymous();
    }

    // Modularized Minimal API Endpoints (/api/v1/* + legacy /api/* aliases)
    app.MapSystemAndAuthEndpoints();
    app.MapMarketAndIntelligenceEndpoints();
    app.MapFinancialsEndpoints();
    app.MapFiiEndpoints();
    app.MapScreenerEndpoints();
    app.MapOwnershipEndpoints();
    app.MapOptionsEndpoints();
    app.MapPortfolioEndpoints();
    app.MapPortfolioExposureEndpoints();
    app.MapAiEndpoints();
    app.MapInsightEndpoints();
    app.MapAdminEndpoints();
    app.MapSettingsEndpoints();
    app.MapFundamentalsComparisonEndpoints();
    app.MapClosesComparisonEndpoints();
    app.MapAlertsAdminEndpoints();
}

var port = Environment.GetEnvironmentVariable("PORT") ?? "5080";
app.Urls.Add($"http://0.0.0.0:{port}");
app.Run();

public partial class Program;
