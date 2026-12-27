using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Infrastructure.Auth;

// Resolve the one-time store only on the issue and exchange routes.
public sealed class AuthorizationCodes(OAuthPkceService oauth, ICodeStore store) : IAuthorizationCodes
{
    public Task<string> IssueAsync(string clientId, string redirectUri, string challenge, string scope,
        string uid, string email, string name, long authTime, CancellationToken ct) =>
        oauth.IssueAuthorizationCodeAsync(store, clientId, redirectUri, challenge, scope,
            uid, email, name, authTime, ct);

    public Task<(bool Success, string? AccessToken, string? Scope, string? Error)> ExchangeAsync(
        string code, string clientId, string redirectUri, string verifier, CancellationToken ct) =>
        oauth.ExchangeCodeAsync(store, code, clientId, redirectUri, verifier, ct);
}
