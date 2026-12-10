using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

internal sealed partial class FakeAcp
{
    private async Task RunDeferredToolsAsync(Prompt prompt)
    {
        var search = await CallDiscoveryToolAsync(prompt, "SearchTools", new() { ["query"] = "inventory" });
        if (search.IsError is true)
            throw new InvalidOperationException("The fixture's SearchTools call failed.");

        var searchText = search.Content.Cast<TextContentBlock>().Select(block => block.Text).ToArray();
        using var discovery = JsonDocument.Parse(searchText[^1]);
        var target = discovery.RootElement.GetProperty("tools").EnumerateArray().Single().GetProperty("name").GetString()!;
        var listed = await _mcp!.ListToolsAsync(cancellationToken: prompt.Stop.Token);
        Save($"deferred-search-{_pid}.json", new { searchText, listed = listed.Select(tool => tool.Name) });

        const string proxy = "dotcraft_call_discovered_tool";
        var envelope = new Dictionary<string, object?>
        {
            ["name"] = target.ToLowerInvariant(),
            ["arguments"] = new { itemId = "test-item", fields = new[] { "stock", "warehouse" } }
        };
        try
        {
            await _mcp.CallToolAsync(proxy, envelope, cancellationToken: prompt.Stop.Token);
            throw new InvalidOperationException("The proxy accepted an unactivated tool name.");
        }
        catch (McpProtocolException error) when (error.ErrorCode == McpErrorCode.InvalidParams) { }

        envelope["name"] = target;
        var result = await CallDiscoveryToolAsync(prompt, proxy, envelope);
        if (result.IsError is true)
            throw new InvalidOperationException("The fixture's discovered tool call failed.");

        Text(result.Content.Cast<TextContentBlock>().Single().Text);
        Finish(prompt, "end_turn", Usage(100, 15, 0));
    }

    private async Task<CallToolResult> CallDiscoveryToolAsync(Prompt prompt, string name, Dictionary<string, object?> arguments)
    {
        var toolCallId = $"call-{++_callCount}";
        var fullName = $"mcp_dotcraft_{name}";
        var title = $"Run {fullName}";
        const string kind = "other";
        Update(new { sessionUpdate = "tool_call", toolCallId, title, kind, status = "pending", name = fullName, rawInput = arguments });
        if (await RequestToolPermissionAsync(prompt, toolCallId, title, fullName, kind, arguments) != "once")
            throw new InvalidOperationException($"The fixture's {name} permission was denied.");

        return await _mcp!.CallToolAsync(name, arguments, cancellationToken: prompt.Stop.Token);
    }
}
