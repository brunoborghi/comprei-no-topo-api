using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CompreiNoTopo.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace CompreiNoTopo.Infrastructure.Auth;

public sealed record PendingAuthCode(
    string Code,
    string ClientId,
    string RedirectUri,
    string CodeChallenge,
    string Scope,
    string Uid,
    string Email,
    string Name,
    DateTimeOffset ExpiresAt);

public sealed class OAuthPkceService
{
    private static readonly HashSet<string> AllowedClients = new(StringComparer.Ordinal)
    {
        "scalar-sandbox",
        "comprei-no-topo-web",
        "comprei-no-topo-flutter"
    };

    private static readonly HashSet<string> AllowedScopes = new(StringComparer.Ordinal)
    {
        "openid", "profile", "email", "market:read", "portfolio:read", "portfolio:write", "ai:analyze", "admin:write"
    };

    private readonly ConcurrentDictionary<string, PendingAuthCode> _codes = new();
    private readonly SymmetricSecurityKey _signingKey;
    private readonly HashSet<string> _allowedEmails;
    private readonly HashSet<string> _adminEmails;
    private readonly HashSet<string> _allowedOrigins;

    public string FirebaseProjectId { get; }
    public string FirebaseWebApiKey { get; }
    public string FirebaseAuthDomain { get; }
    public string FirebaseAppId { get; }

    public OAuthPkceService(IConfiguration config)
    {
        FirebaseProjectId = (Environment.GetEnvironmentVariable("FIREBASE_PROJECT_ID")
            ?? config["Firebase:ProjectId"]
            ?? "manifest-camera-vlhpf").Trim();
        FirebaseWebApiKey = (Environment.GetEnvironmentVariable("FIREBASE_WEB_API_KEY")
            ?? config["Firebase:ApiKey"] ?? string.Empty).Trim();
        FirebaseAuthDomain = (Environment.GetEnvironmentVariable("FIREBASE_AUTH_DOMAIN")
            ?? config["Firebase:AuthDomain"]
            ?? $"{FirebaseProjectId}.firebaseapp.com").Trim();
        FirebaseAppId = (Environment.GetEnvironmentVariable("FIREBASE_APP_ID")
            ?? config["Firebase:AppId"] ?? string.Empty).Trim();

        var configuredSecret = (Environment.GetEnvironmentVariable("OAUTH_JWT_SECRET")
            ?? config["OAuth:JwtSecret"] ?? string.Empty).Trim();
        var keyBytes = configuredSecret.Length >= 32
            ? Encoding.UTF8.GetBytes(configuredSecret)
            : RandomNumberGenerator.GetBytes(32);
        _signingKey = new SymmetricSecurityKey(keyBytes);

        var rawAllowlist = (Environment.GetEnvironmentVariable("ALLOWED_EMAILS")
            ?? config["Security:AllowedEmails"]
            ?? "bruno.borghi@gmail.com").Trim();
        _allowedEmails = ParseEmailSet(rawAllowlist);
        if (_allowedEmails.Count == 0)
        {
            _allowedEmails.Add("bruno.borghi@gmail.com");
        }

        var rawAdmins = (Environment.GetEnvironmentVariable("ADMIN_EMAILS")
            ?? config["Security:AdminEmails"]
            ?? string.Empty).Trim();
        _adminEmails = ParseEmailSet(rawAdmins);

        var rawOrigins = (Environment.GetEnvironmentVariable("CORS_ALLOWED_ORIGINS")
            ?? config["Security:CorsAllowedOrigins"] ?? string.Empty).Trim();
        _allowedOrigins = rawOrigins
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(o => o != "*" && Uri.TryCreate(o, UriKind.Absolute, out _))
            .Select(o => new Uri(o).GetLeftPart(UriPartial.Authority))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public SymmetricSecurityKey SigningKey => _signingKey;

    public bool IsEmailAllowed(string? email) =>
        !string.IsNullOrWhiteSpace(email) && _allowedEmails.Contains(email.Trim().ToLowerInvariant());

    public bool IsAdminEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) &&
        IsEmailAllowed(email) &&
        _adminEmails.Contains(email.Trim().ToLowerInvariant());

    public bool IsAdmin(ClaimsPrincipal user)
    {
        var email = user.FindFirst(ClaimTypes.Email)?.Value ?? user.FindFirst("email")?.Value;
        if (IsAdminEmail(email)) return true;

        var roleClaims = user.FindAll(ClaimTypes.Role)
            .Concat(user.FindAll("role"))
            .Concat(user.FindAll("roles"))
            .Select(c => c.Value);
        return roleClaims.Any(r => string.Equals(r, PortfolioConstants.RoleAdmin, StringComparison.OrdinalIgnoreCase));
    }

