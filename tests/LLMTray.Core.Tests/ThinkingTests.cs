using LLMTray.Core.Chat;
using Xunit;

namespace LLMTray.Core.Tests;

public sealed class ThinkingTests
{
    [Fact]
    public void StylesComeFromTheTemplate()
    {
        Assert.Equal(ThinkingStyle.None, Thinking.Style(null));
        Assert.Equal(ThinkingStyle.None, Thinking.Style("{{ messages }}"));
        Assert.Equal(ThinkingStyle.Budget, Thinking.Style("{% if enable_thinking %}<think>{% endif %}"));
        Assert.Equal(ThinkingStyle.BudgetOnly, Thinking.Style("<|channel>thought"));
        Assert.Equal(ThinkingStyle.Levels, Thinking.Style("Reasoning: {{ reasoning_effort }}"));
        Assert.Equal(ThinkingStyle.OffLevels, Thinking.Style("{%- if reasoning_effort not in ('xhigh', 'high', 'low', 'off') -%}"));
        // An off beside a medium isn't Qwen 4's set: the levels as before.
        // Mistral 5 Nano rejects medium and has no off.
        Assert.Equal(ThinkingStyle.LowHighLevels, Thinking.Style("{%- set effort = reasoning_effort | default('high', true) -%}{%- if effort not in ['low', 'high', 'max'] -%}"));
        foreach (var (effort, sent) in new[] { (ThinkingEffort.Off, "low"), (ThinkingEffort.Low, "low"), (ThinkingEffort.Medium, "low"), (ThinkingEffort.High, "high") })
        {
            Assert.Equal(sent, Thinking.Fields(ThinkingStyle.LowHighLevels, effort)["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
        }
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.High], Thinking.Offered(ThinkingStyle.LowHighLevels));
        Assert.Equal(ThinkingEffort.Low, Thinking.Effective(ThinkingStyle.LowHighLevels, ThinkingEffort.Off));
        Assert.Equal("low", Thinking.OneShotKwargs(ThinkingStyle.LowHighLevels)["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(ThinkingStyle.Levels, Thinking.Style("{# 'off' #} {{ reasoning_effort | default('medium') }}"));
    }

    [Fact]
    public void EffortsBecomeRequestFields()
    {
        Assert.Empty(Thinking.Fields(ThinkingStyle.Budget, ThinkingEffort.High));
        Assert.Empty(Thinking.Fields(ThinkingStyle.None, ThinkingEffort.Off));
        var off = Thinking.Fields(ThinkingStyle.Budget, ThinkingEffort.Off);
        Assert.False(off["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.False(off.ContainsKey("thinking_budget_tokens"));
        // No switch in the template: only a budget of nothing turns it off.
        var unswitched = Thinking.Fields(ThinkingStyle.BudgetOnly, ThinkingEffort.Off);
        Assert.Equal(0, unswitched["thinking_budget_tokens"]!.GetValue<int>());
        Assert.False(unswitched.ContainsKey("chat_template_kwargs"));
        Assert.Equal(2048, Thinking.Fields(ThinkingStyle.BudgetOnly, ThinkingEffort.Medium)["thinking_budget_tokens"]!.GetValue<int>());
        Assert.Equal(512, Thinking.Fields(ThinkingStyle.Budget, ThinkingEffort.Low)["thinking_budget_tokens"]!.GetValue<int>());
        Assert.Equal("low", Thinking.Fields(ThinkingStyle.Levels, ThinkingEffort.Off)["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
        // Qwen 4: off is its own level, and there's no medium.
        var qwenOff = Thinking.Fields(ThinkingStyle.OffLevels, ThinkingEffort.Off)["chat_template_kwargs"]!;
        Assert.Equal("off", qwenOff["reasoning_effort"]!.GetValue<string>());
        // Said, or llama-server's true clashes with off.
        Assert.False(qwenOff["enable_thinking"]!.GetValue<bool>());
        Assert.True(Thinking.Fields(ThinkingStyle.OffLevels, ThinkingEffort.Low)["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("off", Thinking.OneShotKwargs(ThinkingStyle.OffLevels)["reasoning_effort"]!.GetValue<string>());
        Assert.Equal("low", Thinking.OneShotKwargs(ThinkingStyle.Levels)["reasoning_effort"]!.GetValue<string>());
        Assert.Null(Thinking.OneShotKwargs(ThinkingStyle.Budget)["reasoning_effort"]);
        Assert.DoesNotContain(ThinkingEffort.Medium, Thinking.Offered(ThinkingStyle.OffLevels));
        Assert.Equal(ThinkingEffort.Low, Thinking.Effective(ThinkingStyle.OffLevels, ThinkingEffort.Medium));
        Assert.Equal(ThinkingEffort.Medium, Thinking.Effective(ThinkingStyle.Levels, ThinkingEffort.Medium));
        Assert.Equal("low", Thinking.Fields(ThinkingStyle.OffLevels, ThinkingEffort.Medium)["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
        Assert.Equal("high", Thinking.Fields(ThinkingStyle.OffLevels, ThinkingEffort.High)["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
        Assert.Null(Thinking.BudgetToTell(ThinkingStyle.OffLevels, ThinkingEffort.Low));
        Assert.Equal(2048, Thinking.BudgetToTell(ThinkingStyle.Budget, ThinkingEffort.Medium));
        Assert.Null(Thinking.BudgetToTell(ThinkingStyle.Levels, ThinkingEffort.Medium));
    }
}
