using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using IvyPdf.Layout;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Rendering.Skia;

namespace IvyPdf.Mcp;

[McpServerToolType]
internal sealed class PdfTools(DocumentStore store)
{
    [McpServerTool(Name = "open_pdf", UseStructuredContent = true, ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Description("Open a local PDF under a configured --root. Returns a documentId, counts and warnings. Default: text/tokens only, no Layout, rendering or OCR. Documents are kept in memory until close_pdf or server exit.")]
    public Task<DocumentInfo> OpenPdf(
        [Description("Local .pdf path; relative paths use the first --root.")] string path,
        [Description("none (default), images, or pages. pages replaces text with offline OCR.")] string ocr = "none",
        [Description("Try offline recovery of damaged font mappings; default false.")] bool recoverGlyphs = false,
        [Description("Optional PDF password; not returned or logged.")] string? password = null,
        CancellationToken cancellationToken = default)
        => Guard(() => store.Open(path, ocr, recoverGlyphs, password, cancellationToken));

    [McpServerTool(Name = "close_pdf", UseStructuredContent = true, ReadOnly = true, OpenWorld = false)]
    [Description("Release an open document and its cached text/Layout. Does not change or delete the PDF.")]
    public Task<ClosedResult> ClosePdf(string documentId, CancellationToken cancellationToken = default)
        => Guard(() => store.Close(documentId, cancellationToken));

    [McpServerTool(Name = "get_text", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Get plain text without building Layout or running model inference. Includes page markers. Use nextOffset to continue truncated output. NUL placeholders are retained.")]
    public Task<TextResult> GetText(string documentId,
        [Description("Physical one-based pages; omitted/empty selects all pages.")] int[]? pages = null,
        int offset = 0, int maxCharacters = 20000, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            int[] selected = s.Pages(pages);
            string text = string.Join("\n\n", selected.Select(p => $"[Page {p}]\n{s.Text(p).Text}"));
            return Chunk(s.Id, selected, "text", text, offset, maxCharacters);
        }, cancellationToken));

    [McpServerTool(Name = "search", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Find literal text without Layout. Matches ignore case and allow whitespace differences, including line breaks. Returns exact match count, excerpts and source bounds; offset/limit paginate matches.")]
    public Task<ResultPage<SearchHit>> Search(string documentId, string query, int[]? pages = null,
        int offset = 0, int limit = 30, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            Window(offset, limit);
            if (string.IsNullOrWhiteSpace(query) || query.Length > 512) throw new ArgumentException("query must contain 1–512 characters.");
            var pattern = string.Join(@"\s+", Regex.Split(query.Trim(), @"\s+").Select(Regex.Escape));
            var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            var hits = new List<SearchHit>();
            int total = 0;
            foreach (int page in s.Pages(pages))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = s.Text(page);
                foreach (var match in regex.EnumerateMatches(text.Text))
                {
                    if (total >= offset && hits.Count < limit)
                    {
                        int matchStart = match.Index, matchEnd = match.Index + match.Length;
                        var tokens = text.Map.Items.Where(m => m.Position < matchEnd && m.Position + (m.Token.Text?.Length ?? 0) > matchStart).Select(m => m.Token);
                        int start = Math.Max(0, match.Index - 80);
                        string excerpt = text.Text.Substring(start, Math.Min(400, text.Text.Length - start));
                        hits.Add(new(page, match.Index, match.Length, excerpt, EvidenceOf(tokens)));
                    }
                    total++;
                }
            }
            return Page(s.Id, hits.ToArray(), total, offset);
        }, cancellationToken));

