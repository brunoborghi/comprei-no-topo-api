using System.Collections.Frozen;
using System.Security.Claims;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace CompreiNoTopo.Api.Security;

public sealed record AccessRule(string Policy, string Capability, bool Revalidate);
public sealed record ActorContext(string Uid, string Email, string Issuer, long AuthTime, long Expires);

public static class AccessMatrix
{
    public static readonly FrozenDictionary<string, AccessRule> Routes = ReadRules();

    private static FrozenDictionary<string, AccessRule> ReadRules()
    {
        using var input = typeof(AccessMatrix).Assembly.GetManifestResourceStream("CompreiNoTopo.Api.Security.access.csv")!;
        using var reader = new StreamReader(input);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Skip(1).Select(line => line.Split(','))
            .ToFrozenDictionary(row => row[0], row => new AccessRule(row[1], row[2], row[3] switch
            {
                "current" => true,
                "token" => false,
                _ => throw new InvalidDataException("Validação de rota inválida")
            }), StringComparer.Ordinal);
    }

    public static string? Subject(ClaimsPrincipal user)
    {
        var uid = user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        return uid is { Length: > 0 and <= 128 } && uid != "." && uid != ".." &&
            !uid.Any(c => c == '/' || char.IsControl(c) || char.IsWhiteSpace(c)) ? uid : null;
    }

    public static bool CanAct(ClaimsPrincipal user, AccessRule rule, OAuthPkceService oauth)
    {
        if (user.Identity?.IsAuthenticated != true || Subject(user) is null) return false;
        if (rule.Policy == "AdminInvestor" && !oauth.IsAdmin(user)) return false;
        var issuer = user.FindFirstValue("iss");
        if (issuer == oauth.FirebaseIssuer) return true;
        if (issuer != "comprei-no-topo-oauth" || !oauth.Enabled ||
            user.FindFirstValue("token_use") != "access" || !oauth.IsAllowedClient(user.FindFirstValue("client_id")) ||
            rule.Capability == "firebase") return false;
        var scopes = user.FindFirstValue("scope");
        return OAuthPkceService.ValidScopes(scopes) &&
            (rule.Capability == "identity" || scopes!.Split(' ').Contains(rule.Capability, StringComparer.Ordinal));
    }
}

public sealed record OperationRequirement(string Policy) : IAuthorizationRequirement;

public sealed class OperationHandler(OAuthPkceService oauth, IAccountStatus accounts, IJobReceipts jobs, IAccessDirectory access,
    TimeProvider time, ILogger<OperationHandler> log) : AuthorizationHandler<OperationRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, OperationRequirement requirement)
    {
        if (context.Resource is not HttpContext http || http.GetEndpoint() is not RouteEndpoint endpoint) return;
        var key = http.Request.Method + " " + endpoint.RoutePattern.RawText!.TrimEnd('/');
        if (!AccessMatrix.Routes.TryGetValue(key, out var rule) || requirement.Policy != rule.Policy) return;
        var user = context.User;
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (user.Identity?.IsAuthenticated != true ||
            !long.TryParse(user.FindFirstValue("exp"), out var expires) || expires <= now) return;
        try
        {
            if (rule.Policy == "MarketJob")
            {
                if (JobIdentity.TryGetRun(user, rule.Capability, out var run) &&
                    await jobs.TryBeginAsync(run, http.RequestAborted)) context.Succeed(requirement);
                return;
            }
            var uid = AccessMatrix.Subject(user);
            var email = user.FindFirstValue("email") ?? user.FindFirstValue(ClaimTypes.Email);
            if (uid == null || user.FindFirstValue("iss") is not { } issuer ||
                (issuer != oauth.FirebaseIssuer && issuer != "comprei-no-topo-oauth")) return;
            await access.RefreshAsync(http.RequestAborted);
            if (!string.Equals(user.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase)
                || !oauth.IsEmailAllowed(email))
            {
                context.Fail(new AuthorizationFailureReason(this, "ACCESS_REVOKED"));
                return;
            }
            if (!AccessMatrix.CanAct(user, rule, oauth)) return;
            if (!long.TryParse(user.FindFirstValue("auth_time"), out var authTime) || authTime <= 0 || authTime > now) return;
            var actor = new ActorContext(uid, email!, issuer, authTime, expires);
            if (http.Request.RouteValues["ownerId"] is string owner && owner != uid ||
                http.Request.Query.TryGetValue("ownerId", out var expected) && expected.ToString() != uid) return;
            if (rule.Revalidate && !await accounts.IsCurrentAsync(uid, email!, authTime, http.RequestAborted))
            {
                context.Fail(new AuthorizationFailureReason(this, "ACCESS_REVOKED"));
                return;
            }
            http.Features.Set(actor);
            context.Succeed(requirement);
        }
        catch (Exception error) when (!http.RequestAborted.IsCancellationRequested)
        {
            log.LogWarning("Falha na verificação de acesso para {Route} ({Reason})", key, error.GetType().Name);
            context.Fail(new AuthorizationFailureReason(this, "IDENTITY_UNAVAILABLE"));
        }
    }
}

public sealed class AccessResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler standard = new();

    public Task HandleAsync(RequestDelegate next, HttpContext http, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (!result.Forbidden) return standard.HandleAsync(next, http, policy, result);
        var code = result.AuthorizationFailure?.FailureReasons.FirstOrDefault()?.Message ?? "INSUFFICIENT_PERMISSION";
        http.Response.StatusCode = code == "IDENTITY_UNAVAILABLE" ? 503 : 403;
        return http.Response.WriteAsJsonAsync(new { code });
    }
}
