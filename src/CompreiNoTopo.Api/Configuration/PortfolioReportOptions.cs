using System.Text.Json;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Api.Configuration;

internal sealed record PortfolioReportOptions(bool RiskEnabled, bool FireEnabled, RiskInputs? Inputs)
{
    internal static PortfolioReportOptions Read(IConfiguration config, ILogger<PortfolioReportOptions> logger)
    {
        var risk = config["CNT_DISABLE_RISK"] != "1";
        var fire = config["CNT_DISABLE_FIRE"] != "1";
        var raw = config["CNT_RISK_INPUTS"];
        RiskInputs? inputs = null;
        if (risk && !string.IsNullOrWhiteSpace(raw))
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
        return new(risk, fire, inputs);
    }
}