    [McpServerTool(Name = "get_structure", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Build/cache Layout and list blocks in page order, stopping at tables (no cell tree). Returns stable block IDs, types, bounds and text previews. type can be heading, table, paragraph, header, footer, unknown or keyvalue.")]
    public Task<ResultPage<BlockInfo>> GetStructure(string documentId, int[]? pages = null, string? type = null,
        int offset = 0, int limit = 50, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            Window(offset, limit);
            if (type != null && type != "heading" && !Enum.TryParse<BlockType>(type, true, out _)) throw new ArgumentException("Unknown block type.");
            var selected = s.Pages(pages).ToHashSet();
            var blocks = s.Structure().Pages.Where(p => selected.Contains(p.PageNumber))
                .SelectMany(p => p.Blocks.Select((b, i) => (Id: $"p{p.PageNumber}.b{i + 1}", Block: b)))
                .Where(x => type == null || type == "heading" && x.Block.Type is BlockType.Heading1 or BlockType.Heading2 or BlockType.Heading3
                    || x.Block.Type.ToString().Equals(type, StringComparison.OrdinalIgnoreCase)).ToArray();
            var items = blocks.Skip(offset).Take(limit).Select(x =>
            {
                string text = x.Block.ToText();
                return new BlockInfo(x.Id, x.Block.Type.ToString(), x.Block.Page, Bounds(x.Block.Bounds), Clip(text, 300), text.Length > 300, s.TableId(x.Block));
            }).ToArray();
            return Page(s.Id, items, blocks.Length, offset);
        }, cancellationToken));

    [McpServerTool(Name = "list_tables", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Build/cache Layout and list logical tables, joining detected continuation pages. Returns table IDs, page numbers, grid sizes and column headers. Optional text filters headers; never silently selects one matching table.")]
    public Task<ResultPage<TableInfo>> ListTables(string documentId, string? text = null, int[]? pages = null,
        int offset = 0, int limit = 30, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            Window(offset, limit);
            var selected = s.Pages(pages).ToHashSet();
            var tables = s.Tables().Select((t, i) => (Table: t, Id: $"t{i + 1}"))
                .Where(x => x.Table.Pages.Any(selected.Contains))
                .Where(x => string.IsNullOrEmpty(text) || Headers(x.Table).Any(h => h.Contains(text, StringComparison.OrdinalIgnoreCase))).ToArray();
            return Page(s.Id, tables.Skip(offset).Take(limit).Select(x => Describe(x.Id, x.Table)).ToArray(), tables.Length, offset);
        }, cancellationToken));

    [McpServerTool(Name = "extract_table", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Read a table grid with cell source locations. Row/column indexes are zero-based physical grid indexes, including headers. Rows and columns paginate independently; cell text is limited to 500 characters, with an explicit flag. lookup reads longer cell values.")]
    public Task<TableResult> ExtractTable(string documentId, string tableId, int rowOffset = 0, int maxRows = 20,
        int columnOffset = 0, int maxColumns = 12, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            Window(rowOffset, maxRows); Window(columnOffset, maxColumns, 32);
            var table = s.Table(tableId);
            var data = table.TableData ?? throw new McpException("Table was detected but no grid is available.");
            if (columnOffset > data.Columns.Count || rowOffset > data.Rows.Count) throw new ArgumentException("Offset exceeds the grid size.");
            var rows = new List<CellInfo[]>();
            int characters = 0;
            for (int r = rowOffset; r < data.Rows.Count && rows.Count < maxRows; r++)
            {
                var cells = data.Rows[r].Cells;
                var row = Enumerable.Range(columnOffset, Math.Min(maxColumns, Math.Max(0, data.Columns.Count - columnOffset)))
                    .Select(c => c < cells.Count ? Cell(cells[c], r, c, 500) : new CellInfo(r, c, "", false, [])).ToArray();
                int size = row.Sum(c => c.Text.Length);
                if (rows.Count > 0 && characters + size > 20000) break;
                rows.Add(row); characters += size;
            }
            int? nextRow = rowOffset + rows.Count < data.Rows.Count ? rowOffset + rows.Count : null;
            int? nextColumn = columnOffset + maxColumns < data.Columns.Count ? columnOffset + maxColumns : null;
            return new TableResult(Describe(tableId, table), rowOffset, columnOffset, rows.ToArray(), nextRow, nextColumn,
                nextRow != null || nextColumn != null || rows.SelectMany(r => r).Any(c => c.TextTruncated));
        }, cancellationToken));

