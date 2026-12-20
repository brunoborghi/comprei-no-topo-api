using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using CompreiNoTopo.Api.Models;
using CompreiNoTopo.Api.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// Core services
builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();

var oauthService = new OAuthPkceService(builder.Configuration);
builder.Services.AddSingleton(oauthService);
builder.Services.AddSingleton<MarketProxyService>();
builder.Services.AddSingleton<NewsAndLogoService>();
builder.Services.AddSingleton<GeminiAiService>();
builder.Services.AddSingleton<DadosDeMercadoService>();

// Upstream HTTP Clients
builder.Services.AddHttpClient("MarketUpstream", client =>
{
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/2.6)");
}).AddStandardResilienceHandler();

builder.Services.AddHttpClient("DadosDeMercadoUpstream", client =>
{
    client.Timeout = TimeSpan.FromSeconds(6);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo-DotNet10/2.6");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
});

builder.Services.AddHttpClient("LogoUpstream", client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/2.6)");
});

builder.Services.AddHttpClient("GeminiUpstream", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo-DotNet10/2.6");
});

// Dual JWT Authentication: Firebase OIDC (RS256) + OAuth 2.0 PKCE Access Token (HS256)
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = "MultiBearer";
        options.DefaultChallengeScheme = "MultiBearer";
    })
    .AddPolicyScheme("MultiBearer", "Firebase OIDC or OAuth 2.0 PKCE Bearer", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            var authHeader = context.Request.Headers.Authorization.ToString();
            if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var rawJwt = authHeader["Bearer ".Length..].Trim();
                var dotIdx = rawJwt.IndexOf('.');
                if (dotIdx > 0)
                {
                    try
                    {
                        var headerJson = Base64UrlEncoder.Decode(rawJwt[..dotIdx]);
                        if (headerJson.Contains("HS256", StringComparison.OrdinalIgnoreCase))
                        {
                            return "OAuthPkce";
                        }
                    }
                    catch
                    {
                        // Let default handler reject malformed token
                    }
                }
            }
            return "FirebaseOidc";
        };
    })
    .AddJwtBearer("FirebaseOidc", options =>
    {
        var projectId = oauthService.FirebaseProjectId;
        options.Authority = $"https://securetoken.google.com/{projectId}";
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = $"https://securetoken.google.com/{projectId}",
            ValidateAudience = true,
            ValidAudience = projectId,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    })
    .AddJwtBearer("OAuthPkce", options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = oauthService.SigningKey,
            ValidateIssuer = true,
            ValidIssuer = "comprei-no-topo-oauth",
            ValidateAudience = true,
            ValidAudience = "comprei-no-topo-api",
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    });

// Authorization Policy: Verified Email + Server-Side Allowlist
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("AllowlistedInvestor", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(ctx =>
        {
            var email = ctx.User.FindFirstValue(ClaimTypes.Email)
                ?? ctx.User.FindFirstValue("email");
            var verified = ctx.User.FindFirstValue("email_verified");
            if (!string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return oauthService.IsEmailAllowed(email);
        });
    });

// Strict CORS (never wildcard '*' with Authorization)
builder.Services.AddCors(options =>
{
    options.AddPolicy("StrictInvestorCors", policy =>
    {
        var configured = (Environment.GetEnvironmentVariable("CORS_ALLOWED_ORIGINS") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(o => o != "*" && Uri.TryCreate(o, UriKind.Absolute, out _))
            .ToArray();

        policy.SetIsOriginAllowed(origin =>
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1")
            {
                return true;
            }
            return configured.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase);
        })
        .WithMethods("GET", "POST", "OPTIONS")
        .WithHeaders("Content-Type", "Authorization", "X-File-Name", "X-Dataset-Type")
        .SetPreflightMaxAge(TimeSpan.FromHours(24));
    });
});

