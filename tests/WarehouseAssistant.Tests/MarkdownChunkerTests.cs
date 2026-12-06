using WarehouseAssistant.Application.Chunking;

namespace WarehouseAssistant.Tests;

public class MarkdownChunkerTests
{
    private static string Para(string word, int chars)
    {
        var sb = new System.Text.StringBuilder();
        var i = 0;
        while (sb.Length < chars) sb.Append($"{word}{i++} ");
        return sb.ToString().Trim();
    }

    [Fact]
    public void Empty_document_yields_no_chunks() =>
        Assert.Empty(MarkdownChunker.Chunk("a.md", "  \n\n ", 400, 15));

    [Fact]
    public void Builds_heading_breadcrumb()
    {
        var md = "# Damaged Goods\n\nIntro text.\n\n## Carrier claims\n\n### Deadlines\n\nFile within 48 hours.\n";
        var chunks = MarkdownChunker.Chunk("damaged.md", md, 400, 15);

        Assert.Equal(["Damaged Goods", "Damaged Goods > Carrier claims > Deadlines"], chunks.Select(c => c.HeadingPath));
    }

    [Fact]
    public void Sibling_heading_replaces_previous_sibling_in_breadcrumb()
    {
        var md = "# Doc\n\n## A\n\nalpha\n\n## B\n\nbeta\n";
        var chunks = MarkdownChunker.Chunk("d.md", md, 400, 15);
        Assert.Equal(["Doc > A", "Doc > B"], chunks.Select(c => c.HeadingPath));
    }

    [Fact]
    public void Chunks_never_span_sections()
    {
        var md = $"# Doc\n\n## Receiving\n\n{Para("recv", 300)}\n\n## Returns\n\n{Para("ret", 300)}\n";
        var chunks = MarkdownChunker.Chunk("d.md", md, 400, 15);

        Assert.Equal(2, chunks.Count);
        Assert.DoesNotContain("ret", chunks[0].Text);
        Assert.DoesNotContain("recv", chunks[1].Text);
    }

    [Fact]
    public void Text_before_first_heading_uses_file_name_as_breadcrumb()
    {
        var chunks = MarkdownChunker.Chunk("docs/receiving-sop.md", "Preamble only.", 400, 15);
        Assert.Equal("receiving-sop", Assert.Single(chunks).HeadingPath);
    }

    [Fact]
    public void Headings_inside_code_fences_are_ignored()
    {
        var md = "# Doc\n\n```\n# not a heading\n```\n\nafter\n";
        var chunk = Assert.Single(MarkdownChunker.Chunk("d.md", md, 400, 15));
        Assert.Equal("Doc", chunk.HeadingPath);
        Assert.Contains("# not a heading", chunk.Text);
    }

    [Fact]
    public void Long_section_is_split_and_respects_budget()
    {
        var paragraphs = string.Join("\n\n", Enumerable.Range(0, 12).Select(i => Para($"p{i}x", 600)));
        var md = $"# Doc\n\n## Long\n\n{paragraphs}\n";
        const int max = 400;

        var chunks = MarkdownChunker.Chunk("d.md", md, max, 15);

        Assert.True(chunks.Count > 3);
        Assert.All(chunks, c => Assert.True(MarkdownChunker.EstimateTokens(c.EmbeddingText) <= max,
            $"chunk {c.Index} is {MarkdownChunker.EstimateTokens(c.EmbeddingText)} tokens"));
    }

    [Fact]
    public void Split_section_carries_overlap_from_previous_chunk()
    {
        var paragraphs = string.Join("\n\n", Enumerable.Range(0, 8).Select(i => Para($"p{i}x", 600)));
        var chunks = MarkdownChunker.Chunk("d.md", $"# Doc\n\n{paragraphs}\n", 400, 15);

        Assert.True(chunks.Count > 2);
        for (var i = 1; i < chunks.Count; i++)
        {
            var carried = chunks[i].Text.Split("\n\n")[0];
            Assert.EndsWith(carried, chunks[i - 1].Text);
        }
    }

