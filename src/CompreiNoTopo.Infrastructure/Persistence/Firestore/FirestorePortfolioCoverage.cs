using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Google.Cloud.Firestore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CompreiNoTopo.Tests")]

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    internal const int PageSize = 250;
    private static readonly string[] Collections = ["transactions", "assets", "customProducts", "priceAlerts", "corporateEventOverrides", "planQuotes"];

    private sealed record Book(DocumentSnapshot Profile, DocumentSnapshot State, DocumentSnapshot Summary, DocumentSnapshot? History,
        Dictionary<string, List<DocumentSnapshot>> Groups, List<PortfolioTransaction>? Expanded)
    {
        // Migration copies sit outside the audited book. Only a reset or a restore reads them.
        public List<DocumentSnapshot> Archives { get; init; } = [];
        public int TransactionCount => Expanded?.Count ?? Groups["transactions"].Count;
        public bool ContainsTransaction(string id) =>
            Expanded?.Any(t => t.Id == id) ?? Groups["transactions"].Any(d => d.Id == id);
        public long Revision => State.Exists ? State.GetValue<long>("revision") : 0;

        // Also compare unversioned writes from legacy SDKs, including deletes and same-size replacements.
        // Equal timestamps are already represented by State. Preserve existing reset previews in that case.
        public string Token => string.Concat(Groups.Values.SelectMany(g => g).Prepend(Profile).Prepend(State)
            .Prepend(Summary).Select(d => $"{d.Reference.Path.Length}:{d.Reference.Path}@{d.UpdateTime};")) +
            (History != null && History.UpdateTime != State.UpdateTime ? $"returns@{History.UpdateTime};" : "");

        public bool Current => State.Exists && Summary.Exists &&
            Summary.TryGetValue<long>("projectionRevision", out var projection) && projection == Revision &&
            Summary.UpdateTime == State.UpdateTime &&
            (History == null || History.Exists && History.UpdateTime == State.UpdateTime &&
                History.TryGetValue<long>("projectionRevision", out var historyRevision) && historyRevision == Revision) &&
            new[] { "transactions", "assets" }.All(name =>
                State.TryGetValue<long>(name, out var count) && count == (name == "transactions" ? TransactionCount : Groups[name].Count) &&
                Groups[name].All(d => d.UpdateTime!.Value.CompareTo(State.UpdateTime!.Value) <= 0));
    }

    internal static async Task<List<T>> DrainPagesAsync<T>(Func<T?, Task<IReadOnlyList<T>>> fetch,
        Func<Task<bool>>? unchanged, CancellationToken ct) where T : class
    {
        var result = new List<T>();
        T? cursor = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (cursor != null && unchanged != null && !await unchanged())
                throw new PortfolioConflictException("Revisão alterada entre páginas. Recarregue a carteira.");
            var page = await fetch(cursor);
            result.AddRange(page);
            if (page.Count < PageSize) return result;
            cursor = page[^1];
        }
    }

    private static Task<List<DocumentSnapshot>> ReadPagesAsync(Transaction tx, CollectionReference collection,
        CancellationToken ct)
    {
        var ordered = collection.OrderBy(FieldPath.DocumentId).Limit(PageSize);
        return DrainPagesAsync<DocumentSnapshot>(async cursor =>
        {
            var query = cursor == null ? ordered : ordered.StartAfter(cursor);
            return (await tx.GetSnapshotAsync(query, ct)).Documents;
            // Every page uses the same Firestore transaction. A read outside that
            // transaction charged an extra document per page and mixed revisions.
        }, null, ct);
    }

    // A point read is a candidate only. Older SDKs may write without updating the counter.
    private static async Task<(DocumentSnapshot State, DocumentSnapshot Summary)> ReadProjectionAsync(
        Transaction tx, DocumentReference user, CancellationToken ct)
    {
        var state = await tx.GetSnapshotAsync(user.Collection("consolidated").Document("revision"), ct);
        var summary = await tx.GetSnapshotAsync(user.Collection("consolidated").Document("summary"), ct);
        return (state, summary);
    }

    // Firestore pins every page and both projection documents to one transaction snapshot.
    private async Task<Book> ReadBookAsync(Transaction tx, DocumentReference user, CancellationToken ct,
        string? transfer = null, int? expectedTransactions = null, OpeningCache? openings = null,
        string? requiredTransaction = null, bool copies = false)
    {
        var (state, summary) = await ReadProjectionAsync(tx, user, ct);
        if (state.Exists && state.TryGetValue<string>("transfer", out var active) && active != transfer)
            throw new PortfolioConflictException("Recuperação em andamento. Retome a operação antes de consultar a carteira.");
        var blocks = Layout(state);
        var history = await ReadHistoryAsync(tx, user, summary, ct);
        var header = openings == null ? null : CurrentSummary(user.Id, state, summary, history);
        var profile = await tx.GetSnapshotAsync(user, ct);
        var groups = new Dictionary<string, List<DocumentSnapshot>>();
        foreach (var name in Collections)
        {
            var collection = user.Collection(name);
            // Most books have no plan. The revision document says when there are
            // quotes to read, so every other opening keeps its number of queries.
            // A reset or a restore reads them whatever the mark says, so that nothing is left behind.
            if (name == "planQuotes" && !copies && !HasPlanQuotes(state)) groups[name] = [];
            else if (name == "transactions" && header != null && openings!.Find(state, header) is { } rows &&
                (requiredTransaction == null || rows.Any(row =>
                    blocks?.Contains(row, requiredTransaction) ?? row.Id == requiredTransaction)))
            {
                groups[name] = rows.ToList();
            }
            else if (name == "transactions" && transfer != null && expectedTransactions is int expected)
            {
                // Only the final transfer check knows the exact verified size. A sentinel
                // catches insertions, including IDs ordered after the last restored row.
                Check(expected is >= 0 and <= MaxParts * 400);
                var query = collection.OrderBy(FieldPath.DocumentId).Limit(expected + 1);
                var result = await tx.GetSnapshotAsync(query, ct);
                Check(result.Count == expected);
                groups[name] = result.Documents.ToList();
            }
            else groups[name] = await ReadPagesAsync(tx, collection, ct);
        }
        var archives = copies ? await ReadPagesAsync(tx, user.Collection(PlanArchives), ct) : [];
        foreach (var doc in groups.Values.SelectMany(x => x).Concat(archives).Append(profile).Append(summary).Append(state))
            if (doc.Exists && doc.TryGetValue<string>("ownerId", out var owner) && owner != user.Id)
            {
                openingCache.Suspend(state);
                throw new PortfolioConflictException("Titular divergente na carteira.");
            }
        List<PortfolioTransaction>? expanded;
        try
        {
            expanded = transfer == LayoutFence && state.Exists && state.ContainsField("transfer")
                ? null : blocks?.Expand(groups["transactions"], user.Id);
        }
        catch (PortfolioConflictException)
        {
            openingCache.Suspend(state);
            throw;
        }
        var book = new Book(profile, state, summary, history, groups, expanded) { Archives = archives };
        if (state.Exists && summary.Exists && transfer == null && !book.Current)
            openingCache.Suspend(state);
        return book;
    }

    private static List<T> MapChecked<T>(Book book, string group, Func<DocumentSnapshot, string, T?> map) where T : class
    {
        var docs = book.Groups[group];
        var values = docs.Select(d => map(d, book.Profile.Id)).OfType<T>().ToList();
        if (values.Count != docs.Count)
            throw new PortfolioConflictException($"{group}: {docs.Count - values.Count} documento(s) inválido(s) em {docs.Count}.");
        return values;
    }

    public Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct) =>
        ReadSnapshotAsync(uid, null, ct);

    public Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct) =>
        ReadSnapshotAsync(owner, useOpeningCache ? openingCache : null, ct);

    public Task<PortfolioSnapshot> ReadRecalculationBasisAsync(string uid, string? deleteId, CancellationToken ct) =>
        ReadSnapshotAsync(uid, reuseCommandReads ? openingCache : null, ct, deleteId);

    private async Task<PortfolioSnapshot> ReadSnapshotAsync(string uid, OpeningCache? openings, CancellationToken ct,
        string? requiredTransaction = null)
    {
        var db = database();
        var user = UserDoc(db, uid);
        var book = await db.RunContendedAsync(tx => ReadBookAsync(tx, user, ct, openings: openings,
            requiredTransaction: requiredTransaction), cancellationToken: ct);
        try
        {
            return MapSnapshot(uid, book, openings);
        }
        catch (PortfolioConflictException)
        {
            openingCache.Suspend(book.State);
            throw;
        }
    }

    private PortfolioSnapshot MapSnapshot(string uid, Book book, OpeningCache? openings)
    {
        var assets = MapChecked(book, "assets", MapAsset);
        var transactions = book.Expanded ?? MapChecked(book, "transactions", MapTransaction);
        var targets = new Dictionary<string, double>(StringComparer.Ordinal);
        if (book.Profile.Exists && book.Profile.TryGetValue<Dictionary<string, object>>("classTargets", out var raw))
            foreach (var (key, value) in raw)
                if (TryToDouble(value, out var number)) targets[key] = number;

        var current = book.Current;
        var status = current ? "current" : !book.State.Exists ? "legacy" :
            !book.Summary.Exists && transactions.Count == 0 && assets.Count == 0 &&
            book.State.TryGetValue<bool>("reset", out var reset) && reset ? "empty" : "pending";
        var coverage = new PortfolioCoverage(book.Revision, current ? book.Revision : null,
            transactions.Count, assets.Count, 0, true, status)
        {
            TargetRevision = book.Profile.Exists && book.Profile.TryGetValue<long>("targetRevision", out var version) ? version : 0,
            LastProjectionAt = current ? book.Summary.UpdateTime?.ToDateTimeOffset() : null,
            ReadToken = book.Token,
            ImportEpoch = ImportEpoch(book),
            ResetEnabled = resetDays() is > 0 and <= 365 && status == "current" && CanBackUp(book),
            RestoreId = status == "empty" && !Source(book).Any() && book.State.TryGetValue<string>("restoreId", out var id) ? id : null
        };
        var result = new PortfolioSnapshot(uid, assets, transactions,
            MapChecked(book, "customProducts", MapCustomProduct),
            MapChecked(book, "priceAlerts", MapPriceAlert),
            MapChecked(book, "corporateEventOverrides", MapOverride), targets,
            DateTimeOffset.UtcNow.ToString("O"), current ? MapConsolidatedSummary(book.Summary, book.History) : null, coverage)
        {
            Fire = book.Profile.Exists && book.Profile.TryGetValue<Dictionary<string, object>>("fireTarget", out var goal)
                ? new(CompreiNoTopo.Domain.Services.FireReference.ReadGoal(goal), null) : null,
            PlanQuotes = book.Groups["planQuotes"].SelectMany(doc => MapPlanQuotes(doc, uid)).ToList()
        };
        if (openings != null && current &&
            CurrentSummary(uid, book.State, book.Summary, book.History) is { } header)
        {
            result.RequireComplete(uid).RequireCurrent(releases);
            openings.Remember(book, header);
        }
        return result;
    }

    // One document per plan ticker. The quote is decimal text, to keep the published places.
    internal static IEnumerable<PlanQuote> MapPlanQuotes(DocumentSnapshot doc, string uid) =>
        MapPlanQuotes(doc.Id, doc.ToDictionary(), uid);

    internal static List<PlanQuote> MapPlanQuotes(string id, IReadOnlyDictionary<string, object> data, string uid)
    {
        var result = new List<PlanQuote>();
        var valid = data.GetValueOrDefault("ownerId") is string owner && owner == uid &&
            data.GetValueOrDefault("ticker") is string ticker && ticker.Length > 0 &&
            ticker == ticker.Trim().ToUpperInvariant() && id == PlanQuoteId(ticker) &&
            data.GetValueOrDefault("quotes") is IDictionary<string, object> { Count: > 0 } quotes &&
            quotes.All(entry => DateOnly.TryParseExact(entry.Key, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var day) && entry.Value is string text &&
                decimal.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var quote) && quote > 0 &&
                Add(result, new(uid, ticker, day, quote)));
        return valid ? result : throw new PortfolioConflictException("planQuotes: documento inválido.");
        static bool Add(List<PlanQuote> list, PlanQuote quote) { list.Add(quote); return true; }
    }

    private const string PlanAction = ImportStatementUseCase.Action;
    private const string PlanArchives = "planMigrations";
    internal const int ArchiveLimit = 400_000;

    public async Task<PlanArchive?> ReadArchiveAsync(string uid, string operationId, CancellationToken ct)
    {
        if (!PortfolioAttempt.Valid(operationId)) return null;
        var doc = await UserDoc(database(), uid).Collection(PlanArchives).Document(operationId).GetSnapshotAsync(ct);
        if (!doc.Exists) return null;
        var data = doc.ToDictionary();
        if (data.GetValueOrDefault("ownerId") as string != uid || data.GetValueOrDefault("prefix") is not string { Length: > 0 } prefix ||
            data.GetValueOrDefault("rows") is not Dictionary<string, object> rows)
            throw new PortfolioConflictException("planMigrations: documento inválido.");
        var restored = new List<PortfolioTransaction>();
        foreach (var (id, row) in rows)
            restored.Add(row is Dictionary<string, object> fields && MapTransaction(id, fields, uid) is { } entry && entry.OwnerId == uid
                ? entry : throw new PortfolioConflictException("planMigrations: documento inválido."));
        return new(prefix, restored);
    }

    // Each ticker document is rewritten whole. A published quote never changes:
    // a different value for a stored month is a conflict, not a correction.
    private static void WritePlanQuotes(Transaction tx, Book book, IReadOnlyList<PlanQuote> quotes)
    {
        var owner = book.Profile.Id;
        var stored = book.Groups["planQuotes"].SelectMany(doc => MapPlanQuotes(doc, owner)).ToLookup(q => q.Ticker);
        foreach (var ticker in quotes.GroupBy(q => q.Ticker, StringComparer.Ordinal))
        {
            var merged = stored[ticker.Key].ToDictionary(q => q.Day, q => q.Quote);
            foreach (var quote in ticker)
                if (!merged.TryAdd(quote.Day, quote.Quote) && merged[quote.Day] != quote.Quote)
                    throw new PortfolioConflictException("Cota já registrada com outro valor.");
            tx.Set(book.Profile.Reference.Collection("planQuotes").Document(PlanQuoteId(ticker.Key)), new Dictionary<string, object>
            {
                ["ownerId"] = owner,
                ["ticker"] = ticker.Key,
                ["quotes"] = merged.ToDictionary(q => q.Key.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    q => (object)q.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ["updatedAt"] = FieldValue.ServerTimestamp
            });
        }
    }

    internal const string PlanQuotesFlag = "planQuotes";
    private static bool HasPlanQuotes(DocumentSnapshot state) =>
        state.Exists && state.TryGetValue<bool>(PlanQuotesFlag, out var present) && present;

    internal static string PlanQuoteId(string ticker) => PortfolioConsolidationEngine.SanitizeDocId(ticker);

    private static ImportProgress? DecodeImport(DocumentSnapshot doc, string uid)
    {
        if (!doc.Exists) return null;
        if (!doc.TryGetValue<string>("ownerId", out var owner) || owner != uid ||
            !doc.TryGetValue<string>("manifest", out var json) ||
            System.Text.Json.JsonSerializer.Deserialize<ImportProgress>(json) is not { } result ||
            result.Id != doc.Id || result.Version != 1 || result.Remaining < 0 ||
            result.Batches.LastOrDefault()?.Revision != result.Revision)
            throw new PortfolioConflictException("Manifesto de importação inválido.");
        return result;
    }

    public async Task<ImportProgress?> ReadImportAsync(string uid, string id, CancellationToken ct) =>
        DecodeImport(await UserDoc(database(), uid).Collection("imports").Document(id).GetSnapshotAsync(ct), uid);

    private async Task<T> PublishAsync<T>(PortfolioSnapshot basis, Func<Transaction, Book, long, T> write, CancellationToken ct, OperationReceipt? receipt = null, ImportPublication? publication = null)
    {
        var db = database();
        var user = UserDoc(db, basis.OwnerId);
        basis.RequireComplete(user.Id);
        return await db.RunContendedAsync(async tx =>
        {
            DocumentReference? operation = null;
            if (receipt != null)
            {
                if (publication != null || !PortfolioAttempt.Valid(receipt.OperationId) ||
                    receipt.Status != "confirmed" || string.IsNullOrWhiteSpace(receipt.Signature))
                    throw new PortfolioConflictException("Recibo de confirmação inválido.");
                operation = user.Collection("operations").Document(receipt.OperationId);
                var prior = await tx.GetSnapshotAsync(operation, ct);
                if (prior.Exists)
                    new PortfolioAttempt(receipt.OperationId, receipt.Action, receipt.Signature, null).Check(Decode(prior));
            }
            // Always audit every row inside the write transaction, including
            // unversioned updates and same-size replacements. Never use the cache here.
            var book = await ReadBookAsync(tx, user, ct);
            if (basis.Coverage!.Revision != book.Revision || basis.Coverage.ReadToken != book.Token)
                throw new PortfolioConflictException("Carteira alterada durante a leitura. Atualize antes de repetir.");
            var next = checked(book.Revision + 1);
            if (publication != null)
            {
                var manifest = publication.Progress;
                var reference = user.Collection("imports").Document(manifest.Id);
                var prior = DecodeImport(await tx.GetSnapshotAsync(reference, ct), user.Id);
                if ((prior?.Batches.Count ?? 0) != publication.ExpectedIndex || manifest.Revision != next ||
                    manifest.Version != 1 || manifest.Batches.Count != publication.ExpectedIndex + 1 ||
                    manifest.Batches[^1].Revision != next || manifest.Batches[^1].Index != publication.ExpectedIndex ||
                    prior != null && (prior.Revision != book.Revision || prior.Total != manifest.Total ||
                        !prior.Batches.SequenceEqual(manifest.Batches.Take(publication.ExpectedIndex))))
                    throw new PortfolioConflictException("Progresso alterado. Consulte a importação.");
                tx.Set(reference, new { ownerId = user.Id, manifest = System.Text.Json.JsonSerializer.Serialize(manifest) });
            }
            if (receipt != null)
            {
                if (receipt.Revision != next) throw new PortfolioConflictException("Revisão de recibo inválida.");
                tx.Create(operation!, Encode(user.Id, receipt));
            }
            return write(tx, book, next);
        }, cancellationToken: ct);
    }

    private static long ImportEpoch(Book book) => book.State.Exists &&
        book.State.TryGetValue<long>("importEpoch", out var epoch) ? epoch : 0;

    private void SetRevision(Transaction tx, Book book, long revision, int transactions, int assets, bool reset, string? restoreId = null, bool restoring = false,
        IReadOnlyList<PortfolioTransaction>? additions = null, string? deleteId = null,
        IReadOnlyCollection<string>? removals = null, bool planQuotes = false)
    {
        var fields = new Dictionary<string, object>
        {
            ["ownerId"] = book.Profile.Id,
            ["revision"] = revision,
            ["transactions"] = transactions,
            ["assets"] = assets,
            ["reset"] = reset,
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (book.State.Exists && book.State.ContainsField("ledgerLayout")) fields["ledgerLayout"] = 1;
        if (planQuotes || !reset && HasPlanQuotes(book.State)) fields[PlanQuotesFlag] = true;
        var epoch = ImportEpoch(book);
        if (restoreId != null)
        {
            fields["restoreId"] = restoreId;
            fields["previousImportEpoch"] = epoch;
            epoch = revision;
        }
        else if (book.State.Exists && book.State.TryGetValue<long>("previousImportEpoch", out var previous) &&
            book.State.TryGetValue<bool>("reset", out var wasReset) && wasReset && restoring)
            epoch = previous;
        fields["importEpoch"] = epoch;
        if (useLedgerPaging && !reset && transactions <= LedgerIndex.MaxRows &&
            EncodeLedgerDays(book, revision, transactions, additions, deleteId, removals) is { } ledger)
            fields["ledgerDaysV1"] = ledger;
        tx.Set(book.State.Reference, fields);
    }

    public Task PublishProjectionAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt? receipt, CancellationToken ct) =>
        CommitAsync(basis, [], null, assets, summary, ct, receipt);

    public Task CommitAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioTransaction> additions,
        string? deleteId, IReadOnlyList<PortfolioAsset> assets, PortfolioConsolidatedSummary summary, CancellationToken ct, OperationReceipt? receipt = null, ImportPublication? publication = null) =>
        CommitAsync(basis, additions, deleteId, null, assets, summary, ct, receipt, publication);

    public Task ReplaceAsync(PortfolioSnapshot basis, PlanLedgerChange change, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct) =>
        CommitAsync(basis, change.Additions, null, change, assets, summary, ct, receipt, null);

    public Task AmendAsync(PortfolioSnapshot basis, PortfolioTransaction amended, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct) =>
        CommitAsync(basis, [amended], null, null, assets, summary, ct, receipt, null, amend: true);

    // Only the fields the ledger knows are replaced. The creation date and any other field stay as they were stored.
    private static Dictionary<string, object> Amended(Dictionary<string, object> stored, PortfolioTransaction row, string uid)
    {
        var fields = ToFirestoreTransaction(row, uid);
        var merged = new Dictionary<string, object>(stored, StringComparer.Ordinal);
        foreach (var name in new[] { "ticker", "quantity", "unitPrice", "customProductId", "externalId", "eventFactor", "yieldCurve" })
            merged.Remove(name);
        foreach (var (name, value) in fields)
            if (name != "createdAt" || !stored.ContainsKey(name)) merged[name] = value;
        return merged;
    }

    private async Task CommitAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioTransaction> additions,
        string? deleteId, PlanLedgerChange? plan, IReadOnlyList<PortfolioAsset> assets, PortfolioConsolidatedSummary summary, CancellationToken ct, OperationReceipt? receipt, ImportPublication? publication, bool amend = false)
    {
        // An amendment takes the row out and puts it back under the same id.
        var removals = amend ? [additions[0].Id] : plan?.Removals ?? [];
        var committed = await PublishAsync(basis, (tx, book, revision) =>
        {
            var user = book.Profile.Reference;
            var ledger = user.Collection("transactions");
            var blocks = Layout(book.State);
            if (additions.Any(entry => entry.OwnerId != user.Id) || assets.Any(asset => asset.OwnerId != user.Id) ||
                deleteId != null && (additions.Count > 0 || !book.ContainsTransaction(deleteId)))
                throw new PortfolioConflictException("Lançamento ou posição incompatível com a carteira.");
            if (amend != (receipt?.Action == EditTransactionUseCase.Action) || amend && !book.ContainsTransaction(additions[0].Id))
                throw new PortfolioConflictException("Correção incompatível com a carteira.");
            if ((plan != null) != (receipt?.Action is PlanAction or ImportStatementUseCase.RevertAction) || plan != null && (
                plan.ArchivePrefix != null && (removals.Count == 0 || receipt!.Action != PlanAction) ||
                removals.Distinct(StringComparer.Ordinal).Count() != removals.Count ||
                removals.Any(id => !book.ContainsTransaction(id)) || additions.Any(row => book.ContainsTransaction(row.Id)) ||
                additions.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != additions.Count || additions.Count + plan.Quotes.Count == 0 ||
                plan.Quotes.Any(q => q.OwnerId != user.Id || q.Quote <= 0 || q.Ticker != q.Ticker.Trim().ToUpperInvariant() || q.Ticker.Length == 0)))
                throw new PortfolioConflictException("Troca de lançamentos do plano incompatível com a carteira.");
            if (receipt != null && (receipt.AssetCount != assets.Count || receipt.Action switch
            {
                EditTransactionUseCase.Action => receipt.TransactionId != additions[0].Id,
                "add" => additions.Count != 1 || receipt.TransactionId != additions[0].Id,
                "delete" => deleteId == null || receipt.TransactionId != deleteId,
                "valuation" => deleteId != null || additions.Count != 0 ||
                    !assets.Any(a => string.Equals(a.Ticker, receipt.TransactionId, StringComparison.OrdinalIgnoreCase) &&
                        basis.Assets.Any(old => old.Id == a.Id && (old.Pricing?.Version ?? 0) + 1 == a.Pricing?.Version)),
                "reconcile" => deleteId != null || additions.Count != 0 || receipt.TransactionId != "reconcile",
                "import" => deleteId != null || receipt.TransactionId != "import",
                PlanAction => string.IsNullOrWhiteSpace(receipt.TransactionId),
                ImportStatementUseCase.RevertAction => removals.Count == 0 || additions.Count == 0 || plan!.Quotes.Count != 0,
                _ => true
            }))
                throw new PortfolioConflictException("A alteração não corresponde ao recibo.");
            if (publication != null && (deleteId != null || publication.Progress.Batches[^1].Imported != additions.Count ||
                publication.Progress.Batches[^1].Assets != assets.Count))
                throw new PortfolioConflictException("A alteração não corresponde ao lote.");

            var restore = receipt?.Action == ImportStatementUseCase.RevertAction;
            if (amend)
            {
                var row = additions[0];
                if (blocks != null)
                {
                    var stored = DailyLedger.Unpack(book.Groups["transactions"].Single(d => blocks.Contains(d, row.Id))).Single(i => i.Id == row.Id);
                    DailyLedger.Replace(tx, ledger, book.Groups["transactions"], book.Expanded!, removals, additions,
                        entry => Amended(stored.Data, entry, user.Id));
                }
                else
                {
                    var stored = book.Groups["transactions"].Single(d => d.Id == row.Id);
                    tx.Set(stored.Reference, Amended(stored.ToDictionary(), row, user.Id));
                }
            }
            else if (removals.Count > 0)
            {
                if (blocks != null)
                    DailyLedger.Replace(tx, ledger, book.Groups["transactions"], book.Expanded!, removals, additions,
                        entry => restore ? ToStoredTransaction(entry, user.Id) : ToFirestoreTransaction(entry, user.Id));
                else
                {
                    foreach (var id in removals) tx.Delete(ledger.Document(id));
                    foreach (var entry in additions)
                        tx.Create(ledger.Document(entry.Id), restore ? ToStoredTransaction(entry, user.Id) : ToFirestoreTransaction(entry, user.Id));
                }
            }
            else if (blocks != null && additions.Count > 0)
                DailyLedger.Insert(tx, ledger, book.Groups["transactions"], book.Expanded!, additions);
            else
                foreach (var entry in additions)
                    tx.Create(ledger.Document(entry.Id), ToFirestoreTransaction(entry, user.Id));
            if (deleteId != null)
            {
                if (blocks != null) blocks.Delete(tx, book.Groups["transactions"], deleteId);
                else tx.Delete(book.Groups["transactions"].Single(d => d.Id == deleteId).Reference);
            }

            if (plan != null) WritePlanQuotes(tx, book, plan.Quotes);
            // The copy is written with the swap or not at all. It sits outside the audited book.
            if (plan?.ArchivePrefix is { } prefix)
            {
                var gone = removals.ToHashSet(StringComparer.Ordinal);
                var rows = (book.Expanded ?? MapChecked(book, "transactions", MapTransaction)).Where(t => gone.Contains(t.Id))
                    .Select(t => (t.Id, Data: ToStoredTransaction(t, user.Id))).ToList();
                // A reset keeps the copy as one row of its backup, which has a size limit.
                if (rows.Sum(row => (long)RowWeight(row.Data) + row.Id.Length) > ArchiveLimit)
                    throw new PortfolioConflictException("Cópia da migração acima do limite. Nada foi gravado.");
                tx.Create(user.Collection(PlanArchives).Document(receipt!.OperationId), new Dictionary<string, object>
                {
                    ["ownerId"] = user.Id,
                    ["prefix"] = prefix,
                    ["revision"] = revision,
                    ["rows"] = rows.ToDictionary(row => row.Id, row => (object)row.Data),
                    ["createdAt"] = FieldValue.ServerTimestamp
                });
            }

            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var asset in assets)
            {
                var id = PortfolioConsolidationEngine.SanitizeDocId(asset.Id);
                if (!keep.Add(id)) throw new PortfolioConflictException("Identificador de posição duplicado.");
                tx.Set(user.Collection("assets").Document(id), ToFirestoreAsset(asset, user.Id), SetOptions.MergeAll);
            }
            foreach (var doc in book.Groups["assets"])
                if (!keep.Contains(doc.Id)) tx.Delete(doc.Reference);

            var projection = ToFirestoreConsolidatedSummary(summary, user.Id);
            projection["dividendRelease"] = summary.DividendRelease ?? "";
            if (summary.Returns is { } report)
            {
                var packed = PackReturns(report);
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(projection).Length;
                if (bytes > 900000 || packed.Length > 900000)
                    throw new PortfolioConflictException("Histórico excede a capacidade da projeção. Nenhum dado foi publicado.");
                projection["separateReturns"] = true;
                var history = new Dictionary<string, object>
                {
                    ["ownerId"] = user.Id,
                    ["projectionRevision"] = revision,
                    ["returnsV1"] = packed
                };
                if (additions.Count == 0 && deleteId == null && basis.ConsolidatedSummary is { } prior)
                {
                    var old = prior.Returns?.Revision == report.Revision ? prior.PriorReturns : prior.Returns;
                    if (old != null && old.Through == report.Through)
                    {
                        var backup = PackReturns(old);
                        if (packed.Length + backup.Length <= 900000) history["previousReturnsV1"] = backup;
                    }
                }
                tx.Set(user.Collection("consolidated").Document("returns"), history);
            }
            else if (book.History != null) tx.Delete(book.History.Reference);
            // A publication replaces the daily series or removes it. An older one is never left behind.
            var days = summary.Returns?.DailyTwr?.Days ?? [];
            if (EncodeWealthDaily(user.Id, revision, days) is { } series) tx.Set(WealthDaily(user), series);
            else
            {
                if (HasWealthDaily(book.Summary)) tx.Delete(WealthDaily(user));
                if (days.Count > 0) projection["wealthDailyUnavailable"] = true;
            }
            projection["projectionRevision"] = revision;
            tx.Set(book.Summary.Reference, projection);
            SetRevision(tx, book, revision, book.TransactionCount + additions.Count - removals.Count -
                (deleteId == null ? 0 : 1), assets.Count, false, additions: additions, deleteId: deleteId,
                removals: removals, planQuotes: plan is { Quotes.Count: > 0 });
            return book;
        }, ct, receipt, publication);

        // The callback may run more than once. Only its successful result
        // can supply immutable snapshots for the next revision.
        if (reuseCommandReads && (deleteId == null || Layout(committed.State)?.ReuseAfterDelete != false) &&
            committed.Current && publication == null && additions.Count == 0 &&
            (receipt == null || receipt.Action is "reconcile" or "delete"))
            await RememberPublicationAsync(committed, deleteId, assets.Count, summary, ct);
    }

}
