using CompreiNoTopo.Application.UseCases.Portfolio;
using UglyToad.PdfPig;

namespace CompreiNoTopo.Infrastructure.Statements;

// Extracts words and positions only. The file is read from the request stream
// and is neither stored nor logged.
public sealed class PdfStatementReader : IStatementReader
{
    public IReadOnlyList<StatementWord> Words(Stream pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.GetPages().SelectMany(page => page.GetWords().Select(w =>
            new StatementWord(page.Number, w.BoundingBox.Left, w.BoundingBox.Right, w.BoundingBox.Bottom, w.Text))).ToList();
    }
}
