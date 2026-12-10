using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotCraft.Agents;
using DotCraft.Configuration;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace DotCraft.Antigravity;

internal sealed class AntigravityRequest
{
    public const string RelayAgentName = "dotcraft-relay";

    public EffectiveModelRuntime Runtime { get; }
    public ChatMessage[] Messages { get; }
    public AntigravityTools Tools { get; }
    public string SystemPrompt { get; }
    public string ModelId { get; }
    public ProviderReasoningEffort? Effort { get; }
    public bool AllowHistoryLookup { get; }
    public string RelayFingerprint { get; }
    public string ResumeFingerprint { get; }
    public JsonArray History { get; }

    public AntigravityRequest(
        EffectiveModelRuntime runtime,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        AntigravitySettings settings)
    {
        Runtime = runtime;
        Messages = messages.ToArray();
        Tools = new(options?.ToolMode == ChatToolMode.None ? [] : options?.Tools ?? []);
        AllowHistoryLookup = Tools.Count > 0 && options?.ToolMode is not RequiredChatToolMode { RequiredFunctionName: not null };

        var requestedModel = !string.IsNullOrWhiteSpace(options?.ModelId) ? options.ModelId!.Trim() : runtime.Model;
        if (string.IsNullOrWhiteSpace(requestedModel))
            throw new ArgumentException("Antigravity.MissingModel: A model ID is required.");

        var (modelId, suffixEffort) = AntigravityModels.SplitEffortSuffix(requestedModel);
        ModelId = modelId;
        Effort = ResolveEffort(options) ?? suffixEffort;

        var instructions = new[] { options?.Instructions }
            .Concat(Messages.Where(IsInstruction).Select(m => m.Text)).ToArray();
        var toolChoice = ToolChoice(options?.ToolMode);
        var responseFormat = ResponseFormat(options?.ResponseFormat);
        SystemPrompt = string.Join("\n\n", instructions
            .Append(Tools.Count > 0
                ? Tools.PromptSection(AllowHistoryLookup)
                : "Do not invoke any built-in tools; answer directly with text.")
            .Append(toolChoice)
            .Append(responseFormat)
            .Where(t => !string.IsNullOrWhiteSpace(t)));

        History = Snapshot(Messages);
        RelayFingerprint = new JsonArray(RelayAgentName,
                string.Join("\n\n", instructions.Where(t => !string.IsNullOrWhiteSpace(t))),
                toolChoice, responseFormat, settings.AllowAiCredits, AllowHistoryLookup)
            .ToJsonString(AntigravityJson.Compact);
        ResumeFingerprint = new JsonArray(RelayFingerprint, Tools.Schema).ToJsonString(AntigravityJson.Compact);
    }

    public string BuildRelayMarkdown() => $"""
        ---
        name: {RelayAgentName}
        description: DotCraft model relay
        mainAgent: true
        subagent: false
        excludeDefaultComponents: true
        inheritCustomizations: {(Tools.Count > 0 ? "true" : "false")}
        tools: []
        ---

        # DotCraft model relay

        The private working directory is not the user's repository.

        {SystemPrompt}
        """;

    public Task<AIContent[]> BuildColdInputAsync(PrivateDirectory directory, CancellationToken ct) =>
        BuildConversationInputAsync(Messages, directory, ct, afterStop: false);

    public async Task<AIContent[]?> BuildResumeInputAsync(
        AntigravityCheckpoint checkpoint,
        PrivateDirectory directory,
        CancellationToken ct)
    {
        if (Hash(ResumeFingerprint) != checkpoint.Fingerprint)
            return null;

        if (checkpoint.SubmittedMessageCount is int submitted)
        {
            if (submitted <= 0 || submitted >= Messages.Length
                || HistoryHash(Snapshot(Messages.Take(submitted))) != checkpoint.HistoryHash)
                return null;

            return await BuildConversationInputAsync(Messages[submitted..], directory, ct, afterStop: true);
        }

        return After(checkpoint) is { } added ? BuildIncrementalUserInput(added) : null;
    }

