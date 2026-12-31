using System.Text.Json;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Api.Configuration;

internal sealed record PortfolioReportOptions(RiskInputs? Inputs)
{
    internal static PortfolioReportOptions Read(IConfiguration config, ILogger<PortfolioReportOptions> logger)
    {
        var raw = config["CNT_RISK_INPUTS"];
        RiskInputs? inputs = null;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                inputs = JsonSerializer.Deserialize<RiskInputs>(raw, JsonSerializerOptions.Web);
            }
            catch (JsonException)
            {
                logger.LogWarning("CNT_RISK_INPUTS inválido. Referências de risco desativadas.");
            }
        }
        return new(inputs);
    }
}
