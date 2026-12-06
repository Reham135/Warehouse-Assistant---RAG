using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using WarehouseAssistant.Application.Agent;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Query;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Health;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddWarehouseAssistantOptions(builder.Configuration);
builder.Services.AddWarehouseAssistantServices();
// Phase 2. Opt-in: nothing is registered unless ConnectionStrings__Warehouse is set, so Phase 1 behaves exactly as before.
builder.Services.AddWarehouseAgent(builder.Configuration);
// The single entry point. AgentService is null when no warehouse connection string is configured, which selects the document path.
builder.Services.AddSingleton(sp => new QueryService(sp.GetRequiredService<AnswerService>(), sp.GetService<AgentService>()));

// Optional: run without Docker/Qdrant. The in-memory store is exact but lives only as long as the process, so /ingest must be called after each start.
if (string.Equals(builder.Configuration["VectorStore:Provider"], "memory", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddSingleton<WarehouseAssistant.Application.IVectorStore, WarehouseAssistant.Infrastructure.Memory.InMemoryVectorStore>();
builder.Services.AddHttpClient("health", c => c.Timeout = TimeSpan.FromSeconds(3));
builder.Services.AddHealthChecks()
    .AddCheck<QdrantHealthCheck>("qdrant", tags: ["ready"])
    .AddCheck<ModelEndpointHealthCheck>("model-endpoint", tags: ["ready"]);

var app = builder.Build();

// Liveness: process is up. Readiness: dependencies reachable.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = r => r.Tags.Contains("ready") });

// Idempotent: safe to call repeatedly. Only new or changed chunks are embedded.
app.MapPost("/ingest", async (IngestionService ingestion, CancellationToken ct) =>
{
    try { return Results.Ok(await ingestion.IngestAsync(ct)); }
    catch (IngestionAlreadyRunningException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (DirectoryNotFoundException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (Grpc.Core.RpcException) { return Results.Problem("Vector store unavailable. Is Qdrant running? See /health/ready.", statusCode: StatusCodes.Status502BadGateway); }
    catch (HttpRequestException ex) { return Results.Problem($"Embedding provider unavailable: {ex.Message}", statusCode: StatusCodes.Status502BadGateway); }
    catch (AggregateException) { return Results.Problem("Embedding provider unreachable (retries exhausted).", statusCode: StatusCodes.Status502BadGateway); }
    catch (System.ClientModel.ClientResultException ex) { return Results.Problem($"Embedding provider error ({ex.Status}).", statusCode: StatusCodes.Status502BadGateway); }
});

// Direct endpoints for diagnostics and for callers that want one path pinned. Api:ExposeDirectEndpoints=false removes them (404), leaving /query as the only way to ask.
if (app.Configuration.GetValue("Api:ExposeDirectEndpoints", true))
{
app.MapPost("/ask", async (AskRequest request, AnswerService answers, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Question))
        return Results.Problem("Question is required.", statusCode: StatusCodes.Status400BadRequest);
    if (request.Question.Length > AskRequest.MaxQuestionLength)
        return Results.Problem($"Question is longer than {AskRequest.MaxQuestionLength} characters.", statusCode: StatusCodes.Status400BadRequest);

    try
    {
        var o = await answers.AskAsync(request.Question, ct);
        return Results.Ok(new AskResponse(
            o.RequestId,
            o.Result.Answer,
            o.Result.Declined,
            o.DeclineReason,
            o.Result.Warning,
            o.Result.Citations.Select(c => new CitationDto(c.Number, c.DocumentPath, c.HeadingPath, c.ChunkId, c.Score)).ToList(),
            new UsageDto(o.InputTokens, o.OutputTokens, o.Retrieval.EmbedMs + o.Retrieval.SearchMs, o.LlmMs, o.TotalMs)));
    }
    catch (Grpc.Core.RpcException) { return Results.Problem("Vector store unavailable. Is Qdrant running? See /health/ready.", statusCode: StatusCodes.Status502BadGateway); }
    catch (HttpRequestException ex) { return Results.Problem($"Upstream model unavailable: {ex.Message}", statusCode: StatusCodes.Status502BadGateway); }
    catch (AggregateException) { return Results.Problem("Model or embedding provider unreachable (retries exhausted).", statusCode: StatusCodes.Status502BadGateway); }
    catch (System.ClientModel.ClientResultException ex) { return Results.Problem($"Model provider error ({ex.Status}).", statusCode: StatusCodes.Status502BadGateway); }
});

// Phase 2: the agent decides whether a question needs the written policies, the live data, or both.
app.MapPost("/agent/ask", async (AskRequest request, IServiceProvider services, CancellationToken ct) =>
{
    var agent = services.GetService<AgentService>();
    if (agent is null)
        return Results.Problem("The agent is not configured. Set ConnectionStrings__Warehouse to the warehouse database (see the README).",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    if (string.IsNullOrWhiteSpace(request.Question))
        return Results.Problem("Question is required.", statusCode: StatusCodes.Status400BadRequest);
    if (request.Question.Length > AgentService.MaxQuestionLength)
        return Results.Problem($"Question is longer than {AgentService.MaxQuestionLength} characters.", statusCode: StatusCodes.Status400BadRequest);

    try
    {
        var o = await agent.AskAsync(request.Question, ct);
        return Results.Ok(new AgentResponse(
            o.RequestId, o.Answer, o.Route, o.Sourced, o.Warning,
            o.PolicyCitations.Select(c => new PolicyCitationDto(c.Id, c.Chunk.DocumentPath, c.Chunk.HeadingPath, c.Chunk.Id, c.Score)).ToList(),
            o.ToolCalls.Select(t => new ToolCallDto(t.Name, t.ArgumentsJson, t.Ok, t.DurationMs)).ToList(),
            new AgentUsageDto(o.InputTokens, o.OutputTokens, o.ModelCalls, o.TotalMs)));
    }
    // A data source or the document search was unavailable: say so. The model's own words are never returned in this case.
    catch (AgentToolFailureException ex) { return Results.Problem($"A data source was unavailable ({ex.Tool}); the question could not be answered reliably.", statusCode: StatusCodes.Status502BadGateway); }
    catch (AgentIncompleteException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status504GatewayTimeout); }
    catch (Grpc.Core.RpcException) { return Results.Problem("Vector store unavailable. Is Qdrant running? See /health/ready.", statusCode: StatusCodes.Status502BadGateway); }
    catch (HttpRequestException ex) { return Results.Problem($"Upstream model unavailable: {ex.Message}", statusCode: StatusCodes.Status502BadGateway); }
    catch (AggregateException) { return Results.Problem("Model or embedding provider unreachable (retries exhausted).", statusCode: StatusCodes.Status502BadGateway); }
    catch (System.ClientModel.ClientResultException ex) { return Results.Problem($"Model provider error ({ex.Status}).", statusCode: StatusCodes.Status502BadGateway); }
});

}

// The single entry point: sends the question to the agent when live data is configured, otherwise to the document pipeline.
// It chooses by configuration, never by looking at the text, and never falls back after a failure (that would hide an outage).
app.MapPost("/query", async (AskRequest request, QueryService query, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Question))
        return Results.Problem("Question is required.", statusCode: StatusCodes.Status400BadRequest);
    if (request.Question.Length > AskRequest.MaxQuestionLength)
        return Results.Problem($"Question is longer than {AskRequest.MaxQuestionLength} characters.", statusCode: StatusCodes.Status400BadRequest);

    try
    {
        var o = await query.AskAsync(request.Question, ct);
        return Results.Ok(new QueryResponse(
            o.Handler, o.RequestId, o.Answer, o.Route, o.Declined, o.DeclineReason, o.Sourced, o.Warning,
            o.Citations.Select(c => new QueryCitationDto(c.Ref, c.Document, c.Section, c.ChunkId, c.Score)).ToList(),
            o.ToolCalls.Select(t => new ToolCallDto(t.Name, t.ArgumentsJson, t.Ok, t.DurationMs)).ToList(),
            new QueryUsageDto(o.InputTokens, o.OutputTokens, o.ModelCalls, o.TotalMs)));
    }
    catch (AgentToolFailureException ex) { return Results.Problem($"A data source was unavailable ({ex.Tool}); the question could not be answered reliably.", statusCode: StatusCodes.Status502BadGateway); }
    catch (AgentIncompleteException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status504GatewayTimeout); }
    catch (Grpc.Core.RpcException) { return Results.Problem("Vector store unavailable. Is Qdrant running? See /health/ready.", statusCode: StatusCodes.Status502BadGateway); }
    catch (HttpRequestException ex) { return Results.Problem($"Upstream model unavailable: {ex.Message}", statusCode: StatusCodes.Status502BadGateway); }
    catch (AggregateException) { return Results.Problem("Model or embedding provider unreachable (retries exhausted).", statusCode: StatusCodes.Status502BadGateway); }
    catch (System.ClientModel.ClientResultException ex) { return Results.Problem($"Model provider error ({ex.Status}).", statusCode: StatusCodes.Status502BadGateway); }
});

