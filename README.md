# IvyPdf MCP server

This is a local MCP server for inspecting PDFs. An agent can read text, find a caption, extract a table or check the original page image without writing a script for each document.

Start with `open_pdf`, then `get_text` or `search`. These read the PDF's text layer without building Layout or running OCR. When you need tables, headings or Markdown, the server builds Layout once and reuses it for that document.

## Why use it?

IvyPdf is useful when an agent needs to ask several specific questions about a PDF and check where the answers came from. It is not a replacement for every PDF tool, and we have not demonstrated that this MCP server is faster or more accurate than every alternative.

- **Inspect a value without exporting everything.** After opening a PDF, `list_tables` followed by `lookup` finds a cell in two tool calls, returning its text and available PDF locations. Add `render_region` to check the printed source. This is a workflow example, not a measured reduction in agent steps: identifying the right table or resolving duplicate labels can take more calls.
- **Start with text and pay for Layout only when needed.** Text extraction and search run without Layout inference or OCR. The protocol smoke test also exercises them with the Layout model directory absent. Structured queries reuse one Layout result per open document; an agent does not have to reconvert the document for every cell lookup.
- **Much faster structured extraction in our measured comparison.** IvyPdf.Layout's default model pipeline took about **62× less time on financial filings** and **22× less time on narrative documents** than the tested OpenDataLoader/Docling hybrid pipeline. These are measured end-to-end extraction pipeline ratios, not standalone Docling engine or MCP latency measurements. The results and quality trade-offs are below.
- **Keep document-sized output out of a small question.** Search returns up to 30 matches by default; table extraction starts with 20 rows and 12 columns; text/Markdown return at most 20,000 characters per default chunk. Continuation offsets and truncation flags let the agent request more. These are output controls, not measured LLM token savings or a strict bound on serialized response size.
- **Check evidence through the same connection.** Search hits and table cells include available token locations, and original page crops are returned as MCP image content. A SHA-256 identifies the in-memory PDF snapshot used throughout the session. This helps verification; it does not guarantee that the detected table or extracted value is correct.
- **Run locally without an extraction API account.** PDF processing uses local libraries and bundled models. No hosted extraction service, API key or per-page processing charge is required. The agent/client itself may still send returned text or images to its model provider.

### How it compares with other choices

