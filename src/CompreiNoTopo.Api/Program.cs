using CompreiNoTopo.Api.Endpoints;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Infrastructure.Intelligence;
using Microsoft.AspNetCore.HttpOverrides;
using Scalar.AspNetCore;

// Fail before opening the Cloud Run port if the runtime lacks tzdata or ICU.
_ = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
_ = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

// One-shot cloud collector. Do not start Kestrel or the portfolio workers.
if (args is ["--sync-bdi"])
{
    var job = Host.CreateApplicationBuilder();
    if (!job.Configuration.GetValue<bool>("Market:BdiEnabled") ||
        job.Configuration.GetValue<bool>("Market:PauseOfficialPublication"))
    {
        Console.Error.WriteLine("Coleta do BDI desativada.");
        Environment.ExitCode = 2;
        return;
    }
    job.Services.AddInvestorFlow(job.Configuration);
    using var host = job.Build();
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var result = await host.Services.GetRequiredService<DadosDeMercadoService>()
        .SyncInvestorFlowAsync(deadline.Token);
    var source = result.Sessions.LastOrDefault()?.Source;
    Console.WriteLine($"BDI source={source} count={result.Sessions.Count} latest={result.Latest} retained={result.Retained}");
    if (source != "b3_bdi" || result.Retained ||
        !DateOnly.TryParseExact(result.Latest, "yyyy-MM-dd", out var last) ||
        last < DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-7))
        Environment.ExitCode = 1;
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCompreiNoTopoCore(builder.Configuration);
builder.Services.AddHostedService<WealthHistoryBackfill>();

var app = builder.Build();

var forwardedOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
};
forwardedOptions.KnownIPNetworks.Clear();
forwardedOptions.KnownProxies.Clear();

app.UseForwardedHeaders(forwardedOptions);
app.UseCors("StrictInvestorCors");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// OpenAPI 3.1 JSON + Scalar Interactive Sandbox (/scalar)
app.MapOpenApi("/openapi/{documentName}.json");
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
});

// Modularized Minimal API Endpoints (/api/v1/* + legacy /api/* aliases)
app.MapSystemAndAuthEndpoints();
app.MapMarketAndIntelligenceEndpoints();
app.MapPortfolioEndpoints();
app.MapAiEndpoints();
app.MapAdminEndpoints();

var port = Environment.GetEnvironmentVariable("PORT") ?? "5080";
app.Urls.Add($"http://0.0.0.0:{port}");
app.Run();

public partial class Program;
