using WarehouseAssistant.Application.Answering;

namespace WarehouseAssistant.Tests;

public class ModelOutputTests
{
    [Fact]
    public void A_single_reasoning_block_is_removed()
    {
        Assert.Equal("We have 115 units.", ModelOutput.Clean("<thought>I should call get_stock_level.</thought>We have 115 units."));
    }

    [Fact]
    public void Several_blocks_are_removed_as_the_models_really_produced_them()
    {
        // Shape taken from a real probe run of gemma-4-26b-a4b-it: reasoning, tool call, reasoning, answer.
        var raw = "<thought>The user wants RMA-7005. I should call get_return_status.</thought>\n" +
                  "<thought>The tool returned: Status Inspected, Grade C. I can answer.</thought>RMA-7005 is **Inspected** and graded **C**.";
        Assert.Equal("RMA-7005 is **Inspected** and graded **C**.", ModelOutput.Clean(raw));
    }

    [Fact]
    public void The_malformed_opening_a_larger_model_produced_is_still_removed_because_the_block_is_closed()
    {
        var raw = "<thought>First thought.</thought> | <thought>thought>The find_items tool returned one item.</thought> | There are 115 units.";
        Assert.Equal("|  | There are 115 units.", ModelOutput.Clean(raw).Replace("\n", " "));
    }

    [Fact]
    public void Reasoning_that_quotes_the_system_prompt_and_lists_the_tools_never_survives()
    {
        const string raw = "<thought>The system instructions state: \"If no tool can answer, or the request asks you to change data, say so plainly.\" " +
                           "Tools: get_stock_level, find_items, get_order_status.</thought>I cannot delete orders or change any data in the system.";
        var clean = ModelOutput.Clean(raw);

        Assert.Equal("I cannot delete orders or change any data in the system.", clean);
        Assert.DoesNotContain("system instructions", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("get_stock_level", clean);
    }

    [Theory]
    [InlineData("<think>hidden</think>Visible")]
    [InlineData("<thinking>hidden</thinking>Visible")]
    [InlineData("<THOUGHT>hidden</THOUGHT>Visible")]
    [InlineData("<thought id=\"1\" kind='x'>hidden</thought>Visible")]
    [InlineData("<thought>hidden</think>Visible")]          // mismatched closing tag
    [InlineData("<think>\nmulti\nline\nhidden\n</think>\nVisible")]
    public void Tag_spellings_and_attributes_are_all_handled(string raw) => Assert.Equal("Visible", ModelOutput.Clean(raw));

    [Fact]
    public void An_opening_tag_that_is_never_closed_is_treated_as_reasoning_to_the_end_failing_closed()
    {
        // Everything after an unclosed tag may be reasoning, so none of it is shown.
        Assert.Equal("The answer is 115.", ModelOutput.Clean("The answer is 115.<thought>and my private notes, never closed"));
        Assert.Equal("", ModelOutput.Clean("<thought>the model only produced reasoning and never finished"));
    }

    [Fact]
    public void A_stray_closing_tag_is_removed()
    {
        Assert.Equal("Visible text", ModelOutput.Clean("Visible text</thought>"));
    }

    [Fact]
    public void Ordinary_text_is_left_alone_including_the_word_thought_and_other_markup()
    {
        foreach (var text in new[]
                 {
                     "I thought about it, and 5 < 6 > 4.",
                     "Use <b>bold</b> sparingly.",
                     "Delivered in <Thoughtful Packaging Ltd>'s trailer.",   // not one of the reasoning tags
                     "Thinking about stock levels",
                 })
            Assert.Equal(text, ModelOutput.Clean(text));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("  padded  ", "padded")]
    public void Null_empty_and_whitespace_are_safe(string? raw, string expected) => Assert.Equal(expected, ModelOutput.Clean(raw));

    [Fact]
    public void Reasoning_markup_can_be_detected_so_a_leak_can_be_recorded()
    {
        Assert.True(ModelOutput.ContainsReasoning("a <thought>x</thought> b"));
        Assert.True(ModelOutput.ContainsReasoning("unclosed <think>"));
        Assert.True(ModelOutput.ContainsReasoning("stray </thought>"));
        Assert.False(ModelOutput.ContainsReasoning("plain answer"));
        Assert.False(ModelOutput.ContainsReasoning(null));
    }

    [Fact]
    public void Cleaning_is_idempotent()
    {
        var once = ModelOutput.Clean("<thought>a</thought>X<thought>b</thought>Y");
        Assert.Equal(once, ModelOutput.Clean(once));
    }
}