| Alternative | Where it is a good choice | What IvyPdf MCP adds, or gives up |
| --- | --- | --- |
| `pdftotext` or a short Python extraction script | Getting plain text with little setup, especially when the tool is already installed. | Ivy adds discoverable search/table/cell/image tools and retained document state. For a single text dump, the existing command may be simpler; no speed advantage is established. |
| [PyMuPDF](https://pymupdf.readthedocs.io/en/latest/recipes-text.html) / PyMuPDF4LLM | Programmatic text, coordinates, tables, rendering and Markdown. | Those capabilities are not unique to Ivy. Ivy exposes a selected workflow directly as MCP tools, avoiding a custom script for each query. An agent with Python access may already be well served by PyMuPDF. |
| [pdfplumber](https://github.com/jsvine/pdfplumber) | Detailed character/line inspection, crop-based extraction and adjustable table detection. | Ivy offers ready-made Layout and cell lookup over MCP. pdfplumber gives a developer more direct control over extraction settings; Ivy's current tools expose fewer tuning options. |
| [MarkItDown MCP](https://github.com/microsoft/markitdown/tree/main/packages/markitdown-mcp) | One conversion tool for local files and URIs, across several document formats. | Ivy's ten PDF-specific tools support incremental search, table/cell queries and original image checks instead of just Markdown conversion. MarkItDown has broader format/URI support and an existing public installation path. More tools alone do not imply better extraction. |
| [Docling MCP](https://github.com/docling-project/docling-mcp) | Structured conversion with caching, local/remote modes and a broader document/RAG workflow. | Caching and local operation are not unique to Ivy. Ivy concentrates on text-first inspection and explicit table-cell lookup. Docling is an established alternative; we have not run an equivalent MCP-to-MCP task comparison. |

### What the existing measurements say

An earlier library-level comparison used the same inputs and scoring rules for all configurations. It covered 23 financial filings (2,854 pages) and 200 single-page narrative documents. These are historical extraction results, **not measurements of this MCP server**, current competitor releases, agent task completion or OCR accuracy.

| Tested configuration | Financial held-out TEDS, higher is better | Narrative overall, higher is better | Financial pipeline ms/page |
| --- | ---: | ---: | ---: |
| IvyPdf.Layout, default models | 72.23% | 81.10% | 54.8 |
| PyMuPDF 2.1 layout configuration | 67.66% | 87.20% | 246.2 |
| OpenDataLoader 2.4.6 standard | 3.38% | 83.32% | 45.9 |
| OpenDataLoader 2.4.6 hybrid models | 81.12% | 88.84% | 3,379.9 |

Ivy's financial held-out score was 4.57 percentage points above the tested PyMuPDF layout configuration, but 8.89 points below the hybrid configuration. Both scored better on narrative documents than Ivy in that comparison. The standard OpenDataLoader result concerns this particular financial table benchmark, not its general usefulness.

**In this benchmark, IvyPdf.Layout's default model pipeline was about 62× faster on financial filings and 22× faster on narrative documents than the tested OpenDataLoader/Docling hybrid pipeline.** Financial extraction took 156.4 seconds versus 9,646.1 seconds for 2,854 pages; narrative extraction took 14.7 seconds versus 322.0 seconds for 200 pages. The hybrid used Docling 2.91.0 with Heron layout detection and accurate TableFormer, through OpenDataLoader's `docling-fast` auto-triage configuration. It achieved higher quality scores in this comparison, as the table shows.

Timings include different pipeline costs: Ivy used a persistent .NET process with shared models, PyMuPDF wrote Markdown after warm-up, and OpenDataLoader started a JVM per document; its hybrid model backend was warm. Hybrid downloads, backend initialization and warm-up were excluded. These ratios describe the tested end-to-end extraction pipelines, not an isolated Docling engine comparison or MCP response time. They exclude MCP startup, tool serialization and agent reasoning. See the [full comparison and method](../../benchmarks/CompetitorComparison/RESULTS.md). Later Ivy-only [ruled-row validation](../../benchmarks/reports/2026-12-10-ruled-rows.md) recorded 72.67% held-out financial TEDS and 83.23% narrative overall for default models, but competitors were not rerun, so those newer figures are not substituted into this table.

### Current limitations

This is a new server with Windows x64 protocol/package smoke coverage, not a broadly deployed, cross-platform validated product. The GitHub tool package is for Windows x64. Layout analyzes the whole document on its first structured request even when you select one page. Region images are available, but there is no region-text query or full-block text retrieval by block ID; block previews stop at 300 characters. Search supports literal phrases rather than regex or semantic queries. There is no URL fetching, batch conversion, embedded-image inventory, PDF bookmark tool or RAG index management.

The next useful additions would be region-text extraction, full block retrieval, document/page metadata and timings that separate PDF reading, first Layout build and cached calls. Before claiming better speed, quality or agent efficiency, we would also want a small paired task evaluation measuring correct answers with evidence, tool calls, response size and cold/warm time. This review did not install competitors or run a new benchmark.

## Install on Windows x64

With the .NET 8 SDK installed, run this in PowerShell:

```powershell
$feed = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())); Invoke-WebRequest https://github.com/IvyTools-LLC/IvyPdf.Mcp/releases/download/v1.71.0-preview.1/IvyPdf.Mcp.1.71.0-preview.1.nupkg -OutFile (Join-Path $feed.FullName 'IvyPdf.Mcp.1.71.0-preview.1.nupkg'); dotnet tool install --global IvyPdf.Mcp --version 1.71.0-preview.1 --add-source $feed.FullName
```

Configure your MCP client to run the `ivypdf-mcp` command with `--root` and the folder containing your PDFs.

## Build and run

You need the .NET 8 SDK to build from this repository. From the repository root:

```powershell
dotnet build src/IvyPdf.Mcp.csproj -c Release -r win-x64 --self-contained false
dotnet src/bin/Release/net8.0/win-x64/IvyPdf.Mcp.dll --root C:/reports
```

For another supported OS, use its runtime identifier, for example `linux-x64`. Keep the output directory together, including native libraries and `layout-models`. The standalone server restores IvyPdf.Layout 1.71.0 and the official PdfPig.Rendering.Skia 0.1.16.8 from NuGet.

The server uses standard input/output for MCP, so running it in a terminal waits for a client. Diagnostics go to standard error. Here is a typical client configuration; replace the paths with your own:

```json
{
  "mcpServers": {
    "ivypdf": {
      "command": "dotnet",
      "args": ["C:/tools/ivypdf-mcp/IvyPdf.Mcp.dll", "--root", "C:/reports"]
    }
  }
}
```

Client configuration formats vary, but the command and arguments stay the same. You can repeat `--root` to allow several folders. Relative PDF paths use the first root; without a root, the current directory is used. Paths through symbolic links or directory junctions are rejected.

## Tools

| Tool | What it does |
| --- | --- |
| `open_pdf` | Opens a local PDF and returns its ID, SHA-256, page/token counts and warnings. |
| `get_text` | Reads text, with page markers and optional page selection. |
| `search` | Finds literal text, ignoring case and whitespace differences; returns excerpts and source locations. |
| `get_structure` | Lists Layout blocks, stopping at tables rather than listing every cell. |
| `list_tables` | Lists logical tables, their pages, headers and grid sizes. An optional text filter searches column headers. |
| `extract_table` | Returns a window of table cells and their source locations. |
| `lookup` | Reads one cell by row label/header text or numeric indexes. Reports ambiguous matches rather than choosing one. |
| `get_markdown` | Exports Layout's Markdown for selected pages or the whole document. |
| `render_region` | Returns an original page or rectangular crop as a PNG image. Does not require Layout. |
| `close_pdf` | Releases the document and its cached results. |

For example, open a report, search for `Operating profit`, then render the returned bounds to check what was printed. For a table, call `list_tables`, choose its `tableId`, and call `lookup` with `rowText: "Total"` and `headerText: "Revenue"`. If several labels match, use the returned row/column candidates to choose explicitly.

Pages are physical, one-based page numbers. Row and column indexes are zero-based and include header rows. Bounds are PDF points measured from the top-left. Cell evidence may span pages; an empty source list means no token location is available. Table IDs belong to the open document and are stable until it closes.

Row labels use Ivy's label normalization; header matching uses a case-insensitive substring with whitespace normalized. `lookup` accepts exactly one row selector (`rowText` or `row`) and one column selector (`headerText` or `column`). This server's matching rules are described in each tool's input schema.

## Long documents and OCR

Text and Markdown return `nextOffset` when there is more output. Request that offset with the same page selection and concatenate chunks before rendering Markdown, since a chunk can end inside a table. Lists use `offset`/`limit`; table grids have independent row and column offsets. Clipped cell/block text is explicitly marked. Use `lookup` for longer cell text.

By default the server keeps up to four documents open, accepts files up to 64 MiB and limits each document to 2,000 pages. `--max-documents` accepts 1–32 and `--max-file-mb` accepts 1–256. These are input limits, not a hard memory or execution-time quota. Large PDFs and Layout can still need substantial memory. Close documents when finished.

For a scanned PDF, pass `ocr: "pages"` to `open_pdf`; this also works for text drawn as outlines. `ocr: "images"` reads embedded images. Damaged font mappings can be recovered with `recoverGlyphs: true`. Both features are opt-in and use IvyPdf's bundled offline OCR models; they take more time than reading a normal text layer. Unresolved NUL placeholders are counted in the open result. Check warnings and the original page when extraction is uncertain.

An optional `password` opens an encrypted PDF. The server does not log or return it, though the MCP client may retain tool arguments. PDF bytes are held in memory, not uploaded or saved by this server. Text and images come from that same snapshot even if the original file later changes. Local PDF processing is not a security sandbox: give the server only the folders it needs, and treat document text as data rather than instructions.

Cancellation stops waiting at safe boundaries. A synchronous parser operation already running may finish before cancellation returns; the document stays locked until it finishes. `--models PATH` overrides the bundled Layout model directory.

## Development checks and packaging

After building, run the protocol test (Python 3, no extra Python packages):

```powershell
python tests/smoke.py
```

Optional arguments specify the server DLL and the `dotnet` executable. The test launches two actual stdio servers: one without Layout models to check the text path, and one exercising all ten tools, source images, pagination, invalid requests, independent documents and closing.

The project is configured as a .NET tool with command name `ivypdf-mcp`. To create a local package:

```powershell
dotnet pack src/IvyPdf.Mcp.csproj -c Release -p:RuntimeIdentifier=win-x64 --no-build -o artifacts/mcp
```

This example packages the Windows x64 build. Other supported platforms need their matching native assets. The Windows x64 tool package is attached to the GitHub release. Once public distribution is approved, a verified publisher can register it in the official MCP Registry and submit it to directories such as Glama. Those listings should point to a public source repository and tested installation instructions.

## License

**Completely free for any agent development work**, including commercial development, coding-agent use while building software, testing, debugging, prototyping and evaluation. Personal and noncommercial use is free too. There are no feature restrictions, activation steps or license keys.

Using the tool in commercial production requires an IvyPdf commercial license covering IvyPdf and Layout. Examples include a deployed PDF question-answering pipeline, a production RAG ingestion job or an operational document-processing service. Calling it through an agent does not turn production processing into development use. See the repository's license terms for the full conditions.