// Built-in Rate Limiter
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("api", limiter =>
    {
        limiter.PermitLimit = 240;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("oauth", limiter =>
    {
        limiter.PermitLimit = 30;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("ai", limiter =>
    {
        limiter.PermitLimit = 30;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
});

// Native .NET 10 OpenAPI 3.1 with OAuth 2.0 PKCE + Bearer JWT Security Schemes
builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, context, _) =>
    {
        var httpContext = context.ApplicationServices.GetService<IHttpContextAccessor>()?.HttpContext;
        var req = httpContext?.Request;
        var scheme = "https";
        if (req is not null)
        {
            if (req.Headers.TryGetValue("X-Forwarded-Proto", out var forwardedProto) &&
                !string.IsNullOrWhiteSpace(forwardedProto))
            {
                scheme = forwardedProto.ToString().Split(',')[0].Trim();
            }
            else
            {
                scheme = req.Scheme;
            }
        }
        var host = req is not null && req.Host.HasValue ? req.Host.Value : "localhost:5080";
        var publicBaseUrl = $"{scheme}://{host}";

        document.Servers = [new OpenApiServer { Url = publicBaseUrl }];
        document.Info = new OpenApiInfo
        {
            Title = "Comprei no Topo — .NET 10 Cloud Run API",
            Version = "2.6.0",
            Description = "API .NET 10 Minimal APIs com paridade 1:1 completa com openspec/contracts/openapi.yaml, motor híbrido Dados de Mercado (CVM 10a, Focus, ETTJ, Tesouro, Fluxo B3 e Dumps semanais), protegida por OAuth 2.0 PKCE + Firebase Auth JWT."
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["oauth2Pkce"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OAuth2,
            Description = "OAuth 2.0 Authorization Code + PKCE (S256) validado via Firebase Auth + Allowlist.",
            Flows = new OpenApiOAuthFlows
            {
                AuthorizationCode = new OpenApiOAuthFlow
                {
                    AuthorizationUrl = new Uri($"{publicBaseUrl}/api/oauth/authorize", UriKind.Absolute),
                    TokenUrl = new Uri($"{publicBaseUrl}/api/oauth/token", UriKind.Absolute),
                    Scopes = new Dictionary<string, string>
                    {
                        ["market:read"] = "Consultar cotações, velas, catálogo, eventos, logos e notícias",
                        ["portfolio:read"] = "Consultar identidade autenticada e dados da carteira",
                        ["portfolio:write"] = "Sincronizar carteira",
                        ["ai:analyze"] = "Executar análises com Gemini"
                    }
                }
            }
        };
        document.Components.SecuritySchemes["bearerAuth"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Firebase Auth ID Token (RS256) ou Access Token OAuth 2.0 PKCE (HS256)."
        };

        document.Security ??= [];
        document.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("oauth2Pkce", document)] = ["market:read", "portfolio:read", "ai:analyze"]
        });
        document.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("bearerAuth", document)] = []
        });

        return Task.CompletedTask;
    });
});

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

// ---------------------------------------------------------------------------
// Public OAuth 2.0 Discovery & Health Check
// ---------------------------------------------------------------------------

app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest req) =>
{
    var baseUrl = $"{req.Scheme}://{req.Host}";
    return Results.Ok(new
    {
        issuer = baseUrl,
        authorization_endpoint = $"{baseUrl}/api/oauth/authorize",
        token_endpoint = $"{baseUrl}/api/oauth/token",
        response_types_supported = new[] { "code" },
        grant_types_supported = new[] { "authorization_code" },
        code_challenge_methods_supported = new[] { "S256" },
        token_endpoint_auth_methods_supported = new[] { "none" },
        scopes_supported = new[] { "openid", "profile", "email", "market:read", "portfolio:read", "portfolio:write", "ai:analyze" }
    });
}).WithTags("Autenticação");

app.MapGet("/api/health", (MarketProxyService market, GeminiAiService ai, DadosDeMercadoService ddm) => Results.Ok(new
{
    status = "ok",
    service = "comprei-no-topo-api-dotnet10",
    version = "2.6.0",
    runtime = ".NET 10",
    authMode = "oauth2-pkce+firebase-oidc-allowlist",
    scalarUrl = "/scalar",
    aiConfigured = ai.IsConfigured,
    brapiTokenConfigured = market.IsBrapiTokenConfigured,
    dadosDeMercadoConfigured = ddm.IsConfigured,
    loadedDumpsCount = ddm.LoadedDumpsCount,
    timestamp = DateTimeOffset.UtcNow.ToString("O")
})).WithTags("Sistema");

// ---------------------------------------------------------------------------
// OAuth 2.0 Authorization Code + PKCE (S256)
// ---------------------------------------------------------------------------

