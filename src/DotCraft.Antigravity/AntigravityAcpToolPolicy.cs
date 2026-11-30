using System.Text.Json;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.V1;

namespace DotCraft.Antigravity;

internal sealed class UnauthorizedToolCompletedException(string message) : InvalidOperationException(message);

internal static class AntigravityAcpToolPolicy
{
    public static bool Allows(
        ToolDetails tool,
        AntigravityTools tools,
        IReadOnlySet<string> allowedPaths,
        string? workDirectory)
    {
        const string prefix = "mcp_dotcraft_";
        var name = tool.EffectiveName;
        if (name?.StartsWith(prefix, StringComparison.Ordinal) == true)
            return tools.Contains(name[prefix.Length..]);

        bool hasRawInput = tool.RawInput.ValueKind == JsonValueKind.Object;
        bool hasArgs = tool.Args.ValueKind == JsonValueKind.Object;
        return (hasRawInput || hasArgs)
            && (!hasRawInput || AllowsTarget(name, tool.RawInput, tools, allowedPaths, workDirectory))
            && (!hasArgs || AllowsTarget(name, tool.Args, tools, allowedPaths, workDirectory));
    }

    private static bool AllowsTarget(
        string? name,
        JsonElement input,
        AntigravityTools tools,
        IReadOnlySet<string> allowedPaths,
        string? workDirectory)
    {
        if (name == "call_mcp_tool")
        {
            var server = StringProperty(input, "ServerName", "serverName", "server_name");
            var target = StringProperty(input, "ToolName", "toolName", "tool_name");
            return server == AntigravityTools.ServerName && target is not null && tools.Contains(target);
        }
        if (name is not ("read_file" or "view_file")) return false;
        var path = StringProperty(input, "Path", "path", "AbsolutePath");
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var fullPath = Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : string.IsNullOrWhiteSpace(workDirectory) ? null : Path.GetFullPath(path, workDirectory);
            if (fullPath is null)
                return false;
            if (allowedPaths.Contains(fullPath))
                return true;
            if (string.IsNullOrWhiteSpace(workDirectory))
                return false;
            var rulesPath = Path.GetFullPath(Path.Combine(workDirectory, AntigravityRequest.RulesFileName));
            return string.Equals(fullPath, rulesPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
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
            bool replacesInput = update.RawInput.ValueKind != JsonValueKind.Undefined || update.Args.ValueKind != JsonValueKind.Undefined;
            return new(
                update.Name.HasValue ? update.Name : Name,
                update.Title.HasValue ? update.Title : Title,
                replacesInput ? update.RawInput : RawInput,
                replacesInput ? update.Args : Args);
        }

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
