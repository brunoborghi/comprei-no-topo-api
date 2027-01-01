using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CompreiNoTopo.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace CompreiNoTopo.Infrastructure.Auth;

public sealed record PendingAuthCode(
    string ClientId,
    string RedirectUri,
    string CodeChallenge,
    string Scope,
    string Uid,
    string Email,
    string Name,
    long AuthTime,
    DateTimeOffset ExpiresAt);

public sealed class OAuthPkceService : IInvestorSignIn
{
    bool IInvestorSignIn.AcceptsChallengeAndScopes(string? challenge, string? scope) =>
        ValidChallenge(challenge) && ValidScopes(RequestedScopes(scope));
    string IInvestorSignIn.ResolveScopes(string? scope) => RequestedScopes(scope);

    private static readonly HashSet<string> AllowedClients = new(StringComparer.Ordinal)
    {
        "scalar-sandbox",
        "comprei-no-topo-flutter"
    };

    private static readonly HashSet<string> AllowedScopes = new(StringComparer.Ordinal)
    {
        "openid", "profile", "email", "market:read", "portfolio:read", "portfolio:write", "ai:analyze", "admin:write"
    };

    private readonly TimeProvider _clock;
    public bool Enabled { get; }
    public string FirebaseIssuer => $"https://securetoken.google.com/{FirebaseProjectId}";
    public string PublicOrigin { get; }
    private readonly HashSet<string> _redirects;
    private readonly SymmetricSecurityKey _signingKey;
    private readonly HashSet<string> _allowedEmails;
    private readonly HashSet<string> _adminEmails;
    private readonly HashSet<string> _allowedOrigins;
    // What the platform added to the two lists above. AccessDirectory renews it. Empty until then.
    private volatile StoredAccess _platform = StoredAccess.Empty;

    public string FirebaseProjectId { get; }
    public string FirebaseWebApiKey { get; }
    public string FirebaseAuthDomain { get; }
    public string FirebaseAppId { get; }

    /// The project of the product signs in on its own domain, as the app does. Any other has only the one Firebase gives.
    internal static string DefaultAuthDomain(string project) =>
        project == "manifest-camera-vlhpf" ? "auth.compreinotopo.borghi.dev.br" : $"{project}.firebaseapp.com";

    public OAuthPkceService(IConfiguration config, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        PublicOrigin = (config["PUBLIC_API_ORIGIN"] ?? "http://localhost:5080").TrimEnd('/');
        _redirects = (config["OAUTH_REDIRECT_URIS"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        FirebaseProjectId = (Environment.GetEnvironmentVariable("FIREBASE_PROJECT_ID")
            ?? config["Firebase:ProjectId"]
            ?? string.Empty).Trim();
        FirebaseWebApiKey = (Environment.GetEnvironmentVariable("FIREBASE_WEB_API_KEY")
            ?? config["Firebase:ApiKey"] ?? string.Empty).Trim();
        // The deploy sends an empty value when nobody chose one.
        FirebaseAuthDomain = new[] { Environment.GetEnvironmentVariable("FIREBASE_AUTH_DOMAIN"), config["Firebase:AuthDomain"] }
            .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))?.Trim() ?? DefaultAuthDomain(FirebaseProjectId);
        FirebaseAppId = (Environment.GetEnvironmentVariable("FIREBASE_APP_ID")
            ?? config["Firebase:AppId"] ?? string.Empty).Trim();

        var configuredSecret = (Environment.GetEnvironmentVariable("OAUTH_JWT_SECRET")
            ?? config["OAuth:JwtSecret"] ?? string.Empty).Trim();
        Enabled = configuredSecret.Length >= 32;
        var keyBytes = Enabled
            ? Encoding.UTF8.GetBytes(configuredSecret)
            : RandomNumberGenerator.GetBytes(32);
        _signingKey = new SymmetricSecurityKey(keyBytes);

        var rawAllowlist = (Environment.GetEnvironmentVariable("ALLOWED_EMAILS")
            ?? config["Security:AllowedEmails"]
            ?? string.Empty).Trim();
        _allowedEmails = ParseEmailSet(rawAllowlist);

        var rawAdmins = (Environment.GetEnvironmentVariable("ADMIN_EMAILS")
            ?? config["Security:AdminEmails"]
            ?? string.Empty).Trim();
        _adminEmails = ParseEmailSet(rawAdmins);

        var rawOrigins = (Environment.GetEnvironmentVariable("CORS_ALLOWED_ORIGINS")
            ?? config["Security:CorsAllowedOrigins"] ?? string.Empty).Trim();
        _allowedOrigins = rawOrigins
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(o => Uri.TryCreate(o, UriKind.Absolute, out var u) &&
                (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)) &&
                u.UserInfo.Length == 0 && u.GetLeftPart(UriPartial.Authority) == o)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public SymmetricSecurityKey SigningKey => _signingKey;

    internal const int TokenSeconds = 3600;

    internal IEnumerable<string> DeployAllowed => _allowedEmails;
    internal IEnumerable<string> DeployAdmins => _adminEmails;
    internal bool IsDeployAllowed(string email) => _allowedEmails.Contains(email);
    internal bool IsDeployAdmin(string email) => _adminEmails.Contains(email);

    internal void UsePlatform(StoredAccess access) => _platform = access;

    public bool IsEmailAllowed(string? email) => IsEmailAllowed(email, _platform);
    public bool IsAdminEmail(string? email) => IsAdminEmail(email, _platform);

