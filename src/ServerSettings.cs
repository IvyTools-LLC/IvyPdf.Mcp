namespace IvyPdf.Mcp;

internal sealed record ServerSettings(string[] Roots, int MaxDocuments, long MaxFileBytes, string ModelDirectory)
{
    internal static ServerSettings Parse(string[] args)
    {
        var roots = new List<string>();
        int count = 4, megabytes = 64;
        string models = Path.Combine(AppContext.BaseDirectory, "layout-models");
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            if (++i == args.Length) throw new ArgumentException($"{option} needs a value. Use --help.");
            switch (option)
            {
                case "--root": roots.Add(Path.GetFullPath(args[i])); break;
                case "--max-documents": count = Number(args[i], 1, 32, option); break;
                case "--max-file-mb": megabytes = Number(args[i], 1, 256, option); break;
                case "--models": models = Path.GetFullPath(args[i]); break;
                default: throw new ArgumentException($"Unknown option {option}. Use --help.");
            }
        }
        if (roots.Count == 0) roots.Add(Directory.GetCurrentDirectory());
        if (roots.Any(root => !Directory.Exists(root))) throw new ArgumentException("Every --root must be an existing directory.");
        return new(roots.Distinct().ToArray(), count, megabytes * 1024L * 1024, models);
    }

    internal static int Number(string value, int min, int max, string name)
        => int.TryParse(value, out int n) && n >= min && n <= max ? n
            : throw new ArgumentException($"{name} must be between {min} and {max}.");

    internal string PdfPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A local PDF path is required.");
        string full = Path.GetFullPath(path, Roots[0]);
        if (!Roots.Any(root => Contains(root, full))) throw new ArgumentException("The PDF is outside the configured --root directories.");
        if (!Path.GetExtension(full).Equals(".pdf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Open a .pdf file.");
        // Reject reparse points along the path so an allowed directory cannot redirect outside it.
        for (FileSystemInfo? part = new FileInfo(full); part != null; part = part is FileInfo f ? f.Directory : ((DirectoryInfo)part).Parent)
            if (part.Exists && (part.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Use a PDF path without symbolic links or directory junctions.");
        return full;
    }

    private static bool Contains(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }
}
