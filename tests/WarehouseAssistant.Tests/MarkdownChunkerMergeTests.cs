using WarehouseAssistant.Application.Chunking;

namespace WarehouseAssistant.Tests;

public class MarkdownChunkerMergeTests
{
    private const string Small = "# Doc\n\nIntro line.\n\n## A\n\nalpha text\n\n## B\n\nbeta text\n\n## C\n\ngamma text\n";

    [Fact]
    public void Merge_off_keeps_one_chunk_per_section()
    {
        var chunks = MarkdownChunker.Chunk("d.md", Small, 400, 15, mergeSmallSections: false);
        Assert.Equal(4, chunks.Count);
    }

    [Fact]
    public void Merge_on_packs_small_siblings_into_one_chunk_with_shared_breadcrumb()
    {
        var chunk = Assert.Single(MarkdownChunker.Chunk("d.md", Small, 400, 15, mergeSmallSections: true));

        Assert.Equal("Doc", chunk.HeadingPath);
        Assert.Contains("Intro line.", chunk.Text);
        foreach (var title in new[] { "**A**", "**B**", "**C**" }) Assert.Contains(title, chunk.Text);
        Assert.Contains("beta text", chunk.Text);
    }

    [Fact]
    public void Merged_chunk_keeps_member_titles_next_to_their_own_text()
    {
        var chunk = Assert.Single(MarkdownChunker.Chunk("d.md", Small, 400, 15, mergeSmallSections: true));
        Assert.Contains("**B**\nbeta text", chunk.Text);
    }

    [Fact]
    public void Merging_respects_the_budget_so_chunk_size_becomes_a_real_knob()
    {
        var md = "# Doc\n\n" + string.Join("\n\n", Enumerable.Range(0, 20).Select(i => $"## S{i}\n\n{new string('w', 400)} {i}"));

        var small = MarkdownChunker.Chunk("d.md", md, 200, 0, mergeSmallSections: true);
        var large = MarkdownChunker.Chunk("d.md", md, 800, 0, mergeSmallSections: true);

        Assert.True(small.Count > large.Count, $"{small.Count} vs {large.Count}");
        Assert.All(small, c => Assert.True(MarkdownChunker.EstimateTokens(c.EmbeddingText) <= 200));
        Assert.All(large, c => Assert.True(MarkdownChunker.EstimateTokens(c.EmbeddingText) <= 800));
    }

    [Fact]
    public void Merging_never_climbs_out_of_the_first_sections_subtree()
    {
        var md = "# Doc\n\n## A\n\n### A1\n\nsmall one\n\n## B\n\nsmall two\n";
        var chunks = MarkdownChunker.Chunk("d.md", md, 400, 15, mergeSmallSections: true);

        // A1's parent is A, B's parent is Doc: B must not be pulled into A1's group.
        Assert.Equal(2, chunks.Count);
        Assert.Equal("Doc > A > A1", chunks[0].HeadingPath);
        Assert.Equal("Doc > B", chunks[1].HeadingPath);
    }

    [Fact]
    public void A_section_larger_than_the_budget_is_not_merged_and_still_splits_with_overlap()
    {
        var big = string.Join("\n\n", Enumerable.Range(0, 6).Select(i => new string((char)('a' + i), 600)));
        var md = $"# Doc\n\n## Small\n\nshort\n\n## Big\n\n{big}\n";

        var chunks = MarkdownChunker.Chunk("d.md", md, 400, 15, mergeSmallSections: true);

        Assert.Equal("Doc > Small", chunks[0].HeadingPath);
        Assert.Contains("short", chunks[0].Text);
        Assert.All(chunks.Skip(1), c => Assert.Equal("Doc > Big", c.HeadingPath));
        Assert.True(chunks.Count > 3);
    }

    [Fact]
    public void Merging_is_deterministic()
    {
        var a = MarkdownChunker.Chunk("d.md", Small, 400, 15, mergeSmallSections: true);
        var b = MarkdownChunker.Chunk("d.md", Small, 400, 15, mergeSmallSections: true);
        Assert.Equal(a.Select(c => (c.Id, c.ContentHash)), b.Select(c => (c.Id, c.ContentHash)));
    }

    [Fact]
    public void Merging_and_non_merging_produce_different_hashes_for_the_same_document()
    {
        var merged = Assert.Single(MarkdownChunker.Chunk("d.md", Small, 400, 15, true));
        var plain = MarkdownChunker.Chunk("d.md", Small, 400, 15, false)[0];
        Assert.NotEqual(merged.ContentHash, plain.ContentHash);
    }
}