    internal bool IsEmailAllowed(string? email, StoredAccess platform) => In(_allowedEmails, platform.Allowed, email);

    /// An administrator who is not allowed has no access at all.
    internal bool IsAdminEmail(string? email, StoredAccess platform) =>
        IsEmailAllowed(email, platform) && In(_adminEmails, platform.Admins, email);

    private static bool In(HashSet<string> deploy, IReadOnlyList<string> platform, string? email) =>
        !string.IsNullOrWhiteSpace(email) && email.Trim().ToLowerInvariant() is var clean &&
        (deploy.Contains(clean) || platform.Contains(clean, StringComparer.Ordinal));

    public bool IsAdmin(ClaimsPrincipal user)
    {
        var email = user.FindFirst(ClaimTypes.Email)?.Value ?? user.FindFirst("email")?.Value;
        return IsAdminEmail(email) && (user.FindFirst("iss")?.Value != "comprei-no-topo-oauth" ||
            user.FindFirst("scope")?.Value?.Split(' ').Contains("admin:write") == true);
    }

    public string[] GetRolesForUser(ClaimsPrincipal user) =>
        IsAdmin(user)
            ? [PortfolioConstants.RoleInvestor, PortfolioConstants.RoleAdmin]
            : [PortfolioConstants.RoleInvestor];

    public bool IsAllowedClient(string? clientId) =>
        !string.IsNullOrWhiteSpace(clientId) && AllowedClients.Contains(clientId.Trim());

    public bool HasInvestors => _allowedEmails.Count > 0;
    public bool IsAllowedOrigin(string origin) => _allowedOrigins.Contains(origin) ||
        string.Equals(origin, PublicOrigin, StringComparison.OrdinalIgnoreCase);

    public bool IsAllowedRedirectUri(string? redirectUri, string? client)
    {
        if (redirectUri is not { Length: > 0 and <= 512 } || redirectUri.Contains('#')) return false;
        if (client == "comprei-no-topo-flutter" && redirectUri == "compreinotopo://auth/callback") return true;
        return _redirects.Contains(client + "=" + redirectUri) &&
            Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 &&
            (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
            IsAllowedOrigin(uri.GetLeftPart(UriPartial.Authority));
    }

    public static bool ValidScopes(string? scope) =>
        !string.IsNullOrWhiteSpace(scope) && scope.Split(' ').All(AllowedScopes.Contains);

    public static bool ValidChallenge(string? challenge) => challenge is { Length: 43 } &&
        challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string RequestedScopes(string? scope) =>
        scope is null ? "market:read portfolio:read ai:analyze" : scope;

    public async Task<string> IssueAuthorizationCodeAsync(ICodeStore store, string clientId, string redirectUri,
        string codeChallenge, string scope, string uid, string email, string name, long authTime, CancellationToken ct)
    {
        if (!Enabled || !IsAllowedClient(clientId) || !IsAllowedRedirectUri(redirectUri, clientId) ||
            !ValidChallenge(codeChallenge) || !ValidScopes(scope) || !IsEmailAllowed(email) ||
            (scope.Split(' ').Contains("admin:write") && !IsAdminEmail(email)))
            throw new InvalidOperationException("Concessão OAuth inválida.");
        var code = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        await store.SaveAsync(code, new PendingAuthCode(clientId, redirectUri, codeChallenge, scope,
            uid, email.ToLowerInvariant(), name, authTime, _clock.GetUtcNow().AddMinutes(2)), ct);
        return code;
    }

    public async Task<(bool Success, string? AccessToken, string? Scope, string? Error)> ExchangeCodeAsync(
        ICodeStore store, string code, string clientId, string redirectUri, string codeVerifier, CancellationToken ct)
    {
        if (!Enabled || !ValidChallenge(code) || !IsAllowedClient(clientId) || !IsAllowedRedirectUri(redirectUri, clientId) ||
            await store.ConsumeAsync(code, ct) is not { } entry)
        {
            return (false, null, null, "invalid_grant: código inválido ou expirado.");
        }
        if (entry.ExpiresAt <= _clock.GetUtcNow())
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
        if (!IsEmailAllowed(entry.Email) || !ValidScopes(entry.Scope) ||
            (entry.Scope.Split(' ').Contains("admin:write") && !IsAdminEmail(entry.Email)))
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
            new("auth_time", entry.AuthTime.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("client_id", entry.ClientId),
            new("token_use", "access"),
            new("auth_provider", "oauth2_pkce"),
            new("role", PortfolioConstants.RoleInvestor)
        };

        if (IsAdminEmail(entry.Email) && entry.Scope.Split(' ').Contains("admin:write"))
        {
            claims.Add(new Claim("role", PortfolioConstants.RoleAdmin));
        }

        var token = new JwtSecurityToken(
            issuer: "comprei-no-topo-oauth",
            audience: "comprei-no-topo-api",
            claims: claims,
            notBefore: _clock.GetUtcNow().UtcDateTime,
            expires: _clock.GetUtcNow().UtcDateTime.AddSeconds(TokenSeconds),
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
        if (string.IsNullOrWhiteSpace(verifier) || verifier.Length < 43 || verifier.Length > 128 ||
            verifier.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '~')))
        {
            return false;
        }
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var computed = Base64UrlEncoder.Encode(hash);
        var a = Encoding.UTF8.GetBytes(computed);
        var b = Encoding.UTF8.GetBytes(expectedChallenge);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
