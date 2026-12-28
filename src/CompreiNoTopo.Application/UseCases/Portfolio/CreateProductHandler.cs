using System.Text.Json.Serialization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateCustomProduct(string Id, string Code, string Name, string Category,
    string Institution, string CurveType, double RateValue, string? TaxRegime = null, string? Notes = null,
    // Absent stays absent in the signed intent, so a retry sent before this field existed still matches.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Iof = null)
{
    private static bool Text(string? s, int min, int max) =>
        s != null && s.Length <= max && s.Trim().Length >= min;

    public bool IsValid() =>
        Id is { Length: > 0 and <= 64 } && PortfolioAttempt.Valid(Id) &&
        !(Id.StartsWith("__", StringComparison.Ordinal) && Id.EndsWith("__", StringComparison.Ordinal)) &&
        Text(Code, 2, 24) && Text(Name, 2, 120) && Text(Category, 2, 48) &&
        Text(Institution, 1, 80) && TaxRegime is not { Length: > 32 } && Notes is not { Length: > 280 } &&
        CurveType is "prefixado" or "pct_cdi" or "ipca_plus" or "cdi_plus" && RateValue is >= 0 and <= 500;
}

public interface IPortfolioProducts
{
    Task CreateAsync(PortfolioSnapshot basis, CustomProduct product, OperationReceipt receipt, CancellationToken ct);
}

public sealed class CreateProductHandler(IPortfolioReader reader, IOperationReceipts receipts,
    IPortfolioProducts products, TimeProvider clock)
{
    public const string Action = "custom-product";

    public async Task<OperationReceipt> ExecuteAsync(string owner, CreateCustomProduct input,
        PortfolioAttempt attempt, CancellationToken ct)
    {
        if (!input.IsValid() || attempt.ExpectedRevision is not long expected)
            throw new PortfolioConflictException("Intenção de cadastro inválida.");
        var basis = await PortfolioWrite.ReadBasisAsync(reader, receipts, owner, attempt, Action, input, ct);

        var product = new CustomProduct(input.Id, owner, input.Code.Trim(), input.Name.Trim(), input.Category.Trim(),
            input.Institution.Trim(), input.CurveType, input.RateValue, input.TaxRegime?.Trim(), input.Notes?.Trim(), input.Iof);
        if (basis.CustomProducts.Any(x => x.OwnerId != owner || x.Id == product.Id ||
                string.Equals(x.Code.Trim(), product.Code, StringComparison.OrdinalIgnoreCase)) ||
            basis.Transactions.Any(x => x.CustomProductId == product.Id) ||
            basis.Assets.Any(x => x.CustomProductId == product.Id))
            throw new PortfolioConflictException("Produto já cadastrado ou identificador em uso.");

        var receipt = new OperationReceipt(attempt.Id, Action, "confirmed", product.Id, checked(expected + 1),
            basis.Assets.Count, clock.GetUtcNow(), attempt.Signature);
        await products.CreateAsync(basis, product, receipt, ct);
        return receipt;
    }
}
