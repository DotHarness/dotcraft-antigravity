using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class HandoffMcpTests
{
    [Fact]
    public async Task HistoryPagesPreserveUtf8AndCompleteToolRoundsAcrossAppend()
    {
        await using var directory = new PrivateDirectory(Path.GetTempPath(), "agy-handoff-");
        const string earlyTool = "earlier_tool";
        const string lateTool = "recent_tool";
        var largeResult = string.Concat(Enumerable.Repeat("界é ", 5000));
        ChatMessage[] history =
        [
            new(ChatRole.Assistant, [
                new TextReasoningContent("not in the handoff"),
                new FunctionCallContent("earlier", earlyTool)]),
            new(ChatRole.Tool, [new FunctionResultContent("earlier", largeResult)]),
            new(ChatRole.Assistant, [new FunctionCallContent("recent", lateTool)]),
            new(ChatRole.Tool, [new FunctionResultContent("recent", "recent outcome")])
        ];
        var prompt = await AntigravityHandoff.BuildAsync(history, directory, default);
        Assert.True(Encoding.UTF8.GetByteCount(prompt) <= 16 * 1024);
        Assert.Contains(lateTool, prompt);
        Assert.Contains("recent outcome", prompt);
        Assert.DoesNotContain(earlyTool, prompt);
        Assert.DoesNotContain(directory.Path, prompt);

        await using var server = CreateServer(directory);
        await server.StartAsync(default);
        await using var client = await ConnectAsync(server);
        Assert.Equal(AntigravityHandoff.ToolName, Assert.Single(await client.ListToolsAsync()).Name);

        var indexId = IndexId(prompt);
        var (index, indexNext) = await ReadPageAsync(client, indexId);
        Assert.Null(indexNext);
        var entry = Assert.Single(index.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(earlyTool, entry);
        var entryId = entry[..entry.IndexOf(' ')];
        var archived = await ReadAllPagesAsync(client, entryId);
        using var parsed = JsonDocument.Parse(archived);
        var items = parsed.RootElement.EnumerateArray().ToArray();
        Assert.Collection(items,
            call => Assert.Equal(earlyTool, call.GetProperty("content").GetProperty("Name").GetString()),
            result => Assert.Equal(largeResult, result.GetProperty("content").GetProperty("Result").GetString()));
        Assert.DoesNotContain("not in the handoff", archived);

        var appendedPrompt = await AntigravityHandoff.BuildAsync(
            [new(ChatRole.User, "later evidence " + new string('x', 20 * 1024))], directory, default);
        var appendedId = IndexId(appendedPrompt);
        Assert.NotEqual(indexId, appendedId);
        var (appendedIndex, _) = await ReadPageAsync(client, appendedId);
        var newEntry = Assert.Single(appendedIndex.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("later evidence", await ReadAllPagesAsync(client, newEntry[..newEntry.IndexOf(' ')]));
        Assert.Equal(index, (await ReadPageAsync(client, indexId)).Text);
        Assert.Equal(archived, await ReadAllPagesAsync(client, entryId));
    }

    [Fact]
    public async Task HistoryToolRejectsOtherRunsAndPathArguments()
    {
        await using var first = new PrivateDirectory(Path.GetTempPath(), "agy-handoff-");
        await using var second = new PrivateDirectory(Path.GetTempPath(), "agy-handoff-");
        var firstPrompt = await AntigravityHandoff.BuildAsync(
            [new(ChatRole.User, new string('a', 20 * 1024))], first, default);
        var secondPrompt = await AntigravityHandoff.BuildAsync(
            [new(ChatRole.User, new string('b', 20 * 1024))], second, default);

        await using var firstServer = CreateServer(first);
        await using var secondServer = CreateServer(second);
        await firstServer.StartAsync(default);
        await secondServer.StartAsync(default);
        using var wrongBearer = new HttpClient();
        wrongBearer.DefaultRequestHeaders.Add("Authorization", secondServer.AuthorizationHeader);
        using var denied = await wrongBearer.PostAsJsonAsync(firstServer.Address, new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = AntigravityHandoff.ToolName, arguments = new { entryId = IndexId(firstPrompt) } },
        });
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        await using var firstClient = await ConnectAsync(firstServer);
        var foreign = await Assert.ThrowsAsync<McpProtocolException>(() => ReadPageAsync(firstClient, IndexId(secondPrompt)));
        var traversal = await Assert.ThrowsAsync<McpProtocolException>(() => ReadPageAsync(firstClient, "../run.lock"));
        var negative = await Assert.ThrowsAsync<McpProtocolException>(() => ReadPageAsync(firstClient, IndexId(firstPrompt), -1));
        Assert.Equal(McpErrorCode.InvalidParams, foreign.ErrorCode);
        Assert.Equal(McpErrorCode.InvalidParams, traversal.ErrorCode);
        Assert.Equal(McpErrorCode.InvalidParams, negative.ErrorCode);
        Assert.DoesNotContain(first.Path, traversal.Message);
    }

    [Fact]
    public async Task LookupDisabledDoesNotWriteAnArchive()
    {
        await using var directory = new PrivateDirectory(Path.GetTempPath(), "agy-handoff-");
        await AntigravityHandoff.BuildAsync(
            [new(ChatRole.User, new string('x', 20 * 1024))], directory, default, allowLookup: false);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory.Path));
    }

    [Fact]
    public async Task EnabledHistoryToolDoesNotShadowAnExistingHostTool()
    {
        var hostTool = AIFunctionFactory.Create(() => "host value", AntigravityHandoff.ToolName);
        await using var directory = new PrivateDirectory(Path.GetTempPath(), "agy-handoff-");
        await using var server = new AntigravityMcpServer(new AntigravityTools([hostTool]), _ => { }, default, directory);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(default));
        Assert.StartsWith("Antigravity.ToolCollision:", error.Message);
    }

    private static AntigravityMcpServer CreateServer(PrivateDirectory directory) =>
        new(new AntigravityTools([]), _ => throw new InvalidOperationException("History must not dispatch a host call."),
            default, directory);

    private static async Task<McpClient> ConnectAsync(AntigravityMcpServer server) =>
        await McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = new Uri(server.Address),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = server.AuthorizationHeader }
        }));

    private static string IndexId(string prompt) =>
        Assert.Single(Regex.Matches(prompt, @"\b[a-f0-9]{32}\b")).Value;

    private static async Task<string> ReadAllPagesAsync(McpClient client, string id)
    {
        var text = new StringBuilder();
        long offset = 0;
        while (true)
        {
            var (page, next) = await ReadPageAsync(client, id, offset);
            Assert.InRange(Encoding.UTF8.GetByteCount(page), 1, 4 * 1024);
            text.Append(page);
            if (next is null)
                return text.ToString();
            Assert.True(next > offset);
            offset = next.Value;
        }
    }

    private static async Task<(string Text, long? NextOffset)> ReadPageAsync(McpClient client, string id, long offset = 0)
    {
        var result = await client.CallToolAsync(AntigravityHandoff.ToolName,
            new Dictionary<string, object?> { ["entryId"] = id, ["offset"] = offset });
        Assert.False(result.IsError);
        using var payload = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        var next = payload.RootElement.GetProperty("nextOffset");
        return (payload.RootElement.GetProperty("text").GetString()!,
            next.ValueKind == JsonValueKind.Null ? null : next.GetInt64());
    }
}
