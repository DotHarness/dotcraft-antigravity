using ModelContextProtocol.Protocol;

internal sealed partial class FakeAcp
{
    private string? _permissionScenario;
    private int _permissionFeedbacks;

    private async Task RunDeniedToolAsync(Prompt prompt, string scenario, string? feedback, string fixtureRoot)
    {
        var foreign = scenario.Contains("foreign-mcp", StringComparison.Ordinal);
        var wrapped = scenario.Contains("foreign-mcp-wrapped", StringComparison.Ordinal);
        var name = wrapped ? "call_mcp_tool" : foreign ? "mcp_other_probe"
            : scenario.Contains("native-tool-completed", StringComparison.Ordinal) ? "run_command" : "read_file";

        if (feedback is not null)
        {
            _permissionFeedbacks++;
            if (scenario.Contains("stop-feedback", StringComparison.Ordinal))
            {
                _permissionScenario = null;
                Text("feedback received");
                await Task.Delay(Timeout.InfiniteTimeSpan, prompt.Stop.Token);
                return;
            }

            if (_permissionFeedbacks >= 2 || !scenario.Contains("recover-repeated", StringComparison.Ordinal))
            {
                var result = await ToolAsync(0, feedback, prompt.Stop.Token);
                var content = result.Content.OfType<TextContentBlock>().First().Text;
                _permissionScenario = null;
                Text($"recovered:{content}");
                Finish(prompt, "end_turn", Usage(30, 10, 20));
                return;
            }
        }

        var toolCallId = $"undeclared-{prompt.Number}";
        object rawInput = name == "read_file"
            ? new { Path = Path.Combine(fixtureRoot, "unauthorized.txt") }
            : foreign
                ? new { ServerName = "other", ToolName = _tools[0].Name }
                : new { CommandLine = "fixture-command" };
        var kind = name == "read_file" ? "read" : foreign ? "other" : "execute";
        var title = $"Run {name}";

        if (scenario.Contains("reused-id-completed", StringComparison.Ordinal))
        {
            Update(new { sessionUpdate = "tool_call_update", toolCallId = "media-read", name = "read_file", status = "completed" });
        }
        else if (scenario.Contains("-completed", StringComparison.Ordinal)
            && !scenario.Contains("denied-completed", StringComparison.Ordinal))
        {
            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, status = "completed", kind, rawInput });
        }
        else
        {
            if (feedback is null && scenario.Contains("recover-parallel", StringComparison.Ordinal))
            {
                var commandId = $"undeclared-cmd-{prompt.Number}";
                Update(new { sessionUpdate = "tool_call", toolCallId = commandId, title = "Run run_command", name = "run_command",
                    status = "in_progress", kind = "execute", rawInput = new { CommandLine = "fixture-command" } });
                Update(new { sessionUpdate = "tool_call_update", toolCallId = commandId, name = "run_command", status = "failed" });
            }

            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, status = "pending", kind, rawInput });
            if (await RequestToolPermissionAsync(prompt, toolCallId, title, name, kind, rawInput) != "deny")
                throw new InvalidOperationException("An unauthorized fixture tool was not rejected.");

            if (scenario.Contains("denied-completed", StringComparison.Ordinal))
            {
                Update(new { sessionUpdate = "tool_call_update", toolCallId, status = "completed" });
            }
            else
            {
                Update(new { sessionUpdate = "tool_call_update", toolCallId, name, status = "failed" });
                if (scenario.Contains("continues", StringComparison.Ordinal))
                {
                    _permissionScenario = null;
                    Text("continued after denial");
                }

                Finish(prompt, "end_turn", Usage(40, 5, 0));
                return;
            }
        }

        Text("finished after unauthorized completion");
        Finish(prompt, "end_turn", Usage(40, 5, 0));
    }

    private async Task ReportMediaReadAsync(Prompt prompt, string scenario, string path, string fixtureRoot)
    {
        const string toolCallId = "media-read";
        const string name = "read_file";
        const string kind = "read";
        var title = $"File {Path.GetFileName(path)}";
        var rawInput = new { Path = path };
        var idOnly = scenario.Contains("media-read-id-only", StringComparison.Ordinal);
        var withName = scenario.Contains("media-read-with-name", StringComparison.Ordinal);
        var changedArgs = scenario.Contains("media-read-changed-args", StringComparison.Ordinal);
        if (!idOnly && !withName && !changedArgs)
        {
            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, kind, status = "completed", rawInput });
            return;
        }

        Update(new { sessionUpdate = "tool_call", toolCallId, title, name, kind, status = "pending", rawInput });
        if (await RequestToolPermissionAsync(prompt, toolCallId, title, name, kind, rawInput) != "once")
            throw new InvalidOperationException("The private fixture file was denied permission.");

        object completion = changedArgs
            ? new { sessionUpdate = "tool_call_update", toolCallId, name, status = "completed",
                args = new { Path = Path.Combine(fixtureRoot, "unauthorized.txt") } }
            : withName
                ? new { sessionUpdate = "tool_call_update", toolCallId, name, status = "completed" }
                : new { sessionUpdate = "tool_call_update", toolCallId, status = "completed" };
        Update(completion);
    }

    private async Task<string?> RequestToolPermissionAsync(Prompt prompt, string toolCallId, string title, string name, string kind, object rawInput)
    {
        var permissionId = $"permission-{toolCallId}";
        var permission = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permissions[permissionId] = permission;
        Emit(new { jsonrpc = "2.0", id = permissionId, method = "session/request_permission",
            @params = new
            {
                sessionId = _conversation,
                toolCall = new { toolCallId, title, name, status = "pending", kind, rawInput },
                options = new[]
                {
                    new { optionId = "once", name = "Allow once", kind = "allow_once" },
                    new { optionId = "deny", name = "Reject once", kind = "reject_once" }
                }
            } });
        try
        {
            return await permission.Task.WaitAsync(prompt.Stop.Token);
        }
        finally { _permissions.TryRemove(permissionId, out _); }
    }
}
