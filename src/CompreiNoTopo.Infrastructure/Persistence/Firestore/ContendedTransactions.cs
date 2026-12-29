using CompreiNoTopo.Application.Abstractions;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

// The only place that opens a transaction. The architecture check refuses the SDK call anywhere else.
//
// The SDK reruns a transaction when the commit is aborted. A read inside the callback that loses a lock
// is aborted too, and the SDK lets that error out. The transaction is rolled back with nothing written,
// so running it again is not a repeated write: the callback reads the revision, the receipt, the cursor
// or the lease again. Hence the rule for every callback: its only effect is on the transaction. What it
// changes outside must be safe to do twice, as the SDK may already call it more than once.
internal static class ContendedTransactions
{
    internal const int Attempts = 3;
    internal const string Busy = "Os dados estão em uso por outra operação. Tente novamente em instantes.";

    public static async Task<T> RunContendedAsync<T>(this FirestoreDb db, Func<Transaction, Task<T>> callback,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var reading = false;
            try
            {
                return await db.RunTransactionAsync(async tx =>
                {
                    reading = true;
                    var result = await callback(tx);
                    reading = false;
                    return result;
                }, cancellationToken: cancellationToken);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Aborted && !cancellationToken.IsCancellationRequested)
            {
                // An aborted commit has already used the attempts of the SDK.
                if (!reading || attempt == Attempts) throw new FirestoreUnavailableException(Busy);
            }
        }
    }

    public static Task RunContendedAsync(this FirestoreDb db, Func<Transaction, Task> callback,
        CancellationToken cancellationToken) =>
        db.RunContendedAsync(async tx =>
        {
            await callback(tx);
            return true;
        }, cancellationToken);
}
