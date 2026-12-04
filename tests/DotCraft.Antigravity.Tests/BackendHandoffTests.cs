using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendHandoffTests
{
    [Fact]
    public async Task OlderHistoryRemainsAvailableByMcpAfterNativeResume()
    {
        await using var fixture = new BackendFixture(idleTimeoutSeconds: 120);
        using var scope = BackendFixture.Conversation();
        var history = History();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string value) => value, "probe")] };

        var first = await fixture.Client.GetResponseAsync(history, options).WaitAsync(TimeSpan.FromSeconds(15));
        var capture = fixture.Capture;
        var prompt = capture.GetProperty("input").GetProperty("message").GetProperty("content").GetString()!;
        var index = Assert.Single(Regex.Matches(prompt, @"\b[a-f0-9]{32}\b")).Value;
        Assert.DoesNotContain("archive_probe", prompt);
        Assert.DoesNotContain("archive-only-evidence", prompt);
        Assert.Contains("current_probe", prompt);
        Assert.Contains("current-check-result", prompt);
        Assert.Contains("Continue with the next step.", prompt);

        await fixture.RestartAsync();
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.User, $"read-handoff {index}"));
        var next = await fixture.Client.GetResponseAsync(history, options).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(first.ResponseId, next.ResponseId);
        Assert.Contains("archive_probe", next.Text);
        Assert.DoesNotContain("current_probe", next.Text);
        var reopened = Assert.Single(fixture.Files("capture-*.json"), c => c.GetProperty("resume").GetString() == first.ResponseId);
        Assert.Equal($"read-handoff {index}", reopened.GetProperty("input").GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestrictedToolModeDoesNotAdvertiseHistoryLookup(bool specificTool)
    {
        await using var fixture = new BackendFixture();
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((string value) => value, "probe")],
            ToolMode = specificTool ? ChatToolMode.RequireSpecific("probe") : ChatToolMode.None
        };

        var response = await fixture.Client.GetResponseAsync(History(), options).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        var capture = fixture.Capture;
        var prompt = capture.GetProperty("input").GetProperty("message").GetProperty("content").GetString()!;
        Assert.DoesNotContain(AntigravityHandoff.ToolName, prompt);
        Assert.Contains("current-check-result", prompt);
        var snapshots = fixture.Files("tools-*.json");
        if (specificTool)
        {
            var declared = Assert.Single(snapshots).GetProperty("result").GetProperty("tools").EnumerateArray();
            Assert.Equal("probe", Assert.Single(declared).GetProperty("name").GetString());
        }
        else
        {
            Assert.Empty(snapshots);
        }
    }

    private static List<ChatMessage> History() =>
    [
        new(ChatRole.User, "Inspect the initial state."),
        new(ChatRole.Assistant, [new FunctionCallContent("call-archive", "archive_probe")]),
        new(ChatRole.Tool, [new FunctionResultContent("call-archive", new string('x', AntigravityHandoff.DefaultInlineBytes + 16 * 1024) + "archive-only-evidence")]),
        new(ChatRole.User, "Check the current state."),
        new(ChatRole.Assistant, [new FunctionCallContent("call-recent", "current_probe")]),
        new(ChatRole.Tool, [new FunctionResultContent("call-recent", "current-check-result")]),
        new(ChatRole.Assistant, "The checks are complete."),
        new(ChatRole.User, "Continue with the next step.")
    ];
}
