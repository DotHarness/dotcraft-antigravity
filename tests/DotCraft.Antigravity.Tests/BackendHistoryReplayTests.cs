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
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "final_probe")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", late)]),
            new(ChatRole.User, current)
        ];

        var first = await fixture.Client.GetResponseAsync(history, options).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ChatFinishReason.Stop, first.FinishReason);
        var capture = fixture.Capture;
        Assert.Null(capture.GetProperty("resume").GetString());
        Assert.Equal(summary ? 0 : 1, capture.GetProperty("mcpServerCount").GetInt32());
        var prompt = capture.GetProperty("input").GetProperty("message").GetProperty("content").GetString()!;
        Assert.Contains(early, prompt);
        Assert.DoesNotContain("private reasoning", prompt);
        Assert.Contains("initial_probe", prompt);
        Assert.Contains(middle, prompt);
        Assert.Contains("final_probe", prompt);
        Assert.Contains(late, prompt);
        Assert.Contains(current, prompt);

        if (summary) return;

        await fixture.RestartAsync();
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.User, "Report the next finding."));
        var next = await fixture.Client.GetResponseAsync(history, options).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(first.ResponseId, next.ResponseId);
        var resumed = Assert.Single(fixture.Files("capture-*.json"), c => c.GetProperty("resume").GetString() == first.ResponseId);
        Assert.Equal("Report the next finding.", resumed.GetProperty("input").GetProperty("message").GetProperty("content").GetString());
    }
}
