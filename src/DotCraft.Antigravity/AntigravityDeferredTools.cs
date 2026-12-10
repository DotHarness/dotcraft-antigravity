using System.Text.Json;
using DotCraft.Tools;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace DotCraft.Antigravity;

internal static class AntigravityDeferredTools
{
    public const string SearchName = IDeferredToolSearchMarker.CanonicalName;
    public const string CallName = "dotcraft_call_discovered_tool";

    public static Tool CallTool { get; } = new()
    {
        Name = CallName,
        Description = "Call a DotCraft tool found by SearchTools using its exact name and the arguments defined by the search result.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            """
            {"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},"required":["name","arguments"],"additionalProperties":false}
            """),
    };

    public static TextContentBlock Describe(IReadOnlyList<AIFunctionDeclaration> tools) => new()
    {
        Text = JsonSerializer.Serialize(new
        {
            tools = tools.Select(tool => new { name = tool.Name, description = tool.Description, inputSchema = tool.JsonSchema })
        })
    };
}
