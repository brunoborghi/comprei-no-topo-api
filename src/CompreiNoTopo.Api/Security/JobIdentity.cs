using System.Security.Claims;

namespace CompreiNoTopo.Api.Security;

public static class JobIdentity
{
    public const string Issuer = "https://token.actions.githubusercontent.com";
    public const string Audience = "urn:comprei-no-topo:market-sync";
    private const string Repository = "brunoborghi/comprei-no-topo-api";
    private const string Branch = "refs/heads/main";

    public static bool TryGetRun(ClaimsPrincipal user, string capability, out string run)
    {
        run = string.Empty;
        var file = capability switch
        {
            "job:official" => "sync-official-market-data",
            "job:fundamentals" => "sync-portfolio-fundamentals",
            "job:investor-flow" => "sync-investor-flow",
            "job:alerts" => "evaluate-alerts",
            _ => null
        };
        if (file is null || user.FindFirstValue("iss") != Issuer || user.FindFirstValue("aud") != Audience ||
            user.FindFirstValue("repository_id") != "1504154265" || user.FindFirstValue("repository") != Repository ||
            user.FindFirstValue("ref") != Branch ||
            user.FindFirstValue("workflow_ref") != $"{Repository}/.github/workflows/{file}.yml@{Branch}" ||
            user.FindFirstValue("event_name") is not ("schedule" or "workflow_dispatch" or "workflow_run") ||
            !long.TryParse(user.FindFirstValue("run_id"), out var id) || id <= 0 ||
            !int.TryParse(user.FindFirstValue("run_attempt"), out var attempt) || attempt <= 0) return false;
        run = $"{file}/{id}/{attempt}";
        return true;
    }
}
