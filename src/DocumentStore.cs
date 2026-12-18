using System.Collections.Concurrent;
using System.Security.Cryptography;
using IvyPdf.Layout;
using ModelContextProtocol;

namespace IvyPdf.Mcp;

internal sealed class DocumentStore(ServerSettings settings) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, PdfSession> documents = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim opening = new(1, 1);
    private bool disposed;

    internal async Task<DocumentInfo> Open(string path, string ocr, bool recoverGlyphs, string? password, CancellationToken ct)
    {
        if (ocr is not ("none" or "images" or "pages")) throw new ArgumentException("ocr must be none, images or pages.");
        string full = settings.PdfPath(path);
        await opening.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (documents.Count >= settings.MaxDocuments) throw new McpException("Close an existing document before opening another.");
            await using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > settings.MaxFileBytes) throw new ArgumentException("PDF exceeds --max-file-mb.");
            var bytes = new byte[checked((int)file.Length)];
            await file.ReadExactlyAsync(bytes, ct);
            var options = new PdfReadOptions
            {
                RenderPdf = false, ReadImages = ocr == "images", OCR = ocr != "none",
                OcrSource = ocr == "pages" ? OcrSource.Pages : OcrSource.Images,
                AutomaticGlyphRecovery = recoverGlyphs, Password = password
            };
            var doc = await Task.Run(() => IvyDocumentReader.ReadPdf(bytes, options), ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (doc.PageSizesY.Length > 2000) throw new ArgumentException("This server accepts at most 2000 pages per document.");
                var session = new PdfSession(bytes, doc, Path.GetFileName(full), password, settings.ModelDirectory);
                documents[session.Id] = session;
                return session.Info();
            }
            catch { doc.Dispose(); throw; }
        }
        finally { opening.Release(); }
    }

    internal async Task<T> Use<T>(string id, Func<PdfSession, T> action, CancellationToken ct)
    {
        if (!documents.TryGetValue(id, out var session)) throw new McpException("Unknown or closed documentId. Call open_pdf first.");
        await session.Gate.WaitAsync(ct);
        try
        {
            if (session.Closed) throw new McpException("Document is closed.");
            ct.ThrowIfCancellationRequested();
            // Keep the gate until the synchronous parser operation finishes, even on cancellation.
            var value = await Task.Run(() => action(session));
            ct.ThrowIfCancellationRequested();
            return value;
        }
        finally { session.Gate.Release(); }
    }

    internal async Task<ClosedResult> Close(string id, CancellationToken ct)
    {
        if (!documents.TryGetValue(id, out var session)) return new(id, false);
        await session.Gate.WaitAsync(ct);
        try
        {
            if (!documents.TryRemove(id, out _)) return new(id, false);
            session.Closed = true;
            session.Document.Dispose();
            return new(id, true);
        }
        finally { session.Gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await opening.WaitAsync();
        try
        {
            disposed = true;
            foreach (string id in documents.Keys) await Close(id, CancellationToken.None);
        }
        finally { opening.Release(); }
    }
}

internal sealed class PdfSession(byte[] bytes, IvyDocument document, string name, string? password, string models)
{
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal string Hash { get; } = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal byte[] Bytes { get; } = bytes;
    internal IvyDocument Document { get; } = document;
    internal string? Password { get; } = password;
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal bool Closed { get; set; }
    internal bool LayoutBuilt => structure != null;
    private PdfParser? parser;
    private Document? structure;
    private readonly Dictionary<int, PageText> text = [];
    private TableBlock[]? tables;
    internal PdfParser Parser => parser ??= new PdfParser(Document) { TrackParsingHistory = false };
    internal int PageCount => Document.PageSizesY.Length;

    internal DocumentInfo Info()
    {
        int missing = Document.Tokens.Sum(t => (t.Text ?? "").Count(c => c == '\0'));
        var warnings = new List<string>();
        if (!Document.Tokens.Any(t => !string.IsNullOrWhiteSpace(t.Text))) warnings.Add("No text found. Reopen with ocr=pages for scanned or outlined text.");
        if (missing != 0) warnings.Add($"{missing} unresolved NUL placeholders remain; glyph recovery is opt-in.");
        if (Document.GlyphRecoveryReport?.Failure is string failure) warnings.Add(failure);
        return new(Id, name, Hash, PageCount, Document.Tokens.Count, LayoutBuilt, missing, warnings.ToArray());
    }

    internal int[] Pages(int[]? pages)
    {
        var selected = pages is null || pages.Length == 0 ? Enumerable.Range(1, PageCount).ToArray() : pages.Distinct().Order().ToArray();
        if (selected.Any(p => p < 1 || p > PageCount)) throw new ArgumentException($"Page numbers must be between 1 and {PageCount}.");
        return selected;
    }

    internal PageText Text(int page)
    {
        if (text.TryGetValue(page, out var existing)) return existing;
        var tokens = Document.Tokens.Where(t => t.Page == page).ToList();
        if (tokens.Count == 0) return text[page] = new("", new TextTokenMap { Items = [] });
        // This view owns no page assets and does not alter token flags, indexes or the live parser cursor.
        var view = new PdfParser(new IvyDocument { Tokens = tokens }) { TrackParsingHistory = false };
        string value = view.ExtractText(TextPosition.GeometricCompact, true, true, 3, out TextTokenMap map);
        return text[page] = new(value, map);
    }

    internal Document Structure()
    {
        if (structure != null) return structure;
        if (!Document.Tokens.Any(t => !string.IsNullOrWhiteSpace(t.Text))) throw new McpException("No text to analyze. Reopen with ocr=pages if appropriate.");
        return structure = Parser.BuildLayout(new LayoutOptions { RequireModels = true, ModelDirectory = models });
    }

    internal TableBlock[] Tables() { Structure(); return tables ??= Parser.Tables().ToArray(); }
    internal TableBlock Table(string id)
    {
        var all = Tables();
        if (!id.StartsWith('t') || !int.TryParse(id.AsSpan(1), out int index) || index < 1 || index > all.Length)
            throw new ArgumentException("Unknown tableId. Use list_tables first.");
        return all[index - 1];
    }
    internal string? TableId(Block block)
    {
        if (block is not TableBlock part) return null;
        int index = Array.FindIndex(Tables(), t => ReferenceEquals(t, part) || t.TableData != null && ReferenceEquals(t.TableData, part.TableData));
        return index < 0 ? null : $"t{index + 1}";
    }
}

internal sealed record PageText(string Text, TextTokenMap Map);
