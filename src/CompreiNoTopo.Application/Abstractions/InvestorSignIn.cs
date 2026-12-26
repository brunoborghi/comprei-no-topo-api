using System.Security.Claims;

namespace CompreiNoTopo.Application.Abstractions;

/// Only public sign-in settings and decisions. Signing keys never cross the port.
public interface IInvestorSignIn
{
    string PublicOrigin { get; }
    string FirebaseWebApiKey { get; }
    string FirebaseAuthDomain { get; }
    string FirebaseProjectId { get; }
    string FirebaseAppId { get; }
    bool IsAdmin(ClaimsPrincipal user);
    string[] GetRolesForUser(ClaimsPrincipal user);
    bool IsAllowedClient(string? clientId);
    bool IsAllowedRedirectUri(string? redirectUri, string? client);
    bool AcceptsChallengeAndScopes(string? challenge, string? scope);
    string ResolveScopes(string? scope);
}

public interface IAuthorizationCodes
{
    Task<string> IssueAsync(string clientId, string redirectUri, string challenge, string scope,
        string uid, string email, string name, long authTime, CancellationToken ct);

    Task<(bool Success, string? AccessToken, string? Scope, string? Error)> ExchangeAsync(
        string code, string clientId, string redirectUri, string verifier, CancellationToken ct);
}
