namespace CompreiNoTopo.Application.Services;

public static class CorporateEventsCachePolicy
{
    public static bool IsExpired(string? updatedAt, TimeSpan maxAge, DateTimeOffset utcNow)
    {
        if (string.IsNullOrWhiteSpace(updatedAt) ||
            !DateTimeOffset.TryParse(updatedAt, out var parsed))
        {
            return false;
        }

        return utcNow - parsed > maxAge;
    }
}