app.Run();

public sealed record AskRequest(string Question)
{
    public const int MaxQuestionLength = 1000;
}

public sealed record CitationDto(int Number, string Document, string Section, Guid ChunkId, float Score);
public sealed record UsageDto(long? InputTokens, long? OutputTokens, long RetrievalMs, long LlmMs, long TotalMs);
public sealed record AskResponse(string RequestId, string Answer, bool Declined, string? DeclineReason, string? Warning,
    IReadOnlyList<CitationDto> Citations, UsageDto Usage);

public sealed record PolicyCitationDto(string Id, string Document, string Section, Guid ChunkId, float Score);
public sealed record ToolCallDto(string Name, string Arguments, bool Ok, long DurationMs);
public sealed record AgentUsageDto(long? InputTokens, long? OutputTokens, int ModelCalls, long TotalMs);
/// <param name="Route">documents, data, both, or none (no tool produced a result).</param>
/// <param name="Sourced">True if at least one tool produced a result the answer could be based on.</param>
public sealed record AgentResponse(string RequestId, string Answer, string Route, bool Sourced, string? Warning,
    IReadOnlyList<PolicyCitationDto> PolicyCitations, IReadOnlyList<ToolCallDto> ToolCalls, AgentUsageDto Usage);
/// <summary>The answer from whichever handler ran. <c>Handler</c> is "agent" or "documents"; <c>Citations[].Ref</c> is the marker used in the answer text ("1" or "P1").</summary>public sealed record QueryCitationDto(string Ref, string Document, string Section, Guid ChunkId, float Score);public sealed record QueryUsageDto(long? InputTokens, long? OutputTokens, int ModelCalls, long TotalMs);public sealed record QueryResponse(string Handler, string RequestId, string Answer, string Route, bool Declined, string? DeclineReason, bool Sourced,    string? Warning, IReadOnlyList<QueryCitationDto> Citations, IReadOnlyList<ToolCallDto> ToolCalls, QueryUsageDto Usage);

public sealed record QueryCitationDto(string Ref, string Document, string Section, Guid ChunkId, float Score);
public sealed record QueryUsageDto(long? InputTokens, long? OutputTokens, int ModelCalls, long TotalMs);
public sealed record QueryResponse(string Handler, string RequestId, string Answer, string Route, bool Declined, string? DeclineReason, bool Sourced,
    string? Warning, IReadOnlyList<QueryCitationDto> Citations, IReadOnlyList<ToolCallDto> ToolCalls, QueryUsageDto Usage);

public partial class Program;
