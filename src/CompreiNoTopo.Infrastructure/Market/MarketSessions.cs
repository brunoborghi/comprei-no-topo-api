using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market;

/// The state of the markets is not calculated yet. Null says so, and the app keeps its own rule.
public sealed class MarketSessions : IMarketSessions
{
    public MarketSessionsView? Read() => null;
}