    [Fact]
    public void Zero_overlap_carries_nothing()
    {
        var paragraphs = string.Join("\n\n", Enumerable.Range(0, 8).Select(i => Para($"p{i}x", 600)));
        var chunks = MarkdownChunker.Chunk("d.md", $"# Doc\n\n{paragraphs}\n", 400, 0);

        Assert.True(chunks.Count > 2);
        for (var i = 1; i < chunks.Count; i++)
            Assert.DoesNotContain(chunks[i].Text.Split("\n\n")[0], chunks[i - 1].Text);
    }

    [Fact]
    public void Oversized_single_paragraph_is_split_by_sentences()
    {
        var sentence = "The receiving clerk must verify the seal number against the bill of lading before opening the trailer. ";
        var md = "# Doc\n\n" + string.Concat(Enumerable.Repeat(sentence, 40));
        var chunks = MarkdownChunker.Chunk("d.md", md, 100, 0);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.EndsWith(".", c.Text));
    }

    [Fact]
    public void Single_unbroken_token_is_hard_split()
    {
        var md = "# Doc\n\n" + new string('x', 2000);
        var chunks = MarkdownChunker.Chunk("d.md", md, 100, 0);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(MarkdownChunker.EstimateTokens(c.EmbeddingText) <= 100));
    }

    [Fact]
    public void List_blocks_stay_together_when_they_fit()
    {
        var md = "# Doc\n\n- step one\n- step two\n- step three\n";
        var chunk = Assert.Single(MarkdownChunker.Chunk("d.md", md, 400, 15));
        Assert.Contains("- step one\n- step two\n- step three", chunk.Text);
    }

    [Fact]
    public void Ids_and_hashes_are_deterministic_and_indexes_sequential()
    {
        var md = $"# Doc\n\n## A\n\n{Para("a", 300)}\n\n## B\n\n{Para("b", 300)}\n";
        var first = MarkdownChunker.Chunk("d.md", md, 400, 15);
        var second = MarkdownChunker.Chunk("d.md", md, 400, 15);

        Assert.Equal(first.Select(c => c.Id), second.Select(c => c.Id));
        Assert.Equal(first.Select(c => c.ContentHash), second.Select(c => c.ContentHash));
        Assert.Equal([0, 1], first.Select(c => c.Index));
        Assert.Equal(first.Count, first.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public void Edited_text_changes_hash_but_not_id()
    {
        var a = Assert.Single(MarkdownChunker.Chunk("d.md", "# Doc\n\nseal check 48 hours", 400, 15));
        var b = Assert.Single(MarkdownChunker.Chunk("d.md", "# Doc\n\nseal check 24 hours", 400, 15));

        Assert.Equal(a.Id, b.Id);
        Assert.NotEqual(a.ContentHash, b.ContentHash);
    }

    [Fact]
    public void Different_documents_get_different_ids_and_paths_are_normalised()
    {
        var a = Assert.Single(MarkdownChunker.Chunk("a.md", "# T\n\ntext", 400, 15));
        var b = Assert.Single(MarkdownChunker.Chunk("b.md", "# T\n\ntext", 400, 15));
        var win = Assert.Single(MarkdownChunker.Chunk(@"sub\a.md", "# T\n\ntext", 400, 15));

        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal("sub/a.md", win.DocumentPath);
    }

    [Fact]
    public void Windows_line_endings_give_same_chunks_as_unix()
    {
        var unix = "# Doc\n\n## A\n\nfirst para\n\nsecond para\n";
        var win = unix.Replace("\n", "\r\n");
        Assert.Equal(
            MarkdownChunker.Chunk("d.md", unix, 400, 15).Select(c => c.ContentHash),
            MarkdownChunker.Chunk("d.md", win, 400, 15).Select(c => c.ContentHash));
    }

    [Theory]
    [InlineData(10, 15)]
    [InlineData(400, -1)]
    [InlineData(400, 80)]
    public void Invalid_parameters_are_rejected(int max, int overlap) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => MarkdownChunker.Chunk("d.md", "# T\n\nx", max, overlap));
}
