using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;

namespace CompreiNoTopo.Tests.Analytics;

internal sealed class RecordedEvents : IProductEvents
{
    public readonly List<ProductEvent> Sent = [];
    /// Against the contract of the port, to see that nobody depends on it.
    public bool Broken;

    public Task SendAsync(ProductEvent productEvent, CancellationToken ct)
    {
        lock (Sent) Sent.Add(productEvent);
        return Broken ? throw new InvalidOperationException("synthetic") : Task.CompletedTask;
    }

    public static string Text(ProductEvent one) => one.Name + " " + string.Join(' ', one.Parameters.Where(p => p.Key != "duration_ms").Select(p => p.Value));
    public string[] Texts => [.. Sent.Select(Text).Order(StringComparer.Ordinal)];
    public string Everything => JsonSerializer.Serialize(Sent);

    public string[] Take()
    {
        var texts = Texts;
        Sent.Clear();
        return texts;
    }
}
