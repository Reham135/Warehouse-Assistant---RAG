using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Privacy;
using WarehouseAssistant.Application.Retrieval;

namespace WarehouseAssistant.Application.Agent;

/// <summary>The chat client the agent uses (already wrapped by redaction and rate-limit retry). A distinct type so it can be a different model from /ask.</summary>
public sealed class AgentChatClient(IChatClient inner) : DelegatingChatClient(inner);

/// <summary>The live-data tools offered to the agent. Registered as one object so the agent does not depend on how they are built.</summary>
public sealed class AgentDataTools(IReadOnlyList<AITool> tools)
{
    public IReadOnlyList<AITool> Tools { get; } = tools;
}

/// <param name="Ok">False only if the tool THREW. A tool returning a validation error to the model is still Ok.</param>
public sealed record AgentToolCall(string Name, string ArgumentsJson, bool Ok, long DurationMs);

/// <param name="Route">documents, data, both, or none (no tool produced a result: a refusal or an out-of-scope reply).</param>
/// <param name="Sourced">True if at least one tool returned a result the answer could be based on.</param>
public sealed record AgentOutcome(
    string RequestId,
    string Answer,
    string Route,
    bool Sourced,
    IReadOnlyList<PolicyExcerpt> PolicyCitations,
    IReadOnlyList<AgentToolCall> ToolCalls,
    string? Warning,
    long? InputTokens,
    long? OutputTokens,
    int ModelCalls,
    long TotalMs);

/// <summary>A tool threw: the database or the document search is unavailable. The model's reply is NOT trusted and is not returned.</summary>
public sealed class AgentToolFailureException(string tool, Exception inner)
    : Exception($"The '{tool}' tool failed, so the question could not be answered reliably: {inner.GetType().Name}.", inner)
{
    public string Tool { get; } = tool;
}

/// <summary>The loop ended without a usable answer: the step limit was hit, or the model produced only reasoning.</summary>
public sealed class AgentIncompleteException(string reason) : Exception(reason);

