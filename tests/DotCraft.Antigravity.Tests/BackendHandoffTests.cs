using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendHandoffTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdHandoffResumesNativeConversationOnlyInTheSameAgentMode(bool switchToDefault)
    {
        await using var fixture = new BackendFixture(idleTimeoutSeconds: 120);
        using var scope = BackendFixture.Conversation();
        const string archivedCall = "archive_probe";
        const string archivedResult = "archive-only-evidence";
        const string recentCall = "current_probe";
        const string recentResult = "current-check-result";
        const string recentProgress = "The checks are complete. Publishing is next.";
        const string currentInput = "Continue with the next step.";
        const string nextInput = "Confirm the final status.";
        const string instructions = "Keep the summary brief.";
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, instructions),
            new(ChatRole.User, "Inspect the initial state."),
            new(ChatRole.Assistant, [new FunctionCallContent("call-archive", archivedCall)]),
            new(ChatRole.Tool, [new FunctionResultContent("call-archive", new string('x', 48 * 1024) + archivedResult)]),
            new(ChatRole.User, "Check the current state."),
            new(ChatRole.Assistant, [new FunctionCallContent("call-recent", recentCall)]),
            new(ChatRole.Tool, [new FunctionResultContent("call-recent", recentResult)]),
            new(ChatRole.Assistant, recentProgress),
            new(ChatRole.User, currentInput)
        };

        var first = await fixture.Client.GetResponseAsync(history).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(ChatFinishReason.Stop, first.FinishReason);
        var conversationId = Assert.IsType<string>(first.ResponseId);
        var cold = fixture.Capture;
        var work = cold.GetProperty("cwd").GetString()!;
        var handoff = Path.Combine(work, "conversation-handoff.txt");
        var prompt = Input(cold);
        Assert.Contains(Path.GetFileName(handoff), prompt);
        Assert.DoesNotContain(archivedCall, prompt);
        Assert.DoesNotContain(archivedResult, prompt);
        Assert.Contains(recentCall, prompt);
        Assert.Contains(recentResult, prompt);
        Assert.Contains(recentProgress, prompt);
        Assert.Contains(currentInput, prompt);

        var archive = await File.ReadAllTextAsync(handoff);
        Assert.Contains(archivedCall, archive);
        Assert.Contains(archivedResult, archive);
        Assert.DoesNotContain(recentCall, archive);
        Assert.DoesNotContain(recentResult, archive);
        Assert.DoesNotContain(recentProgress, archive);
        Assert.DoesNotContain(currentInput, archive);
        AssertReadAccess(cold, handoff);
        Assert.Contains("tools: [view_file]", cold.GetProperty("agentMarkdown").GetString()!);

        var settings = switchToDefault
            ? AntigravitySettings.Read(JsonSerializer.Deserialize<JsonElement>("""{"useCustomAgent": false}"""))
            : null;
        await fixture.RestartAsync(settings);
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.User, nextInput));

        var next = await fixture.Client.GetResponseAsync(history).WaitAsync(TimeSpan.FromSeconds(15));

        var coldPid = cold.GetProperty("pid").GetInt32();
        var launch = Assert.Single(fixture.Files("capture-*.json"),
            capture => capture.GetProperty("pid").GetInt32() != coldPid);
        if (!switchToDefault)
        {
            Assert.Equal(conversationId, launch.GetProperty("resume").GetString());
            Assert.Equal(conversationId, next.ResponseId);
            Assert.Equal(work, launch.GetProperty("cwd").GetString());
            Assert.Equal(nextInput, Input(launch));
            AssertReadAccess(launch, handoff);
            Assert.Equal(archive, await File.ReadAllTextAsync(handoff));
            return;
        }

        Assert.NotEqual(conversationId, next.ResponseId);
        Assert.Equal(JsonValueKind.Null, launch.GetProperty("resume").ValueKind);
        Assert.Equal(JsonValueKind.Null, launch.GetProperty("agentMarkdown").ValueKind);
        Assert.Contains(instructions, launch.GetProperty("rulesMarkdown").GetString()!);
        Assert.DoesNotContain("--agent", launch.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()));
        var newWork = launch.GetProperty("cwd").GetString()!;
        Assert.NotEqual(work, newWork);
        var newHandoff = Path.Combine(newWork, Path.GetFileName(handoff));
        Assert.Contains(archivedResult, await File.ReadAllTextAsync(newHandoff));
        var newPrompt = Input(launch);
        Assert.Contains(newHandoff.Replace('\\', '/'), newPrompt.Replace('\\', '/'));
        Assert.Contains(recentResult, newPrompt);
        Assert.Contains(nextInput, newPrompt);
        AssertReadAccess(launch, newHandoff);
    }

    [Fact]
    public void FileReadMustTargetExactlyTheAuthorizedHandoff()
    {
        var work = Path.Combine(Path.GetTempPath(), "antigravity-policy-work");
        var path = Path.Combine(work, "conversation-handoff.txt");
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { path };
        var tools = new AntigravityTools([]);
        AntigravityAcpToolPolicy.ToolDetails ReadStep(string name, object input) =>
            new(name, default, JsonSerializer.SerializeToElement(input), default);

        Assert.True(AntigravityAcpToolPolicy.Allows(ReadStep("read_file", new { Path = path }), tools, paths, work));
        Assert.True(AntigravityAcpToolPolicy.Allows(ReadStep("read_file", new { Path = "conversation-handoff.txt" }), tools, paths, work));
        Assert.True(AntigravityAcpToolPolicy.Allows(ReadStep("view_file", new { AbsolutePath = path }), tools, paths, work));
        Assert.True(AntigravityAcpToolPolicy.Allows(ReadStep("read_file", new { Path = "AGENTS.md" }), tools, paths, work));
        Assert.True(AntigravityAcpToolPolicy.Allows(ReadStep("read_file", new { Path = Path.Combine(work, "AGENTS.md") }), tools, paths, work));
        Assert.False(AntigravityAcpToolPolicy.Allows(ReadStep("read_file", new { Path = path + ".other" }), tools, paths, work));
        Assert.False(AntigravityAcpToolPolicy.Allows(ReadStep("read_file", new { Path = "../escape.txt" }), tools, paths, work));
    }

    private static string Input(JsonElement capture) =>
        capture.GetProperty("input").GetProperty("message").GetProperty("content").GetString()!;

    private static void AssertReadAccess(JsonElement capture, string path)
    {
        var readRules = capture.GetProperty("settings").GetProperty("permissions").GetProperty("allow")
            .EnumerateArray()
            .Select(rule => rule.GetString()!.Replace('\\', '/'))
            .Where(rule => rule.StartsWith("read_file(", StringComparison.Ordinal)
                || rule.StartsWith("view_file(", StringComparison.Ordinal))
            .ToArray();
        var exactPath = path.Replace('\\', '/');
        var expectedRules = new[] { $"read_file({exactPath})", $"view_file({exactPath})" };
        Assert.Equal(expectedRules.Order(), readRules.Order());
    }
}
