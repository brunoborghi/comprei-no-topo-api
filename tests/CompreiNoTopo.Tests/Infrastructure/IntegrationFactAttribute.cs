using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Decidir na descoberta para que o relatório não conte uma integração ausente como sucesso.
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute(string variable, string? required = "1")
    {
        Skip = Missing(variable, required);
    }

    internal static string? Missing(string variable, string? required)
    {
        var actual = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(actual) || required != null && actual != required
            ? $"Pré-requisito ausente para a integração: {variable}" : null;
    }
}

public sealed class IntegrationTheoryAttribute : TheoryAttribute
{
    public IntegrationTheoryAttribute(string variable, string? required = "1") => Skip = IntegrationFactAttribute.Missing(variable, required);
}
