using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Grpc.Core;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The SDK reruns a transaction whose commit is aborted, not one whose read is aborted by a lock.
public class ContendedTransactionTests
{
    private static Func<Task<int>> Failing(int failures, StatusCode code, Action called) => () =>
    {
        called();
        return failures-- > 0 ? throw new RpcException(new Status(code, "Transaction lock timeout.")) : Task.FromResult(7);
    };

    [Fact]
    public async Task AnAbortedTransactionRunsAgain()
    {
        var calls = 0;
        Assert.Equal(7, await FirestorePortfolioRepository.ContendedAsync(Failing(2, StatusCode.Aborted, () => calls++), default));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task TheAttemptsAreLimited()
    {
        var calls = 0;
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            FirestorePortfolioRepository.ContendedAsync(Failing(9, StatusCode.Aborted, () => calls++), default));
        Assert.Equal(StatusCode.Aborted, error.StatusCode);
        Assert.Equal(FirestorePortfolioRepository.ContentionAttempts, calls);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable), InlineData(StatusCode.DeadlineExceeded), InlineData(StatusCode.FailedPrecondition)]
    public async Task OtherFailuresAreNotRepeated(StatusCode code)
    {
        var calls = 0;
        await Assert.ThrowsAsync<RpcException>(() =>
            FirestorePortfolioRepository.ContendedAsync(Failing(1, code, () => calls++), default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ACancelledRequestIsNotRepeated()
    {
        var calls = 0;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<RpcException>(() =>
            FirestorePortfolioRepository.ContendedAsync(Failing(1, StatusCode.Aborted, () => calls++), cancelled.Token));
        Assert.Equal(1, calls);
    }
}
