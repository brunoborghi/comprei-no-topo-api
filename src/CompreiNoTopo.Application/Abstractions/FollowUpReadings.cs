using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.Abstractions;

// None of these throws because the source did not answer: the reading comes with the reason.

public interface IOwnershipReader
{
    Task<SourceReading<OwnershipReading>> ReadAsync(string ticker, CancellationToken ct);
}

public interface IOptionsReader
{
    Task<SourceReading<OptionsReading>> ReadAsync(string ticker, CancellationToken ct);
    /// Side is call or put, or null for both.
    Task<SourceReading<OptionChainReading>> ReadChainAsync(string ticker, DateOnly expiration, string? side, CancellationToken ct);
}

public interface IAlertsEvaluator
{
    /// Every active alert of every owner, under the reservation of the job.
    Task<SourceReading<AlertsEvaluation>> EvaluateAsync(CancellationToken ct);
}

public interface IPushSender
{
    /// Never throws because the service refused: what was not sent is not counted.
    Task<PushResult> SendAsync(PushMessage message, IReadOnlyList<string> tokens, CancellationToken ct);
}