    private async Task<AIContent[]> BuildConversationInputAsync(
        ChatMessage[] messages,
        PrivateDirectory directory,
        CancellationToken ct,
        bool afterStop)
    {
        var conversation = messages.Where(m => !IsInstruction(m)).ToArray();
        var trailingStart = conversation.Length;
        while (trailingStart > 0 && conversation[trailingStart - 1].Role == ChatRole.User)
            trailingStart--;

        var parts = new List<AIContent>();
        var prefix = new StringBuilder();
        if (trailingStart > 0)
        {
            if (afterStop)
                prefix.Append("The previous turn was interrupted. Use recorded progress as evidence. Do not rerun its tools.\n\n");

            prefix.Append(await AntigravityHandoff.BuildAsync(conversation[..trailingStart], directory, ct,
                allowLookup: AllowHistoryLookup, inlineBytes: ResolveHandoffInlineBytes()));
            prefix.Append(trailingStart == conversation.Length
                ? "\n\nContinue the conversation from the history above."
                : "\n\nCurrent user request:\n");
        }

        for (var i = trailingStart; i < conversation.Length; i++)
        {
            if (i > trailingStart)
                prefix.Append("\n\n");
            foreach (var content in conversation[i].Contents)
            {
                if (content is TextContent { Text.Length: > 0 } text)
                    prefix.Append(text.Text);
                else if (content is DataContent or UriContent)
                {
                    FlushText();
                    parts.Add(content);
                }
            }
        }

        FlushText();
        return parts.Count == 0 ? [new TextContent("Continue.")] : [.. parts];

        void FlushText()
        {
            if (prefix.Length == 0) return;
            parts.Add(new TextContent(prefix.ToString()));
            prefix.Clear();
        }
    }

    private int ResolveHandoffInlineBytes() => Runtime.ModelMetadata?.ContextWindow is > 0 and var window
        ? (int)Math.Clamp(window * 2L, AntigravityHandoff.MinInlineBytes, AntigravityHandoff.DefaultInlineBytes)
        : AntigravityHandoff.DefaultInlineBytes;

    public AIContent[]? BuildIncrementalUserInput(ReadOnlySpan<JsonNode?> added)
    {
        if (added.IsEmpty) return null;

        var trailing = Messages.Reverse().TakeWhile(message => message.Role == ChatRole.User).Reverse().ToArray();
        var snapshot = Snapshot(trailing);
        if (snapshot.Count != added.Length) return null;
        for (var i = 0; i < added.Length; i++)
            if (!JsonNode.DeepEquals(snapshot[i], added[i])) return null;

        return trailing.SelectMany(message => message.Contents)
            .Where(content => content is TextContent or DataContent or UriContent)
            .ToArray();
    }

    public JsonNode?[]? After(JsonArray expected)
    {
        if (History.Count <= expected.Count) return null;
        var prefix = new JsonArray(History.Take(expected.Count).Select(n => n?.DeepClone()).ToArray());
        return JsonNode.DeepEquals(expected, prefix) ? History.Skip(expected.Count).ToArray() : null;
    }

    private JsonNode?[]? After(AntigravityCheckpoint checkpoint)
    {
        if (History.Count <= checkpoint.HistoryCount)
            return null;

        return HistoryHash(History.Take(checkpoint.HistoryCount)) == checkpoint.HistoryHash
            ? History.Skip(checkpoint.HistoryCount).ToArray()
            : null;
    }

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string HistoryHash(IEnumerable<JsonNode?> atoms) =>
        Hash(new JsonArray(atoms.Select(Canonicalize).ToArray()).ToJsonString(AntigravityJson.Compact));

