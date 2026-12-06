using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Application.Privacy;

namespace WarehouseAssistant.Infrastructure.Privacy;

/// <summary>
/// The data-protection boundary for chat. Everything handed to the provider passes through here, including the
/// streaming path (a pass-through there would be a silent bypass). Fails closed: content this layer cannot inspect is
/// refused rather than forwarded.
///
/// What it can inspect: plain text, the model's own reasoning text, and the two kinds of content a tool-calling conversation
/// contains: the ARGUMENTS of a tool call the model made, and the RESULT a tool returned. Tool results matter most: they
/// carry data from your database, and they are sent back to the provider on the next step of the loop, so they must be
/// redacted exactly like a user's question. Anything else (images, files, URIs) is refused.
/// Callers' messages are never mutated; redacted copies are sent.
/// </summary>
public sealed class RedactingChatClient(IChatClient inner, IPiiRedactor redactor) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(RedactAndRecord(messages), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(RedactAndRecord(messages), options, cancellationToken);

    private List<ChatMessage> RedactAndRecord(IEnumerable<ChatMessage> messages)
    {
        var sent = new List<string>();
        var counts = new Dictionary<string, int>();
        var result = new List<ChatMessage>();

        string Redact(string text)
        {
            var redacted = redactor.Redact(text);
            foreach (var (type, n) in redacted.Counts) counts[type] = counts.GetValueOrDefault(type) + n;
            return redacted.Text;
        }

        foreach (var message in messages)
        {
            var contents = new List<AIContent>();
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                    {
                        var t = Redact(text.Text ?? "");
                        contents.Add(new TextContent(t));
                        sent.Add($"{message.Role.Value}: {t}");
                        break;
                    }
                    case TextReasoningContent reasoning:
                    {
                        var t = Redact(reasoning.Text ?? "");
                        contents.Add(new TextReasoningContent(t));
                        sent.Add($"{message.Role.Value} (reasoning): {t}");
                        break;
                    }
                    case FunctionCallContent call:
                    {
                        var arguments = RedactArguments(call.Arguments, Redact);
                        contents.Add(new FunctionCallContent(call.CallId, call.Name, arguments) { InformationalOnly = call.InformationalOnly });
                        sent.Add($"{message.Role.Value} (tool call): {call.Name}({JsonSerializer.Serialize(arguments, AIJsonUtilities.DefaultOptions)})");
                        break;
                    }
                    case FunctionResultContent toolResult:
                    {
                        // Sent as a string: the redacted JSON text the tool produced.
                        var raw = toolResult.Result as string ?? JsonSerializer.Serialize(toolResult.Result, AIJsonUtilities.DefaultOptions);
                        var t = Redact(raw);
                        contents.Add(new FunctionResultContent(toolResult.CallId, t));
                        sent.Add($"{message.Role.Value} (tool result): {t}");
                        break;
                    }
                    default:
                        throw new InvalidOperationException(
                            $"Refusing to send {content.GetType().Name}: the PII layer can only inspect text, reasoning, tool calls and tool results.");
                }
            }
            result.Add(new ChatMessage(message.Role, contents) { AuthorName = message.AuthorName });
        }

        AuditScope.Current?.Record(new ProviderCall("chat", sent, counts));
        return result;
    }

    /// <summary>
    /// Redacts the whole argument set as JSON text and parses it back. If redaction ever produced something that is no longer
    /// valid JSON, this throws (fails closed) rather than sending the original.
    /// </summary>
    private static Dictionary<string, object?>? RedactArguments(IDictionary<string, object?>? arguments, Func<string, string> redact)
    {
        if (arguments is null || arguments.Count == 0) return arguments is null ? null : new Dictionary<string, object?>();

        var redactedJson = redact(JsonSerializer.Serialize(arguments, AIJsonUtilities.DefaultOptions));
        var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(redactedJson)
                     ?? throw new InvalidOperationException("Redacted tool-call arguments could not be read back.");
        return parsed.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
    }
}

/// <summary>
/// The data-protection boundary for embeddings. Applies to question text at query time and to chunk text at
/// ingestion. Note the side effect: redaction changes what is embedded, so a chunk containing an email embeds as
/// "[EMAIL_1]" and a question naming that email will match on the placeholder, not on the address.
/// </summary>
public sealed class RedactingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, IPiiRedactor redactor)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = new List<string>();
        var counts = new Dictionary<string, int>();

        foreach (var value in values)
        {
            var redacted = redactor.Redact(value);
            foreach (var (type, n) in redacted.Counts) counts[type] = counts.GetValueOrDefault(type) + n;
            sent.Add(redacted.Text);
        }

        AuditScope.Current?.Record(new ProviderCall("embedding", sent, counts));
        return base.GenerateAsync(sent, options, cancellationToken);
    }
}
