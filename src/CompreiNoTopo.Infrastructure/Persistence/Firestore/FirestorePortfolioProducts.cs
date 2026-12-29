using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository : IPortfolioProducts
{
    public Task CreateAsync(PortfolioSnapshot basis, CustomProduct product, OperationReceipt receipt, CancellationToken ct)
        => PublishAsync(basis, (tx, book, next) =>
        {
            var user = book.Profile.Reference;
            if (product.OwnerId != user.Id || receipt.Action != CreateProductHandler.Action ||
                receipt.TransactionId != product.Id || receipt.Status != "confirmed" ||
                !PortfolioAttempt.Valid(product.Id) || product.Id.Length > 64)
                throw new PortfolioConflictException("Produto incompatível com o recibo.");

            var fields = new Dictionary<string, object?>
            {
                ["ownerId"] = user.Id,
                ["code"] = product.Code,
                ["name"] = product.Name,
                ["category"] = product.Category,
                ["institution"] = product.Institution,
                ["taxRegime"] = product.TaxRegime,
                ["curveType"] = product.CurveType,
                ["rateValue"] = product.RateValue,
                ["notes"] = product.Notes,
                ["createdAt"] = FieldValue.ServerTimestamp,
                ["updatedAt"] = FieldValue.ServerTimestamp
            };
            // Written only when stated, so a product without it keeps the shape it always had.
            if (product.Iof is { } iof) fields["iof"] = iof;
            if (product.Maturity != null) fields["maturity"] = product.Maturity;
            if (product.Liquidity != null) fields["liquidity"] = product.Liquidity;
            if (product.Payments != null) fields["payments"] = product.Payments;
            tx.Create(user.Collection("customProducts").Document(product.Id), fields);

            // A new product has no positions or movements. Carry forward only an already current projection.
            var transactions = book.TransactionCount;
            var assets = book.Groups["assets"].Count;
            if (book.Current)
            {
                tx.Update(book.Summary.Reference, "projectionRevision", next);
                if (book.History != null) tx.Update(book.History.Reference, "projectionRevision", next);
                // A merge also accepts a series that a restore left out, where an update would
                // fail the whole operation.
                if (HasWealthDaily(book.Summary))
                    tx.Set(WealthDaily(user), new Dictionary<string, object> { ["ownerId"] = user.Id, ["projectionRevision"] = next },
                        SetOptions.MergeAll);
            }
            SetRevision(tx, book, next, transactions, assets, !book.Summary.Exists && transactions == 0 && assets == 0);
            return next;
        }, ct, receipt);
}