    private static JsonNode? Canonicalize(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Canonicalize(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonicalize).ToArray()),
        _ => node?.DeepClone()
    };

    public static JsonArray Snapshot(IEnumerable<ChatMessage> messages)
    {
        var atoms = new JsonArray();
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is UsageContent or TextReasoningContent) continue;
                JsonNode body = content switch
                {
                    TextContent text => new JsonObject { ["text"] = text.Text },
                    FunctionCallContent call => new JsonObject
                    {
                        ["CallId"] = call.CallId,
                        ["Name"] = call.Name,
                        ["Arguments"] = AntigravityJson.Value(call.Arguments)
                    },
                    FunctionResultContent result => new JsonObject
                    {
                        ["CallId"] = result.CallId,
                        ["Result"] = AntigravityContent.HistoryResult(result.Result),
                        ["IsError"] = result.Exception is not null
                    },
                    DataContent or UriContent => AntigravityContent.MediaSummary(content),
                    _ => throw new NotSupportedException($"Antigravity.ContentType: Unsupported content '{content.GetType().Name}'.")
                };

                var role = message.Role.Value;
                if (content is TextContent current
                    && atoms.LastOrDefault() is JsonObject last
                    && last["role"]?.GetValue<string>() == role
                    && last["content"]?["text"] is JsonValue previous)
                {
                    last["content"]!["text"] = previous.GetValue<string>() + current.Text;
                }
                else
                {
                    atoms.Add(new JsonObject { ["role"] = role, ["content"] = body });
                }
            }
        }
        return atoms;
    }

    private static ProviderReasoningEffort? ResolveEffort(ChatOptions? options)
    {
        var pipeline = ProviderPipelineOptionsScope.Current;
        return ProviderReasoningOptions.Resolve(ProviderReasoningOptions.ApplyDefaults(options, pipeline))
            ?? (options?.Reasoning is null && pipeline is { ReasoningEnabled: false } ? ProviderReasoningEffort.None : null);
    }

    private static bool IsInstruction(ChatMessage message) =>
        message.Role == ChatRole.System || string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase);

    private string? ToolChoice(ChatToolMode? mode) => mode switch
    {
        RequiredChatToolMode { RequiredFunctionName: { } name } =>
            $"You must call the {Tools.WireName(name)} tool in your next response.",
        RequiredChatToolMode when Tools.Count > 0 =>
            "You must call one of the available `dotcraft` MCP tools in your next response.",
        _ => null
    };

    private static string? ResponseFormat(ChatResponseFormat? format) => format switch
    {
        ChatResponseFormatJson { Schema: { } schema } =>
            "Respond with only a JSON value that matches this JSON schema, without code fences:\n" + schema.GetRawText(),
        ChatResponseFormatJson =>
            "Respond with only a valid JSON value, without code fences.",
        _ => null
    };
}

internal sealed class AntigravityTools
{
    public const string ServerName = "dotcraft";

    private readonly Dictionary<string, AIFunctionDeclaration> _byWire = new(StringComparer.Ordinal);

    public int Count => _byWire.Count;
    public bool HasSearch => Contains(AntigravityDeferredTools.SearchName);

    public List<Tool> ProtocolTools => _byWire.Select(pair => new Tool
    {
        Name = pair.Key,
        Description = pair.Value.Description,
        InputSchema = pair.Value.JsonSchema
    }).ToList();

    public JsonArray Schema => new(_byWire.Select(pair =>
    {
        var schema = new JsonObject
        {
            ["name"] = pair.Key,
            ["inputSchema"] = JsonNode.Parse(pair.Value.JsonSchema.GetRawText())
        };
        if (pair.Value.Description is { } description)
            schema["description"] = description;
        return (JsonNode)schema;
    }).ToArray());

    public string Mapping => new JsonObject(
        _byWire.Select(p => new KeyValuePair<string, JsonNode?>(p.Value.Name, JsonValue.Create(p.Key))))
        .ToJsonString(AntigravityJson.Compact);