    public string[] GetRolesForUser(ClaimsPrincipal user) =>
        IsAdmin(user)
            ? [PortfolioConstants.RoleInvestor, PortfolioConstants.RoleAdmin]
            : [PortfolioConstants.RoleInvestor];

    public bool IsAllowedClient(string? clientId) =>
        !string.IsNullOrWhiteSpace(clientId) && AllowedClients.Contains(clientId.Trim());

    public bool IsAllowedOrigin(string? origin, string currentScheme, string currentHost)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1")
        {
            return true;
        }
        var currentOrigin = $"{currentScheme}://{currentHost}";
        if (origin.Equals(currentOrigin, StringComparison.OrdinalIgnoreCase)) return true;
        var hostOnly = currentHost.Split(':')[0];
        if (uri.Scheme == Uri.UriSchemeHttps &&
            !string.IsNullOrWhiteSpace(hostOnly) &&
            uri.Host.Equals(hostOnly, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return _allowedOrigins.Contains(uri.GetLeftPart(UriPartial.Authority));
    }

    public bool IsAllowedRedirectUri(string? redirectUri, string currentScheme, string currentHost)
    {
        if (string.IsNullOrWhiteSpace(redirectUri) || redirectUri.Length > 512) return false;
        if (redirectUri.StartsWith("compreinotopo://auth/callback", StringComparison.Ordinal)) return true;
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (uri.Scheme == Uri.UriSchemeHttp &&
            !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            uri.Host != "127.0.0.1")
        {
            return false;
        }
        return IsAllowedOrigin(uri.GetLeftPart(UriPartial.Authority), currentScheme, currentHost);
    }

    public string SanitizeScopes(string? rawScope)
    {
        var scopes = (rawScope ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(AllowedScopes.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return scopes.Length > 0 ? string.Join(' ', scopes) : "market:read portfolio:read ai:analyze";
    }

    public string IssueAuthorizationCode(
        string clientId,
        string redirectUri,
        string codeChallenge,
        string scope,
        string uid,
        string email,
        string name)
    {
        CleanupExpired();
        var code = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        _codes[code] = new PendingAuthCode(
            code,
            clientId,
            redirectUri,
            codeChallenge,
            SanitizeScopes(scope),
            uid,
            email.ToLowerInvariant(),
            name,
            DateTimeOffset.UtcNow.AddMinutes(2));
        return code;
    }

    public (bool Success, string? AccessToken, string? Scope, string? Error) ExchangeCode(
        string code,
        string clientId,
        string redirectUri,
        string codeVerifier)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(code) || !_codes.TryRemove(code, out var entry))
        {
            return (false, null, null, "invalid_grant: código inválido ou expirado.");
        }
        if (entry.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return (false, null, null, "invalid_grant: código expirado.");
        }
        if (!string.Equals(entry.ClientId, clientId, StringComparison.Ordinal) ||
            !string.Equals(entry.RedirectUri, redirectUri, StringComparison.Ordinal))
        {
            return (false, null, null, "invalid_grant: client_id ou redirect_uri divergente.");
        }
        if (!VerifyPkceS256(codeVerifier, entry.CodeChallenge))
        {
            return (false, null, null, "invalid_grant: falha na verificação PKCE S256.");
        }
        if (!IsEmailAllowed(entry.Email))
        {
            return (false, null, null, "access_denied: e-mail não autorizado.");
        }

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, entry.Uid),
            new(JwtRegisteredClaimNames.Email, entry.Email),
            new("email_verified", "true"),
            new("name", entry.Name),
            new("scope", entry.Scope),
            new("client_id", entry.ClientId),
            new("token_use", "access"),
            new("auth_provider", "oauth2_pkce"),
            new("role", PortfolioConstants.RoleInvestor)
        };

        if (IsAdminEmail(entry.Email))
        {
            claims.Add(new Claim("role", PortfolioConstants.RoleAdmin));
        }

        var token = new JwtSecurityToken(
            issuer: "comprei-no-topo-oauth",
            audience: "comprei-no-topo-api",
            claims: claims,
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256));

        var encoded = new JwtSecurityTokenHandler().WriteToken(token);
        return (true, encoded, entry.Scope, null);
    }

    private static HashSet<string> ParseEmailSet(string raw) =>
        raw.Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.ToLowerInvariant())
            .Where(e => e.Contains('@'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool VerifyPkceS256(string verifier, string expectedChallenge)
    {
        if (string.IsNullOrWhiteSpace(verifier) || verifier.Length < 43 || verifier.Length > 128)
        {
            return false;
        }
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var computed = Base64UrlEncoder.Encode(hash);
        var a = Encoding.UTF8.GetBytes(computed);
        var b = Encoding.UTF8.GetBytes(expectedChallenge);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private void CleanupExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _codes)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _codes.TryRemove(pair.Key, out _);
            }
        }
    }
}
