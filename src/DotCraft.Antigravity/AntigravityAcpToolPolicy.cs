using System.Text.Json;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.V1;

namespace DotCraft.Antigravity;

internal sealed class UnauthorizedToolCompletedException(string message) : InvalidOperationException(message);

internal static class AntigravityAcpToolPolicy
{
    internal enum Decision
    {
        Incomplete,
        Allowed,
        Forbidden
    }

    public static Decision Check(ToolDetails tool, Func<string, bool> isDeclared)
    {
        const string prefix = "mcp_dotcraft_";
        var name = tool.EffectiveName;
        if (name is null)
            return Decision.Incomplete;
        if (name.StartsWith(prefix, StringComparison.Ordinal))
            return isDeclared(name[prefix.Length..]) ? Decision.Allowed : Decision.Forbidden;
        if (name != "call_mcp_tool")
            return Decision.Forbidden;

        var decision = Decision.Incomplete;
        foreach (var input in new[] { tool.RawInput, tool.Args })
        {
            if (input.ValueKind != JsonValueKind.Object)
                continue;

            var server = StringProperty(input, "ServerName", "serverName", "server_name");
            var target = StringProperty(input, "ToolName", "toolName", "tool_name");
            if (server is not null && server != AntigravityTools.ServerName
                || target is not null && !isDeclared(target))
                return Decision.Forbidden;
            if (server is not null && target is not null)
                decision = Decision.Allowed;
        }
        return decision;
    }

    internal readonly record struct ToolDetails(
        Optional<string?> Name, Optional<string?> Title, JsonElement RawInput, JsonElement Args)
    {
        public string? EffectiveName => Name.GetValueOrDefault()
            ?? (Title.GetValueOrDefault() is { } title && title.StartsWith("Run ", StringComparison.Ordinal) ? title[4..] : null);

        public static ToolDetails From(ToolCall tool) =>
            new(tool.Name, tool.Title, tool.RawInput.GetValueOrDefault(), ReadArgs(tool.ExtensionData));

        public static ToolDetails From(ToolCallUpdate tool) =>
            new(tool.Name, tool.Title, tool.RawInput.GetValueOrDefault(), ReadArgs(tool.ExtensionData));

        public ToolDetails Merge(ToolDetails update)
        {
            bool replacesInput = IsPresent(update.RawInput) || IsPresent(update.Args);
            return new(
                update.Name.GetValueOrDefault() is not null ? update.Name : Name,
                update.Title.GetValueOrDefault() is not null ? update.Title : Title,
                replacesInput ? update.RawInput : RawInput,
                replacesInput ? update.Args : Args);
        }

        private static bool IsPresent(JsonElement value) =>
            value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

        private static JsonElement ReadArgs(Dictionary<string, JsonElement>? extensions) =>
            extensions is not null && extensions.TryGetValue("args", out var args) ? args : default;
    }

    private static string? StringProperty(JsonElement obj, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }
}
