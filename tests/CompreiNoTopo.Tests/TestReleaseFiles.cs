using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Configuration;

namespace CompreiNoTopo.Tests;

internal static class TestReleaseFiles
{
    public static FilePortfolioReleaseSource Source(Dictionary<string, string?> settings) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    public static TwrPrivateRelease Personal(string directory, string hash)
    {
        var source = Source(new() { ["TWR_PRIVATE_DIR"] = directory, ["TWR_PRIVATE_SHA256"] = hash });
        return TwrPrivateRelease.Parse(source.ReadPrivate(), hash);
    }

    public static Dictionary<(string, DateOnly), decimal> Daily(string directory, string hash)
    {
        var source = Source(new() { ["DIVIDEND_ARCHIVE_DIR"] = directory, ["DAILY_BRL_SHA256"] = hash });
        using var stream = source.OpenDaily();
        return DailyPriceRelease.Parse(stream, hash);
    }
}