/// <summary>
/// The Phase 2 agent. One question in, one answer out, with the model free to call any of the data tools and the document search
/// in between. It decides which source a question needs; this class bounds, records and double-checks what it does.
///
/// What it guarantees, each covered by a test:
///  - at most <see cref="AgentOptions.MaxSteps"/> tool rounds, and a wall-clock timeout;
///  - the reasoning some models inline in their reply never reaches the caller (<see cref="ModelOutput"/>);
///  - if any tool THROWS the request fails; a model can never answer around an outage;
///  - citations are only the policy excerpts this request really retrieved;
///  - everything sent to the provider, tool arguments and tool results included, went through the redaction layer
///    (the chat client given to this class is the redacting one) and is recorded in the audit log.
/// </summary>
public sealed class AgentService(
    AgentChatClient chat,
    AgentDataTools dataTools,
    RetrievalService retrieval,
    IPiiRedactor redactor,
    IAuditLog audit,
    IOptions<AgentOptions> agentOptions,
    IOptions<ChatModelOptions> chatOptions,
    ILogger<AgentService> logger)
{
    public const int MaxQuestionLength = 1000;
    private const int PreviewChars = 300;

    public async Task<AgentOutcome> AskAsync(string question, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question)) throw new ArgumentException("Question is required.", nameof(question));
        if (question.Length > MaxQuestionLength) throw new ArgumentException($"Question is longer than {MaxQuestionLength} characters.", nameof(question));

        var options = agentOptions.Value;
        var requestId = Guid.NewGuid().ToString("N");
        var timestamp = DateTimeOffset.UtcNow;
        var total = Stopwatch.StartNew();
        var context = new AgentRequestContext();
        var safeQuestion = redactor.Redact(question);   // only the redacted form is ever logged or stored

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var scope = AuditScope.Begin(out var trail);

        AgentOutcome? outcome = null;
        string? error = null;
        try
        {
            outcome = await RunAsync(question, requestId, context, trail, options, total, timeout, ct);
            logger.LogInformation("Agent {RequestId} {Question} route={Route} tools={Tools} modelCalls={Calls} tokensIn={In} tokensOut={Out} totalMs={Ms}",
                requestId, safeQuestion.Text, outcome.Route, outcome.ToolCalls.Select(t => t.Name).ToArray(), outcome.ModelCalls,
                outcome.InputTokens, outcome.OutputTokens, outcome.TotalMs);
            return outcome;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            logger.LogError(ex, "Agent {RequestId} failed for {Question}", requestId, safeQuestion.Text);
            throw;
        }
        finally
        {
            await WriteAuditAsync(requestId, timestamp, safeQuestion, trail, context, outcome, total.ElapsedMilliseconds, error);
        }
    }

    private async Task<AgentOutcome> RunAsync(string question, string requestId, AgentRequestContext context, AuditTrail trail,
        AgentOptions options, Stopwatch total, CancellationTokenSource timeout, CancellationToken callerToken)
    {
        var policyTool = new PolicySearchTool(retrieval, context).CreateFunction();
        var tools = dataTools.Tools.Append(policyTool).ToList();

        var client = new ChatClientBuilder(chat)
            .UseFunctionInvocation(configure: f =>
            {
                f.MaximumIterationsPerRequest = options.MaxSteps;
                f.MaximumConsecutiveErrorsPerRequest = 2;
                f.AllowConcurrentInvocation = false;
                f.IncludeDetailedErrors = false;
                f.FunctionInvoker = (fic, token) => InvokeToolAsync(fic, token, context, trail, timeout);
            })
            .Build();

        ChatResponse response;
        try
        {
            response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.System, AgentPrompt.System), new ChatMessage(ChatRole.User, question)],
                new ChatOptions
                {
                    Tools = [.. tools],
                    Temperature = chatOptions.Value.Temperature,
                    MaxOutputTokens = options.MaxOutputTokens,
                },
                timeout.Token);
        }
        catch (Exception) when (context.InfrastructureFailure is not null)
        {
            // A tool threw. Depending on timing the library surfaces that as the raw exception, or as the cancellation we trigger
            // ourselves to stop the loop. Either way the request fails with ONE clear error, never with whatever the model said next.
            throw FailureFrom(context, trail);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new AgentIncompleteException($"The request exceeded its {options.TimeoutSeconds}-second time limit.");
        }

        if (context.InfrastructureFailure is not null) throw FailureFrom(context, trail);

        // The loop can stop mid-work. At the step limit the library returns a response whose LAST message is an assistant message holding a
        // tool call that was never run (checked on the last message, not by call id: ids are the provider's and may repeat). Any text earlier in such a response is intermediate
        // narration ("let me check..."), not an answer, so none of it is returned.
        var last = response.Messages.LastOrDefault();
        var endedMidWork = last is null || last.Role == ChatRole.Tool || last.Contents.OfType<FunctionCallContent>().Any();
        if (endedMidWork)
            throw new AgentIncompleteException($"The model was still working (calling tools) when the limit of {options.MaxSteps} steps was reached; no final answer was produced.");

        var answer = ModelOutput.Clean(response.Text);
        if (answer.Length == 0)
        {
            // Diagnostic only (redacted, short): was the reply cut off by the token limit, or genuinely just reasoning?
            var raw = redactor.Redact(response.Text ?? "").Text;
            logger.LogWarning("Agent {RequestId} got no answer. finish={Finish} outputTokens={Out} limit={Limit} rawStart={Raw}",
                requestId, response.FinishReason, response.Usage?.OutputTokenCount, options.MaxOutputTokens, raw.Length > 200 ? raw[..200] : raw);
        }
        if (answer.Length == 0)
            throw new AgentIncompleteException(response.FinishReason == ChatFinishReason.Length
                ? $"The model ran out of its {options.MaxOutputTokens}-token output budget while reasoning, before writing an answer. Raise Agent:MaxOutputTokens."
                : "The model produced only reasoning and no answer.");

        var citations = PolicyCitations.Parse(answer, context.Excerpts);
        var calls = trail.ToolCalls.Select(t => new AgentToolCall(t.Name, t.ArgumentsJson, t.Ok, t.DurationMs)).ToList();
        var usedPolicies = calls.Any(c => c.Ok && c.Name == PolicySearchTool.ToolName);
        var usedData = calls.Any(c => c.Ok && c.Name != PolicySearchTool.ToolName);
        var route = (usedPolicies, usedData) switch { (true, true) => "both", (true, false) => "documents", (false, true) => "data", _ => "none" };

        string? warning = null;
        if (usedPolicies && context.Excerpts.Count > 0 && citations.Citations.Count == 0)
            warning = "The answer used the policy search but cites no excerpt; treat the policy details as unverified.";

        return new AgentOutcome(requestId, citations.Text, route, usedPolicies || usedData, citations.Citations, calls, warning,
            response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount,
            trail.Calls.Count(c => c.Kind == "chat"), total.ElapsedMilliseconds);
    }

    /// <summary>Runs one tool the model asked for: times it, records it (redacted), and turns a thrown exception into a request failure.</summary>
    private async ValueTask<object?> InvokeToolAsync(FunctionInvocationContext fic, CancellationToken token,
        AgentRequestContext context, AuditTrail trail, CancellationTokenSource loop)
    {
        var name = fic.Function.Name;
        var arguments = redactor.Redact(JsonSerializer.Serialize(fic.Arguments, AIJsonUtilities.DefaultOptions)).Text;
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await fic.Function.InvokeAsync(fic.Arguments, token);
            var json = result as string ?? JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions);
            var preview = redactor.Redact(json.Length > PreviewChars ? json[..PreviewChars] : json).Text;
            trail.RecordTool(new ToolCallRecord(name, arguments, true, null, sw.ElapsedMilliseconds, json.Length, preview));
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            context.InfrastructureFailure ??= new AgentToolFailureException(name, ex);
            trail.RecordTool(new ToolCallRecord(name, arguments, false, ex.GetType().Name, sw.ElapsedMilliseconds, 0, ""));
            logger.LogError(ex, "Tool {Tool} failed; abandoning the request.", name);
            loop.Cancel();   // stop the loop now: no further model calls on top of a failed tool
            throw;
        }
    }

    private static AgentToolFailureException FailureFrom(AgentRequestContext context, AuditTrail trail) =>
        context.InfrastructureFailure as AgentToolFailureException
        ?? new AgentToolFailureException(trail.ToolCalls.LastOrDefault(t => !t.Ok)?.Name ?? "unknown", context.InfrastructureFailure!);


    private async Task WriteAuditAsync(string requestId, DateTimeOffset timestamp, RedactionResult question, AuditTrail trail,
        AgentRequestContext context, AgentOutcome? outcome, long totalMs, string? error)
    {
        try
        {
            var cited = outcome?.PolicyCitations.Select(c => c.Chunk.Id).ToHashSet() ?? [];
            var record = new AuditRecord(
                requestId, timestamp, question.Text, question.Counts,
                context.Excerpts.Select(e => new AuditChunk(e.Chunk.Id, e.Chunk.DocumentPath, e.Chunk.HeadingPath, e.Score, SentToModel: true)).ToList(),
                trail.Calls,
                outcome?.Answer, Declined: null, DeclineReason: null,
                cited.ToList(),
                outcome?.InputTokens, outcome?.OutputTokens, totalMs, error,
                trail.ToolCalls);

            // CancellationToken.None: a caller disconnecting must not erase the record of what was already sent.
            await audit.WriteAsync(record, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Phase 1 trade-off, unchanged: availability over completeness. A regulated deployment should fail the request.
            logger.LogError(ex, "Audit write failed for {RequestId}", requestId);
        }
    }
}
