using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Privacy;
using WarehouseAssistant.Application.Retrieval;
using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Application.Answering;

public sealed record AskOutcome(
    AnswerResult Result,
    string? DeclineReason,
    RetrievalResult Retrieval,
    long? InputTokens,
    long? OutputTokens,
    long LlmMs,
    long TotalMs,
    string RequestId = "");

/// <summary>
/// Retrieve -> (decline early if nothing relevant) -> prompt -> model -> verify citations -> audit.
/// Two independent decline paths: the similarity threshold (no model call at all) and the model's own NOT_COVERED.
/// The IChatClient and embedding generator injected here are the redacting decorators, so nothing this class sends
/// can reach the provider unredacted.
/// </summary>
public sealed partial class AnswerService(
    RetrievalService retrieval,
    IChatClient chat,
    IPiiRedactor redactor,
    IAuditLog audit,
    IOptions<ChatModelOptions> chatOptions,
    ILogger<AnswerService> logger)
{
    public const string DeclineMessage = "I couldn't find this in the warehouse policy documents.";

    public async Task<AskOutcome> AskAsync(string question, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var timestamp = DateTimeOffset.UtcNow;
        var total = Stopwatch.StartNew();
        // Only ever log/store the redacted question: the raw text must not land in files the redaction layer does not cover.
        var safeQuestion = redactor.Redact(question);

        using var scope = AuditScope.Begin(out var trail);
        AskOutcome? outcome = null;
        string? error = null;
        try
        {
            outcome = (await RunAsync(question, total, ct)) with { RequestId = requestId };
            Log(requestId, safeQuestion.Text, outcome);
            return outcome;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            logger.LogError(ex, "Ask {RequestId} failed for {Question}", requestId, safeQuestion.Text);
            throw;
        }
        finally
        {
            await WriteAuditAsync(requestId, timestamp, safeQuestion, trail, outcome, total.ElapsedMilliseconds, error);
        }
    }

    private async Task<AskOutcome> RunAsync(string question, Stopwatch total, CancellationToken ct)
    {
        var retrieved = await retrieval.RetrieveAsync(question, ct);
        if (retrieved.Relevant.Count == 0)
            return Declined("no_relevant_chunks", retrieved, null, null, 0, total);

        var llm = Stopwatch.StartNew();
        var response = await chat.GetResponseAsync(
            PromptBuilder.Build(question, retrieved.Relevant),
            new ChatOptions { Temperature = chatOptions.Value.Temperature, MaxOutputTokens = chatOptions.Value.MaxOutputTokens },
            ct);
        llm.Stop();

        var text = Clean(response.Text);
        return IsDecline(text)
            ? Declined("model_declined", retrieved, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, llm.ElapsedMilliseconds, total)
            : Answered(text, retrieved, response.Usage, llm.ElapsedMilliseconds, total);
    }

    private void Log(string requestId, string safeQuestion, AskOutcome o) =>
        logger.LogInformation(
            "Ask {RequestId} {Question} declined={Declined} reason={Reason} chunks={ChunkIds} scores={Scores} tokensIn={TokensIn} tokensOut={TokensOut} embedMs={EmbedMs} searchMs={SearchMs} llmMs={LlmMs} totalMs={TotalMs}",
            requestId, safeQuestion, o.Result.Declined, o.DeclineReason,
            o.Retrieval.Hits.Select(h => h.Chunk.Id).ToArray(), o.Retrieval.Hits.Select(h => MathF.Round(h.Score, 3)).ToArray(),
            o.InputTokens, o.OutputTokens, o.Retrieval.EmbedMs, o.Retrieval.SearchMs, o.LlmMs, o.TotalMs);

    private async Task WriteAuditAsync(string requestId, DateTimeOffset timestamp, RedactionResult question, AuditTrail trail,
        AskOutcome? outcome, long totalMs, string? error)
    {
        try
        {
            var relevant = outcome?.Retrieval.Relevant.Select(h => h.Chunk.Id).ToHashSet() ?? [];
            var record = new AuditRecord(
                requestId, timestamp, question.Text, question.Counts,
                outcome?.Retrieval.Hits.Select(h => new AuditChunk(h.Chunk.Id, h.Chunk.DocumentPath, h.Chunk.HeadingPath, h.Score, relevant.Contains(h.Chunk.Id))).ToList() ?? [],
                trail.Calls,
                outcome?.Result.Answer, outcome?.Result.Declined, outcome?.DeclineReason,
                outcome?.Result.Citations.Select(c => c.ChunkId).ToList() ?? [],
                outcome?.InputTokens, outcome?.OutputTokens, totalMs, error);

            // CancellationToken.None: a client disconnecting must not erase the record of what was already sent.
            await audit.WriteAsync(record, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Phase 1 trade-off: availability over completeness. A regulated deployment would fail the request instead.
            logger.LogError(ex, "Audit write failed for {RequestId}", requestId);
        }
    }

    private static AskOutcome Answered(string text, RetrievalResult retrieved, UsageDetails? usage, long llmMs, Stopwatch total)
    {
        // The sentinel exists for machine detection of a full decline (checked before we get here). A model that uses it
        // inside a partly-answerable response would otherwise leak an internal token into text a person reads.
        var parsed = CitationParser.Parse(Sentinel().Replace(text, "not covered by the documents"), retrieved.Relevant.Count);
        var citations = parsed.Numbers
            .Select(n => (N: n, Hit: retrieved.Relevant[n - 1]))
            .Select(x => new Citation(x.N, x.Hit.Chunk.DocumentPath, x.Hit.Chunk.HeadingPath, x.Hit.Chunk.Id, x.Hit.Score))
            .ToList();

        var warning = citations.Count == 0 ? "The model did not cite any provided excerpt; treat this answer as unverified." : null;
        return new AskOutcome(new AnswerResult(parsed.Text, citations, Declined: false, warning), null, retrieved,
            usage?.InputTokenCount, usage?.OutputTokenCount, llmMs, total.ElapsedMilliseconds);
    }

    private static AskOutcome Declined(string reason, RetrievalResult retrieved, long? tokensIn, long? tokensOut, long llmMs, Stopwatch total) =>
        new(new AnswerResult(DeclineMessage, [], Declined: true), reason, retrieved, tokensIn, tokensOut, llmMs, total.ElapsedMilliseconds);

    private static bool IsDecline(string text) =>
        text.Trim().Trim('`', '*', '.', '"', ' ').StartsWith(PromptBuilder.DeclineSentinel, StringComparison.OrdinalIgnoreCase);

    /// <summary>Models may inline their chain of thought; it must never reach the caller (see ModelOutput).</summary>
    private static string Clean(string text) => ModelOutput.Clean(text);

    [GeneratedRegex(PromptBuilder.DeclineSentinel)]
    private static partial Regex Sentinel();

}
