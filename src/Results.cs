namespace IvyPdf.Mcp;

public sealed record Box(float Left, float Top, float Right, float Bottom);
public sealed record Evidence(int Page, Box Bounds, int[] TokenIndexes);
public sealed record DocumentInfo(string DocumentId, string Name, string Sha256, int PageCount, int TokenCount,
    bool LayoutBuilt, int UnresolvedNuls, string[] Warnings, string Coordinates = "PDF points, origin top-left; pages one-based; indexes zero-based");
public sealed record TextResult(string DocumentId, int[] Pages, string Format, string Text, int Offset,
    int TotalCharacters, int? NextOffset, bool Truncated);
public sealed record ResultPage<T>(string DocumentId, T[] Items, int Offset, int Total, int? NextOffset, bool Truncated);
public sealed record SearchHit(int Page, int Start, int Length, string Text, Evidence[] Sources);
public sealed record BlockInfo(string BlockId, string Type, int Page, Box Bounds, string Text, bool TextTruncated, string? TableId);
public sealed record TableInfo(string TableId, int[] Pages, int Rows, int Columns, string[] Headers, Evidence Source);
public sealed record CellInfo(int Row, int Column, string Text, bool TextTruncated, Evidence[] Sources);
public sealed record TableResult(TableInfo Table, int RowOffset, int ColumnOffset, CellInfo[][] Rows,
    int? NextRowOffset, int? NextColumnOffset, bool Truncated);
public sealed record LookupResult(string Status, string TableId, int[] MatchingRows, int[] MatchingColumns, CellInfo? Cell);
public sealed record ClosedResult(string DocumentId, bool Closed);
