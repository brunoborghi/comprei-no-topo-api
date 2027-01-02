using System.Diagnostics;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Analytics;

/// One execution of a routine, whatever the number of reservations it asks for. The reservations tell it how each part went,
/// and it makes one event of them all. Their keys may have an account, so they never come in here.
internal sealed class JobRound(ServerJob job, JobReservations jobs, IProductEvents? events)
{
    // A routine may run inside another. The parts are of the innermost one.
    private static readonly AsyncLocal<JobRound?> Running = new();
    internal static JobRound? Current => Running.Value;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    private const int Together = 8;

    private int _started, _whole, _concluded, _incomplete;
    private Exception? _failure;
    private TimeSpan _spent;

    /// A routine that goes by portfolio calls it once for each, and the time of all of them is added.
    public async Task<T> RunAsync<T>(Func<Task<T>> part)
    {
        // It is undone when this method returns.
        Running.Value = this;
        var began = Stopwatch.GetTimestamp();
        try { return await part(); }
        catch (Exception ex)
        {
            _failure = ex;
            throw;
        }
        finally { _spent += Stopwatch.GetElapsedTime(began); }
    }

    internal void Started() => Interlocked.Increment(ref _started);
    internal void Concluded(bool whole)
    {
        Interlocked.Increment(ref _concluded);
        if (whole) Interlocked.Increment(ref _whole);
    }
    /// A part is missing: its reservation is of another instance, or the routine says so.
    internal void Incomplete() => Interlocked.Exchange(ref _incomplete, 1);
    /// For what the routine turns into an answer instead of throwing.
    internal void Failed(Exception failure) => _failure = failure;

    /// Null when nothing ran here: a rehearsal, or a round whose parts were all done or held by another execution.
    internal ProductEvent? Outcome()
    {
        if (jobs.Rehearsal) return null;
        var lost = _failure is JobUnavailableException;
        if (_started == 0 && (lost || _failure is null)) return null;
        // A reservation lost halfway leaves the parts that were done before it.
        if (_failure is { } failure && !(lost && _concluded > 0)) return ProductEvents.JobFailed(job, failure, _spent);
        return ProductEvents.JobCompleted(job, _spent, lost || _incomplete != 0 || _whole != _started);
    }

    /// After the reservation is released, and without the token of the routine: one that was cancelled is told too.
    /// All of them within two seconds, and what does not fit is not sent.
    public async Task TellAsync(params IEnumerable<ProductEvent> others)
    {
        if (events == null) return;
        using var limit = new CancellationTokenSource(Limit);
        ProductEvent[] batch = [.. Outcome() is { } outcome ? [outcome] : Array.Empty<ProductEvent>(), .. others];
        await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = Together }, async (one, _) =>
        {
            try { await events.SendAsync(one, limit.Token); }
            catch (Exception) { /* The port does not throw. If it did, the routine would still be what it was. */ }
        });
    }
}
