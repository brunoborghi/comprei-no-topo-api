using System.Security.Claims;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Infrastructure.Auth;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class OAuthPkceRbacTests
{
    private static OAuthPkceService CreateService(string allowedEmails, string adminEmails)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:AllowedEmails"] = allowedEmails,
                ["Security:AdminEmails"] = adminEmails
            })
            .Build();
        return new OAuthPkceService(config);
    }

    [Theory]
    [InlineData("manifest-camera-vlhpf", null, "auth.compreinotopo.borghi.dev.br")]
    [InlineData("manifest-camera-vlhpf", " ", "auth.compreinotopo.borghi.dev.br")]
    [InlineData("manifest-camera-vlhpf", "manifest-camera-vlhpf.firebaseapp.com", "manifest-camera-vlhpf.firebaseapp.com")]
    [InlineData("demo-other", null, "demo-other.firebaseapp.com")]
    public void TheSignInPageUsesTheChosenDomainOrTheOneOfTheProject(string project, string? chosen, string domain)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Firebase:ProjectId"] = project,
            ["Firebase:AuthDomain"] = chosen
        }).Build();
        Assert.Equal(domain, new OAuthPkceService(config).FirebaseAuthDomain);
    }

    [Fact]
    public void IsAdmin_ReturnsTrueForConfiguredAdminEmail()
    {
        var svc = CreateService("admin@test.com,user@test.com", "admin@test.com");
        var adminUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", "admin@test.com")]));

        Assert.True(svc.IsAdmin(adminUser));
        Assert.Contains(PortfolioConstants.RoleAdmin, svc.GetRolesForUser(adminUser));
        Assert.Contains(PortfolioConstants.RoleInvestor, svc.GetRolesForUser(adminUser));
    }

    [Fact]
    public void IsAdmin_ReturnsFalseForRegularInvestor()
    {
        var svc = CreateService("admin@test.com,user@test.com", "admin@test.com");
        var investor = new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", "user@test.com")]));

        Assert.False(svc.IsAdmin(investor));
        var roles = svc.GetRolesForUser(investor);
        Assert.Single(roles);
        Assert.Equal(PortfolioConstants.RoleInvestor, roles[0]);
    }

    [Fact]
    public void IsAdmin_RejectsRoleWithoutCurrentGrant()
    {
        var svc = CreateService("user@test.com", "");
        var claimedAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("email", "user@test.com"),
            new Claim("role", "admin")
        ]));

        Assert.False(svc.IsAdmin(claimedAdmin));
    }
}

internal sealed class ActiveAccount : IAccountStatus
{
    public Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken cancellation) =>
        Task.FromResult(uid == email);
}
