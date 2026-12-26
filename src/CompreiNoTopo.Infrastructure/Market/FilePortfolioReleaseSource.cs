using CompreiNoTopo.Application.UseCases.Portfolio;
using Microsoft.Extensions.Configuration;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class FilePortfolioReleaseSource : IPortfolioReleaseSource
{
    private readonly string sharedDirectory;
    private readonly string? privateDirectory;
    public ReleaseVersions Versions { get; }

    public FilePortfolioReleaseSource(IConfiguration config)
    {
        string? Selected(string key) => config[key] is { Length: > 0 } value ? value : null;
        sharedDirectory = config["DIVIDEND_ARCHIVE_DIR"] ?? AppContext.BaseDirectory;
        privateDirectory = config["TWR_PRIVATE_DIR"];
        Versions = new(Selected("DIVIDEND_ARCHIVE_SHA256"), Selected("INSTRUMENT_ARCHIVE_SHA256"),
            Selected("RETURN_PRICE_SHA256"), Selected("RETURN_MONTH_SHA256"), Selected("RETURN_EQUITY_SHA256"),
            Selected("DAILY_BRL_SHA256"), Selected("TWR_PRIVATE_SHA256"));
    }

    private static string Artifact(string directory, string? hash, string suffix)
    {
        if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid release identifier");
        return Path.Combine(directory, hash + suffix);
    }

    private byte[] ReadShared(string? hash) => File.ReadAllBytes(Artifact(sharedDirectory, hash, ".json"));
    public byte[] ReadDividends() => ReadShared(Versions.Dividends);
    public byte[] ReadInstruments() => ReadShared(Versions.Instruments);
    public byte[] ReadPrices() => ReadShared(Versions.Prices);
    public byte[] ReadMonths() => ReadShared(Versions.Months);
    public byte[] ReadEquities() => ReadShared(Versions.Equities);
    public Stream OpenDaily() => File.OpenRead(Artifact(sharedDirectory, Versions.Daily, ".csv"));

    public byte[] ReadPrivate()
    {
        if (privateDirectory == null || !Path.IsPathFullyQualified(privateDirectory))
            throw new InvalidDataException("Missing or invalid private mount");
        return File.ReadAllBytes(Artifact(privateDirectory, Versions.Private, ".json"));
    }
}
