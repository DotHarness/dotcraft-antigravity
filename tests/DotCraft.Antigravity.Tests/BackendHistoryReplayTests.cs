using System.Text.Json;
using DotCraft.Agents;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendHistoryReplayTests
{
    [Theory]
    [InlineData(ProviderRequestKind.Compaction)]
    [InlineData(ProviderRequestKind.Turn)]
    public async Task ColdPromptIncludesTheEntireLargeHistoryInline(ProviderRequestKind kind)
    {
        await using var fixture = new BackendFixture();
        using var scope = BackendFixture.Conversation(kind: kind);
        var summary = kind == ProviderRequestKind.Compaction;
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(() => "ok", "probe")],
            ToolMode = summary ? ChatToolMode.None : ChatToolMode.Auto
        };

        const string early = "Initial inspection found a mismatch.";
        var middle = new string('a', 270 * 1024) + "middle inspection evidence";
        var late = new string('b', 270 * 1024) + "final inspection evidence";
        var current = summary ? "Summarize the findings." : "Continue the investigation.";
        List<ChatMessage> history =
        [
            new(ChatRole.User, early),
            new(ChatRole.Assistant, [new TextReasoningContent("private reasoning"), new FunctionCallContent("c1", "initial_probe")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", middle)]),
            new(ChatRole.User, "Inspect the final result."),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "final_probe")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", late)]),
            new(ChatRole.Assistant, "Latest finding confirmed."),
            new(ChatRole.User, current)
        ];

        var first = await fixture.Client.GetResponseAsync(history, options).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ChatFinishReason.Stop, first.FinishReason);
        var capture = fixture.Capture;
        Assert.Null(capture.GetProperty("resume").GetString());
        Assert.Equal(summary ? 0 : 1, capture.GetProperty("mcpServerCount").GetInt32());
        var prompt = capture.GetProperty("input").GetProperty("message").GetProperty("content").GetString()!;
        Assert.DoesNotContain("private reasoning", prompt);
        Assert.Contains(middle, prompt, StringComparison.Ordinal);
        Assert.Contains(late, prompt, StringComparison.Ordinal);
        Assert.Contains("initial_probe", prompt);
        Assert.Contains("final_probe", prompt);
        var retainedPrefix = prompt[..1024];
        Assert.Contains(current, retainedPrefix);
        Assert.Contains("Inspect the final result.", retainedPrefix);
        Assert.Contains("Latest finding confirmed.", retainedPrefix);
        Assert.Contains(early, retainedPrefix);

        if (summary) return;

        await fixture.RestartAsync();
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.User, "Report the next finding."));
        var next = await fixture.Client.GetResponseAsync(history, options).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(first.ResponseId, next.ResponseId);
        var resumed = Assert.Single(fixture.Files("capture-*.json"), c => c.GetProperty("resume").GetString() == first.ResponseId);
        Assert.Equal("Report the next finding.", resumed.GetProperty("input").GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EquivalentRelayInputsKeepTheSession(bool restart)
    {
        await using var fixture = new BackendFixture();
        using var scope = BackendFixture.Conversation();
        var options = BackendSamplingTests.Options();
        options.Tools!.Add(AIFunctionFactory.CreateDeclaration("Inspect", "Inspect a value",
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""")));
        options.Instructions = "First";
        var history = new List<ChatMessage> { new(ChatRole.System, "Second"), new(ChatRole.User, "hello") };
        var first = await fixture.Client.GetResponseAsync(history, options);
        if (restart) await fixture.RestartAsync();

        using var next = BackendFixture.Conversation(turn: "next");
        options.Instructions = "First\n\nSecond";
        options.Tools[^1] = AIFunctionFactory.CreateDeclaration("Inspect", "Inspect a value",
            JsonSerializer.Deserialize<JsonElement>("""{"properties":{},"type":"object"}"""));
        options.Tools = options.Tools.Reverse().ToList();
        history.RemoveAt(0);
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.User, "next question"));
        var response = await fixture.Client.GetResponseAsync(history, options);
        Assert.Equal(first.ResponseId, response.ResponseId);
        Assert.Contains(fixture.Files("prompt-*.json"), capture =>
            capture.GetProperty("input").GetProperty("message").GetProperty("content").GetString() == "next question");
    }
}
