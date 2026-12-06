using System.Text.Json;
using Microsoft.Extensions.AI;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Infrastructure.Privacy;

namespace WarehouseAssistant.Tests;

/// <summary>
/// In a tool-calling loop, data from the database travels to the provider inside the conversation: the model's call arguments
/// go out, and the tool's RESULT is sent back for the next step. Both must be redacted like a user's question, and anything the
/// layer cannot inspect must still be refused.
/// </summary>
public class ToolRedactionTests
{
    private static readonly RegexPiiRedactor Redactor = new();

    private static (RedactingChatClient Client, FakeChatClient Inner) Build()
    {
        var inner = new FakeChatClient("ok");
        return (new RedactingChatClient(inner, Redactor), inner);
    }

    [Fact]
    public async Task A_tool_result_is_redacted_before_it_is_sent_back_to_the_provider()
    {
        var (client, inner) = Build();
        var json = JsonSerializer.SerializeToElement(new { orderNumber = "ORD-100245", contact = "buyer@example.com", phone = "+20 100 123 4567", units = 12 });
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Where is ORD-100245?"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_1", "get_order_status", new Dictionary<string, object?> { ["orderNumber"] = "ORD-100245" })]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", json)]),
        };

        await client.GetResponseAsync(messages);

        var sentResult = inner.LastMessages[2].Contents.OfType<FunctionResultContent>().Single();
        var text = Assert.IsType<string>(sentResult.Result);
        Assert.DoesNotContain("buyer@example.com", text);
        Assert.DoesNotContain("123 4567", text);
        Assert.Contains("[EMAIL_1]", text);
        Assert.Contains("[PHONE_1]", text);
        Assert.Contains("ORD-100245", text);                 // ordinary data is untouched
        Assert.Equal("call_1", sentResult.CallId);            // and the call it answers is still identifiable
        Assert.Equal(ChatRole.Tool, inner.LastMessages[2].Role);
    }

    [Fact]
    public async Task A_string_tool_result_is_redacted_too()
    {
        var (client, inner) = Build();
        await client.GetResponseAsync([new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "Contact jane.doe@example.com")])]);

        var sent = Assert.IsType<string>(inner.LastMessages[0].Contents.OfType<FunctionResultContent>().Single().Result);
        Assert.Equal("Contact [EMAIL_1]", sent);
    }

    [Fact]
    public async Task Tool_call_arguments_the_model_produced_are_redacted_when_they_are_sent_back_in_the_history()
    {
        var (client, inner) = Build();
        var call = new FunctionCallContent("call_9", "find_orders",
            new Dictionary<string, object?> { ["customer"] = "jane.doe@example.com", ["max"] = 5 });

        await client.GetResponseAsync([new ChatMessage(ChatRole.Assistant, [call])]);

        var sent = inner.LastMessages[0].Contents.OfType<FunctionCallContent>().Single();
        Assert.Equal("call_9", sent.CallId);
        Assert.Equal("find_orders", sent.Name);
        Assert.Equal("[EMAIL_1]", ((JsonElement)sent.Arguments!["customer"]!).GetString());
        Assert.Equal(5, ((JsonElement)sent.Arguments["max"]!).GetInt32());   // non-sensitive values survive with their type
    }

    [Fact]
    public async Task The_callers_own_messages_are_not_modified()
    {
        var (client, _) = Build();
        var result = new FunctionResultContent("c", "mail jane.doe@example.com");
        var call = new FunctionCallContent("c", "t", new Dictionary<string, object?> { ["q"] = "jane.doe@example.com" });

        await client.GetResponseAsync([new ChatMessage(ChatRole.Assistant, [call]), new ChatMessage(ChatRole.Tool, [result])]);

        Assert.Equal("mail jane.doe@example.com", result.Result);
        Assert.Equal("jane.doe@example.com", call.Arguments!["q"]);
    }

    [Fact]
    public async Task The_models_earlier_reasoning_text_is_redacted_if_it_is_replayed()
    {
        var (client, inner) = Build();
        await client.GetResponseAsync([new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("the user is jane.doe@example.com")])]);

        Assert.Equal("the user is [EMAIL_1]", inner.LastMessages[0].Contents.OfType<TextReasoningContent>().Single().Text);
    }

    [Fact]
    public async Task A_call_with_no_arguments_and_a_null_result_are_handled()
    {
        var (client, inner) = Build();
        await client.GetResponseAsync([
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("a", "get_suppliers")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", null)]),
        ]);

        Assert.Null(inner.LastMessages[0].Contents.OfType<FunctionCallContent>().Single().Arguments);
        Assert.Equal("null", inner.LastMessages[1].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task Content_the_layer_cannot_inspect_is_still_refused()
    {
        var (client, inner) = Build();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, [new UriContent("https://example.com/secret.png", "image/png")])]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "application/pdf")])]));
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task The_audit_trail_records_what_was_actually_sent_for_calls_and_results_with_counts()
    {
        var (client, _) = Build();
        using var scope = AuditScope.Begin(out var trail);

        await client.GetResponseAsync([
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "find_orders", new Dictionary<string, object?> { ["customer"] = "x@example.com" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "{\"contact\":\"y@example.com\"}")]),
        ]);

        var call = Assert.Single(trail.Calls);
        Assert.Equal("chat", call.Kind);
        Assert.Contains(call.Sent, s => s.Contains("(tool call): find_orders") && s.Contains("[EMAIL_1]"));
        Assert.Contains(call.Sent, s => s.Contains("(tool result):") && s.Contains("[EMAIL_"));
        Assert.DoesNotContain(call.Sent, s => s.Contains("example.com"));
        Assert.Equal(2, call.Redactions["EMAIL"]);
    }

    [Fact]
    public async Task The_streaming_path_redacts_tool_content_as_well()
    {
        var (client, inner) = Build();
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "mail a@b.co")])])) { }

        Assert.Equal("mail [EMAIL_1]", inner.LastMessages[0].Contents.OfType<FunctionResultContent>().Single().Result);
    }
}
