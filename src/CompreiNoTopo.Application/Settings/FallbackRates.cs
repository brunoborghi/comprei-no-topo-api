using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.Settings;

/// The annual rates used where no source has one. The engine receives them: it reads no setting.
public static class FallbackRates
{
    public static (double CdiAnnualPct, double IpcaAnnualPct) Read(ISettings? settings) => settings is null
        ? (FixedIncomeYieldEngine.DefaultCdiAnnualPct, FixedIncomeYieldEngine.DefaultIpcaAnnualPct)
        : ((double)settings.Decimal("finance.cdiFallbackPct"), (double)settings.Decimal("finance.ipcaFallbackPct"));
}
