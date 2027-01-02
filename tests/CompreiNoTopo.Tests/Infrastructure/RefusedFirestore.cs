using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;
using Grpc.Core;

namespace CompreiNoTopo.Tests.Infrastructure;

/// A database that refuses every call, and counts them. It opens no connection.
internal sealed class RefusedFirestore : CallInvoker
{
    public int Asked;

    public FirestoreDb Db => FirestoreDb.Create("demo-refused", new FirestoreClientBuilder { CallInvoker = this }.Build());

    private RpcException Refuse()
    {
        Interlocked.Increment(ref Asked);
        return new(new Status(StatusCode.PermissionDenied, "synthetic"));
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw Refuse();
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw Refuse();
    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw Refuse();
    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw Refuse();
    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw Refuse();
}