    [McpServerTool(Name = "lookup", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Read one table cell by rowText/headerText or zero-based row/column indexes (including header rows). Row text uses Ivy's label normalization; headers contain the supplied text, ignoring case/whitespace. Returns candidates on ambiguous labels instead of guessing. Give exactly one row selector and one column selector.")]
    public Task<LookupResult> Lookup(string documentId, string tableId, string? rowText = null, string? headerText = null,
        int? row = null, int? column = null, int rowColumnToLookup = 0, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            if ((row == null) == (rowText == null) || (column == null) == (headerText == null)) throw new ArgumentException("Supply row OR rowText, and column OR headerText.");
            var table = s.Table(tableId);
            var data = table.TableData ?? throw new McpException("Table has no grid.");
            if (rowColumnToLookup < 0 || rowColumnToLookup >= data.Columns.Count || row < 0 || column < 0) throw new ArgumentException("Indexes must be within the grid.");
            if (rowText != null && string.IsNullOrWhiteSpace(rowText) || headerText != null && string.IsNullOrWhiteSpace(headerText)) throw new ArgumentException("Labels must contain text.");
            int[] rs = row.HasValue ? row.Value < data.Rows.Count ? [row.Value] : []
                : Enumerable.Range(Math.Clamp(data.FirstDataRowIndex, 0, data.Rows.Count), data.Rows.Count - Math.Clamp(data.FirstDataRowIndex, 0, data.Rows.Count))
                    .Where(r => rowColumnToLookup < data.Rows[r].Cells.Count && OverviewExtensions.NormalizeLabel(data.Rows[r].Cells[rowColumnToLookup].Text) == OverviewExtensions.NormalizeLabel(rowText)).ToArray();
            string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();
            int[] cs = column.HasValue ? column.Value < data.Columns.Count ? [column.Value] : []
                : Headers(table).Select((h, i) => (h, i)).Where(x => Normalize(x.h).Contains(Normalize(headerText!), StringComparison.OrdinalIgnoreCase)).Select(x => x.i).ToArray();
            if (rs.Length == 0 || cs.Length == 0) return new LookupResult("not_found", tableId, rs, cs, null);
            if (rs.Length > 1 || cs.Length > 1) return new LookupResult("ambiguous", tableId, rs, cs, null);
            var cells = data.Rows[rs[0]].Cells;
            return cs[0] >= cells.Count ? new LookupResult("not_found", tableId, rs, cs, null)
                : new LookupResult("found", tableId, rs, cs, Cell(cells[cs[0]], rs[0], cs[0], 20000));
        }, cancellationToken));

    [McpServerTool(Name = "get_markdown", UseStructuredContent = true, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Build/cache Layout and export Markdown for selected physical pages, or all pages. Use get_text for faster plain text. nextOffset continues long output; slicing can split Markdown tables, so concatenate chunks before rendering.")]
    public Task<TextResult> GetMarkdown(string documentId, int[]? pages = null, int offset = 0, int maxCharacters = 20000,
        CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            int[] selected = s.Pages(pages);
            string markdown = s.Structure().ToMarkdown(selected);
            return Chunk(s.Id, selected, "markdown", markdown, offset, maxCharacters);
        }, cancellationToken));

