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
    private WebApplication? _app;

    public string Address { get; private set; } = string.Empty;
    public string AuthorizationHeader { get; } = "Bearer " + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public async Task StartAsync(CancellationToken ct)
    {
        var declaredTools = tools.ProtocolTools;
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
        builder.Services.AddMcpServer(options => options.ServerInfo = new() { Name = AntigravityTools.ServerName, Version = "0.3.3" })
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

    public void Complete(string callId, object? result, bool isError = false)
    {
        if (!_pending.TryRemove(callId, out var pending)
            || !pending.TrySetResult(AntigravityContent.McpResult(result, isError)))
        {
            throw new InvalidDataException($"Antigravity.ToolResult: Unknown or duplicate tool result '{callId}'.");
        }
    }

    private async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        var request = context.Params;
        if (request is not null && historyDirectory is not null && request.Name == AntigravityHandoff.ToolName)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            return await ReadHistoryAsync(historyDirectory, request.Arguments, linked.Token);
        }

        if (request is null || !tools.Contains(request.Name))
            throw new McpProtocolException("Declared DotCraft tool is required.", McpErrorCode.InvalidParams);

        var callId = $"agy_{Guid.NewGuid():N}";
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (request.Arguments is not null)
        {
            foreach (var (key, value) in request.Arguments)
                arguments[key] = value.Clone();
        }

        var tcs = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(callId, tcs))
            throw new McpProtocolException("Duplicate tool call ID.", McpErrorCode.InternalError);

        var call = new FunctionCallContent(callId, tools.HostName(request.Name), arguments);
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
