using System.Collections.Concurrent;
using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

// Shared by all named clients, including when HttpClientFactory recycles its handlers.
public sealed class JobProviderLimits
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);

    internal SemaphoreSlim Gate(string host)
    {
        var provider = host.EndsWith(".b3.com.br", StringComparison.Ordinal) ? "b3.com.br" :
            host.EndsWith(".cvm.gov.br", StringComparison.Ordinal) ? "cvm.gov.br" : host;
        return gates.GetOrAdd(provider, _ => new SemaphoreSlim(2, 2));
    }
}

public sealed class JobProviderHandler(JobProviderLimits limits) : DelegatingHandler
{
    // HttpClientFactory's handlers are pooled across scopes. Carry only the
    // invocation's attempt counters, never a user identity or a write credential.
    private static readonly AsyncLocal<Budget?> Current = new();

    private sealed class Budget(Budget? parent) : IDisposable
    {
        public readonly ConcurrentDictionary<string, int> Attempts = new(StringComparer.Ordinal);
        public void Dispose() => Current.Value = parent;
    }

    public static IDisposable Begin() => Current.Value = new Budget(Current.Value);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Current.Value is not { } budget) return await base.SendAsync(request, ct);
        var uri = request.RequestUri!;
        if (budget.Attempts.AddOrUpdate(JobLease.Digest(request.Method + " " + uri.AbsoluteUri), 1, (_, n) => n + 1) > 3)
            throw new HttpRequestException("Limite de tentativas do provedor atingido.");
        var gate = limits.Gate(uri.IdnHost);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(uri.AbsolutePath.Contains("COTAHIST", StringComparison.OrdinalIgnoreCase)
            ? 240 : 45));
        await gate.WaitAsync(timeout.Token);
        try { return await base.SendAsync(request, timeout.Token); }
        finally { gate.Release(); }
    }
}
