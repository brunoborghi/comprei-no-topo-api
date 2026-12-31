using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.Settings;

/// The document as it is stored: only what the platform added to the lists of the deploy, in lower case.
public sealed record StoredAccess(int Revision, IReadOnlyList<string> Allowed, IReadOnlyList<string> Admins,
    string? UpdatedBy, DateTimeOffset? UpdatedAt)
{
    public static readonly StoredAccess Empty = new(0, [], [], null, null);
}

public abstract record AccessSaved
{
    public sealed record Done(AccessListsResponse Lists) : AccessSaved;
    public sealed record Conflict(SettingsConflictResponse Reason) : AccessSaved;
    public sealed record Refused(IReadOnlyList<SettingError> Errors) : AccessSaved;
    /// Who asked is no longer an administrator in what is stored now.
    public sealed record Revoked : AccessSaved;
}

public static class AccessEmail
{
    public const int Limit = 50;

    private static readonly Regex Form = new(@"\A[a-z0-9_.+%'-]{1,64}@(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z",
        RegexOptions.CultureInvariant);

    /// The form in which it is compared. Null when it is not an e-mail.
    public static string? Read(string? text) =>
        text?.Trim().ToLowerInvariant() is { Length: <= 254 } email && Form.IsMatch(email) ? email : null;
}
