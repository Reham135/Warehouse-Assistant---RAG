using WarehouseAssistant.Application.Ingestion;

namespace WarehouseAssistant.Tests;

public sealed class DocumentLoaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loader-test").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Loads_markdown_recursively_with_normalised_relative_paths_in_stable_order()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.WriteAllText(Path.Combine(_dir, "b.md"), "b");
        File.WriteAllText(Path.Combine(_dir, "a.md"), "a");
        File.WriteAllText(Path.Combine(_dir, "sub", "c.md"), "c");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "ignored");

        var docs = DocumentLoader.Load(_dir);

        Assert.Equal(["a.md", "b.md", "sub/c.md"], docs.Select(d => d.Path));
        Assert.Equal("c", docs[2].Content);
    }

    [Fact]
    public void Missing_folder_throws() =>
        Assert.Throws<DirectoryNotFoundException>(() => DocumentLoader.Load(Path.Combine(_dir, "nope")));
}