    public string PromptSection(bool allowHistoryLookup)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Tool protocol");
        sb.AppendLine("You run as the model inside DotCraft. DotCraft, not you, executes tools. Use ONLY the declared `dotcraft` MCP tools listed below when taking actions.");
        sb.AppendLine("- Call a tool via `call_mcp_tool` with `ServerName` set to \"dotcraft\", `ToolName` set to one of the tool wire names listed below, and `Arguments` set to a JSON object matching that tool's parameter schema.");
        sb.AppendLine("- Never call `list_resources`, `read_resource`, `manage_task`, or any other built-in function, do not try to read MCP schema files from disk, and never write tool calls as text.");
        sb.AppendLine("- When no tool is needed, answer directly.");
        sb.AppendLine();
        sb.AppendLine("Tool names in these instructions map to the available MCP tools as follows:");
        sb.AppendLine(Mapping);
        sb.AppendLine();
        sb.AppendLine("# Available `dotcraft` MCP tools");
        foreach (var (wireName, function) in _byWire)
        {
            sb.AppendLine();
            sb.Append("### `").Append(wireName).Append('`');
            if (!string.Equals(wireName, function.Name, StringComparison.Ordinal))
                sb.Append(" (maps from `").Append(function.Name).Append("`)");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(function.Description))
            {
                sb.AppendLine(function.Description.Trim());
                sb.AppendLine();
            }

            sb.AppendLine("Parameters (JSON Schema):");
            sb.AppendLine("```json");
            sb.AppendLine(JsonNode.Parse(function.JsonSchema.GetRawText())!.ToJsonString(AntigravityJson.Compact));
            sb.AppendLine("```");
        }
        if (HasSearch)
        {
            sb.AppendLine();
            sb.AppendLine($"### `{AntigravityDeferredTools.CallName}`");
            sb.AppendLine("Search with `SearchTools` first. To invoke a discovered tool, pass its exact name in `name` and its inputs in `arguments`.");
        }
        if (allowHistoryLookup)
        {
            sb.AppendLine();
            sb.AppendLine($"### `{AntigravityHandoff.ToolName}`");
            sb.AppendLine("Read indexed conversation evidence only when the prompt supplies an entry ID.");
        }

        return sb.ToString().TrimEnd();
    }

    public AntigravityTools(IEnumerable<AITool> tools)
    {
        var originals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (tool is not AIFunctionDeclaration function)
                throw new NotSupportedException("Antigravity.ToolType: Only function declarations are supported.");
            if (!originals.Add(function.Name))
                throw new ArgumentException("Antigravity.DuplicateTool: Tool names must be unique.");

            var safe = new string(function.Name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(function.Name)))[..12].ToLowerInvariant();
            var wire = safe.Length is > 0 and <= 36 && safe == function.Name
                ? safe
                : safe[..Math.Min(safe.Length, 23)] + "_" + hash;

            if (!_byWire.TryAdd(wire, function))
                throw new ArgumentException("Antigravity.ToolCollision: Tool aliases collide.");
        }
    }

    public AIFunctionDeclaration[]? AdditionsTo(AntigravityTools previous)
    {
        foreach (var (wireName, tool) in previous._byWire)
        {
            if (!_byWire.TryGetValue(wireName, out var current) || current.Name != tool.Name ||
                current.Description != tool.Description || !JsonElement.DeepEquals(current.JsonSchema, tool.JsonSchema))
                return null;
        }
        return _byWire.Where(pair => !previous.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
    }

    public bool Contains(string wireName) => _byWire.ContainsKey(wireName);

    public string WireName(string hostName) =>
        _byWire.FirstOrDefault(pair => pair.Value.Name == hostName).Key
        ?? throw new ArgumentException("Antigravity.UnknownTool: The required tool is not declared.");

    public string HostName(string wireName) =>
        _byWire.TryGetValue(wireName, out var tool)
            ? tool.Name
            : throw new InvalidDataException($"Antigravity.UnknownTool: The CLI requested undeclared tool '{wireName}'.");

}
