using System.Text.Json;
using CompreiNoTopo.Application.Settings;

namespace CompreiNoTopo.Application.DTOs;

/// NextChangeAt is null for a market that never closes.
public sealed record MarketSession(bool Open, string? NextChangeAt);

public sealed record MarketSessionsView(MarketSession B3, MarketSession Us, MarketSession Fx, MarketSession Crypto);

public sealed record ClientSettingsResponse(int Revision, IReadOnlyDictionary<string, object> Values, MarketSessionsView? Sessions, string ServerTime);

/// UpdatedBy and UpdatedAt are of the value of the platform, and null when it has none.
public sealed record SettingItem(string Key, string Group, string Type, object Value, object Default, decimal? Min, decimal? Max,
    IReadOnlyList<string>? Choices, string Origin, string Audience, string? UpdatedBy, string? UpdatedAt);

public sealed record AdminSettingsResponse(int Revision, string Source, IReadOnlyList<SettingItem> Settings);

/// A null value takes the key back to the default.
public sealed record SaveSettingsRequest(int? BaseRevision, Dictionary<string, JsonElement>? Changes);

public sealed record SettingsConflictResponse(string Code, string Error, int? Revision);

public sealed record SettingsRefusedResponse(IReadOnlyList<SettingError> Errors);

public sealed record SettingChangeItem(string Key, object? Before, object? After);

public sealed record SettingsRevisionItem(int Revision, string? UpdatedBy, string? UpdatedAt, IReadOnlyList<SettingChangeItem> Changes);

public sealed record SettingsHistoryResponse(IReadOnlyList<SettingsRevisionItem> Revisions);

/// Null means not known, never zero.
public sealed record BrapiUsageByUse(int? Quote, int? History, int? Events, int? Profile, int? Detail);

public sealed record BrapiUsageDay(string Day, BrapiUsageByUse? Sent, BrapiUsageByUse? Refused, int? Total, int? Budget, int? PausedMinutes,
    long? MonthRemaining, long? MonthLimit);

/// The days are of Timezone, in order of date. Today is null when the count cannot be read.
public sealed record BrapiUsageResponse(IReadOnlyList<BrapiUsageDay> Days, BrapiUsageDay? Today, long? MonthRemaining, long? MonthLimit,
    string? MonthReset, string Timezone);

/// Calls is how many requests went to the model, with the repeated ones. Failures is how many of them gave no usable answer.
/// Fallbacks is how many analyses went to this model as the reserve. Tokens are null when the provider did not inform them,
/// and the output has the ones of the reasoning, which are charged as output.
public sealed record AiUsageEntry(string Route, string Model, int Calls, int Fallbacks, int Failures, long? PromptTokens, long? OutputTokens);

public sealed record AiUsageDay(string Day, IReadOnlyList<AiUsageEntry> Entries);

public sealed record AiUsageResponse(IReadOnlyList<AiUsageDay> Days, string Timezone);

/// Origin is "deploy" or "platform". The ones of the deploy cannot be removed here.
public sealed record AccessEntry(string Email, string Origin);

/// Who leaves loses access after TakesEffectSeconds, plus the token already issued, which lasts TokenLifetimeSeconds.
public sealed record AccessListsResponse(int Revision, IReadOnlyList<AccessEntry> Allowed, IReadOnlyList<AccessEntry> Admins,
    string? UpdatedBy, string? UpdatedAt, int TakesEffectSeconds, int TokenLifetimeSeconds);

public sealed record SaveAccessRequest(int? BaseRevision, IReadOnlyList<string>? Allowed, IReadOnlyList<string>? Admins);
