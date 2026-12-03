using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace DotCraft.Antigravity;

internal static class AntigravityContent
{
    public static JsonNode? HistoryResult(object? result) => result switch
    {
        AIContent content => HistoryItem(content),
        IEnumerable<AIContent> contents => new JsonArray(contents.Select(HistoryItem).ToArray()),
        JsonElement el => JsonNode.Parse(el.GetRawText()),
        _ => AntigravityJson.Value(result)
    };

    public static JsonObject MediaSummary(AIContent content) => content switch
    {
        DataContent data => new()
        {
            ["type"] = "media",
            ["mediaType"] = data.MediaType,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(data.Data.Span))[..16].ToLowerInvariant(),
            ["bytes"] = data.Data.Length
        },
        UriContent uri => new()
        {
            ["type"] = "uri",
            ["mediaType"] = uri.MediaType ?? "",
            ["uri"] = uri.Uri.ToString()
        },
        _ => throw new NotSupportedException($"Antigravity.ContentType: Unsupported content '{content.GetType().Name}'.")
    };

    public static CallToolResult McpResult(object? value, bool isError)
    {
        var contents = new List<ContentBlock>();
        if (value is AIContent or IEnumerable<AIContent>)
        {
            foreach (var item in RichResult(value))
            {
                contents.Add(item switch
                {
                    TextContent text => new TextContentBlock { Text = text.Text },
                    DataContent data when data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) =>
                        ImageContentBlock.FromBytes(data.Data, data.MediaType),
                    UriContent uri => new TextContentBlock { Text = uri.Uri.ToString() },
                    _ => new TextContentBlock { Text = item.ToString() ?? string.Empty }
                });
            }
        }
        else if (value is JsonElement el)
        {
            contents.Add(new TextContentBlock { Text = el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.GetRawText() });
        }
        else
        {
            contents.Add(new TextContentBlock { Text = value as string ?? AntigravityJson.Value(value)?.ToJsonString() ?? "null" });
        }

        if (contents.Count == 0)
            contents.Add(new TextContentBlock { Text = string.Empty });

        return new() { Content = contents, IsError = isError };
    }

    private static IEnumerable<AIContent> RichResult(object? result) => result switch
    {
        AIContent content => [content],
        IEnumerable<AIContent> contents => contents,
        _ => []
    };

    private static JsonNode HistoryItem(AIContent content) => content switch
    {
        TextContent text => new JsonObject { ["type"] = "text", ["text"] = text.Text },
        DataContent or UriContent => MediaSummary(content),
        _ => new JsonObject { ["type"] = content.GetType().Name, ["text"] = content.ToString() ?? "" }
    };

    public static string CleanMediaType(string mediaType)
    {
        var semi = mediaType.IndexOf(';');
        return semi >= 0 ? mediaType[..semi].Trim() : mediaType.Trim();
    }

}
