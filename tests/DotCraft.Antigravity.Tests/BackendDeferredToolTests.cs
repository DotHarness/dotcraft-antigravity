using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendDeferredToolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchKeepsTheNativeSessionAndDiscoveredToolAcrossTurns(bool restart)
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
        var searchCall = Assert.Single(first.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.Equal("SearchTools", searchCall.Name);
        var sessionId = Assert.IsType<string>(first.ResponseId);
        var pid = Assert.Single(fixture.ChatPids);
        var listed = Assert.Single(fixture.Files("tools-*.json")).GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "SearchTools", "dotcraft_call_discovered_tool" },
            listed.Order(StringComparer.Ordinal));

        var searchResult = await search.InvokeAsync(new AIFunctionArguments(searchCall.Arguments), deadline.Token);
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.Tool, [new FunctionResultContent(searchCall.CallId, searchResult)]));
        var activatedOptions = new ChatOptions { Tools = [search, target] };

        var second = await fixture.Client.GetResponseAsync(history, activatedOptions, deadline.Token);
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
        Assert.Equal("test-item: stock, warehouse", final.Text);
        Assert.Equal(sessionId, final.ResponseId);
        Assert.Single(fixture.Files("prompt-*.json"));

        if (restart)
            await fixture.RestartAsync();
        using var next = BackendFixture.Conversation(turn: "next");
        history.AddRange(final.Messages);
        history.Add(new(ChatRole.User, "check inventory again"));
        var followUp = await fixture.Client.GetResponseAsync(history, activatedOptions, deadline.Token);
        var repeated = Assert.Single(followUp.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal(target.Name, repeated.Name);
        history.AddRange(followUp.Messages);
        history.Add(new(ChatRole.Tool, [new FunctionResultContent(repeated.CallId, "updated stock")]));
        var completed = await fixture.Client.GetResponseAsync(history, activatedOptions, deadline.Token);
        Assert.Equal("updated stock", completed.Text);
        Assert.Equal(sessionId, completed.ResponseId);
        Assert.Equal(restart ? 2 : 1, fixture.ChatPids.Length);

        using var reset = BackendFixture.Conversation(turn: "reset");
        history.AddRange(completed.Messages);
        history.Add(new(ChatRole.User, "check inventory again"));
        var original = await fixture.Client.GetResponseAsync(history, options, deadline.Token);
        Assert.Equal(sessionId, original.ResponseId);
        Assert.Equal("access revoked", original.Text);
    }
}
