namespace LLMTray.Core.Chat;

/// <summary>How much a thinking model may think (Mac adr/0022): one setting for every chat.</summary>
public enum ThinkingEffort { Off, Low, Medium, High }

/// <summary>What a model's chat template offers.</summary>
public enum ThinkingStyle
{
    /// <summary>Doesn't think, or nothing to steer: no picker.</summary>
    None,
    /// <summary>Thinks in a reasoning block (Qwen 3.5, Gemma 4, Nemotron, LFM2.5 Thinking): Off by the template's switch, Low and Medium by a budget.</summary>
    Budget,
    /// <summary>Thinks in a reasoning block with no switch in its template: Off too is a budget, of nothing.</summary>
    BudgetOnly,
    /// <summary>Its own effort levels (gpt-oss's reasoning_effort).</summary>
    Levels,
    /// <summary>
    /// Its own effort levels, one of them off and none medium (Qwen 4: xhigh, high, low, off).
    /// The template rejects any other level, and a level that disagrees with enable_thinking,
    /// which llama-server sets to true unless the request says otherwise.
    /// </summary>
    OffLevels,
    /// <summary>Its own effort levels with neither off nor medium (Mistral 5 Nano: low, high, max); the template rejects any other.</summary>
    LowHighLevels,
}

/// <summary>
/// The effort as request fields (Mac Thinking). The budget is llama-server's
/// own per-request <c>thinking_budget_tokens</c>: at the budget it closes
/// the reasoning with a message and the model answers.
/// </summary>
public static class Thinking
{
    /// <summary>Reasoning tokens at most for Low and Medium.</summary>
    public static int? Budget(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => 512,
        ThinkingEffort.Medium => 2048,
        _ => null,
    };

    /// <summary>What the model reads where its thinking is cut off.</summary>
    public const string CutOffMessage = "I have to answer now.";

    /// <summary>The line before the latest user message at Low and Medium, so the model plans a short thought; never saved.</summary>
    public static string Note(int budget) =>
        $"[App note, not the user's words: the user chose a short reasoning effort -- think at most about {budget} tokens, then answer. Your thinking is cut off there.]";

    /// <summary>The template's style; none without one.</summary>
    public static ThinkingStyle Style(string? chatTemplate)
    {
        if (string.IsNullOrEmpty(chatTemplate)) return ThinkingStyle.None;
        if (chatTemplate.Contains("reasoning_effort", StringComparison.Ordinal))
        {
            if (Quoted(chatTemplate, "medium")) return ThinkingStyle.Levels;
            if (Quoted(chatTemplate, "off")) return ThinkingStyle.OffLevels;
            // It names its levels, and medium isn't one; a template that only passes the level on takes any.
            return Quoted(chatTemplate, "low") && Quoted(chatTemplate, "high") ? ThinkingStyle.LowHighLevels : ThinkingStyle.Levels;
        }
        if (chatTemplate.Contains("enable_thinking", StringComparison.Ordinal)) return ThinkingStyle.Budget;
        foreach (var marker in new[] { "<think>", "<|channel>", "<|think" })
        {
            if (chatTemplate.Contains(marker, StringComparison.Ordinal)) return ThinkingStyle.BudgetOnly;
        }
        return ThinkingStyle.None;
    }

    static bool Quoted(string template, string word) =>
        template.Contains($"'{word}'", StringComparison.Ordinal) || template.Contains($"\"{word}\"", StringComparison.Ordinal);

    /// <summary>The efforts the picker offers: Qwen 4 has no medium, Mistral 5 no off either.</summary>
    public static IReadOnlyList<ThinkingEffort> Offered(ThinkingStyle style) => style switch
    {
        ThinkingStyle.OffLevels => [ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High],
        ThinkingStyle.LowHighLevels => [ThinkingEffort.Low, ThinkingEffort.High],
        _ => Enum.GetValues<ThinkingEffort>(),
    };

    /// <summary>The effort that's sent, as the picker shows it: a level the model doesn't have is Low.</summary>
    public static ThinkingEffort Effective(ThinkingStyle style, ThinkingEffort effort) =>
        Offered(style).Contains(effort) ? effort : ThinkingEffort.Low;

    /// <summary>The fields for the app's own one-shot requests (titles): as little thinking as the template allows.</summary>
    public static System.Text.Json.Nodes.JsonObject OneShotKwargs(ThinkingStyle style) => style switch
    {
        ThinkingStyle.Levels or ThinkingStyle.LowHighLevels => new() { ["enable_thinking"] = false, ["reasoning_effort"] = "low" },
        // Both said: a level from the server's own default beside enable_thinking false is an error.
        ThinkingStyle.OffLevels => new() { ["enable_thinking"] = false, ["reasoning_effort"] = "off" },
        _ => new() { ["enable_thinking"] = false },
    };

    /// <summary>Whether the server's budget steers it.</summary>
    public static bool UsesBudget(ThinkingStyle style) => style is ThinkingStyle.Budget or ThinkingStyle.BudgetOnly;

    /// <summary>The budget to tell the model, for a budget model at Low or Medium.</summary>
    public static int? BudgetToTell(ThinkingStyle style, ThinkingEffort effort) => UsesBudget(style) ? Budget(effort) : null;

    /// <summary>
    /// The request's fields: Off is the template's switch alone (a budget of nothing where
    /// there's no switch: nothing else stops the thinking); High sends nothing.
    /// No budget of 0 at Off: Gemma 4's template doesn't close the thought after a
    /// tool's answer, a budget of 0 closes the one the model starts at once, and the
    /// model then reasons on in the answer. Unbudgeted, that thought stays a thought.
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject Fields(ThinkingStyle style, ThinkingEffort effort)
    {
        var o = new System.Text.Json.Nodes.JsonObject();
        switch (style, effort)
        {
            case (ThinkingStyle.Budget, ThinkingEffort.Off):
                o["chat_template_kwargs"] = new System.Text.Json.Nodes.JsonObject { ["enable_thinking"] = false };
                break;
            case (ThinkingStyle.BudgetOnly, ThinkingEffort.Off):
                o["thinking_budget_tokens"] = 0;
                break;
            case (ThinkingStyle.Budget or ThinkingStyle.BudgetOnly, ThinkingEffort.Low or ThinkingEffort.Medium):
                o["thinking_budget_tokens"] = Budget(effort);
                o["reasoning_budget_message"] = CutOffMessage;
                break;
            case (ThinkingStyle.Levels, _):
                o["chat_template_kwargs"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["reasoning_effort"] = effort switch { ThinkingEffort.Medium => "medium", ThinkingEffort.High => "high", _ => "low" },
                };
                break;
            case (ThinkingStyle.LowHighLevels, _):
                o["chat_template_kwargs"] = new System.Text.Json.Nodes.JsonObject { ["reasoning_effort"] = effort == ThinkingEffort.High ? "high" : "low" };
                break;
            case (ThinkingStyle.OffLevels, _):
                // No medium among them: Medium is low. enable_thinking is said too: llama-server
                // sets it to true otherwise, and the template rejects true beside off (llama.cpp#33743).
                o["chat_template_kwargs"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["enable_thinking"] = effort != ThinkingEffort.Off,
                    ["reasoning_effort"] = effort switch { ThinkingEffort.Off => "off", ThinkingEffort.High => "high", _ => "low" },
                };
                break;
        }
        return o;
    }
}
