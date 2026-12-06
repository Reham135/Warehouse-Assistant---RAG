using System.ComponentModel.DataAnnotations;

namespace WarehouseAssistant.Application.Options;

/// <summary>
/// Chat model on any OpenAI-compatible endpoint (Groq, OpenAI, Ollama's /v1, ...). Switching provider = changing these values only.
/// Chat and embeddings are configured separately: not every provider serves both (Groq has no embeddings).
/// </summary>
public sealed class ChatModelOptions
{
    public const string Section = "Chat";
    [Required, Url] public string Endpoint { get; set; } = "";
    /// <summary>Secret for hosted providers; supply via environment/user-secrets, never appsettings. Ollama ignores the value.</summary>
    [Required] public string ApiKey { get; set; } = "";
    [Required] public string Model { get; set; } = "";
    /// <summary>0 for grounded Q&amp;A: we want the most likely reading of the excerpts, not creativity.</summary>
    [Range(0.0, 2.0)] public float Temperature { get; set; } = 0f;
    /// <summary>Reasoning models (e.g. gpt-oss) spend output tokens on hidden reasoning too; too low a cap truncates the answer.</summary>
    [Range(64, 16000)] public int MaxOutputTokens { get; set; } = 1500;
}

public sealed class EmbeddingOptions
{
    public const string Section = "Embedding";
    [Required, Url] public string Endpoint { get; set; } = "";
    [Required] public string ApiKey { get; set; } = "";
    [Required] public string Model { get; set; } = "";
    /// <summary>Must match the embedding model's output size. Fixed per Qdrant collection.</summary>
    [Range(8, 8192)] public int Dimensions { get; set; }
    /// <summary>
    /// Some embedding models are trained with task prefixes and retrieve worse without them
    /// (nomic-embed-text: "search_document: " / "search_query: "). Empty for models that don't use them.
    /// </summary>
    public string DocumentPrefix { get; set; } = "";
    public string QueryPrefix { get; set; } = "";
    /// <summary>
    /// How many times to retry an HTTP 403 from the embedding provider. 0 (default) = never: a 403 is normally permanent.
    /// Only for a provider that returns spurious 403s; a wrong key then costs a few seconds before failing.
    /// </summary>
    [Range(0, 10)] public int ForbiddenRetries { get; set; }
    [Range(0, 10000)] public int ForbiddenRetryDelayMs { get; set; } = 500;
    /// <summary>Cap on embedding INPUTS per minute (0 = unlimited). Free tiers meter per input; waiting beats a 429 that says "retry in 25s".</summary>
    [Range(0, 1000000)] public int MaxInputsPerMinute { get; set; }
    /// <summary>If set, embeddings are cached on disk here so repeated texts cost no provider call. Used by the eval runner.</summary>
    public string CacheDirectory { get; set; } = "";
}
public sealed class QdrantOptions
{
    public const string Section = "Qdrant";
    [Required] public string Host { get; set; } = "localhost";
    [Range(1, 65535)] public int GrpcPort { get; set; } = 6334;
    public bool UseTls { get; set; }
    public string? ApiKey { get; set; }
    /// <summary>Final collection name is {prefix}_{embeddingModel}_{dims} so vector spaces never mix.</summary>
    [Required] public string CollectionPrefix { get; set; } = "warehouse_chunks";
}

public sealed class RagOptions
{
    public const string Section = "Rag";
    /// <summary>Starting point, not a conclusion. Tune with the eval harness.</summary>
    [Range(50, 4000)] public int ChunkSizeTokens { get; set; } = 400;
    [Range(0, 50)] public int OverlapPercent { get; set; } = 15;
    /// <summary>Pack small neighbouring sections into one chunk. Off until the eval shows it helps.</summary>
    public bool MergeSmallSections { get; set; }
    [Range(1, 50)] public int TopK { get; set; } = 5;
    /// <summary>Below this cosine score nothing is "relevant". PLACEHOLDER until calibrated on the eval set.</summary>
    [Range(0.0, 1.0)] public double MinScore { get; set; } = 0.0;
}

public sealed class PathsOptions
{
    public const string Section = "Paths";
    [Required] public string DocumentsPath { get; set; } = "data/documents";
    [Required] public string AuditLogPath { get; set; } = "logs/audit.jsonl";
}


/// <summary>Settings for the Phase 2 agent (document search plus live-data tools).</summary>
public sealed class AgentOptions
{
    public const string Section = "Agent";

    /// <summary>Model for the agent. Empty = use Chat:Model. Lets the agent run on a tool-capable model while /ask keeps its own.</summary>
    public string Model { get; set; } = "";

    /// <summary>Cap on tool-call rounds per request. An agent that is still calling tools after this many is stuck, not thorough.</summary>
    [Range(1, 20)] public int MaxSteps { get; set; } = 6;

    /// <summary>Wall-clock limit for one request, covering every model call, tool run and rate-limit wait.</summary>
    [Range(5, 900)] public int TimeoutSeconds { get; set; } = 150;

    [Range(64, 16000)] public int MaxOutputTokens { get; set; } = 4096;

    /// <summary>Retries of a model call that got HTTP 429 or 503. Free tiers rate-limit constantly; an agent makes several calls per question.</summary>
    [Range(0, 10)] public int RateLimitRetries { get; set; } = 4;
    [Range(1, 60)] public int RateLimitBaseDelaySeconds { get; set; } = 3;

    /// <summary>If the provider asks us to wait longer than this, fail at once instead of hanging the caller.</summary>
    [Range(1, 300)] public int RateLimitMaxDelaySeconds { get; set; } = 60;
}
