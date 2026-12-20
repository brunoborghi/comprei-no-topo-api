namespace CompreiNoTopo.Domain.Enums;

public static class PortfolioConstants
{
    public const string RoleInvestor = "investor";
    public const string RoleAdmin = "admin";
    public const string ResetConfirmPhrase = "ZERAR";

    public static readonly IReadOnlySet<string> ValidAssetClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Ações BR",
        "FIIs",
        "ETFs",
        "BDRs",
        "Stocks EUA",
        "Cripto",
        "Tesouro",
        "Renda Fixa",
        "Previdência / Outros"
    };

    public static readonly IReadOnlySet<string> ValidTransactionTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Compra",
        "Venda",
        "Aporte",
        "Retirada",
        "Dividendo",
        "Rendimento",
        "JCP",
        "Taxa/Corretagem"
    };

    public static readonly IReadOnlySet<string> ValidTransactionGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Negociação",
        "Fluxo externo",
        "Renda",
        "Custo"
    };

    public static readonly IReadOnlySet<string> ValidSnapshotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "macro",
        "treasury",
        "investor_flow",
        "dump_manifest"
    };
}
