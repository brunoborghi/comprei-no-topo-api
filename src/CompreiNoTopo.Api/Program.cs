using CompreiNoTopo.Api.Endpoints;
using CompreiNoTopo.Api.Extensions;
using CompreiNoTopo.Infrastructure.Auth;
using Scalar.AspNetCore;

// Fail before opening the Cloud Run port if the runtime lacks tzdata or ICU.
_ = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
_ = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCompreiNoTopoCore(builder.Configuration);
builder.Services.AddHostedService<WealthHistoryBackfill>();

var app = builder.Build();

var auth = app.Services.GetRequiredService<OAuthPkceService>();
if (!app.Environment.IsDevelopment() && (!auth.Enabled || !auth.HasInvestors ||
    string.IsNullOrWhiteSpace(auth.FirebaseProjectId) || !Uri.TryCreate(auth.PublicOrigin, UriKind.Absolute, out var origin) ||
    origin.Scheme != "https" || origin.UserInfo.Length != 0 || origin.GetLeftPart(UriPartial.Authority) != auth.PublicOrigin))
    throw new InvalidOperationException("Configure identidade, lista de acesso, chave OAuth e PUBLIC_API_ORIGIN HTTPS.");

app.UseCors("StrictInvestorCors");
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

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
app.MapPortfolioEndpoints();
app.MapAiEndpoints();
app.MapAdminEndpoints();

var port = Environment.GetEnvironmentVariable("PORT") ?? "5080";
app.Urls.Add($"http://0.0.0.0:{port}");
app.Run();

public partial class Program;
