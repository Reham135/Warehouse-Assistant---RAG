namespace WarehouseAssistant.Domain;

/// <summary>A retrievable unit of a source document.</summary>
/// <param name="Id">Deterministic from (DocumentPath, Index) so re-ingestion upserts rather than duplicates.</param>
/// <param name="HeadingPath">e.g. "Damaged Goods > Carrier claims". Prepended to the text before embedding.</param>
/// <param name="ContentHash">Hash of the embedded text; lets ingestion skip unchanged chunks.</param>
public sealed record Chunk(
    Guid Id,
    string DocumentPath,
    int Index,
    string HeadingPath,
    string Text,
    string ContentHash)
{
    /// <summary>What actually gets embedded: the breadcrumb gives an otherwise-ambiguous passage its context.</summary>
    public string EmbeddingText => $"{HeadingPath}\n\n{Text}";
}

public sealed record RetrievedChunk(Chunk Chunk, float Score);

/// <param name="Number">The [n] marker used in the answer text.</param>
public sealed record Citation(int Number, string DocumentPath, string HeadingPath, Guid ChunkId, float Score);

/// <param name="Warning">Set when the answer should be treated with care, e.g. the model produced no valid citation.</param>
public sealed record AnswerResult(string Answer, IReadOnlyList<Citation> Citations, bool Declined, string? Warning = null);
