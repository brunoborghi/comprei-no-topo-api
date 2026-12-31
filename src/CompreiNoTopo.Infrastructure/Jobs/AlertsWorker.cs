using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Jobs;

/// The price and income alerts. Not filled yet: it reads no alert, writes no notice and sends nothing.
public sealed class AlertsWorker : IAlertsEvaluator
{
    public Task<SourceReading<AlertsEvaluation>> EvaluateAsync(CancellationToken ct) =>
        Task.FromResult(new SourceReading<AlertsEvaluation>(ReadingReasons.NotAvailable));
}
