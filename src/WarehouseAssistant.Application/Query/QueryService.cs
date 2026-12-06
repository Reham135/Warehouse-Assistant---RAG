using WarehouseAssistant.Application.Agent;
using WarehouseAssistant.Application.Answering;

namespace WarehouseAssistant.Application.Query;

/// <param name="Ref">How the answer text refers to this source: "1" for a document-only answer, "P1" for an agent answer.</param>
public sealed record QueryCitation(string Ref, string Document, string Section, Guid ChunkId, float Score);

/// <summary>One shape for both handlers, so a client does not have to know which one answered.</summary>
/// <param name="Handler">"agent" or "documents": which path answered.</param>
/// <param name="Route">documents, data, both or none. A document-only answer is always "documents".</param>
/// <param name="Declined">
/// True if the question could not be answered from any source. For the document path that is its decline (nothing relevant,
/// or the model said NOT_COVERED); for the agent it means no tool produced a result (a refusal or an out-of-scope reply).
/// </param>
public sealed record QueryOutcome(
    string Handler,
    string RequestId,
    string Answer,
    string Route,
    bool Declined,
    string? DeclineReason,
    bool Sourced,
    string? Warning,
    IReadOnlyList<QueryCitation> Citations,
    IReadOnlyList<AgentToolCall> ToolCalls,
    long? InputTokens,
    long? OutputTokens,
    int ModelCalls,
    long TotalMs);

/// <summary>
/// The single entry point for a user's question. It does NOT inspect the text: it picks a handler from configuration.
///  - Live data configured (the agent exists): every question goes to the agent, which decides per question whether it needs
///    the written policies, the live data, both or neither.
///  - No live data configured: the document path (the original /ask pipeline).
///
/// There is deliberately no fallback after a failure. If the agent cannot reach a data source the request fails, because
/// quietly re-answering a stock question from the policy documents would hide an outage behind a plausible reply.
/// </summary>
public sealed class QueryService(AnswerService answers, AgentService? agent)
{
    public string Handler => agent is null ? "documents" : "agent";

    public async Task<QueryOutcome> AskAsync(string question, CancellationToken ct)
    {
        if (agent is not null)
        {
            var a = await agent.AskAsync(question, ct);
            return new QueryOutcome(
                "agent", a.RequestId, a.Answer, a.Route,
                Declined: !a.Sourced, DeclineReason: null, a.Sourced, a.Warning,
                a.PolicyCitations.Select(c => new QueryCitation(c.Id, c.Chunk.DocumentPath, c.Chunk.HeadingPath, c.Chunk.Id, c.Score)).ToList(),
                a.ToolCalls, a.InputTokens, a.OutputTokens, a.ModelCalls, a.TotalMs);
        }

        var o = await answers.AskAsync(question, ct);
        return new QueryOutcome(
            "documents", o.RequestId, o.Result.Answer, "documents",
            o.Result.Declined, o.DeclineReason, Sourced: !o.Result.Declined, o.Result.Warning,
            o.Result.Citations.Select(c => new QueryCitation(c.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), c.DocumentPath, c.HeadingPath, c.ChunkId, c.Score)).ToList(),
            [], o.InputTokens, o.OutputTokens, ModelCalls: o.Result.Declined && o.LlmMs == 0 ? 0 : 1, o.TotalMs);
    }
}
