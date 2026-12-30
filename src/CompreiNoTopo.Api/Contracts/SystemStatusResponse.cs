using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Api.Contracts;

public sealed record SystemStatusResponse(
    string Service, string Version, bool FirestoreConfigured, int SharedSnapshotsCount, IReadOnlyList<SharedMarketSnapshot> SharedSnapshots,
    DumpStatusSummary Dumps, object Ai, BrapiUsage Brapi, TickerRenameNotice TickerRenames, string CheckedAt);
