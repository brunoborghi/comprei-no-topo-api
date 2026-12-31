using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Notifications;

/// The push to the devices of an owner. Not filled yet: it has no credential and sends nothing.
public sealed class PushSender : IPushSender
{
    public const string Upstream = "PushUpstream";

    public Task<PushResult> SendAsync(PushMessage message, IReadOnlyList<string> tokens, CancellationToken ct) =>
        Task.FromResult(new PushResult(0, []));
}
