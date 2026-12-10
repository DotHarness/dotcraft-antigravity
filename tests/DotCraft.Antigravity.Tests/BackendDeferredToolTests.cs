using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendDeferredToolTests
{
    [Fact]
    public async Task SearchActivatesHostToolWithoutChangingTheNativeToolListOrPrompt()
    {
        await using var fixture = new BackendFixture();
        using var scope = BackendFixture.Conversation();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var search = AIFunctionFactory.Create((string query) => $"Found an inventory tool for {query}.", "SearchTools");
        var target = AIFunctionFactory.Create(
            (string itemId, string[] fields) => $"{itemId}: {string.Join(", ", fields)}",
            "Inventory.Read-Item", "Read selected inventory fields.");
        var options = new ChatOptions { Tools = [search] };
        var history = new List<ChatMessage> { new(ChatRole.User, "discover inventory tool") };

        var first = await fixture.Client.GetResponseAsync(history, options, deadline.Token);
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        var searchCall = Assert.Single(first.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.Equal("SearchTools", searchCall.Name);
        var sessionId = Assert.IsType<string>(first.ResponseId);
        var pid = Assert.Single(fixture.ChatPids);
        var listed = Assert.Single(fixture.Files("tools-*.json")).GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "SearchTools", "dotcraft_call_discovered_tool" },
            listed.Where(name => name != AntigravityHandoff.ToolName).Order(StringComparer.Ordinal));

        var searchResult = await search.InvokeAsync(new AIFunctionArguments(searchCall.Arguments), deadline.Token);
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.Tool, [new FunctionResultContent(searchCall.CallId, searchResult)]));
        var activatedOptions = new ChatOptions { Tools = [search, target] };

        var second = await fixture.Client.GetResponseAsync(history, activatedOptions, deadline.Token);
        Assert.Equal(ChatFinishReason.ToolCalls, second.FinishReason);
        var targetCall = Assert.Single(second.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.Equal("Inventory.Read-Item", targetCall.Name);
        Assert.Equal(new[] { "fields", "itemId" }, targetCall.Arguments!.Keys.Order(StringComparer.Ordinal));

        var discovery = Assert.Single(fixture.Files($"deferred-search-{pid}.json"));
        var searchText = discovery.GetProperty("searchText").EnumerateArray().ToArray();
        Assert.Equal("Found an inventory tool for inventory.", searchText[0].GetString());
        using var metadata = JsonDocument.Parse(searchText[1].GetString()!);
        var discovered = Assert.Single(metadata.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal(target.Name, discovered.GetProperty("name").GetString());
        Assert.True(JsonElement.DeepEquals(target.JsonSchema, discovered.GetProperty("inputSchema")));
        Assert.Equal(listed.Order(StringComparer.Ordinal),
            discovery.GetProperty("listed").EnumerateArray().Select(name => name.GetString()).Order(StringComparer.Ordinal));

        var targetResult = await target.InvokeAsync(new AIFunctionArguments(targetCall.Arguments), deadline.Token);
        history.AddRange(second.Messages);
        history.Add(new(ChatRole.Tool, [new FunctionResultContent(targetCall.CallId, targetResult)]));

        var final = await fixture.Client.GetResponseAsync(history, activatedOptions, deadline.Token);
        Assert.Equal(ChatFinishReason.Stop, final.FinishReason);
        Assert.Equal("test-item: stock, warehouse", final.Text);
        Assert.Equal(sessionId, final.ResponseId);
        Assert.Single(fixture.Files("session-*.json"));
        Assert.Single(fixture.Files("prompt-*.json"));
    }
}
