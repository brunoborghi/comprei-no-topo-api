using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Api.Endpoints;

internal static class ReadingResults
{
    /// The reading, or a 404 with the reason and a text for who reads it.
    public static IResult ToResult<T>(this SourceReading<T> reading, string unavailable, string? notApplicable = null) where T : class
    {
        if (reading.Value is { } value) return Results.Ok(value);
        var reason = reading.Reason ?? ReadingReasons.NotAvailable;
        return Results.NotFound(new ReadingUnavailable(reason, reason == ReadingReasons.NotApplicable ? notApplicable ?? unavailable : unavailable));
    }

    public static string CleanTicker(string? ticker) =>
        (ticker ?? string.Empty).Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.Ordinal);

    public static RouteGroupBuilder MarketReadings(this WebApplication app, string prefix, string tag, bool alias)
    {
        var group = app.MapGroup(prefix).RequireAuthorization("AllowlistedInvestor").RequireRateLimiting("api").WithTags(tag);
        return alias ? group.ExcludeFromDescription() : group;
    }
}