    [McpServerTool(Name = "render_region", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Render the original PDF page or a rectangle, without building Layout. Returns PNG image content and JSON metadata. Coordinates are PDF points from top-left. Supply all four bounds or none. scale is pixels per point, 0.25–3; image size is bounded.")]
    public Task<CallToolResult> RenderRegion(string documentId, int page, float? left = null, float? top = null,
        float? right = null, float? bottom = null, float scale = 1.5f, CancellationToken cancellationToken = default)
        => Guard(() => store.Use(documentId, s =>
        {
            s.Pages([page]);
            if (!float.IsFinite(scale) || scale < .25f || scale > 3) throw new ArgumentException("scale must be 0.25–3 pixels per point.");
            int supplied = new[] { left, top, right, bottom }.Count(v => v.HasValue);
            if (supplied is not (0 or 4)) throw new ArgumentException("Supply all four rectangle bounds, or none.");
            var bounds = new Box(left ?? 0, top ?? 0, right ?? (float)s.Document.PageSizesX[page - 1], bottom ?? (float)s.Document.PageSizesY[page - 1]);
            if (new[] { bounds.Left, bounds.Top, bounds.Right, bounds.Bottom }.Any(v => !float.IsFinite(v))
                || bounds.Left < 0 || bounds.Top < 0 || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top
                || bounds.Right > s.Document.PageSizesX[page - 1] || bounds.Bottom > s.Document.PageSizesY[page - 1])
                throw new ArgumentException("Rectangle must be inside the page.");
            int width = checked((int)Math.Ceiling((bounds.Right - bounds.Left) * scale));
            int height = checked((int)Math.Ceiling((bounds.Bottom - bounds.Top) * scale));
            if (width > 6000 || height > 6000 || (long)width * height > 16000000) throw new ArgumentException("Image is too large. Reduce scale or crop the page.");
            byte[] png = PdfParser.RenderDispatcher.Invoke(() =>
            {
                using var pdf = PdfDocument.Open(s.Bytes, new ParsingOptions { Password = s.Password ?? "", UseLenientParsing = true, SkipMissingFonts = true, FilterProvider = SkiaRenderingFilterProvider.Instance });
                pdf.AddSkiaPageFactory();
                using var picture = pdf.GetPageAsSKPicture(page);
                using var bitmap = new SKBitmap(width, height);
                using (var canvas = new SKCanvas(bitmap))
                {
                    canvas.Clear(SKColors.White);
                    canvas.Scale(scale); canvas.Translate(-bounds.Left, -bounds.Top);
                    canvas.DrawPicture(picture);
                }
                using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                return data.ToArray();
            });
            var metadata = new { documentId = s.Id, sha256 = s.Hash, page, bounds, width, height, mimeType = "image/png" };
            var json = JsonSerializer.SerializeToElement(metadata, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new CallToolResult { StructuredContent = json, Content = [new TextContentBlock { Text = json.GetRawText() }, ImageContentBlock.FromBytes(png, "image/png")] };
        }, cancellationToken));

    internal static TextResult Chunk(string id, int[] pages, string format, string text, int offset, int max)
    {
        if (offset < 0 || offset > text.Length || max < 1 || max > 100000) throw new ArgumentException("offset must be within text; maxCharacters must be 1–100000.");
        if (offset > 0 && offset < text.Length && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1])) throw new ArgumentException("Use the returned nextOffset to avoid splitting a Unicode character.");
        int length = Math.Min(max, text.Length - offset);
        if (length > 0 && offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1])) length--;
        if (length == 0 && offset < text.Length) throw new ArgumentException("maxCharacters is too small for this Unicode character.");
        int? next = offset + length < text.Length ? offset + length : null;
        return new(id, pages, format, text.Substring(offset, length), offset, text.Length, next, next != null);
    }

    private static void Window(int offset, int limit, int max = 100)
    { if (offset < 0 || limit < 1 || limit > max) throw new ArgumentException($"offset must be nonnegative; limit must be 1–{max}."); }
    private static ResultPage<T> Page<T>(string id, T[] items, int total, int offset)
        => new(id, items, offset, total, offset + items.Length < total ? offset + items.Length : null, offset + items.Length < total);
    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    private static Box Bounds((float Left, float Top, float Right, float Bottom) b) => new(b.Left, b.Top, b.Right, b.Bottom);
    private static Evidence[] EvidenceOf(IEnumerable<Token> tokens) => tokens.Distinct().GroupBy(t => t.Page).Select(g =>
        new Evidence(g.Key, new(g.Min(t => t.X), g.Min(t => t.Y), g.Max(t => t.X + t.Width), g.Max(t => t.Y + t.Height)), g.Select(t => t.Index).Distinct().ToArray())).ToArray();
    private static string[] Headers(TableBlock table) => Enumerable.Range(0, table.TableData?.Columns.Count ?? 0).Select(table.ColumnHeader).ToArray();
    private static TableInfo Describe(string id, TableBlock t) => new(id, t.Pages.ToArray(), t.TableData?.Rows.Count ?? 0, t.TableData?.Columns.Count ?? 0,
        Headers(t), new(t.Page, Bounds(t.Bounds), []));
    private static CellInfo Cell(TableCell cell, int row, int column, int max)
        => new(row, column, Clip(cell.Text, max), cell.Text.Length > max, EvidenceOf(cell.Tokens));
    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or ParserException or RegexMatchTimeoutException)
        { throw new McpException(Clip(error.Message, 2000)); }
    }
}
