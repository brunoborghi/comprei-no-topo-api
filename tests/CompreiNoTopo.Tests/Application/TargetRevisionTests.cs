using CompreiNoTopo.Application.UseCases.Portfolio;
using Xunit;
namespace CompreiNoTopo.Tests.Application;

public class TargetRevisionTests
{
    [Theory]
    [InlineData(49.94, false)]
    [InlineData(49.95, true)]
    [InlineData(50, true)]
    [InlineData(50.05, true)]
    [InlineData(50.06, false)]
    public void Bounds(double second, bool valid)
    {
        var result = UpdateClassTargetsUseCase.Normalize(new() { ["FIIs"] = 50, ["Cripto"] = second });
        Assert.Equal(valid, result != null);
        if (valid) Assert.Equal(10000, result!.Values.Sum(v => (int)Math.Round(v * 100)));
    }

    [Fact]
    public async Task StaleSessionAndInvalidAllocationsDoNotOverwrite()
    {
        Assert.Equal(40d, UpdateClassTargetsUseCase.Normalize(new() { ["ETFs"] = 40, ["Ações BR"] = 60 })!["ETFs"]);
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository { TargetVersion = 7 };
        var useCase = new UpdateClassTargetsUseCase(repo);
        var first = await useCase.ExecuteAsync("test", new(new() { ["FIIs"] = 49.975, ["Ações BR"] = 49.975 }), 7, default);
        Assert.True(first.Updated);
        Assert.Equal(50.02, first.ClassTargets["Ações BR"]);
        var stale = await useCase.ExecuteAsync("test", new(new() { ["Cripto"] = 100 }), 7, default);
        Assert.False(stale.Updated);
        Assert.Equal(8, stale.TargetRevision);
        Assert.Equal(first.ClassTargets, stale.ClassTargets);
        foreach (var input in new Dictionary<string, double>[]{
            new(){["desconhecida"]=100},new(){["FIIs"]=double.NaN},new(){["FIIs"]=double.PositiveInfinity},
            new(){["Cripto"]=-1},new(){["FIIs"]=33.314,["Cripto"]=33.314,["Tesouro"]=33.324}
        }) Assert.False((await useCase.ExecuteAsync("test", new(input), 8, default)).Updated);
        Assert.Equal(8, repo.TargetVersion);
        Assert.Equal(first.ClassTargets, repo.Targets);
    }
}
