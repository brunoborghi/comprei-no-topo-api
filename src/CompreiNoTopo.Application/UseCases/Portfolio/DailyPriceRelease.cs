using System.Globalization;
using System.Security.Cryptography;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Only market observations belong here. Never load portfolio balances into this shared index.
public static class DailyPriceRelease
{
    public static Dictionary<(string, DateOnly), decimal> Parse(Stream input, string hash)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(input)) != hash) throw new InvalidDataException("Daily price hash");
        input.Position = 0;
        using var reader = new StreamReader(input);
        if (reader.ReadLine() != "date,ticker,close") throw new InvalidDataException("Daily price schema");
        var result = new Dictionary<(string, DateOnly), decimal>();
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split(',');
            if (fields.Length != 3 || string.IsNullOrWhiteSpace(fields[1]) ||
                !DateOnly.TryParseExact(fields[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ||
                !decimal.TryParse(fields[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var p) ||
                p <= 0 || !result.TryAdd((fields[1].Trim().ToUpperInvariant(), d), p))
                throw new InvalidDataException("Invalid daily price");
        }
        return result.Count > 0 ? result : throw new InvalidDataException("Empty daily prices");
    }
}
