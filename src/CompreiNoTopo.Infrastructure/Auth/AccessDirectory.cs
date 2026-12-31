using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Auth;

/// Only the lists of the deploy, which the platform does not change yet.
public sealed class AccessDirectory(OAuthPkceService oauth) : IAccessDirectory
{
    public Task<AccessListsResponse> ReadAsync(CancellationToken ct) =>
        Task.FromResult(new AccessListsResponse(0, Deploy(oauth.DeployAllowed), Deploy(oauth.DeployAdmins), null, null, 60, 3600));

    private static AccessEntry[] Deploy(IEnumerable<string> emails) =>
        [.. emails.Order(StringComparer.Ordinal).Select(e => new AccessEntry(e, "deploy"))];
}