app.MapGet("/api/oauth/authorize", (
    HttpRequest req,
    OAuthPkceService oauth,
    string? response_type,
    string? client_id,
    string? redirect_uri,
    string? code_challenge,
    string? code_challenge_method,
    string? state,
    string? scope) =>
{
    if (response_type != "code")
        return Results.BadRequest(new { error = "unsupported_response_type" });
    if (!oauth.IsAllowedClient(client_id))
        return Results.BadRequest(new { error = "unauthorized_client" });
    if (!oauth.IsAllowedRedirectUri(redirect_uri, req))
        return Results.BadRequest(new { error = "invalid_request", error_description = "redirect_uri não permitido." });
    if (!string.Equals(code_challenge_method, "S256", StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(code_challenge) || code_challenge.Length < 43)
        return Results.BadRequest(new { error = "invalid_request", error_description = "PKCE S256 obrigatório." });

    var safeClient = WebUtility.HtmlEncode(client_id);
    var safeScope = WebUtility.HtmlEncode(oauth.SanitizeScopes(scope));
    var bootstrap = JsonSerializer.Serialize(new
    {
        firebaseConfig = new
        {
            apiKey = oauth.FirebaseWebApiKey,
            authDomain = oauth.FirebaseAuthDomain,
            projectId = oauth.FirebaseProjectId,
            appId = oauth.FirebaseAppId
        },
        oauthRequest = new
        {
            clientId = client_id,
            redirectUri = redirect_uri,
            state = state ?? string.Empty,
            codeChallenge = code_challenge,
            scope = oauth.SanitizeScopes(scope)
        }
    }).Replace("<", "\\u003c");

    var html = $$"""
    <!DOCTYPE html>
    <html lang="pt-BR">
    <head>
      <meta charset="utf-8" />
      <meta name="viewport" content="width=device-width, initial-scale=1" />
      <title>Autorizar OAuth 2.0 — Comprei no Topo (.NET 10)</title>
      <style>
        body{margin:0;min-height:100vh;font-family:system-ui,sans-serif;background:#0B1117;color:#F2F5F8;display:flex;align-items:center;justify-content:center;padding:24px}
        .card{width:100%;max-width:440px;background:#121A22;border:1px solid rgba(255,255,255,.1);border-radius:16px;padding:28px}
        h1{margin:0 0 8px;font-size:20px}p{margin:0 0 18px;font-size:13px;color:#9BA7B4;line-height:1.5}
        .meta{background:#0D141B;border-radius:12px;padding:12px;margin-bottom:18px;font-size:12px}
        button{width:100%;min-height:44px;border:0;border-radius:10px;background:#0F8B66;color:#fff;font-size:14px;font-weight:600;cursor:pointer}
        button.secondary{background:#1D2935;margin-top:8px}
        details{margin-top:16px;border-top:1px solid rgba(255,255,255,.08);padding-top:14px;font-size:12px;color:#9BA7B4}
        summary{cursor:pointer;color:#C5D1DD;font-weight:500}
        textarea{width:100%;box-sizing:border-box;margin-top:10px;min-height:76px;border-radius:10px;border:1px solid rgba(255,255,255,.14);background:#0B1117;color:#F2F5F8;padding:10px;font-size:12px;font-family:monospace}
        #status{margin-top:12px;font-size:12px;color:#F4B740;line-height:1.45}
      </style>
    </head>
    <body>
      <main class="card">
        <h1>Comprei no Topo · .NET 10 OAuth 2.0</h1>
        <p>Entre com sua conta Google autorizada para emitir um Access Token PKCE (S256).</p>
        <div class="meta"><strong>Cliente:</strong> {{safeClient}}<br/><strong>Escopos:</strong> {{safeScope}}</div>
        <button id="btn" type="button">Entrar com Google e Autorizar</button>
        <details id="tokenFallback">
          <summary>Domínio Cloud Run bloqueado no Firebase? Usar Firebase ID Token</summary>
          <p style="margin:8px 0 0">Cole seu Firebase ID Token (obtido no app Web via F12 &rarr; Network &rarr; Authorization) para concluir o fluxo OAuth 2.0 PKCE:</p>
          <textarea id="manualToken" placeholder="eyJhbGciOiJSUzI1NiIs..."></textarea>
          <button id="btnManual" class="secondary" type="button">Autorizar com Firebase ID Token</button>
        </details>
        <div id="status"></div>
      </main>
      <script type="module">
        import { initializeApp } from 'https://www.gstatic.com/firebasejs/11.6.0/firebase-app.js';
        import { getAuth, GoogleAuthProvider, signInWithPopup } from 'https://www.gstatic.com/firebasejs/11.6.0/firebase-auth.js';
        const B = {{bootstrap}};
        const auth = getAuth(initializeApp(B.firebaseConfig));
        const provider = new GoogleAuthProvider();
        provider.setCustomParameters({ prompt: 'select_account' });
        const st = document.getElementById('status');

        async function issueWithIdToken(idToken) {
          const clean = (idToken || '').trim().replace(/^Bearer\s+/i, '');
          if (!clean) throw new Error('Informe um Firebase ID Token válido.');
          st.textContent = 'Validando credenciais e emitindo código PKCE...';
          const res = await fetch('/api/oauth/authorize/issue', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + clean },
            body: JSON.stringify(B.oauthRequest)
          });
          const data = await res.json().catch(() => ({}));
          if (!res.ok) throw new Error(data.error || ('Acesso negado (HTTP ' + res.status + ').'));
          window.location.assign(data.redirectUrl);
        }

        document.getElementById('btn').onclick = async () => {
          try {
            st.textContent = 'Autenticando com Google...';
            const cred = await signInWithPopup(auth, provider);
            const idToken = await cred.user.getIdToken(true);
            await issueWithIdToken(idToken);
          } catch (e) {
            const msg = e && e.code === 'auth/unauthorized-domain'
              ? 'Domínio Cloud Run ainda não autorizado no Firebase Console. Use a opção abaixo para colar seu Firebase ID Token ou use bearerAuth no Scalar.'
              : (e && e.message ? e.message : 'Falha na autenticação.');
            st.textContent = msg;
            document.getElementById('tokenFallback').open = true;
          }
        };

        document.getElementById('btnManual').onclick = async () => {
          try {
            await issueWithIdToken(document.getElementById('manualToken').value);
          } catch (e) {
            st.textContent = e && e.message ? e.message : 'Falha ao autorizar.';
          }
        };
      </script>
    </body>
    </html>
    """;

    return Results.Content(html, "text/html; charset=utf-8");
}).RequireRateLimiting("oauth").WithTags("Autenticação");

app.MapPost("/api/oauth/authorize/issue", (
    HttpRequest req,
    ClaimsPrincipal user,
    OAuthPkceService oauth,
    IssueCodeRequest body) =>
{
    if (!oauth.IsAllowedClient(body.ClientId) || !oauth.IsAllowedRedirectUri(body.RedirectUri, req))
        return Results.BadRequest(new { error = "Parâmetros OAuth 2.0 inválidos." });

    var uid = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? string.Empty;
    var email = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email") ?? string.Empty;
    var name = user.FindFirstValue("name") ?? email.Split('@')[0];

    var code = oauth.IssueAuthorizationCode(
        body.ClientId,
        body.RedirectUri,
        body.CodeChallenge,
        body.Scope ?? string.Empty,
        uid,
        email,
        name);

    var sep = body.RedirectUri.Contains('?') ? '&' : '?';
    var statePart = string.IsNullOrWhiteSpace(body.State) ? string.Empty : $"&state={Uri.EscapeDataString(body.State)}";
    return Results.Ok(new { redirectUrl = $"{body.RedirectUri}{sep}code={Uri.EscapeDataString(code)}{statePart}" });
}).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("oauth").WithTags("Autenticação");

app.MapPost("/api/oauth/token", async (HttpRequest req, OAuthPkceService oauth) =>
{
    string grantType = "", code = "", clientId = "", redirectUri = "", codeVerifier = "";
    if (req.HasFormContentType)
    {
        var form = await req.ReadFormAsync();
        grantType = form["grant_type"].ToString();
        code = form["code"].ToString();
        clientId = form["client_id"].ToString();
        redirectUri = form["redirect_uri"].ToString();
        codeVerifier = form["code_verifier"].ToString();
    }
    else
    {
        var json = await req.ReadFromJsonAsync<TokenExchangeRequest>();
        if (json is not null)
        {
            grantType = json.GrantType ?? "";
            code = json.Code ?? "";
            clientId = json.ClientId ?? "";
            redirectUri = json.RedirectUri ?? "";
            codeVerifier = json.CodeVerifier ?? "";
        }
    }

    if (grantType != "authorization_code")
        return Results.BadRequest(new { error = "unsupported_grant_type" });

    var result = oauth.ExchangeCode(code, clientId, redirectUri, codeVerifier);
    if (!result.Success)
        return Results.BadRequest(new { error = "invalid_grant", error_description = result.Error });

    return Results.Ok(new
    {
        access_token = result.AccessToken,
        token_type = "Bearer",
        expires_in = 3600,
        scope = result.Scope
    });
}).RequireRateLimiting("oauth").WithTags("Autenticação");

// ---------------------------------------------------------------------------
// Protected API Group (100% of business routes require AllowlistedInvestor)
// ---------------------------------------------------------------------------

var protectedApi = app.MapGroup("/api")
    .RequireAuthorization("AllowlistedInvestor")
    .RequireRateLimiting("api");

// Identity check (GET /api/auth/me)
protectedApi.MapGet("/auth/me", (ClaimsPrincipal user) =>
{
    var uid = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? string.Empty;
    var email = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email") ?? string.Empty;
    var name = user.FindFirstValue("name") ?? email.Split('@')[0];
    var provider = user.FindFirstValue("auth_provider") ?? "firebase_oidc";
    var scopeRaw = user.FindFirstValue("scope") ?? "openid profile email market:read portfolio:read portfolio:write ai:analyze";

    return Results.Ok(new
    {
        authenticated = true,
        authorized = true,
        uid,
        email,
        name,
        authProvider = provider,
        scopes = scopeRaw.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        serverRuntime = "dotnet-10",
        serverVersion = "2.6.0",
        scalarUrl = "/scalar"
    });
}).WithTags("Autenticação");

// Live Market Quotes (GET /api/market/quotes?tickers=ITUB4,^BVSP,USDBRL=X,BTC-USD)
protectedApi.MapGet("/market/quotes", async (string? tickers, MarketProxyService market, CancellationToken ct) =>
{
    var list = (tickers ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(t => t.ToUpperInvariant())
        .Where(MarketProxyService.IsSafeSymbol)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(35)
        .ToArray();

    if (list.Length == 0)
        return Results.BadRequest(new { error = "Informe ao menos um ticker válido." });

    var quotes = await market.GetQuotesAsync(list, ct);
    return Results.Ok(new
    {
        quotes,
        liveCount = quotes.Count,
        requestedCount = list.Length,
        fetchedAt = DateTimeOffset.UtcNow.ToString("O")
    });
}).WithTags("Mercado");

// OHLCV Candles (GET /api/market/candles?symbol=PETR4&range=6mo&interval=1d)
protectedApi.MapGet("/market/candles", async (
    string? symbol,
    string? range,
    string? interval,
    MarketProxyService market,
    CancellationToken ct) =>
{
    var cleanSymbol = (symbol ?? string.Empty).Trim().ToUpperInvariant();
    var cleanRange = string.IsNullOrWhiteSpace(range) ? "6mo" : range.Trim().ToLowerInvariant();
    var cleanInterval = string.IsNullOrWhiteSpace(interval) ? "1d" : interval.Trim().ToLowerInvariant();

    if (!MarketProxyService.IsSafeSymbol(cleanSymbol))
        return Results.BadRequest(new { error = "Símbolo inválido para consulta de velas." });
    if (!MarketProxyService.AllowedRanges.Contains(cleanRange) || !MarketProxyService.AllowedIntervals.Contains(cleanInterval))
        return Results.BadRequest(new { error = "Período ou intervalo não suportado." });

    var payload = await market.GetCandlesAsync(cleanSymbol, cleanRange, cleanInterval, ct);
    if (payload is null)
        return Results.Json(
            new { error = $"Não foi possível carregar velas de {cleanSymbol} no Yahoo Finance neste momento." },
            statusCode: StatusCodes.Status502BadGateway);

    return Results.Ok(payload);
}).WithTags("Mercado");

// Unified Universal Search (GET /api/market/search?q=PETR&market=todos)
protectedApi.MapGet("/market/search", async (
    string? q,
    string? market,
    MarketProxyService marketService,
    CancellationToken ct) =>
{
    var cleaned = Regex.Replace(q ?? string.Empty, @"[^\p{L}\p{N}\s.^=-]", string.Empty).Trim();
    if (cleaned.Length > 40) cleaned = cleaned[..40];

    var marketFilter = (market ?? string.Empty).Trim().ToLowerInvariant();
    if (marketFilter.Length > 20) marketFilter = marketFilter[..20];

    if (cleaned.Length < 1)
    {
        return Results.Ok(new
        {
            items = Array.Empty<SearchResultItem>(),
            brapiTokenConfigured = marketService.IsBrapiTokenConfigured
        });
    }

    var items = await marketService.GetUnifiedSearchAsync(cleaned, marketFilter, ct);
    return Results.Ok(new
    {
        items,
        brapiTokenConfigured = marketService.IsBrapiTokenConfigured
    });
}).WithTags("Mercado");

// Universal Market Catalog (GET /api/market/catalog?market=todos&search=&sector=&limit=40&page=1)
protectedApi.MapGet("/market/catalog", async (
    string? market,
    string? search,
    string? sector,
    int? limit,
    int? page,
    MarketProxyService marketService,
    CancellationToken ct) =>
{
    var cleanMarket = string.IsNullOrWhiteSpace(market) ? "todos" : market.Trim().ToLowerInvariant();
    if (cleanMarket.Length > 20) cleanMarket = cleanMarket[..20];

    var cleanSearch = Regex.Replace(search ?? string.Empty, @"[^\p{L}\p{N}\s.^=-]", string.Empty).Trim();
    if (cleanSearch.Length > 40) cleanSearch = cleanSearch[..40];

    var cleanSector = Regex.Replace(sector ?? string.Empty, @"[^\p{L}\p{N}\s&/-]", string.Empty).Trim();
    if (cleanSector.Length > 60) cleanSector = cleanSector[..60];

    var result = await marketService.GetCatalogAsync(
        cleanMarket,
        string.IsNullOrWhiteSpace(cleanSearch) ? null : cleanSearch,
        string.IsNullOrWhiteSpace(cleanSector) ? null : cleanSector,
        limit ?? 40,
        page ?? 1,
        ct);

    return Results.Ok(result);
}).WithTags("Mercado");

// Dynamic On-Demand Asset Profile (GET /api/market/profile/{ticker})
protectedApi.MapGet("/market/profile/{ticker}", async (
    string ticker,
    MarketProxyService marketService,
    CancellationToken ct) =>
{
    var cleanTicker = (ticker ?? string.Empty).Trim().ToUpperInvariant();
    if (!MarketProxyService.IsSafeSymbol(cleanTicker))
        return Results.BadRequest(new { error = "Ticker inválido para consulta de perfil." });

    var profile = await marketService.GetDynamicAssetProfileAsync(cleanTicker, ct);
    if (profile is null)
        return Results.NotFound(new { error = $"Não foi possível localizar dados de mercado para {cleanTicker}." });

    return Results.Ok(profile);
}).WithTags("Mercado");

// Batch Real Corporate Events: Dividends + Splits/Bonuses (GET /api/market/events?tickers=ITUB4,HGLG11&range=5y)
protectedApi.MapGet("/market/events", async (
    string? tickers,
    string? range,
    MarketProxyService marketService,
    DadosDeMercadoService ddm,
    CancellationToken ct) =>
{
    var cleanRange = !string.IsNullOrWhiteSpace(range) &&
                     MarketProxyService.AllowedEventRanges.Contains(range.Trim().ToLowerInvariant())
        ? range.Trim().ToLowerInvariant()
        : "5y";

    var list = (tickers ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(t =>
        {
            var upper = t.ToUpperInvariant();
            return upper.EndsWith(".SA", StringComparison.OrdinalIgnoreCase) ? upper[..^3] : upper;
        })
        .Where(t => MarketProxyService.IsSafeSymbol(t) && !MarketProxyService.IsNonExchangeTicker(t))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(35)
        .ToArray();

    if (list.Length == 0)
        return Results.BadRequest(new { error = "Informe ao menos um ticker de bolsa válido." });

    var tasks = list.Select(async t =>
    {
        var remote = await marketService.GetCorporateEventsAsync(t, cleanRange, ct);
        var dumpEvs = ddm.GetCorporateEventsForTicker(t);
        if (dumpEvs.Count == 0) return (Ticker: t, Events: remote);
        var merged = new Dictionary<string, ServerCorporateEvent>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in remote) merged[$"{ev.Kind}:{ev.ExDate}"] = ev;
        foreach (var dev in dumpEvs) merged[$"{dev.Kind}:{dev.ExDate}"] = dev;
        return (Ticker: t, Events: merged.Values.OrderByDescending(e => e.ExDate, StringComparer.Ordinal).ToList());
    });
    var settled = await Task.WhenAll(tasks);

    var eventsByTicker = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
    var totalEvents = 0;
    foreach (var item in settled)
    {
        eventsByTicker[item.Ticker] = item.Events;
        totalEvents += item.Events.Count;
    }

    return Results.Ok(new
    {
        eventsByTicker,
        tickersCount = list.Length,
        totalEvents,
        range = cleanRange,
        brapiTokenConfigured = marketService.IsBrapiTokenConfigured,
        dadosDeMercadoConfigured = ddm.IsConfigured,
        loadedDumpsCount = ddm.LoadedDumpsCount,
        fetchedAt = DateTimeOffset.UtcNow.ToString("O")
    });
}).WithTags("Mercado");

// ---------------------------------------------------------------------------
// Dados de Mercado Hybrid Engine (CVM 10y, Macro/Focus, ETTJ, Tesouro, Flow & Dumps)
// ---------------------------------------------------------------------------

protectedApi.MapGet("/market/macro", async (DadosDeMercadoService ddm, CancellationToken ct) =>
    Results.Ok(await ddm.GetMacroAsync(ct)))
    .WithTags("Dados de Mercado");

protectedApi.MapGet("/market/treasury", async (DadosDeMercadoService ddm, CancellationToken ct) =>
    Results.Ok(await ddm.GetTreasuryAsync(ct)))
    .WithTags("Dados de Mercado");

protectedApi.MapGet("/market/investor-flow", async (string? range, DadosDeMercadoService ddm, CancellationToken ct) =>
    Results.Ok(await ddm.GetInvestorFlowAsync(range ?? "12m", ct)))
    .WithTags("Dados de Mercado");

protectedApi.MapGet("/market/financials/{ticker}", async (string ticker, DadosDeMercadoService ddm, CancellationToken ct) =>
{
    var clean = (ticker ?? string.Empty).Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
    if (!DadosDeMercadoService.IsValidB3Ticker(clean))
        return Results.BadRequest(new { error = "Ticker B3 inválido para consulta CVM." });

    var payload = await ddm.GetCvmFinancialsAsync(clean, ct);
    if (payload is null)
        return Results.NotFound(new { error = $"Demonstrativos CVM de 10 anos ainda não ingeridos para {clean}." });

    return Results.Ok(payload);
}).WithTags("Dados de Mercado");

protectedApi.MapGet("/market/dumps/status", (DadosDeMercadoService ddm) =>
    Results.Ok(ddm.GetDumpStatus()))
    .WithTags("Dados de Mercado");

protectedApi.MapPost("/market/dumps/ingest", async (HttpRequest req, DadosDeMercadoService ddm, CancellationToken ct) =>
{
    var contentType = (req.ContentType ?? string.Empty).ToLowerInvariant();
    if (contentType.Contains("application/json"))
    {
        var body = await req.ReadFromJsonAsync<DumpIngestJsonRequest>(ct);
        if (body is null)
            return Results.BadRequest(new { error = "Payload JSON inválido." });

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(body.ContentBase64))
        {
            try { bytes = Convert.FromBase64String(body.ContentBase64); }
            catch { return Results.BadRequest(new { error = "Conteúdo Base64 inválido." }); }
        }
        var (ok, err, result) = ddm.IngestPayload(body.FileName ?? "dump.jsonl", body.DatasetType, bytes, body.Lines);
        return ok ? Results.Ok(result) : Results.BadRequest(new { error = err });
    }

    // Raw binary stream (.jsonl.zip or .jsonl)
    if (req.ContentLength is > 50L * 1024 * 1024)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    using var ms = new MemoryStream();
    await req.Body.CopyToAsync(ms, ct);
    var fileName = req.Headers["X-File-Name"].FirstOrDefault() ?? "dump.jsonl.zip";
    var datasetType = req.Headers["X-Dataset-Type"].FirstOrDefault();
    var (binOk, binErr, binRes) = ddm.IngestPayload(fileName, datasetType, ms.ToArray(), null);
    return binOk ? Results.Ok(binRes) : Results.BadRequest(new { error = binErr });
}).WithTags("Dados de Mercado");

// Market & Portfolio News Feed (GET /api/market/news?tickers=ITUB4,WEGE3,HGLG11)
protectedApi.MapGet("/market/news", async (
    string? tickers,
    NewsAndLogoService newsAndLogo,
    CancellationToken ct) =>
{
    var list = (tickers ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    var (items, cached) = await newsAndLogo.GetNewsAsync(list, ct);
    return Results.Ok(new
    {
        items,
        cached,
        fetchedAt = DateTimeOffset.UtcNow.ToString("O")
    });
}).WithTags("Mercado");

// Company / Asset Logo Proxy with 24h Cache & SVG Sanitizer (GET /api/market/logo/{ticker})
protectedApi.MapGet("/market/logo/{ticker}", async (
    string ticker,
    HttpResponse response,
    NewsAndLogoService newsAndLogo,
    CancellationToken ct) =>
{
    var cleanTicker = (ticker ?? string.Empty).Trim().ToUpperInvariant();
    if (cleanTicker.EndsWith(".SA", StringComparison.OrdinalIgnoreCase))
    {
        cleanTicker = cleanTicker[..^3];
    }

    if (!NewsAndLogoService.IsValidLogoTicker(cleanTicker))
        return Results.BadRequest(new { error = "Ticker inválido." });

    if (NewsAndLogoService.IsSkippedLogoTicker(cleanTicker))
        return Results.NotFound();

    var logo = await newsAndLogo.GetLogoAsync(cleanTicker, ct);
    if (logo.Body is null)
    {
        response.Headers.CacheControl = "public, max-age=3600";
        return Results.NotFound();
    }

    response.Headers.CacheControl = "public, max-age=86400";
    response.Headers.XContentTypeOptions = "nosniff";
    response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
    if (logo.ContentType == "image/svg+xml")
    {
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";
    }

    return Results.File(logo.Body, logo.ContentType);
}).WithTags("Mercado");

// ---------------------------------------------------------------------------
// Gemini AI Endpoints (Server-Side Key via x-goog-api-key + Circuit Breaker)
// ---------------------------------------------------------------------------

protectedApi.MapGet("/ai/status", (GeminiAiService ai) => Results.Ok(ai.GetStatus()))
    .WithTags("IA");

protectedApi.MapPost("/ai/analyze-asset", async (
    AnalyzeAssetRequest body,
    GeminiAiService ai,
    CancellationToken ct) =>
{
    try
    {
        var result = await ai.AnalyzeAssetAsync(body, ct);
        return Results.Ok(result);
    }
    catch (GeminiApiException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
    }
}).RequireRateLimiting("ai").WithTags("IA");

protectedApi.MapPost("/ai/market-briefing", async (
    MarketBriefingRequest body,
    GeminiAiService ai,
    CancellationToken ct) =>
{
    try
    {
        var result = await ai.GenerateMarketBriefingAsync(body, ct);
        return Results.Ok(result);
    }
    catch (GeminiApiException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
    }
}).RequireRateLimiting("ai").WithTags("IA");

protectedApi.MapPost("/ai/analyze-import", async (
    AnalyzeImportRequest body,
    GeminiAiService ai,
    CancellationToken ct) =>
{
    try
    {
        var result = await ai.AnalyzeImportAsync(body, ct);
        return Results.Ok(result);
    }
    catch (GeminiApiException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
    }
}).RequireRateLimiting("ai").WithTags("IA");

// Bind to PORT env var for Google Cloud Run compatibility
var port = Environment.GetEnvironmentVariable("PORT") ?? "5080";
app.Urls.Add($"http://0.0.0.0:{port}");
app.Run();
