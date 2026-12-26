using System.Net;
using System.Security.Claims;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;

namespace CompreiNoTopo.Api.Endpoints;

public static class SystemAndAuthEndpoints
{
    public static void MapSystemAndAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/.well-known/oauth-authorization-server", (OAuthPkceService security) =>
        {
            var baseUrl = security.PublicOrigin;
            return Results.Ok(new
            {
                issuer = baseUrl,
                authorization_endpoint = $"{baseUrl}/api/oauth/authorize",
                token_endpoint = $"{baseUrl}/api/oauth/token",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code" },
                code_challenge_methods_supported = new[] { "S256" },
                token_endpoint_auth_methods_supported = new[] { "none" },
                scopes_supported = new[] { "openid", "profile", "email", "market:read", "portfolio:read", "portfolio:write", "ai:analyze", "admin:write" }
            });
        }).AllowAnonymous().WithTags("Autenticação");

        // Health (v1 + legacy alias)
        Delegate healthHandler = () => Results.Ok(new
        {
            status = "ok",
            service = "comprei-no-topo-api-dotnet10",
            version = "3.0.0",
            runtime = ".NET 10",
            architecture = "clean-architecture",
            authMode = "oauth2-pkce+firebase-oidc-allowlist+rbac",
            scalarUrl = "/scalar",
            timestamp = DateTimeOffset.UtcNow.ToString("O")
        });

        app.MapGet("/api/v1/health", healthHandler).AllowAnonymous().WithTags("Sistema");
        app.MapGet("/api/health", healthHandler).AllowAnonymous().WithTags("Sistema").ExcludeFromDescription();

        // Auth Me (v1 + legacy alias)
        Delegate authMeHandler = (ClaimsPrincipal user, OAuthPkceService oauth) =>
        {
            var uid = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? string.Empty;
            var email = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email") ?? string.Empty;
            var name = user.FindFirstValue("name") ?? email.Split('@')[0];
            var provider = user.FindFirstValue("auth_provider") ?? "firebase_oidc";
            var scopeRaw = user.FindFirstValue("scope") ?? "openid profile email market:read portfolio:read portfolio:write ai:analyze";
            var roles = oauth.GetRolesForUser(user);
            var isAdmin = oauth.IsAdmin(user);

            return Results.Ok(new
            {
                authenticated = true,
                authorized = true,
                uid,
                email,
                name,
                authProvider = provider,
                scopes = scopeRaw.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                roles,
                isAdmin,
                serverRuntime = "dotnet-10",
                serverVersion = "3.0.0",
                scalarUrl = "/scalar"
            });
        };

        app.MapGet("/api/v1/auth/me", authMeHandler).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("api").WithTags("Autenticação");
        app.MapGet("/api/auth/me", authMeHandler).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("api").WithTags("Autenticação").ExcludeFromDescription();

        // OAuth 2.0 PKCE (v1 + legacy aliases)
        MapOAuthRoutes(app, "/api/v1/oauth", excludeFromOpenApi: false);
        MapOAuthRoutes(app, "/api/oauth", excludeFromOpenApi: true);
    }

    private static void MapOAuthRoutes(WebApplication app, string prefix, bool excludeFromOpenApi)
    {
        var authorizeEp = app.MapGet($"{prefix}/authorize", (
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
            if (!oauth.IsAllowedRedirectUri(redirect_uri, client_id))
                return Results.BadRequest(new { error = "invalid_request", error_description = "redirect_uri não permitido." });
            if (!string.Equals(code_challenge_method, "S256", StringComparison.OrdinalIgnoreCase) ||
                !OAuthPkceService.ValidChallenge(code_challenge) || !OAuthPkceService.ValidScopes(OAuthPkceService.RequestedScopes(scope)))
                return Results.BadRequest(new { error = "invalid_request", error_description = "PKCE S256 obrigatório." });

            var safeClient = WebUtility.HtmlEncode(client_id);
            var safeScope = WebUtility.HtmlEncode(OAuthPkceService.RequestedScopes(scope));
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
                    scope = OAuthPkceService.RequestedScopes(scope)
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
                button{width:100%;min-height:44px;border:0;border-radius:10px;background:#7C3AED;color:#fff;font-size:14px;font-weight:600;cursor:pointer}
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
                  <p style="margin:8px 0 0">Cole seu Firebase ID Token para concluir o fluxo OAuth 2.0 PKCE:</p>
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
                  const res = await fetch('/api/v1/oauth/authorize/issue', {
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
                    st.textContent = e && e.message ? e.message : 'Falha na autenticação.';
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
        }).AllowAnonymous().RequireRateLimiting("oauth").WithTags("Autenticação");

        var issueEp = app.MapPost($"{prefix}/authorize/issue", async (
            HttpRequest req,
            ClaimsPrincipal user,
            OAuthPkceService oauth,
            ICodeStore store, IssueCodeRequest body) =>
        {
            if (!oauth.IsAllowedClient(body.ClientId) ||
                !oauth.IsAllowedRedirectUri(body.RedirectUri, body.ClientId) ||
                !OAuthPkceService.ValidChallenge(body.CodeChallenge) ||
                !OAuthPkceService.ValidScopes(OAuthPkceService.RequestedScopes(body.Scope)) ||
                (body.Scope?.Split(' ').Contains("admin:write") == true && !oauth.IsAdmin(user)))
                return Results.BadRequest(new { error = "Parâmetros OAuth 2.0 inválidos." });

            var uid = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? string.Empty;
            var email = user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email") ?? string.Empty;
            var name = user.FindFirstValue("name") ?? email.Split('@')[0];

            var code = await oauth.IssueAuthorizationCodeAsync(store,
                body.ClientId,
                body.RedirectUri,
                body.CodeChallenge,
                OAuthPkceService.RequestedScopes(body.Scope),
                uid,
                email,
                name, req.HttpContext.Features.Get<Security.ActorContext>()!.AuthTime, req.HttpContext.RequestAborted);

            var sep = body.RedirectUri.Contains('?') ? '&' : '?';
            var statePart = string.IsNullOrWhiteSpace(body.State) ? string.Empty : $"&state={Uri.EscapeDataString(body.State)}";
            return Results.Ok(new { redirectUrl = $"{body.RedirectUri}{sep}code={Uri.EscapeDataString(code)}{statePart}" });
        }).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("oauth").WithTags("Autenticação");

        var tokenEp = app.MapPost($"{prefix}/token", async (HttpRequest req, OAuthPkceService oauth, ICodeStore store) =>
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

            var result = await oauth.ExchangeCodeAsync(store, code, clientId, redirectUri, codeVerifier, req.HttpContext.RequestAborted);
            if (!result.Success)
                return Results.BadRequest(new { error = "invalid_grant", error_description = result.Error });

            return Results.Ok(new
            {
                access_token = result.AccessToken,
                token_type = "Bearer",
                expires_in = 3600,
                scope = result.Scope
            });
        }).AllowAnonymous().RequireRateLimiting("oauth").WithTags("Autenticação");

        if (excludeFromOpenApi)
        {
            authorizeEp.ExcludeFromDescription();
            issueEp.ExcludeFromDescription();
            tokenEp.ExcludeFromDescription();
        }
    }
}
