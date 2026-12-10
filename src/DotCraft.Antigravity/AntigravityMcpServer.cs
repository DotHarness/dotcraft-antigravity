using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DotCraft.Antigravity;

internal sealed class AntigravityMcpServer(
    AntigravityTools tools,
    Action<FunctionCallContent> onToolCall,
    CancellationToken stopping,
    PrivateDirectory? historyDirectory = null) : IAsyncDisposable
{
    private static readonly Tool HistoryTool = new()
    {
        Name = AntigravityHandoff.ToolName,
        Description = "Read conversation evidence by entry ID. For another page, pass the returned nextOffset.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            """
            {"type":"object","properties":{"entryId":{"type":"string","pattern":"^[0-9a-f]{32}$"},"offset":{"type":"integer","minimum":0}},"required":["entryId"],"additionalProperties":false}
            """),
    };

    private readonly ConcurrentDictionary<string, TaskCompletionSource<CallToolResult>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _discovered = new(StringComparer.Ordinal);
    private WebApplication? _app;

    public string Address { get; private set; } = string.Empty;
    public string AuthorizationHeader { get; } = "Bearer " + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public async Task StartAsync(CancellationToken ct)
    {
        var declaredTools = tools.ProtocolTools;
        if (tools.HasSearch)
        {
            if (tools.Contains(AntigravityDeferredTools.CallName))
                throw new InvalidOperationException("Antigravity.ToolCollision: The discovered tool entry point name is reserved.");
            declaredTools.Add(AntigravityDeferredTools.CallTool);
        }
        if (historyDirectory is not null)
        {
            if (tools.Contains(AntigravityHandoff.ToolName))
                throw new InvalidOperationException("Antigravity.ToolCollision: The handoff tool name is reserved.");
            declaredTools.Add(HistoryTool);
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(WebApplication).Assembly.FullName
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, 0);
            server.Limits.MaxRequestBodySize = 16 * 1024 * 1024;
        });
        builder.Services.AddMcpServer(options => options.ServerInfo = new() { Name = AntigravityTools.ServerName, Version = "0.6.0" })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = declaredTools }))
            .WithCallToolHandler(CallAsync);

        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization != AuthorizationHeader)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        _app.MapMcp("/mcp");
        await _app.StartAsync(ct);
        Address = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single() + "/mcp";
    }

    public bool IsDeclaredTool(string name) =>
        tools.Contains(name) || tools.HasSearch && name == AntigravityDeferredTools.CallName ||
        historyDirectory is not null && name == AntigravityHandoff.ToolName;

    public void Activate(IReadOnlyList<AIFunctionDeclaration> discovered)
    {
        foreach (var tool in discovered)
            _discovered.TryAdd(tool.Name, 0);
    }

    public void ResetDiscoveredTools() => _discovered.Clear();

    public void Complete(string callId, object? result, bool isError = false, IReadOnlyList<AIFunctionDeclaration>? discoveries = null)
    {
        var response = AntigravityContent.McpResult(result, isError);
        if (discoveries is not null)
            response.Content.Add(AntigravityDeferredTools.Describe(discoveries));
        if (!_pending.TryRemove(callId, out var pending) || !pending.TrySetResult(response))
            throw new InvalidDataException($"Antigravity.ToolResult: Unknown or duplicate tool result '{callId}'.");
    }

    private async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        var request = context.Params;
        if (request is not null && historyDirectory is not null && request.Name == AntigravityHandoff.ToolName)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            return await ReadHistoryAsync(historyDirectory, request.Arguments, linked.Token);
        }

        if (request is null || !IsDeclaredTool(request.Name))
            throw new McpProtocolException("Declared DotCraft tool is required.", McpErrorCode.InvalidParams);

        string name;
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (request.Name == AntigravityDeferredTools.CallName && tools.HasSearch)
        {
            if (request.Arguments is not { } envelope ||
                !envelope.TryGetValue("name", out var target) || target.ValueKind != JsonValueKind.String ||
                target.GetString() is not { } discovered || !_discovered.ContainsKey(discovered) ||
                !envelope.TryGetValue("arguments", out var inputs) || inputs.ValueKind != JsonValueKind.Object)
                throw new McpProtocolException("Pass the name and arguments of a tool found by SearchTools in this turn.", McpErrorCode.InvalidParams);

            name = discovered;
            foreach (var input in inputs.EnumerateObject())
                arguments[input.Name] = input.Value.Clone();
        }
        else
        {
            name = tools.HostName(request.Name);
            if (request.Arguments is not null)
            {
                foreach (var (key, value) in request.Arguments)
                    arguments[key] = value.Clone();
            }
        }

        var callId = $"agy_{Guid.NewGuid():N}";
        var tcs = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(callId, tcs))
            throw new McpProtocolException("Duplicate tool call ID.", McpErrorCode.InternalError);

        var call = new FunctionCallContent(callId, name, arguments);
        try
        {
            onToolCall(call);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            return await tcs.Task.WaitAsync(linked.Token);
        }
        catch
        {
            _pending.TryRemove(callId, out _);
            throw;
        }
    }

    private static async ValueTask<CallToolResult> ReadHistoryAsync(
        PrivateDirectory directory, IDictionary<string, JsonElement>? args, CancellationToken ct)
    {
        long offset = 0;
        if (args is null || args.Keys.Any(key => key is not ("entryId" or "offset"))
            || !args.TryGetValue("entryId", out var id) || id.ValueKind != JsonValueKind.String
            || (args.TryGetValue("offset", out var position) &&
                (position.ValueKind != JsonValueKind.Number || !position.TryGetInt64(out offset))))
        {
            throw new McpProtocolException("A handoff entry ID and optional offset are required.", McpErrorCode.InvalidParams);
        }

        var page = await AntigravityHandoff.ReadPageAsync(directory, id.GetString(), offset, ct);
        if (page is null)
            throw new McpProtocolException("The handoff entry or offset is not available.", McpErrorCode.InvalidParams);
        return AntigravityContent.McpResult(
            JsonSerializer.Serialize(new { text = page.Text, nextOffset = page.NextOffset }, AntigravityJson.Compact),
            isError: false);
    }

    public void CancelPending()
    {
        foreach (var (id, _) in _pending)
            if (_pending.TryRemove(id, out var pending))
                pending.TrySetCanceled();
    }

    public async ValueTask DisposeAsync()
    {
        CancelPending();
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }
}
