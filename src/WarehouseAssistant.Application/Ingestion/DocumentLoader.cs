namespace WarehouseAssistant.Application.Ingestion;

/// <param name="Path">Relative to the documents root, forward slashes. Also the stable identity used for chunk ids.</param>
public sealed record SourceDocument(string Path, string Content);

public static class DocumentLoader
{
    public static IReadOnlyList<SourceDocument> Load(string folder)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"Documents folder not found: {folder}");

        return Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories)
            .Select(f => new SourceDocument(
                System.IO.Path.GetRelativePath(folder, f).Replace('\\', '/'),
                File.ReadAllText(f)))
            .OrderBy(d => d.Path, StringComparer.Ordinal)
            .ToList();
    }
}
